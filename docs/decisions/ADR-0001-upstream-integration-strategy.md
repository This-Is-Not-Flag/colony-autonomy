# ADR-0001: Upstream Port17 Integration via External Pinned Checkout & Lockfile

- **Status**: Accepted (`CA-001` / `CA-001-R3`)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

Integrate [`samilry/rimworld-android-port`](https://github.com/samilry/rimworld-android-port) (**Port17**) as an **external dependency with a reproducible, cryptographically verified preparation process** pinned by [`upstream/port17.lock.json`](../../upstream/port17.lock.json) (`26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`, tag `v2026.11.06`), rather than vendoring Port17 into this repository, maintaining a permanent divergent fork, or coupling public CI checkouts to a Git submodule.

## Context

CA-001 Section 6 requires evaluating four upstream integration strategies:
1. Pinned upstream checkout (vendored or lock-driven).
2. Git submodule.
3. Maintained upstream fork.
4. External dependency with a reproducible preparation process.

Colony Autonomy aims for minimal upstream divergence, clear public portfolio attribution (never presenting upstream work as original Colony Autonomy code), and clean-room remote CI execution without downloading unused native porting trees on every docs/AI commit.

## Alternatives Considered

1. **Vendored Upstream Tree in `colony-autonomy`**: Copies ~51k LOC of Port17 C#/C/C++/Java and 36 third-party license files directly into our repo. Blurs portfolio attribution (CA-001 Section 24), bloats diffs, and creates manual merge churn across RimWorld 1.7 unstable updates.
2. **Git Submodule**: Lightweight pointer, but complicates shallow CI checkouts, cannot independently verify file-level SHA-256 digests without custom hooks, and tempts contributors to point the submodule at unreviewed forks when testing local tweaks.
3. **Maintained Upstream Fork (`This-Is-Not-Flag/rimworld-android-port`)**: Only necessary if Colony Autonomy must modify `libporthost.so`, `MainActivity.java`, or `PortHooks.dll`. `[SOURCE-INSPECTED]` upstream code shows Port17 prepares and loads standard RimWorld 1.7 C# mod packages on-device via `ModPrep` IL rewrite rules (v14), exposes `perftest.txt`/`perfcmd.txt` (`PortMobile.Perf`), and exposes loopback JSON-RPC (`PortMobile.Agent`) (actual runtime execution of Colony Autonomy through `ModPrep` remains `NOT_TESTED` / `LOCAL_REQUIRED` until `CA-002`/`CA-005`).
4. **External Pinned Dependency with `upstream/port17.lock.json` (Selected)**: Records the exact upstream URL, commit SHA, tree SHA, tag, runtime expectations, and SHA-256 checksums of key upstream scripts/sources. Local builds (`CA Device Lab` in `CA-002`) clone Port17 into gitignored `external/port17/`, checkout the pinned SHA, and verify every SHA-256 digest before building.

## Evidence

- `samilry/rimworld-android-port` @ `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (`[SOURCE-INSPECTED]`): `hooks/StartupHook.cs` (`LoadModAssembly` + `ModPrep` rules v14) adapts standard PC 1.7 mod assemblies on-device without APK/host edits; `host/build.sh` supports `TEST_PACKAGE` side-by-side builds via environment variables; `mobile/Perf.cs` and `mobile/Agent.cs` implement file/loopback automation hooks (local verification `LOCAL_REQUIRED` in `CA-002`).

## Consequences

- **Zero upstream divergence** in `CA-001`..`CA-005+`.
- Unambiguous distinction between `samilry`'s upstream work and original Colony Autonomy contributions.
- Public CI runs in seconds without fetching Port17 or 2.5 GB of native Android NDK/Slang dependencies.

## Risks

- If `samilry/rimworld-android-port` is ever deleted or made private on GitHub, external fetches could fail. *Mitigation*: The project owner can keep a private/untouched mirror backup locally or fork on GitHub solely for archival continuity without diverging from upstream commits.
- Future adaptive thermal/host features (`CA-011`) might eventually benefit from a small upstream patch. *Mitigation*: Prefer reflection-gated `PortMobile` interop or upstream PRs first; introduce a minimal patch queue or fork only if measured evidence requires host C/Java changes.

## Reversibility

**High.** Converting `upstream/port17.lock.json` into a Git submodule or attaching a quilt-style patch series or maintained fork in a future ADR requires zero changes to `ColonyAutonomy.Core` or `ColonyAutonomy.Game`.
