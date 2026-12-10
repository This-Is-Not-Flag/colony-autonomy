# ADR-0003: Dual-Layer `.NET 10` C# Architecture (`ColonyAutonomy.Core` + Standard 1.7 Mod Adapter)

- **Status**: Proposed (`CA-001` Review)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

Implement Colony Autonomy in **C# targeting `.NET 10` (`net10.0`)**, split across two strict assembly boundaries:

1. **`ColonyAutonomy.Core`** — Zero proprietary assembly dependencies (`System.*` only); houses all state snapshots, Goal Registry (`CA-G01`..`CA-G26`), Terminal Objectives, Policy/Permission engine, Utility AI + bounded HTN planner, multi-frequency scheduler, microsecond budgeter, and structured `DecisionRecord` ring buffer.
2. **`ColonyAutonomy.Game`** — Standard RimWorld 1.7 mod assembly (`Mods/ColonyAutonomy/1.7/Assemblies/`), executing strictly on the main game thread via `Verse.GameComponent` / `Verse.MapComponent`, translating abstract core commands into validated `Verse`/`RimWorld` API calls, rendering Observer Mode UI, persisting via `Verse.Scribe`, and optionally bridging to `PortMobile` via reflection when running on Android Port17.

## Context

CA-001 Section 14 specifies: *"The game-independent planning core should preferably be written in C# if supported by the verified integration architecture. Keep the planning core independently testable without proprietary game assemblies."* Prior to auditing Port17, it was unknown whether Port17 used Mono, Unity IL2CPP, or .NET CoreCLR, or whether custom APK integration was required to run managed extensions.

## Alternatives Considered

1. **Out-of-Process Python / Native Sidecar over TCP (`zorrobyte/rimagent` pattern)**: Adds IPC serialization overhead every cycle, increases battery/process memory footprint on Android, complicates Android lifecycle management, and violates single-APK/mod simplicity.
2. **Embedding Inside a Forked `PortMobile.dll`**: Couples Colony Autonomy tightly to Port17 builds, prevents testing Colony Autonomy on desktop PC RimWorld 1.7 without Android hardware, and causes merge conflicts with upstream `PortMobile`.
3. **Single Monolithic RimWorld Mod Assembly**: Prevents compiling or running automated unit tests and synthetic AI benchmarks in Remote Agents and public GitHub Actions where `Assembly-CSharp.dll` is legally absent.
4. **Dual-Layer `.NET 10` C# Core + Standard 1.7 Mod Adapter (Selected)**: Maximizes remote automated verification while running in-process on both PC RimWorld 1.7 and Android Port17 with zero IPC marshaling overhead.

## Evidence

- `samilry/rimworld-android-port` @ `26f3d587`:
  - `host/host.c` & `BUILDING.md`: Port17 runs stock `Microsoft.NETCore.App.Runtime.android-arm64` `10.0.12`.
  - `hooks/StartupHook.cs` & `patch/ModPrep.cs`: Standard 1.7 PC mod DLLs load automatically into CoreCLR with shared `0Harmony.dll` (Harmony 3.0).
  - `hooks/WaylithClr.cs`: `WaylithClr.FieldInjection.IsSupported => false` on Android, confirming `GameComponent` / `MapComponent` + Harmony 3.0 is the portable integration path (not 1.7.4995+ Prepatcher field injection).
- Remote Agent VM audit ([`ENVIRONMENT_CAPABILITIES.md`](../research/ENVIRONMENT_CAPABILITIES.md)): `.NET SDK 10.0.115` is preinstalled in the remote environment and available on GitHub Actions `ubuntu-24.04`.

## Consequences

- 100% of AI decision logic, budgeting, failure handling, and profile math can be developed, unit-tested, and benchmarked remotely (`REMOTE_VERIFIED`).
- The exact same `ColonyAutonomy.Core.dll` + `ColonyAutonomy.Game.dll` mod folder runs on desktop RimWorld 1.7 (fast local dev iteration) and Android Port17 (`LOCAL_VERIFIED` qualification).
- Clean save deactivation: removing the mod leaves saves intact (only orphaned `GameComponent`/`MapComponent` XML nodes, which RimWorld safely ignores on load).

## Risks

- Allocations at the `Core ↔ Game` DTO boundary could add GC pressure if designed naively. *Mitigation*: Pass reusable preallocated `ColonyStateSnapshot` buffers and `readonly record struct` command descriptors — zero per-tick heap allocations across the boundary.

## Reversibility

**High.** `ColonyAutonomy.Core` remains completely decoupled from how `ColonyAutonomy.Game` is loaded (whether as a standard `Mods/` folder entry or pre-bundled alongside `PortMobile.dll` in a local personal APK).
