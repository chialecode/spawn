<div align="center">

<img src="assets/icon.png" width="96" alt="SPAWN">

# SPAWN

### Single-player freedom, online peace of mind.

**Bring Steam, GOG, and standalone single-player games into one quiet hub with branching save backups and offline achievement popups.**<br>
The resident app and achievement overlay never touch game memory; single-player trainers run only inside an on-demand isolated process.<br>
Every library entry, save snapshot, and secret stays on your PC — zero accounts, zero telemetry.

[![License](https://img.shields.io/badge/license-MIT-111111)](LICENSE) [![CI](https://img.shields.io/github/actions/workflow/status/spawn/ci.yml?label=CI&color=111111)](本地工程记录) ![Windows](https://img.shields.io/badge/Windows_10%2F11-0078D4?logo=windows&logoColor=white)

**[Quick Start](#quick-start)** &nbsp;·&nbsp; **[Save Guide (zh-CN)](docs/guides/save-time-machine.md)** &nbsp;·&nbsp; **[Trainer Safety (zh-CN)](docs/guides/trainer-safety.md)** &nbsp;·&nbsp; **[Reference (zh-CN)](docs/reference/cli-and-env.md)** &nbsp;·&nbsp; **[Changelog](CHANGELOG.md)** &nbsp;·&nbsp; **Discussions** &nbsp;·&nbsp; [简体中文](README.md) · **English**

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/hero-library-dark.png">
  <img src="docs/assets/hero-library-light.png" width="900" alt="SPAWN 3-pane game library: left icon rail with anti-cheat shield status, middle list grouped by GOG, Steamrip, Steam, and standalone titles, and right pane showing launch controls, achievement progress, and spoiler-masked hidden achievements">
</picture>

</div>

<br>

## Is SPAWN for you?

Playing kernel-anti-cheat multiplayer titles on the same Windows PC as a large Steam, GOG, and portable single-player collection quickly gets messy: scattered save folders, silent offline achievements, loud trainer music, and constant worry about anti-cheat false positives. SPAWN gathers everything into one calm, local-first game hub:

- **Strict separation between online and single-player**: The resident app and toast overlay stay completely clean and never touch game memory; protected multiplayer launches automatically clear tools first and wait through a cooldown after exit, while single-player utilities run strictly inside an on-demand isolated process.
- **Branching save timelines**: Automatically locates saves across stores and engines so you can branch before major story choices or boss fights, add notes, roll back safely, and sync to your own cloud storage.
- **Offline achievements that actually pop**: Captures unlocks across offline emulators, Steam local records, GOG offline games, and native save rules with spoiler-masked hidden descriptions and click-through native toasts.
- **You own every byte**: No cloud accounts, no playtime or hardware tracking, and cloud sync keys or optional API keys are encrypted locally per Windows user.

If you manage both multi-store single-player games and anti-cheat multiplayer games on Windows and want full local control over saves, achievements, and single-player tools, SPAWN is for you. If you only play a few games on one official storefront or need macOS / Linux support, a native platform launcher is simpler.

Supports Windows 10 (21H1+) and Windows 11 (64-bit) with non-elevated per-user install and portable mode.

## Quick Start

**1 · Clone and launch**. SPAWN is under active development with no prebuilt GitHub Releases yet — run directly from source to try it out:

```powershell
git clone 本地工程记录
cd spawn
dotnet run --project src/Spawn.Host
```

<sub>Requires Windows 10 (21H1+) or Windows 11 (64-bit) and the `.NET 11` SDK (pinned in `global.json`). Source runs keep data isolated in `%LOCALAPPDATA%\spawn-dev` (or point to a custom folder via `SPAWN_DATA_DIR`, or place `.spawn-portable` next to the app for portable mode) and never touch release data in `%LOCALAPPDATA%\spawn`. See the [Reference (zh-CN)](docs/reference/cli-and-env.md) to build a local per-user installer; uninstalling removes only program files and preserves your library and saves by default.</sub>

**2 · Add your games**. Open SPAWN to auto-detect local Steam and GOG libraries, or drag and drop standalone game folders straight into the window.

**3 · Play**. Enable automatic save backups, pick your favorite achievement toast theme, or manage single-player trainers safely for offline titles only.

## Features

### Unified Library & Anti-Cheat Guardrails

Browse and launch Steam, GOG, and portable single-player titles from one clean three-pane desktop app while keeping anti-cheat online games and single-player tools firmly apart.

| | |
| :-- | :-- |
| **Clean resident hosts** | Both the main window and achievement overlay are verified at build time to import zero memory-editing or hook APIs; single-player trainers run only in a short-lived isolated process |
| **Four-tier anti-cheat fence** | Distinguishes pure offline single-player, light online titles, and kernel-anti-cheat multiplayer; sweeps tools before protected launches and waits for anti-cheat services to exit plus a 15-second cooldown |
| **Launch, language & playtime** | Launches Steam titles through Steam by default (with per-game direct launch), switches game languages losslessly, and tracks active, background, and idle playtime separately |
| **Reversible data cleanup** | Finds leftover configs, caches, and emulator files with a full preview before cleanup and one-click recycle-bin undo — never deletes game installs or save backups |

### Save Time Machine

Spin off a timeline before major endings, challenge runs, or mod experiments, then jump back to any point without overwriting newer progress. See the [Save Time Machine & Cloud Sync Guide (zh-CN)](docs/guides/save-time-machine.md) for sync setup.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/save-branch-graph-dark.png">
  <img src="docs/assets/save-branch-graph-light.png" width="900" alt="SPAWN Save Time Machine: color-coded branch graph showing main, hidden-ending, deck-backup, and boss-rush timelines with one-click restore controls">
</picture>

| | |
| :-- | :-- |
| **Visual branching & safe rollback** | Explore save history in a native colored branch graph, branch from any snapshot, pin milestones with notes, and automatically take a safety snapshot before rolling back |
| **Smart detection & deduplication** | Built-in rules separate saves from configs across stores and engines, wait until writes settle, and deduplicate changed chunks so long histories stay compact |
| **Self-hosted cloud sync** | Sync immutable packfiles to your own S3 / R2 bucket, WebDAV server, or local sync folder without ever placing the live local database inside a cloud-drive folder |
| **Full-library backup & restore** | Export your entire library metadata and save archive in one step with an automatic pre-import safety backup — local encrypted secrets are never exported |

### Single-Player Trainer Safety Manager

All trainer features are enabled strictly for pure offline single-player games (or verified offline hybrid sessions) and never appear on protected online titles. See the [Trainer Safety & Anti-Cheat Guide (zh-CN)](docs/guides/trainer-safety.md) for safety boundaries and antivirus exclusions.

| | |
| :-- | :-- |
| **Discovery, import & search** | Cleanly discover popular single-player trainers, download only when you click, drag and drop local files, and search quickly with Chinese pinyin or initials |
| **Muted by default** | Automatically silences loud trainer background music without patching executables or injecting into processes |
| **Hotkeys & path compatibility** | Provides hotkey proxying for tenkeyless keyboards and temporary ASCII path bridges so older trainers work cleanly under Unicode folders |
| **Local Cheat Engine tables** | Validates and hosts your local `.ct` / `.cetrainer` tables and bundled notes, launching your own already-installed local Cheat Engine inside an isolated process — SPAWN never bundles, mirrors, or links to Cheat Engine downloads or installation guides |

### All-Channel Offline Achievements & Zero-Focus Popups

Track achievements across Steam, GOG offline installers, and standalone single-player titles in one place, with smooth fullscreen notifications that never interrupt gameplay.

<img src="docs/assets/overlay-themes.png" width="900" alt="SPAWN standalone zero-focus achievement popup themes: Steam classic and rare gold shimmer, PS5 gold and chained platinum toasts, and Xbox green and purple diamond rare cards">

| | |
| :-- | :-- |
| **Multi-channel capture** | Monitors 16+ offline emulators, Steam local records, GOG local achievements, and native save rules, plus one-click lossless activation with backup and restore for standalone games |
| **Spoiler protection** | Caches Chinese titles and keeps hidden achievement descriptions masked by default, generating subtle grayscale icons locally for locked entries |
| **Three zero-focus themes** | A separate click-through overlay renders Steam Classic, PS5 Platinum, and Xbox Rare cards with matching sounds and never steals focus from your game |

### Also

- **Quiet tray residency**: Supports silent system tray mode and graceful exit during upgrades; dev builds wear an amber `DEV` badge so you never confuse channels.
- **Signed release updates**: Release builds verify update signatures before installing; dev and source builds never check for updates in the background.
- **In progress**: Pre/post-launch display and locale automation (HDR, resolution, system locale), an in-game `Alt+Z` dashboard, non-invasive mod management, and visual automation workflows are planned — see the [Delivery Roadmap (zh-CN)](docs/engineering/delivery-plan.md).

## Documentation

| | |
| :-- | :-- |
| **[Save Time Machine & Cloud Sync Guide (zh-CN)](docs/guides/save-time-machine.md)** | Branching, automatic snapshots, and S3 / WebDAV / local sync setup |
| **[Trainer Safety & Anti-Cheat Guide (zh-CN)](docs/guides/trainer-safety.md)** | Anti-cheat guardrails, silent muting, local Cheat Engine table rules, and Defender notes |
| **[CLI & Environment Reference (zh-CN)](docs/reference/cli-and-env.md)** | Launch flags, environment variables, folder layout, hotkeys, and full-library backup |
| **[Full Docs Index (zh-CN)](docs/README.md)** | User guides, module specs, and [Delivery Roadmap (zh-CN)](docs/engineering/delivery-plan.md) |
| **[Architecture & Developer Guide (zh-CN)](docs/design/system-architecture.md)** | System architecture, [Data Model (zh-CN)](docs/design/data-model.md), and [Contributing](CONTRIBUTING.md) |

## Privacy & Data

Release library records and save backups live locally under `%LOCALAPPDATA%\spawn`, while source runs stay isolated in `%LOCALAPPDATA%\spawn-dev` so neither touches the other. SPAWN has no cloud accounts and never collects or uploads your library, playtime, saves, or hardware identifiers; network connections happen only when you explicitly scrape metadata, sync saves to your own storage, check for updates, or browse trainers. Cloud sync keys and optional Steam Web API keys are encrypted locally per Windows user via built-in Windows data protection and are never logged in plaintext; see [`SECURITY.md`](SECURITY.md) for security boundaries and private vulnerability reporting.

## Community & License

Share questions, feedback, and ideas in **GitHub Discussions**; see [`CONTRIBUTING.md`](CONTRIBUTING.md) to contribute.

Own source code and documentation are licensed under **[MIT](LICENSE)**; third-party notices live in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt).
