"""Bounded subprocess execution with per-command timeout and clean cancellation."""

from __future__ import annotations

from collections.abc import Mapping, Sequence
import os
from pathlib import Path
import signal
import subprocess
import time
from typing import Protocol

from .models import CommandResult, DEFAULT_COMMAND_TIMEOUT_S


class CommandRunner(Protocol):
    """Injectable subprocess runner protocol for deterministic testing."""

    def run(
        self,
        cmd: Sequence[str],
        *,
        timeout: float = DEFAULT_COMMAND_TIMEOUT_S,
        cwd: Path | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult: ...


def _terminate_process_tree(proc: subprocess.Popen[str]) -> None:
    """Terminate a timed-out or cancelled child process cleanly across Windows and POSIX."""
    if proc.poll() is not None:
        return
    try:
        if os.name == "nt":
            proc.terminate()
        else:
            os.killpg(os.getpgid(proc.pid), signal.SIGTERM)
    except OSError:
        pass
    try:
        proc.wait(timeout=3.0)
        return
    except subprocess.TimeoutExpired:
        pass
    try:
        if os.name == "nt":
            proc.kill()
        else:
            os.killpg(os.getpgid(proc.pid), signal.SIGKILL)
    except OSError:
        pass
    try:
        proc.wait(timeout=3.0)
    except subprocess.TimeoutExpired:
        pass


class SubprocessRunner:
    """Default safe subprocess runner enforcing timeouts and clean cancellation."""

    def run(
        self,
        cmd: Sequence[str],
        *,
        timeout: float = DEFAULT_COMMAND_TIMEOUT_S,
        cwd: Path | None = None,
        env: Mapping[str, str] | None = None,
    ) -> CommandResult:
        if timeout <= 0:
            raise ValueError("timeout must be a positive number of seconds.")
        cmd_list = [str(part) for part in cmd]
        started = time.monotonic()
        popen_kwargs: dict[str, object] = {
            "stdout": subprocess.PIPE,
            "stderr": subprocess.PIPE,
            "text": True,
            "encoding": "utf-8",
            "errors": "replace",
            "cwd": str(cwd) if cwd is not None else None,
            "env": dict(env) if env is not None else None,
        }
        if os.name != "nt":
            popen_kwargs["start_new_session"] = True

        try:
            proc = subprocess.Popen(cmd_list, **popen_kwargs)  # type: ignore[arg-type]
        except OSError as exc:
            return CommandResult(
                command=cmd_list,
                returncode=127,
                stdout="",
                stderr=f"Failed to launch command: {exc}",
                duration_s=round(time.monotonic() - started, 4),
            )

        try:
            stdout, stderr = proc.communicate(timeout=timeout)
            return CommandResult(
                command=cmd_list,
                returncode=proc.returncode if proc.returncode is not None else 1,
                stdout=stdout or "",
                stderr=stderr or "",
                duration_s=round(time.monotonic() - started, 4),
            )
        except subprocess.TimeoutExpired as exc:
            _terminate_process_tree(proc)
            out_tail = exc.stdout.decode("utf-8", errors="replace") if isinstance(exc.stdout, bytes) else (exc.stdout or "")
            err_tail = exc.stderr.decode("utf-8", errors="replace") if isinstance(exc.stderr, bytes) else (exc.stderr or "")
            return CommandResult(
                command=cmd_list,
                returncode=124,
                stdout=out_tail,
                stderr=(err_tail + f"\nCommand timed out after {timeout:.1f}s.").strip(),
                duration_s=round(time.monotonic() - started, 4),
                timed_out=True,
            )
        except KeyboardInterrupt:
            _terminate_process_tree(proc)
            return CommandResult(
                command=cmd_list,
                returncode=130,
                stdout="",
                stderr="Command cancelled by interrupt.",
                duration_s=round(time.monotonic() - started, 4),
                cancelled=True,
            )
