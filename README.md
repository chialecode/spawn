<div align="center">

<img src="assets/icon.png" width="96" alt="SPAWN">

# SPAWN

### 单机与网游，各安其位。

**Steam、GOG 与本地单机收进一个库，存档随时分支回退，离线也能正常跳杯。**<br>
常驻界面与成就浮层绝不碰游戏内存，单机修改器只在按需隔离的独立进程里运行。<br>
所有游戏记录、存档与凭据留在你的电脑上，零账号、零遥测。

[![License](https://img.shields.io/badge/license-MIT-111111)](LICENSE) [![CI](https://img.shields.io/github/actions/workflow/status/spawn/ci.yml?label=CI&color=111111)](本地工程记录) ![Windows](https://img.shields.io/badge/Windows_10%2F11-0078D4?logo=windows&logoColor=white)

**[快速开始](#快速开始)** &nbsp;·&nbsp; **[存档指南](docs/guides/save-time-machine.md)** &nbsp;·&nbsp; **[修改器安全](docs/guides/trainer-safety.md)** &nbsp;·&nbsp; **[参考文档](docs/reference/cli-and-env.md)** &nbsp;·&nbsp; **[更新日志](CHANGELOG.md)** &nbsp;·&nbsp; **讨论区** &nbsp;·&nbsp; **简体中文** · [English](README.en.md)

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/hero-library-dark.png">
  <img src="docs/assets/hero-library-light.png" width="900" alt="SPAWN 的三栏游戏库界面：左侧图标栏含反作弊护盾状态，中栏按 GOG、Steamrip、Steam 与本地单机分组，右侧展示选中游戏的启动入口、成就进度与防剧透隐藏成就列表">
</picture>

</div>

<br>

## SPAWN 适合你吗？

同一台 Windows 电脑上既玩带内核反作弊的联机网游，又折腾大量 Steam、GOG 和免安装单机，很容易被散落各处的存档、安静无声的离线成就、吵人的修改器音乐和反作弊误封风险搞得头疼。SPAWN 把这些收进一个原生、安静的本地游戏中枢：

- **网游与单机严格隔离**：主界面和成就弹窗始终保持纯净，绝不触碰游戏内存；启动受保护的联机网游前自动清场并在退出后留出冷却窗，单机工具只在按需拉起的隔离进程里运行。
- **像时间线一样管理存档**：自动定位各平台与常见引擎的存档目录，在关键剧情或 Boss 战前随时分叉、加备注或回退，也能同步到你自己的云盘或对象存储。
- **离线单机也能优雅跳杯**：统一接管常见离线模拟器、Steam 本地记录、GOG 离线成就与原生存档规则，用零夺焦原生弹窗显示通知，隐藏成就默认防剧透遮罩。
- **所有数据归你自己**：无需云端账号，不收集游玩记录或硬件信息，云同步密钥与可选 API Key 均在本机按当前 Windows 用户加密保存。

如果你在 Windows 上同时打理多渠道单机库和联机网游，希望彻底掌控自己的存档、离线成就与单机工具，SPAWN 适合你。如果你只玩少数官方平台游戏，或者需要 macOS / Linux 跨平台支持，平台自带客户端会更轻便。

支持 Windows 10（21H1+）和 Windows 11（64 位），免管理员权限每用户安装，也支持免安装便携模式。

## 快速开始

**1 · 获取并启动**。当前仓库处于积极开发期，尚无公开预构建发布包，直接从源码运行即可体验：

```powershell
git clone 本地工程记录
cd spawn
dotnet run --project src/Spawn.Host
```

<sub>需要 Windows 10（21H1+）或 Windows 11（64 位）以及 `.NET 11` SDK（由 `global.json` 锁定基线）。源码运行默认将数据隔离保存在 `%LOCALAPPDATA%\spawn-dev`（也可通过 `SPAWN_DATA_DIR` 或在程序目录放置 `.spawn-portable` 启用便携模式），绝不触碰正式版 `%LOCALAPPDATA%\spawn`。本地每用户免提权打包说明见 [参考文档](docs/reference/cli-and-env.md)；卸载仅移除程序文件，你的游戏库与存档默认完整保留。</sub>

**2 · 纳管游戏库**。打开 SPAWN，自动识别本机 Steam、GOG 游戏库，或直接将免安装单机文件夹拖进窗口。

**3 · 开始游玩**。在游戏详情页开启存档自动备份、挑选喜欢的成就弹窗主题，或仅为纯离线单机开启安全托管的修改器。

## 功能

### 统一游戏库与防误封护栏

把 Steam、GOG 与免安装单机放进同一个安静的三栏工作台里浏览与启动，同时把带内核反作弊的联机网游和单机工具彻底隔开。

| | |
| :-- | :-- |
| **纯净常驻与隔离运行** | 常驻主程序与成就浮层在构建阶段即禁止引入任何内存读写或钩子接口；单机修改器仅在按需启动的隔离进程里运行，退出即收尾 |
| **四级反作弊护栏** | 自动区分纯离线单机、轻联网游戏与强内核反作弊网游；启动受保护网游前自动清场，退出后确认守护进程结束并静待 15 秒冷却 |
| **启动、语言与时长** | Steam 游戏默认经 Steam 启动（也可按游戏切换直启），内置无损游戏语言切换，自动区分前台游玩、后台挂起与离开挂机三态时长 |
| **可逆游戏数据清理** | 自动探查散落各处的配置、缓存与模拟器残留，清理前逐项预览并支持一键从回收站撤销，绝不误删游戏本体与存档备份 |

### 存档时间机器

在多结局分支、高难挑战或打 Mod 前随手分出一条时间线，随时回到任意节点继续，也不用担心新进度被覆盖。详细同步配置见 [存档时间机器与云同步指南](docs/guides/save-time-machine.md)。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/save-branch-graph-dark.png">
  <img src="docs/assets/save-branch-graph-light.png" width="900" alt="SPAWN 的存档时间机器界面：彩色分支曲线展示主路线、隐藏结局、掌机备份与无伤试炼四条分支，右侧可一键恢复到游戏">
</picture>

| | |
| :-- | :-- |
| **直观分支与安全回退** | 原生绘制的彩色分支图支持在任意备份上分叉、固定里程碑与添加备注；回滚或切换分支前自动建立保护快照 |
| **自动识别与块级去重** | 内置多平台存档规则自动区分存档与配置文件，等待游戏写盘稳定后再备份，按内容块去重压缩，长期备份也不占空间 |
| **自建云同步** | 将不可变打包块同步到你自己的 S3 / R2、WebDAV 或本地同步目录，绝不把正在使用的本地数据库直接放进网盘目录 |
| **整库备份与恢复** | 一键导出完整游戏库与存档资产，导入前自动留底保护，且始终不导出本机加密凭据 |

### 单机修改器安全管家

所有修改器能力仅对纯离线单机（或经实时核验确认无反作弊运行的混合单机）开放，绝不出现在联机网游界面里。安全边界与杀软排除说明见 [修改器安全与反作弊指南](docs/guides/trainer-safety.md)。

| | |
| :-- | :-- |
| **查找、导入与搜索** | 支持洁净发现常用单机修改器、仅在手动点击后下载，也支持直接拖放本地文件，并用中文拼音或首字母快速搜索 |
| **默认完全静音** | 自动屏蔽修改器自带的吵人背景音乐，全程不改写原程序、不注入进程 |
| **热键与中文路径兼容** | 为无小键盘笔记本提供热键代理，并为含中文或特殊字符的目录自动建立临时兼容通道，避免老修改器启动失败 |
| **本地 Cheat Engine 表格** | 支持安全校验并托管你本地的 `.ct` / `.cetrainer` 表格及随包说明，通过隔离进程唤起你电脑上已安装的 Cheat Engine；SPAWN 不随包内置、不镜像、也不提供任何外部下载链接或安装教程 |

### 全渠道离线成就与零夺焦弹窗

不论是正版 Steam、GOG 离线包还是免安装单机，都能在同一处记录解锁进度，并在全屏游玩时以不打断操作的方式优雅跳杯。

<img src="docs/assets/overlay-themes.png" width="900" alt="SPAWN 独立零夺焦成就弹窗三套主题：Steam 原版与稀有金光、PS5 金杯与白金连发、Xbox 标准绿与紫钻稀有卡片">

| | |
| :-- | :-- |
| **多通道自动捕获** | 同时支持 16 种以上常见离线模拟器、Steam 本地记录、GOG 本地成就服务与原生存档规则，并为无成就桩单机提供带备份还原的一键无损激活 |
| **中文剧透保护** | 自动拉取并缓存中文成就名称与描述，隐藏成就默认遮罩防剧透，本地生成柔和的未解锁灰阶图标 |
| **三套零夺焦主题** | 独立浮层进程以穿透置顶方式渲染 Steam 原版、PS5 白金连发与 Xbox 紫钻三套卡片并配原版风格音效，绝不抢走游戏窗口焦点 |

### 还有

- **安静驻留托盘**：支持静默驻留系统托盘与无损升级退出，开发版图标自带琥珀色 `DEV` 角标，与正式版一眼区分。
- **签名更新校验**：正式版支持应用内签名更新校验，开发版永不后台自查更新。
- **规划与开发中**：启动前后显示与环境自动调节（HDR / 分辨率 / 转区）、游戏内 `Alt+Z` 大面板、非侵入式 Mod 资产管理以及可视化自动化工作流正在推进中，详见 [交付路线图](docs/engineering/delivery-plan.md)。

## 文档

| | |
| :-- | :-- |
| **[存档时间机器与云同步指南](docs/guides/save-time-machine.md)** | 分支管理、自动快照与 S3 / WebDAV / 本地目录同步配置 |
| **[修改器安全与反作弊指南](docs/guides/trainer-safety.md)** | 反作弊护栏规则、默认静音、本地 Cheat Engine 表格边界与杀软排除 |
| **[命令与环境参考](docs/reference/cli-and-env.md)** | 启动参数、环境变量、目录结构、快捷键与整库备份恢复 |
| **[全部文档索引](docs/README.md)** | 用户指南、模块规格与 [交付路线图](docs/engineering/delivery-plan.md) |
| **[架构与开发者指南](docs/design/system-architecture.md)** | 系统架构、[数据模型](docs/design/data-model.md) 与 [贡献指南](CONTRIBUTING.md) |

## 隐私与数据

正式版的所有游戏库记录与存档数据都保存在本机 `%LOCALAPPDATA%\spawn`，源码运行隔离在 `%LOCALAPPDATA%\spawn-dev`，两者互不干扰。SPAWN 没有云端账号，不收集或上传你的游戏库、游玩时长、存档或硬件指纹；所有网络请求只会在你明确点击刮削封面、同步云存档、检查更新或查找修改器时直连目标服务。S3 / WebDAV 密钥与可选的 Steam Web API Key 均通过当前 Windows 用户的系统加密保护存放，绝不明文落盘或写入日志；安全边界与漏洞私密上报请见 [`SECURITY.md`](SECURITY.md)。

## 社区与许可证

有问题、体验反馈或功能想法，欢迎前往 **GitHub Discussions** 交流；提交代码请阅读 [`CONTRIBUTING.md`](CONTRIBUTING.md)。

本项目自有源码与文档采用 **[MIT](LICENSE)** 许可证，第三方开源依赖声明见 [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)。
