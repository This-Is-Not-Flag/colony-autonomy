# Android Performance Methodology Audit, Bottleneck Evaluation, and Baseline Engineering Plan (`CA-002`)

> [!IMPORTANT]
> **Epistemic & Non-Speculative Optimization Discipline (`AGENTS.md` Sections 1 & 5)**
> - Priorities 1–4 (**Simulation correctness → Stability & reliability → Android performance → Legitimate gameplay mechanics**) strictly govern every performance decision.
> - **Zero physical-device metrics are claimed from synthetic or desktop runs.** All physical ARM64 Android runtime measurements remain `LOCAL_REQUIRED` / `NOT_TESTED` until executed on an authorized physical Android device against a verified, legally acquired local RimWorld `1.7.5028 rev893` installation.
> - **No speculative engine patches**: Every optimization candidate below is a structured engineering hypothesis equipped with a concrete measurement plan, expected benefit, regression risk analysis, reversible toggle requirement, and paired before/after validation protocol. No invasive RimWorld/Port17 optimization patch may be merged before physical baseline profiling confirms the bottleneck.

---

## 1. Audit of Existing Android Performance Measurement Methodology

Auditing [`BENCHMARK_PROTOCOL.md`](BENCHMARK_PROTOCOL.md), [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.1.0`), and Port17 `v2026.12.05` (`31b10332317715a8a833607f5035fece81f84f32`) identified six critical methodology pitfalls on ARM64 Android and established how `CA Device Lab` resolves each without distorting measurements:

### 1.1 Per-Frame Percentiles vs. 5-Second Interval Summaries (`PortMobile.Perf`)

- **Audit Finding**: Stock `PortMobile.Perf` (`mobile/Perf.cs:224–238`) sorts `frameTimes` inside each 5-second reporting interval and logs that interval's median (`50%`), `99%`, and `longest` (`max`) frame duration, then resets its buffer. Taking the median across 24 five-second interval `p99` values (`120 s` window) does **not** equal the true pooled per-frame 99th percentile over all ~7,200 frames (and underestimates tail spikes concentrated in a subset of intervals). Furthermore, unmodified stock `Perf.cs` does not emit `p95` or `>33.3 ms` / `>50.0 ms` frame spike counts.
- **Methodology & Tooling Enforcement**:
  1. **Baseline (`CA-002`, unmodified stock Port17)**: `aggregate_steady_state_samples()` filters strictly to `[warmup_seconds, warmup_seconds + measurement_seconds]` for a single `scene_count`, reports the mathematically exact global `frame_time_ms.max` (`max` of interval maxima), leaves pooled `frame_time_ms.{p50,p95,p99}` and spike counts explicitly `null` when aggregating across multiple 5s intervals, and records the labeled 5-second interval distribution (`median_of_interval_p50_ms`, `median_of_interval_p99_ms`, `max_of_interval_p99_ms`) in `variance_and_limitations`.
  2. **Modded Instrumentation (`CA-003` / `CA-005`)**: Once Colony Autonomy's in-process telemetry collector is active, record preallocated fixed-size frame-time and tick-time histograms (`0..200 ms` in `0.1 ms` bins + exact `>33.33 ms` and `>50.00 ms` counters, zero heap allocations per frame) across the full steady-state window to populate true pooled `p50`, `p95`, `p99`, `max`, and spike counts.

### 1.2 Vulkan `NativeActivity` Frame Timing vs. `dumpsys gfxinfo`

- **Audit Finding**: Port17 renders via Waylith's Vulkan 1.3 backend directly to an `ANativeWindow` inside a `NativeActivity` (`host/host.c` + `PortWindowing.dll`), completely bypassing Android `hwui` (`RenderThread`) `View` rendering. On most Android 13–15 builds, `adb shell dumpsys gfxinfo <pkg> framestats` emits `0` populated frame rows for Vulkan `NativeActivity` surfaces.
- **Methodology & Tooling Enforcement**: `SafeAdbClient.probe_gfxinfo()` probes `framestats` while the PID is live and fails closed (`supported: false`) when `0` populated rows exist, designating `PortMobile.Perf` swapchain timestamps (corroborated optionally by Perfetto `android.surfaceflinger.frametimeline` during `CA-003` profiling) as the authoritative frame-timing source.

### 1.3 Realized Wall-Clock TPS vs. Vanilla RimWorld HUD TPS

- **Audit Finding**: Vanilla RimWorld's on-screen speed readout (`GlobalControlsUtility`) estimates throughput from `1000 / MeanTickTime`, ignoring render-thread wait time, frame-rate limiter sleep, and `FrameRate` tick-per-frame caps. When render-bound on mobile GPUs, HUD TPS overstates actual simulation progress.
- **Methodology & Tooling Enforcement**: `actual_tps` is measured strictly from wall-clock `Find.TickManager.TicksGame` deltas over each steady-state interval (`Perf.cs:220`), compared against nominal `target_tps` (`360.0` TPS at `3x` / `Superfast`), with `mobile.txt` explicitly pinning `frameRate=60` and `schedule=0` (`Default`) pre-launch and `runner.py` verifying applied `frames=60 schedule=0` in PID-scoped logs.

### 1.4 Unified Memory Accounting & Live In-Process `meminfo` Capture

- **Audit Finding**: Two defects commonly invalidate Android memory benchmarks: (1) querying `dumpsys meminfo` after `am force-stop` returns empty/`0` PSS, and (2) measuring only `GC.GetTotalMemory` misses native `Waylith` meshes, Slang/Vulkan staging buffers, and `libcoreclr.so` unmanaged allocations that count toward Android's `lmkd` (Low Memory Killer Daemon) footprint on unified-memory SoCs.
- **Methodology & Tooling Enforcement**: `SafeAdbClient.read_meminfo()` verifies `pidof` before **and** after `dumpsys meminfo <pid>` **before** stopping the app, rejecting any post-stop sample (`captured_while_running == false`), and uses **`android_pss`** (`TOTAL PSS`) alongside `Native Heap`, `Graphics`, `TOTAL RSS`, and CoreCLR GC allocation rate (`MB/s`) + cumulative GC pause (`ms`).

### 1.5 Heterogeneous `big.LITTLE` Thermal Clock Scaling & Cooldown Discipline

- **Audit Finding**: Modern ARM64 SoCs (Snapdragon 8 Gen 2/3, 7+ Gen 2/3, Dimensity 8300/9300) begin lowering prime/big-core `scaling_max_freq` once skin/battery sensors cross `~37–39 °C` (`PowerManager.THERMAL_STATUS_LIGHT`/`MODERATE`), causing `20–40%` TPS drops that masquerade as code regressions if back-to-back trials start warm.
- **Methodology & Tooling Enforcement**:
  - Pre-run and inter-repeat cooldown enforces `battery_temp_celsius <= 34.0 °C` and `thermal_status == 0` (`NONE`), with `<= 2.0 °C` start drift across paired `A/B` runs.
  - Continuous polling records `ThermalHistory` (`peak_temp_celsius`, `max_thermal_status`) alongside `Perf.cs` prime-core clock ratios (`at <cur>/<max> MHz`), aborting fail-closed if sensors are unavailable, `thermal_status >= 3` (`SEVERE`), or `battery_temp_celsius > 43.0 °C`.

### 1.6 USB Charging Contamination of Battery / Energy Measurements

- **Audit Finding**: Standard USB ADB continuously supplies `5V` bus current, clamping or increasing `BatteryManager` `CHARGE_COUNTER` (`µAh`) and slightly raising PMIC charging temperature.
- **Methodology & Tooling Enforcement**: Primary throughput and frame-pacing baselines run over deterministic USB ADB (`adb_connection_mode: "usb"`) with `battery_drain_mah` and `avg_power_mw` left explicitly `null`. Dedicated power/endurance characterization runs over unplugged Wi-Fi ADB (`adb_connection_mode: "wifi_unplugged"`) using `CHARGE_COUNTER` (`µAh`) delta across a `>= 30–60` minute steady-state window on devices whose fuel-gauge HAL exposes monotonic `µAh` counters.

---

## 2. Non-Speculative Bottleneck & Optimization Candidate Evaluation

No subsystem below is claimed as an active bottleneck prior to physical `CA-002` baseline execution. Each candidate defines the exact profiling trigger and controlled validation procedure required before implementation in `CA-003`–`CA-011`.

### Candidate `OPT-CPU-01` — Work-Scanning, Reachability, and Reservation Redundancy (`JobGiver_Work`)

- **Identified Bottleneck**: In mid-to-large colonies (`30–100` colonists) with dense hauling items (`large_inventory`) or multi-room construction queues (`construction_heavy`), `RimWorld.JobGiver_Work` iterates `WorkGiver` scanners per searching pawn on the main simulation thread, repeatedly re-evaluating material-starved blueprints, already-reserved haulables, or disconnected regions within the same tick.
- **Evidence / Reproducible Measurement Plan**: Collect a 30-second `simpleperf` call-graph profile (`DOTNET_PerfMapEnabled=3` in `<ext>/game/runtime.env` during profiling runs only, never during throughput baselines) on the `50`- and `100`-colonist controlled saves; proceed **only if** `JobGiver_Work` / `WorkGiver_Scanner` accounts for `>= 12%` of main-thread inclusive CPU samples.
- **Expected Benefit**: `8–20%` reduction in main-thread tick time on `50–100` colonist construction/hauling-heavy workloads (`+15–45` realized TPS when CPU-bound below `360` TPS at `3x`).
- **Regression Risks**: Stale cache entries could cause a pawn to skip a newly unreserved item or newly reachable blueprint for one or more ticks, altering vanilla job priority semantics. Mitigated by scoping any negative-result cache **strictly to a single tick number** (`Find.TickManager.TicksGame`), invalidating immediately on reservation/designation/region-dirty hooks, and gating behind a live toggle (`optWorkScanCache=0|1`).
- **Before/After Validation Procedure**:
  1. Verify identical deterministic job assignments over 2,500 ticks on a seeded test map (`0` divergence test).
  2. Run `3` interleaved cooled `A/B` repeats (`120 s` steady state, `30 s` warm-up, `<= 34.0 °C` start) on `50p` and `100p` saves comparing `optWorkScanCache=0` vs `1`, requiring statistically positive `actual_tps` gain, `<= 0` memory/GC regression, and `0` crashes/ANRs/save errors.

### Candidate `OPT-CPU-02` — Production Bill Stockpile Counting Overhead (`RecipeWorkerCounter.CountProducts`)

- **Identified Bottleneck**: Autonomous colony profiles maintaining `20–50+` `"Do until you have X"` (`RepeatMode == TargetCount`) bills across workbenches can trigger repeated `RecipeWorkerCounter.CountProducts` scans across map stockpiles/shelves when bills lack narrow ingredient/zone scopes or when vanilla `ResourceCounter` fast paths are bypassed by filter settings.
- **Evidence / Reproducible Measurement Plan**: Measure inclusive `Bill_Production.ShouldDoNow` and `RecipeWorkerCounter.CountProducts` CPU share via `simpleperf` on `50p`/`100p` `late_game_infrastructure` saves, plus micro-stopwatch counters around bill evaluation.
- **Expected Benefit**: Eliminates `O(Bills × StockpileThings)` spikes during autonomous bill management (`3–10%` main-thread CPU reduction in late-game workshop colonies).
- **Regression Risks**: Using `Map.resourceCounter` when a bill specifies non-default hit-points, quality, tainted/biocoded flags, or specific `LookIn` storage groups would miscount inventory and over/under-produce items. Mitigated by: (a) designing Colony Autonomy's bill generator to emit clean `ResourceCounter`-eligible default filters whenever specialized quality/HP filters are unnecessary, and (b) restricting any counter fast-path strictly to verified default-filter bills with a unit-tested parity assertion against vanilla `CountProducts`.
- **Before/After Validation Procedure**: Property-based equivalence tests comparing fast-path counts against vanilla `CountProducts` across mixed quality/HP/tainted/shelf inventories, followed by `3` interleaved physical Android `A/B` repeats on `50p` `late_game_infrastructure`.

### Candidate `OPT-CPU-03` — Colony Autonomy Observation & Planner Self-Overhead Bounding

- **Identified Bottleneck**: Naive autonomous colony mods scan `Map.listerThings.AllThings` (`15,000+` objects), invoke `PathFinder.FindPath` per candidate blueprint cell, and re-score all colonists every tick — which would violate Colony Autonomy's `<= 5.0%` paired TPS regression ceiling on mobile ARM64 CPUs.
- **Evidence / Reproducible Measurement Plan**: Built-in high-resolution `Stopwatch.GetTimestamp()` instrumentation around CA's observation builder and planner tick (`mean_tick_overhead_us`, `p99_tick_overhead_us`, `max_frame_cumulative_ai_us`), paired with `controlled_overhead` physical Android benchmarks (`classic` vs. `observer` mode).
- **Expected Benefit**: Keeps steady-state AI overhead within `< 0.25 ms/tick` mean (`< 1.0 ms` per-frame cumulative slice across multi-tick `3x` frames) even at `100` colonists.
- **Regression Risks**: Over-throttling observation cadence could delay emergency response to raids, fires, or medical bleeding (`Priority 4/5`). Mitigated by event-driven `T0` tactical triggers (damage/raid/fire hooks) decoupled from prime-staggered `T1` (`60–250` ticks) operational and `T2` (`600–2,500` ticks) strategic evaluations (`ADR-0002`).
- **Before/After Validation Procedure**: Paired `3`-repeat `autonomy_mode_toggle_same_mods` physical Android benchmarks across `3, 10, 30, 50, 100` colonists verifying `tps_regression_pct <= 5.0%` and `steady_state_ai_delta <= 50.0 MiB` Android PSS.

### Candidate `OPT-MEM-01` — Managed Allocation & GC Pause Pressure in Tick and `OnGUI` Loops

- **Identified Bottleneck**: Although Port17 configures a `32 MiB` Gen0 budget (`DOTNET_GCgen0size=0x2000000`), high per-frame/per-tick allocation rates (`15–30+ MB/s` from LINQ iterators, delegate closures, `string.Format` UI labels, and boxed structs in `OnGUI`/mod hooks) trigger Gen0 collections every `1–2` seconds (`6–15 ms` stop-the-world pauses) and promote transient buffers into Gen1/Gen2, causing `>33 ms` background/blocking GC frame spikes.
- **Evidence / Reproducible Measurement Plan**: Measure baseline `gc.allocation_rate_mib_per_s`, `gen0/gen1/gen2` counts, and `total_pause_ms` from `PortMobile.Perf` both **paused (`0 TPS`)** (isolating pure `OnGUI`/rendering allocations) and at **`3x` speed** across `3–100` colonists, supplemented by `GC.GetAllocatedBytesForCurrentThread()` around Colony Autonomy hooks.
- **Expected Benefit**: Zero steady-state heap allocations (`~0 B/tick`) added by Colony Autonomy when Observer UI is closed, and `<= 0.5 MB/s` UI allocation rate when Observer UI is open (caching formatted strings at `2–4 Hz` refresh rather than `60 Hz` `OnGUI` rebuilds).
- **Regression Risks**: Reusing pooled buffers across ticks without clear ownership can introduce state aliasing bugs. Mitigated by immutable double-buffered value-type (`struct`) snapshots and fixed-capacity ring buffers with unit-tested allocation assertions (`ColonyAutonomy.Core.Tests`).
- **Before/After Validation Procedure**: Automated `.NET` allocation unit gate (`0` steady-state bytes allocated per planner evaluation) + paired physical Android `PortMobile.Perf` comparison verifying no statistically significant increase in `allocation_rate_mib_per_s` or `gc.total_pause_ms`.

### Candidate `OPT-MEM-02` — Long-Session Unified Memory & Texture Residency Drift

- **Identified Bottleneck**: Over `60–120` minute mobile sessions, retained pawn/job history references, uncompacted Large Object Heap (LOH) buffers, or Vulkan texture/descriptor caches can push `TOTAL PSS` upward until Android's `lmkd` terminates the process. (Note: Port17 `v2026.12.05` added `KeptSetUse.cs` to prevent false eviction/reload churn of active `MeshBatchRenderer` textures while keeping `ColdTextures` active for genuinely cold assets.)
- **Evidence / Reproducible Measurement Plan**: Execute a `60`-minute `long_running_endurance` baseline sampling `dumpsys meminfo <pid>` (`TOTAL PSS`, `Native Heap`, `Graphics`) every `60 s` and `PortMobile.MemDiag` (`memdump=T05`, `T30`, `T60` stored strictly in `<LAB_HOME>/private/`) to measure post-warmup PSS slope (`MiB/hour`).
- **Expected Benefit**: Flat steady-state `android_pss` plateau (`<= 50 MiB` total CA delta, `~0 MiB/hour` unbounded drift after minute 15) and zero `LOW_MEMORY` kills in `dumpsys activity exit-info`.
- **Regression Risks**: Aggressive manual `GC.Collect` calls cause severe `50–200 ms` frame stalls; Colony Autonomy must **never** invoke forced full GCs during gameplay, relying instead on bounded ring buffers and Port17's existing load-boundary `MemTrim`.
- **Before/After Validation Procedure**: `60`-minute `long_running_endurance` run on `30p`/`50p` colony verifying bounded PSS slope, `0` crashes/ANRs, and clean post-endurance save/reload round-trip.

### Candidate `OPT-FRAME-01` — Periodic Tick-Alignment & Autosave Frame-Time Spikes

- **Identified Bottleneck**: Frame-time `p99` and `max` spikes (`>33.3 ms` at 60 FPS, `>50 ms` jank) frequently occur when multiple periodic `HashIntervalTick` / modulo-`60`/`250`/`2500` tasks (or large custom mod `Scribe` serialization trees) execute on the exact same simulation tick, especially at `3x` speed where up to `6` ticks run inside a single `16.67 ms` frame budget.
- **Evidence / Reproducible Measurement Plan**: Correlate `PortMobile.Perf` `longest` (`frame_max_ms`) spikes with per-tick duration histograms and `GameDataSaveLoader.SaveGame` stopwatch timings across `30p`, `50p`, and `100p` baselines.
- **Expected Benefit**: Eliminates self-inflicted multi-evaluator frame spikes (`max_frame_cumulative_ai_us <= 1,500 µs`) and keeps Colony Autonomy's `Scribe` save payload `< 64 KiB` (`< 15 ms` incremental save write time on UFS flash).
- **Regression Risks**: Changing vanilla RimWorld `HashIntervalTick` schedules would alter simulation RNG/mechanics (prohibited). Staggering applies **exclusively** to Colony Autonomy's own `T1`/`T2` evaluators (using coprime tick intervals + deterministic map-ID phase offsets) and strict per-frame work-slice budgets that defer non-urgent `T2` planning to the next frame when cumulative AI time exceeds budget.
- **Before/After Validation Procedure**: Paired `50p` and `100p` physical Android benchmarks comparing `frame_time_ms.max` (and modded `p99` / `spike_count_over_33ms`) plus `save_write_ms` / `save_load_ms` across `3` repeats.

### Candidate `OPT-THERM-01` — Thermal Clock-Capping & Adaptive Render-Cadence Feedback (`60 → 30 FPS`)

- **Identified Bottleneck**: Continuous `60 FPS` Vulkan rendering + `3x` (`360` TPS) simulation saturates both GPU and prime CPU cores (~`4–7 W` SoC power), driving battery/skin temperature into `PowerManager.THERMAL_STATUS_MODERATE` (`2`) within `10–20` minutes on passively cooled phones, at which point vendor governors cap prime-core clocks (`e.g., 3.2 GHz → 1.8 GHz`) and collapse simulation TPS.
- **Evidence / Reproducible Measurement Plan**: Track `PortMobile.Perf` prime-core clock ratio (`at <cur>/<max> MHz`), `actual_tps` decay over time, `ThermalHistory` temperature trajectory, and unplugged Wi-Fi `battery_drain_mah` comparing fixed `frameRate=60` vs. fixed `frameRate=30` on `50p` over `30–60` minutes.
- **Expected Benefit**: Stepping render cap from `60 FPS` to `30 FPS` when `thermal_status >= 2` (Observer `Adaptive` / `Economy` profile) cuts Vulkan/UI presentation work by `~50%`, lowering SoC thermal dissipation and preserving prime-core clock headroom for simulation TPS without touching a single simulation rule.
- **Regression Risks**: Abrupt `60 ↔ 30 FPS` oscillation near a single temperature threshold causes visible judder. Mitigated by hysteresis (`step down at status >= 2 or >= 39.5 °C`, `restore 60 FPS only after >= 60 s at status <= 1 and <= 37.0 °C`), disabled during controlled fixed-cap `A/B` benchmarks, and explicitly selectable (`60 FPS` / `30 FPS` / `Adaptive`).
- **Before/After Validation Procedure**: Paired `30`-minute physical Android endurance runs comparing fixed `60 FPS` vs. `Adaptive` profile (`actual_tps` retention in minutes `15–30`, `peak_temp_celsius`, `end_thermal_status`, and `battery_drain_mah` on `wifi_unplugged`).

---

## 3. Controlled Physical-Device Baseline Scenario Matrix (`3, 10, 30, 50, 100` Colonists)

### 3.1 Universal Controlled Baseline Protocol Invariants

To ensure clean, apples-to-apples physical baselines (and future `CA-003`/`CA-005` `A/B` comparisons), all five tiers share identical controlled invariants:

1. **Software & Build Target**: Port17 `v2026.12.05` (`31b10332317715a8a833607f5035fece81f84f32`), RimWorld `1.7.5028 rev893`, `.NET 10.0.12` `android-arm64`, Harmony `3.0.4`, isolated package `com.local.waylith.port.calab`, `ModsConfig.xml` containing solely `brrainz.harmony` + `ludeon.rimworld` (Core; DLC tiers tested as separate explicit profiles if owned).
2. **Deterministic Save Fixtures (`LOCAL_REQUIRED`, Never Committed)**: Generated locally by the project owner from a fixed world seed (`"ca-baseline-17-v1"`, temperate forest, flat/small hills, `250x250` standard map size) with `DebugSettings.enableStoryteller = false` saved into the scenario/debug state so random raids/incidents cannot perturb `controlled_overhead` windows. Each save is named `ca_lab_baseline_<tier>p.rws` (kept strictly in `<LAB_HOME>/fixtures/`, referenced in public JSON solely by `save_id_hash = sha256:<64-hex>`).
3. **Applied Runtime & Graphics Settings**:
   - `mobile.txt` staged pre-launch: `frameRate=60`, `schedule=0` (`Default`).
   - `perftest.txt` staged pre-launch: `load ca_lab_baseline_<tier>p`, `speed 3` (`Superfast`, `360.0` nominal target TPS), `camera 24.0 125 125` (middle zoom centered on active base interior/courtyard), `interval 5.0`.
   - `Prefs.xml` pinned: `uiScale = 1.0`, `plantWindSway = true`, fixed native/1080p landscape resolution recorded via `adb shell wm size`.
4. **Thermal, Timing, and Repeat Discipline**:
   - Pre-trial start gate: `battery_temp_celsius <= 34.0 °C` and `thermal_status == 0`.
   - Warm-up window: **`30.0 s`** after `[mobile] perf: scene set` (absorbs post-load `MemTrim` and `.NET 10` `TieredPGO` Tier-1 recompilation).
   - Steady-state measurement window: **`120.0 s`** (`24` five-second `PortMobile.Perf` intervals).
   - Repeats: **`3` cooled repeats** per tier (`15` total physical baseline trials across the 5 tiers), plus one supplementary `wifi_unplugged` `30p` battery/power trial where supported by device `CHARGE_COUNTER`.

### 3.2 Per-Tier Scenario Specifications

| Scenario ID | Colonists (`pawn_count`) | Tamed Animals | Map & Base Composition (`250x250`, Core `normal_operation`) | Primary Performance Stress Dimension |
| :--- | :---: | :---: | :--- | :--- |
| **`ca002-baseline-3p`** | **`3`** | `1` | Early crashlanded shelter (`1` barracks/dining room, `1` stockpile `~400` items, `1` research bench, `1` stove, small rice plot, `2` solar/wind generators). | **Fixed engine, CoreCLR, Vulkan swapchain & UI floor**: isolates constant per-frame/per-tick overhead when pawn work is minimal (`expected ~60 FPS / ~360 TPS`). |
| **`ca002-baseline-10p`** | **`10`** | `4` | Mid-game compound (`8` bedrooms, kitchen/freezer, workshop with `6` active `TargetCount` bills, `~2,500` items on shelves, agriculture/hauling loop). | **Typical mobile gameplay target**: exercises routine `JobGiver_Work`, cooking/hauling reservations, pathfinding across doors, and steady Gen0 allocation cadence. |
| **`ca002-baseline-30p`** | **`30`** | `10` | Established multi-wing colony (`25+` rooms, hospital, dual workshops with `18` active bills, livestock pen, `~6,500` shelved/map items, active construction/mining queue of `25` blueprints). | **Sustained mid-late mobile load & thermal knee**: tests multi-threaded `WaylithJobRuntime` (`jobBatches=8`) scaling vs. main-thread `WorkGiver` & UI colonist-bar rendering. |
| **`ca002-baseline-50p`** | **`50`** | `16` | Heavy late-game colony (`45+` rooms, hydroponics basins, `30` active production bills, `~11,000` map things, continuous hauling/cleaning/crafting/research schedules). | **High CPU & memory pressure tier**: stresses main-thread tick ceiling (`tick_duration_ms > 2.78 ms` threshold where `3x` TPS drops below `360`), `32 MiB` Gen0 turnover, and SoC thermal throttling. |
| **`ca002-baseline-100p`** | **`100`** | `24` | High-load reference benchmark (`80+` rooms, multi-zone storage `~18,000` map things, `45` active bills, `40` active blueprints/haul designations — aligned with Port17's 100-colonist reference tier). | **Scalability & worst-case tail-latency ceiling**: exposes quadratic/linear scan bottlenecks (`AllThings`, reservations, pathfinding, `CountProducts`), PSS ceiling (`lmkd` margin), and frame-time `max` spikes. |

### 3.3 Mandatory Collected Metrics per Trial (`LOCAL_VERIFIED` Gate)

Every trial bundle (`<LAB_HOME>/private/<run_id>/repeat_0N/`) must capture while the process is running (or immediately post-stop for `exit-info`) and bind via `captured_evidence.json`:

1. **Frame Timing**: `avg_fps`, global `frame_time_ms.max`, and labeled 5-second interval `p50`/`p99` summaries from PID-scoped `PortMobile.Perf` (`gfxinfo_probe` recorded explicitly).
2. **Simulation Throughput**: `actual_tps` vs. `target_tps` (`360.0`), verified `observed_speeds == ["Superfast"]`, `observed_fps_caps == [60]`, `observed_schedule_codes == [0]`.
3. **CPU & GC**: `cpu_usage_pct.{process,main_thread,render_thread}`, `gc.{allocation_rate_mib_per_s,gen0_count,gen1_count,gen2_count,total_pause_ms}`.
4. **Live Memory (`dumpsys meminfo <pid>` while running)**: `memory_mib.{android_pss,process_rss,native_heap,gpu_allocated}`.
5. **Thermal & Power**: `start_temp_celsius` (`<= 34.0 °C`), true full-run `peak_temp_celsius`, `end_thermal_status` (`< 3`), and `battery_drain_mah` (on `wifi_unplugged` trial; `null` on `usb` trials).
6. **Lifecycle & Stability**: `startup` (`ms`), `save_write` / `save_load` (`ms` from smoke/round-trip verification), `save_roundtrip_verified == true`, `save_corruption_count == 0`, and PID-scoped `dumpsys activity exit-info` (`verified == true`, `crash_count == 0`, `anr_count == 0`).
