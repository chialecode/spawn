# Changelog

本文件以人类可读方式汇总 SPAWN 已合入 `main` 的主要能力与工程变更（当前仍处于 `0.1.x` 预发布开发阶段，尚无公开 GitHub Release）。

## Unreleased

### 基础设施与安全合规门禁
- 升级 `scripts/check_docs.py` 为零硬编码动态同级 `.git` 仓库发现（支持在 linked `git worktree` 中经 `git rev-parse --git-common-dir` 解析主工作区同级仓），并补齐 `scripts/test_check_docs.py` 与 `scripts/test_workflows.py` 自动化门禁测试。
- 更新 `.github/workflows/ci.yml` 将 `docs/assets/*.{png,svg}` 纳入 docs-only 快速路径，保持 DCO `Signed-off-by` 与 `check_docs.py` 强制执行。
- 升级工具链至 `.NET 11`（`net11.0` / `net11.0-windows`，C# 15，`global.json` `11.0.100` + `latestMajor`），依赖由 `Directory.Packages.props` 集中管理（含 `SkiaSharp 4.158.0`、`SharpCompress 0.50.12`），每周工作流收敛为只读 Option A `Release Build Check`（`旧记录 77`、`旧记录 109`、`旧记录 112`、`旧记录 114`）。
- 统一按用户免 UAC 的 NSIS `3.13` 双通道安装包（`spawn` / `spawn-dev`，zlib 压缩）与基于 .NET BCL ECDSA P-256 的正式版应用内签名更新链路（`D-31`、`D-35`）。

### 启动器、游戏库与数据管理（Spawn）
- 支持 Steam、GOG 离线包与 Steamrip 免安装游戏库自动识别、导入与离线封面补全；Steam 本地库游戏默认经 Steam 启动并支持单游戏切回直启（`旧记录 76`、`旧记录 125`、`旧记录 130`、`旧记录 132`）。
- 新增通用游戏语言无损切换、引擎快捷启动参数与整库用户数据在线备份/安全导入恢复（`旧记录 103`、`旧记录 108`）。
- 补全游戏数据多源探查（PCGamingWiki、Ludusavi、Unity/Unreal、Steam 本地与离线模拟器）并提供带预览确认与可逆回收站的「一键清理全部」（`旧记录 129`）。

### 存档时间机器与单机修改器安全管家（Progress）
- 合入 `M4` 存档时间机器与云同步轨道（`旧记录 50`，SQLite WAL Schema v6，9 张存档/CAS/同步表）：内置 Ludusavi 规则解析、Gear-Hash FastCDC + BLAKE3 + Zstd 块级去重、原生 WPF 自绘 Git 式彩色分支树以及 `32MB SPPK` S3 / WebDAV / 本地目录自建云同步。
- 交付 `M3` 单机外部修改器安全管家（`旧记录 7`）：洁净室 FLiNG 发现与显式下载、本地拖放导入、拼音/缩写模糊搜索（`旧记录 123`）、`A0+A` 零注入静音、独立 `Workers\Trainer\Spawn.TrainerWorker.exe` 倒置 ACL 管道与 `KILL_ON_JOB_CLOSE` 作业隔离、四层反作弊围栏与 2 秒急停看门狗、启动前轻量存档快照及 Defender 单目录排除助手。
- 新增非 ASCII 修改器路径临时纯 ASCII NTFS Junction 兜底（`旧记录 121`）与 Cheat Engine 合规模式 C 及本地 `.ct` / `.cetrainer` 安全托管（`旧记录 122`，含 XXE 校验、SHA-256 TOCTOU 锁定与折叠只读随包说明，零内置/零外部下载引导）。

### 全渠道单机成就与浮层（Achievement）
- 交付 `M2` 全渠道成就捕获与 `Spawn.OverlayHost.exe` 零夺焦三主题跳杯弹窗（`旧记录 2`）：覆盖 16+ 离线模拟器、Steam 本地记录、GOG `127.0.0.1:9977` Comet 守护、原生存档规则与一键无损 `gbe_fork` 激活；默认对齐 Steam Windows 桌面原版视觉与原版音效响度（`D-24`、`D-38`，Schema v6）。
