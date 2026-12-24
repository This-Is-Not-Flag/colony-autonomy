# Port17 Upstream Compatibility Audit — RimWorld `1.7.5028 rev893` (`v2026.12.05`)

> [!IMPORTANT]
> **Evidence & Provenance Classification (`AGENTS.md` Section 5 & Section 7)**
> - All upstream code observations in this document are `[SOURCE-INSPECTED]` (`REMOTE_VERIFIED` / `LOCAL_VERIFIED` against immutable Git commit and tree hashes in an external read-only checkout outside the tracked repository). No upstream or proprietary game files are vendored.
> - **Game Archive Provenance Boundary**: Although owner inspection of archive metadata observed version string `RimWorld 1.7.5028 rev893`, archive authenticity and provenance have **not** been verified. Unverified game archives are **never** extracted, mounted, or executed by `CA Device Lab` (`tools/device_lab/integrity.py` explicitly rejects archive file paths for `RIMWORLD_DIR`). Only a verified, legally acquired local RimWorld 1.7 installation directory may be used.

---

## 1. Immutable Upstream Pin Transition Summary

| Field | Previous Pin (`CA-001` / initial `CA-002`) | Candidate Pin (`CA-002-R1` Phase 3) |
| :--- | :--- | :--- |
| **Upstream Repository** | `https://github.com/samilry/rimworld-android-port` | `https://github.com/samilry/rimworld-android-port` |
| **Immutable Tag** | `v2026.11.06` | **`v2026.12.05`** |
| **Immutable Commit SHA** | `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` | **`31b10332317715a8a833607f5035fece81f84f32`** |
| **Immutable Tree SHA** | `cac9fc9e338152a333279312db2eb4f2ab8a7318` | **`33f01badee90c6177083968790c3478b609c7c70`** |
| **Commit Timestamp** | `2026-11-06T11:16:21+08:00` | **`2026-12-05T19:30:00+08:00`** |
| **SPDX License** | `MIT` (unchanged SHA-256) | `MIT` (`42a55f74428a635031190b9df9a6d41f1b5f2b3534603cfbf109feaa5e737c3b`) |
| **Latest Adapted RimWorld Build** | `1.7.4998` | **`1.7.5028` (`1.7.5028 rev893` official 1.7 release)** |
| **Target Harmony Version** | `3.0` | **`3.0.4`** (with `HarmonyMod.RuntimeIL.dll` support) |
| **`ModPrep.RulesVersion`** | `14` | **`16`** |
| **`host/build-all.sh` Steps** | `9` steps | **`10` steps** (adds step 4 `bash windowing/build.sh`) |
| **Lockfile Verified Digests** | `17` files | **`25` files** (`upstream/port17.lock.json` `v1.1.0`) |

### Audited Commit Sequence (`26f3d587..31b10332` — 6 commits, 38 files changed, `+3,974 / -98` lines)

1. `149b050232912c67bdc59e4d6d43739232f9ad1c` (`2026-11-09`): `1.7.5000` compatibility — adds `PortHooks.WaylithClr.GetDefinitionHandle(Module, int)` stand-in used by Prepatcher stages resolving method handles by metadata token.
2. `c86eb665752077bf33e77c8bac979a9d3fdc490a` (`2026-11-09`, `v2026.11.09`): Adds `mobile/KeptSetUse.cs` (`PortMobile.KeptSetUse`) marking textures in persistent engine descriptor sets as used while drawn so `ColdTextures` does not evict active batch textures.
3. `e6cc07e3542c53dcb51c48f642567055463bbac3` (`2026-12-03`): `1.7.5028` adaptation — adds `windowing/PortWindowing.cs` (`PortWindowing.dll`), `windowing/build.sh`, native surface callbacks in `host/glfw/glfw_android.c`, borderless resolution sync in `mobile/ResolutionChoice.cs`, and `ModPrep` v15 `WaylithClr` redirect for Harmony `3.0.4`.
4. `715577a3d1eca09e2bab4d086b021bd9cd1e629f` (`2026-12-03`, `v2026.12.03`): Adds `hooks/FieldInjection.cs` and `ModPrep` v16 `EmulateInjectedFields` emulating `[Waylith.Injection.InjectedField]` / `[Prepatcher.PrepatcherField]` on stock `.NET 10.0.12` CoreCLR.
5. `b1dfd7e3fd9cda2e726f30ca57c300f70abed900` (`2026-12-05`): Fixes static launcher shortcuts and adds `PortToolsActivity` + in-game `mobile/PortTools.cs` fallback entry points for Xiaomi HyperOS 4 and Huawei HarmonyOS.
6. `31b10332317715a8a833607f5035fece81f84f32` (`2026-12-05`, `v2026.12.05`): Verifies official RimWorld `1.7.5028 rev893` release compatibility (`0` additional port changes required; `RefCheck`/`NameCheck` `0` missing across 10 builds `1.7.4982`–`1.7.5028`) and updates `README.md`, `BUILDING.md`, and `docs/TECHNICAL.md`.

---

## 2. Seven-Dimension Technical Compatibility Evaluation

### 2.1 Android Build Pipeline Changes (`host/build-all.sh`, `host/stage.sh`, `host/build.sh`)

- **10-step build graph (`[SOURCE-INSPECTED]`)**: `host/build-all.sh` inserts `bash windowing/build.sh` as **step 4** (immediately after `bash host/stage.sh build` and before `bash mobile/build.sh`), expanding the deterministic build sequence from 9 steps to 10 steps:
  `patch` → `hooks` → `stage` → **`windowing`** → `mobile` → `workshop` → `setup` → `corelib` → `native` → `apk`.
- **Compile-time vs. runtime version compatibility (`[SOURCE-INSPECTED]`)**:
  - `windowing/build.sh` compiles `windowing/PortWindowing.cs` into `build/PortWindowing.dll` referencing `$RIMWORLD_DIR/Waylith.Windowing.dll` (`need "$GAME_REFS/Waylith.Windowing.dll" "Waylith.Windowing.dll (RimWorld 1.7.5028+)"`). Consequently, **building** the APK at `v2026.12.05` requires a local RimWorld `1.7.5028+` directory containing `Waylith.Windowing.dll`.
  - Keeping `PortWindowing.dll` separate from `PortHooks.dll` preserves backward runtime compatibility of the built APK with older `1.7.4982`–`1.7.5005` game folders imported on-device.
- **Conditional `Rendering/` directory staging (`[SOURCE-INSPECTED]`)**: RimWorld `1.7.5028` removed the top-level `Rendering/` folder present in `1.7.4998`. `host/stage.sh` updated `cp -r "$GAME/Rendering"` to `[ -d "$GAME/Rendering" ] && cp -r "$GAME/Rendering" ...`.
- **Android resource & Java activity packaging (`[SOURCE-INSPECTED]`)**: `host/build.sh` now compiles `host/java/com/local/waylith/port/PortToolsActivity.java` alongside `SetupActivity.java` and `DocumentsProvider.java`, runs `aapt2 compile` over vector drawables and `xml/shortcuts.xml` (`host/res/` + `host/res-tester/`), rewrites `android:targetPackage` inside `shortcuts.xml` to `$TEST_PACKAGE` when building side-by-side test packages, and packages `PortWindowing.dll` into the APK (`setup/Setup.cs` adds `"PortWindowing.dll"` to `Ours`).
- **Unchanged pinned dependencies (`[SOURCE-INSPECTED]`)**: `host/fetch-deps.sh` (`a2be48e6...`) and `host/env.sh` (`2b39cd1c...`) are byte-for-byte identical between `26f3d587` and `31b10332`.

### 2.2 `Waylith.Windowing` Adapter (`windowing/PortWindowing.cs`, `host/glfw/glfw_android.c`, `mobile/ResolutionChoice.cs`)

- **Architectural change in RimWorld `1.7.5028` (`[SOURCE-INSPECTED]`)**: RimWorld `1.7.5028` replaced direct `Brutal.Glfw.dll` window/event dispatch with a new `2.78 MB` managed `Waylith.Windowing.dll` (`IPlatform` / `IWindow` / `WindowingPlatform.Run` event-driven host abstraction) and ceased applying `OnResolutionChanged` resize events while in borderless window mode.
- **Port17 adapter mechanics (`[SOURCE-INSPECTED]`)**:
  - `hooks/StartupHook.cs` (`StartWindowingIfPresent()`) checks whether `Waylith.Windowing.dll` exists in `AppContext.BaseDirectory`; if present, it loads `PortWindowing.dll` and invokes `PortWindowing.Bootstrap.Install()`.
  - `PortWindowing` Harmony-prefixes `Waylith.Windowing.WindowingPlatform.Run` (passing `Headless` / `Offscreen` configurations through untouched) and implements `IPlatform` / `IWindow` directly over Port17's native `libglfw.so` (`glfw_android.c`), exposing Vulkan surface extensions (`VK_KHR_surface`, `VK_KHR_android_surface`), touch-to-pointer/keyboard input forwarding, and new `glfwSetAndroidSurfaceCallback` native `ANativeWindow` attach/detach notifications.
  - `mobile/ResolutionChoice.cs` prefixes `Screen.SetResolutionRaw` on `1.7.5028+` to invoke `glfwSetWindowSize` directly so resolution scaling (`720p` / `900p` / `1080p` / native) continues to work under borderless mode.

### 2.3 Vulkan and Graphics Changes (`mobile/KeptSetUse.cs`, `vulkan_interpose.c`)

- **`vulkan_interpose.c` unchanged (`[SOURCE-INSPECTED]`)**: `host/vulkan/vulkan_interpose.c` has zero diffs between `26f3d587` and `31b10332`.
- **Persistent descriptor-set texture liveness (`mobile/KeptSetUse.cs`, `[SOURCE-INSPECTED]`)**:
  - *Problem fixed*: On `>= 1.7.4998`, `Waylith.Engine.Rendering.MeshBatchRenderer` retains persistent descriptor sets across frames (`keptSets` / `instancedSets`) without re-binding textures each frame. After 10 minutes, `PortMobile.ColdTextures` previously misclassified still-visible batch textures as unused, evicting them and causing synchronous main-thread texture reload/readback frame spikes.
  - *Mechanism*: Every 16th frame (staggered by `bindingId & 15`), `KeptSetUse` inspects live retained descriptor sets and marks their bound textures as recently used (`[AUTHOR-MEASURED]` ~`8–10 µs/frame` in upstream commit `c86eb66`), toggleable via `markKeptSets=0` in `mobile.txt`.
- **Mali-G720 watch item (`BLK-GPU-MALI-01`)**: MediaTek Dimensity 9300+ / Mali-G720 `mali_gralloc` swapchain compatibility remains an open hardware verification item checked automatically by `SafeAdbClient.discover_device_profile()`.

### 2.4 Scheduling, Runtime, and Memory Changes

- **CoreCLR & scheduling unchanged (`[SOURCE-INSPECTED]`)**: `.NET 10.0.12` (`android-arm64`), `host/host.c` (`DOTNET_GCgen0size=0x2000000` 32 MiB Gen0, `TieredPGO`), `mobile/Sched.cs` (`jobBatches=8`), `mobile/FrameRate.cs` (`30/60/90/120` FPS caps + `Default`/`Frames`/`Ticks` schedule modes), and `mobile/MemTrim.cs` are unchanged.
- **Net memory/stutter impact**: `KeptSetUse.cs` prevents periodic multi-tens-of-milliseconds texture eviction/reload spikes during long (>10 minute) endurance sessions (`long_running_endurance`), directly improving steady-state frame-time `max` stability without disabling `ColdTextures` for genuinely unloaded map assets.

### 2.5 `ModPrep` (`v14 → v16`) and Harmony `3.0.4` Compatibility (`patch/ModPrep.cs`, `hooks/WaylithClr.cs`, `hooks/FieldInjection.cs`)

- **Harmony `3.0.4` & `WaylithClr` (`ModPrep` `RulesVersion = 15`, `[SOURCE-INSPECTED]`)**:
  - Steam Workshop Harmony updated to `3.0.4` (`brrainz.harmony`), adding `HarmonyMod.RuntimeIL.dll` which calls `System.Runtime.CompilerServices.WaylithClr.MethodBodyUpdater.PrepareMethodBody` and `GetDefinitionHandle` inside RimWorld's custom desktop `System.Private.CoreLib`.
  - Because Android runs stock `.NET 10.0.12` `libcoreclr.so`, `hooks/WaylithClr.cs` implements compatible stand-ins in `PortHooks.dll`, and `ModPrep` rule `RedirectWaylithClr` rewrites mod assembly references to `WaylithClr.*` from `System.Private.CoreLib` to `PortHooks` during on-device mod preparation (`RulesVersion` `14 → 15` invalidates stale `PreparedMods/` caches automatically).
- **Prepatcher / `Waylith.Injection` field injection emulation (`ModPrep` `RulesVersion = 16`, `[SOURCE-INSPECTED]`)**:
  - RimWorld 1.7's built-in Prepatcher (`Waylith.Injection`) lets mods add virtual instance fields (`[InjectedField]` / `[PrepatcherField]`) to vanilla classes (e.g., `Verse.Pawn`), supported on PC by custom CoreCLR object-layout hooks absent on stock Android CoreCLR.
  - `ModPrep` v16 (`EmulateInjectedFields`) scans mod assemblies for `[InjectedField]` / `[PrepatcherField]` accessors and rewrites their IL bodies to call `PortHooks.FieldInjection.GetFieldRef<TTarget, TField>(target, slotId)` backed by GC-safe `ConditionalWeakTable<object, InjectedFieldBox<TField>>` per-slot tables (`hooks/FieldInjection.cs`).
- **Impact on Colony Autonomy**:
  - `ColonyAutonomy.SmokeTest` and `ColonyAutonomy.Core` do **not** rely on Prepatcher field injection (avoiding `ConditionalWeakTable` lookup overhead on hot paths), while `ModPrep` v16 ensures compatibility when running alongside Harmony `3.0.4` and third-party Workshop mods.
  - `tools/device_lab/builder.py` and `tools/device_lab/redactor.py` dynamically propagate `modprep_rules_version = 16` from `upstream/port17.lock.json` into build manifests and schema-v1.1.0 benchmark reports.

### 2.6 Performance Telemetry and RPC Protocol Changes (`mobile/Perf.cs`, `mobile/Agent.cs`)

- **Zero protocol changes (`[SOURCE-INSPECTED]`)**:
  - `mobile/Perf.cs` (`1a5ac9f75271e4cf7153d1aa0a906d399e8fd51d249e2ac88b34ac3a921277c4`), `mobile/FrameRate.cs` (`15e69eed...`), and `mobile/Agent.cs` (`dbcc62f666bec8f862b0e88770c739bf7c2313926a7cedbb51592ac410aeb6c9`) are **byte-for-byte identical** between `26f3d587` and `31b10332`.
  - All `[mobile] perf:` 5-second log lines, `[mobile] perf: scene set (...)`, `perftest.txt`, `perfcmd.txt` (`load=`, `menu=1`), `mobile.txt` (`frameRate=`, `schedule=`), and loopback TCP JSON-RPC (`agent.txt`) contracts remain 100% compatible with `CA Device Lab`.

### 2.7 Changes Affecting `CA Device Lab` Automation (`PortToolsActivity`, `mobile/PortTools.cs`)

- **HyperOS 4 / HarmonyOS fallback UI (`[SOURCE-INSPECTED]`)**:
  - Commit `b1dfd7e` added `PortToolsActivity` (`android:exported="true"`, not `MAIN`/`LAUNCHER`) for launcher static shortcuts (`export`, `reimport`, `files`) and a subtle boot-time top-right `"Tools"` `PopupWindow` (`mobile/PortTools.cs`) during initial game startup.
  - `Entry.cs` calls `PortTools.NotifyGameReady()` as soon as the main menu (`UIRoot_Entry`) initializes, automatically dismissing the boot-time `PopupWindow` before any smoke test or benchmark gameplay begins.
- **Side-by-side `TEST_PACKAGE` isolation preserved (`[SOURCE-INSPECTED]`)**:
  - `host/build.sh` rewrites both `AndroidManifest.xml` (`package="$TEST_PACKAGE"`, `authorities="${TEST_PACKAGE}.documents"`) and `res-tester/xml/shortcuts.xml` (`android:targetPackage="$TEST_PACKAGE"`), ensuring `com.local.waylith.port.calab` installs and runs completely isolated from `com.local.waylith.port` with zero provider or shortcut collisions.
- **`CA Device Lab` updates applied in this commit**:
  1. `upstream/port17.lock.json` updated to `v2026.12.05` (`31b10332317715a8a833607f5035fece81f84f32`, tree `33f01badee90c6177083968790c3478b609c7c70`) with **25** verified file SHA-256 digests.
  2. `tools/device_lab/builder.py` (`PORT17_BUILD_STEPS`) updated to the exact 10-step build graph inserting `bash windowing/build.sh` at step 4.
  3. `tools/device_lab/integrity.py` (`verify_rimworld_installation`) updated to require `Waylith.Windowing.dll` and RimWorld `>= 1.7.5028` for compile-time builds against `v2026.12.05`, and to explicitly refuse archive files (`.zip`, `.7z`, `.rar`, etc.) as `RIMWORLD_DIR`.

---

## 3. Dependency Download Size & Disk Footprint Audit (`host/fetch-deps.sh`)

Audited directly from `host/fetch-deps.sh` and `BUILDING.md` at `31b10332317715a8a833607f5035fece81f84f32` (zero downloads executed without owner authorization):

- **Total compressed network download size**: **`~2.5 GB`** across SHA-256-verified official vendor archives (Android NDK `r23b` `23.1.7779620` & `r27c` `27.2.12479018`, Android SDK `platforms/android-34` r2 + `build-tools 34.0.0` + `platform-tools 37.0.1`, Eclipse Temurin JDK `11.0.14.1+1`, `.NET 10.0.12` `Microsoft.NETCore.App.Runtime.android-arm64` + `Crossgen2.win-x64`, `Microsoft.Net.Compilers.Toolset 4.11.0`, `Mono.Cecil 0.11.6`, `ilspycmd 9.1.0.7988`, NuGet libraries, KTX-Software `4.4.0`, Slang `v2026.19` shallow clone, and Noto Color Emoji `v2.042`/`3.002`).
- **Unpacked `DEPS_DIR` footprint**: **`~9.0 GB`** (with cached archives retained for idempotent re-verification).
- **Total external `<LAB_HOME>` workspace footprint during APK build**: **`~13.0–14.5 GB`** (including Slang host/Android native build intermediates and staged APK artifacts; workstation preflight verified `> 120 GiB` free on `C:`).
