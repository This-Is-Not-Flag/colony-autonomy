# Environment Capability Audit & Local Workstation Checklist (`CA-001`)

- **Audit Date**: `2026-12-10`
- **Reproducible Checker Tool**: [`tools/check_env.py`](../../tools/check_env.py)
- **Verification Status**: `REMOTE_VERIFIED` for the Antigravity Remote Agent VM; `LOCAL_REQUIRED` for the owner's development PC and physical Android test devices.

---

## 1. Remote Agent Environment Capability Audit (`REMOTE_VERIFIED`)

The current Antigravity Remote Agent environment was inspected directly on `2026-12-10` (reproducible via `python3 tools/check_env.py --mode remote --public-safe`). Sensitive identifiers, tokens, and internal credentials are excluded by design.

### 1.1 Hardware, Operating System, and Network

| Resource / Dimension | Observed Capability | Classification | Engineering Impact |
| :--- | :--- | :--- | :--- |
| **Operating System** | Ubuntu `24.04.5 LTS` (Noble Numbat), Linux kernel `6.18.65` | `REMOTE_VERIFIED` | Matches GitHub Actions `ubuntu-24.04` CI runner baseline. |
| **CPU Architecture** | `x86_64` — Intel Xeon @ `2.30 GHz`, `2` vCPUs (2 cores, 1 thread/core) | `REMOTE_VERIFIED` | Sufficient for Python/C# unit tests, static analysis, and synthetic AI benchmarks; unsuitable for heavy C++ shader compiler builds (Slang takes >30 min on low-core hosts) and cannot execute `arm64-v8a` Android binaries natively. |
| **Memory** | `7.8 GiB` RAM (`~7.3 GiB` available) + `8.0 GiB` swap | `REMOTE_VERIFIED` | Ample for `.NET 10` compilation, xUnit/pytest suites, and static verification. |
| **Storage** | `98 GiB` overlay root filesystem (`~85 GiB` free) | `REMOTE_VERIFIED` | Ample for source checkouts, toolchains, and test fixtures. |
| **Outbound Network** | Unauthenticated HTTPS (`200 OK`) verified to `github.com`, `api.github.com`, and `rimworldgame.com/eula/` | `REMOTE_VERIFIED` | Enables live upstream source cloning (`Port17`, reference mods) and EULA verification. |

### 1.2 Installed Toolchains and Missing Capabilities

| Capability / Tool | Observed Version & Path | Status | Notes |
| :--- | :--- | :--- | :--- |
| **Git** | `git 2.56.1` (`/usr/bin/git`) | `REMOTE_VERIFIED` | Full local repo, branching, commit, and unauthenticated public HTTPS clone support. |
| **GitHub Integration (`github` plugin)** | OAuth plugin **not connected** at session start (`Connected plugins: none`) | `BLOCKED` | Public read access works via HTTPS; authenticated `git push`, branch push, GitHub Issue creation, and Draft PR creation require connecting the `github` plugin. |
| **Python** | `Python 3.12.16` (`/opt/pyenv/shims/python3`), `pip 26.3`, `pytest 9.2.0` (`/opt/pipx/bin/pytest`) | `REMOTE_VERIFIED` | All CA-001 validation tools use pure Python 3.12 standard library so zero third-party PyPI installs are required. |
| **.NET SDK** | `.NET SDK 10.0.115` (Runtime `10.0.15`) **and** `.NET SDK 8.0.134` (Runtime `8.0.34`) at `/usr/lib/dotnet` | `REMOTE_VERIFIED` | **Major asset**: Matches both RimWorld 1.7 / Port17's `.NET 10` runtime target (`net10.0`) and Port17's `.NET 8` build-tool host! Enables 100% remote compilation and unit testing of `ColonyAutonomy.Core` in `CA-004`+. |
| **JDK** | OpenJDK `21.0.13.0.3` (`/usr/lib/jvm/java-21-openjdk-amd64`) | `REMOTE_VERIFIED` | Available for JVM/Android SDK tooling (note: Port17's `fetch-deps.sh` pins Temurin JDK `11.0.14.1+1` for exact Unity-matching bytecode reproducibility). |
| **Android SDK** | `/opt/android-sdk`: `platforms/android-34`, `35`, `36`; `build-tools/33.0.2`, `34.0.0`, `35.0.0`; `cmdline-tools/latest/bin/sdkmanager` | `REMOTE_VERIFIED` | Matches Port17's `android-34` platform and `build-tools 34.0.0` version! |
| **Android NDK** | **Not preinstalled** under `/opt/android-sdk/ndk` | `LOCAL_REQUIRED` | Port17 requires two specific NDKs (`r23b` + `r27c`, ~1.57 GB compressed). Not downloaded remotely per CA-001 Section 9 (*do not install unnecessary heavyweight dependencies*) because full APK builds also require proprietary game inputs and MSVC/Windows Slang generators. |
| **Gradle** | `Gradle 8.8` (`/usr/share/gradle/bin/gradle`) | `REMOTE_VERIFIED` | Installed, though Port17 itself uses direct deterministic Bash scripts (`aapt2`/`d8`/`apksigner`) rather than Gradle. |
| **C/C++ & Auxiliary Tools** | `cmake 3.28.3`, `ninja`, `clang 18.1.3`, `gcc`, `node`, `jq`, `rg`, `rustc`, `go`, `docker` | `REMOTE_VERIFIED` | Available for native helpers, static analysis, and scripting. |
| **ADB** | `/opt/android-sdk/platform-tools/adb` binary installed; **zero devices attached** | `LOCAL_REQUIRED` | Physical Android hardware exists only in the owner's local environment. |
| **Android Emulator / KVM** | `emulator` binary **absent**; `/dev/kvm` **absent**; host is `x86_64` while Port17 is `arm64-v8a` + Vulkan 1.3 | `NOT_APPLICABLE` / `LOCAL_REQUIRED` | Software ARM64 Vulkan emulation without KVM is neither available nor valid for performance qualification (prohibited by Section 4.3). |
| **Proprietary RimWorld 1.7 Files** | **Absent** (by strict legal policy, Section 4.3 & Section 5) | `LOCAL_REQUIRED` | Must never be uploaded to remote agents or public CI. |
| **Public GitHub Actions Execution** | Workflow `.github/workflows/ci.yml` authored and steps verified locally; remote GitHub Actions run awaits branch push | `NOT_TESTED` (remote runner) / `REMOTE_VERIFIED` (local commands) | Will execute automatically on `ubuntu-24.04` once GitHub push authorization is connected. |

---

## 2. Owner's Local Development Computer & Physical Android Checklist (`CA-002` Preparation)

Use this checklist on the owner's local workstation before executing `CA-002` (Reproducible Build, `CA Device Lab` Foundation, and Physical Android Baseline). Automated local preflight can be run via:

```bash
python3 tools/check_env.py --mode local --public-safe
```

### 2.1 Workstation Prerequisites (Port17 Reference Build Environment)

- [ ] **Operating System**: Windows 10 or Windows 11 (x64) — required by upstream Port17's verbatim `host/env.sh` (`cygpath`), `Crossgen2.win-x64`, and `native/slang/build-official.cmd` (Visual Studio 2022). *(Optional future `CA-002` research track: evaluate a clean Linux host wrapper only if the owner runs Linux locally, otherwise use upstream's verified Windows Git Bash path unchanged.)*
- [ ] **Git for Windows** (`>= 2.55` recommended): includes Git Bash, `curl`, `unzip`, `tar`, `patch`, `sha256sum`, and `cygpath`.
- [ ] **Python 3** (`>= 3.11`, installed from `python.org`, **not** the Microsoft Store stub): required both for Colony Autonomy's `tools/*.py` / `CA Device Lab` and for Slang's bundled `SPIRV-Tools` grammar generation.
- [ ] **Node.js** (`>= 18` LTS): required by Port17's `host/patch-coreclr.js`, `native/imgui/gen-imgui-c.js`, `host/modrules/build.js`, and `host/perf-profile.js`.
- [ ] **.NET SDKs / Runtimes**:
  - [ ] **.NET 8 Runtime or SDK (x64)** (`8.0.x`): required by Port17's `patch.dll`, Roslyn `csc.dll`, and `ilspycmd`.
  - [ ] **.NET 10 SDK (x64)** (`10.0.x`): required for building and testing Colony Autonomy's C# modules (`ColonyAutonomy.Core`, `ColonyAutonomy.Game`).
- [ ] **Visual Studio 2022** (Community / Professional / Enterprise / Build Tools, `17.14+`): workload *"Desktop development with C++"* with **MSVC v143**, **Windows 10/11 SDK**, and **C++ CMake tools for Windows** (CMake + Ninja) — required once for building Slang 2026.19's host code generators.
- [ ] **Disk Space**: At least **20 GB free** on an SSD at a **short path without spaces** (e.g., `D:/ca-deps` for `DEPS_DIR`; Port17 `DEPS_DIR` uses ~13 GB including Slang's deep source tree + ~1.5 GB `build/` output).

### 2.2 Legally Owned Local Game Inputs (Never Committed or Uploaded)

- [ ] **Steam Copy of RimWorld switched to the `1.7` branch** (currently Steam's `unstable` beta branch; verified upstream builds: `1.7.4995` / `1.7.4998`):
  - Set `RIMWORLD_DIR` to the local Steam installation path (containing `RimWorld.dll`, `Assembly-CSharp.dll`, `Waylith.dll`, `Version.txt`, `Data/`).
- [ ] **Subscribed Steam Workshop Harmony Mod (`2009463077`)**:
  - Verify `<WORKSHOP_DIR>/2009463077/1.7/Assemblies/0Harmony.dll` exists and set `WORKSHOP_DIR` or `HARMONY_DLL`.
- [ ] **Signing Keystore Secret Management**:
  - Choose a local-only password for `PORT17_KS_PASS` and store `port17.keystore` outside any public cloud sync or Git directory (needed so iterative builds can `adb install -r` over prior local builds without wiping app data).

### 2.3 Physical Android Test Device Prerequisites

- [ ] **Architecture & OS**: 64-bit ARM (`arm64-v8a`), **Android 8.0 (API 26) or newer** (Android 11+ recommended so `__android_log_set_logger` stderr capture and `gwpAsanMode` diagnostics are active).
- [ ] **GPU**: Vulkan-capable GPU (Qualcomm Adreno or Arm Mali; note upstream Issue #1 `mali_gralloc` crash risk on Dimensity 9300+ / Mali-G720 — record exact SoC and driver version during `CA-002` baseline).
- [ ] **Free Device Storage**: At least **5 GB free** (~3 GB for game import/staging + ASTC/shader caches + benchmark logs).
- [ ] **Developer Settings**:
  - [ ] **USB Debugging (`adb`) enabled** and workstation RSA key authorized (`adb devices` shows `device`).
  - [ ] **"Don't keep activities" (`不保留活动`) turned OFF** (if enabled, Android kills `MainActivity` whenever the SAF file picker opens!).
  - [ ] Consistent display refresh rate & OEM Game Mode configuration recorded prior to benchmarking, plus ambient room temperature / starting battery & thermal level (`<= 34 °C` skin / `THERMAL_STATUS_NONE` recommended before controlled benchmark runs).
