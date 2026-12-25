# Colony Autonomy Smoke Test Mod (`CA-002`)

`mods/ColonyAutonomy.SmokeTest/` is an **independent, minimal, read-only RimWorld 1.7 C# mod skeleton** authored strictly for Milestone `CA-002` (`ModPrep` v14 and Android Port17 mod-loading smoke verification).

## Scope and Safety Guarantees

- **Zero gameplay mutation**: Performs no ticks, no pawn orders, no job/bill/blueprint writes, and no Harmony patches.
- **Zero save schema mutation**: `SmokeTestGameComponent.ExposeData()` writes zero custom Scribe nodes, so loading or removing the smoke test mod does not alter save files.
- **Zero proprietary binaries distributed**: Compiles only locally against the owner's legally owned `RIMWORLD_DIR` (`Assembly-CSharp.dll`, `UnityStubs.dll`, `Waylith.UnityCompat.dll`) with `<Private>false</Private>`.
- **Disjoint from parallel track `CA-004`**: Does not reference, edit, or depend on `src/ColonyAutonomy.Core/`.

## Local Build and Staging (Outside Tracked Repository)

Use `CA Device Lab` so compiled outputs are staged strictly outside this tracked repository:

```bash
python3 -m tools.device_lab stage-smoke-mod --dry-run --json
python3 -m tools.device_lab stage-smoke-mod --rimworld-dir "<RIMWORLD_DIR>" --json
```

Expected structured log lines verified by `tools/device_lab/parsers.py`:

```text
[CA-SmokeTest] loaded version=0.1.0 runtime=10.0.12 rimworld=1.7.xxxx
[CA-SmokeTest] game_finalize_init program=Playing
```

## Future Contract Alignment (`CA-005`)

In `CA-005`, the real in-game adapter (`ColonyAutonomy.Game`, per `ADR-0003`) will replace this smoke skeleton by:

1. Referencing `CA-004`'s game-independent `ColonyAutonomy.Core` library (snapshot contracts, permission engine, bounded HTN/Utility planner, and scheduler).
2. Implementing the main-thread `IGameWorldReader` and `IGameCommandExecutor` adapter boundaries strictly on RimWorld's main thread inside `GameComponent` / `MapComponent`.
3. Adding compact `Scribe` persistence and clean deactivation semantics tested via `CA Device Lab`'s save round-trip harness.

## Legal Disclaimer

Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.
