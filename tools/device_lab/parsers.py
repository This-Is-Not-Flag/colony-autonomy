"""Parsers for Port17 PortMobile.Perf, Entry startup logs, scene markers, and CA smoke mod markers."""

from __future__ import annotations

import re
import statistics
from typing import Any

from .models import PerfSample, SceneSetEvent

# Optional `adb logcat -v threadtime` prefix: `MM-DD HH:MM:SS.mmm  <PID>  <TID> <LEVEL> <TAG>: `
LOGCAT_THREADTIME_PREFIX_RE = re.compile(
    r"^\s*(?P<ts>\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\.\d{3})\s+"
    r"(?P<pid>\d+)\s+(?P<tid>\d+)\s+[VDIWEFA]\s+[^:]+:\s*"
)

# Matches Port17 `mobile/Perf.cs` lines 231-238 exact format string.
PERF_LINE_RE = re.compile(
    r"\[mobile\]\s+perf:\s+"
    r"(?P<fps>[0-9]+(?:\.[0-9]+)?)\s+fps,\s+"
    r"(?P<tps>-|[0-9]+(?:\.[0-9]+)?)\s+tps\s+\((?P<speed>[^)]+)\),\s+"
    r"frame\s+median\s+(?P<p50>[0-9]+(?:\.[0-9]+)?)\s+ms,\s+"
    r"99%\s+(?P<p99>[0-9]+(?:\.[0-9]+)?),\s+"
    r"longest\s+(?P<longest>[0-9]+(?:\.[0-9]+)?);\s+"
    r"main\s+(?P<main_cpu>[0-9]+(?:\.[0-9]+)?)%\s+on\s+cpu(?P<main_core>-?[0-9]+)\s+at\s+(?P<main_clk>[^,]+),\s+"
    r"render\s+(?P<render_cpu>[0-9]+(?:\.[0-9]+)?)%\s+on\s+cpu(?P<render_core>-?[0-9]+)\s+at\s+(?P<render_clk>[^,]+),\s+"
    r"process\s+(?P<proc_cpu>[0-9]+(?:\.[0-9]+)?)%;\s+"
    r"gc\s+(?P<g0>[0-9]+)/(?P<g1>[0-9]+)/(?P<g2>[0-9]+)\s+pause\s+(?P<pause>[0-9]+(?:\.[0-9]+)?)\s+ms,\s+"
    r"alloc\s+(?P<alloc>[0-9]+(?:\.[0-9]+)?)\s+MB/s,\s+"
    r"gen0\s+at\s+last\s+gc\s+(?P<gen0_mb>[0-9]+(?:\.[0-9]+)?)\s+MB,\s+"
    r"promoted\s+(?P<prom_mb>[0-9]+(?:\.[0-9]+)?)\s+MB;\s*"
    r"(?P<tail>.*?)\bscene\s+(?P<scene_count>[0-9]+)\s+for\s+(?P<scene_elapsed>[0-9]+(?:\.[0-9]+)?)\s+s"
)

# Matches `FrameRate.Describe()` inside `Perf.cs` tail (`frames=60 schedule=0`).
PERF_FRAMERATE_TAIL_RE = re.compile(r"\bframes=(?P<frames>\d+)\s+schedule=(?P<schedule>\d+)\b")

# Matches Port17 `mobile/Perf.cs` line 182:
# `[mobile] perf: scene set (map 250x250, 12 pawns spawned, 10 colonists, speed Superfast)`
SCENE_SET_RE = re.compile(
    r"\[mobile\]\s+perf:\s+scene\s+set\s+\("
    r"map\s+(?P<map>[0-9]{2,3}x[0-9]{2,3}),\s+"
    r"(?P<all_pawns>[0-9]+)\s+pawns\s+spawned,\s+"
    r"(?P<colonists>[0-9]+)\s+colonists,\s+"
    r"speed\s+(?P<speed>[^)]+)\)"
)

PERF_LOADING_SAVE_RE = re.compile(
    r"\[mobile\]\s+perf:\s+loading\s+the\s+saved\s+game\s+(?P<save>[^\s]+)"
)

# Matches Port17 `mobile/Entry.cs` line 416.
MAIN_MENU_TIME_RE = re.compile(
    r"\[mobile\]\s+main\s+menu\s+([0-9]+(?:\.[0-9]+)?)\s+s\s+after\s+the\s+runtime\s+started"
)

# Matches ColonyAutonomy.SmokeTest clean-room lifecycle markers.
SMOKE_MOD_LOADED_RE = re.compile(
    r"\[CA-SmokeTest\]\s+loaded\s+version=(?P<version>[^\s]+)\s+runtime=(?P<runtime>[^\s]+)\s+rimworld=(?P<rimworld>.+)"
)
SMOKE_MOD_INIT_RE = re.compile(
    r"\[CA-SmokeTest\]\s+game_finalize_init\s+program=(?P<program>[^\s]+)"
)

SCHEDULE_MODE_TO_CODE: dict[str, int] = {
    "default": 0,
    "frames": 1,
    "ticks": 2,
}
SCHEDULE_CODE_TO_MODE: dict[int, str] = {v: k for k, v in SCHEDULE_MODE_TO_CODE.items()}

SPEED_SETTING_TO_RIMWORLD_NAME: dict[str, str] = {
    "paused": "paused",
    "1x": "Normal",
    "2x": "Fast",
    "3x": "Superfast",
    "4x": "Ultrafast",
}


def _iter_pid_filtered_lines(log_text: str, expected_pid: int | None) -> list[tuple[int | None, str]]:
    """Yield `(line_pid, line)` pairs, strictly rejecting lines from other PIDs when `expected_pid` is set."""
    out: list[tuple[int | None, str]] = []
    for line in log_text.splitlines():
        pm = LOGCAT_THREADTIME_PREFIX_RE.match(line)
        line_pid = int(pm.group("pid")) if pm else None
        if expected_pid is not None:
            if line_pid != expected_pid:
                continue
        out.append((line_pid, line))
    return out


def parse_perf_log_lines(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> list[PerfSample]:
    """Extract structured PerfSample records from Port17 stdout/logcat text scoped to `expected_pid`."""
    samples: list[PerfSample] = []
    for line_pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = PERF_LINE_RE.search(line)
        if not m:
            continue
        raw_tps = m.group("tps")
        tail = m.group("tail") or ""
        fm = PERF_FRAMERATE_TAIL_RE.search(tail)
        applied_fps = int(fm.group("frames")) if fm else None
        applied_sched = int(fm.group("schedule")) if fm else None
        samples.append(
            PerfSample(
                fps=float(m.group("fps")),
                tps=None if raw_tps == "-" else float(raw_tps),
                speed_text=m.group("speed").strip(),
                frame_p50_ms=float(m.group("p50")),
                frame_p99_ms=float(m.group("p99")),
                frame_max_ms=float(m.group("longest")),
                main_cpu_pct=float(m.group("main_cpu")),
                main_core=int(m.group("main_core")),
                main_clock_mhz=m.group("main_clk").strip(),
                render_cpu_pct=float(m.group("render_cpu")),
                render_core=int(m.group("render_core")),
                render_clock_mhz=m.group("render_clk").strip(),
                process_cpu_pct=float(m.group("proc_cpu")),
                gen0_count=int(m.group("g0")),
                gen1_count=int(m.group("g1")),
                gen2_count=int(m.group("g2")),
                gc_pause_ms=float(m.group("pause")),
                alloc_mib_per_s=float(m.group("alloc")),
                gen0_before_mib=float(m.group("gen0_mb")),
                promoted_mib=float(m.group("prom_mb")),
                scene_count=int(m.group("scene_count")),
                scene_elapsed_s=float(m.group("scene_elapsed")),
                applied_fps_cap=applied_fps,
                applied_schedule_code=applied_sched,
                pid=line_pid,
            )
        )
    return samples


def parse_scene_set_events(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> list[SceneSetEvent]:
    """Extract `[mobile] perf: scene set (...)` markers verifying map size, pawn count, and speed."""
    events: list[SceneSetEvent] = []
    for line_pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = SCENE_SET_RE.search(line)
        if not m:
            continue
        events.append(
            SceneSetEvent(
                map_size=m.group("map"),
                all_pawns_spawned=int(m.group("all_pawns")),
                colonists_spawned=int(m.group("colonists")),
                speed_text=m.group("speed").strip(),
                pid=line_pid,
            )
        )
    return events


def parse_loaded_save_names(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> list[str]:
    """Extract save names loaded by `PortMobile.Perf` in this process."""
    saves: list[str] = []
    for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = PERF_LOADING_SAVE_RE.search(line)
        if m:
            saves.append(m.group("save").strip())
    return saves


def parse_startup_ms(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> float | None:
    """Extract Port17 startup-to-main-menu duration in milliseconds from Entry.cs logs."""
    for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = MAIN_MENU_TIME_RE.search(line)
        if m:
            return round(float(m.group(1)) * 1000.0, 2)
    return None


def parse_smoke_mod_markers(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> dict[str, Any]:
    """Verify whether the independent CA smoke test mod loaded and initialized cleanly in this process."""
    filtered_text = "\n".join(line for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid))
    loaded_match = SMOKE_MOD_LOADED_RE.search(filtered_text)
    init_matches = list(SMOKE_MOD_INIT_RE.finditer(filtered_text))
    last_init = init_matches[-1] if init_matches else None
    return {
        "mod_loaded": loaded_match is not None,
        "mod_version": loaded_match.group("version") if loaded_match else None,
        "runtime_version": loaded_match.group("runtime") if loaded_match else None,
        "rimworld_version": loaded_match.group("rimworld").strip() if loaded_match else None,
        "game_finalize_init_observed": last_init is not None,
        "game_finalize_init_count": len(init_matches),
        "program_state": last_init.group("program") if last_init else None,
    }


def nominal_target_tps(simulation_speed: str) -> float | None:
    """Return RimWorld nominal target TPS for a simulation speed tier."""
    mapping = {
        "paused": 0.0,
        "1x": 60.0,
        "2x": 180.0,
        "3x": 360.0,
        "4x": 900.0,
    }
    return mapping.get(simulation_speed)


def aggregate_steady_state_samples(
    samples: list[PerfSample],
    *,
    warmup_seconds: float = 30.0,
    measurement_seconds: float | None = 120.0,
    target_scene_count: int = 1,
    interval_seconds: float = 5.0,
) -> dict[str, Any]:
    """Aggregate steady-state Port17 Perf samples strictly inside `[warmup, warmup + measurement]`.

    Statistical integrity contract (CA-002-R1 Finding #4):
    - Filters BOTH lower (`>= warmup_seconds`) AND upper (`<= warmup_seconds + measurement_seconds +
      interval_tolerance`) bounds for a single `target_scene_count`, preventing post-window drift or
      multi-scene contamination.
    - Never fabricates pooled per-frame percentiles (`p50`, `p99`) from medians of 5-second interval
      percentiles:
      - `frame_time_ms.max` IS the exact global maximum across all intervals (`max` of interval maxima).
      - When `len(steady) == 1`, `frame_p50_ms` and `frame_p99_ms` come from a single window and are
        exact for that window.
      - When `len(steady) > 1`, unmodified stock `PortMobile.Perf` emits 5s interval summaries rather
        than raw per-frame timestamps, so pooled `frame_time_ms.{p50,p95,p99}` remain `None`, while
        the measured 5s-interval summary (`interval_frame_time_summary_ms`) is labeled explicitly.
    """
    upper_bound: float | None = None
    if measurement_seconds is not None:
        if measurement_seconds <= 0:
            raise ValueError("measurement_seconds must be positive when provided.")
        # Allow half an interval of reporting jitter on the final 5s boundary
        upper_bound = warmup_seconds + measurement_seconds + max(2.5, interval_seconds * 0.6)

    steady = [
        s
        for s in samples
        if s.scene_count == target_scene_count
        and s.scene_elapsed_s >= warmup_seconds
        and (upper_bound is None or s.scene_elapsed_s <= upper_bound)
    ]

    if not steady:
        return {
            "samples_total": len(samples),
            "samples_steady_state": 0,
            "window_start_elapsed_s": None,
            "window_end_elapsed_s": None,
            "observed_duration_s": 0.0,
            "observed_fps_caps": [],
            "observed_schedule_codes": [],
            "observed_speeds": [],
            "avg_fps": None,
            "actual_tps": None,
            "frame_time_ms": {
                "p50": None,
                "p95": None,
                "p99": None,
                "max": None,
                "spike_count_over_33ms": None,
                "spike_count_over_50ms": None,
            },
            "interval_frame_time_summary_ms": None,
            "cpu_usage_pct": {"process": None, "main_thread": None, "render_thread": None},
            "gc": {
                "allocation_rate_mib_per_s": None,
                "gen0_count": None,
                "gen1_count": None,
                "gen2_count": None,
                "total_pause_ms": None,
                "max_pause_ms": None,
            },
            "unmeasured_reasons": [
                f"No steady-state PortMobile.Perf samples observed in scene {target_scene_count} "
                f"within [{warmup_seconds}, {upper_bound if upper_bound is not None else 'inf'}] s."
            ],
        }

    tps_values = [s.tps for s in steady if s.tps is not None]
    interval_p50_median = round(statistics.median(s.frame_p50_ms for s in steady), 2)
    interval_p99_median = round(statistics.median(s.frame_p99_ms for s in steady), 2)
    interval_p99_max = round(max(s.frame_p99_ms for s in steady), 2)
    global_max_ms = round(max(s.frame_max_ms for s in steady), 2)

    if len(steady) == 1:
        pooled_p50: float | None = round(steady[0].frame_p50_ms, 2)
        pooled_p99: float | None = round(steady[0].frame_p99_ms, 2)
    else:
        pooled_p50 = None
        pooled_p99 = None

    unmeasured_reasons: list[str] = []
    if len(steady) > 1:
        unmeasured_reasons.append(
            f"frame_time_ms.p50 and frame_time_ms.p99 are left null across {len(steady)} stock PortMobile.Perf "
            "5s intervals because medians of per-interval percentiles are not pooled frame percentiles "
            f"(5s-interval summary: median_of_interval_p50={interval_p50_median} ms, "
            f"median_of_interval_p99={interval_p99_median} ms, max_of_interval_p99={interval_p99_max} ms; "
            f"global frame_time_ms.max={global_max_ms} ms is exact)."
        )
    unmeasured_reasons.extend(
        [
            "frame_time_ms.p95 and spike_count_over_33ms/50ms are not emitted by unmodified stock Port17 mobile/Perf.cs.",
            "tick_duration_ms.{mean,p95,p99} are not emitted by stock PortMobile.Perf without in-game TickManager instrumentation.",
            "gc.max_pause_ms is not emitted by stock PortMobile.Perf (only per-interval cumulative GC pause_ms is logged).",
        ]
    )
    if not tps_values:
        unmeasured_reasons.append("actual_tps was '-' in all steady-state intervals (game may have been in menu or paused).")

    first_elapsed = steady[0].scene_elapsed_s
    last_elapsed = steady[-1].scene_elapsed_s
    # Each Perf line covers `interval_seconds` ending at `scene_elapsed_s`
    observed_duration_s = round(max(interval_seconds, (last_elapsed - first_elapsed) + interval_seconds), 2)
    fps_caps = sorted({s.applied_fps_cap for s in steady if s.applied_fps_cap is not None})
    sched_codes = sorted({s.applied_schedule_code for s in steady if s.applied_schedule_code is not None})
    speeds = sorted({s.speed_text for s in steady if s.speed_text})

    return {
        "samples_total": len(samples),
        "samples_steady_state": len(steady),
        "window_start_elapsed_s": first_elapsed,
        "window_end_elapsed_s": last_elapsed,
        "observed_duration_s": observed_duration_s,
        "observed_fps_caps": fps_caps,
        "observed_schedule_codes": sched_codes,
        "observed_speeds": speeds,
        "avg_fps": round(statistics.mean(s.fps for s in steady), 2),
        "actual_tps": round(statistics.mean(tps_values), 2) if tps_values else None,
        "frame_time_ms": {
            "p50": pooled_p50,
            "p95": None,
            "p99": pooled_p99,
            "max": global_max_ms,
            "spike_count_over_33ms": None,
            "spike_count_over_50ms": None,
        },
        "interval_frame_time_summary_ms": {
            "interval_count": len(steady),
            "median_of_interval_p50_ms": interval_p50_median,
            "median_of_interval_p99_ms": interval_p99_median,
            "max_of_interval_p99_ms": interval_p99_max,
            "global_max_frame_ms": global_max_ms,
        },
        "cpu_usage_pct": {
            "process": round(statistics.median(s.process_cpu_pct for s in steady), 2),
            "main_thread": round(statistics.median(s.main_cpu_pct for s in steady), 2),
            "render_thread": round(statistics.median(s.render_cpu_pct for s in steady), 2),
        },
        "gc": {
            "allocation_rate_mib_per_s": round(statistics.median(s.alloc_mib_per_s for s in steady), 2),
            "gen0_count": sum(s.gen0_count for s in steady),
            "gen1_count": sum(s.gen1_count for s in steady),
            "gen2_count": sum(s.gen2_count for s in steady),
            "total_pause_ms": round(sum(s.gc_pause_ms for s in steady), 2),
            "max_pause_ms": None,
        },
        "unmeasured_reasons": unmeasured_reasons,
    }
