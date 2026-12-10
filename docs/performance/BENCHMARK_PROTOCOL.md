# Reproducible Benchmark and Measurement Protocol (`CA-001` / `CA-001-R1` / `CA-001-R2`)

- **Schema Reference**: [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json) (`v1.1.0`, constrained JSON Schema Draft 2020-12 keyword subset)
- **Validator Tool**: [`tools/validate_benchmarks.py`](../../tools/validate_benchmarks.py) & [`tools/schema_validator.py`](../../tools/schema_validator.py)
- **Related Specification**: [`DEVICE_LAB_SPECIFICATION.md`](../architecture/DEVICE_LAB_SPECIFICATION.md)

---

## 1. Epistemic Rule: Execution Platforms, Benchmark Classes, and Consistency Boundaries

Every benchmark report JSON MUST explicitly declare its `metadata.execution_environment.platform_kind` (`synthetic_host`, `local_pc_rimworld`, or `physical_android_arm64`), `benchmark_class`, and `verification_status`.

- **Fail-Closed Android Qualification Rule**: Synthetic (`synthetic_host`), desktop (`local_pc_rimworld`), unverified (`NOT_TESTED` / `LOCAL_REQUIRED`), invalid, unpaired, or incomplete (`null`) measurements **never** qualify real Android performance (`qualifies_android_performance == false`). Furthermore, an embedded `comparison` summary alone **never** grants `qualifies_android_performance` (`android_qualification_status == "NOT_MEASURED"` unless `>= 3` distinct validated physical Android paired trial report artifacts are evaluated).
- **Provisional AI-Overhead Scope vs. Full Release Qualification**: The four automated target gates in `evaluate_provisional_targets` (`tps_regression_gate`, `memory_delta_gate`, `stability_gate`, `save_integrity_gate`) are explicitly scoped to `provisional_ai_overhead_and_basic_stability_only` (`CA-001` Section 11.1). They do **not** constitute full 30/60 FPS frame-pacing, thermal endurance, or battery release qualification (`CA-002`/`CA-011`/`CA-012`), and constructed physical-looking dictionaries in unit tests exercise validator logic only — never real hardware evidence.
- **Scope of Schema Consistency Checks**: `tools/schema_validator.py` enforces strict RFC 8259 JSON parsing (rejecting `NaN`/`Infinity`), cross-field consistency between platform/device/build/provenance fields, full baseline/candidate comparability, and mathematical recalculation of paired deltas. Self-reported JSON flags (`redaction_applied`, `benchmark_class`) are internal consistency checks backed by local private log bundle SHA-256 provenance (`raw_log_bundle_sha256`), **not** standalone cryptographic hardware attestation.

| Benchmark Class | Permitted `platform_kind` | Storyteller / Randomness | Primary Question Answered | Valid Statuses |
| :--- | :--- | :--- | :--- | :--- |
| **`controlled_overhead`** | `physical_android_arm64` (`CA Device Lab`), `local_pc_rimworld` (dev only), or `synthetic_host` (unexecuted template only) | Disabled (`DebugSettings.enableStoryteller = false`, identical seed/save/camera) | Paired CPU/TPS/GC/memory delta of Colony Autonomy AI or a `CA-003` patch against identical `Classic Mode` baseline (`local_pc_rimworld` informs dev iteration only; never qualifies Android). | `LOCAL_VERIFIED`, `NOT_TESTED` |
| **`divergent_autonomous_gameplay`** | `physical_android_arm64` or `local_pc_rimworld` | Enabled (normal storyteller & legitimate incidents across multi-quadrum/year runs) | Decision quality, adaptation, crisis recovery, survival rate, save round-trip integrity, and long-duration memory/thermal stability as colony state diverges. | `LOCAL_VERIFIED`, `NOT_TESTED` |
| **`synthetic_algorithm`** | `synthetic_host` (Remote Agent VM / GitHub Actions `.NET 10` x86_64) | Deterministic mock `ColonyStateSnapshot` seeds | Pure `ColonyAutonomy.Core` scoring latency, HTN node bounds, allocation unit assertions, hysteresis stability, and schema/gate validation. | `REMOTE_VERIFIED` |
| **`physical_device_qualification`** | `physical_android_arm64` **only** (`is_synthetic_fixture=false`) | Paired controlled overhead (`>= 3` repeats) + long-duration endurance & save round-trip | Official Android milestone sign-off (`<= 5.0%` paired TPS regression, `<= 50.0 MiB` paired Android PSS delta, 30/60 FPS pacing, thermal envelope, `0` crash/ANR/save corruption). | `LOCAL_VERIFIED` |

---

## 2. Required Metrics, Authoritative Sources, and Runtime Instrumentation Status

All metrics required by CA-001 Section 12 were mapped against `[SOURCE-INSPECTED]` Port17 `.NET 10.0.12` CoreCLR + Waylith Vulkan 1.3 code (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`). **Actual physical-device collection of every row below is currently `NOT_TESTED` (`LOCAL_REQUIRED` in `CA-002`).** Unavailable metrics must remain explicitly `null` (never coerced to `0`) and be documented in `variance_and_limitations.unmeasured_metrics_reasons`.

| Metric Group | Required Metrics | Authoritative / Candidate Collection Source | Epistemic Status & Vulkan / Android Limitations |
| :--- | :--- | :--- | :--- |
| **Frame Pacing (Vulkan)** | `avg_fps`, `frame_time_ms` (`p50`, `p95`, `p99`, `max`, `spike_count_over_33ms`, `spike_count_over_50ms`) | **Authoritative**: In-process swapchain frame-boundary timestamps (`PortMobile.Perf` `frameTimes` in `mobile/Perf.cs:42,224–226`, extended in `CA-002` or via CA telemetry listener to emit `p95` and `>33ms`/`>50ms` spike counts alongside `p50`/`p99`/`max`) + optional Perfetto `SurfaceFlinger` frame timeline (`android.surfaceflinger.frametimeline`). | `[SOURCE-INSPECTED]` in `mobile/Perf.cs`; **`LOCAL_REQUIRED` (`NOT_TESTED`)** on hardware. **Important `gfxinfo` caveat**: Port17 runs as a Vulkan `NativeActivity` rendering directly to `ANativeWindow`, bypassing Android `hwui` `View` rendering; `adb shell dumpsys gfxinfo <pkg> framestats` often emits empty `PROFILEDATA` for `NativeActivity` Vulkan swapchains and **must be validated locally in `CA-002` before relying on it**. |
| **Simulation Throughput** | `actual_tps`, `target_tps`, `tick_duration_ms` (`mean`, `p95`, `p99`) | Wall-clock `Find.TickManager.TicksGame` delta (`mobile/Perf.cs:220`, `mobile/Counters.cs:189`), RimWorld nominal `TimeSpeed` target (`1x=60`, `2x=180`, `3x=360`, `4x=900` TPS), and `TickManager.DoSingleTick` stopwatch samples. | `[SOURCE-INSPECTED]`; `LOCAL_REQUIRED` on hardware. Always distinguish nominal **`target_tps`** from realized wall-clock **`actual_tps`** (vanilla `GlobalControlsUtility` displays `1000 / MeanTickTime`, which overstates realized throughput when render-bound). |
| **CPU & Core Clocks** | `cpu_usage_pct` (`process`, `main_thread`, `render_thread`) + core clock `cur/max MHz` | `/proc/self/stat`, `/proc/self/task/<tid>/stat`, `/sys/devices/system/cpu/cpu<N>/cpufreq/scaling_cur_freq` (`mobile/Perf.cs:255–302`). | `[SOURCE-INSPECTED]` in Port17; `LOCAL_REQUIRED` per OEM kernel policy. OEM thermal governors throttle `scaling_max_freq`, so FPS/TPS must be interpreted alongside CPU clock state (`docs/OVERVIEW.en.md:37`). |
| **GPU Utilization** | `gpu_usage_pct`, Vulkan command counts & GPU memory | Adreno `/sys/class/kgsl/kgsl-3d0/gpubusy` (when world-readable); `PORT17_VULKAN="frames=..."` & `Waylith.Graphics.GpuMemoryTracker` (`mobile/Temporaries.cs:130`). | `LOCAL_REQUIRED` / **device-dependent**. Non-root Android 13–15 restricts `kgsl` / Mali GPU busy sysfs on many OEM builds; record `null` with `unmeasured_metrics_reasons` rather than estimating. |
| **Memory** | `android_pss`, `process_rss`, `managed_heap`, `native_heap`, `gpu_allocated`, `steady_state_ai_delta` | `adb shell dumpsys meminfo <pkg>` (`TOTAL PSS`, `Native Heap`), `/proc/self/status` (`VmRSS`), `GC.GetGCMemoryInfo().HeapSizeBytes`, `GpuMemoryTracker`. | `[SOURCE-INSPECTED]` / standard ADB (`LOCAL_REQUIRED`). Android physical qualification **must** compute paired steady-state memory delta using `android_pss` because unified memory counts Vulkan allocations toward OEM watchdog limits. |
| **Garbage Collection** | `allocation_rate_mib_per_s`, `gen0_count`, `gen1_count`, `gen2_count`, `total_pause_ms`, `max_pause_ms` | `GC.GetTotalAllocatedBytes(false)`, `GC.CollectionCount(0/1/2)`, `GC.GetTotalPauseDuration()` (`mobile/Perf.cs:204–208,236–238`). | `[SOURCE-INSPECTED]` on `.NET 10` CoreCLR; `LOCAL_REQUIRED` on device (`max_pause_ms` requires `EventListener` or per-window delta). |
| **Thermal & Energy** | `end_thermal_status`, `start_temp_celsius`, `peak_temp_celsius`, `battery_drain_mah`, `avg_power_mw` | `adb shell dumpsys thermalservice` (`0..6`), `adb shell dumpsys battery` (`temperature / 10.0`), `BatteryManager` `CHARGE_COUNTER` (`µAh`) on unplugged Wi-Fi ADB runs. | `LOCAL_REQUIRED`. Accurate energy (`mAh`/`mW`) requires unplugged Wi-Fi ADB (`adb_connection_mode: "wifi_unplugged"`); USB-powered runs must leave battery drain `null` rather than reporting `0`. |
| **Lifecycle Timings** | `startup`, `def_and_mod_load`, `save_write`, `save_load` (ms) | `PortHooks.PortPlatform.StartedAtTick` (`Environment.TickCount64` at startup hook → `UIRoot_Entry.Init`, `mobile/Entry.cs:106`), stopwatch around `GameDataSaveLoader.SaveGame` / `LoadGame`. | `[SOURCE-INSPECTED]`; `LOCAL_REQUIRED`. Never use `/proc/self/stat` start time on Android because Zygote pre-forks processes earlier (`mobile/Entry.cs:103`). |
| **Stability & Save Integrity** | `crash_count`, `anr_count`, `save_corruption_count`, `save_roundtrip_verified` | `adb shell dumpsys activity exit-info <pkg>`, `<ext>/logs/stderr.txt`, `Diagnostics.java`, and automated post-run save write + reload + Scribe error check. | `LOCAL_REQUIRED`. Missing/unexecuted checks must be recorded as `null` (`NOT_MEASURED`), **never** defaulted to `0` or `true`. |
| **AI Overhead & Frame Slice** | `mean_tick_overhead_us`, `p99_tick_overhead_us`, `max_tick_overhead_us`, `max_frame_cumulative_ai_us`, `tps_regression_pct` | High-resolution `Stopwatch.GetTimestamp()` around CA tick & per-frame cumulative execution; `tps_regression_pct` calculated from paired baseline/candidate `actual_tps`. | `NOT_TESTED` (planned `CA-004`/`CA-005`). Checks both single-tick worst-case (`p99`/`max`) and multi-tick per-frame cumulative latency. |

### 2.1 External Profiler Notes (`LOCAL_REQUIRED` Verification in `CA-002`)
- **`simpleperf`**: `[SOURCE-INSPECTED]` `host/host.c:709` and `host/perf-profile.sh` support `DOTNET_PerfMapEnabled=3` in `<game>/runtime.env` so CoreCLR emits `perf-<pid>.map` for JIT symbol resolution (enable during profiling only, not throughput baselines, due to ~3% startup overhead reported upstream).
- **Perfetto (`adb shell perfetto`)**: Candidate system tracer for CPU scheduling, `ftrace` frequency scaling, `SurfaceFlinger` Vulkan frame timelines, and `heapprofd` native allocations (`LOCAL_REQUIRED` verification on target device).
- **Android GPU Inspector (AGI)**: Optional/device-gated (requires supported Pixel/Snapdragon drivers).

---

## 3. Mandatory Benchmark Metadata & Paired Comparability Contract (`v1.1.0`)

Every valid benchmark report JSON MUST record:

1. **Execution Environment & Device**: `platform_kind` (`synthetic_host` | `local_pc_rimworld` | `physical_android_arm64`), `host_os`, `cpu_arch`, `model`, `soc`, `ram_mib`, `android_version`, `gpu_model`, `gpu_driver_version`, `vulkan_api_version`, and `device_alias_redacted`.
2. **Build Artifact & Software**: `artifact_kind`, `build_configuration` (`Debug` | `Release` | `NotApplicable`), `package_id`, `artifact_sha256`, `modprep_rules_version`, `rimworld_version`, `upstream_repo`, `upstream_commit` (`40-hex`), `ca_commit` (`40-hex`), `dotnet_runtime_version`, `active_dlcs`, `active_mods`, `mod_count`.
3. **Workload & Graphics Settings**: `scenario_id`, `scenario_category`, `population_tier` (`3, 10, 30, 50, 100, 200`), `pawn_count`, `animal_count`, `map_size`, `save_id_hash`, `simulation_speed` (`paused`, `1x`, `2x`, `3x`, `4x`), `target_fps_cap`, `port17_schedule_mode`, `ca_performance_profile`, `ca_autonomy_mode`, `ca_strategic_profile`, and `graphics_settings` (`render_resolution_px`, `ui_scale`, `plant_wind_sway`, `texture_compression_astc`, `camera_zoom_tier`).
4. **Measurement Sources, Protocol & Local Provenance**: `measurement_sources` (`frame_timing_source`, `tps_source`, `memory_source`, `thermal_power_source`), `thermal_start_celsius`, `thermal_start_status`, `warmup_seconds`, `measurement_seconds`, `repeat_index`, `repeat_count`, `aggregation_method`, `adb_connection_mode`, `tool_versions`, and `evidence_provenance` (`collector_execution_host`, `raw_log_bundle_sha256`, `port17_perf_samples_captured`).
5. **Paired Baseline/Candidate Comparability (`comparison`)**:
   - Standalone/unpaired runs set `"comparison": null` (and must leave `tps_regression_pct` and `steady_state_ai_delta` as `null`, evaluating to `NOT_MEASURED` or `NOT_APPLICABLE`).
   - **Mandatory Identical Controlled Settings**: Baseline and candidate reports (both in separate-report evaluation and in embedded `comparison` fields) MUST match across `platform_kind`/`host_os`/`cpu_arch`, full `device` identity (`model`, `soc`, `ram_mib`, `android_version`, `gpu_model`, `gpu_driver_version`, `vulkan_api_version`, `device_alias_redacted`), `build_configuration`/`package_id`/`modprep_rules_version`, `rimworld_version`, `upstream_commit`, `dotnet_runtime_version`, `active_dlcs`, `scenario_id`/`scenario_category`/`population_tier`/`pawn_count`/`animal_count`/`map_size`/`save_id_hash`, `simulation_speed`, `target_fps_cap`, `port17_schedule_mode`, `ca_performance_profile`, full `graphics_settings`, `measurement_sources`, `warmup_seconds`/`measurement_seconds`/`adb_connection_mode`, `is_synthetic_fixture` parity, verified baseline provenance (`LOCAL_VERIFIED` baseline required for `LOCAL_VERIFIED` candidate, distinct `raw_log_bundle_sha256`, `0` baseline crashes/ANRs/save corruptions), and thermal start within **`<= 2.0 °C`** drift (and **`<= 34.0 °C`** on physical Android).
   - **Explicitly Permitted Intended Differences (`allowed_difference_scope`)**:
     - `autonomy_mode_toggle_same_mods`: Identical `active_mods`; baseline runs `ca_autonomy_mode: "classic"` while candidate runs `"assisted"` / `"observer"` / `"experimenter"`.
     - `ca_revision_ab_same_mods`: Identical `active_mods`, `ca_autonomy_mode`, and `ca_strategic_profile` across two `ca_commit` revisions (`artifact_sha256` differs).
     - `ca_mod_enablement_delta`: Baseline runs `"classic"` without `thisisnotflag.colonyautonomy` in `active_mods`; candidate adds solely `thisisnotflag.colonyautonomy` in identical mod order.
   - `tools/schema_validator.py` **recalculates** `tps_regression_pct = ((baseline_tps - candidate_tps) / baseline_tps) * 100` and `memory_delta = candidate_mem - baseline_mem` directly from paired measurements, rejecting zero-denominator baselines or mismatched submitted percentages.

---

## 4. Workload Matrix (Section 12)

### 4.1 Population Tiers
- **`3` pawns** — Early crashlanded/tribal baseline (measures fixed framework overhead).
- **`10` pawns** — Typical mid-game mobile colony.
- **`30` pawns** — Large established colony.
- **`50` pawns** — Heavy late-game mobile colony.
- **`100` pawns** — High-load reference benchmark (comparable to Port17's upstream 100-colonist reference save: `[AUTHOR-MEASURED]` 57 FPS / 359 TPS at `3x` [`360` target TPS], 60 FPS cap).
- **`200` pawns** *(Optional Stress Tier)* — Scalability stress test verifying bounded caches and absence of OOM/ANR crashes (not a promised 60 FPS gameplay tier).

### 4.2 Required Scenario Categories
1. `normal_operation` — Balanced daily work, cooking, hauling, research, and sleep cycles.
2. `construction_heavy` — Multi-room blueprint expansion, mining, and material hauling bursts.
3. `resource_shortage` — Low food / zero components / power brownout forcing replanning & backoff.
4. `pathfinding_heavy` — Complex multi-wing mountain/urban layouts with dense door/region transitions.
5. `large_animal_population` — Grazing pens, hauling/combat animals, breeding & culling thresholds.
6. `combat` — Active multi-group enemy raid / mechanoid cluster with drafting, gunfire, fires, and post-battle rescue/tending (tests bounded `T0` event queue draining).
7. `large_inventory` — Late-game multi-zone shelves (`15,000+` map things) testing `ResourceCounter` and haul-destination queries.
8. `late_game_infrastructure` — Large power grids, multi-bench `BillStack` chains, hydroponics, and DLC facilities.
9. `long_running_endurance` — `>= 60` minutes real-time continuous `3x` autonomous simulation testing steady-state memory drift, GC heap stability, save round-trip integrity, and sustained thermal equilibrium.

---

## 5. Controlled Execution Protocol and Fail-Closed Gate Semantics

1. **Thermal Precondition**: Device battery/skin temperature must start within **`<= 34.0 °C`** (`thermal_start_status == 0` / `NONE`), with **`<= 2.0 °C`** drift between paired baseline and candidate runs, screen brightness fixed, and background apps closed.
2. **JIT & TieredPGO Warm-Up**: After `Game.FinalizeInit` and `PortMobile.MemTrim` complete, run **`30 seconds` of warm-up** before recording steady-state metrics (`[AUTHOR-MEASURED]` upstream notes report `.NET 10` `TieredPGO` takes `10–12 seconds` post-load at `3x` speed to promote hot methods to Tier-1 code).
3. **Measurement Window & Interleaved Repeats**:
   - Standard controlled window: **`120 seconds`** (`24` five-second `PortMobile.Perf` intervals).
   - Minimum **`3` paired repeats** (`paired_repeat_count >= 3`) in interleaved **`A1 → Cooldown → B1 → Cooldown → A2 → Cooldown → B2 → Cooldown → A3 → Cooldown → B3`** order (or live `perfcmd.txt` A/B toggling for micro-patches), reporting median (`aggregation_statistic: "median"`) and variance notes.
4. **Fail-Closed Four-State Gate Evaluation & Qualification Separation (`evaluate_provisional_targets`)**:
   - Every gate (`tps_regression_gate`, `memory_delta_gate`, `stability_gate`, `save_integrity_gate`, `aggregate_target_status`, `android_qualification_status`) evaluates strictly to **`PASS`**, **`FAIL`**, **`NOT_MEASURED`**, or **`NOT_APPLICABLE`** under `evaluation_scope: "provisional_ai_overhead_and_basic_stability_only"`:
     - **Invalid Report Rejection**: Both `report` and any supplied `baseline_report` are validated against `validate_json_schema` and `validate_benchmark_semantics` first; any structural or semantic error sets `report_valid: false`, `aggregate_target_status: "FAIL"`, `android_qualification_status: "FAIL"`, and `qualifies_android_performance: false`.
     - `tps_regression_gate`: `PASS` iff paired comparable `actual_tps` regression `<= 5.0%`; `NOT_MEASURED` if baseline/candidate TPS is `null` or unpaired; `FAIL` if `> 5.0%`, zero-denominator, or non-comparable.
     - `memory_delta_gate`: `PASS` iff paired comparable steady-state delta (`android_pss` on physical Android) `<= 50.0 MiB`; `NOT_MEASURED` if `null`/unpaired; `FAIL` if `> 50.0 MiB` or non-comparable.
     - `stability_gate`: `PASS` iff `crash_count == 0` and (on Android) `anr_count == 0`; `NOT_MEASURED` if required counts are `null`; `FAIL` if `> 0`.
     - `save_integrity_gate`: `PASS` iff `save_corruption_count == 0` and `save_roundtrip_verified == true`; `NOT_MEASURED` if `null`; `FAIL` if `save_corruption_count > 0` or `save_roundtrip_verified == false`.
     - **Provisional Threshold Check vs. Physical Android Qualification**:
       - `aggregate_target_status == "PASS"` indicates only that a valid report's paired provisional AI-overhead and basic stability thresholds passed.
       - An embedded `comparison` summary alone (or a single baseline/candidate pair without multi-repeat artifacts) **never** grants physical Android qualification (`android_qualification_status == "NOT_MEASURED"`, `qualifies_android_performance == false`).
       - `qualifies_android_performance == true` requires `report_valid == true`, `is_synthetic_fixture == false`, `platform_kind == "physical_android_arm64"`, `verification_status == "LOCAL_VERIFIED"`, all four provisional gates equal to `PASS`, **and** `repeat_trial_pairs` supplying `>= 3` distinct validated `(baseline_trial, candidate_trial)` physical Android report pairs matching `paired_repeat_count` with unique `report_id`s, unique `raw_log_bundle_sha256` digests, `0` crashes/ANRs/save corruptions across every trial, and aggregated deltas within `<= 5.0%` TPS and `<= 50.0 MiB` Android PSS.
