"""Parsers for Port17 PortMobile.Perf, Entry startup logs, graphics/mod config, and CA smoke mod markers."""

from __future__ import annotations

import re
import statistics
from typing import Any
import xml.etree.ElementTree as ET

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

# Matches Port17 `mobile/Perf.cs` line 90:
# `[mobile] perf: measuring every 5 s, loading 'ca_lab_...', speed 3, camera 24`
PERF_MEASURING_BANNER_RE = re.compile(
    r"\[mobile\]\s+perf:\s+measuring\s+every\s+(?P<interval>[0-9]+(?:\.[0-9]+)?)\s+s"
    r"(?:,\s+loading\s+'(?P<load>[^']+)')?"
    r"(?:,\s+speed\s+(?P<speed>[0-4]))?"
    r"(?:,\s+camera\s+(?P<camera>[0-9]+(?:\.[0-9]+)?))?"
)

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
PERF_BACK_TO_MENU_RE = re.compile(r"\[mobile\]\s+perf:\s+back\s+to\s+the\s+main\s+menu")

# Matches Port17 `mobile/Entry.cs` line 416.
MAIN_MENU_TIME_RE = re.compile(
    r"\[mobile\]\s+main\s+menu\s+([0-9]+(?:\.[0-9]+)?)\s+s\s+after\s+the\s+runtime\s+started"
)

# Matches Port17 `mobile/ResolutionChoice.cs` lines 80 & 107.
RES_RENDERING_AT_RE = re.compile(
    r"\[mobile\]\s+resolution:\s+rendering\s+at\s+(?P<w>\d+)x(?P<h>\d+)\s+as\s+the\s+prefs\s+say"
)
RES_NATIVE_OFFERED_RE = re.compile(
    r"\[mobile\]\s+resolution:\s+(?:the\s+screen's\s+own,\s+1080p\s+and\s+720p\s+offered|the\s+game's\s+list\s+is\s+left)"
)

# Matches Port17 `hooks/Astc.cs` lines 100, 105, 124, 138.
ASTC_ON_RE = re.compile(r"\[port17\]\s+astc:\s+on\s+\(")
ASTC_OFF_RGBA_RE = re.compile(r"\[port17\]\s+astc:.*?textures\s+stay\s+RGBA")

# Matches ColonyAutonomy.SmokeTest clean-room lifecycle markers.
SMOKE_MOD_LOADED_RE = re.compile(
    r"\[CA-SmokeTest\]\s+loaded\s+version=(?P<version>[^\s]+)\s+runtime=(?P<runtime>[^\s]+)\s+rimworld=(?P<rimworld>.+)"
)
SMOKE_MOD_INIT_RE = re.compile(
    r"\[CA-SmokeTest\]\s+game_finalize_init\s+program=(?P<program>[^\s]+)"
)
TRUSTED_MAP_PAWNS_RE = re.compile(
    r"\[CA-(?:Telemetry|SmokeTest)\]\s+map_pawns\s+"
    r"all=(?P<all>\d+)\s+colonists=(?P<colonists>\d+)\s+animals=(?P<animals>\d+)"
)

PREFS_UISCALE_RE = re.compile(r"<uiScale>\s*([0-9]+(?:\.[0-9]+)?)\s*</uiScale>", re.IGNORECASE)
PREFS_WIND_SWAY_RE = re.compile(r"<plantWindSway>\s*(true|false)\s*</plantWindSway>", re.IGNORECASE)
PREFS_SCREEN_W_RE = re.compile(r"<screenWidth>\s*(\d+)\s*</screenWidth>", re.IGNORECASE)
PREFS_SCREEN_H_RE = re.compile(r"<screenHeight>\s*(\d+)\s*</screenHeight>", re.IGNORECASE)

OFFICIAL_DLC_ID_TO_NAME: dict[str, str] = {
    "ludeon.rimworld.royalty": "Royalty",
    "ludeon.rimworld.ideology": "Ideology",
    "ludeon.rimworld.biotech": "Biotech",
    "ludeon.rimworld.anomaly": "Anomaly",
    "ludeon.rimworld.odyssey": "Odyssey",
}
CORE_MOD_IDS: frozenset[str] = frozenset({"brrainz.harmony", "ludeon.rimworld"})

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


def camera_size_to_zoom_tier(camera_size: float) -> str:
    """Map RimWorld `CameraDriver.RootSize` to schema-v1.1.0 `camera_zoom_tier` enum."""
    if camera_size <= 13.0:
        return "closest"
    if camera_size <= 18.0:
        return "close"
    if camera_size <= 28.0:
        return "middle"
    if camera_size <= 42.0:
        return "far"
    return "farthest"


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


def parse_perf_timeline_events(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> list[dict[str, Any]]:
    """Extract ordered `load`, `scene_set`, and `menu` lifecycle events emitted by `PortMobile.Perf`."""
    timeline: list[dict[str, Any]] = []
    for line_pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m_load = PERF_LOADING_SAVE_RE.search(line)
        if m_load:
            timeline.append({"kind": "load", "save": m_load.group("save").strip(), "pid": line_pid})
            continue
        m_menu = PERF_BACK_TO_MENU_RE.search(line)
        if m_menu:
            timeline.append({"kind": "menu", "pid": line_pid})
            continue
        m_scene = SCENE_SET_RE.search(line)
        if m_scene:
            timeline.append(
                {
                    "kind": "scene_set",
                    "scene": SceneSetEvent(
                        map_size=m_scene.group("map"),
                        all_pawns_spawned=int(m_scene.group("all_pawns")),
                        colonists_spawned=int(m_scene.group("colonists")),
                        speed_text=m_scene.group("speed").strip(),
                        pid=line_pid,
                    ).to_dict(),
                    "pid": line_pid,
                }
            )
    return timeline


def parse_perf_measuring_banner(
    log_text: str,
    *,
    expected_pid: int | None = None,
) -> dict[str, Any] | None:
    """Parse `[mobile] perf: measuring every <interval> s...` startup banner."""
    for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = PERF_MEASURING_BANNER_RE.search(line)
        if m:
            return {
                "interval_seconds": float(m.group("interval")),
                "initial_load": m.group("load"),
                "speed_code": int(m.group("speed")) if m.group("speed") is not None else None,
                "camera_size": float(m.group("camera")) if m.group("camera") is not None else None,
            }
    return None


def parse_applied_graphics_evidence(
    log_text: str,
    *,
    expected_pid: int | None,
    prefs_xml_text: str | None,
    wm_display_px: str | None,
) -> dict[str, Any]:
    """Derive applied graphics settings strictly from PID-scoped Port17 logs and on-device `Prefs.xml`.

    Never fabricates defaults when runtime evidence is absent.
    """
    filtered_lines = [line for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid)]
    filtered_text = "\n".join(filtered_lines)

    # 1. Render resolution: prefer explicit `ResolutionChoice` sub-native override log; else native view
    #    resolution ONLY when `ResolutionChoice` confirmed native screen resolution OR `Prefs.xml` recorded dimensions.
    render_px: str | None = None
    res_override_matches = list(RES_RENDERING_AT_RE.finditer(filtered_text))
    if res_override_matches:
        last_m = res_override_matches[-1]
        w, h = int(last_m.group("w")), int(last_m.group("h"))
        if w > 0 and h > 0:
            render_px = f"{max(w, h)}x{min(w, h)}"
    elif RES_NATIVE_OFFERED_RE.search(filtered_text) and wm_display_px:
        render_px = wm_display_px
    elif prefs_xml_text:
        mw = PREFS_SCREEN_W_RE.search(prefs_xml_text)
        mh = PREFS_SCREEN_H_RE.search(prefs_xml_text)
        if mw and mh and int(mw.group(1)) > 0 and int(mh.group(1)) > 0:
            w, h = int(mw.group(1)), int(mh.group(1))
            render_px = f"{max(w, h)}x{min(w, h)}"

    # 2. UI scale & plant wind sway from live `Prefs.xml`
    ui_scale: float | None = None
    plant_wind_sway: bool | None = None
    if prefs_xml_text:
        um = PREFS_UISCALE_RE.search(prefs_xml_text)
        if um:
            val = round(float(um.group(1)), 2)
            if 0.0 < val <= 4.0:
                ui_scale = val
        wm = PREFS_WIND_SWAY_RE.search(prefs_xml_text)
        if wm:
            plant_wind_sway = wm.group(1).lower() == "true"

    # 3. ASTC texture compression from `PortHooks.Astc.Start` log
    astc_active: bool | None = None
    if ASTC_ON_RE.search(filtered_text):
        astc_active = True
    elif ASTC_OFF_RGBA_RE.search(filtered_text):
        astc_active = False

    # 4. Camera zoom tier from verified `PortMobile.Perf` banner + `scene set`
    camera_zoom_tier: str | None = None
    banner = parse_perf_measuring_banner(log_text, expected_pid=expected_pid)
    has_scene = len(parse_scene_set_events(log_text, expected_pid=expected_pid)) > 0
    if banner and banner["camera_size"] is not None and has_scene:
        camera_zoom_tier = camera_size_to_zoom_tier(banner["camera_size"])

    return {
        "render_resolution_px": render_px,
        "ui_scale": ui_scale,
        "plant_wind_sway": plant_wind_sway,
        "texture_compression_astc": astc_active,
        "camera_zoom_tier": camera_zoom_tier,
    }


def parse_mods_config_xml(xml_text: str) -> dict[str, Any]:
    """Parse RimWorld `ModsConfig.xml` into version, active DLC names, and non-core mod package IDs."""
    try:
        root = ET.fromstring(xml_text)
    except ET.ParseError as exc:
        return {
            "valid": False,
            "error": f"Malformed ModsConfig.xml: {exc}",
            "version": None,
            "active_mods_raw": [],
            "active_dlcs": [],
            "non_core_mods": [],
        }
    ver_node = root.find("version")
    version = ver_node.text.strip() if (ver_node is not None and ver_node.text) else None
    active_raw: list[str] = []
    active_node = root.find("activeMods")
    if active_node is not None:
        for li in active_node.findall("li"):
            if li.text and li.text.strip():
                active_raw.append(li.text.strip().lower())

    active_dlcs: list[str] = []
    non_core_mods: list[str] = []
    for mod_id in active_raw:
        if mod_id in CORE_MOD_IDS:
            continue
        if mod_id in OFFICIAL_DLC_ID_TO_NAME:
            dlc_name = OFFICIAL_DLC_ID_TO_NAME[mod_id]
            if dlc_name not in active_dlcs:
                active_dlcs.append(dlc_name)
        else:
            non_core_mods.append(mod_id)

    has_required_core = "ludeon.rimworld" in active_raw and "brrainz.harmony" in active_raw
    return {
        "valid": has_required_core,
        "error": None if has_required_core else "ModsConfig.xml is missing required brrainz.harmony or ludeon.rimworld.",
        "version": version,
        "active_mods_raw": active_raw,
        "active_dlcs": active_dlcs,
        "non_core_mods": non_core_mods,
    }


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

    Statistical & continuity contract (`CA-002-R1` & `CA-002-R2` Finding #4):
    - Filters BOTH lower (`>= warmup_seconds`) AND upper (`<= warmup_seconds + measurement_seconds +
      interval_tolerance`) bounds for a single `target_scene_count`.
    - Detects duplicate/out-of-order `scene_elapsed_s` entries and missing/gapped intervals
      (`gap > interval_seconds * 1.6` or late window start after warmup). Missing, duplicate, or
      gapped intervals set `continuity_valid = False` and NEVER inflate `observed_duration_s`.
    - Never fabricates pooled per-frame percentiles (`p50`, `p99`) across multi-interval 5s summaries.
    """
    if interval_seconds <= 0:
        raise ValueError("interval_seconds must be positive.")

    upper_bound: float | None = None
    if measurement_seconds is not None:
        if measurement_seconds <= 0:
            raise ValueError("measurement_seconds must be positive when provided.")
        upper_bound = warmup_seconds + measurement_seconds + max(2.5, interval_seconds * 0.6)

    in_window = [
        s
        for s in samples
        if s.scene_count == target_scene_count
        and s.scene_elapsed_s >= warmup_seconds
        and (upper_bound is None or s.scene_elapsed_s <= upper_bound)
    ]

    if not in_window:
        return {
            "samples_total": len(samples),
            "samples_steady_state": 0,
            "duplicate_sample_count": 0,
            "gap_count": 0,
            "max_interval_gap_s": 0.0,
            "late_window_start": False,
            "continuity_valid": False,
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

    # Continuity, deduplication, and gap check
    max_step_s = interval_seconds * 1.6
    min_step_s = max(0.5, interval_seconds * 0.4)
    steady: list[PerfSample] = [in_window[0]]
    duplicate_count = 0
    gap_count = 0
    max_gap_s = 0.0
    covered_duration_s = interval_seconds

    late_window_start = (in_window[0].scene_elapsed_s - warmup_seconds) > max_step_s
    if late_window_start:
        gap_count += 1
        max_gap_s = round(in_window[0].scene_elapsed_s - warmup_seconds, 2)

    for cand in in_window[1:]:
        delta = cand.scene_elapsed_s - steady[-1].scene_elapsed_s
        if delta < min_step_s:
            duplicate_count += 1
            continue
        if delta > max_step_s:
            gap_count += 1
            if delta > max_gap_s:
                max_gap_s = round(delta, 2)
            # Only credit single interval for `cand`, never the missing gap!
            covered_duration_s += interval_seconds
        else:
            covered_duration_s += delta
        steady.append(cand)

    observed_duration_s = round(covered_duration_s, 2)
    continuity_valid = (duplicate_count == 0 and gap_count == 0 and not late_window_start)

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
    if not continuity_valid:
        unmeasured_reasons.append(
            f"Sample continuity check failed (duplicates={duplicate_count}, gaps={gap_count}, max_gap_s={max_gap_s})."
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

    fps_caps = sorted({s.applied_fps_cap for s in steady if s.applied_fps_cap is not None})
    sched_codes = sorted({s.applied_schedule_code for s in steady if s.applied_schedule_code is not None})
    speeds = sorted({s.speed_text for s in steady if s.speed_text})

    return {
        "samples_total": len(samples),
        "samples_steady_state": len(steady),
        "duplicate_sample_count": duplicate_count,
        "gap_count": gap_count,
        "max_interval_gap_s": max_gap_s,
        "late_window_start": late_window_start,
        "continuity_valid": continuity_valid,
        "window_start_elapsed_s": steady[0].scene_elapsed_s,
        "window_end_elapsed_s": steady[-1].scene_elapsed_s,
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


def parse_trusted_animal_count(
    log_text: str,
    *,
    expected_pid: int | None,
    expected_all_pawns: int,
    expected_colonists: int,
) -> tuple[int | None, str]:
    """Derive a truthful `animal_count` without equating `all_pawns_spawned - colonists_spawned` to animals.

    RimWorld's `mapPawns.AllPawnsSpawnedCount` includes prisoners, guests, raiders, mechanoids, Anomaly
    entities, and wildlife alongside colonists. Therefore:
    1. If a bounded trusted game-side marker (`[CA-Telemetry]` or `[CA-SmokeTest] map_pawns ...`) is
       present in this PID and consistent with `expected_all_pawns` and `expected_colonists`, return its
       measured `RaceProps.Animal` count (`"game_side_telemetry"`).
    2. Else if `expected_all_pawns == expected_colonists` (`0` non-colonist pawns of any category on map),
       `animal_count` is provably `0` (`"zero_non_colonist_pawns_exact"`).
    3. Otherwise (`expected_all_pawns > expected_colonists` with no game-side animal taxonomy), return
       `(None, "unknown_unmeasured_non_colonist_pawns")` so public qualification fails closed instead of
       mislabeling non-colonist humanlikes/entities as animals.
    """
    non_colonists = expected_all_pawns - expected_colonists
    if non_colonists < 0:
        return None, "invalid_scene_pawn_counts"

    matched_counts: list[int] = []
    for _pid, line in _iter_pid_filtered_lines(log_text, expected_pid):
        m = TRUSTED_MAP_PAWNS_RE.search(line)
        if not m:
            continue
        all_p = int(m.group("all"))
        col_p = int(m.group("colonists"))
        ani_p = int(m.group("animals"))
        if all_p == expected_all_pawns and col_p == expected_colonists and 0 <= ani_p <= non_colonists:
            matched_counts.append(ani_p)

    if matched_counts:
        return matched_counts[-1], "game_side_telemetry"
    if non_colonists == 0:
        return 0, "zero_non_colonist_pawns_exact"
    return None, "unknown_unmeasured_non_colonist_pawns"
