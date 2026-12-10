# ADR-0005: Versioned Benchmark Schema v1.0.0 and Side-by-Side `CA Device Lab` Isolation

- **Status**: Proposed (`CA-001` Review)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

1. Define a strict, versioned JSON Schema ([`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json), `schema_version: "1.0.0"`) enforced by a zero-dependency Python 3.12 stdlib validator ([`tools/validate_benchmarks.py`](../../tools/validate_benchmarks.py)) with explicit semantic anti-fabrication guards (`is_synthetic_fixture` cannot claim `LOCAL_VERIFIED` or `physical_device_qualification`; `physical_device_qualification` requires `redaction_applied: true`).
2. Design `CA Device Lab` (`CA-002`+) to execute physical Android benchmarks exclusively inside an **isolated side-by-side Android package (`TEST_PACKAGE`)** while reusing Port17's built-in `PortMobile.Perf` (`perftest.txt`/`perfcmd.txt`) and loopback token-guarded `PortMobile.Agent` (`127.0.0.1`) combined with ADB system telemetry.

## Context

Performance engineering on Android smartphones faces severe confounding variables (thermal clock throttling across back-to-back runs, OEM Game Mode frequency caps, swap-induced GC pauses) alongside strict privacy and save-safety requirements (never corrupting the owner's personal RimWorld saves or leaking ADB serials/local paths to public GitHub PRs).

## Alternatives Considered

1. **Ad-Hoc Markdown Benchmark Tables Without Machine Schema**: Prone to missing metadata (thermal start temperature, Port17 `schedule` mode, commit SHAs, active mod count) and impossible for CI or `CA Device Lab` to diff automatically for regressions.
2. **Running Benchmarks Against the Owner's Primary `com.local.waylith.port` App Installation**: High risk of overwriting personal saves, altering `ModsConfig.xml`, or leaving `perftest.txt` (`DebugSettings.enableStoryteller = false`) active in personal play.
3. **Custom In-Mod Profiler Replacing `PortMobile.Perf`**: Duplicates Port17's tested frame/tick/CPU-clock/GC logger and adds extra measurement overhead.

## Evidence

- `samilry/rimworld-android-port` @ `26f3d587`:
  - `mobile/Perf.cs` already records 5-second windows of FPS, TPS, frame median/p99/longest, main & render thread CPU% + `cpufreq` (`scaling_cur_freq`/`scaling_max_freq`), GC counts/pauses, and allocation rate (`MB/s`), while noting that back-to-back comparisons via `perfcmd.txt` avoid cross-minute thermal drift.
  - `host/AndroidManifest.xml:82` & `host/build.sh` explicitly support `TEST_PACKAGE` side-by-side authority isolation.
  - `mobile/Agent.cs` enforces loopback-only (`IPAddress.Loopback`) + `>= 16`-char token authentication.

## Consequences

- Synthetic schema/fixture tests run deterministically in Remote Agents and GitHub Actions (`REMOTE_VERIFIED`), while semantic validators structurally prevent synthetic fixtures from ever being mistaken for real phone measurements.
- Personal saves and personal Port17 installations on the owner's phone remain completely untouched during automated `CA Device Lab` runs.
- Interleaved `A-B-A-B` baseline/candidate runs and thermal-start gates become first-class fields in every benchmark report.

## Risks

- OEM Android kernels restrict reading certain `/sys/class/thermal` zones or GPU utilization counters (`kgsl` exists on Qualcomm Adreno, not Arm Mali) without root. *Mitigation*: Schema fields for hardware-restricted counters allow `null` **only** when documented in `variance_and_limitations.unmeasured_metrics_reasons`, avoiding fabricated numbers on locked devices.

## Reversibility

**High.** Schema changes follow semantic versioning (`1.x.y` additive, `2.0.0` breaking) with versioned migration support in `tools/validate_benchmarks.py`.
