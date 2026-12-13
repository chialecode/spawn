<div align="center">

<img src="assets/icon.png" width="88" alt="SPAWN">

# SPAWN

### 纯原生 .NET 11 Windows 游戏中枢：反作弊隔离下的启动、存档时间机器与成就浮层

**自动纳管 Steam、GOG 与免安装单机库，用原生 WPF 与物理隔离进程兼顾强反作弊网游与折腾单机。**<br>
基于 C# 15（`.NET 11`）+ 自定义无边框三栏 WPF + SQLite WAL Schema v6，零 WebView2、零 Electron、零遥测。<br>
常驻主进程通过 `PEReader` IAT 静态门禁保证零敏感 Win32 API 导入，高敏修改器仅在按需隔离的 `TrainerWorker` 内运行。

[![License](https://img.shields.io/badge/license-MIT-111111)](LICENSE) [![CI](https://img.shields.io/github/actions/workflow/status/spawn/ci.yml?label=CI&color=111111)](本地工程记录) [![Stack](https://img.shields.io/badge/.NET_11-Native_WPF-111111)](#整体架构) [![SkiaSharp](https://img.shields.io/badge/SkiaSharp-4.158-111111)](#核心功能) [![Schema](https://img.shields.io/badge/SQLite_WAL-v6-111111)](#数据安全与隐私)<br>
![Windows](https://img.shields.io/badge/Windows_10%2F11_x64-0078D4?logo=windows&logoColor=white)

**[快速开始](#快速开始)** &nbsp;·&nbsp; **[存档指南](docs/guides/save-time-machine.md)** &nbsp;·&nbsp; **[修改器安全指南](docs/guides/trainer-safety.md)** &nbsp;·&nbsp; **[命令与环境参考](docs/reference/cli-and-env.md)** &nbsp;·&nbsp; **[文档索引](docs/README.md)** &nbsp;·&nbsp; **[变更日志](CHANGELOG.md)** &nbsp;·&nbsp; **讨论区** &nbsp;·&nbsp; **简体中文** · [English](README.en.md)

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/hero-library-dark.png">
  <img src="docs/assets/hero-library-light.png" width="880" alt="SPAWN 纯原生三栏游戏库界面：左侧 52px 图标轨含反作弊盾牌状态，中栏按 GOG、Steamrip、Steam 与独立单机分组，右侧展示选中游戏的封面、Steam 启动徽标、成就进度条与隐藏成就防剧透列表">
</picture>

</div>

<br>

## 是否适合你？

如果你在同一台 Windows 电脑上同时玩带内核反作弊的网游和大量 GOG、Steamrip 或 Steam 单机，经常被散落各处的存档、不跳杯的离线成就、吵人的修改器背景音乐以及反作弊误封风险困扰，SPAWN 就是为这个场景做的本地工作台。

- **纯净宿主与物理隔离**：`Spawn.Host.exe` 与 `Spawn.OverlayHost.exe` 在构建与 CI 中强制过 `PEReader` 导入表静态审计，严禁出现内存读写、远程线程或低级钩子 API；修改器严格隔离在 `Workers\Trainer\Spawn.TrainerWorker.exe` 内按需启停。
- **Git 式存档时间机器与自建云同步**：基于 Ludusavi 规则与 Gear-Hash FastCDC + BLAKE3 + Zstd 块级去重，支持任意历史节点分叉、回滚前自动保护快照与 `32MB SPPK` S3 / WebDAV / 本地目录同步。
- **全渠道单机成就与零夺焦弹窗**：统一接管 16+ 离线模拟器、Steam 本地记录、GOG `127.0.0.1:9977` 本地守护与原生存档规则，并用独立 `Spawn.OverlayHost.exe` 以穿透置顶样式弹出 Steam 原版 / PS5 / Xbox 三主题通知。
- **数据主权与每用户无提权安装**：正式版与开发版严格隔离于 `%LOCALAPPDATA%\spawn` 与 `%LOCALAPPDATA%\spawn-dev`，零云端账号、零遥测，凭据使用 Windows DPAPI 绑定通道熵加密存储。

SPAWN 面向愿意在 Windows 10/11 上本地掌控游戏库、存档和离线成就的玩家；如果你只需要轻量的 Steam 官方启动器，或需要 macOS / Linux 跨平台支持，系统自带客户端或其他跨平台启动器更合适。

## 当前进度与能力边界

> 本仓库处于积极开发期（当前 `main` 已完成 `M1`–`M3` 闭环并落地 `M4` 存档时间机器及多项增强，尚无公开 GitHub Release）。下表严格区分 **当前 `main` 已可运行的能力** 与 **规划中能力**：

| 能力域（S.P.A.W.N.） | 状态 | 当前说明 |
| :--- | :---: | :--- |
| **S · Spawn（启动与游戏库）** | 已实现 | Steam / GOG / Steamrip 自动识别与导入、Steam 库经 Steam 启动与单游戏切回直启、通用游戏语言无损切换、无强杀 `JobObject` + `0x1000` 破壳追踪、三态时长、多源游戏数据探查与可逆「一键清理全部」、整库用户数据在线备份与恢复；**规划中**：`M4` 启动前后 HDR / 分辨率 / 转区 / CPU Sets 自愈管线 |
| **P · Progress（存档时间机器与修改器管家）** | 已实现 | **存档时间机器（`M4` 轨道已合入）**：Ludusavi 规则解析、FastCDC/BLAKE3/Zstd 块去重、原生 WPF 自绘 Git 式分支树与 `32MB SPPK` S3/WebDAV/本地云同步；**修改器安全管家**：洁净室 FLiNG 发现与显式下载、本地拖放导入、拼音/缩写模糊搜索、`A0+A` 零注入静音、隔离 `TrainerWorker` 倒置 ACL 管道、非 ASCII 路径临时纯 ASCII NTFS Junction 兜底、四层反作弊围栏与 2 秒急停看门狗、**Cheat Engine 合规模式 C 与本地 `.ct`/`.cetrainer` 安全托管**（XML XXE 校验、SHA-256 TOCTOU 锁定与折叠只读「随包说明」）；**规划中**：`M6` 自研收窄原生 `.CT` 内存执行后端 |
| **A · Achievement（成就与浮层）** | 已实现 | 16+ 离线模拟器 + Steam Local + GOG `127.0.0.1:9977` Comet 守护 + 原生存档规则 + 一键无损 `gbe_fork` 激活 + 中文剧透保护 Schema + `SkiaSharp 4.158` 灰阶合成 + `Spawn.OverlayHost.exe` 零夺焦三主题跳杯弹窗；**规划中**：`M4` `Alt+Z` 游戏内大面板与可选高权限 `uiAccess` 通道 |
| **W · Workflow（并发编排与蓝图）** | 规划中 | `M5`–`M6` 目标：外部二次元自动化并发 DAG 与可视化蓝图虚拟机（`Spawn.WorkflowWorker` / `Spawn.BlueprintWorker` 尚未建项） |
| **N · Nexus（非侵入 Mod 与工具箱）** | 规划中 | `M4` / `M6` 目标：CAS 硬链接 Mod 部署、NTFS Junction 多维 Profile 切换与 6 大极客工具（`Spawn.Modules.Nexus` 尚未建项） |

## 快速开始

**1 · 环境准备与源码运行**

```powershell
git clone 本地工程记录
cd spawn
dotnet run --project src/Spawn.Host                                  # 默认使用 spawn-dev 隔离通道启动
```

<sub>前置条件：Windows 10 (21H1, Build 19043+) 或 Windows 11 x64、`.NET 11 SDK`（`global.json` 基线 `11.0.100`，`latestMajor` 向前滚动）、`Python 3.12+`（仅标准库）。源码运行默认隔离于 `%LOCALAPPDATA%\spawn-dev`（可用 `$env:SPAWN_DATA_DIR` 重定向），绝不触碰正式版 `%LOCALAPPDATA%\spawn`。如需构建本地每用户 NSIS 3.13 安装包，运行 `python -B scripts/package.py --help` 查看打包选项；卸载仅删除本版本安装文件，用户数据目录默认保留。</sub>

**2 · 常用开发与验证命令**

```powershell
dotnet test Spawn.sln -c Release --filter "Category!=Installer"      # 运行全部非安装器单测、架构 IAT 与 UI 几何门禁
python -B scripts/check_docs.py                                      # 运行 Gen-2 文档治理、链接锚点、新鲜度与公开卫生门禁
python -B scripts/quick_gate.py                                      # 运行低优先级静默本地快速质量门禁
python -B scripts/capture_docs_shots.py --check                      # 离线合成验图（不写工作树；去 --check 刷新 docs/assets）
```

<sub>常用参数与 `SPAWN_*` 环境变量全表（`--background`、`--quit-for-update`、`SPAWN_DATA_DIR`、`SPAWN_VAULT_DIR`、`SPAWN_TEST_HEADLESS` 等）及快捷键说明见 [命令、环境变量与运维参考](docs/reference/cli-and-env.md)。</sub>

## 整体架构

SPAWN 当前主线采用每用户免提权（`RequestExecutionLevel user`、`asInvoker`、`uiAccess="false"`）物理隔离三进程架构：常驻主宿主与成就浮层均通过 CI `PEReader` 静态导入表审计，仅在启动单机修改器时按需拉起短生命周期的 `Workers\Trainer\Spawn.TrainerWorker.exe`。

```mermaid
flowchart LR
  Host["Spawn.Host.exe<br/>Medium IL (asInvoker)<br/>原生自定义 WPF 三栏 · PEReader 零敏门禁"]
  Overlay["Spawn.OverlayHost.exe<br/>Medium IL (asInvoker, uiAccess=false)<br/>零夺焦顶置三主题弹窗 · PEReader 零敏门禁"]
  Worker["Workers/Trainer/Spawn.TrainerWorker.exe<br/>按需隔离 · KILL_ON_JOB_CLOSE<br/>倒置 ACL 管道 · 临时纯 ASCII Junction"]
  Store[("%LOCALAPPDATA%\\spawn[-dev]<br/>SQLite WAL Schema v6 (9 存档表)<br/>SPAWN_Vault CAS · DPAPI secrets")]

  Host <-->|"NamedPipeJsonRpc (当前用户 SID ACL)"| Overlay
  Host <-->|"倒置跨 IL 管道 (PID/路径/Nonce 互认)"| Worker
  Host --> Store
  Worker -->|"只读受限沙箱 + 15s 反作弊冷却锁"| Store
```

<sub>当前主线未安装 `WPF-UI`、`Nodify` 或 `H.NotifyIcon`，桌面界面与系统托盘由纯原生自定义 WPF（`WindowChrome` + `DwmWindowFrameHelper`）与 Win32 `Shell_NotifyIcon` 实现；实际引用的全部 NuGet 包版本统一以 [`Directory.Packages.props`](Directory.Packages.props) 为准。面向远期高权限场景的 `%ProgramFiles%` + `ZBID_UIACCESS` 覆盖层通道属规划中可选模式，详见 [`SECURITY.md`](SECURITY.md)。</sub>

| 反作弊等级 | 典型范围 | 启动与修改器安全边界 |
| :--- | :--- | :--- |
| **`Tier 0`** | 纯离线单机游戏 | 正常直接启动；完整开放存档时间机器、成就监听与单机修改器 / Cheat Engine 模式 C |
| **`Tier 1`** | 弱联网客户端 / 排行榜游戏 | 开放只读成就监听与存档备份；物理不渲染修改器下载与启动控件 |
| **`Tier 2`** | 轻内核/用户态反作弊网游与混合单机 | 启动前强制清场并经 Explorer COM 切断父子进程血缘；仅混合单机在实时零反作弊硬验票下允许受控离线模式 |
| **`Tier 3`** | 强内核反作弊竞技网游 | 最高戒备清场与驱动预检，退出后强制确认守护进程消亡并走完 **15 秒余温冷却窗** 才解除互锁 |

## 核心功能

### 游戏库、启动追踪与可逆游戏数据清理

面向 Steam、GOG 离线包与 Steamrip 免安装游戏提供统一纳管与三栏沉浸式浏览（5 主导航：`游戏库` / `成就` / `存档` / `修改器` / `设置`；游戏详情 4 子页签：`成就` / `存档` / `游戏数据` / `修改器`；8 项设置分类）。

| | |
| :-- | :-- |
| **启动与追踪** | 支持 Steam 库自动识别并默认经 Steam 启动（支持单游戏切回直启）；常规单机采用无强杀标志 `JobObject` IOCP + `0x1000` 破壳追踪，受保护网游经 Explorer Shell COM 切断父子进程血缘 |
| **语言与时长** | 内置通用游戏语言无损切换与引擎快捷启动参数；结合前台焦点与活跃状态记录 Active / Background / AFK 三态游玩时长 |
| **游戏数据清理** | 融合 PCGamingWiki、Ludusavi、Unity/Unreal 引擎推断、Steam 本地与离线模拟器路径，提供确认预览的「一键清理全部」与可逆回收站「撤销上次清理」，绝不删游戏本体与存档备份 |

### 存档时间机器与 `32MB SPPK` 自建云同步

基于本地 SQLite WAL Schema v6（含 9 张存档、分支、CAS 与云同步表）和 `SPAWN_Vault` 内容寻址仓库管理多分支存档，绝不将 SQLite 数据库本体放入网盘同步目录。详细配置与分叉冲突解决见 [存档时间机器与自建云同步指南](docs/guides/save-time-machine.md)。

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/save-branch-graph-dark.png">
    <img src="docs/assets/save-branch-graph-light.png" width="880" alt="SPAWN 存档时间机器界面：四条彩色贝塞尔曲线分支（main、hidden-ending、deck-backup、boss-rush）、云同步状态徽标与右侧快照详情操作区">
  </picture>
</p>

| | |
| :-- | :-- |
| **去重与防撕裂** | 内置 Ludusavi 规则与 16 种跨平台路径占位符展开，分离 `[save]` 与 `[config]`；采用 Gear-Hash FastCDC + BLAKE3 + Zstd 块级去重、2.5 秒静默双向量校验，回滚与切分支前自动创建保护点 |
| **原生分支树与云同步** | 纯原生 WPF `DrawingContext` 自绘 Git 式彩色分支图，支持任意节点分叉、钉住与备注；通过不可变 `32MB SPPK` Packfile 与 64 代 `ParentSnapshotId` 血缘链对接 S3/R2、WebDAV 与本地目录 |

### 单机修改器安全管家与 Cheat Engine 合规模式 C

所有修改器能力均受四层反作弊围栏硬控，仅对 `Tier 0` 纯离线单机或经实时零反作弊硬验票的混合单机（`VerifiedOfflineBypass`）开放；启动受保护网游前强制清场并执行 15 秒反作弊退出冷却，运行期附带 2 秒急停看门狗。完整安全模型与 Defender 排除指引见 [修改器安全管家指南](docs/guides/trainer-safety.md)。

| | |
| :-- | :-- |
| **发现、静音与代理** | 支持洁净室 FLiNG 发现、用户显式触发下载、本地拖放导入与拼音/缩写模糊搜索；采用 `A0+A`（预写 INI + 27 字节静音 SMF + 专用 MTA `NAudio.Wasapi`）零注入零改 EXE 默认完全静音，并在隔离 `TrainerWorker` 内提供无小键盘热键代理与非 ASCII 路径临时纯 ASCII NTFS Junction 兜底 |
| **Cheat Engine 模式 C** | 支持直接导入本地 `.ct` / `.cetrainer` 表格及压缩包（执行禁止 DTD/XXE 校验、`SHA-256` TOCTOU 锁定与折叠只读「随包说明」预览），通过 `TrainerWorker` 作业对象以模式 C 唤起用户本机已安装的 Cheat Engine；SPAWN 不随包分发、不内置、不镜像且不提供任何外部下载链接或安装引导，可在「设置 → 修改器」查看检测结果或手动指定本机路径 |

### 全渠道单机成就与三主题零夺焦浮层

围绕单机离线与正版混合馆藏提供统一成就追踪、隐藏成就防剧透保护以及独立进程实时跳杯弹窗：

<p align="center">
  <img src="docs/assets/overlay-themes.png" width="880" alt="SPAWN 独立零夺焦成就弹窗三主题预览：Steam 原版与稀有金光、PS5 金杯与白金连发、Xbox 标准绿与紫钻稀有卡片">
</p>

| | |
| :-- | :-- |
| **四类并联捕获通道** | 支持 16+ 离线 Steam 模拟器、Steam 本地 Binary VDF、GOG `127.0.0.1:9977` Comet 本地守护与原生存档声明式规则，并为无成就桩单机提供带 `SHA-256` 备份还原的一键无损 `gbe_fork` 激活 |
| **中文剧透保护与灰阶图** | 免 Key 瀑布流及可选 Steam Web API Key 缓存中文成就标题与隐藏描述（默认遮罩防剧透），并通过 `SkiaSharp 4.158` 离线生成 Rec.709 未解锁灰阶图标 |
| **三主题零夺焦浮层** | 独立 `Spawn.OverlayHost.exe` 以 `WS_EX_TOPMOST \| WS_EX_TRANSPARENT \| WS_EX_NOACTIVATE \| WS_EX_TOOLWINDOW` 穿透置顶渲染 Steam 原版（默认）、PS5 白金连发与 Xbox 紫钻三套主题，配合 `NAudio.Wasapi` 共享模式原版电平音效 |

<details>
<summary><b>展开查看：当前仓库目录与已建项工程结构</b></summary>
<br>

```text
spawn/
├── Spawn.sln / global.json / Directory.Build.props / Directory.Packages.props
├── assets/                          # 双通道图标正本与栅格产物（icon / icon-dev）
├── installer/spawn.nsi              # NSIS 3.13 每用户无 UAC 安装脚本（zlib 压缩，退出码 7/8 保护）
├── release-keys/                    # 应用内更新 ECDSA P-256 公钥（与编译常量字节一致性门禁校验）
├── src/
│   ├── Spawn.Contracts/             # 零业务跨模块 DTO、枚举与 IPC 契约
│   ├── Spawn.Core/                  # SQLite WAL Schema v6、DPAPI、反作弊守卫、0x1000 探测、NamedPipeJsonRpc
│   ├── Spawn.Modules.Launcher/      # 游戏库刮削、Steam 启动、语言切换、游戏数据管理与双引擎追踪
│   ├── Spawn.Modules.Achievement/   # 16+ 模拟器、GOG Comet 9977、原生存档规则、gbe_fork 激活与 Schema
│   ├── Spawn.Modules.Progress/      # 存档时间机器、SPPK 云同步、FLiNG、CE 模式 C 与 A0+A 静音
│   ├── Spawn.Host/                  # 纯净三栏自定义 WPF 主宿主（PEReader IAT 静态门禁保护）
│   ├── Spawn.OverlayHost/           # 独立零夺焦三主题成就弹窗宿主（asInvoker, uiAccess=false）
│   └── Spawn.TrainerWorker/         # 独立隔离修改器托管进程（发布于 Workers\Trainer\）
├── tests/                           # 架构 IAT 门禁、无头 UI 几何截图门禁、核心与 Progress/Worker 单测
├── docs/                            # 用户指南、命令参考、架构设计、模块规格、精选截图与自动化治理
└── scripts/                         # check_docs / capture_docs_shots / quick_gate / package / release / test_*
```

</details>

### 其他特性

- **整库用户数据在线备份与恢复**：通过 SQLite Online Backup API 与白名单导出全库用户数据与存档资产，导入前自动预备份且严格剥离与保留本机 `secrets/*.sec` 凭据。
- **双通道原生图标与托盘常驻**：支持 `--background` 静默驻留原生 Win32 托盘与 `--quit-for-update` 无损升级退避；开发版自动佩戴琥珀色 `DEV` 角标图标。
- **应用内签名更新与离线门禁**：正式版支持基于 .NET BCL ECDSA P-256 的签名更新校验（开发版永不自查更新）；本地 `quick_gate.py` 默认开启网络绊线保证全部测试 100% 离线静默运行。

## 文档导航

| | |
| :-- | :-- |
| **[存档时间机器与云同步指南](docs/guides/save-time-machine.md)** | Ludusavi 规则、FastCDC 去重、Git 式分支树与 `32MB SPPK` S3/WebDAV/本地配置 |
| **[修改器安全管家与反作弊指南](docs/guides/trainer-safety.md)** | 四层反作弊冷却、FLiNG 洁净室与 `A0+A` 静音、CE 模式 C 合规边界、NTFS Junction 与 Defender 指引 |
| **[命令、环境变量与运维参考](docs/reference/cli-and-env.md)** | 启动参数、`SPAWN_*` 环境变量、双通道目录布局、快捷键、整库备份与脚本入口 |
| **[全局文档总导航](docs/README.md)** | 用户与运维文档 / 架构与开发正本双区总索引及历史调研归档入口 |
| **[全景系统架构与数据契约](docs/design/system-architecture.md)** | 进程隔离拓扑、反作弊联锁矩阵及 [数据模型与存储契约](docs/design/data-model.md) |
| **[五大模块规格与交付路线图](docs/modules/README.md)** | 模块实现规格、[M1–M6 交付路线图](docs/engineering/delivery-plan.md)与 [开源选型清单](docs/engineering/technology-selection.md) |
| **[开发者与 Agent 入口](AGENTS.md)** | 工程安全红线、贡献流程（[`CONTRIBUTING.md`](CONTRIBUTING.md)）与审查口径（[`REVIEW.md`](REVIEW.md)） |

## 数据、安全与隐私

- **双通道本地目录与零遥测**：正式版数据落盘于 `%LOCALAPPDATA%\spawn`，开发与源码运行隔离于 `%LOCALAPPDATA%\spawn-dev`；SPAWN 不收集、不上传玩家游戏库、游玩时长、存档或硬件指纹，所有外联仅在用户显式触发刮削、云同步、更新检查或修改器检索时直连目标端点。
- **本机加密凭据与权限边界**：S3 / WebDAV 密钥与 Steam Web API Key 使用当前用户作用域 Windows DPAPI 绑定通道熵落盘至 `secrets/*.sec`，绝不明文写入配置或日志；跨进程命名管道显式限定当前登录用户 SID 并拒绝 `NETWORK` SID。安全边界与漏洞私密上报见 [`SECURITY.md`](SECURITY.md)。

## 参与贡献与许可证

- 提问、体验反馈与功能建议请前往 **GitHub Discussions**；协作者提交 PR 请遵循 [`CONTRIBUTING.md`](CONTRIBUTING.md)（小 PR、DCO `Signed-off-by`、通过本地 `quick_gate.py` 门禁）与 [`REVIEW.md`](REVIEW.md)。
- 仓库每周一在 `main` 上执行只读 `Release Build Check`（Option A 门控：空闲周仅跑轻量 Linux NuGet 漏洞审计与文档门禁，有新提交或手动触发时跑完整 Windows 构建、验签演练与 7 天产物留存，不自动创建公开 GitHub Release）。
- 本仓库自有源码与文档采用 **[MIT](LICENSE)** 许可证；第三方开源依赖及合规声明见 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)。
