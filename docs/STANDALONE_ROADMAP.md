# Standalone Android Game Roadmap (`CA-S01` — `CA-S07`)

This document tracks the clean-room standalone 2D Android colony game track on branch `feature/standalone-android-colony-prototype` ([Draft PR #8](https://github.com/This-Is-Not-Flag/colony-autonomy/pull/8)). It is separate from and preserves the original RimWorld 1.7 / Port17 mod roadmap in [`ROADMAP.md`](../ROADMAP.md) (`CA-001`..`CA-014`).

All standalone builds reuse `ColonyAutonomy.Core`, `ColonyAutonomy.Adapter`, `ColonyAutonomy.Observer`, `ColonyAutonomy.Simulation2D`, and `ColonyAutonomy.AndroidDemo` with zero proprietary game files, zero network runtime, and zero paid services.

---

## Release Sequence

| Phase | Codename | Status | Core Focus |
| :--- | :--- | :--- | :--- |
| **`CA-S01`** | **First Village** | `READY_FOR_OWNER_PLAYTEST` | Honest spatial pathfinding, job reservations, balanced discrete-portion food/material economy, real mortality & care, 6 distinct pioneers with skills/traits/social rest, 4 operating modes, 3,600 ticks/day fixed-step clock, save migration & multi-slot menu, cohesive illustrated valley art & mobile UX, independent two-round audit, ARM64 + x64 emulator APKs. *(Physical ARM64 playtest & acceptance pending owner review.)* |
| `CA-S02` | Shelter, Rooms & Climate | `PLANNED` | Multi-room layouts, indoor warmth/roofing, expanded seasonal shifts and storage logistics. *(Gated on `CA-S01` review and owner authorization.)* |
| `CA-S03` | Living Pioneers & Relationships | `PLANNED` | Deeper relationships, moods, personal histories, and emergent small-group dynamics. |
| `CA-S04` | Craft Chains & Settlement Growth | `PLANNED` | Expanded workshops, tool/apparel chains, and staged village expansion. |
| `CA-S05` | Crises, Medicine & Defense | `PLANNED` | Richer hazards, triage/illness chains, and tactical perimeter defense. |
| `CA-S06` | Biomes & World Variety | `PLANNED` | Distinct biome rulesets, terrain tradeoffs, and replayable scenario presets. |
| `CA-S07` | Long-Run Polish & Preview | `PLANNED` | Multi-year longevity qualification, adaptive performance profiles, and personal preview polish. |

---

## `CA-S01 — First Village` Ordered Checkpoints & Acceptance Checklist

### Checkpoint `S01-A` — Honest & Legible Simulation (`PASSED`)
- [x] **A1. Walkability, Footprints & Bounded A\* Pathfinding**: Walkability grid, occupied footprints, interaction tiles, impassable water/obstacles, bounded A\* with versioned path invalidation, live rendered paths matching actual movement.
- [x] **A1. Typed Jobs & Reservations**: Explicit job lifecycle (`Candidate -> Reserved -> Travel -> Work -> Deliver/Complete/Cancel`), resource/workstation/material claims with guaranteed release on cancel, death, or unreachable target.
- [x] **A1. Scored Job Selection & Pioneers**: Normalized multi-factor scoring with hysteresis & logged selection reasons; 6 distinct starting pioneers with varied skills, 2 functional traits each, and 1 genuine rest/social interaction.
- [x] **A1. Operating Modes**: Authentic `Observer`, `Assisted`, `Classic`, and opt-in `Experimenter` rules; pause, manual orders, and STOP never bypass constraints or leak authority across save/load.
- [x] **A2. Discrete Portion Economy & Balance**: Single data catalog (`3,600 ticks/day`, `150 ticks/hour`); `6 x 2 = 12 portions/day` demand, ~36 starting portions (24 cooked + 12 raw), 8 staggered fertile plots, `3 raw + 1h -> 3 cooked` hearth recipe, finite stone vs. renewable trees/berries with regrowth delays, conserved inventory ledger (`Available + Reserved + Carried + InProgress`), real progressive starvation & untreated bleeding mortality (no `0.15f` health floor).
- [x] **A3. Persistence & Causality**: Versioned save schema (`v2`) persisting PRNG, active jobs/reservations, footprints, durable milestone & individual history; staged atomic validation, corruption rejection, and clean `v0.1`/`v0.2` migration preserving elapsed game time.
- [x] **S01-A Hard Gate**: All baseline (64) + focused regression tests passing (`72/72`); Day-18 cooking bottleneck reproduced & fixed; 20 frozen normal seeds (10 dev + 10 holdout, `10/10` holdout survive Day 30 with no food-bug death and `>= 2d` reserve); depleted-food pressure fixture, obstacle fixture, and impossible-supply failure proof verified.

### Checkpoint `S01-B` — Visual & Understandable Game (`PASSED`)
- [x] **B1. Illustrated Valley & Layered Characters**: 6–8 readable terrain/access variants, depleted node visuals, 4 crop growth stages, 6 recognizable structure silhouettes with progress-linked construction stages, 6 distinct directional pioneers with task poses & carried items, live A\* paths.
- [x] **B2. Menus, People Roster, Chronicle & Accessibility**: Main Menu (`New Settlement` / `Continue` / `Saved Worlds` / `Settings`), multi-slot saves with autosave indicator & overwrite confirmation, compact top HUD, `48dp` bottom nav (`Pause/Speed`, `Goals`, `People`, `Chronicle`, `Overview`, `Settings`), follow-camera + release, durable milestones with safe fallback for gone entities, 3-step interactive guide, RU/EN natural strings, TalkBack labels & font scaling.
- [x] **S01-B Hard Gate**: Same-scale v0.2 vs S01 portrait & landscape screenshots + contact sheet, `>= 60s` real autonomous gameplay recording (`65s`, `5.0 MB`), `6/30/50` emulator comparison metrics (`EMULATOR_SWIFTSHADER_NOT_PHYSICAL_DEVICE`), font-scaling (`1.35x`), rotation, and pause-autosave continuity verified with zero crashes/ANRs.

### Checkpoint `S01-C` — Release Integration & Two-Round Independent Audit (`PASSED` — `READY_FOR_OWNER_PLAYTEST`)
- [x] **Two-Round Independent Review**: Round 1 specialist reviews (3 independent read-only auditors across simulation/economy, art/UX/localization/accessibility, and Android/persistence/performance/hygiene) surfaced 8 P0 and 21 P1 findings; all P0/P1 findings fixed and re-verified by 2 fresh Round 2 independent auditors (`PASS_FOR_OWNER_PLAYTEST` at `d867bb8` with 0 open P0, 0 open P1, all S01 rubric dimensions 3.0–4.0 / 4.0).
- [x] **Determinism & Safety Gates**: Locked `.NET 10` Debug & Release builds/tests passing (`81/81` incl. 20-seed 30-day survival gates, Day-18 food-bottleneck gate, `Large30` continuous vs. save/reload bit-identical digest, lost-path/reissued-job/stale-feedback lease tests, crash-safe atomic `.bak` save/recovery, and 441/441 EN/RU parity), `ColonyAutonomy.Core.Benchmarks --smoke` passing (`0.000 B/t`), `scan_restricted.py --scan-git-history`, `validate_repo.py`, and `validate_benchmarks.py` all PASS; zero edits to accepted `src/ColonyAutonomy.Core/` C# source.
- [x] **Deliverables**: Signed `ColonyAutonomy-2D-S01-arm64-debug.apk` (`36,539,362` B, `arm64-v8a`) + `ColonyAutonomy-2D-S01-x64-emulator-debug.apk` (`36,632,970` B, `x86_64`) verified with `apksigner` (v2/v3) & `aapt2` outside Git (preserving `v0.1` and `v0.2` rollback checkpoints), apples-to-apples v0.2 vs. S01-C Android 15 emulator benchmarks (`EMULATOR_SWIFTSHADER_NOT_PHYSICAL_DEVICE`; physical ARM64 remains `NOT_TESTED` / `LOCAL_REQUIRED`), 23 refreshed screenshots + 65 s gameplay video + contact sheet, and PR #8 updated with Russian playtest guide. Stopped at `READY_FOR_OWNER_PLAYTEST` (not merged or self-accepted).
