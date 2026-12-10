# Security and Clean-Room Compliance Policy

## 1. Scope

Colony Autonomy is an open-source engineering project integrating with locally user-supplied RimWorld 1.7 files and Android devices (via Port17 and the planned `CA Device Lab` tooling). Security covers three critical surfaces:

1. **Repository & CI Clean-Room Hygiene** — Preventing accidental exposure of credentials, signing keys, personal data, or proprietary game files.
2. **On-Device & Local Tooling Safety (`CA Device Lab`)** — Protecting the user's Android device, game saves, and workstation during automated builds and benchmarks.
3. **Runtime Isolation** — Ensuring zero unauthenticated network listeners or unsafe code execution surfaces.

---

## 2. Prohibited Materials, Tracked-Source Policy, and Automated Scanning

1. **Prohibited Proprietary & Secret Materials** (barred from commits, branches, tags, pull requests, issues, releases, and CI artifacts):
   - Android signing keystores (`*.keystore`, `*.jks`, `*.p12`, `*.pfx`) and keystore passwords (`PORT17_KS_PASS`, `CA_KS_PASS`).
   - Private keys (`*.pem`, `*.key`), API tokens, GitHub PATs, and Steam account credentials or session guard files.
   - Proprietary RimWorld assemblies, executables, decompiled source files, DLC content, and `Assets.zip` archives.
   - Unredacted diagnostic dumps (`memdump-*.txt`, tombstones, `Player.log`, Perfetto traces) and personal `.rws` save files.
2. **Tracked-Source UTF-8 Text-Only Policy**:
   - Tracked Git sources allow valid UTF-8 text files only (no compiled build outputs, no `.zip`/`.tar`/`.gz`/`.zst`/`.7z` archives, no SQLite databases, no NUL-containing binary blobs, no symlinks, and no Git submodules). Original compiled Colony Autonomy assemblies generated in future milestones must remain in gitignored build directories (`bin/`, `obj/`, `build/`, `.device-lab/`) rather than tracked source trees.
3. **Automated Gate & Limitations**:
   - Automated enforcement runs via [`tools/scan_restricted.py`](tools/scan_restricted.py) (`--scan-git-history`) locally and on every push/PR in [`.github/workflows/ci.yml`](.github/workflows/ci.yml). Secret values are redacted from scanner output. Note that `scan_restricted.py` is a deterministic policy and regex/magic-header gate, **not** formal proof of the absence of all secrets, obfuscated credentials, or third-party IP.

---

## 3. Local Device and Save Safety Invariants

All future local automation (`CA Device Lab`, specified in [`docs/architecture/DEVICE_LAB_SPECIFICATION.md`](docs/architecture/DEVICE_LAB_SPECIFICATION.md)) must uphold these non-negotiable invariants:

- **No silent save mutation**: Never overwrite or delete the player's personal RimWorld saves; benchmark runs must operate on dedicated benchmark save fixtures or a side-by-side `TEST_PACKAGE` authority (`com.local.waylith.port.test`).
- **Loopback-only instrumentation**: When interacting with Port17's on-device `PortMobile.Agent` (`game/agent.txt`), bind strictly to `127.0.0.1` over `adb forward`, generate an ephemeral cryptographic token (>= 32 hex chars, exceeding Port17's 16-char minimum), and delete `game/agent.txt` immediately upon benchmark teardown.
- **No device security weakening**: Never disable SELinux, modify device-wide security settings, install unrelated packages, or execute root commands.
- **Mandatory redaction**: Separate private local diagnostic archives from public-safe benchmark JSON summaries (`redaction_applied: true`), stripping ADB serials, MAC/IP addresses, local OS usernames, and absolute host paths before upload.

---

## 4. Reporting Security or Licensing Issues

If you discover:

- An accidentally committed secret, personal identifier, or restricted/proprietary artifact, or
- A vulnerability in Colony Autonomy's tooling, workflows, or runtime code (such as command injection, path traversal, or token exposure),

please report it promptly:

1. **GitHub Private Vulnerability Reporting** (preferred when enabled on `This-Is-Not-Flag/colony-autonomy`), or
2. Open a minimal issue titled `[SECURITY] Follow-up requested` **without posting exploit payloads, live secrets, or proprietary content** in public text, so the project owner (`This-Is-Not-Flag`) can coordinate remediation and history cleanup if needed.
