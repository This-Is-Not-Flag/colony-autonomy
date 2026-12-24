# CA Device Lab — Reproducible Build, Smoke Test, and Android Baseline Runbook (`CA-002`)

This runbook documents the verified, clean-room, owner-controlled workflow for building **Port17** (`samilry/rimworld-android-port` candidate pin `31b10332317715a8a833607f5035fece81f84f32`, tree `33f01badee90c6177083968790c3478b609c7c70`, tag `v2026.12.05`, audited in [`docs/research/PORT17_5028_COMPATIBILITY_AUDIT.md`](../research/PORT17_5028_COMPATIBILITY_AUDIT.md)) as an isolated side-by-side test package (`TEST_PACKAGE`), verifying APK manifest and signing identity before installation, running stock and `ColonyAutonomy.SmokeTest` save/load round-trip smoke tests, executing physical ARM64 Android baseline scenarios, and exporting evidence-bound public-safe JSON reports validated against [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.1.0`).

---

## 1. Storage Isolation and Safety Invariants

- **External Lab Root (`CA_DEVICE_LAB_HOME`)**: Defaults to `../.ca-device-lab` (strictly **outside** the tracked Git repository). `tools/device_lab/models.py` fails closed if a lab root resolves inside the repository working tree.
  - `<LAB_HOME>/upstream/port17` — Pinned Port17 Git checkout (`31b10332317715a8a833607f5035fece81f84f32`, read-only upstream source; never dirtied even temporarily after build completion).
  - `<LAB_HOME>/port17-deps` — Pinned official dependencies downloaded via Port17's `host/fetch-deps.sh` (`~2.5 GB` download, `~9 GB` unpacked).
  - `<LAB_HOME>/keys/calab.keystore` — Dedicated local-only lab signing keystore (never auto-created unless `--authorize-key-creation` is explicitly passed; password provided via `PORT17_KS_PASS` env var only).
  - `<LAB_HOME>/staging/` — Built side-by-side test APK, `<pkg>-build-manifest.json` (recording verified manifest package ID, `apk_sha256`, `signing_cert_sha256`, and `modprep_rules_version: 16`), and compiled smoke mod output.
  - `<LAB_HOME>/state/owned_forwards.json` — Persisted ownership ledger for non-rebinding loopback `adb forward` mappings.
  - `<LAB_HOME>/private/<run_id>/` — Private PID-scoped `logcat`, `captured_evidence.json`, `perftest.txt`, `mobile.txt`, and raw telemetry dumps (NEVER uploaded).
  - `<LAB_HOME>/public/` — Redacted, evidence-bound, schema-validated, `scan_restricted.py`-verified public JSON summaries.
- **Dedicated Lab Package & Pre-Install APK Verification**: All builds, installs, and device writes are restricted strictly to `com.local.waylith.port.calab` (or `com.local.waylith.port.calab.<suffix>`). Personal packages (`com.local.waylith.port`, `com.local.waylith.porttest`) and all third-party packages are hard-refused. Before `adb install`, `tools/device_lab/apk_verify.py` inspects the APK's compiled binary `AndroidManifest.xml`, verifies `apk_sha256`, and verifies the APK Signature Scheme v2/v3 X.509 certificate SHA-256 against the trusted lab build manifest.
- **Typed Read-Only ADB & Symlink-Safe Path Confinement**: `SafeAdbClient` exposes no generic shell execution, rejects CLI option injection and Android emulators, normalizes all remote paths under `/sdcard/Android/data/com.local.waylith.port.calab/files/`, verifies `test -L` and `realpath -m` confinement on-device before any file operation, and restricts file removal strictly to owned temporary lab files and `ca_lab_<slug>.rws` lab saves.
- **Fail-Closed Thermal Protection**: Missing, empty, or out-of-bounds `thermalservice` or battery sensor readings fail closed immediately. Non-relaxable safety ceilings (`max_start_temp_c <= 34.0 °C` with `thermal_status == 0`; active abort on `thermal_status >= 3` or `battery_temp_celsius > 43.0 °C`) stop the owned lab process and execute multi-resource cleanup across every owned file and forward.

---

## 2. Step-by-Step Reproducible Local Build Recipe (Windows 10/11 x64)

### 2.1 Preflight and Upstream Pin Verification

```powershell
python -m tools.device_lab preflight --public-safe --json
python -m tools.device_lab verify-upstream --json
```

Verify that `actual_commit_sha == 31b10332317715a8a833607f5035fece81f84f32`, `actual_tree_sha == 33f01badee90c6177083968790c3478b609c7c70`, `dirty == false`, and `files_matched == 25/25`.

### 2.2 Required Local Inputs (Owner-Supplied, Never Uploaded)

1. Verified, legally acquired local **RimWorld 1.7.5028+** installation directory (e.g., official release `1.7.5028 rev893`, containing `Version.txt`, `Assembly-CSharp.dll`, `Waylith.dll`, `Waylith.Windowing.dll`, and `UnityStubs.dll` — **never** an unverified archive file):
   ```powershell
   $env:RIMWORLD_DIR = "<PATH_TO_VERIFIED_RIMWORLD_1_7_5028>"
   ```
2. Steam Workshop **Harmony 1.7** (`3.0.4`, `2009463077/1.7/Assemblies/0Harmony.dll`):
   ```powershell
   $env:HARMONY_DLL = "<PATH_TO_WORKSHOP_294100>\2009463077\1.7\Assemblies\0Harmony.dll"
   ```
3. Pinned Port17 external dependencies (`~2.5 GB` compressed SHA-256-verified official downloads, `~9 GB` unpacked in `DEPS_DIR`, `~13–14.5 GB` total build workspace):
   - Android NDK `r23b` (`23.1.7779620`) & `r27c` (`27.2.12479018`)
   - Android SDK `build-tools 34.0.0`, `platforms/android-34` (r2), `platform-tools 37.0.1`
   - Eclipse Temurin JDK `11.0.14.1+1`
   - `.NET 10.0.12` `Microsoft.NETCore.App.Runtime.android-arm64` + `Crossgen2.win-x64`
   - Roslyn `4.11.0`, `Mono.Cecil 0.11.6`, `ilspycmd 9.1.0.7988`, NuGet libraries, KTX `4.4.0`, Slang `2026.19`, Noto Emoji `3.002`

   Run once in Git Bash **only after explicit owner authorization**:
   ```bash
   export DEPS_DIR="/c/workspace/.ca-device-lab/port17-deps"
   cd /c/workspace/.ca-device-lab/upstream/port17
   bash host/fetch-deps.sh
   ```

### 2.3 Dry-Run and Actual Isolated Side-by-Side APK Build (10-Step Pipeline)

```powershell
# 1. Inspect exact 10-step build graph without executing writes:
python -m tools.device_lab build --dry-run --json

# 2. Set ephemeral signing password interactively in current shell only (never commit or log),
#    passing --authorize-key-creation on initial lab keystore creation if authorized by owner:
python -m tools.device_lab build --test-package com.local.waylith.port.calab --authorize-key-creation --json
```

Exact Port17 10-step build graph executed against pinned `31b10332317715a8a833607f5035fece81f84f32` (`v2026.12.05`):
1. `bash patch/build.sh` (`ModPrep` rules `v16`)
2. `bash hooks/build.sh` (`PortHooks.dll` including `WaylithClr` & `FieldInjection`)
3. `bash host/stage.sh build`
4. `bash windowing/build.sh` (`PortWindowing.dll` `Waylith.Windowing` adapter over `libglfw.so`)
5. `bash mobile/build.sh` (`PortMobile.dll` including `KeptSetUse`, `PortTools`, `Perf`, `Agent`)
6. `bash workshop/build.sh`
7. `bash setup/build.sh`
8. `bash host/corelib.sh`
9. `bash native/build.sh`
10. `PAYLOAD=port TEST_PACKAGE=com.local.waylith.port.calab TEST_LABEL="Port17 CA Lab" bash host/build.sh`

Outputs staged outside tracked repo:
- `<LAB_HOME>/staging/com.local.waylith.port.calab-port17-tester.apk`
- `<LAB_HOME>/staging/com.local.waylith.port.calab-build-manifest.json` (verified `manifest_package_verified`, `apk_sha256`, `signing_cert_sha256`, `modprep_rules_version: 16`, and input digests)

---

## 3. Independent Smoke Test Mod Staging (`mods/ColonyAutonomy.SmokeTest/`)

```powershell
python -m tools.device_lab stage-smoke-mod --dry-run --json
python -m tools.device_lab stage-smoke-mod --rimworld-dir "$env:RIMWORLD_DIR" --json
```

Staged output (`<LAB_HOME>/staging/mods/ColonyAutonomy.SmokeTest/`) contains only `About/About.xml` and the clean-room `1.7/Assemblies/ColonyAutonomy.SmokeTest.dll` (zero proprietary reference DLLs copied).

---

## 4. Physical Android Device Discovery, Smoke Test, and Controlled Baseline

### 4.1 Read-Only Hardware, Emulator, Thermal & Driver Audit

```powershell
python -m tools.device_lab discover-devices --json
```

Verifies physical (non-emulator) `arm64-v8a` hardware, Android API >= 26, measured RAM, free storage >= 3,072 MiB, Vulkan version, GPU/driver string, live `thermalservice` + battery temperature sensors, and flags `BLK-GPU-MALI-01` if a MediaTek Dimensity 9300+ / Mali-G720 device is attached.

### 4.2 Stock Unmodified Smoke Test and Candidate Mod Smoke Test (Save/Load Round-Trip)

Both workflows stage `agent.txt` and `perftest.txt` **before** launching `MainActivity`, verify `ProgramState.Entry`, load an isolated `ca_lab_*.rws` seed save into `Playing`, write a round-trip `ca_lab_smoke_roundtrip.rws` save, verify `<savegame>` XML integrity, return to the main menu (`menu=1`), reload the written save, verify PID-scoped markers (`0` smoke markers in stock mode; `loaded` + `>= 2` `game_finalize_init` markers in `--with-smoke-mod` mode), and verify PID-scoped `exit-info` (`0` crashes, `0` ANRs):

```powershell
# Dry-run first
python -m tools.device_lab smoke --dry-run --json

# Authorized isolated run (stock unmodified baseline)
python -m tools.device_lab smoke --serial <SERIAL> --apk "<LAB_HOME>\staging\com.local.waylith.port.calab-port17-tester.apk" --seed-save-file "<LAB_HOME>\fixtures\ca_lab_smoke_seed.rws" --authorize-device-writes --json

# Authorized isolated run with compiled ColonyAutonomy.SmokeTest staged & verified
python -m tools.device_lab smoke --serial <SERIAL> --with-smoke-mod --seed-save-file "<LAB_HOME>\fixtures\ca_lab_smoke_seed.rws" --authorize-device-writes --json
```

### 4.3 Controlled Multi-Repeat Baseline Runs (`3, 10, 30, 50, 100` Colonists)

Per [`docs/performance/BENCHMARK_PROTOCOL.md`](../performance/BENCHMARK_PROTOCOL.md) and [`docs/performance/ANDROID_BASELINE_ENGINEERING_PLAN.md`](../performance/ANDROID_BASELINE_ENGINEERING_PLAN.md):
- Target tiers: `3`, `10`, `30`, `50`, `100` colonists using isolated `ca_lab_baseline_<tier>p.rws` saves.
- Multi-repeat protocol: `3` repeats per tier, polling inter-repeat cooldown until `battery_temp_celsius <= 34.0 °C` and `thermal_status == 0`; staging both `mobile.txt` (`frameRate=60`, `schedule=0`) and `perftest.txt` pre-launch; separating scene-readiness wait (`[mobile] perf: scene set`) from `30 s` warm-up + `120 s` steady-state window; capturing `dumpsys meminfo <pid>` and `gfxinfo` **while the game process is still alive before `force-stop`**; and writing `captured_evidence.json` per repeat.
- Statistical honesty: across multiple 5-second `PortMobile.Perf` intervals, pooled per-frame `p50`/`p99` remain `null` (because medians of 5s interval percentiles are not pooled frame percentiles), `frame_time_ms.max` records the exact global maximum frame time, and the labeled 5-second interval summary is preserved in `notes`.

```powershell
python -m tools.device_lab benchmark --dry-run --tier 10 --repeats 3 --json
python -m tools.device_lab benchmark --serial <SERIAL> --tier 10 --save-name ca_lab_baseline_10p --save-file "<LAB_HOME>\fixtures\ca_lab_baseline_10p.rws" --repeats 3 --warmup 30 --duration 120 --fps-cap 60 --schedule-mode default --authorize-device-writes --json
```

### 4.4 Evidence-Bound Redaction and Public-Safe Export

```powershell
python -m tools.device_lab redact-report --bundle-dir "<LAB_HOME>\private\<run_id>\repeat_01" --metadata "<LAB_HOME>\private\<run_id>\repeat_01\meta.json" --output "<LAB_HOME>\public\<run_id>-r01.benchmark.json" --json
```

`redact-report` requires `captured_evidence.json`, rejects failed/aborted/early-exit/unverified runs for `LOCAL_VERIFIED`, cross-checks caller metadata against captured hardware/scene/settings/memory/thermal/exit-info evidence, validates against `schemas/benchmark-report.schema.json` (`v1.1.0`), and scans with `tools/scan_restricted.py` before writing.

---

## 5. Safe Recovery and Cleanup

```powershell
python -m tools.device_lab cleanup --dry-run --json
python -m tools.device_lab cleanup --serial <SERIAL> --test-package com.local.waylith.port.calab --authorize-device-writes --json
```

Stops `com.local.waylith.port.calab`, attempts cleanup of every owned temporary file (`agent.txt`, `agentcmd.txt`, `perftest.txt`, `perfcmd.txt`, staged `ColonyAutonomy.SmokeTest` files/empty dirs) and owned `adb forward` independently, and surfaces any cleanup errors without touching personal packages or saves.
