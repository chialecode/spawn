<div align="center">

<img src="assets/icon.png" width="88" alt="SPAWN">

# SPAWN

### Pure-Native .NET 11 Windows Game Hub: Launch Tracking, Save Time Machine & Achievement Overlay under Anti-Cheat Isolation

**Unify Steam, GOG, and portable single-player libraries with pure-native WPF and physical process isolation that respects kernel anti-cheat.**<br>
Built on C# 15 (`.NET 11`) + custom borderless 3-pane WPF + SQLite WAL Schema v6 — zero WebView2, zero Electron, zero telemetry.<br>
Resident hosts enforce zero sensitive Win32 imports via CI `PEReader` IAT gates, while single-player trainers run strictly inside an on-demand isolated `TrainerWorker`.

[![License](https://img.shields.io/badge/license-MIT-111111)](LICENSE) [![CI](https://img.shields.io/github/actions/workflow/status/spawn/ci.yml?label=CI&color=111111)](本地工程记录) [![Stack](https://img.shields.io/badge/.NET_11-Native_WPF-111111)](#architecture) [![SkiaSharp](https://img.shields.io/badge/SkiaSharp-4.158-111111)](#core-capabilities) [![Schema](https://img.shields.io/badge/SQLite_WAL-v6-111111)](#data-security--privacy)<br>
![Windows](https://img.shields.io/badge/Windows_10%2F11_x64-0078D4?logo=windows&logoColor=white)

**[Quick Start](#quick-start)** &nbsp;·&nbsp; **[Save Guide (zh-CN)](docs/guides/save-time-machine.md)** &nbsp;·&nbsp; **[Trainer Safety Guide (zh-CN)](docs/guides/trainer-safety.md)** &nbsp;·&nbsp; **[CLI & Env Reference (zh-CN)](docs/reference/cli-and-env.md)** &nbsp;·&nbsp; **[Docs Index (zh-CN)](docs/README.md)** &nbsp;·&nbsp; **[Changelog](CHANGELOG.md)** &nbsp;·&nbsp; **Discussions** &nbsp;·&nbsp; [简体中文](README.md) · **English**

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/hero-library-dark.png">
  <img src="docs/assets/hero-library-light.png" width="880" alt="SPAWN pure-native 3-pane game library UI: 52px left icon rail with anti-cheat shield status, middle list grouped by GOG, Steamrip, Steam, and standalone titles, and right detail pane showing cover art, Steam launch badge, achievement progress bar, and spoiler-protected hidden achievements">
</picture>

</div>

<br>

## Is SPAWN for you?

If you play kernel-anti-cheat multiplayer titles alongside large GOG, Steamrip, and Steam single-player libraries on the same Windows PC — and are tired of scattered saves, silent offline achievements, loud trainer background music, and anti-cheat false-ban risk — SPAWN is built as a local-first workbench for that exact setup.

- **Clean Resident Hosts & Physical Isolation**: `Spawn.Host.exe` and `Spawn.OverlayHost.exe` pass `PEReader` import-table audits in local builds and CI, forbidding memory read/write, remote thread, or low-level hook APIs; trainers execute strictly inside on-demand `Workers\Trainer\Spawn.TrainerWorker.exe`.
- **Git-Style Save Time Machine & Self-Hosted Cloud Sync**: Combines Ludusavi rules with Gear-Hash FastCDC + BLAKE3 + Zstd chunk deduplication, branching at any snapshot, automatic safety snapshots before rollback, and immutable `32MB SPPK` S3 / WebDAV / local-folder sync.
- **All-Channel Single-Player Achievements & Zero-Focus-Steal Popups**: Monitors 16+ offline emulators, Steam local records, GOG `127.0.0.1:9977` local daemon, and native save rules, rendering click-through Steam / PS5 / Xbox themed toasts from standalone `Spawn.OverlayHost.exe`.
- **Data Sovereignty & Per-User Non-Elevated Install**: Release and dev channels are strictly isolated in `%LOCALAPPDATA%\spawn` and `%LOCALAPPDATA%\spawn-dev` with zero cloud accounts, zero telemetry, and channel-entropy Windows DPAPI secret storage.

SPAWN is aimed at Windows 10/11 players who want full local control over their library, saves, and offline achievements; if you only need the lightweight official Steam client or cross-platform macOS / Linux support, native platform launchers are a better fit.

## Current Status & Scope

> This repository is under active development (`M1`–`M3` closed plus `M4` Save Time Machine and recent enhancements landed on `main`; no public GitHub Releases yet). The table below strictly separates **currently runnable capabilities on `main`** from **planned milestones**:

| Domain (S.P.A.W.N.) | Status | Current Reality |
| :--- | :---: | :--- |
| **S · Spawn (Launcher & Library)** | Implemented | Steam / GOG / Steamrip auto-discovery and import, Steam-delegated launch with per-game direct-launch override, lossless generic game-language switching, zero-kill `JobObject` + `0x1000` breakout tracking, 3-state playtime, multi-source game-data inspection with reversible one-click cleanup, and full-library online backup/restore; **Planned**: `M4` pre/post-launch HDR / resolution / locale / CPU Sets pipeline |
| **P · Progress (Save Time Machine & Trainer Manager)** | Implemented | **Save Time Machine (`M4` track landed)**: Ludusavi rule resolver, FastCDC/BLAKE3/Zstd chunk deduplication, native WPF-drawn Git-style branch graph, and `32MB SPPK` S3/WebDAV/local cloud sync; **Trainer Safety Manager**: clean-room FLiNG discovery and explicit user-triggered download, local drag-and-drop import, pinyin/acronym fuzzy search, `A0+A` zero-injection muting, inverted-ACL `TrainerWorker` pipe, temporary pure-ASCII NTFS Junction bridge for non-ASCII paths, 4-tier anti-cheat fence with 2s kill-switch watchdog, and **Cheat Engine compliant Mode C with local `.ct`/`.cetrainer` hosting** (XXE-hardened XML validation, SHA-256 TOCTOU lock, and collapsible read-only bundled notes); **Planned**: `M6` narrowed native `.CT` memory execution backend |
| **A · Achievement (Tracking & Overlay)** | Implemented | 16+ offline emulators + Steam Local + GOG `127.0.0.1:9977` Comet daemon + native save rules + one-click lossless `gbe_fork` activation + spoiler-masked Chinese schema waterfall + `SkiaSharp 4.158` grayscale synthesis + `Spawn.OverlayHost.exe` zero-focus-steal 3-theme toasts; **Planned**: `M4` `Alt+Z` in-game dashboard and optional elevated `uiAccess` channel |
| **W · Workflow (Concurrency DAG & Blueprints)** | Planned | `M5`–`M6` target: external automation concurrency DAG and visual blueprint VM (`Spawn.WorkflowWorker` / `Spawn.BlueprintWorker` not yet created) |
| **N · Nexus (Non-Invasive Mods & Utilities)** | Planned | `M4` / `M6` target: CAS hardlink mod deployment, NTFS Junction multi-profile switching, and power-user utilities (`Spawn.Modules.Nexus` not yet created) |

## Quick Start

**1 · Prerequisites & Isolated Source Run**

```powershell
git clone 本地工程记录
cd spawn
dotnet run --project src/Spawn.Host                                  # Launches isolated in the spawn-dev channel by default
```

<sub>Prerequisites: Windows 10 (21H1, Build 19043+) or Windows 11 x64, `.NET 11 SDK` (`global.json` baseline `11.0.100` with `latestMajor` roll-forward), and `Python 3.12+` (standard library only). Source runs isolate data in `%LOCALAPPDATA%\spawn-dev` (override with `$env:SPAWN_DATA_DIR`) and never touch release `%LOCALAPPDATA%\spawn`. Run `python -B scripts/package.py --help` to build a per-user NSIS 3.13 installer; uninstall removes only installed binaries and preserves user data by default.</sub>

**2 · Everyday Development & Verification Commands**

```powershell
dotnet test Spawn.sln -c Release --filter "Category!=Installer"      # Run all non-installer unit, IAT architecture, and UI geometry gates
python -B scripts/check_docs.py                                      # Run Gen-2 doc governance, link/anchor, freshness, and hygiene gate
python -B scripts/quick_gate.py                                      # Run low-priority silent local quick quality gate
python -B scripts/capture_docs_shots.py --check                      # Verify synthetic headless UI shots without dirtying the tree
```

<sub>Full CLI flags, `SPAWN_*` environment variables (`--background`, `--quit-for-update`, `SPAWN_DATA_DIR`, `SPAWN_VAULT_DIR`, `SPAWN_TEST_HEADLESS`, etc.), and shortcuts are documented in [CLI, Env & Ops Reference (zh-CN)](docs/reference/cli-and-env.md).</sub>

## Architecture

Current `main` runs a per-user non-elevated (`RequestExecutionLevel user`, `asInvoker`, `uiAccess="false"`) physically isolated 3-process architecture: both resident hosts pass CI `PEReader` static import-table audits, and short-lived `Workers\Trainer\Spawn.TrainerWorker.exe` launches strictly on demand for single-player trainers.

```mermaid
flowchart LR
  Host["Spawn.Host.exe<br/>Medium IL (asInvoker)<br/>Pure Native 3-Pane WPF · PEReader Clean IAT Gate"]
  Overlay["Spawn.OverlayHost.exe<br/>Medium IL (asInvoker, uiAccess=false)<br/>Zero-Focus 3-Theme Toasts · PEReader Clean IAT Gate"]
  Worker["Workers/Trainer/Spawn.TrainerWorker.exe<br/>On-Demand Isolation · KILL_ON_JOB_CLOSE<br/>Inverted ACL Pipe · Temp ASCII Junction"]
  Store[("%LOCALAPPDATA%\\spawn[-dev]<br/>SQLite WAL Schema v6 (9 Save Tables)<br/>SPAWN_Vault CAS · DPAPI secrets")]

  Host <-->|"NamedPipeJsonRpc (Current-User SID ACL)"| Overlay
  Host <-->|"Inverted Cross-IL Pipe (PID/Path/Nonce Mutual Verify)"| Worker
  Host --> Store
  Worker -->|"Restricted Read-Only Sandbox + 15s Anti-Cheat Cooldown"| Store
```

<sub>Current `main` does not install `WPF-UI`, `Nodify`, or `H.NotifyIcon`; the desktop UI and system tray are built with pure custom native WPF (`WindowChrome` + `DwmWindowFrameHelper`) and Win32 `Shell_NotifyIcon`. All active NuGet package versions are centrally pinned in [`Directory.Packages.props`](Directory.Packages.props). The future `%ProgramFiles%` + `ZBID_UIACCESS` elevated overlay channel is an optional planned mode documented in [`SECURITY.md`](SECURITY.md).</sub>

| Anti-Cheat Tier | Typical Scope | Launch & Trainer Safety Boundary |
| :--- | :--- | :--- |
| **`Tier 0`** | Pure offline single-player | Direct launch; full access to Save Time Machine, achievement tracking, and single-player trainers / Cheat Engine Mode C |
| **`Tier 1`** | Light online client / leaderboard titles | Read-only achievement tracking and save backups allowed; trainer download and launch UI physically omitted |
| **`Tier 2`** | Kernel/user-mode anti-cheat multiplayer & hybrid titles | Mandatory pre-launch sweep and Explorer COM PPID detachment; hybrid titles allow controlled offline mode only after real-time zero-anti-cheat verification |
| **`Tier 3`** | Strict kernel-anti-cheat competitive multiplayer | Maximum-alert sweep and driver pre-check; after exit, requires confirmed daemon termination plus a full **15-second cooldown window** before unlocking |

## Core Capabilities

### Library, Launch Tracking & Reversible Game-Data Cleanup

Manages Steam, GOG offline installers, and Steamrip portable titles in an immersive 3-pane native UI (5 primary nav sections: Library / Achievements / Saves / Trainers / Settings; 4 game-detail subtabs: Achievements / Saves / Game Data / Trainers; 8 settings categories).

| | |
| :-- | :-- |
| **Launch & Tracking** | Auto-detects Steam libraries and defaults to launching via Steam (with per-game direct-launch toggle); tracks standalone games via zero-kill `JobObject` IOCP + `0x1000` breakout probing and detaches protected online games via Explorer Shell COM |
| **Language & Playtime** | Built-in lossless generic game-language switcher and quick engine launch flags; records Active / Background / AFK 3-state playtime from foreground focus and input activity |
| **Game-Data Cleanup** | Combines PCGamingWiki, Ludusavi, Unity/Unreal heuristics, Steam local paths, and offline emulator paths into a previewed one-click cleanup with reversible recycle-bin undo — never deletes game installs or save backups |

### Save Time Machine & `32MB SPPK` Self-Hosted Cloud Sync

Built on local SQLite WAL Schema v6 (9 save, branch, CAS, and sync tables) plus the `SPAWN_Vault` content-addressed store — never puts the live SQLite database inside cloud-drive sync folders. See [Save Time Machine & Cloud Sync Guide (zh-CN)](docs/guides/save-time-machine.md).

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/save-branch-graph-dark.png">
    <img src="docs/assets/save-branch-graph-light.png" width="880" alt="SPAWN Save Time Machine UI: four color-coded Bezier branches (main, hidden-ending, deck-backup, boss-rush), cloud sync status badge, and right-hand snapshot details panel">
  </picture>
</p>

| | |
| :-- | :-- |
| **Deduplication & Anti-Tear** | Built-in Ludusavi rules with 16 cross-platform path placeholders separating `[save]` and `[config]`; Gear-Hash FastCDC + BLAKE3 + Zstd chunk deduplication, 2.5s quiet dual-vector stability checks, and automatic safety snapshots before rollback or branch switch |
| **Native Branch Graph & Sync** | Pure-native WPF `DrawingContext` Git-style colored branch graph supporting arbitrary node branching, pinning, and notes; syncs immutable `32MB SPPK` packfiles and 64-generation `ParentSnapshotId` ancestry chains to S3/R2, WebDAV, or local folders |

### Single-Player Trainer Safety Manager & Cheat Engine Compliant Mode C

All trainer features are hard-gated by the 4-tier anti-cheat fence and enabled only for `Tier 0` offline games or real-time verified hybrid titles (`VerifiedOfflineBypass`); protected multiplayer launches trigger pre-launch sweeps, a 15s post-exit cooldown, and a 2s runtime watchdog. See [Trainer Safety Guide (zh-CN)](docs/guides/trainer-safety.md).

| | |
| :-- | :-- |
| **Discovery, Muting & Proxy** | Clean-room FLiNG discovery, explicit user-triggered downloads, local drag-and-drop import, and pinyin/acronym fuzzy search; `A0+A` (pre-written INI + 27-byte silent SMF + dedicated MTA `NAudio.Wasapi`) zero-injection muting by default, plus isolated `TrainerWorker` tenkeyless hotkey proxying and temporary pure-ASCII NTFS Junction bridging for non-ASCII paths |
| **Cheat Engine Mode C** | Imports local `.ct` / `.cetrainer` tables and archives (enforcing DTD/XXE-blocked XML validation, `SHA-256` TOCTOU locking, and collapsible read-only bundled notes) and launches the user's already-installed local Cheat Engine inside a `TrainerWorker` job object; SPAWN never bundles, mirrors, distributes, or links to external Cheat Engine downloads or installation tutorials — inspect auto-detection or pick your local executable path under Settings → Trainers |

### All-Channel Single-Player Achievements & 3-Theme Zero-Focus Overlay

Delivers unified achievement tracking, spoiler protection for hidden descriptions, and standalone-process real-time toast notifications across offline and licensed libraries:

<p align="center">
  <img src="docs/assets/overlay-themes.png" width="880" alt="SPAWN standalone zero-focus-steal achievement overlay 3-theme preview: Steam classic and rare gold shimmer, PS5 gold and chained platinum toasts, and Xbox green plus purple diamond rare cards">
</p>

| | |
| :-- | :-- |
| **Four Parallel Capture Channels** | Supports 16+ offline Steam emulators, Steam local Binary VDF, GOG `127.0.0.1:9977` Comet local daemon, and declarative native save rules, plus one-click lossless `gbe_fork` activation with `SHA-256` backup/restore |
| **Spoiler Protection & Grayscale** | Keyless waterfall and optional Steam Web API Key cache Chinese titles and hidden descriptions (masked by default), while `SkiaSharp 4.158` synthesizes Rec.709 locked grayscale icons offline |
| **3-Theme Zero-Focus Overlay** | Standalone `Spawn.OverlayHost.exe` renders click-through `WS_EX_TOPMOST \| WS_EX_TRANSPARENT \| WS_EX_NOACTIVATE \| WS_EX_TOOLWINDOW` toasts in Steam Classic (default), PS5 Platinum Chain, and Xbox Rare Diamond themes with shared-mode `NAudio.Wasapi` audio |

<details>
<summary><b>Expand: Current Repository Layout & Active Solution Structure</b></summary>
<br>

```text
spawn/
├── Spawn.sln / global.json / Directory.Build.props / Directory.Packages.props
├── assets/                          # Dual-channel icon sources and raster outputs (icon / icon-dev)
├── installer/spawn.nsi              # Pinned NSIS 3.13 per-user non-UAC installer (zlib, exit-code 7/8 guards)
├── release-keys/                    # In-app update ECDSA P-256 public key (byte-parity gated with code constant)
├── src/
│   ├── Spawn.Contracts/             # Zero-business cross-module DTOs, enums, and IPC contracts
│   ├── Spawn.Core/                  # SQLite WAL Schema v6, DPAPI, AntiCheatGuard, 0x1000 probe, NamedPipeJsonRpc
│   ├── Spawn.Modules.Launcher/      # Scraping, Steam launch, language switch, game-data cleanup, dual-engine tracking
│   ├── Spawn.Modules.Achievement/   # 16+ emulators, GOG Comet 9977, native save rules, gbe_fork activator, schemas
│   ├── Spawn.Modules.Progress/      # Save Time Machine, SPPK sync, FLiNG, CE Mode C, and A0+A muting
│   ├── Spawn.Host/                  # Clean 3-pane custom WPF host (PEReader IAT static gate protected)
│   ├── Spawn.OverlayHost/           # Standalone zero-focus 3-theme overlay host (asInvoker, uiAccess=false)
│   └── Spawn.TrainerWorker/         # Isolated trainer host process (published under Workers\Trainer\)
├── tests/                           # Architecture IAT gates, headless UI geometry/shot gates, Core/Progress/Worker tests
├── docs/                            # User guides, CLI reference, architecture, module specs, curated shots, Gen-2 governance
└── scripts/                         # check_docs / capture_docs_shots / quick_gate / package / release / test_*
```

</details>

### Also Included

- **Full-Library Online Backup & Restore**: Exports all user data and save assets via SQLite Online Backup API and allowlists, automatically takes a pre-import safety backup, and strictly strips/preserves local `secrets/*.sec` credentials.
- **Dual-Channel Native Icons & System Tray**: Supports `--background` silent Win32 tray residency and `--quit-for-update` graceful upgrade handoff; dev builds display an amber `DEV` badge icon.
- **Signed In-App Updates & Offline Gates**: Release builds verify updates with .NET BCL ECDSA P-256 (dev never self-checks updates); local `quick_gate.py` activates an offline network tripwire so all tests run 100% offline and silently.

## Documentation

| | |
| :-- | :-- |
| **[Save Time Machine & Cloud Sync Guide (zh-CN)](docs/guides/save-time-machine.md)** | Ludusavi rules, FastCDC deduplication, Git-style branch tree, and `32MB SPPK` S3/WebDAV/local setup |
| **[Trainer Safety & Anti-Cheat Guide (zh-CN)](docs/guides/trainer-safety.md)** | 4-tier anti-cheat cooldown, FLiNG clean-room & `A0+A` muting, CE Mode C compliance boundary, NTFS Junction, and Defender notes |
| **[CLI, Env & Ops Reference (zh-CN)](docs/reference/cli-and-env.md)** | Startup flags, `SPAWN_*` env vars, dual-channel layout, hotkeys, full-library backup, and script entrypoints |
| **[Global Docs Index (zh-CN)](docs/README.md)** | Two-tier index separating user/ops guides from architecture/dev specs and archived historical research |
| **[System Architecture & Data Contracts (zh-CN)](docs/design/system-architecture.md)** | Process isolation topology, anti-cheat interlock matrix, and [Data Model & Storage Contract (zh-CN)](docs/design/data-model.md) |
| **[Module Specifications & Delivery Roadmap (zh-CN)](docs/modules/README.md)** | Five domain specs, [M1–M6 Delivery Plan (zh-CN)](docs/engineering/delivery-plan.md), and [Technology Selection (zh-CN)](docs/engineering/technology-selection.md) |
| **[Developer & Agent Entry (zh-CN)](AGENTS.md)** | Engineering safety guardrails, contributing workflow ([`CONTRIBUTING.md`](CONTRIBUTING.md)), and review rubric ([`REVIEW.md`](REVIEW.md)) |

## Data, Security & Privacy

- **Dual-Channel Local Storage & Zero Telemetry**: Release data lives in `%LOCALAPPDATA%\spawn` while dev and source runs isolate in `%LOCALAPPDATA%\spawn-dev`; SPAWN never collects or uploads libraries, playtime, saves, or hardware fingerprints, and all outbound requests connect directly to user-configured endpoints only on explicit user action.
- **Local Encrypted Secrets & Permission Boundaries**: S3 / WebDAV secrets and Steam Web API Keys are encrypted per-user with channel-bound Windows DPAPI entropy into `secrets/*.sec` and never logged in plaintext; cross-process named pipes enforce current-user SID ACLs and explicitly deny `NETWORK` SID. See [`SECURITY.md`](SECURITY.md) for security boundaries and private vulnerability reporting.

## Contributing & License

- Share questions, feedback, and ideas in **GitHub Discussions**; collaborators follow [`CONTRIBUTING.md`](CONTRIBUTING.md) (small PRs, DCO `Signed-off-by`, local `quick_gate.py`) and [`REVIEW.md`](REVIEW.md).
- A read-only `Release Build Check` runs every Monday on `main` (Option A gating: idle weeks run only lightweight Linux NuGet vulnerability audits and doc gates, while active weeks or manual dispatches run full Windows builds, signing rehearsals, and 7-day artifact retention — never creates public GitHub Releases automatically).
- Own source code and documentation are licensed under **[MIT](LICENSE)**; third-party dependency licenses and attributions live in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt).
