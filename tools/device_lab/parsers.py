"""Parsers for Port17 PortMobile.Perf, Entry startup logs, and CA smoke mod markers."""

from __future__ import annotations

import re
import statistics
from typing import Any

from .models import PerfSample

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
    r"promoted\s+(?P<prom_mb>[0-9]+(?:\.[0-9]+)?)\s+MB;"
    r".*?scene\s+(?P<scene_count>[0-9]+)\s+for\s+(?P<scene_elapsed>[0-9]+(?:\.[0-9]+)?)\s+s"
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


def parse_perf_log_lines(log_text: str) -> list[PerfSample]:
    """Extract structured PerfSample records from Port17 stdout/logcat text."""
    samples: list[PerfSample] = []
    for line in log_text.splitlines():
        m = PERF_LINE_RE.search(line)
        if not m:
            continue
        raw_tps = m.group("tps")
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
            )
        )
    return samples


def parse_startup_ms(log_text: str) -> float | None:
    """Extract Port17 startup-to-main-menu duration in milliseconds from Entry.cs logs."""
    m = MAIN_MENU_TIME_RE.search(log_text)
    if not m:
        return None
    return round(float(m.group(1)) * 1000.0, 2)


def parse_smoke_mod_markers(log_text: str) -> dict[str, Any]:
    """Verify whether the independent CA smoke test mod loaded and initialized cleanly."""
    loaded_match = SMOKE_MOD_LOADED_RE.search(log_text)
    init_match = SMOKE_MOD_INIT_RE.search(log_text)
    return {
        "mod_loaded": loaded_match is not None,
        "mod_version": loaded_match.group("version") if loaded_match else None,
        "runtime_version": loaded_match.group("runtime") if loaded_match else None,
        "rimworld_version": loaded_match.group("rimworld").strip() if loaded_match else None,
        "game_finalize_init_observed": init_match is not None,
        "program_state": init_match.group("program") if init_match else None,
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
) -> dict[str, Any]:
    """Aggregate steady-state Port17 Perf samples after warmup_seconds using median/sum statistics.

    Explicitly returns None for metrics not emitted by stock PortMobile.Perf (e.g., p95,
    >33ms/>50ms spike counts, per-tick duration percentiles, max single GC pause) so callers
    never fabricate unmeasured values.
    """
    steady = [s for s in samples if s.scene_count > 0 and s.scene_elapsed_s >= warmup_seconds]
    if not steady:
        return {
            "samples_total": len(samples),
            "samples_steady_state": 0,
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
                f"No steady-state PortMobile.Perf samples observed at or after warmup_seconds={warmup_seconds}."
            ],
        }

    tps_values = [s.tps for s in steady if s.tps is not None]
    p50_med = round(statistics.median(s.frame_p50_ms for s in steady), 2)
    p99_med = round(statistics.median(s.frame_p99_ms for s in steady), 2)
    max_val = round(max(s.frame_max_ms for s in steady), 2)
    # Guard mathematical ordering p50 <= p99 <= max across interval medians
    p99_ordered = max(p99_med, p50_med)
    max_ordered = max(max_val, p99_ordered)

    unmeasured_reasons = [
        "frame_time_ms.p95 and spike_count_over_33ms/50ms are not emitted by unmodified stock Port17 mobile/Perf.cs (only median, 99%, longest are logged).",
        "tick_duration_ms.{mean,p95,p99} are not emitted by stock PortMobile.Perf without in-game TickManager instrumentation.",
        "gc.max_pause_ms is not emitted by stock PortMobile.Perf (only per-interval cumulative GC pause_ms is logged).",
    ]
    if not tps_values:
        unmeasured_reasons.append("actual_tps was '-' in all steady-state intervals (game may have been in menu or paused).")

    return {
        "samples_total": len(samples),
        "samples_steady_state": len(steady),
        "avg_fps": round(statistics.median(s.fps for s in steady), 2),
        "actual_tps": round(statistics.median(tps_values), 2) if tps_values else None,
        "frame_time_ms": {
            "p50": p50_med,
            "p95": None,
            "p99": p99_ordered,
            "max": max_ordered,
            "spike_count_over_33ms": None,
            "spike_count_over_50ms": None,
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
