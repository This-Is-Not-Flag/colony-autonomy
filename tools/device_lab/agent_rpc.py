"""Loopback-only, token-authenticated JSON-RPC client for Port17's PortMobile.Agent.

Protocol verified against pinned Port17 `mobile/Agent.cs` & `mobile/Entry.cs`:
- Lifecycle: `PortMobile.dll` is loaded by `PortHooks.PortPlatform.OnEntryUIInit()` when
  `Verse.UIRoot_Entry.Init` runs (after XML defs and mod assemblies load). `Touch.Update()` calls
  `Agent.Update()` every UI frame, checking `<ext>/game/agent.txt` immediately on frame 1 and
  every 60 frames thereafter.
- Pre-launch staging: `AgentSession` stages `<ext>/game/agent.txt` (`<port> <token>`, token >= 16
  chars) and configures a non-rebinding `adb forward` BEFORE launching `MainActivity`, then
  polls `wait_until_ready()` with bounded timeout, PID liveness, and thermal guard callbacks
  rather than assuming an immediate post-launch socket responds before `UIRoot_Entry.Init`.
- Teardown: `AgentSession.close()` attempts every owned resource (`agent.txt`, `agentcmd.txt`,
  and owned `adb forward`) independently even if earlier teardown steps fail, recording all
  `cleanup_errors`.
"""

from __future__ import annotations

from collections.abc import Callable
import json
from pathlib import Path
import secrets
import socket
import tempfile
import time
from typing import Any

from .adb import SafeAdbClient
from .models import validate_test_package

LOOPBACK_HOST = "127.0.0.1"
MIN_TOKEN_LENGTH = 16


def generate_ephemeral_token() -> str:
    """Generate a cryptographically random 32-byte (64-hex-char) session token."""
    return secrets.token_hex(32)


def format_agent_switch_file(port: int, token: str) -> str:
    if isinstance(port, bool) or not (1024 <= port <= 65535):
        raise ValueError("PortMobile.Agent port must be between 1024 and 65535.")
    if len(token) < MIN_TOKEN_LENGTH or any(c.isspace() for c in token):
        raise ValueError(f"Agent token must be at least {MIN_TOKEN_LENGTH} non-whitespace characters.")
    return f"{port} {token}\n"


class AgentRpcClient:
    """Loopback-only synchronous line-delimited JSON-RPC client for PortMobile.Agent."""

    def __init__(
        self,
        *,
        host: str = LOOPBACK_HOST,
        port: int,
        token: str,
        timeout_s: float = 10.0,
    ) -> None:
        if host != LOOPBACK_HOST:
            raise ValueError(f"Security violation: PortMobile.Agent RPC must bind strictly to {LOOPBACK_HOST}, got '{host}'.")
        if isinstance(port, bool) or not (1024 <= port <= 65535):
            raise ValueError("Agent RPC port must be in 1024..65535.")
        if len(token) < MIN_TOKEN_LENGTH:
            raise ValueError(f"Agent RPC token must be at least {MIN_TOKEN_LENGTH} characters.")
        if timeout_s <= 0:
            raise ValueError("timeout_s must be positive.")
        self.host = host
        self.port = port
        self._token = token
        self.timeout_s = timeout_s

    def call(self, cmd: str, args: dict[str, Any] | None = None) -> dict[str, Any]:
        payload = {"token": self._token, "cmd": cmd, "args": args or {}}
        wire = (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")
        with socket.create_connection((self.host, self.port), timeout=self.timeout_s) as sock:
            sock.settimeout(self.timeout_s)
            sock.sendall(wire)
            chunks: list[bytes] = []
            while True:
                chunk = sock.recv(4096)
                if not chunk:
                    break
                chunks.append(chunk)
                if b"\n" in chunk:
                    break
        raw_line = b"".join(chunks).decode("utf-8", errors="replace").splitlines()
        if not raw_line:
            raise RuntimeError(f"PortMobile.Agent returned empty response for '{cmd}'.")
        parsed = json.loads(raw_line[0])
        if not isinstance(parsed, dict):
            raise RuntimeError(f"PortMobile.Agent returned non-object JSON for '{cmd}'.")
        return parsed

    def ping(self) -> dict[str, Any]:
        return self.call("ping")

    def state(self) -> dict[str, Any]:
        return self.call("state")

    def set_speed(self, speed: str | int) -> dict[str, Any]:
        return self.call("speed", {"speed": speed})

    def set_camera(self, x: int, z: int, zoom: float | None = None) -> dict[str, Any]:
        req: dict[str, Any] = {"x": x, "z": z}
        if zoom is not None:
            req["zoom"] = zoom
        return self.call("camera", req)

    def save_game(self, name: str) -> dict[str, Any]:
        if not name or "/" in name or "\\" in name or ".." in name:
            raise ValueError("Save name must be a plain basename without path separators.")
        return self.call("save", {"name": name})

    def wait_until_ready(
        self,
        *,
        expected_program: str | None = None,
        require_not_loading: bool = True,
        timeout_s: float = 90.0,
        poll_interval_s: float = 1.0,
        health_check: Callable[[], None] | None = None,
        sleep_fn: Callable[[float], None] = time.sleep,
        clock_fn: Callable[[], float] = time.monotonic,
    ) -> dict[str, Any]:
        """Poll `ping()` / `state()` until `PortMobile.Agent` is listening and reaches target state.

        Note: `adb forward` accepts TCP connections on the host before `PortMobile.Agent` binds on
        the phone (immediately closing the stream with empty EOF), so transient `OSError` / empty
        responses are retried up to `timeout_s` while invoking `health_check()` (thermal + PID) on
        every iteration.
        """
        if timeout_s <= 0:
            raise ValueError("timeout_s must be positive.")
        deadline = clock_fn() + timeout_s
        last_error = "Agent did not respond before timeout."
        while True:
            if health_check is not None:
                health_check()
            try:
                ping_resp = self.ping()
                if not ping_resp.get("ok"):
                    last_error = f"Agent ping rejected: {ping_resp.get('error', 'unknown')}"
                else:
                    prog = str(ping_resp.get("program", ""))
                    loading = bool(ping_resp.get("loading", False))
                    if (expected_program is None or prog == expected_program) and (not require_not_loading or not loading):
                        state_resp = self.state()
                        if state_resp.get("ok"):
                            return {"ok": True, "ping": ping_resp, "state": state_resp}
                        last_error = f"Agent state failed: {state_resp.get('error', 'unknown')}"
                    else:
                        last_error = f"Waiting for program={expected_program or '*'} not_loading={require_not_loading} (got program={prog}, loading={loading})"
            except (OSError, RuntimeError, ValueError) as exc:
                last_error = str(exc)

            now = clock_fn()
            if now >= deadline:
                return {"ok": False, "error": last_error}
            sleep_fn(min(max(0.05, poll_interval_s), max(0.0, deadline - now)))


class AgentSession:
    """Context manager that provisions temporary `agent.txt` + owned `adb forward` and ALWAYS cleans up."""

    def __init__(
        self,
        adb: SafeAdbClient,
        *,
        serial: str,
        package_id: str,
        local_port: int = 18765,
        remote_port: int = 18765,
        timeout_s: float = 10.0,
    ) -> None:
        self.adb = adb
        self.serial = serial
        self.package_id = validate_test_package(package_id)
        self.local_port = local_port
        self.remote_port = remote_port
        self.timeout_s = timeout_s
        self.remote_agent_file = f"/sdcard/Android/data/{self.package_id}/files/game/agent.txt"
        self.remote_agentcmd_file = f"/sdcard/Android/data/{self.package_id}/files/game/agentcmd.txt"
        self._token = generate_ephemeral_token()
        self._forward_active = False
        self._agent_file_pushed = False
        self.client: AgentRpcClient | None = None
        self.cleanup_errors: list[str] = []

    def __enter__(self) -> AgentRpcClient:
        content = format_agent_switch_file(self.remote_port, self._token)
        with tempfile.TemporaryDirectory(prefix="ca_agent_") as tmpdir:
            local_file = Path(tmpdir) / "agent.txt"
            local_file.write_text(content, encoding="utf-8")
            try:
                fwd_res = self.adb.forward_loopback_port(self.serial, self.local_port, self.remote_port)
                if fwd_res.returncode != 0:
                    raise RuntimeError(f"Failed to configure adb forward: {fwd_res.stderr.strip()}")
                self._forward_active = True

                push_res = self.adb.push_isolated_file(
                    self.serial, str(local_file), self.remote_agent_file, self.package_id
                )
                if push_res.returncode != 0:
                    raise RuntimeError(f"Failed to push temporary agent.txt: {push_res.stderr.strip()}")
                self._agent_file_pushed = True
            except BaseException:
                self.close()
                raise

        self.client = AgentRpcClient(
            host=LOOPBACK_HOST,
            port=self.local_port,
            token=self._token,
            timeout_s=self.timeout_s,
        )
        return self.client

    def close(self) -> None:
        """Best-effort teardown of every owned resource even if an earlier cleanup action fails."""
        if self._agent_file_pushed:
            for remote_target, label in (
                (self.remote_agent_file, "agent.txt"),
                (self.remote_agentcmd_file, "agentcmd.txt"),
            ):
                try:
                    res = self.adb.remove_isolated_file(self.serial, remote_target, self.package_id)
                    if getattr(res, "timed_out", False) or res.returncode != 0:
                        self.cleanup_errors.append(f"remove {label} failed (exit {res.returncode})")
                except BaseException as exc:  # noqa: BLE001
                    if isinstance(exc, KeyboardInterrupt):
                        self.cleanup_errors.append(f"remove {label} interrupted")
                    else:
                        self.cleanup_errors.append(f"remove {label} exception: {exc}")
            self._agent_file_pushed = False

        if self._forward_active:
            try:
                res = self.adb.remove_forward(self.serial, self.local_port)
                if getattr(res, "timed_out", False) or res.returncode != 0:
                    self.cleanup_errors.append(f"remove adb forward tcp:{self.local_port} failed (exit {res.returncode})")
            except BaseException as exc:  # noqa: BLE001
                if isinstance(exc, KeyboardInterrupt):
                    self.cleanup_errors.append(f"remove adb forward tcp:{self.local_port} interrupted")
                else:
                    self.cleanup_errors.append(f"remove adb forward tcp:{self.local_port} exception: {exc}")
            self._forward_active = False

        self.client = None

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.close()
