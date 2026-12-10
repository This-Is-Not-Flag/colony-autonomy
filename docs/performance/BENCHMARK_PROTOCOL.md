# Reproducible Benchmark and Measurement Protocol (`CA-001`)

- **Schema Reference**: [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.0.0`)
- **Validator Tool**: [`tools/validate_benchmarks.py`](../../tools/validate_benchmarks.py)
- **Related Specification**: [`DEVICE_LAB_SPECIFICATION.md`](../architecture/DEVICE_LAB_SPECIFICATION.md)

---

## 1. Epistemic Rule: Benchmark Classes and Anti-Fabrication Boundary

Every benchmark run MUST declare its `benchmark_class` and `verification_status`. Synthetic or remote host timings must **never** be presented as physical Android gameplay results:

| Benchmark Class | Execution Environment | Storyteller / Randomness | Primary Question Answered | Valid Statuses |
| :--- | :--- | :--- | :--- | :--- |
| **`controlled_overhead`** | Physical ARM64 Android (`CA Device Lab`) or Local PC RimWorld 1.7 | Disabled (`DebugSettings.enableStoryteller = false`, identical seed/save/camera) | Exact CPU/TPS/GC/memory delta of Colony Autonomy AI or a specific `CA-003` optimization patch against identical workload. | `LOCAL_VERIFIED`, `NOT_TESTED` |
| **`divergent_autonomous_gameplay`** | Physical ARM64 Android or Local PC RimWorld 1.7 | Enabled (normal storyteller & legitimate incidents across multi-quadrum/year runs) | Decision quality, adaptation, crisis recovery, survival rate, and long-duration memory/thermal stability as colony state diverges. | `LOCAL_VERIFIED`, `NOT_TESTED` |
| **`synthetic_algorithm`** | Remote Agent VM (`.NET 10` x86_64) or GitHub Actions CI | Deterministic mock `ColonyStateSnapshot` seeds | Pure `ColonyAutonomy.Core` scoring latency, HTN node bounds, zero-allocation invariants, hysteresis stability, and schema validation. | `REMOTE_VERIFIED` |
| **`physical_device_qualification`** | Physical ARM64 Android smartphones/tablets only | Controlled + long-duration endurance suites | Official milestone sign-off (`<= 5%` TPS regression, `<= 50 MiB` steady-state RAM delta, 30/60 FPS pacing, thermal envelope, zero ANR/crash/save corruption). | `LOCAL_VERIFIED` |

---

## 2. Required Metrics and Verified Runtime Instrumentation Compatibility

All 25 metrics required by CA-001 Section 12 were audited against Port17's actual `.NET 10.0.12` CoreCLR + Waylith Vulkan 1.3 runtime (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`):

| Metric Group | Required Metrics | Verified Collection Source on Port17 / Android | Runtime Compatibility & Limitations |
| :--- | :--- | :--- | :--- |
| **Frame Pacing** | `avg_fps`, `frame_time_ms` (`p50`, `p95`, `p99`, `max`, `spike_count_over_33ms`, `spike_count_over_50ms`) | `PortMobile.Perf` (`frameTimes` array in `mobile/Perf.cs:42,224–226`) + `adb shell dumpsys gfxinfo <pkg> framestats` | **Verified compatible.** Note: `PortMobile.Perf` currently logs median (`p50`), `p99`, and `longest`; `p95` and spike counts come from `dumpsys gfxinfo framestats` or a non-invasive CA telemetry listener. |
| **Simulation Throughput** | `actual_tps`, `target_tps`, `tick_duration_ms` (`mean`, `p95`, `p99`) | `Find.TickManager.TicksGame` delta (`mobile/Perf.cs:220`, `mobile/Counters.cs:189`), `60 * TickRateMultiplier`, `TickManager.MeanTickTime`, Harmony stopwatch around `TickManager.DoSingleTick` | **Verified compatible.** Vanilla `GlobalControlsUtility` reports `1000 / MeanTickTime` (theoretical max); always record **actual wall-clock ticks/sec** alongside `MeanTickTime`, as `PortMobile.Counters` does. |
| **CPU & Core Clocks** | `cpu_usage_pct` (`process`, `main_thread`, `render_thread`) + core clock `cur/max MHz` | `/proc/self/stat`, `/proc/self/task/<tid>/stat`, `/sys/devices/system/cpu/cpu<N>/cpufreq/scaling_cur_freq` (`mobile/Perf.cs:255–302`) | **Verified compatible on Android.** Crucial because OEM thermal governors silently throttle `scaling_max_freq`; raw FPS without core clock/cycle context is misleading (`docs/OVERVIEW.en.md:37`). |
| **GPU Utilization** | `gpu_usage_pct`, Vulkan command counts & GPU memory | Adreno: `/sys/class/kgsl/kgsl-3d0/gpubusy` (if world-readable); Vulkan interposer `PORT17_VULKAN="frames=..."` & `Waylith.Graphics.GpuMemoryTracker` (`mobile/Temporaries.cs:130`) | **Device-dependent.** Non-root Android 13–15 restricts `kgsl` / Mali GPU busy sysfs on some OEM ROMs; record `null` with `unmeasured_metrics_reasons` when kernel-blocked rather than estimating. |
| **Memory** | `android_pss`, `process_rss`, `managed_heap`, `native_heap`, `gpu_allocated`, `steady_state_ai_delta` | `adb shell dumpsys meminfo <pkg>` (`TOTAL PSS`, `Native Heap`), `/proc/self/status` (`VmRSS`, `VmSwap`), `GC.GetGCMemoryInfo().HeapSizeBytes` / `TotalCommittedBytes`, `GpuMemoryTracker` | **Verified compatible.** Note unified memory on Android: Vulkan buffers/textures count toward process limits monitored by OEM watchdogs (~6 GiB kill threshold noted in `vulkan_interpose.c:23`). |
| **Garbage Collection** | `allocation_rate_mib_per_s`, `gen0_count`, `gen1_count`, `gen2_count`, `total_pause_ms`, `max_pause_ms` | `GC.GetTotalAllocatedBytes(false)`, `GC.CollectionCount(0/1/2)`, `GC.GetTotalPauseDuration()` (`mobile/Perf.cs:204–208,236–238`) | **Verified compatible on .NET 10 CoreCLR.** |
| **Thermal & Energy** | `end_thermal_status`, `start_temp_celsius`, `peak_temp_celsius`, `battery_drain_mah`, `avg_power_mw` | `adb shell dumpsys thermalservice` (`ThermalStatus 0..6`), `adb shell dumpsys battery` (`temperature / 10.0`), `BatteryManager` `CHARGE_COUNTER` (`µAh`) & `VOLTAGE_NOW` (unplugged runs) | **Verified via ADB.** Accurate energy (`mAh`/`mW`) requires running over Wi-Fi ADB (`adb connect`) or temporarily disabling USB charging (`dumpsys battery unplug` does **not** stop hardware VBUS current on all phones — document connection mode!). |
| **Lifecycle Timings** | `startup`, `def_and_mod_load`, `save_write`, `save_load` (ms) | `PortHooks.PortPlatform.StartedAtTick` (`Environment.TickCount64` at startup hook → `UIRoot_Entry.Init`, `mobile/Entry.cs:106`), stopwatch around `GameDataSaveLoader.SaveGame` / `LoadGame` | **Verified compatible.** Never use `/proc/self/stat` kernel process start time on Android because Zygote pre-forks processes minutes earlier (`mobile/Entry.cs:103`). |
| **Stability** | `crash_count`, `anr_count` | `adb shell dumpsys activity exit-info <pkg>`, `<ext>/logs/stderr.txt` / `stderr-1.txt`, `Diagnostics.java` crash summary | **Verified compatible.** |

### 2.1 External Profiler Compatibility Notes
- **`simpleperf` (NDK / Android system profiler)**: **Fully compatible** with Port17's `.NET 10` CoreCLR! Setting `DOTNET_PerfMapEnabled=3` in `<game>/runtime.env` (`host/host.c:709`) causes CoreCLR to emit `perf-<pid>.map` resolving JIT-compiled managed frames in native `simpleperf` flamegraphs (`host/perf-profile.sh`). *(Enable only during profiling runs, not throughput benchmarks, as `PerfMap` adds ~3% startup overhead.)*
- **Perfetto (`adb shell perfetto`)**: **Compatible** for system-wide CPU scheduling, thread states, `ftrace` frequency scaling, surfaceflinger frame timelines, and `heapprofd` native allocations.
- **Android GPU Inspector (AGI)**: **Limited / device-gated** — requires specific Pixel/Snapdragon production driver support or debuggable manifest builds; treat as optional GPU deep-dive instrumentation rather than a mandatory baseline dependency.

---

## 3. Mandatory Benchmark Metadata (`schemas/benchmark-report.schema.json`)

Every valid benchmark report JSON MUST record:

1. **Device**: `model`, `soc`, `ram_mib`, `android_version`, `gpu_model`, `gpu_driver_version`, `device_alias_redacted`.
2. **Software**: `rimworld_version` (e.g., `1.7.4998`), `upstream_repo`, `upstream_commit` (`40-hex`), `ca_commit` (`40-hex`), `dotnet_runtime_version` (`10.0.12`), `active_dlcs` (array), `active_mods` (ordered packageIds), `mod_count`.
3. **Workload**: `scenario_id`, `scenario_category`, `population_tier` (`3`, `10`, `30`, `50`, `100`, `200`), `pawn_count`, `animal_count`, `map_size` (e.g., `250x250`), `save_id_hash` (`SHA-256`), `simulation_speed` (`1x`, `2x`, `3x`, `4x`), `target_fps_cap` (`30`, `60`, `90`, `120`), `port17_schedule_mode` (`default`, `frames`, `ticks`), `ca_performance_profile`, `ca_autonomy_mode`, `ca_strategic_profile`.
4. **Protocol**: `thermal_start_celsius`, `thermal_start_status` (`0..6`), `warmup_seconds`, `measurement_seconds`, `repeat_index`, `repeat_count`, `adb_connection_mode` (`usb` vs `wifi_unplugged`), `tool_versions`.

---

## 4. Workload Matrix (Section 12)

### 4.1 Population Tiers
- **`3` pawns** — Early crashlanded/tribal baseline (measures fixed per-tick framework overhead).
- **`10` pawns** — Typical mid-game mobile colony.
- **`30` pawns** — Large established colony.
- **`50` pawns** — Heavy late-game mobile colony.
- **`100` pawns** — High-load reference benchmark (directly comparable to Port17's upstream 100-colonist reference save: `[AUTHOR-MEASURED]` 57 FPS / 359 TPS at 3×, 60 FPS cap).
- **`200` pawns** *(Optional Stress Tier)* — Extreme scalability stress test to verify graceful degradation, bounded caches, and absence of OOM/ANR crashes (not a promised 60 FPS gameplay tier).

### 4.2 Required Scenario Categories
1. `normal_operation` — Balanced daily work, cooking, hauling, research, and sleep cycles.
2. `construction_heavy` — Multi-room blueprint expansion, mining, and material hauling bursts.
3. `resource_shortage` — Low food / zero components / power brownout forcing replanning & backoff (verifies zero infinite-retry thrashing!).
4. `pathfinding_heavy` — Complex multi-wing mountain/urban layouts with dense door/region transitions.
5. `large_animal_population` — Grazing pens, hauling/combat animals, breeding & culling thresholds.
6. `combat` — Active multi-group enemy raid / mechanoid cluster with drafting, gunfire, fires, and post-battle rescue/tending.
7. `large_inventory` — Late-game multi-zone shelves (`15,000+` map things) testing `ResourceCounter` and haul-destination queries.
8. `late_game_infrastructure` — Large power grids, multi-bench `BillStack` chains, hydroponics, and DLC facilities.
9. `long_running_endurance` — `>= 60` minutes real-time continuous 3× autonomous simulation testing steady-state memory growth, GC heap fragmentation, and sustained thermal equilibrium.

---

## 5. Controlled Execution Protocol

1. **Thermal Precondition**: Device battery/skin temperature must start within **`<= 34.0 °C`** (`thermal_start_status == 0` / `NONE`), screen brightness fixed, and background apps closed.
2. **JIT & TieredPGO Warm-Up**: After `Game.FinalizeInit` and `PortMobile.MemTrim` complete (`~3` frames post-load), run **`30 seconds` of warm-up** before recording steady-state metrics. (Port17 measurements showed `.NET 10` `TieredPGO` takes `10–12 seconds` post-load at 3× speed to promote hot simulation methods to optimized Tier-1 native code.)
3. **Measurement Window & Interleaved Repeats**:
   - Standard controlled window: **`120 seconds`** (`24` five-second `PortMobile.Perf` intervals; ~1.3 in-game days at 3× speed — short enough that day/night colonist sleep schedules overlap identically from the saved start tick!).
   - Minimum **`3` repeats** per configuration (`repeat_count >= 3`). When comparing Baseline (`A`, Classic Mode) vs Candidate (`B`, Observer Mode or Optimization Patch), execute interleaved **`A1 → Cooldown → B1 → Cooldown → A2 → Cooldown → B2 → Cooldown → A3 → Cooldown → B3`** (or back-to-back live `perfcmd.txt` switching for micro-patches) and report median + min/max/IQR variance.
4. **Provisional Acceptance Gates (Section 11.1)**:
   - Autonomous AI steady-state TPS regression vs Classic Mode on identical `controlled_overhead` saves: **`<= 5.0%`**.
   - Autonomous AI steady-state memory delta (managed heap + native RSS): **`<= 50.0 MiB`**.
   - Unbounded memory drift over `long_running_endurance`: **`0` unexplained linear growth slope** after initial Tier-1 JIT/atlas stabilization, `0` crashes, `0` ANRs, `0` save corruptions.
