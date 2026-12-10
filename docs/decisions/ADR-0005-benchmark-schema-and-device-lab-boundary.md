# ADR-0005: Versioned Benchmark Schema v1.1.0, Fail-Closed Paired Gates, and Side-by-Side `CA Device Lab` Isolation

- **Status**: Proposed (`CA-001` Review / `CA-001-R1` / `CA-001-R2`)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

1. Define a versioned JSON Schema ([`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json), `schema_version: "1.1.0"`) validated by an explicitly constrained Python 3.12 stdlib keyword subset ([`tools/schema_validator.py`](../../tools/schema_validator.py), [`tools/validate_benchmarks.py`](../../tools/validate_benchmarks.py)) that rejects unsupported schema keywords, rejects non-standard `NaN`/`Infinity` JSON numbers, enforces full paired comparability across device hardware/GPU driver, runtime/DLC/mod stack (`allowed_difference_scope`), graphics settings, thermal start window (`<= 2.0 °C` drift, `<= 34.0 °C` on Android), measurement duration, and verified baseline provenance, computes TPS/memory deltas directly from paired measurements, and strictly separates provisional AI-overhead/stability threshold checks (`aggregate_target_status`, scoped to `provisional_ai_overhead_and_basic_stability_only`) from physical Android qualification (`qualifies_android_performance` never passes on invalid reports or embedded `comparison` summaries alone, requiring `>= 3` distinct validated physical Android paired trial reports).
2. Design `CA Device Lab` (`CA-002`+, currently `NOT_TESTED` specification only) to execute physical Android benchmarks inside an **isolated side-by-side Android package (`TEST_PACKAGE`)**, using Port17's in-process swapchain frame-boundary timestamps (`PortMobile.Perf` `frameTimes` / Perfetto `SurfaceFlinger` frame timeline) as authoritative Vulkan frame timing while treating `dumpsys gfxinfo framestats` as `LOCAL_REQUIRED` to validate on `NativeActivity` Vulkan swapchains before use.

## Context

Performance engineering on Android smartphones faces severe confounding variables (thermal clock throttling across runs, OEM frequency caps, swap-induced GC pauses, multi-tick frames) alongside strict epistemic and save-safety requirements: unmeasured, synthetic, PC-local, or non-comparable runs must never qualify Android hardware performance, and automated benchmarks must never corrupt the owner's personal RimWorld saves or leak ADB serials/local paths.

## Alternatives Considered

1. **Ad-Hoc Markdown Tables or Unpaired Percentage Claims**: Prone to missing comparator metadata (baseline commit, build configuration, save digest, graphics settings, schedule mode) and fail-open behavior when unmeasured metrics default to passing or zero.
2. **Claiming Full Draft 2020-12 Compliance or Adding External PyPI Validators**: Adding third-party PyPI packages complicates hermetic stdlib-only CI, whereas an unconstrained partial validator could silently ignore unsupported schema keywords. Locking `SUPPORTED_SCHEMA_KEYWORDS` and failing closed on any unsupported keyword keeps validation zero-dependency and deterministic.
3. **Running Benchmarks Against the Owner's Primary `com.local.waylith.port` App Installation**: High risk of overwriting personal saves, altering `ModsConfig.xml`, or leaving `perftest.txt` (`DebugSettings.enableStoryteller = false`) active in personal play.

## Evidence

- `samilry/rimworld-android-port` @ `26f3d587` (`[SOURCE-INSPECTED]`):
  - `mobile/Perf.cs` records 5-second windows of swapchain `frameTimes` (FPS, median/p99/longest), wall-clock `TicksGame` deltas, main & render thread CPU% + `cpufreq` (`scaling_cur_freq`/`scaling_max_freq`), GC counts/pauses, and allocation rate (`MB/s`). Because Port17 runs as a Vulkan `NativeActivity` bypassing Android `hwui` `View` rendering, in-process swapchain timestamps (`PortMobile.Perf`) or Perfetto `SurfaceFlinger` timelines are authoritative, whereas `dumpsys gfxinfo framestats` applicability requires local verification in `CA-002`.
  - `host/AndroidManifest.xml:82` & `host/build.sh` support `TEST_PACKAGE` side-by-side authority isolation.
  - `mobile/Agent.cs` enforces loopback-only (`IPAddress.Loopback`) + `>= 16`-char token authentication.

## Consequences

- Invalid, unmeasured (`null`), synthetic (`synthetic_host`), desktop (`local_pc_rimworld`), unverified, mismatched (device/graphics/mod/DLC/duration/thermal), or embedded-summary-only reports deterministically evaluate to `qualifies_android_performance: false` (`NOT_MEASURED` / `NOT_APPLICABLE` / `FAIL`).
- Schema validation enforces internal structural, paired-comparability, and mathematical consistency, while clearly documenting that the four automated gates are provisional AI-overhead/stability checks (not full FPS/thermal release sign-off) and that JSON fields (`redaction_applied`, `benchmark_class`) are consistency checks backed by local raw log bundle SHA-256 provenance rather than standalone cryptographic hardware attestation.
- Personal saves and personal Port17 installations on the owner's phone remain isolated from `CA Device Lab` runs.

## Risks

- OEM Android kernels restrict reading certain `/sys/class/thermal` zones or GPU utilization counters (`kgsl` exists on Qualcomm Adreno, not Arm Mali) without root. *Mitigation*: Unavailable metrics remain explicitly `null` (never coerced to `0`), paired with mandatory explanations in `variance_and_limitations.unmeasured_metrics_reasons` and explicit `NOT_MEASURED` gate reporting where a required gate metric is absent.

## Reversibility

**High.** Schema changes follow semantic versioning (`1.1.0` in `CA-001-R1`; future `1.x` / `2.0.0` migrations tracked in `tools/validate_benchmarks.py`).
