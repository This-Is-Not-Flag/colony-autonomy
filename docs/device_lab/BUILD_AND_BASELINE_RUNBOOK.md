# CA Device Lab — Reproducible Build, Smoke Test, and Android Baseline Runbook (`CA-002`)

This runbook documents the verified, clean-room, owner-controlled workflow for building **Port17** (`samilry/rimworld-android-port` pinned at `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`, tag `v2026.11.06`) as an isolated side-by-side test package (`TEST_PACKAGE`), staging the independent `ColonyAutonomy.SmokeTest` mod, running physical ARM64 Android baseline scenarios, and exporting redacted public-safe JSON reports validated against [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.1.0`).

---

## 1. Storage Isolation and Safety Invariants

- **External Lab Root (`CA_DEVICE_LAB_HOME`)**: Defaults to `../.ca-device-lab` (strictly **outside** the tracked Git repository). `tools/device_lab/models.py` fails closed if a lab root resolves inside the repository working tree.
  - `<LAB_HOME>/upstream/port17` — Pinned Port17 Git checkout (read-only upstream source; never modified).
  - `<LAB_HOME>/port17-deps` — Pinned official dependencies downloaded via Port17's `host/fetch-deps.sh`.
  - `<LAB_HOME>/keys/calab.keystore` — Local-only RSA-2048 signing key (password provided via `PORT17_KS_PASS` env var only; never written to disk or repo).
  - `<LAB_HOME>/staging/` — Built side-by-side test APK, build manifest, and compiled smoke mod output.
  - `<LAB_HOME>/private/<run_id>/` — Unredacted `logcat`, `perftest.txt`, and raw telemetry dumps (NEVER uploaded).
  - `<LAB_HOME>/public/` — Redacted, schema-validated, `scan_restricted.py`-verified public JSON summaries.
- **Side-by-Side Package Isolation**: All builds and device runs target `com.local.waylith.port.calab` (`TEST_LABEL="Port17 CA Lab"`). Any operation targeting the personal package `com.local.waylith.port` is **hard-refused** by `validate_test_package()` and `SafeAdbClient`.
- **No Unapproved Device Writes or System Mutations**: Device installs, file pushes, and app launches require `--authorize-device-writes`. Root (`su`), `settings put`, `setenforce`, `reboot`, `pm clear`, and personal package uninstalls are permanently blocked.
- **Thermal Protection**: Runs refuse to start above `34.0 °C` or `thermal_status > 0`, and abort immediately if Android thermal status reaches `>= 3` (`THERMAL_STATUS_SEVERE`) or battery temperature exceeds `43.0 °C`, preserving collected private evidence.

---

## 2. Step-by-Step Reproducible Local Build Recipe (Windows 10/11 x64)

### 2.1 Preflight and Upstream Pin Verification

```powershell
python -m tools.device_lab preflight --public-safe --json
python -m tools.device_lab verify-upstream --json
```

Verify that `upstream_port17.actual_commit_sha == 26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`, `actual_tree_sha == cac9fc9e338152a333279312db2eb4f2ab8a7318`, `dirty == false`, and `files_matched == 17/17`.

### 2.2 Required Local Inputs (Owner-Supplied, Never Uploaded)

1. Legally owned Steam **RimWorld 1.7** (Waylith, e.g., `1.7.4995`–`1.7.4998`):
   ```powershell
   $env:RIMWORLD_DIR = "<PATH_TO_STEAM_RIMWORLD_1_7>"
   ```
2. Steam Workshop **Harmony 1.7** (`2009463077/1.7/Assemblies/0Harmony.dll`):
   ```powershell
   $env:HARMONY_DLL = "<PATH_TO_WORKSHOP_294100>\2009463077\1.7\Assemblies\0Harmony.dll"
   ```
3. Pinned Port17 external dependencies (~2.5 GB official downloads verified by SHA-256 inside Port17's `host/fetch-deps.sh`):
   - Android NDK `r23b` (`23.1.7779620`) & `r27c` (`27.2.12479018`)
   - Android SDK `build-tools 34.0.0`, `platforms/android-34` (r2), `platform-tools 37.0.1`
   - Eclipse Temurin JDK `11.0.14.1+1`
   - `.NET 10.0.12` `Microsoft.NETCore.App.Runtime.android-arm64` + `Crossgen2.win-x64`
   - Roslyn `4.11.0`, `Mono.Cecil 0.11.6`, `ilspycmd 9.1.0.7988`, NuGet libraries, native sources, KTX `4.4.0`, Slang `2026.19`, Noto Emoji `3.002`

   Run once in Git Bash with owner authorization:
   ```bash
   export DEPS_DIR="/c/workspace/.ca-device-lab/port17-deps"
   cd /c/workspace/.ca-device-lab/upstream/port17
   bash host/fetch-deps.sh
   ```

### 2.3 Dry-Run and Actual Isolated Side-by-Side APK Build

```powershell
# 1. Inspect exact 9-step build graph without executing writes:
python -m tools.device_lab build --dry-run --json

# 2. Set ephemeral signing password interactively in current shell only (never commit or log):
# Set-Item -Path Env:PORT17_KS_PASS -Value (Read-Host -MaskInput "Signing password")
python -m tools.device_lab build --test-package com.local.waylith.port.calab --json
```

Exact Port17 9-step build graph executed against pinned `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`:
1. `bash patch/build.sh`
2. `bash hooks/build.sh`
3. `bash host/stage.sh build`
4. `bash mobile/build.sh`
5. `bash workshop/build.sh`
6. `bash setup/build.sh`
7. `bash host/corelib.sh`
8. `bash native/build.sh`
9. `PAYLOAD=port TEST_PACKAGE=com.local.waylith.port.calab TEST_LABEL="Port17 CA Lab" bash host/build.sh`

Outputs staged outside tracked repo:
- `<LAB_HOME>/staging/com.local.waylith.port.calab-port17-tester.apk`
- `<LAB_HOME>/staging/com.local.waylith.port.calab-build-manifest.json` (contains command exit codes, input digests, and output APK SHA-256)

---

## 3. Independent Smoke Test Mod Staging (`mods/ColonyAutonomy.SmokeTest/`)

```powershell
python -m tools.device_lab stage-smoke-mod --dry-run --json
python -m tools.device_lab stage-smoke-mod --rimworld-dir "$env:RIMWORLD_DIR" --json
```

Staged output (`<LAB_HOME>/staging/mods/ColonyAutonomy.SmokeTest/`) contains only `About/About.xml` and the clean-room `1.7/Assemblies/ColonyAutonomy.SmokeTest.dll` (zero proprietary reference DLLs copied).

---

## 4. Physical Android Device Discovery, Smoke Test, and Controlled Baseline

### 4.1 Read-Only Hardware & Driver Audit

```powershell
python -m tools.device_lab discover-devices --json
```

Verifies `arm64-v8a` ABI, Android API >= 26, RAM, free storage >= 3,072 MiB, Vulkan version, GPU/driver string, thermal state, and flags `BLK-GPU-MALI-01` if a MediaTek Dimensity 9300+ / Mali-G720 device is attached.

### 4.2 Stock Unmodified Smoke Test and Candidate Mod Smoke Test

```powershell
# Dry-run first
python -m tools.device_lab smoke --dry-run --json

# Authorized isolated run (stock baseline)
python -m tools.device_lab smoke --serial <SERIAL> --apk "<LAB_HOME>\staging\com.local.waylith.port.calab-port17-tester.apk" --authorize-device-writes --json

# Separate candidate run with ColonyAutonomy.SmokeTest enabled
python -m tools.device_lab smoke --serial <SERIAL> --with-smoke-mod --authorize-device-writes --json
```

### 4.3 Controlled Reproducible Baseline Runs (3 / 10 / 30 / 50 / 100 Pawns)

Per [`docs/performance/BENCHMARK_PROTOCOL.md`](../performance/BENCHMARK_PROTOCOL.md):
- Target tiers: `3`, `10`, `30`, `50`, `100` pawns on locally generated owned RimWorld 1.7 saves.
- Target protocol: `3` repeats per configuration, `30 s` warm-up (`TieredPGO` promotion), `120 s` measurement window (`24` five-second `PortMobile.Perf` intervals), `3x` speed (`360` nominal target TPS), `60` FPS cap, cooldown between runs to `<= 34.0 °C` and `thermal_status == 0`.
- Vulkan timing source validation: `CA Device Lab` probes `dumpsys gfxinfo <pkg> framestats` and records `gfxinfo_probe.supported == false` if Vulkan `NativeActivity` emits empty `PROFILEDATA`, using `PortMobile.Perf` `frameTimes` as authoritative.
- Unmeasured metrics (`frame_time_ms.p95`, `spike_count_over_33ms/50ms`, `tick_duration_ms`, `gc.max_pause_ms`, `gpu_usage_pct`, USB-powered `battery_drain_mah`, and baseline-only `ai_budget`) are recorded as explicit `null` with documented reasons.

```powershell
python -m tools.device_lab benchmark --dry-run --tier 10 --repeats 3 --json
python -m tools.device_lab benchmark --serial <SERIAL> --tier 10 --save-name ca002_baseline_10p --repeats 3 --warmup 30 --duration 120 --authorize-device-writes --json
```

### 4.4 Redaction and Public-Safe Export

```powershell
python -m tools.device_lab redact-report --bundle-dir "<LAB_HOME>\private\<run_id>" --metadata "<LAB_HOME>\private\<run_id>\meta.json" --output "<LAB_HOME>\public\<run_id>.benchmark.json" --json
```

Every exported JSON is automatically validated against `schemas/benchmark-report.schema.json` (`v1.1.0`) and scanned by `tools/scan_restricted.py` before being written.

---

## 5. Safe Recovery and Cleanup

If a run is interrupted, times out, or aborts due to thermal limits, run:

```powershell
python -m tools.device_lab cleanup --dry-run --json
python -m tools.device_lab cleanup --serial <SERIAL> --test-package com.local.waylith.port.calab --authorize-device-writes --json
```

This removes only temporary `<ext>/game/{agent,agentcmd,perftest,perfcmd}.txt` inside `com.local.waylith.port.calab` and removes `adb forward` rules, leaving personal packages and saves completely untouched.
