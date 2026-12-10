"""CA Device Lab — Safe local build, ADB telemetry, redaction, and baseline harness.

Designed for Milestone CA-002 (Reproducible Build and Performance Baseline):
- Keeps all proprietary game files, generated APKs, signing keystores, and raw private
  device logs strictly outside the tracked repository.
- Enforces side-by-side TEST_PACKAGE isolation so personal Port17 installations and
  saves (com.local.waylith.port) are never modified or cleared.
- Uses only Port17's built-in telemetry (PortMobile.Perf) and loopback-only (127.0.0.1)
  token-authenticated JSON-RPC (PortMobile.Agent) with guaranteed teardown.
- Treats missing local prerequisites or hardware as LOCAL_REQUIRED / BLOCKED rather than
  simulating or fabricating results.
"""

from __future__ import annotations

DEVICE_LAB_VERSION = "0.2.0"

__all__ = ["DEVICE_LAB_VERSION"]
