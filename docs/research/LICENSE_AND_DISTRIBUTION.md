# Licensing, Security, and Public Distribution Audit (`CA-001`)

- **Audit Date**: `2026-12-10`
- **Verification Status**: `REMOTE_VERIFIED` (direct inspection of Port17 `LICENSE` and `host/licenses/*` at `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac`, live retrieval of `https://rimworldgame.com/eula/` HTTP 200, and license verification of candidate reference repositories).

---

## 1. RimWorld Official EULA and Modification Policy Audit

### 1.1 Source Verification
- **Authoritative URL**: `https://rimworldgame.com/eula/`
- **HTTP Verification**: Live `GET` on `2026-12-10` returned `HTTP 200 OK` (25,222 bytes HTML / 206 paragraphs plaintext).
- **Document Effective Date**: *"Last updated: April 7, 2022"* (verified current authoritative EULA published by **Ludeon Studios Inc.**, governed by the laws of Ontario, Canada).

### 1.2 Binding Legal Requirements Extracted from the EULA

1. **Prohibition on Redistributing Any Part of RimWorld ("ONE KEY RULE")**:
   - Users may not *"Make or distribute (that includes giving away) copies of the Software or any part of the Software, to anyone else"* or *"Rip parts of our game out and distribute them"*.
   - Under **MODS**: *"You're allowed to 'decompile' our game assets and look through our code, art, sound, and other resources for learning purposes, or to use our resources as a basis or reference for a Mod. However, you're not allowed to rip these resources out and pass them around independently."*
   - **Engineering Consequence**: Neither decompiled RimWorld/Waylith source code nor original/modified DLLs (`Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`, `UnityStubs.dll`), XML defs, textures, shaders, or audio may ever enter this Git repository, CI caches, issues, pull requests, or releases.

2. **Mod Definition and Full-Registered-Copy Requirement ("MODS")**:
   - *"By 'Mods', we mean something original that you or someone else created that doesn't contain a substantial part of our Software, including our code, artwork, lore, or other content. Ludeon has final say on what constitutes a Mod and what doesn't."*
   - *"Your Mods must only work with the full, registered copy of the Software, not independently or with any other software. Your Mod may not be distributed together with the base game or any official expansions, as a 'modded version' of the Software."*
   - **Engineering Consequence**: Colony Autonomy must never bundle base-game or DLC content, must never bypass Steam/game ownership checks or DLC checks, and its game-independent planning library (`ColonyAutonomy.Core`) must strictly be an internal architectural module + test target for Colony Autonomy rather than a standalone game clone.

3. **Strict Non-Commercial / Zero-Ad / Zero-In-Mod-Donation Rule**:
   - *"Your Mods must be distributed for free, period. Neither you, nor any other person or party, may sell them to anyone, commercially exploit them in any way, or charge anyone for receiving or using them without getting prior written consent from Ludeon."*
   - *"You may not advertise for donations within your Mods themselves. Your Mods must not contain any ads or other calls to action of any kind. This prohibition includes advertising, marketing, or promotions for charities, political parties or causes, non-profit organizations, or other non-commercial entities."*
   - **Engineering Consequence**: Colony Autonomy UI, logs, documentation, and Observer Mode must contain **zero** advertisements, promotional calls to action, paid API integrations, or in-game donation links.

4. **Mandatory Verbatim Disclaimer and Trademark Rules ("THINGS YOU CREATE USING OUR SOFTWARE")**:
   - Every Derivative Work must display the following exact notice on or reasonably in connection with the work (included verbatim in [`README.md`](../../README.md) and [`THIRD_PARTY_NOTICES.md`](../../THIRD_PARTY_NOTICES.md), and required in future in-game About/Observer UI):
     > Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.
   - Trademark rules for **Ludeon Marks** (`RimWorld`, `Ludeon`):
     - Spell `"RimWorld"` accurately (never `"rim world"`).
     - Do **not** use `"RimWorld"` or `"Ludeon"` or any confusingly similar mark in the project title, domain name, or repository name. (**Verified compliant**: `"Colony Autonomy"` / `colony-autonomy` uses an independent identity.)
     - Clearly present the project as unofficial community-created content, not endorsed by Ludeon Studios.

5. **Irrevocable Derivative Licence to Ludeon & Revocability**:
   - Creating a Derivative Work grants Ludeon an irrevocable, perpetual, royalty-free worldwide licence to use, modify, and distribute the Derivative Work, while Ludeon retains sole discretion to revoke permission to create/distribute Mods if the EULA is breached.

---

## 2. Upstream (`Port17`) and Third-Party License Audit

### 2.1 Port17 License
- **`[SOURCE-VERIFIED]`** `samilry/rimworld-android-port/LICENSE` is the standard **MIT License** (`Copyright (c) 2026 samilry`).
- **Scope Warning**: Port17's MIT license applies **only** to `samilry`'s original porting code (`PortHooks`, `PortMobile`, `PortSetup`, `PortWorkshop`, `host.c`, `glfw_android.c`, `vulkan_interpose.c`, build scripts, documentation). It grants **zero** rights to RimWorld, Waylith, DLCs, or Workshop mods.

### 2.2 Port17 Runtime & Build Dependency Licenses
Audited from `samilry/rimworld-android-port/host/licenses/NOTICE.txt` and 36 accompanying license files:

- **Permissive (MIT / BSD / Apache-2.0 / Unlicense / OFL-1.1 / FTL)**:
  - `.NET 10` runtime & BCL (`10.0.12`, MIT), `Harmony 3.0` + `MonoMod` + `Iced` (MIT), `Mono.Cecil 0.11.6` (MIT), `QRCoder` (MIT), `ZstdSharp` / `zstd` (MIT / BSD), `VMA` (MIT), `Dear ImGui` (MIT), `Vulkan-Headers` (Apache-2.0 / MIT), `protobuf-net` (Apache-2.0), `Slang 2026.19` & LLVM `libc++`/`libunwind` (Apache-2.0 with LLVM Exception), `KTX-Software` (Apache-2.0), `Arm ASTC Encoder` (Apache-2.0), `android_native_app_glue` (Apache-2.0), `gli`/`glm` (Happy Bunny / MIT), `miniaudio` (Unlicense / MIT-0), `stb` (MIT / Public Domain), `Noto Emoji` (SIL OFL 1.1), `FreeType 2.13.3` (FreeType License — requires attribution notice in binary builds).
- **Weak Copyleft (`LGPL-2.1`) — `SteamKit2 3.4.0`**:
  - Used exclusively by Port17's `PortWorkshop.dll` in an isolated `AssemblyLoadContext` as an unmodified, replaceable `SteamKit2.dll` binary.
  - **Colony Autonomy Isolation Rule**: Colony Autonomy has zero need for `SteamKit2` and must **never** link against, modify, or redistribute `SteamKit2`.

### 2.3 Candidate AI Reference Project Licenses
- `mushroomTW/RimAgent`: MIT License (code); `ModelContextProtocol.Core` (Apache-2.0).
- `zorrobyte/rimagent`: MIT License (including MIT-licensed derivatives of `paul-freeman/rimworld-freewill` and `ilyvion/colony-manager-redux`).
- `ilyvion/colony-manager-redux`: **Dual-licensed** — MIT for software/documentation, **CC-BY-SA 4.0** for original art/text/imagery/sounds. (**Rule**: Never copy icons, textures, or prose from Colony Manager Redux into an MIT repository.)

---

## 3. Evaluation of MIT License for Original Colony Autonomy Code

- **Compatibility Verdict**: **Compatible and Recommended (`ADR-0002`)**.
- **Rationale**:
  1. MIT is 100% compatible with Port17 (MIT), Harmony 3.0 (MIT), and .NET 10 BCL (MIT).
  2. MIT satisfies RimWorld EULA's requirement that Mods be distributed free of charge and allows Ludeon's "Derivative Licence" clause without copyleft conflict (unlike GPL-3.0, which conflicts with proprietary linking and EULA sublicensing clauses).
  3. Because Colony Autonomy distributes **source code and clean-room scripts/schemas only** in its public repository (and any future mod package contains only original MIT C# DLLs + XML/localization files + `LICENSE` + `THIRD_PARTY_NOTICES.md`), Apache-2.0 / FTL / LGPL-2.1 binary redistribution obligations inside Port17's own APK remain cleanly separated unless the owner locally builds a combined personal tester APK (which already bundles `host/licenses/*` via Port17's `host/build.sh`).

---

## 4. Explicit Legal Boundaries and Open Licensing Watchpoints

While **no unresolved legal blocker prevents CA-001 public source publication**, the following two boundaries must remain permanently enforced across `CA-002` through `CA-014`:

1. **L-BOUND-01 — No Public Binary APK / Mod-Pack Redistribution Bundling Proprietary or Unaudited Binaries**:
   - Public GitHub releases must contain **only** original Colony Autonomy source/mod assemblies and legally redistributable MIT notices — never `Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`, publicized reference DLLs containing proprietary method bodies, or pre-staged `build/game` directories.
   - Note on C# compilation references (`CA-005`+): If future public CI ever compiles `ColonyAutonomy.Game` against reference stubs, only **clean-room minimal API surface stubs** authored from scratch (or local-only compilation against the owner's `RIMWORLD_DIR`) may be used — **never** commit `Krafs.Publicizer` or `Refasmer` outputs generated from Ludeon's proprietary DLLs into the public Git repository without explicit legal clearance, as stripped metadata assemblies extracted from proprietary binaries sit in a copyright gray zone under the EULA's *"any part of the Software"* clause. (Notice that `ilyvion/colony-manager-redux` gitignores RimWorld core refs and runs local `.deps/generate_refs.sh`; we adopt an even cleaner rule: `ColonyAutonomy.Core` has **zero** game references and builds in public CI, while `ColonyAutonomy.Game` compiles locally against the owner's legally owned `RIMWORLD_DIR`!)
2. **L-BOUND-02 — Unofficial Port Status Under Ludeon EULA**:
   - Under the RimWorld EULA, Ludeon reserves sole discretion over what constitutes a permitted Mod/Derivative Work and may revoke permission at any time. Maintaining zero proprietary file distribution, zero DRM circumvention, mandatory EULA disclaimers, free non-commercial distribution, and respectful trademark usage aligns Colony Autonomy with Port17 and standard RimWorld modding norms.

---

## 5. Pre-Push Verification Controls Implemented in CA-001

1. **`.gitignore`**: Blocks `*.apk`, `*.dll`, `*.so`, `*.exe`, `*.rws`, `Assets.zip`, `*.keystore`, `*.pem`, `.env*`, and raw diagnostic dumps.
2. **[`tools/scan_restricted.py`](../../tools/scan_restricted.py)**: Automated scanner checking tracked files, working tree, and full Git commit history (`--scan-git-history`) for prohibited binary extensions, RimWorld proprietary filenames, decompiler headers (`JetBrains decompiler`, `ILSpy`), private keys, tokens, and personal email leaks.
3. **[`tools/validate_repo.py`](../../tools/validate_repo.py)**: Automated check verifying `LICENSE` (MIT) and verbatim Ludeon EULA disclaimer presence in `README.md` and `THIRD_PARTY_NOTICES.md`.
