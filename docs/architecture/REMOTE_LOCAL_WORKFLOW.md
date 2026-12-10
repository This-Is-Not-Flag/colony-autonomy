# Hybrid Remote / Local Engineering Workflow (`CA-001`)

Colony Autonomy operates across four distinct environments — **Antigravity Remote Agents**, **GitHub Actions CI**, the **Owner's Local Workstation**, and **Physical ARM64 Android Devices** — under strict legal clean-room and verification-integrity boundaries.

---

## 1. Environment Responsibility Matrix

```mermaid
flowchart LR
    subgraph CLOUD["Public Clean-Room Cloud (Zero Proprietary Files)"]
        REMOTE["Antigravity Remote Agents<br/>(Ubuntu 24.04 x86_64, .NET 10, Python 3.12)"]
        GHA["GitHub Actions Public CI<br/>(ubuntu-24.04, read-only permissions)"]
        GH["GitHub Repository<br/>Authoritative State, Issues, PRs, ADRs, Redacted Evidence"]
    end

    subgraph LOCAL["Owner-Controlled Local Lab (Legally Owned Inputs)"]
        PC["Owner's Workstation<br/>(RimWorld 1.7 + 0Harmony.dll + Port17 Build + CA Device Lab)"]
        PHONE["Physical ARM64 Vulkan Android Device<br/>(Port17 Tester APK + CA Mod + Real Gameplay/Thermal/Perf)"]
    end

    REMOTE -->|Commits, Issues, Draft PRs| GH
    GH -->|Triggers Public Checks| GHA
    GH -->|Coordinator (ChatGPT) & Owner Review| REMOTE
    GH -->|Pinned SHA Checkout| PC
    PC -->|ADB Install, perftest.txt, Agent RPC| PHONE
    PHONE -->|Metrics, Logs, Traces| PC
    PC -->|Redacted Public-Safe Benchmark JSON (redaction_applied=true)| GH
```

| Engineering Activity | Remote Agent | Public GitHub CI | Owner Local PC | Physical Android Device |
| :--- | :---: | :---: | :---: | :---: |
| Upstream source research & EULA/license audits | **Primary** | Automated check | — | — |
| System architecture, ADRs, roadmap, docs | **Primary** | Link/structure check | — | — |
| `ColonyAutonomy.Core` (.NET 10 pure AI core) build & unit tests | **Primary** | **Automated** | Supported | Runs inside game |
| Synthetic AI planning & memory-bound benchmarks | **Primary** | **Automated** | Supported | — |
| Restricted-content & secret scanning | **Primary** | **Automated** | Pre-push gate | — |
| Compiling `ColonyAutonomy.Game` against `RIMWORLD_DIR` DLLs | Prohibited | Prohibited | **Primary** | — |
| Building `port17-tester.apk` (`fetch-deps.sh` + `build-all.sh`) | Prohibited / Unfeasible | Prohibited | **Primary** | — |
| ADB staging, Vulkan driver check, FPS/TPS/PSS/GC/thermal measurement | Impossible | Impossible | Orchestrator (`CA Device Lab`) | **Primary (`LOCAL_VERIFIED`)** |

---

## 2. Clean-Room Interface Boundary Pattern

To maximize what Remote Agents can develop and test autonomously **without** proprietary RimWorld DLLs:

1. **Zero-Dependency Core (`ColonyAutonomy.Core`)**:
   - Contains 100% of state models (`ColonyStateSnapshot`), strategic profile definitions (`CA-G01`..`CA-G26`), terminal objective evaluators, policy/permission gates, Utility AI response curves, bounded HTN task planners, failure-backoff tables, microsecond budgeters, and structured `DecisionRecord` ring buffers.
   - Communicates exclusively through plain C# value/DTO interfaces (`IGameWorldReader`, `IGameCommandExecutor`).
   - Verified `REMOTE_VERIFIED` via deterministic unit tests and synthetic stress fixtures on the remote VM's `.NET 10` SDK.
2. **Thin Main-Thread Game Adapter (`ColonyAutonomy.Game`)**:
   - Contains **no** strategic scoring math; translates `ColonyStateSnapshot` reads and `GameCommand` executions directly to verified `Verse.*` and `RimWorld.*` APIs ([`AI_INTEGRATION_AUDIT.md`](../research/AI_INTEGRATION_AUDIT.md)).
   - Remote Agents author and review adapter C# source files against verified API contracts; compilation against `Assembly-CSharp.dll` / `Waylith.dll` and in-game verification are marked `LOCAL_REQUIRED` until executed by `CA Device Lab` on the owner's workstation (`LOCAL_VERIFIED`).

---

## 3. Verification Classification Protocol

Every claim in PR descriptions, `PROJECT_STATUS.md`, and `docs/reports/CA-XXX.md` must carry an explicit tag:

- `REMOTE_VERIFIED`: Executed in the Remote Agent VM or GitHub Actions with command + exit code recorded.
- `LOCAL_VERIFIED`: Executed on the owner's local PC or physical Android device with redacted machine-readable evidence committed or attached.
- `LOCAL_REQUIRED`: Implementation ready, awaiting local proprietary game compilation or physical Android device execution.
- `NOT_TESTED`: Present in repository or upstream, not yet executed under test.
- `BLOCKED`: Halted on an external authorization, legal question, or missing dependency.
- `NOT_APPLICABLE`: Out of scope for the target artifact.

---

## 4. Closed-Loop Evidence Feedback Cycle (Minimizing Owner Manual Burden)

Once `CA Device Lab` is operational (`CA-002`+):

1. **Remote Agent** implements an authorized optimization or AI task on a descriptive branch (`<category>/<descriptive-purpose>`, e.g., `perf/android-performance-baseline` or `ai/lightweight-colony-planner`), passes all remote checks, opens a Draft PR with a human-readable English title, and specifies the exact single-command `CA Device Lab` invocation in the PR summary.
2. **Project Owner** reviews/approves running the single local `CA Device Lab` command on their workstation with a connected Android phone.
3. **`CA Device Lab`** verifies the Git commit SHA and `upstream/port17.lock.json`, builds locally against `RIMWORLD_DIR`, runs controlled benchmark saves via Port17's `perftest.txt` / `PortMobile.Agent`, redacts all private paths/serials, validates output against [`schemas/benchmark-report.schema.json`](../../schemas/benchmark-report.schema.json), and writes a public-safe JSON report.
4. **Owner** commits or uploads the public-safe JSON report to the PR/branch.
5. **Remote Agent & ChatGPT Coordinator** synchronize from GitHub (per [`AGENTS.md` Section 3](../../AGENTS.md#3-mandatory-github-authentication-and-reviewer-synchronization-protocol)), analyze the real physical-device measurements (`LOCAL_VERIFIED`), iterate if regressions exist, or evaluate readiness for milestone acceptance.
