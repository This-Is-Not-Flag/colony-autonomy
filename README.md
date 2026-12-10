# Colony Autonomy

An experimental lightweight autonomous colony simulation and Android performance extension for RimWorld, built around [Port17](https://github.com/samilry/rimworld-android-port).

> **Unofficial Clean-Room Engineering Project — Non-Affiliation Notice**
> Colony Autonomy is an independent, unofficial open-source project. It is **not** affiliated with, endorsed by, or supported by **Ludeon Studios Inc.** or the maintainers of **Port17** (`samilry`).
>
> Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.
>
> This repository contains **zero** proprietary RimWorld binaries, decompiled game source code, assets, audio, DLC files, or game saves. Running any future game-integrated build requires the user's own legally purchased copy of RimWorld 1.7 supplied locally.

---

## 1. Project Overview and Current State (`CA-001`)

**Colony Autonomy (CA)** investigates how to pair the deep emergent simulation of **RimWorld 1.7** (running on Ludeon's `.NET 10` / Vulkan **Waylith** engine and brought to ARM64 Android by **Port17**) with an observer-oriented civilization sandbox inspired by *WorldBox* — enabling players to select high-level strategic civilization profiles (`CA-G01`..`CA-G26`) and terminal objectives, observe long-running autonomous societies adapt (or fail) exclusively through legitimate game mechanics, intervene at any moment, and sustain responsive performance within mobile thermal and memory budgets.

> **Truth-in-Engineering Status (`CA-001` — Foundation Milestone)**
> Colony Autonomy is currently at milestone **`CA-001` (Project Foundation, Upstream Audit, Performance Architecture, and Technical Feasibility)**.
> **An autonomous Android gameplay build does not yet exist.** No in-game C# runtime assemblies or physical Android performance gains are claimed in `CA-001`. See the honest capability matrix below and [`PROJECT_STATUS.md`](PROJECT_STATUS.md).

---

## 2. Explicit Attribution and Feature Status Matrix

| Capability / Component | Origin | Current Status | Verification Class |
| :--- | :--- | :--- | :--- |
| Android `NativeActivity` host (`libporthost.so`), `.NET 10.0.12` CoreCLR bootstrap, `WaylithClr` compatibility switches, Slang 2026.19 Android shader compiler, Vulkan interposer, ASTC 4×4 Mali texture cache, `ModPrep` on-device PC mod loader, touch UI (`TapAssist`/`Fit`/`KeyWheel`), `PortMobile.Perf`/`FrameRate`/`Sched`/`MemTrim`/`Agent` | **Upstream (`Port17` by `samilry`, MIT)** — pinned via [`upstream/port17.lock.json`](upstream/port17.lock.json) (`26f3d587`), **not** authored by Colony Autonomy | Upstream source audited; not vendored in this repo | `REMOTE_VERIFIED` (source audit) / `LOCAL_REQUIRED` (build & device run) |
| Source-backed Port17 technical audit, RimWorld EULA & third-party license audit, RimWorld 1.7 C# API feasibility matrix (28 gameplay domains), environment capability audit | **Original Colony Autonomy (`CA-001`)** | **Implemented** | `REMOTE_VERIFIED` |
| Dual-layer `.NET 10` system architecture (`ColonyAutonomy.Core` + standard 1.7 mod adapter), 5 ADRs, 26 strategic profiles (`CA-G01`..`CA-G26`), terminal objectives spec, `CA Device Lab` spec, optimization research backlog, benchmark protocol | **Original Colony Autonomy (`CA-001`)** | **Implemented** (Specifications & ADRs) | `REMOTE_VERIFIED` |
| Benchmark Report JSON Schema `v1.1.0` (constrained Draft 2020-12 subset), paired-delta & platform consistency validator, synthetic fixtures, fail-closed restricted-content & secret scanner, repo/lifecycle/link validator, environment capability checker, automated unit test suite, public-safe CI workflow | **Original Colony Autonomy (`CA-001` / `CA-001-R1`)** | **Implemented & Executed** | `REMOTE_VERIFIED` |
| Local Port17 APK assembly with owner's RimWorld 1.7, `CA Device Lab` ADB runner, physical ARM64 Android baseline measurements | **Planned (`CA-002`)** | Planned (Not yet implemented) | `LOCAL_REQUIRED` / `NOT_TESTED` |
| Evidence-backed reversible simulation/Android optimizations | **Planned (`CA-003`, `CA-011`)** | Planned (Hypotheses cataloged; zero gains claimed) | `NOT_TESTED` |
| Game-independent `.NET 10` Utility AI + bounded shallow HTN planning core (`ColonyAutonomy.Core`) | **Planned (`CA-004`)** | Planned | `NOT_TESTED` |
| In-game autonomous survival, colony development, crisis defense, mobile Observer UI (EN/RU), and 5-DLC integration | **Planned (`CA-005`..`CA-012`)** | Planned | `LOCAL_REQUIRED` / `NOT_TESTED` |
| RimWorld 1.6 or older (Unity/Mono/IL2CPP), 32-bit ARM (`armeabi-v7a`), iOS, bundled proprietary game files, mandatory LLM / cloud / paid AI inference | **Out of Scope** | **Unsupported** | `NOT_APPLICABLE` |

---

## 3. Core Architectural Pillars

1. **Performance Core** ([`BENCHMARK_PROTOCOL.md`](docs/performance/BENCHMARK_PROTOCOL.md), [`OPTIMIZATION_BACKLOG.md`](docs/performance/OPTIMIZATION_BACKLOG.md)):
   - Continuous mobile performance engineering targeting `<= 5.0%` paired realized TPS regression and `<= 50.0 MiB` paired steady-state memory delta for autonomous AI, zero mandatory LLM/ML runtimes, and 5 planned runtime profiles (`Economy`, `Balanced`, `Performance`, `Simulation Priority`, `Adaptive`) designed to compose with Port17's `FrameRate` and `Sched` subsystems (`NOT_TESTED` on hardware until `CA-002`/`CA-011`).
2. **Autonomous Colony** ([`SYSTEM_ARCHITECTURE.md`](docs/architecture/SYSTEM_ARCHITECTURE.md), [`ADR-0004`](docs/decisions/ADR-0004-lightweight-hybrid-ai-architecture.md)):
   - Lightweight in-process `.NET 10` C# controller combining Utility AI scoring, bounded shallow HTN task decomposition (`depth <= 3`, `nodes <= 32`), capped event-driven crisis queues, per-tick mutation/cursor caps, and per-frame cumulative scheduling — reusing RimWorld's native `ThinkNode`/`JobGiver` pawn AI and executing strictly through legitimate player-equivalent gameplay mechanics.
3. **Observer Mode** ([`STRATEGIC_PROFILE_CATALOG.md`](docs/objectives/STRATEGIC_PROFILE_CATALOG.md), [`TERMINAL_OBJECTIVES.md`](docs/objectives/TERMINAL_OBJECTIVES.md)):
   - Four gameplay modes (`Classic`, `Assisted`, `Observer`, and isolated `Experimenter`), 26 shared-core civilization profiles (`CA-G01`..`CA-G26`), orthogonal official & custom terminal objectives, conservative 9-category permissions, preallocated ring-buffer Decision Inspector, and planned English + Russian localization.

---

## 4. Repository Structure

```text
.
├── AGENTS.md                        # Persistent agent governance & GitHub reviewer sync rules
├── PROJECT_STATUS.md                # Authoritative milestone & lifecycle checkpoint
├── ROADMAP.md                       # Dependency-aware roadmap (CA-001 .. CA-014)
├── LICENSE                          # MIT License (original Colony Autonomy work)
├── THIRD_PARTY_NOTICES.md           # Verbatim Ludeon EULA notice & upstream license attributions
├── CONTRIBUTING.md                  # Clean-room workflow & pre-push verification gates
├── SECURITY.md                      # Secret prevention, ADB/save safety & redaction policy
├── upstream/
│   └── port17.lock.json             # Pinned Port17 commit (26f3d587) & file SHA-256 lockfile
├── schemas/
│   └── benchmark-report.schema.json # Constrained Draft 2020-12 benchmark schema (v1.1.0)
├── fixtures/
│   └── benchmarks/                  # Valid & negative synthetic benchmark validation fixtures
├── docs/
│   ├── research/                    # Port17 audit, AI/API feasibility, EULA/licenses, env audit
│   ├── architecture/                # System architecture, remote/local workflow, CA Device Lab spec
│   ├── performance/                 # Reproducible benchmark protocol & optimization backlog
│   ├── objectives/                  # 26 strategic profiles (CA-G01..G26) & terminal objectives
│   ├── decisions/                   # Architectural Decision Records (ADR-0001 .. ADR-0005)
│   └── reports/                     # Milestone evidence reports (CA-001.md)
├── tools/                           # Zero-dependency Python 3.12 validation & security CLIs
├── tests/                           # Automated unit & negative-case verification suite
└── .github/                         # Issue/PR templates & pinned public-safe CI workflow
```

---

## 5. Reproducible Local Verification (Zero Proprietary Files Needed)

Requires Python `3.11+` (uses standard library only):

```bash
# 1. Audit execution environment capabilities (public-safe)
python3 tools/check_env.py --mode auto --public-safe

# 2. Scan working tree, Git index, and Git commit history for restricted files, binaries & secrets
python3 tools/scan_restricted.py --scan-git-history

# 3. Validate deliverables, lifecycle metadata, EULA notices, lockfile, 26 profiles, ADRs & links
python3 tools/validate_repo.py

# 4. Validate benchmark JSON schema v1.1.0 and synthetic valid/negative fixtures
python3 tools/validate_benchmarks.py

# 5. Run full automated unit test suite
python3 -m unittest discover -s tests -v
```

---

## 6. License

Original code, schemas, tooling, and documentation in this repository are released under the [MIT License](LICENSE). See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) and [`docs/research/LICENSE_AND_DISTRIBUTION.md`](docs/research/LICENSE_AND_DISTRIBUTION.md) for upstream attributions and RimWorld EULA obligations.
