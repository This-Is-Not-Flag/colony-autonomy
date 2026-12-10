"""Loopback-only, token-authenticated JSON-RPC client for Port17's PortMobile.Agent.

Protocol verified against pinned Port17 `mobile/Agent.cs` (commit 26f3d587...):
- Switch file: `<ext>/game/agent.txt` containing `<port> <token>` (token length >= 16).
- Transport: `127.0.0.1` loopback TCP only via `adb forward`.
- Framing: one UTF-8 JSON object per newline:
  Request:  {"token":"<hex>","cmd":"<name>","args":{...}}\n
  Response: {"ok":true,...}\n or {"ok":false,"error":"..."}\n
- Teardown: `AgentSession` always removes `<ext>/game/agent.txt` and `adb forward` in `finally`.
"""

from __future__ import annotations

import json
from pathlib import Path
import secrets
import socket
import tempfile
from typing import Any

from .adb import SafeAdbClient
from .models import validate_test_package

LOOPBACK_HOST = "127.0.0.1"
MIN_TOKEN_LENGTH = 16


def generate_ephemeral_token() -> str:
    """Generate a cryptographically random 32-byte (64-hex-char) session token."""
    return secrets.token_hex(32)


def format_agent_switch_file(port: int, token: str) -> str:
    if not (1024 <= port <= 65535):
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
        if not (1024 <= port <= 65535):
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


class AgentSession:
    """Context manager that provisions temporary agent.txt + adb forward and ALWAYS cleans up."""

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
                push_res = self.adb.push_isolated_file(
                    self.serial, str(local_file), self.remote_agent_file, self.package_id
                )
                if push_res.returncode != 0:
                    raise RuntimeError(f"Failed to push temporary agent.txt: {push_res.stderr.strip()}")
                self._agent_file_pushed = True

                fwd_res = self.adb.forward_loopback_port(self.serial, self.local_port, self.remote_port)
                if fwd_res.returncode != 0:
                    raise RuntimeError(f"Failed to configure adb forward: {fwd_res.stderr.strip()}")
                self._forward_active = True
            except Exception:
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
        """Always remove remote agent.txt and adb forward rule; never leak ephemeral tokens."""
        if self._agent_file_pushed:
            try:
                res = self.adb.remove_isolated_file(self.serial, self.remote_agent_file, self.package_id)
                if res.returncode != 0:
                    self.cleanup_errors.append(f"remove agent.txt failed (exit {res.returncode})")
            except Exception as exc:  # noqa: BLE001
                self.cleanup_errors.append(f"remove agent.txt exception: {exc}")
            self._agent_file_pushed = False
        if self._forward_active:
            try:
                res = self.adb.remove_forward(self.serial, self.local_port)
                if res.returncode != 0:
                    self.cleanup_errors.append(f"remove adb forward failed (exit {res.returncode})")
            except Exception as exc:  # noqa: BLE001
                self.cleanup_errors.append(f"remove adb forward exception: {exc}")
            self._forward_active = False
        self.client = None

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.close()
