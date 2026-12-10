# Third-Party Notices and Disclaimers

## 1. Ludeon Studios Inc. — RimWorld Non-Affiliation and EULA Disclaimer

Colony Autonomy is an independent, unofficial, community-created open-source engineering project. It is **not** affiliated with, authorized by, sponsored by, or endorsed by Ludeon Studios Inc., nor by the maintainers of Port17 (`samilry`).

In accordance with the RimWorld End-User Licence Agreement (`https://rimworldgame.com/eula/`, last updated April 7, 2022; verified December 10, 2026):

> Portions of the materials used to create this content/mod are trademarks and/or copyrighted works of Ludeon Studios Inc. All rights reserved by Ludeon. This content/mod is not official and is not endorsed by Ludeon.

- **RimWorld** is a trademark of Ludeon Studios Inc.
- This repository contains **zero** RimWorld executables, managed game assemblies (`Assembly-CSharp.dll`, `Waylith.dll`, `Brutal.*.dll`, `UnityStubs.dll`), decompiled proprietary source code, game assets, textures, audio, or DLC files.
- Running any game-integrated build requires the user's own legally purchased, registered copy of RimWorld (and any applicable official DLCs) supplied locally by the owner.
- Any modification distributed by this project must be distributed strictly free of charge, without commercial exploitation, in-mod advertisements, or donation solicitations, in compliance with the RimWorld EULA.

---

## 2. Upstream Reference and Integration Target — Port17

Colony Autonomy is designed as an independent extension and local integration layer around **Port17** (`samilry/rimworld-android-port`).

- **Project**: Port17 (`https://github.com/samilry/rimworld-android-port`)
- **Pinned Revision (CA-001)**: `26f3d5876eccc6f9ebf00a38dc9ed9f41ce2e3ac` (tag `v2026.11.06`, 2026-11-06)
- **License**: MIT License — `Copyright (c) 2026 samilry`
- **Redistribution Status in CA-001**: **Not vendored / not redistributed** in this repository. Port17 is referenced via `upstream/port17.lock.json` and fetched locally from its authoritative upstream repository during local build and device-lab workflows. If any Port17 source file or patch is ever adapted or vendored in a future milestone, the full `Copyright (c) 2026 samilry` MIT license notice must be preserved inline and recorded here.

---

## 3. Upstream Runtime and Build Dependency Licenses (Local Build Reference Only)

None of the following third-party binaries or sources are bundled in the `colony-autonomy` Git repository during CA-001. When a local developer or future `CA Device Lab` run executes Port17's `host/fetch-deps.sh` and `host/build-all.sh`, the resulting local tester APK incorporates third-party open-source components governed by their respective licenses (documented in upstream `host/licenses/NOTICE.txt`):

| Component | Upstream Pinned Version | License | Distribution Constraint / Note |
| :--- | :--- | :--- | :--- |
| .NET 10 Runtime (`android-arm64`), `System.IO.Hashing`, `System.Runtime.Serialization.Formatters` | `10.0.12` / `10.0.0` | MIT | Copyright (c) .NET Foundation and Contributors |
| Harmony (`0Harmony.dll`), MonoMod, Iced | `3.0` | MIT | Copyright (c) 2017 Andreas Pardeike; 0x0ade; iced contributors |
| Mono.Cecil | `0.11.6` | MIT | Copyright (c) 2008–2015 Jb Evain, Novell, Inc. |
| SteamKit2 (Port17 Workshop downloader) | `3.4.0` | **LGPL-2.1** | Kept unmodified as a separate, replaceable `SteamKit2.dll` in an isolated `AssemblyLoadContext`. Colony Autonomy must **never** statically link or modify `SteamKit2`. |
| protobuf-net / protobuf-net.Core | `3.2.56` | Apache-2.0 | Marc Gravell |
| QRCoder | `1.8.1` | MIT | Raffael Herrmann, Shane Krueger |
| ZstdSharp / Zstandard | `0.8.7` | MIT / BSD | Oleg Stepanischev / Meta Platforms, Inc. |
| Vulkan Memory Allocator (VMA) | `3.3.0` | MIT | Advanced Micro Devices, Inc. |
| Vulkan-Headers | `1.3.296` | Apache-2.0 or MIT | The Khronos Group Inc. |
| Dear ImGui (docking) | `1.92.2` | MIT | Omar Cornut |
| FreeType | `2.13.3` | FreeType License (FTL) | Requires FreeType credit attribution in binary distributions (`Portions of this software are copyright (c) 2024 The FreeType Project`) |
| Slang (with glslang, SPIRV-Tools, SPIRV-Headers, cmark-gfm, mimalloc, miniz, lz4, unordered_dense, fast_float) | `2026.19` (`0fb6b75`) | Apache-2.0 with LLVM Exception (+ BSD/MIT/Apache-2.0 subcomponents) | Shader compiler |
| KTX-Software (`libktx`) | `4.4.0` | Apache-2.0 (BSD for zstd) | The Khronos Group Inc., Binomial LLC |
| Arm ASTC Encoder (`astcenc`) | `5.7.0` | Apache-2.0 | Arm Limited |
| gli / glm | `3542f88` / `1.0.1` | Happy Bunny or MIT | G-Truc Creation |
| miniaudio / stb (`stb_image`, `stb_image_write`, `stb_vorbis`) | `0.11.22` / `013ac3b` | Unlicense or MIT-0 / MIT or Public Domain | David Reid / Sean Barrett |
| Noto Emoji | `3.002` (`b979dba`) | SIL Open Font License 1.1 | Google LLC |
| `android_native_app_glue`, LLVM `libc++` / `libunwind` | NDK `r23b` / `r27c` | Apache-2.0 / Apache-2.0 with LLVM Exception | Android Open Source Project / LLVM Project |

---

## 4. Architectural Research References (No Code Copied)

During CA-001 architectural research (`docs/research/AI_INTEGRATION_AUDIT.md`), the following public repositories were inspected strictly for architectural and RimWorld API feasibility analysis. **Zero code, assets, or prompts were copied from any of these repositories into Colony Autonomy:**

- `mushroomTW/RimAgent` (`d307366fb6dfe37cfc394aa56a4ce2d260796bb3`) — MIT License (source code)
- `zorrobyte/rimagent` (`85cb050dec47691f2a80096fdc8c8a8e2051bb13`) — MIT License (incorporating MIT-licensed derivatives of `paul-freeman/rimworld-freewill` and `ilyvion/colony-manager-redux`)
- `ilyvion/colony-manager-redux` (`a4dc832276c5f03ac79908620db562bd8d346941`) — MIT License (code/documentation) and CC-BY-SA 4.0 (original art/text/imagery — **never** import art/text assets into MIT-only packages)
- `paul-freeman/rimworld-freewill` — MIT License

---

## 5. GitHub Actions Workflow Dependencies

Colony Autonomy's `.github/workflows/ci.yml` references official GitHub Actions pinned by commit SHA (executed remotely by GitHub Actions runners, not redistributed in this repository):

- `actions/checkout` (`v4.2.2`, MIT License)
- `actions/setup-python` (`v5.6.0`, MIT License)
