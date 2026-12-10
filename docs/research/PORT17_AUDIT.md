# Port17 Upstream Source Audit (`CA-001`)

- **Audited Repository**: [`https://github.com/samilry/rimworld-android-port`](https://github.com/samilry/rimworld-android-port)
- **Audited Branch / Tag**: `main` / `v2026.11.06`
- **Pinned Commit SHA**: `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (tree `cac9fc9e338152a333279312db2eb4f2ab8a7318`, committed `2026-11-06T11:16:21+08:00`)
- **Lockfile Reference**: [`upstream/port17.lock.json`](../../upstream/port17.lock.json)
- **Audit Verification Status**: `REMOTE_VERIFIED` (direct source inspection of all 186 tracked files; physical APK execution and game staging remain `LOCAL_REQUIRED`).

---

## 1. Epistemic Separation Legend

Throughout this audit, findings are explicitly classified into five categories required by CA-001 Section 8:

1. **`[SOURCE-VERIFIED]`** — Directly observed in Port17 C, C++, Java, C#, XML, Bash, or JavaScript source files at commit `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`.
2. **`[DOC-CLAIM]`** — Stated in upstream `README.md`, `BUILDING.md`, `docs/OVERVIEW.en.md`, `docs/TECHNICAL.md`, or `CHANGELOG.en.md` without independent execution in this remote environment.
3. **`[AUTHOR-MEASURED]`** — Quantitative benchmarks or device measurements reported by `samilry` / Claude in upstream comments or documentation on physical devices (e.g., OnePlus, vivo Snapdragon 8 Elite, Honor).
4. **`[INFERRED]`** — Logically deduced from the interaction between Port17 source code and standard .NET 10 / Android / RimWorld 1.7 contracts, pending local runtime verification.
5. **`[HYPOTHESIS]`** — Candidate explanation or risk requiring local build or physical Android verification in `CA-002`+.

---

## 2. Executive Identity Verification

- **`[SOURCE-VERIFIED]`** `samilry/rimworld-android-port` (**Port17**) is an unofficial, clean-room Android host, runtime compatibility layer, native library port, on-device mod preparer, and touch UI adaptation for **RimWorld 1.7**.
- **`[SOURCE-VERIFIED]`** Port17 contains **zero proprietary RimWorld binaries, decompiled game code, or game assets**. Its 20 GitHub releases (`v2026.10.13` through `v2026.11.06`) publish changelog notes with zero binary APK attachments (`assets: []`).
- **`[SOURCE-VERIFIED]`** License is **MIT** (`LICENSE`: `Copyright (c) 2026 samilry`, SHA-256 `42a55f74...`), accompanied by 36 third-party license texts under `host/licenses/` and a bilingual attribution summary in `host/licenses/NOTICE.txt`.
- **`[SOURCE-VERIFIED]`** Fundamental engine shift: **RimWorld 1.7 abandoned Unity (Mono/IL2CPP) in favor of Ludeon's proprietary `Waylith` engine (`Waylith.dll` + `Brutal.*` bindings), running as a `.NET 10` application over Vulkan 1.3, GLFW, Slang 2026.19, Dear ImGui 1.92.2 / FreeType 2.13.3, and `waylithaudio` (miniaudio).** RimWorld 1.6 folders are explicitly rejected by Port17 (`setup/Setup.cs`, `README.md`).

---

## 3. Android Host Audit (Section 8.1)

### 3.1 Package Structure and Manifest (`host/AndroidManifest.xml`)
- **`[SOURCE-VERIFIED]`** Package name: `com.local.waylith.port` (`host/build.sh` also supports a side-by-side `TEST_PACKAGE` authority override for clean testing without touching player data).
- **`[SOURCE-VERIFIED]`** SDK envelope: `android:minSdkVersion="26"` (Android 8.0 Oreo), `android:targetSdkVersion="34"` (Android 14).
- **`[SOURCE-VERIFIED]`** Application flags (`host/AndroidManifest.xml` lines 35–44):
  - `android:allowNativeHeapPointerTagging="false"` (prevents ARM MTE/TBI pointer-tagging faults in native libraries / JIT),
  - `android:gwpAsanMode="always"` (enables sampling native heap memory corruption detection on Android 11+),
  - `android:appCategory="game"` and `android:isGame="true"` (activates OEM game-mode thermal/scheduler policies),
  - `android:extractNativeLibs="true"` (required so `host.c` `dladdr`/`dlopen` can load `libcoreclr.so`, `libglfw.so`, `libvulkan.so` directly from `lib_dir()`),
  - `android:hasFragileUserData="true"` and `android:largeHeap="true"`, `android:allowBackup="false"`.
- **`[SOURCE-VERIFIED]`** Permissions: minimal (`INTERNET` for optional in-game Steam Workshop downloads, `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_DATA_SYNC`). No legacy `WRITE_EXTERNAL_STORAGE` or `MANAGE_EXTERNAL_STORAGE` permissions are requested.
- **`[SOURCE-VERIFIED]`** Hardware feature declaration: `<uses-feature android:name="android.hardware.vulkan.version" android:version="0x403000" android:required="false" />` (targets Vulkan 1.3 `0x403000`, marked `required="false"` so devices with older manifest feature reporting are not blocked at install time).

### 3.2 Activities, Services, Storage, and Game Import (`host/java/com/local/waylith/port/*.java`)
- **`[SOURCE-VERIFIED]`** Activities:
  - `MainActivity` (`extends android.app.NativeActivity`, `launchMode="singleTask"`, `screenOrientation="sensorLandscape"`): manages fullscreen display-cutout insets (`cutoutRects`), `FLAG_KEEP_SCREEN_ON`, a 1×1 px `TextInputView` bridging Android IME soft-keyboard input to GLFW, external USB/Bluetooth mouse/keyboard detection (`InputManager.InputDeviceListener`), SAF file-picker copying (`pickFiles`), and startup crash-report generation (`Diagnostics.onStart`).
  - `ExportLogsActivity`: launcher dynamic shortcut (`导出日志`) packing sanitized logs/diagnostics into `Download/Port17`.
  - `ReimportActivity`: launcher shortcut (`重新导入游戏`) allowing re-import from a fresh game archive/folder.
- **`[SOURCE-VERIFIED]`** Services & Process Isolation:
  - `GameService`: foreground `dataSync` service keeping the game process from background termination during brief app switches.
  - `ImportService`: foreground service copying the player-selected RimWorld 1.7 zip or directory via Android Storage Access Framework (`DocumentReader.java`, `ZipNames.java` supporting GBK zip entry names and nested archives added in `627f5a5`).
  - `SetupService` (`android:process=":setup"`): runs `PortSetup.dll` in an isolated process so Mono.Cecil assembly rewriting memory is completely reclaimed by process exit before launching the game.
  - `FilesProvider` (`extends DocumentsProvider`, `android:process=":files"`): exposes the app-private game data, `Saves`, `Config`, and `Mods` folders directly inside Android's system Files app (`MANAGE_DOCUMENTS`) in a separate process so game crashes never corrupt open file handles.
- **`[SOURCE-VERIFIED]`** On-Device Storage Layout (`host/host.c` lines 3–8, 617–648):
  - `<ext>` = `/sdcard/Android/data/com.local.waylith.port/files`:
    - `<ext>/runtime/*.dll` — .NET 10.0.12 `android-arm64` framework assemblies (with patched `System.Private.CoreLib.dll`).
    - `<ext>/game/` — Rewritten player RimWorld 1.7 assemblies, `Assets.zip`, `Data/`, `Rendering/`, `PortHooks.dll`, `PortMobile.dll`, `0Harmony.dll`, plus optional `args.txt`, `vulkan.txt`, `runtime.env`, `runtime.properties`, `mobile.txt`, `perftest.txt`, `perfcmd.txt`, `agent.txt`.
    - `<ext>/home/` — Bound to `HOME`, `XDG_CONFIG_HOME`, `XDG_DATA_HOME` (holds `Saves/`, `Config/`, `ShaderCache/`, `Mods/`).
    - `<ext>/logs/` — `stderr.txt` and rotated `stderr-1.txt` from the prior run.
  - `<internal>/tmp` (`TMPDIR`) and `<internal>/perfmap` (when `methodMapWanted` is active after a native crash).

### 3.3 Native Host, ARM64 Requirements, Vulkan, Input, and Crash Handling
- **`[SOURCE-VERIFIED]`** `libporthost.so` (`host/host.c`): `android_main` redirects `stdout` via a pipe pump to `logcat` tag `port17` and `stderr` directly to `<ext>/logs/stderr.txt` (capturing `DOTNET` fatal error log messages up to 4 MiB via Android 11+ `__android_log_set_logger` in `copy_runtime_errors` so fatal stack overflows or unhandled exceptions survive on OEM ROMs like vivo/Honor that restrict cross-run `logcat` reads).
- **`[SOURCE-VERIFIED]`** 16 MiB Thread Stacks: `android_main` spawns `run_runtime` on a `pthread` with a **16 MiB stack** (`16u << 20`, vs Bionic's 1 MiB default) and sets `DOTNET_Thread_DefaultStackSize=0x1000000` (16 MiB) for all managed `new Thread(...)` threads (`LongEventHandler`, XML loading, thread pool) to prevent stack overflows observed in deep mod recursion (`World.FinalizeInit`).
- **`[SOURCE-VERIFIED]`** ARM64-only (`arm64-v8a`): `RUNTIME_IDENTIFIER` is hardcoded to `"android-arm64"` (`host/host.c` line 773), native assembly helper `native/exhelper/exhelper_arm64.S` is AArch64-specific, and `patch-coreclr.js` patches ARM64 machine code in `libcoreclr.so`. 32-bit ARM (`armeabi-v7a`) and `x86_64` Android emulators are **not** supported without rebuilding native components and dropping AArch64 assembly assumptions.
- **`[SOURCE-VERIFIED]`** Vulkan Interposer (`host/vulkan/vulkan_interpose.c`, built as `libvulkan.so` inside the APK's native lib directory): intercepts `NativeLibrary.Load("vulkan")` and forwards to `/system/lib64/libvulkan.so` while:
  1. Forcing `VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR` and masking Android `VK_SUBOPTIMAL_KHR` swapchain churn;
  2. Hiding non-host-coherent `HOST_VISIBLE` memory types (or explicitly flushing before queue submit);
  3. Splitting oversized desktop descriptor pools (262,144 textures/pool) into 1/16th incremental chunks (saving ~2.05 GiB of driver-backed GPU memory on Qualcomm Adreno, `[AUTHOR-MEASURED]` 5,421 → 3,366 MiB);
  4. Translating `D32_SFLOAT_S8_UINT` to `D24_UNORM_S8_UINT` where unsupported on Mali GPUs and guarding null-image commands.
- **`[SOURCE-VERIFIED]`** Known Open Android Hardware Risk — Upstream Issue #1 (`2026-11-15`): `[Crash] Dimensity 9300+ (Mali-G720) native crash during Vulkan init: mali_gralloc usage not permitted`. MediaTek Dimensity / Mali-G720 swapchain image usage flags trigger a `mali_gralloc` rejection during Vulkan swapchain/image creation. This is a verified Android GPU driver compatibility risk for `CA-002` / `CA-012` device qualification.
- **`[SOURCE-VERIFIED]`** Touch Input & On-Screen Controls (`host/glfw/glfw_android.c`, `mobile/Touch.cs`, `mobile/TapAssist.cs`, `mobile/KeyWheel.cs`, `mobile/MouseButtons.cs`, `mobile/Fit.cs`, `mobile/Cutout.cs`): raw touch pointers pass from the GLFW shim to `Touch.cs`, which synthesizes mouse states without global UI rescaling, shrinking only overflowing windows via GUI matrix scaling, expanding hitboxes < 5.2 mm by up to 1.8 mm (`TapAssist`), providing kinetic list scrolling, two-step designator confirmation, a movable virtual `KeyWheel` + right-click buttons, and camera-cutout avoidance.

---

## 4. Runtime Architecture Audit (Section 8.2)

### 4.1 Supported RimWorld Versions and Engine Architecture
- **`[SOURCE-VERIFIED]`** Supported versions: **RimWorld 1.7** builds (`1.7.4976` through `1.7.4998`, reference build `1.7.4995 rev309` in `BUILDING.md`, `1.7.4998` adapted in commits `c4fc672`, `28d0a82`, `5f71673`, `34adbb8`).
- **`[SOURCE-VERIFIED]`** Key game/engine assemblies referenced by `mobile/build.sh` (line 20):
  `Assembly-CSharp.dll`, `UnityStubs.dll`, `0Harmony.dll`, `Waylith.dll`, `Waylith.UnityCompat.dll`, `Brutal.Vulkan.dll`, `Brutal.Vulkan.Abstractions.dll`, `Brutal.Vulkan.Vma.dll`, `Brutal.Core.Numerics.dll`, `System.IO.Hashing.dll`.
- **`[SOURCE-VERIFIED]`** Unity compatibility facade: RimWorld 1.7 keeps familiar `UnityEngine.*`, `Verse.*`, and `RimWorld.*` namespaces via `UnityStubs.dll` and `Waylith.UnityCompat.dll`, while Port17 generates type-forwarding facade DLLs (`host/forwarders.txt`, e.g., `UnityEngine.CoreModule.dll`) so unedited PC mods compiled against Unity assembly names resolve seamlessly on `.NET 10`.

### 4.2 .NET 10 CoreCLR Initialization and Ludeon `WaylithClr` Emulation
- **`[SOURCE-VERIFIED]`** Runtime package: `Microsoft.NETCore.App.Runtime.android-arm64` version **`10.0.12`**.
- **`[SOURCE-VERIFIED]`** CoreCLR host properties (`host/host.c` lines 749–782):
  - `STARTUP_HOOKS` = `<ext>/game/PortHooks.dll`
  - `TRUSTED_PLATFORM_ASSEMBLIES` = `<ext>/runtime/*.dll` followed by non-colliding `<ext>/game/*.dll`
  - `System.GC.Server` = `"false"`, `System.GC.Concurrent` = `"true"`
  - `System.Globalization.Invariant` = `"false"` when system ICU is detected (`"true"` fallback)
  - `System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization` = `"true"`
  - Entry assembly executed via `coreclr_execute_assembly`: `<ext>/game/RimWorld.dll` (default arg `-NoCrashDialog`).
- **`[SOURCE-VERIFIED]`** Emulation of Ludeon's custom `WaylithClr.*` switches on stock CoreCLR:
  1. **Patched `System.Private.CoreLib.dll`** (`patch/Patch.cs`, `host/corelib.sh`): Mono string hash (`string.GetHashCode`), Mono float formatting, dynamic-method leniencies, Mono private field names, by-name assembly resolution, static readonly field writes, precompiled back to ReadyToRun via `crossgen2` `10.0.12`.
  2. **Binary patches to `libcoreclr.so`** (`host/patch-coreclr.js`): allows refused `sched_setaffinity` on restricted Android kernels and disables a native static-readonly enforcement check.
  3. **`WaylithClr` stand-ins** (`hooks/WaylithClr.cs`): provides `WaylithClr.MethodBodyUpdater` (`IsSupported => false`), `FieldInjection` (`IsSupported => false`), and 1.7.4998 `MethodBodyTransformer` stand-ins. Consequence: mods relying on 1.7.4995+ *Prepatcher free patches / runtime field injection* run with those specific WaylithCLR-only features reported unsupported, whereas standard Harmony 3.0 prefixes/postfixes/transpilers/finalizers work normally.

### 4.3 Managed Assembly Loading, ModPrep, and Harmony 3.0 Compatibility
- **`[SOURCE-VERIFIED]`** Startup sequence:
  1. `CoreCLR` invokes `StartupHook.Initialize()` inside `PortHooks.dll` before `RimWorld.dll`'s `Main`.
  2. `PortHooks.PortPlatform.PatchLoadFrom` intercepts `Assembly.LoadFrom(string)`, `Assembly.Load(byte[])`, and `AssemblyLoadContext.LoadFromStream`.
  3. Before any mod's first DLL loads, `PrepareModBeforeLoad` runs **`ModPrep`** (`patch/ModPrep.cs`, shared with `PortHooks`, rules v14) using `Mono.Cecil 0.11.6`, writing a prepared copy without touching the original mod folder. `ModPrep` strips x86/x64-only PE flags, removes missing-type attributes, injects `IgnoresAccessChecksTo`, fixes framework pop mismatches, adapts 1.6→1.7 changed method signatures/virtual overrides (`BridgeChangedOverrides`), rewrites OS checks to Linux, and normalizes backslash path literals.
  4. Any mod bundling its own `0Harmony.dll` is redirected to `<ext>/game/0Harmony.dll` (Harmony 3.0 rewritten by `patch/Patch.cs` for Android Bionic + `libmonomodc.so` / `libmm_exhelper.so`).
  5. `HarmonyCompat.cs` repairs unbalanced IL stacks from legacy Mono transpilers before Harmony emits dynamic methods; `InlineWatch.cs` / `mobile/InlineGuard.cs` rebuilds methods into which a later Harmony target was already JIT-inlined.
  6. When `Verse.UIRoot_Entry.Init` runs (all XML `DefDatabase` entries and mods loaded), `PortPlatform.OnEntryUIInit()` releases `ModPrepHost` memory and loads `PortMobile.dll`, invoking `PortMobile.Entry.Start()` (`hooks/StartupHook.cs` lines 92–118; `mobile/Entry.cs` lines 15–98).

### 4.4 Update Risks
- **`[SOURCE-VERIFIED]`** RimWorld 1.7 is actively evolving on Steam's `unstable` branch (8 updates between `1.7.4976` and `1.7.4998` in 24 days). Engine internals in `Waylith.dll` (e.g., texture residency types in 4990, `WaylithClr` field injection in 4995, `MethodBodyUpdater` signatures and `clock_nanosleep` frame throttling in 4998) change across point builds.
- **`[INFERRED]`** **Architectural Lesson for Colony Autonomy**: Hooking deep private `Waylith.*` internals carries high point-update fragility, whereas integrating primarily through public/stable `Verse.*` and `RimWorld.*` gameplay APIs as a standard `.NET 10` RimWorld 1.7 mod (loaded automatically by `ModAssemblyHandler` + `PortHooks.LoadModAssembly`) insulates Colony Autonomy from engine churn.

---

## 5. Build System Audit (Section 8.3)

### 5.1 Dependency Graph and Toolchain Versions (`host/fetch-deps.sh`, `host/env.sh`, `BUILDING.md`)
- **`[SOURCE-VERIFIED]`** **No Gradle or MSBuild is used by Port17.** The entire build consists of 9 deterministic Bash scripts orchestrated by `host/build-all.sh`:
  `patch/build.sh` → `hooks/build.sh` → `host/stage.sh build` → `mobile/build.sh` → `workshop/build.sh` → `setup/build.sh` → `host/corelib.sh` → `native/build.sh` → `PAYLOAD=port host/build.sh`.

| Tool / Dependency | Pinned Version in `fetch-deps.sh` | Purpose |
| :--- | :--- | :--- |
| Host OS & Shell | Windows 10/11 x64 + Git Bash (`cygpath`) | All `host/*.sh` scripts invoke `cygpath -m` / `cygpath -w` and `.exe`/`.cmd` tools |
| Android NDK (primary) | `r23b` (`23.1.7779620`) | Enforced by `check_ndk()` in `host/env.sh` for all C/C++ libs except Slang |
| Android NDK (Slang) | `r27c` (`27.2.12479018`) | C++20 Android ARM64 build of `libslang-compiler.so`, `libslang-glsl-module`, `libslang-glslang` |
| Visual Studio 2022 | `17.14` (`MSVC v143`, Win10/11 SDK, CMake 3.31, Ninja) | Invoked by `native/slang/build-official.cmd` to build Windows host code generators for Slang |
| Android SDK | `build-tools 34.0.0`, `platforms/android-34` (r2), `platform-tools 37.0.1` | Direct CLI calls to `aapt2`, `d8`, `zipalign`, `apksigner`, `adb` |
| JDK | Eclipse Temurin `11.0.14.1+1` | `javac`, `jar`, `keytool`, and JVM host for `d8`/`apksigner` |
| .NET 8 Runtime (host) | `8.0.x` (tested `8.0.19`) | Runs Roslyn `csc.dll`, `patch.dll`, and `ilspycmd` |
| .NET 10 Android Pack & Crossgen2 | `10.0.12` (`android-arm64` + `Crossgen2.win-x64`) | Target runtime DLLs/SOs + ReadyToRun compilation of patched `System.Private.CoreLib.dll` |
| Roslyn / Cecil / ILSpy | `4.11.0` / `0.11.6` / `9.1.0.7988` | C# compilation (`csc.dll`), IL rewriting, `Brutal.ImGui` struct size verification |
| Node.js & Python 3 | Node `>= 18` (tested `24.21`), Python `3.x` | Build helpers (`patch-coreclr.js`, `gen-imgui-c.js`, `modrules/build.js`), SPIRV-Tools tables |
| **Required Local Proprietary Inputs** | Owner's Steam **RimWorld 1.7** (`RIMWORLD_DIR`) + Workshop **`0Harmony.dll`** (`2009463077/1.7/Assemblies/0Harmony.dll`) | Required at compile time by `hooks/build.sh`, `host/stage.sh`, `mobile/build.sh`, and `native/build.sh` (`imgui.dll` / `Brutal.ImGui.dll` scan) |

### 5.2 Reproducibility, Remote Build Feasibility, and Public CI Feasibility
- **`[DOC-CLAIM]` / `[SOURCE-VERIFIED]`** Reproducibility: `csc.dll` uses `-deterministic+` (`mobile/build.sh` line 17). Given identical RimWorld 1.7 + `0Harmony.dll` inputs, all managed DLLs, `classes.dex`, patched `CoreLib`, and 17 of 20 native `.so` files build byte-for-byte identically; only the 3 Slang `.so` libraries (which serialize the build directory path), APK zip timestamps/`assets/payload.txt`, `ModRules.txt` (live RimSort fetch unless `--offline`), and the user's `port17.keystore` signature differ.
- **`[SOURCE-VERIFIED]`** **Full Port17 APK Remote / Public CI Build Feasibility**: **`LOCAL_REQUIRED` (Not feasible in public CI or this Linux Remote Agent VM)** for three independent reasons:
  1. **Legal / Proprietary Inputs**: `hooks/build.sh`, `host/stage.sh`, `mobile/build.sh`, and `native/build.sh` require `RIMWORLD_DIR` (`Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`, `imgui.dll`) which cannot be uploaded to remote agents or public GitHub Actions (`CA-001` Section 5).
  2. **Windows-Coupled Upstream Scripts**: `host/env.sh` calls `cygpath` unconditionally, `host/corelib.sh` uses `Crossgen2.win-x64`, and `native/slang/build-official.cmd` requires Windows MSVC (`Visual Studio 2022`). (Adapting `env.sh`/`corelib.sh` to Linux x64 is technically straightforward locally, as Linux NDKs and `Crossgen2.linux-x64` exist on official servers, though Slang host generators would require Linux CMake/Clang adaptation.)
  3. **Heavyweight Toolchain Footprint**: ~2.5 GB download / ~14.5 GB disk build workspace including dual NDKs (`r23b` + `r27c`).
- **`[SOURCE-VERIFIED]`** **Colony Autonomy Pure Core Remote / Public CI Build Feasibility**: **`REMOTE_VERIFIED` (100% feasible!)** Because the remote VM and GitHub Actions `ubuntu-24.04` runners provide `.NET 10` SDK (`10.0.115` verified in this VM) and Python `3.12`, Colony Autonomy's game-independent C# planning core (`ColonyAutonomy.Core`), mock/stub adapter contract tests, schema validators, and synthetic benchmarks can build and run 100% in remote agents and public CI with zero proprietary files.

---

## 6. Existing Upstream Optimizations and Extension Points (Section 8.4)

### 6.1 Verified Upstream Optimization Mechanisms (Must Not Be Duplicated)

| Subsystem | Upstream Implementation (`[SOURCE-VERIFIED]`) | Author-Reported Impact (`[AUTHOR-MEASURED]`) |
| :--- | :--- | :--- |
| **CoreCLR Gen0 GC Budget** | `host/host.c:677` sets `DOTNET_GCgen0size=0x2000000` (32 MiB) because CoreCLR fails to detect phone L3 cache size and falls back to 256 KiB. Overridable via `<game>/runtime.env`. | Reduced GC frequency from ~80 collections/s (9.7% pause time) to ~1 collection/s (0.4% pause time, ~10 ms) with 57 colonists at 3×. |
| **JIT TieredPGO Retention** | `host/host.c:678–685` retains `.NET 10` default `TieredPGO` (overridable via `runtime.env`). | Late-game tick cost 1.82–1.93M cycles with TieredPGO vs 2.05–2.09M without (~9% faster ticks). |
| **Parallel Worker Batching** | `mobile/Sched.cs:47,65,139` patches `UnityData.GetIdealBatchCount` dividing batch size by `jobBatches` (default `8`) so heterogeneous big.LITTLE cores don't stall on slow cores. | 57 modded colonists at 3×: 26 FPS / 310 TPS → 43 FPS / 357 TPS (combined with GC fix); main thread busy 87% → 94%. |
| **Frame Rate & Tick Scheduling** | `mobile/FrameRate.cs` exposes `30/60/90/120` FPS limits (`glfwAndroidSetFrameRate` + `Application.targetFrameRate`), `nanosleep` frame limiter (<1.7.4998; native `clock_nanosleep` in 1.7.4998+), and transpiles `TickManager.TickManagerUpdate` with `Default`, `Frames` (FPS-first), and `Ticks` (TPS-first, up to 150 ms/frame) caps. | `nanosleep` saved −13.5% main-thread cycles at 60 FPS on pre-4998 builds. |
| **Post-Load Memory Trimming** | `mobile/MemTrim.cs` runs 3 frames after `Game.FinalizeInit` / `PlayDataLoader.LoadAllPlayData`: clears dead `TKeySystem.keys` / `treatAsList` XML nodes (>100 MiB / 2.6M objects with 106 mods), empties thread-local `ArrayPool<T>.Shared` buckets, runs compacting `GCCollectionMode.Aggressive` (skipped if `VmSwap >= 512 MiB`), calls `mallopt(M_PURGE_ALL, 0)`, evicts never-drawn textures, and calls `madvise(..., MADV_DONTNEED)` on `Assets.zip` read-only mappings (720 MiB vanilla). | Contributed to reducing vanilla 100-pawn PSS+GPU memory from ≈5.4 GB → 2.3 GB and 106-mod scene from ≈7.4 GB → 4.4 GB. |
| **Cold Texture Residency Eviction** | `mobile/ColdTextures.cs` hooks `Waylith.Rendering.TextureResidency` and evicts reloadable textures unused for `coldTextureMinutes` (default `10` min), tracking reload latency in `Texture2D.EnsureResident`. | Vanilla 100-pawn scene draws 276 of 5,700 loaded textures (41 MiB of 739 MiB); average reload 0.7 ms. |
| **Temporary RenderTexture Cap** | `mobile/Temporaries.cs` caps `RenderTexture._releasedTemporaries` per frame to `keepTemporaries` (default `32`), preventing single-frame mod blit spikes from pushing gigabytes into Android swap. | Synthetic 600-temp test peak dropped from +802 MiB to +123 MiB. |
| **Mali BC → ASTC 4×4 Cache** | `hooks/Astc.cs`, `hooks/Textures.cs`, `native/astc/` (`astc-encoder 5.7.0`) decodes BC textures unsupported on Mali GPUs and caches on-device ASTC 4×4 encodings. | Texture atlases occupy 821 MB instead of ≈3.3 GB uncompressed RGBA. |
| **Vulkan Descriptor Pool Chunking** | `host/vulkan/vulkan_interpose.c` splits 262k-texture pools into 1/16th chunks on creation. | Saved ~2.05 GiB GPU driver memory on Adreno (`5,421 → 3,366 MiB`). |
| **Slang Compiler Session Release** | `hooks/ShaderSessions.cs` limits Slang 2026.19 compiler sessions (215 MB each) to 1 and releases it when idle. | Avoids permanent 215+ MB native memory retention per session. |
| **On-Demand Audio Decoding** | `native/waylithaudio/waylithaudio.c` decodes audio on demand into a bounded 64 MiB cache instead of decoding all ~6,000 clips at startup. | Native heap dropped from 1,475 MiB → 366 MiB. |

### 6.2 Upstream Measured-and-Rejected Dead Ends (Do Not Re-Attempt Blindly)
- **`[AUTHOR-MEASURED]`** **ReadyToRun (AOT) on `Assembly-CSharp.dll`**: Defeats Harmony runtime method patching due to precompiled cross-method inlining.
- **`[AUTHOR-MEASURED]`** **Disabling `DOTNET_TieredPGO`**: Shortens initial post-load warmup by ~6 s on heavy modlists, but degrades steady-state late-game tick throughput by ~9%.
- **`[AUTHOR-MEASURED]`** **Aggressive main-thread core pinning (`Sched.cs` `pin=1`) & Android Performance Hint sessions (`hint=N`)**: Showed no net gain over Android's built-in `isGame="true"` scheduler on the reference OnePlus device (kept in `Sched.cs` strictly as runtime toggles for cross-device experiments via `perfcmd.txt`).

### 6.3 Verified Extension Points Available to Colony Autonomy
1. **Primary Extension Point — Standard RimWorld 1.7 `.NET 10` Mod (`Mods/ColonyAutonomy/`)**:
   - Loaded natively by RimWorld's `ModAssemblyHandler`, prepared automatically by `PortHooks.LoadModAssembly` / `ModPrep`, and granted shared access to `<ext>/game/0Harmony.dll` (Harmony 3.0).
   - Provides clean access to `Verse.Mod`, `Verse.GameComponent`, `Verse.MapComponent`, `RimWorld.MainTabWindow`, `Verse.Scribe`, and Harmony patches **with zero modifications to Port17's APK or C/Java host**.
   - Works identically on both **PC RimWorld 1.7** (enabling rapid local desktop iteration) and **Android Port17**!
2. **Secondary Diagnostic / Automation Extension Points in Port17 (Zero-Patch Reuse)**:
   - `<game>/perftest.txt` & `<game>/perfcmd.txt` (`PortMobile.Perf`): Deterministic save autoloading, camera framing, storyteller suppression (`DebugSettings.enableStoryteller = false`), speed locking, 5-second structured FPS/TPS/frame-p50/p99/CPU-core-clock/GC/allocation telemetry, memory dumps (`memdump=LABEL`), and live `FrameRate`/`Sched` toggling.
   - `<game>/agent.txt` & `<game>/agentcmd.txt` (`PortMobile.Agent`): Loopback-only (`127.0.0.1`), token-authenticated JSON-RPC server executing commands synchronously on the main thread between frames — ideal for `CA Device Lab` scenario control.
   - `<game>/runtime.env`, `<game>/runtime.properties`, `<game>/vulkan.txt`, `<home>/.../mobile.txt`: Declarative configuration files allowing `CA Device Lab` to test GC/JIT/Vulkan/FrameRate parameters without rebuilding `Port17`.
3. **Optional Future Upstream Bridge (`ColonyAutonomy.Port17Bridge`)**:
   - Reflection-gated, optional integration with `PortMobile` (only when `PortMobile` assembly is detected in `AppDomain.CurrentDomain`) to read or coordinate `FrameRate` (`30/60/90/120` FPS + `schedule` mode) for `CA-011` Adaptive Performance Profiles without taking a hard compile-time dependency on `PortMobile.dll`.
