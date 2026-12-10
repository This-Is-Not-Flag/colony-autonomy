# Architectural Decision Records (ADRs)

This directory stores formal Architectural Decision Records for **Colony Autonomy (CA)**. Every significant architectural, licensing, runtime, AI, or performance methodology decision must record:

1. **Decision**
2. **Context**
3. **Alternatives Considered**
4. **Source-Backed Evidence**
5. **Consequences**
6. **Risks**
7. **Reversibility**

## Index

| ADR ID | Title | Status | Milestone |
| :--- | :--- | :--- | :--- |
| [`ADR-0001`](ADR-0001-upstream-integration-strategy.md) | Upstream Port17 Integration via External Pinned Checkout & Lockfile | Accepted (`CA-001` / `CA-001-R3`) | `CA-001` |
| [`ADR-0002`](ADR-0002-license-and-clean-room-distribution.md) | MIT License and Zero-Proprietary Clean-Room Public Distribution | Accepted (`CA-001` / `CA-001-R3`) | `CA-001` |
| [`ADR-0003`](ADR-0003-runtime-and-mod-integration-boundary.md) | Dual-Layer `.NET 10` C# Architecture (`ColonyAutonomy.Core` + Standard 1.7 Mod Adapter) | Accepted (`CA-001` / `CA-001-R3`) | `CA-001` |
| [`ADR-0004`](ADR-0004-lightweight-hybrid-ai-architecture.md) | Hybrid Utility AI + Bounded Shallow HTN + Multi-Frequency Tick Scheduler | Accepted (`CA-001` / `CA-001-R3`) | `CA-001` |
| [`ADR-0005`](ADR-0005-benchmark-schema-and-device-lab-boundary.md) | Versioned Benchmark Schema v1.1.0, Fail-Closed Paired Gates, and Side-by-Side `CA Device Lab` Isolation | Accepted (`CA-001` / `CA-001-R3`) | `CA-001` |
