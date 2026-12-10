# CA Device Lab — Architecture and Operational Specification (`CA-001`)

> [!IMPORTANT]
> **Implementation Status in CA-001**: **`SPECIFICATION ONLY` (`NOT_TESTED` / Not Yet Implemented)**.
> Per CA-001 Section 13, this document defines the engineering architecture, safety invariants, Port17 integration hooks, and redaction pipeline for `CA Device Lab` to be implemented starting in `CA-002`. No claim of implementation or physical-device qualification is made in `CA-001`.

---

## 1. Purpose and Design Goals

**CA Device Lab** is a local, owner-controlled command-line engineering harness that runs on the project owner's workstation (where legally purchased RimWorld 1.7 files and a USB-connected ARM64 Android device reside). Its purpose is to:

1. Reduce the owner's manual testing burden to **a single, auditable CLI invocation per approved revision**.
2. Produce deterministic, redacted, schema-validated physical Android performance and crash evidence (`LOCAL_VERIFIED`) that Remote Agents and the ChatGPT architectural coordinator can analyze directly on GitHub.
3. Enforce strict safety guardrails protecting the owner's personal game saves, signing keys, Android device settings, and personal privacy.

---

## 2. End-to-End Architecture

```mermaid
sequenceDiagram
    autonumber
    actor Owner as Project Owner (Local PC)
    participant Lab as CA Device Lab CLI
    participant Port as Local Port17 Checkout (Pinned SHA)
    participant ADB as Android Device (ARM64 via ADB)
    participant Agent as PortMobile.Perf & PortMobile.Agent (127.0.0.1)
    participant Redact as Redactor & Schema Validator

    Owner->>Lab: ca-device-lab run --rev <commit> --suite controlled-baseline
    Lab->>Lab: Verify CA git commit & upstream/port17.lock.json SHA-256 digests
    Lab->>Lab: Preflight local toolchain & RIMWORLD_DIR / 0Harmony.dll (check_env.py)
    Lab->>Port: Build/stage side-by-side TEST_PACKAGE APK + ColonyAutonomy mod DLLs
    Lab->>ADB: Verify connected arm64-v8a device, thermal start <= threshold, free storage
    Lab->>ADB: Install TEST_PACKAGE APK (isolated from personal Port17 saves!)
    Lab->>ADB: Provision benchmark fixture save, perftest.txt, ephemeral 127.0.0.1 agent.txt
    Lab->>Agent: Start scenario, warm up, sample Perf logs + dumpsys meminfo/gfxinfo/thermal
    Agent-->>Lab: Structured 5s intervals (FPS, TPS, p50/p99, CPU clocks, GC, allocs) + crash check
    Lab->>ADB: Remove agent.txt & perftest.txt, pull private logs to .device-lab/private/
    Lab->>Redact: Strip serials, usernames, local paths, IPs; emit benchmark-report.schema.json
    Redact-->>Owner: Public-safe JSON summary + regression diff (ready for GitHub PR)
```

---

## 3. Core Functional Modules (Planned for `CA-002`)

### 3.1 Revision & Source Integrity Verifier (`device_lab/integrity.py`)
- Fetches only explicitly specified commit SHAs of `colony-autonomy` and `samilry/rimworld-android-port`.
- Verifies that the local Port17 checkout matches `pinned_commit_sha` (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`) and every file hash in [`upstream/port17.lock.json`](../../upstream/port17.lock.json) before executing any build script.
- Refuses to build dirty/untrusted upstream trees unless `--allow-local-dirty` is explicitly passed by the owner for local debugging (which automatically marks the resulting report unusable for official `LOCAL_VERIFIED` PR acceptance).

### 3.2 Toolchain & Authorized Game Input Discovery (`device_lab/preflight.py`)
- Wraps [`tools/check_env.py --mode local`](../../tools/check_env.py) to verify Windows Git Bash / `.NET 8` / `.NET 10` / Node.js / VS 2022 (for initial Slang build) / NDK `r23b` & `r27c` / SDK `android-34`.
- Verifies presence and version (`Version.txt`, e.g., `1.7.4995` or `1.7.4998`) of legally owned `RIMWORLD_DIR` and Workshop `0Harmony.dll` (`2009463077/1.7/Assemblies/0Harmony.dll`), recording cryptographic hashes of input versions **without copying or exporting any game binary outside the local machine**.

### 3.3 Side-by-Side Safe Package Builder (`device_lab/builder.py`)
- **Critical Save-Protection Mechanism**: Port17's `host/build.sh` natively supports building a **side-by-side test package (`TEST_PACKAGE`)** with its own Android package name and `FilesProvider` authority (`host/AndroidManifest.xml` line 82, `docs/OVERVIEW.en.md` line 45).
- `CA Device Lab` must build and install **exclusively under a dedicated test package ID** (e.g., `com.local.waylith.port.calab`) signed with a local-only lab keystore (`.device-lab/keys/calab.keystore`), so automated installs, game staging, save loads, and clean-state resets **never touch, overwrite, or delete the owner's personal `com.local.waylith.port` installation or personal RimWorld saves**.

### 3.4 Benchmark Orchestrator Leveraging Source-Inspected Port17 Hooks (`device_lab/runner.py`)
Rather than inventing fragile screen-scraping scripts, `CA Device Lab` targets two `[SOURCE-INSPECTED]` mechanisms in Port17 (`LOCAL_REQUIRED` verification in `CA-002`):

1. **`PortMobile.Perf` (`<game>/perftest.txt` & `<game>/perfcmd.txt`)**:
   - Pre-populates `perftest.txt` (`load <fixture_save>`, `speed 3`, `camera <zoom> <x> <z>`, `interval 5`).
   - `[SOURCE-INSPECTED]` `PortMobile.Perf.ApplyScene()` (`mobile/Perf.cs:166–183`) positions the camera identically, disables random storyteller incidents (`DebugSettings.enableStoryteller = false`) and random mental breaks (`DebugSettings.enableRandomMentalStates = false`) for **Controlled Overhead Benchmarks**, and emits `[mobile] perf:` log lines every 5 seconds with swapchain FPS, wall-clock TPS, frame median/p99/longest, main/render thread CPU% and core clock (`cur/max MHz`), Gen0/1/2 counts, GC pause ms, allocation rate (`MB/s`), and Gen0/promoted bytes.
   - For **Divergent Autonomous Gameplay Scenarios**, `CA Device Lab` keeps storyteller mechanics enabled via Colony Autonomy's own scenario runner rather than `Perf.ApplyScene`'s storyteller lock.
2. **`PortMobile.Agent` (`<game>/agent.txt`)**:
   - Provisions `<game>/agent.txt` containing `<loopback_port> <32_byte_random_hex_token>`, forwards `adb forward tcp:<local> tcp:<loopback_port>`, and sends authenticated JSON lines (`{"token":"...","cmd":"...","args":{...}}`) to `127.0.0.1` to query UI/game state, toggle Colony Autonomy profiles, execute **post-run save write + reload round-trip integrity verification** (`save_corruption_count` & `save_roundtrip_verified`), measure save/load latency, and confirm clean shutdown.
   - Immediately deletes `<game>/agent.txt` and removes `adb forward` in a `finally` teardown block.
3. **Android System Telemetry Collectors & Vulkan Frame-Timing Caveat**:
   - **Authoritative Vulkan frame timing**: `PortMobile.Perf` in-process swapchain `frameTimes` (extended in `CA-002` to emit `p95` and `>33ms`/`>50ms` spike counts) and optional Perfetto `SurfaceFlinger` frame timelines (`android.surfaceflinger.frametimeline`). Note: `adb shell dumpsys gfxinfo <pkg> framestats` instruments Android `hwui` `View` pipelines and may return empty `PROFILEDATA` on `NativeActivity` Vulkan swapchains; `CA Device Lab` must probe and verify non-empty swapchain correlation on the target device before using `gfxinfo`.
   - `adb shell dumpsys meminfo <pkg>` (Android Total PSS — mandatory comparator metric for Android steady-state memory delta, plus Native Heap and Vulkan/Graphics memory).
   - `adb shell dumpsys thermalservice` & `/sys/class/thermal/thermal_zone*/temp` + unplugged Wi-Fi ADB `BatteryManager` charge counter delta (`µAh`; left explicitly `null` when USB-powered).
   - Crash/ANR & artifact provenance checks: APK SHA-256 (`artifact_sha256`), private raw log bundle SHA-256 (`raw_log_bundle_sha256`), `<ext>/logs/stderr.txt`, `Diagnostics` summary, and `dumpsys activity exit-info` (`REASON_CRASH`, `REASON_CRASH_NATIVE`, `REASON_ANR`).
   - Optional deep profiling mode (`--profile simpleperf` or `--profile perfetto`): stores traces strictly in `.device-lab/private/`.

---

## 4. Privacy Redaction and Public/Private Artifact Separation

### 4.1 Directory Separation (Git-Ignored Local Storage vs. Publishable Summaries)

- **Private Local Storage (`.device-lab/private/<run_id>/` — strictly `.gitignore`d, NEVER uploaded)**:
  - Raw `logcat` streams, `stderr.txt`, native tombstones, `memdump-*.txt` managed heap walks, Perfetto `.pftrace` files, `simpleperf` stacks, screenshots, and `.rws` benchmark saves.
- **Publishable Public-Safe Output (`.device-lab/public/<run_id>.benchmark.json`)**:
  - Validated against [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) AND scanned by [`tools/scan_restricted.py`](../../tools/scan_restricted.py) before export.

### 4.2 Mandatory Redaction Rules (`redaction_applied: true`)
Before writing any file to `.device-lab/public/`, the redactor strips or hashes:
1. **ADB Device Serial Numbers & USB IDs** → replaced with salted SHA-256 short device alias (`device-a1b2c3`).
2. **Host Filesystem Usernames & Paths** (`C:\Users\<name>\...`, `/home/<name>/...`) → normalized to `<RIMWORLD_DIR>`, `<WORKSHOP_DIR>`, `<LAB_ROOT>`.
3. **Android Build Fingerprint Personal/Carrier Tokens, Wi-Fi SSIDs, IP/MAC Addresses, Account Names, Steam IDs** → stripped; only public hardware/OS fields (`ro.product.model`, SoC model, RAM tier, Android release version, Vulkan driver version string) are retained.
4. **Save Identity** → recorded as SHA-256 content hash (`save_id_hash`) + synthetic scenario slug rather than personal save filenames.

---

## 5. Safety Invariants and Feasible Automation Levels

### 5.1 Non-Negotiable Safety Guardrails
- **No silent destructive actions**: Never uninstall existing packages, clear user data of `com.local.waylith.port`, reboot the phone, change system settings (`settings put ...`), toggle Wi-Fi/airplane mode, or modify SELinux/root state without explicit interactive owner confirmation.
- **Thermal protection**: Abort or pause cooldown between runs if battery temperature exceeds `43 °C` or Android thermal status reaches `THERMAL_STATUS_SEVERE` (`>= 3`).

### 5.2 Planned Phased Automation Levels
- **Level 1 (`CA-002` Target — Owner-Triggered Single-Command Run)**: Owner plugs in phone, runs `python3 tools/device_lab/cli.py run ...`, approves package install if prompted by Android OS, and receives a validated public-safe JSON report + markdown table.
- **Level 2 (`CA-003` / `CA-006` — Automated A/B Regression Comparison)**: Single CLI invocation runs `N` interleaved `baseline` vs `candidate` trials (`A-B-A-B` order to neutralize slow thermal drift), computes median/IQR deltas, and flags `> 5%` TPS or `> 50 MiB` memory regressions automatically.
- **Level 3 (Optional Future — Local Self-Hosted Runner Queue)**: Never connected directly to untrusted public PR triggers (to prevent arbitrary PR code execution on the owner's PC); may optionally poll only owner-signed tags if desired after `CA-012`.
