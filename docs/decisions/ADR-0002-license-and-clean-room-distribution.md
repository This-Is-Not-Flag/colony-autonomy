# ADR-0002: MIT License and Zero-Proprietary Clean-Room Public Distribution

- **Status**: Accepted (`CA-001` / `CA-001-R3`)
- **Date**: `2026-12-10`
- **Milestone**: `CA-001`

## Decision

1. License all original Colony Autonomy source code, schemas, scripts, and documentation under the **MIT License** ([`LICENSE`](../../LICENSE)).
2. Enforce a **strict zero-proprietary, zero-stripped-reference-assembly public repository rule**: never commit proprietary RimWorld binaries, decompiled game code, game assets, `.rws` saves, keystores, or machine-extracted reference assemblies (`Publicizer`/`Refasmer` outputs from Ludeon DLLs).
3. Include Ludeon Studios' mandatory verbatim Derivative Work disclaimer in [`README.md`](../../README.md), [`THIRD_PARTY_NOTICES.md`](../../THIRD_PARTY_NOTICES.md), and future in-game UI.

## Context

Colony Autonomy is a public open-source engineering portfolio project integrating with a proprietary commercial game (RimWorld by Ludeon Studios Inc.) and an MIT-licensed unofficial Android port (Port17).

## Alternatives Considered

1. **Apache-2.0 License**: Permissive and includes an express patent clause, but MIT is the universal standard across the RimWorld ecosystem (`Port17`, `Harmony 3.0`, `Mono.Cecil`, `.NET 10`, `Free Will`, `Colony Manager Redux` code) and minimizes friction when collaborating with upstream.
2. **GPL-3.0 / LGPL-2.1**: Copyleft licenses create legal friction with dynamic linking against proprietary game assemblies and Ludeon's EULA "Derivative Licence" grant.
3. **Committing Stripped Reference DLLs (`.deps/refs/*.dll`) for Public CI Game-Adapter Compilation**: Some RimWorld mods commit metadata-only reference DLLs to compile game-facing code in GitHub Actions. Under a conservative reading of RimWorld EULA ("any part of the Software"), redistributing assemblies mechanically derived from `Assembly-CSharp.dll` or `Waylith.dll` without explicit Ludeon authorization introduces avoidable legal risk.

## Evidence

- RimWorld EULA (`https://rimworldgame.com/eula/`, last updated April 7, 2022, verified HTTP 200 on `2026-12-10`): prohibits distributing any part of the Software, requires Mods to be distributed free of charge without ads or in-mod donation prompts, mandates the exact Ludeon trademark/non-endorsement disclaimer, and forbids using Ludeon Marks in project titles.
- Port17 `LICENSE` (`26f3d587`): MIT License (`Copyright (c) 2026 samilry`); `SteamKit2` (`LGPL-2.1`) is isolated in `PortWorkshop` and completely unused by Colony Autonomy.

## Consequences

- MIT licensing for all original Colony Autonomy source code, schemas, tooling, and documentation, paired with an evidence-based engineering clean-room policy (not formal legal advice or guaranteed legal certainty, as Ludeon Studios retains sole interpretive and revocation discretion under the RimWorld EULA).
- Automated policy and pattern checks via [`tools/scan_restricted.py`](../../tools/scan_restricted.py) (enforcing a strict UTF-8 text-only, no-binary, no-archive, no-symlink tracked source policy) and [`tools/validate_repo.py`](../../tools/validate_repo.py) on every commit and CI run, recognizing that automated scanning is a heuristic gate rather than formal proof of the absence of all secrets or IP.
- `ColonyAutonomy.Core` compiles and tests in public CI against `.NET 10` BCL only, while `ColonyAutonomy.Game` compiles locally against the owner's legally purchased `RIMWORLD_DIR` (`LOCAL_REQUIRED`).

## Risks

- Public GitHub Actions cannot compile `ColonyAutonomy.Game` against real `Assembly-CSharp.dll` signatures, meaning signature drift across RimWorld 1.7 unstable updates is caught during local `CA Device Lab` builds rather than remote CI. *Mitigation*: Keep `ColonyAutonomy.Game` as thin as possible (`ADR-0003`) and verify local builds automatically in `CA Device Lab` (`CA-002`+).

## Reversibility

**Moderate for license; High for build tooling.** Outbound MIT license grants on published commits are irrevocable for those commits, which aligns with the owner's public portfolio goal. If clean-room hand-authored C# stub interfaces are ever desired for CI syntax checking of `ColonyAutonomy.Game`, they can be added safely without touching proprietary files.
