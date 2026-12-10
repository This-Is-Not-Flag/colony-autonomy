# Android & Simulation Optimization Research Backlog (`CA-001`)

> [!WARNING]
> **Evidence Discipline Rule (CA-001 Section 10)**
> Every entry in this backlog is a **candidate investigation hypothesis**, **NOT** a demonstrated performance bottleneck. No subsystem may be described as a verified bottleneck, and no invasive engine patch may be merged, without baseline profiling evidence (`simpleperf` + `DOTNET_PerfMapEnabled=3`, `PortMobile.Perf`, `MemDiag`, or `Perfetto`) collected on real RimWorld 1.7 workloads starting in `CA-002`/`CA-003`.

---

## 1. Optimization Preference Hierarchy & Safety Contract

All optimization work in `CA-003`..`CA-012` must follow this strict preference order:

1. **Eliminate redundant operations.**
2. **Reuse existing game data** (e.g., `Map.resourceCounter`, `listerBuildings`, `haulDestinationManager`, `regionGrid`).
3. **Reuse existing caches.**
4. **Reduce temporary heap allocations** (avoid LINQ/closures/boxing in tick/GUI loops; reduce Gen0/LOH pressure).
5. **Improve scheduling** (amortize, stagger, or event-drive periodic scans; coordinate frame vs. tick caps).
6. **Reduce unnecessary rendering** (cull off-screen overlays, throttle background UI widgets, cap FPS under thermal load).
7. **Optimize verified computational hot paths.**
8. **Introduce safe parallel execution ONLY when measured and demonstrably race-free** (never mutate `Verse`/`RimWorld` state across threads).

### Mandatory Optimization Patch Contract
Every `CA-003`+ optimization patch must provide:
- An independent runtime toggle in settings / `perfcmd.txt` (instant rollback without uninstalling).
- Baseline vs. post-change `controlled_overhead` benchmark JSON (`>= 3` interleaved repeats).
- Simulation determinism / gameplay semantics verification (no silently disabled mechanics).
- Automated regression test.

---

## 2. Upstream Port17 Optimizations Already Present (Do Not Duplicate)

Before investigating new patches, [`PORT17_AUDIT.md`](../research/PORT17_AUDIT.md) confirmed Port17 (`26f3d587`) **already solves** the following items:

- `.NET 10` `DOTNET_GCgen0size=0x2000000` (32 MiB Gen0 budget fixing CoreCLR's 256 KiB cache-detection fallback).
- `PortMobile.Sched` `jobBatches=8` (`UnityData.GetIdealBatchCount` subdivision for heterogeneous big.LITTLE mobile cores).
- `PortMobile.FrameRate` (`30/60/90/120` FPS caps + `Default`/`Frames`/`Ticks` tick-cap transpiler + 1.7.4998 `clock_nanosleep` frame limiter).
- `PortMobile.MemTrim` (post-load cleanup of dead `TKeySystem` XML nodes, `ArrayPool<T>.Shared` TLS buckets, swap-aware `GCCollectionMode.Aggressive` LOH compaction, `mallopt(M_PURGE_ALL)`, and `madvise(MADV_DONTNEED)` on `Assets.zip` mappings).
- `PortMobile.ColdTextures` (10-minute unused reloadable GPU texture eviction) and `PortMobile.Temporaries` (32-texture per-frame `ReleaseTemporary` cap).
- `hooks/Astc.cs` (Mali BC → ASTC 4×4 on-device cache), `vulkan_interpose.c` (1/16th incremental descriptor pool growth), `ShaderSessions.cs` (single Slang session released when idle), and `waylithaudio.c` (64 MiB on-demand audio decode cache).

---

## 3. Prioritized Candidate Investigation Backlog

### Priority Group P1 — Colony Autonomy Self-Overhead Prevention (`CA-004` / `CA-005`)

| ID | Candidate Area | Tier | Hypothesis to Test | Measurement Method | Semantics Risk & Rollback |
| :--- | :--- | :---: | :--- | :--- | :--- |
| **`CA-OPT-01`** | **Map & Resource Observation Reuse** (Resource counting, map queries) | `1–3` | Reading `Map.resourceCounter.AllCountedAmounts`, `listerBuildings.allBuildingsColonist`, and `mapPawns.FreeColonistsSpawned` directly into preallocated buffers avoids `O(AllThings)` map scans that degrade linearly on 15,000+ item late-game maps. | Synthetic + 100-pawn `large_inventory` `controlled_overhead` benchmark (`mean_tick_overhead_us`). | **Zero semantics change** (read-only reuse of vanilla counters). |
| **`CA-OPT-02`** | **Zero-Allocation AI Tick & Lazy Explanation Formatting** (Allocation-heavy paths, GC) | `4` | Representing `ColonyStateSnapshot`, `GameCommand`, and `DecisionRecord` ring buffers as preallocated value types (`struct`) with lazy localization formatting only when Observer UI is open prevents adding Gen0 allocation rate during 3× simulation. | `GC.GetTotalAllocatedBytes` delta per 10,000 ticks in `CA-004` synthetic & `CA-005` in-game tests (`target: ~0 B/tick` steady state). | **Zero semantics change.** |
| **`CA-OPT-03`** | **Prime-Offset Staggered Multi-Frequency Scheduling** (Pawn/colony scheduling, frame pacing) | `5` | Staggering operational (`T1`) and strategic (`T2`) sub-evaluators across prime/coprime tick offsets prevents periodic frame-time p99 spikes when multiple colony checks align on the same frame. | Frame-time `p95`/`p99` and `spike_count_over_33ms` on 50/100-pawn colonies. | **Zero game semantics change**; tunable interval multipliers. |
| **`CA-OPT-04`** | **Closed-UI Zero-Work Observer Gate** (UI rendering, Observer analytics) | `1, 6` | Gating relationship graph layout, history sparklines, and string localization strictly on `WindowStack.IsOpen<Window_Observer>()` eliminates background `OnGUI` CPU cycles (Port17 measured vanilla/mod UI consuming a significant fraction of per-frame cycles). | `Root.OnGUI` frame time (`FrameRate.otherMs`) with Observer closed vs open. | **Zero simulation impact.** |

### Priority Group P2 — RimWorld 1.7 Simulation & Work-Scanning Hot-Path Candidates (`CA-002` / `CA-003`)

| ID | Candidate Area | Tier | Hypothesis to Test | Measurement Method | Semantics Risk & Rollback |
| :--- | :--- | :---: | :--- | :--- | :--- |
| **`CA-OPT-05`** | **Work Scanning, Hauling & Construction JobGiver Redundancy** (Job selection, work scanning, construction, reservation systems) | `1, 3, 5` | In large colonies (50–100 pawns) with hundreds of blueprints or haulables, idle/searching pawns may repeatedly evaluate unreachable, material-starved, or already-reserved targets inside `JobGiver_Work`. Short-lived per-tick negative caches (invalidated on designation/thing/reservation change) could cut main-thread cycles per tick without changing job choice. | `simpleperf` + `DOTNET_PerfMapEnabled=3` main-thread stack sampling on `construction_heavy` & `large_inventory` 100-pawn saves. | **Low if cache invalidates strictly within the same tick or on state mutation**; must pass deterministic job-choice equivalence tests + runtime toggle `optWorkScanCache=0/1`. |
| **`CA-OPT-06`** | **Pathfinding & Reachability Query Pressure During Autonomous Blueprint/Mining Planning** (Pathfinding, map queries) | `1, 3, 5` | Naive room/blueprint placement and mining/hunting target selection can trigger bursts of `Pawn.CanReach` / `PathFinder` calls. Using cheap `RegionAndRoomQuery` / `ReachabilityWithinRegion` pre-filters and capping blueprint placement candidates per slice avoids main-thread pathfinder stalls. | Tick duration `p99` during `pathfinding_heavy` and `construction_heavy` scenarios. | **Zero vanilla pathfinder alteration** (bounds CA's own queries first). |
| **`CA-OPT-07`** | **Production Bill Product Counting Overhead** (Resource counting, large inventories) | `2, 3, 5` | Dozens of `TargetCount` bills added by autonomous management can trigger frequent `RecipeWorkerCounter.CountProducts` scans across stockpiles. Using sensible `Bill_Production` check intervals / zone scoping or reusing `ResourceCounter` where exact filter parity holds may reduce per-bill scan cost. | Profile `Bill_Production.ShouldDoNow` share in `late_game_infrastructure` 50/100-pawn traces. | **Strict filter-parity check required** (e.g., HP/quality/stuff filters cannot blindly use global `ResourceCounter`); reversible toggle. |
| **`CA-OPT-08`** | **Pawn, Animal & World Pawn Ticking Profiling** (Pawn ticking, animal simulation, world simulation, large populations) | `7` | Characterize how RimWorld 1.7 Waylith already parallelizes or schedules `Pawn.Tick`, penned livestock, and off-map `WorldPawns` (since 1.7 utilizes `WaylithJobRuntime` workers — `PortMobile.Sched` observed 7 worker threads!). Verify what remains main-thread bound before proposing any patch. | `simpleperf` multi-thread profile across `30/50/100/200`-pawn & `large_animal_population` saves. | **High risk if altering tick rates** — never silently throttle pawn ticks; any distant-world tick throttling would require an explicit opt-in policy if ever proposed. |
| **`CA-OPT-09`** | **Combat Raid & Projectile/Target Search Profiling** (Combat workload) | `3, 4, 7` | Large raids (80+ raiders + 50 colonists + turrets) stress target acquisition (`AttackTargetFinder`), cover scoring, and medical rescue scanning. Profile both vanilla combat hot paths and CA's `T0` combat coordinator overhead. | `simpleperf` + `PortMobile.Perf` on `combat` scenario (triggered reproducibly via `perfcmd.txt` `raid=...`). | **Must preserve exact combat rules and friendly-fire safety**; CA combat orders must stay event/cooldown-bounded. |

### Priority Group P3 — Rendering, Memory, GC, Lifecycle, and Thermal Candidates (`CA-003` / `CA-011`)

| ID | Candidate Area | Tier | Hypothesis to Test | Measurement Method | Semantics Risk & Rollback |
| :--- | :--- | :---: | :--- | :--- | :--- |
| **`CA-OPT-10`** | **Thermal Throttling & Adaptive FPS/Schedule Feedback** (Rendering, draw calls, frame pacing, thermal throttling, battery consumption) | `5, 6` | Prolonged 60 FPS + 3× simulation heats mobile SoCs until vendor governors cap big-core clocks (`scaling_max_freq` drop), dragging TPS down. Dynamically stepping from `60 FPS` to `30 FPS` (`Economy` / `Adaptive Mode`) when Android `PowerManager` thermal status reaches `MODERATE`/`SEVERE` reduces GPU/UI draw calls by 50% and preserves thermal headroom for simulation TPS. | 60-minute `long_running_endurance` comparing fixed 60 FPS vs 30 FPS vs Adaptive Mode (`actual_tps`, `peak_temp_celsius`, `avg_power_mw`). | **Zero simulation semantics change** (rendering cadence only); observer-selectable profile. |
| **`CA-OPT-11`** | **Camera Zoom / Off-Screen Overlay & ImGui/OnGUI Allocation Audit** (UI rendering, draw calls, managed/native transitions, allocations) | `4, 6` | Inspect `OnGUI` / `Waylith` UI and managed-to-native P/Invoke transitions (`libimgui.so`, `libvulkan.so`) for per-frame string/delegate allocations when colonist bar, designations, or Observer overlays are visible at wide zoom. | `GC.GetTotalAllocatedBytes` while game is **paused** (`0 TPS`, pure rendering/UI loop) + `vulkan_interpose` draw-call logs (`PORT17_VULKAN="frames=5"`). | **Zero simulation impact**; reversible UI switches. |
| **`CA-OPT-12`** | **Long-Duration Managed Heap & Texture Residency Drift Audit** (Memory leaks, texture memory, GC) | `3, 4` | Verify over multi-hour autonomous runs whether `DecisionRecord` history, `Scribe` caches, dead pawn references, or `Waylith` texture/mesh caches exhibit monotonic memory growth after `MemTrim` and `ColdTextures`. | `PortMobile.MemDiag` (`memdump=LABEL` at 5 min, 30 min, 60 min, 120 min) + `dumpsys meminfo` PSS slope. | **Bug/leak prevention**; bounded caches enforced by unit tests. |
| **`CA-OPT-13`** | **Save / Load & Startup Serialization Overhead** (Save/load operations, startup time) | `1, 4` | Ensure Colony Autonomy's `Scribe` data remains compact (`< 64 KiB` uncompressed XML state per save) so autosaves on Android flash storage introduce `< 15 ms` additional pause, and avoid eager startup reflection scans across loaded mod assemblies. | Stopwatch delta on `GameDataSaveLoader.SaveGame` / `LoadGame` and `StartedAtTick → OnEntryUIInit` startup duration. | **Preserves 100% vanilla save format**; versioned `caSaveVersion` tag. |
| **`CA-OPT-14`** | **Mali-G720 / Dimensity 9300+ Vulkan Swapchain `mali_gralloc` Compatibility Watch** (Vulkan driver compatibility) | `Runtime` | Track and locally diagnose Port17 Open Issue #1 (`mali_gralloc usage not permitted` during `vkCreateSwapchainKHR`) if tested on MediaTek Mali-G720 hardware (likely unsupported swapchain `imageUsage` bit such as `STORAGE` or `TRANSFER_DST/SRC` maskable in `vulkan_interpose.c`). | Vulkan interposer `LOGK` swapchain flags dump on affected Mali devices (`LOCAL_REQUIRED`). | Upstream-compatible interposer option (`vulkan.txt`), completely reversible. |
