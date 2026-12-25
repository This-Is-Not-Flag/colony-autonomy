# CA Device Lab — Reproducible Build, On-Device Import Gate, Smoke Test, and Android Baseline Runbook (`CA-002`)

This runbook documents the verified, clean-room, owner-controlled workflow for building **Port17** (`samilry/rimworld-android-port` candidate pin `31b10332317715a8a833607f5035fece81f84f32`, tree `33f01badee90c6177083968790c3478b609c7c70`, tag `v2026.12.05`, audited in [`docs/research/PORT17_5028_COMPATIBILITY_AUDIT.md`](../research/PORT17_5028_COMPATIBILITY_AUDIT.md)) as an isolated side-by-side test package (`TEST_PACKAGE`), binding cryptographic APK signatures directly to a dedicated local lab keystore, completing and verifying the **separate owner-controlled first-launch game import gate** (`PAYLOAD=port` `PortSetup`), running stock and `ColonyAutonomy.SmokeTest` save/load round-trip smoke tests, executing physical ARM64 Android baseline scenarios, and exporting evidence-bound public-safe JSON reports validated against [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.1.0`).

---

## 1. Storage Isolation, Signing Authority, and Safety Invariants

- **External Lab Root (`CA_DEVICE_LAB_HOME`)**: Defaults to `../.ca-device-lab` (strictly **outside** the tracked Git repository). `tools/device_lab/models.py` fails closed if a lab root resolves inside the repository working tree.
  - `<LAB_HOME>/upstream/port17` — Pinned Port17 Git checkout (`31b10332317715a8a833607f5035fece81f84f32`, read-only upstream source; any pre-existing `port17.keystore` inside this directory is **hard-refused** by `builder.py` so builds never sign with an untracked upstream key).
  - `<LAB_HOME>/port17-deps` — Pinned official dependencies downloaded via Port17's `host/fetch-deps.sh` (`~2.5 GB` compressed download, `~9.0 GB` unpacked; provides `android-sdk/build-tools/34.0.0/{apksigner,aapt2}` and `jdk-11.0.14.1+1/bin/keytool`).
  - `<LAB_HOME>/keys/calab.keystore` — Dedicated local-only RSA-2048 lab signing keystore (`alias=port`, never auto-created without `--authorize-key-creation`; password read strictly via `-storepass:env PORT17_KS_PASS`, never passed on CLI argv or written to disk). `builder.py` extracts the expected signer SHA-256 directly from `calab.keystore` via `keytool -list -v` (zero self-attestation from output APKs) and removes stale outputs before building so failed builds never leave a stale approved manifest.
  - `<LAB_HOME>/staging/` — Built side-by-side test APK, `<pkg>-build-manifest.json` (recording `official_evidence_eligible`, `upstream_commit`, `upstream_tree`, `upstream_dirty`, `keystore_fingerprint_bound: true`, `apk_sha256`, `signing_cert_sha256`, `port_setup_rules_hash` from `assets/version.txt`, `rimworld_version_full: "1.7.5028 rev893"`, `dotnet_runtime_version: "10.0.12"`, `harmony_version: "3.0.4"`, and `modprep_rules_version: 16`; dirty `--allow-local-dirty` checkouts remain `NOT_TESTED` / `official_evidence_eligible: false` and can never produce official baselines), and compiled smoke mod output.
  - `<LAB_HOME>/state/owned_forwards.json` — Persisted ownership ledger for non-rebinding loopback `adb forward` mappings.
  - `<LAB_HOME>/private/<run_id>/` — Private fresh PID+timestamp-scoped `logcat`, `captured_evidence.json`, `backups/` (retained automatically if any restore fails), `perftest.txt`, `mobile.txt`, and redacted/raw `stderr` dumps (NEVER uploaded).
  - `<LAB_HOME>/public/` — Redacted, evidence-derived, schema-validated, `scan_restricted.py`-verified public JSON summaries.
- **Manifest-Bound Pre-Install, Split-APK Rejection & Installed-APK Verification**: All official live runs (`smoke`, `benchmark`, `verify-device-setup`) require an explicit `--serial`, `--authorize-device-writes` (for mutations), pinned `apksigner` + `aapt2` (with automatic `JAVA_HOME` resolution for Windows `apksigner.bat` / `keytool.exe`), and a verified `<LAB_HOME>/staging/<pkg>-build-manifest.json` matching [`upstream/port17.lock.json`](../../upstream/port17.lock.json) (`official_evidence_eligible == true`, `upstream_dirty == false`, exact `upstream_commit`, `upstream_tree`, `rimworld_version_full`, `dotnet_runtime_version`, `modprep_rules_version`, and `harmony_version`). External or unmanifested APKs cannot masquerade as official pinned-lock runs. Before launching an installed lab package, `CA Device Lab` inspects `pm path` (rejecting split/multi-part APKs), pulls the monolithic `base.apk`, and verifies binary `AndroidManifest.xml`, `aapt2 dump badging`, `apk_sha256`, `assets/version.txt` `PortSetup` rules hash, and `apksigner verify --print-certs` against `<LAB_HOME>/keys/calab.keystore`.
- **Non-Colliding Run Ownership (`OwnedDeviceMutationScope`)**: Local save fixtures and round-trip saves use run-unique `ca_lab_<kind>_<nonce>_*.rws` names and refuse overwriting pre-existing saves. Pre-existing config/switch/mod files (`ModsConfig.xml`, `mobile.txt`, `perftest.txt`, `perfcmd.txt`, `agent.txt`, `ColonyAutonomy.SmokeTest`) are probed unambiguously (`CA_STATE:{FILE,DIR,ABSENT}`, failing closed on ADB I/O errors), backed up before modification, restored on exit (retaining backups on disk if restoration fails), and removed **only** when created by the active run.
- **Finite Fail-Closed Thermal Policy**: `SafetyPolicy` and CLI boundaries reject `NaN`, `Infinity`, `bool`, and out-of-range values, enforcing non-relaxable ceilings (`max_start_temp_c <= 34.0 °C` with `thermal_status == 0`; active abort on `thermal_status >= 3`, `battery_temp_celsius > 43.0 °C`, or missing/invalid sensors).

---

## 2. Step-by-Step Reproducible Local Build Recipe (Windows 10/11 x64)

### 2.1 Required Local Build Inputs and Explicit Provenance Attestation

1. **Verified, legally acquired local RimWorld `1.7.5028 rev893` directory** (`RIMWORLD_DIR`):
   - `tools/device_lab/integrity.py` validates the complete upstream build input set (`Version.txt` exact `"1.7.5028 rev893"` non-empty check, valid JSON `RimWorld.runtimeconfig.json` & `RimWorld.deps.json`, ZIP-header-verified `Assets.zip`, `Data/Core/About/About.xml`, and PE-verified `Assembly-CSharp.dll`, `RimWorld.dll`, `UnityStubs.dll`, `Waylith.dll`, `Waylith.UnityCompat.dll`, `Waylith.Windowing.dll`, `Brutal.{Core.Common,Core.Numerics,ImGui,Vulkan,Vulkan.Abstractions,Vulkan.Vma}.dll`, `System.IO.Hashing.dll`, and `imgui.dll`).
   - **Provenance boundary**: File hashes and directory shape verify technical build compatibility only and do **not** prove legal purchase. Unverified archives (`.zip`, `.7z`, `.rar`, etc.) are hard-refused and never extracted or imported. The project owner must pass `--attest-lawful-local-install` when supplying their verified lawful local installation.
2. **Official Steam Workshop Harmony `3.0.4`** (`HARMONY_DLL`):
   - `<WORKSHOP_294100>\2009463077\1.7\Assemblies\0Harmony.dll` inside official `brrainz.harmony` mod layout (`../../About/About.xml` with `<packageId>brrainz.harmony</packageId>`, validated via non-executing ECMA-335 Partition II CLI metadata tables — `BSJB` `#~` `Assembly`, `TypeDef` `HarmonyLib.Harmony`, `CustomAttribute`, and sibling `HarmonyMod.dll` `3.0.4.0` + `HarmonyMod.RuntimeIL.dll` — never raw byte string screening).
3. **Pinned Port17 external dependencies** (`~2.5 GB` compressed SHA-256-verified official downloads, `~9.0 GB` unpacked in `DEPS_DIR`, `~13.0–14.5 GB` total build workspace):
   ```bash
   # Execute once in Git Bash ONLY after explicit owner authorization:
   export DEPS_DIR="/c/workspace/.ca-device-lab/port17-deps"
   cd /c/workspace/.ca-device-lab/upstream/port17
   bash host/fetch-deps.sh
   ```

### 2.2 Preflight, Upstream Pin Verification, and Isolated 10-Step APK Build

```powershell
$env:RIMWORLD_DIR = "<PATH_TO_VERIFIED_LOCAL_RIMWORLD_1_7_5028_REV893>"
$env:HARMONY_DLL = "<PATH_TO_WORKSHOP_294100>\2009463077\1.7\Assemblies\0Harmony.dll"

# 1. Non-destructive workstation, 25/25 upstream digest, and game input preflight:
python -m tools.device_lab preflight --attest-lawful-local-install --public-safe --json
python -m tools.device_lab verify-upstream --json

# 2. Deterministic 10-step build dry-run:
python -m tools.device_lab build --dry-run --json

# 3. Live isolated TEST_PACKAGE APK build (set PORT17_KS_PASS interactively in shell only;
#    pass --authorize-key-creation on initial dedicated <LAB_HOME>/keys/calab.keystore creation):
python -m tools.device_lab build --test-package com.local.waylith.port.calab --attest-lawful-local-install --authorize-key-creation --json
```

*(Note: Step 3 of the 10-step build runs `bash host/stage.sh build` strictly on the PC workstation to populate `build/game` for `PortWindowing.dll` and `PortMobile.dll` compilation. `CA Device Lab` **never** invokes `host/stage.sh` device/root/`chown` modes (`runtime`, `game`, or `all`).)*

---

## 3. Separate Owner-Controlled On-Device Game Import Gate (`PAYLOAD=port`)

By clean-room design (`host/build.sh:133–156`), `PAYLOAD=port` builds an engine-only APK (~56 MB) containing **zero** RimWorld assemblies or assets. Pre-launch config writes (`ModsConfig.xml`, `mobile.txt`, `perftest.txt`, `agent.txt`) **cannot** run until the isolated package has unpacked its runtime payload and imported the owner's game on the phone:

1. **Install the verified isolated lab APK** (after external review and owner write authorization):
   - Either install once via `adb -s <SERIAL> install -r <LAB_HOME>\staging\com.local.waylith.port.calab-port17-tester.apk` (after `verify_apk_before_install`) or allow the first `smoke` step to verify and install it.
2. **Owner-controlled first-launch import on the physical Android device (`BUILDING.md` §5)**:
   - Copy your verified, legally owned `RimWorld 1.7.5028 rev893` folder (never an unverified archive) to the phone and launch **`Port17 CA Lab`** (`com.local.waylith.port.calab`) once interactively.
   - Select your game folder in Port17's import prompt so on-device `PortSetup` rewrites the assemblies for ARM64, reaches the RimWorld main menu once, and writes `setup/result.txt` (`ok`) and `game/port-setup.txt` (`<16-hex rules_hash>\n1.7.5028 rev893` matching the installed APK's `assets/version.txt`), then exit the app.
3. **Verify the read-only on-device setup gate before running any automated tests**:
   ```powershell
   python -m tools.device_lab verify-device-setup --serial <SERIAL> --json
   ```
   Both `smoke` and `benchmark` automatically enforce this read-only gate (`verify_installed_lab_apk` + `verify_imported_game_setup`) **before** performing any pre-launch file staging.

---

## 4. Independent Smoke Mod Staging, Smoke Round-Trip, and Multi-Repeat Baselines

### 4.1 Compile Clean-Room `ColonyAutonomy.SmokeTest` Outside Tracked Repo

```powershell
python -m tools.device_lab stage-smoke-mod --dry-run --json
python -m tools.device_lab stage-smoke-mod --rimworld-dir "$env:RIMWORLD_DIR" --json
```

### 4.2 Stock and `--with-smoke-mod` Save/Load Round-Trip Smoke Verification

Requires explicit `--serial`, cryptographically verifies the installed on-device APK and `PortSetup` import (`1.7.5028 rev893`), backs up any pre-existing files, stages `ModsConfig.xml` using the verified imported `1.7.5028 rev893` version string, verifies live applied `<activeMods>`, obtains a fresh quoted `adb shell date` logcat anchor, runs `Entry` → unique seed save load → pause & map identity capture → unique round-trip save write (`<savegame>` XML check) → `menu=1` → reload round-trip (verifying exact `load → scene set → back to main menu → load → scene set` timeline AND matching `index`/`label`/`sizeX`/`sizeZ`/`date`/`ticks`), verifies positive `stderr.txt` + fresh PID-scoped markers + current-run `exit-info` (`USER_REQUESTED` / `USER_STOPPED`, rejecting stale same-PID records), and restores/cleans owned files:

```powershell
python -m tools.device_lab smoke --dry-run --json
python -m tools.device_lab smoke --serial <SERIAL> --seed-save-file "<LAB_HOME>\fixtures\ca_lab_smoke_seed.rws" --authorize-device-writes --json
python -m tools.device_lab smoke --serial <SERIAL> --with-smoke-mod --seed-save-file "<LAB_HOME>\fixtures\ca_lab_smoke_seed.rws" --authorize-device-writes --json
```

### 4.3 Controlled Multi-Repeat Physical Baselines (`3, 10, 30, 50, 100` Colonists) and Evidence-Bound Redaction

Per [`docs/performance/BENCHMARK_PROTOCOL.md`](../performance/BENCHMARK_PROTOCOL.md) and [`docs/performance/ANDROID_BASELINE_ENGINEERING_PLAN.md`](../performance/ANDROID_BASELINE_ENGINEERING_PLAN.md):
- Enforces stock `ModsConfig.xml` (`0` non-core mods), verifies `scene set` `colonists_spawned == --tier`, never equates `all_pawns_spawned - colonists_spawned` to `animal_count` (requiring either a controlled zero-non-colonist baseline save where `all_pawns_spawned == colonists_spawned` -> exact `animal_count = 0`, or bounded trusted game-side `RaceProps.Animal` telemetry; otherwise keeping `observed_animal_count = null` and blocking public schema export), captures all 5 applied `graphics_settings` (`render_resolution_px`, `ui_scale`, `plant_wind_sway`, `texture_compression_astc`, `camera_zoom_tier`) directly from Port17 logs and `Prefs.xml`, verifies gapless/duplicate-free 5s sample continuity, captures live `dumpsys meminfo <pid>` (`captured_pid == run_pid`) **before** `force-stop`, and requires a clean completed multi-repeat `run_summary.json` before `redact-report` can emit a `LOCAL_VERIFIED` schema-v1.1.0 report:

```powershell
python -m tools.device_lab benchmark --dry-run --tier 10 --repeats 3 --json
python -m tools.device_lab benchmark --serial <SERIAL> --tier 10 --save-name ca_lab_baseline_10p --save-file "<LAB_HOME>\fixtures\ca_lab_baseline_10p.rws" --repeats 3 --warmup 30 --duration 120 --fps-cap 60 --schedule-mode default --authorize-device-writes --json
python -m tools.device_lab redact-report --bundle-dir "<LAB_HOME>\private\<run_id>\repeat_01" --metadata "<LAB_HOME>\private\<run_id>\repeat_01\meta.json" --output "<LAB_HOME>\public\<run_id>-r01.benchmark.json" --json
```

---

## 5. Safe Manual Recovery (`cleanup`)

```powershell
python -m tools.device_lab cleanup --dry-run --json
python -m tools.device_lab cleanup --serial <SERIAL> --test-package com.local.waylith.port.calab --authorize-device-writes --json
```

Requires explicit `--serial` and `--authorize-device-writes`, stops `com.local.waylith.port.calab`, probes and removes only ephemeral IPC switch files (`agent.txt`, `agentcmd.txt`, `perftest.txt`, `perfcmd.txt`), and removes `adb forward` only if owned by `CA Device Lab`.
