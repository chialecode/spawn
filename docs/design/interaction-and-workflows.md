# SPAWN 桌面交互架构与核心端到端工作流（Interaction & Workflows）

> **文档状态**：Active
> **适用范围**：沉浸式三栏桌面主界面与系统托盘信息架构、单机游戏入库与成就实时跳杯闭环、PCGamingWiki 游戏数据可逆清理工作流、多维 Profile 秒切与云分叉向导、类 UE 蓝图单步调试、`Alt+Z` 锁鼠状态机及夜间无人值守闭环
> **关联文档**：[UI 与交互设计规范](../design-rules/DESIGN.md) · [ADR-0002 UI 技术栈](../decisions/0002-pure-native-wpf-and-nodify-ui-stack.md) · [系统顶层架构](system-architecture.md) · [IPC 与安全契约](ipc-and-security-contracts.md)

---

## 1. 桌面主窗口三栏信息架构（Three-Column Immersive Shell IA）

`Spawn.Host.exe` 采用 `WindowChrome` 沉浸式无边框通顶窗口，以 **最左侧窄图标切换栏（`52px`）+ 二级上下文侧栏（`264px`）+ 右侧主面板（固定顶栏 + 独立工作区）** 构建清爽克制的现代桌面信息架构：

```text
+------+------------------------+--------------------------------------------------------------------+
|  S   | 游戏库            [↻]  | Vampire Survivors                                          ─ □ ×   |
|      |                        +--------------------------------------------------------------------+
| [🎮•]| v 全部游戏 (3)         | +--------+  Vampire Survivors                    [▶ 启动游戏] [⋯]  |
|      |   [图] LIMBO       GOG | |  封面  |  Steamrip 免安装 · Tier 0 · ● RUNE 离线模拟器监听 · 就绪 |
| [🏆] |   [图] Stanley Steamrip| |  海报  |  有效游玩 00:42:10 · 后台 00:01:05 · 挂机 00:00:00      |
|      |   [图] Vampire Steamrip+--------+-----------------------------------------------------------+
| [💾] | > GOG (1)              | [成就 (12/220)]   [存档]   [游戏数据]   [修改器]                   |
| [🎚•]| > Steamrip (2)         +--------------------------------------------------------------------+
|      |                        | 成就收集进度 [██░░░░░░░░░░░░░░] 12 / 220 (5.5%)                    |
| [🛡] |                        | [全部] [已解锁] [未解锁] [隐藏成就]      [显示剧透 ○] [🔍 搜索...] |
| [⚙]  |                        +--------------------------------------------------------------------+
|      |                        | (VirtualizingStackPanel Recycling 丝滑虚拟化滚动列表)               |
+------+------------------------+--------------------------------------------------------------------+
 52px         264px (可折叠)                         右侧纯白/极客深色主面板
```

### 1.1 核心视图与系统托盘交互流（`M2` / `M3` / `M4-Saves` 已落地闭环）

1. **游戏库视图（`Spawn`）—— 零门槛入库、四子页签详情工作台与进程追踪**：
   - **四种顺滑入库路径**：① **Steam 游戏库自动检测**：启动时后台自动只读检测本机 Steam 游戏库（多盘 `libraryfolders.vdf` + `appmanifest_*.acf`），有未导入游戏时在空状态卡片或游戏库顶部温和提示条提供「查看选择 / 一键导入 / 这次先不提醒」，并在 **`设置 → 常规与游戏库 → Steam 游戏库`** 展示全部库目录、离线状态与可勾选游戏列表（按路径与 Steam AppID 去重、曾移除的游戏支持手动勾选重导入，并提供默认关闭的「启动时自动导入新安装的 Steam 游戏」开关）；② 在 **`设置 → 常规与游戏库`** 统一管理持久化多目录扫描源（含开发态 `.local\games` 条目）、通过单游戏目录/EXE 手动导入框添加游戏或点击 `立即扫描游戏库`（未选中游戏的空库页面提供直达该设置页的快捷按钮，主面板顶栏保持清爽无导入胶囊）；③ 直接从资源管理器将游戏文件夹或 `.exe` 拖拽进窗口任意区域（在「修改器」子页签下拖放 `.exe`/`.zip`/`.rar`/`.7z` 则直接走修改器安全校验导入）；④ 未选中游戏时的居中空状态若检测到默认扫描目录下存在未入库游戏，提供温和的一键扫描导入入口。
   - **左侧分组与运行态感知**：上下文侧栏支持按 `全部` / `GOG` / `Steamrip` / `Steam` / `本地` 来源胶囊筛选及分组折叠浏览；正在运行的游戏行展示绿色运行外圈并自动排在最前，最左 `52px` 图标栏的“游戏库”图标右上角同步点亮绿色状态圆点。
   - **游戏挪了位置（旧记录 96）**：游戏文件夹不存在时，侧栏行标琥珀色「找不到文件」（整个硬盘没连接时标「硬盘未连接」，不提示合并、不进横幅），顶部琥珀色横幅说明有几款游戏找不到文件（`查看` / `全部合并` / 本次不再提醒）；详情头部显示原位置与新位置，并提供 `合并到新位置`（在别处找到同一款游戏时）、`重新指定位置…`、`从游戏库移除…`，右键菜单同样提供前两项。每个动作都先弹确认框说明会保留哪些记录、不会动游戏文件；找不到文件时「启动游戏」置灰并在悬停提示里说明原因。规则见 [Spawn 启动模块规格 §4.5](../modules/spawn-launcher.md)。
   - **单主按钮 + 浮动 `⋯` 更多菜单与逐游戏 Steam 启动流**：选中游戏后，头部右侧仅保留唯一主按钮 **`启动游戏`**（运行期间实时切换为 **`运行中 · 停止`** 并刷新 `有效游玩 / 后台 / 挂机` 等宽计时；当游戏设为 Steam 启动时自动走对应模式）；`游戏属性与启动设置…`（支持在「自定义启动参数」下方点击按引擎呈现的**常用启动参数胶囊**一键去重添加/移除参数，内嵌遵循 `D-37` 玩家用语规范的 **「游戏语言」** 分组卡片——展示当前语言与配置来源，技术细节默认收起、开启「显示技术细节」后可见具体配置类型与相对路径，提供常用语言下拉/自定义切换、附属组件同步开关、应用与「还原原配置」、GOG「打开游戏自带语言工具」、Steam 正版只读指引、反作弊或运行中禁用说明及资源包边界诚实附注；并支持配置逐游戏 **`启动方式`**——`默认直接启动` / `通过 Steam 启动`，以及非 Steam 游戏的 `使用 Steam AppID 作为快捷方式名以启用社区布局` 开关）、单次快捷启动项（**`通过 Steam 启动`** / **`直接启动`**）、`打开游戏所在文件夹`、`管理 / 清理游戏数据`、`打开修改器`、`刷新中文成就元数据`、`测试游戏内跳杯弹窗`、`一键切换为 gbe_fork 增强成就补丁` / `还原原始 DLL`、`重新扫描本地成就记录` 及红字 `从游戏库移除` 全部收纳于旁侧 **`⋯` 浮动菜单**。对于非 Steam `Tier 0/1` 游戏，若当前 Steam 正在运行且需要首次写入或更新 `shortcuts.vdf`，界面在弹窗中展示兼容性提示（如离线模拟器或高权限 UIPI 提醒）并请求用户显式确认后，再执行 `steam.exe -shutdown` 优雅重启、原子写入与重新登录拉起；正版 `SteamLocal` 游戏及已同步快捷方式直接触发 `steam://rungameid/...` 无需重启 Steam。
   - **子页签 A：`成就 (已解锁/总数)`（`Recycling` 虚拟化列表）**：支持按 `全部 / 已解锁 / 未解锁 / 隐藏成就` 标签切换与关键词实时过滤；未开启全局剧透开关时，未解锁的隐藏成就隐藏条件文本并展示 `隐藏成就 · 点击展开查看条件`（点击可单条展开）；每行右侧 `⋯` 菜单支持手动 `标记为已解锁`、`重置为未解锁` 或 `在弹窗中预览此成就`。
   - **子页签 B：`存档`（分支树时间机器 + 防撕裂备份 + 自建云同步）**：展示基于 `Ludusavi` 16 占位符与 `GameDataManagementService` 解析出的 `[save]` / `[config]` / `HKCU` 路径，通过纯原生 WPF `DrawingContext` 自绘 Git 式彩色分支历史树（支持从任意历史节点分叉命名分支、分支切换前自动创建 `PreBranchSwitchSafety`、回滚前强制 `PreRollbackSafety`、钉住/编辑备注、无损导入 M3 遗留 `PreTrainer` 快照，以及游戏退出自动快照与 32MB SPPK 云同步/分叉向导）；游戏运行期间自动禁用磁盘回滚与分支切换防覆写损坏。
   - **子页签 C：`游戏数据`（PCGamingWiki + 引擎推断 + 可逆清理恢复）**：自动聚合展示 `存档数据`、`离线成就文件`、`配置与日志`、`注册表项` 四类路径与 `HKCU` 键（标注 `PCGamingWiki`、`Unity 引擎`、`CODEX`、`RUNE`、`原生存档` 等规则来源、是否存在及文件体积），支持单行 `打开目录` / `复制路径`，顶部提供 `刷新 / 同步 PCGamingWiki`、勾选 `同时重置 SPAWN 成就进度与游玩时长`、主按钮 **`清理选中数据`**（自动备份至隔离 `trash/` 快照）以及 **`恢复上次清理`** 一键完整还原文件、注册表与成就进度。
   - **子页签 D：`修改器`（单机外部修改器安全管家 + 启动前轻量快照）**：仅对 `Tier 0` 纯离线单机或已通过零 AC 实时硬验票确认 `VerifiedOfflineBypass` 的混合单机开放，受保护联网游戏仅渲染安全围栏卡；清晰区分外部第三方网站来源（`外部网站 · FLiNG Trainer (flingtrainer.com)` / 归档站，明确说明非 SPAWN 内置、仅在用户主动触发时直连源站获取、经 SHA-256 钉扎与独立 `TrainerWorker` 沙箱隔离运行，并展示来源网页链接）与本机手动导入（`本地导入 · 用户手动添加`）；通过单主按钮三态机（`匹配修改器` / `启动修改器` / 翡翠绿 `运行中 · 停止修改器`）与 `⋯` 菜单管理外部网站检索、403/Challenge 浏览器回退、多 EXE 选择、225/226 杀软隔离引导、打开/复制外部来源网页链接、SHA-256 校验与 VirusTotal 哈希查看；内置回收虚拟化热键代理列表（含自由托管手动热键）与启动前轻量存档快照一键回滚。
2. **成就中心视图（`Achievements`）—— 跨游戏全收集进度墙与时间线**：
   - 上下文侧栏列出“最近解锁总览”与各入库游戏的解锁进度条；主面板汇总展示全库总解锁数、100% 全成就达成数、稀有成就数与按时间倒序排列的最近解锁动态流。
3. **存档时间机器视图（`Saves`）—— 跨游戏存档总览与分支树工作台**：
   - 第一栏提供独立 **`存档`** 一级线性图标；上下文侧栏顶部提供刷新按钮、固定 **`全部存档总览`** 入口与带中文输入法（IME）组合态 `Enter` 防误触保护的检索框，下方列出各游戏的当前活跃分支胶囊与快照计数。
   - 右侧主面板在 **`全部存档总览`** 下先用一句话回答「存档安全吗」（玩过的游戏里还有几个没有备份、最近一次备份时间、是否开了云同步），列表每行显示上次备份时间或「还没有备份」；全库快照总数、分支总数与 FastCDC+Zstd 去重率只在「显示技术细节」打开后显示，CAS 宽限期回收在「设置 → 存档与云同步 → 高级选项 → 释放磁盘空间」。点选侧栏任意游戏即复用与 **`游戏库 → 游戏详情 → 存档`** 双向同步的单游戏分支树工作台；只有一条路线时工作台隐藏路线相关控件（[UI 设计规范 §1.3](../design-rules/DESIGN.md#layout-density)）。
4. **修改器视图（`Trainers`）—— 全库修改器总览中心与同步单游戏工作台**：
   - 第一栏提供独立 **`修改器`** 一级线性滑块图标（活跃修改器运行中同步点亮 `8px` 翡翠绿 `#10B981` 圆点）；上下文侧栏顶部提供刷新按钮、固定 **`全部修改器总览`** 入口与带中文输入法（IME）组合态 `Enter` 防误触保护的检索框，下方按运行中 → 已就绪已绑定 → 可用单机 → 受保护屏蔽优先级列出全部游戏。
   - 右侧主面板在 **`全部修改器总览`** 下汇总展示全库修改器统计摘要、修改器文件夹与杀毒软件白名单快捷栏、运行中修改器横幅及 `Recycling` 虚拟化已纳管修改器列表（每张卡片清晰标识 `外部网站 · FLiNG Trainer (...)` 或 `本地导入 · 用户手动添加` 及来源摘要，支持一键启动/停止、校验 SHA-256、VirusTotal 外链、打开沙箱、打开/复制有效 `https://` 来源网页链接及经 `PlacementTarget.Tag` 桥接的 `⋯` 菜单移除）；点选侧栏任意游戏即进入与 **`游戏库 → 游戏详情 → 修改器`** 共享模板且双向状态实时同步的单游戏修改器工作台。
5. **设置视图（`Settings`）—— 游戏库扫描管理、凭据脱敏、弹窗音效、存档与云同步、修改器安全沙箱与双主题**：
   - 每个分类默认只显示常用项，其余收进底部可展开的「高级选项」（[UI 设计规范 §1.3](../design-rules/DESIGN.md#layout-density)）。上下文侧栏切换七大分类：`常规与游戏库`（统一承载持久化多扫描目录增删、开发态 `.local\games` 条目、**Steam 游戏库自动检测**卡片——展示多盘 Steam 库位置与连接态、可勾选游戏列表、一键/所选增量导入、`刷新检测` 与默认关闭的“启动时自动导入新安装的 Steam 游戏”开关、单游戏目录/EXE 手动导入、“立即扫描游戏库”，以及 **Steam 客户端设置**——展示自动探测到的 `steam.exe` 位置与运行态，提供 `重新检测` / `浏览指定` / `恢复自动`、目标 Steam 账号选择及“通过 Steam 启动正版游戏时抑制 SPAWN 重复成就弹窗”开关）、`成就与 Steam API`、`弹窗外观与音效`（默认自动探测并关联本机 Steam 桌面客户端原版跳杯音效 `desktop_toast_default.wav`（Steam 桌面模式 `ToastAchievement` 实际播放的文件；仅缺失时回退大屏幕/Deck 模式的 `deck_ui_achievement_toast.wav`），同时支持切换内置主题和弦合成音效或导入自定义 `.wav` 音频文件；默认严格跟随 Windows 系统默认输出设备——含显示器外接音箱、扬声器或耳机，并支持手动锁定输出声卡；Steam 原版音效按原始响度播放（默认音量 `100%` 即与 Steam 客户端一致，仅自定义 `.wav` 做温和峰值提振），经 DP/DAC 微激励唤醒前导帧与纯 C# 三次插值重采样保留 `WaveFormatExtensible` 声道掩码播放）、`存档与云同步`（管理 `LocalFolder` / `WebDAV` / `S3 SigV4` 云同步端点与 DPAPI 凭据测试、配置自动静默监听与退出后自动快照开关、滚动保留份数、是否默认包含 `[config]` 文件及 Ludusavi 规则 JSON 手动导入）、`修改器`（顶部一句话来源说明，点「查看」展开完整说明，技术细节模式再附实现细节；完整来源说明在第一次在线搜索或导入修改器前确认一次，见 [D-37](../decisions/confirmed-decisions.md#d-37)；纯 ASCII 自定义沙箱根、Windows Defender 单目录排除助手与 Smart App Control 诊断、默认完全静音/实验性保留提示音与 A0 备份还原、热键按压时长 `50–120ms` 与纯扫描码开关、随游戏退出与自动隐藏原窗、启动前轻量快照保留份数/阈值、外部网站 FLiNG 归档站 `archive.flingtrainer.com` Opt-in 与 `vgk.sys` 严格模式）、`外观与显示`（浅色/深色主题与「显示技术细节」开关）、`关于与版本`（清晰展示 `SPAWN Dev` / `source` / `release` 运行通道、构建版本号、Commit 短哈希、可执行文件安装位置与隔离数据目录路径）。
6. **单实例、系统托盘（`--background`）、更新重启状态契约与无损升级退出（`--quit-for-update`）**：
   - 启动参数带 `--background` 时（如 `install-dev` 自动部署完成后），`Spawn.Host` 不创建前台打扰窗口，静默驻留系统托盘（开发通道展示琥珀色 `DEV` 角标图标）；若交互会话中托盘图标创建失败则安全回退显示主窗口（绝不将用户困在无窗无托盘状态），并监听 Windows `TaskbarCreated` 广播在资源管理器重启后自动补挂托盘图标；单击/双击托盘图标、右键原生菜单 `打开主界面` 或从桌面/开始菜单二次启动均会唤醒并聚焦主窗口；已有实例运行中若再次以 `--background` 启动则保持静默不弹窗。
   - 收到 `--quit-for-update`（或未来正式版应用内自更新重启）时，先捕获退出前主窗口是否可见（`windowOpen`），原子写入 `<DataRoot>\config\update-restart-state.json`（含 `reason`、`windowOpen`、`fromVersion`、`at` UTC 时间戳，**5 分钟有限 TTL**），再经同用户 SDDL 命名管道与受限超时优雅退出（绝不连坐关闭正在游玩的单机游戏）。下次启动先读取并无条件消费删除该标记文件：有效标记下，开发版重装（`reason="dev-install"`）搭配 `--background` 始终保持纯托盘静默；正式版应用内更新重启（`reason="update"`）自动还原更新前主窗口打开或托盘驻留状态；过期/损坏标记或普通手动启动照常打开主窗口。

### 1.2 单机启动、数据清理回归与实时跳杯端到端闭环

```mermaid
sequenceDiagram
    participant User as 玩家
    participant Host as Spawn.Host (三栏桌面/托盘)
    participant Launcher as Spawn.Modules.Launcher
    participant Ach as Spawn.Modules.Achievement
    participant Overlay as Spawn.OverlayHost (穿透置顶)

    User->>Host: 扫描目录入库 LIMBO / Stanley (CODEX) / Vampire Survivors (RUNE)
    Host->>Launcher: 深度探测 goggame-*.info / Plugins\x86_64\*.cdx|*.rne / app.info
    Launcher-->>Ach: 发布 GameImportedOrRescannedEvent (拉取中文 Schema + 静默建档)
    Opt 一键回归初见测试
        User->>Host: 切换至「游戏数据」页签点击「清理选中数据」(含重置成就与时长)
        Host->>Launcher: 移入 trash 快照备份文件与 HKCU 注册表 + 归零数据库进度
        Launcher-->>Ach: 重置内存通知基线并保持父目录动态监听就绪
    End
    User->>Host: 点击唯一主按钮「启动游戏」
    Launcher-->>Ach: 激活 500ms 活跃会话微轮询与窄域/父级 FSW
    Note over User,Ach: 游戏新建或更新 savegame.txt / CODEX|RUNE achievements.ini
    Ach->>Overlay: NamedPipeJsonRpc 推送 OverlayToastRequest (<1s 实时响应)
    Overlay->>Overlay: SW_SHOWNOACTIVATE 滑入卡片 + WASAPI 和弦音 (零抢焦点)
```

---

## 2. 多维 Profile 一键切换与云端分叉合并交互流（M3 / M4 扩展）

### 2.1 五位一体 Profile `<100ms` 切换体验
1. 后续挂载 `Nexus` 与 `Progress` 模块后，在游戏详情头部切换 Profile（如从 `HeavyMod` 切至 `Purist Vanilla`）；游戏运行期间锁定为只读防热切冲突。
2. 静态切换时后台顺序执行 `profile_switch_journal` 五阶段事务，原子重定向顶层 Mod 目录与独立存档槽位 NTFS Directory Junction（卸载时严格调用非递归删除原语，绝不伤及真实存档文件）。
3. 跨 Profile 恢复历史存档快照时，提供“连同切换回原关联 Profile（推荐）”或“克隆至新测试槽位”双选项防坏档保护。

### 2.2 Git 式分支存档树与自建云同步分叉决策向导（Divergence Wizard，已实装）
1. **任意节点分叉与多分支并行探索**：玩家可在任意历史快照上点击 **`从此处分叉`** 创建命名分支（如 `main`、`frenzied-flame`、`dlc-route`），自由体验多结局、不同 Build 或 Mod 组合；切换分支前系统自动对当前进度生成 `PreBranchSwitchSafety` 快照（若与当前分支 HEAD 字节一致则自动跳过冗余备份），回滚任意节点前强制生成 `PreRollbackSafety`，并严格拒绝在游戏运行期间写盘覆盖。
2. **32MB SPPK 去中心化云同步与无损分叉决策**：支持 `LocalFolder`、`WebDAV`（RFC 4918）与 `S3`（纯 C# AWS SigV4）三类后端；当多台设备离线推进同一游戏存档导致 `HeadSnapshotId` 在 64 代 `ParentSnapshotId` 祖先链中互不为祖先时，展示本机与远端快照双栏对比向导，支持 **采用远端进度并保留本机为永久钉住分支（推荐，`AdoptRemoteAndBackupLocal`）**、**以本机进度为准并保留远端为永久钉住分支（`KeepLocalAndBackupRemote`）** 或 **暂不同步**，双向绝不静默覆盖丢档。

---

## 3. 类 UE 蓝图画布连线与实时发光单步调试工作流（M6 扩展）

后续“蓝图工坊”围绕 `miroiu/nodify` 纯可视化连线构建：

```mermaid
flowchart LR
    Canvas["1. Nodify 可视化编排<br/>白线 ExecPin 控制执行顺序<br/>彩线 DataPin 传递坐标/文本/布尔"] --> ROI["2. 内联视觉拾取<br/>框选模板或 OCR 区域<br/>自动归一化相对分辨率比例"]
    ROI --> Run["3. 启动隔离调试会话<br/>按需唤醒 BlueprintWorker<br/>建立命名管道流与共享帧环"]
    Run --> Pulse["4. 实时发光脉冲追踪<br/>Worker 推送 active_node_id<br/>画布对应节点边框高亮"]
    Pulse --> Step["5. 断点挂起与 Step Over<br/>气泡展示 Pin Watch 置信度与文本"]
```

无论目标游戏处于何种状态，按下紧急刹停热键（默认 `F12` 或 `Ctrl+Alt+Backspace`）均在 `<10ms` 内清空 `BlueprintWorker` 待发队列并释放所有虚拟按键与摇杆状态。

---

## 4. `Alt+Z` 游戏内战术面板焦点接管与 `ClipCursor` 锁鼠工作流（M4 扩展）

针对动作与射击游戏将鼠标锁在屏幕中心导致悬浮面板难以交互的场景，`Spawn.OverlayHost` 在瞬态穿透弹窗态（`PassiveHud`）与交互面板态（`InteractivePanel`）之间执行严格对称切换：

```mermaid
stateDiagram-v2
    [*] --> PassiveHud : 常态穿透监听 (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)
    note right of PassiveHud
        无弹窗时 0% GPU 重绘
        新成就解锁时排队滑入主题卡片 (零抢焦点)
    end note

    PassiveHud --> InteractivePanel : 按下 RegisterHotKey (Alt+Z)
    note right of InteractivePanel
        1. 记录原前台 GameHwnd 与 GetClipCursor 原矩形
        2. 移除 WS_EX_TRANSPARENT 与 WS_EX_NOACTIVATE 并铺设半透明防误触遮罩
        3. SetForegroundWindow(OverlayHwnd) + ClipCursor(MonitorBounds) 释放光标
    end note

    InteractivePanel --> PassiveHud : 再次按 Alt+Z / Esc / 点击空白遮罩
    note left of PassiveHud
        1. 隐藏交互面板与遮罩，先恢复 WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
        2. SetForegroundWindow(GameHwnd) 归还游戏焦点并复原 ClipCursor 矩形
    end note
```

---

## 5. 二次元夜间无人值守收菜与战报长图推送闭环（M5 扩展）

1. **RTC 唤醒与反作弊前置仲裁**：设定时刻唤醒主机后先询问 `AntiCheatGuard`，若存在运行中的 `Tier 2/3` 受保护网游则自动跳过冲突节点并记录战报原因。
2. **四维资源锁并发 DAG 调度**：后台模拟器并发车道与前台独占串行车道协同推进外部自动化工具进程，全程按模式 C/B 进程隔离边界编排。
3. **战报长图合成与可取消休眠**：任务收敛后还原显示状态，用 `SkiaSharp` 离线渲染汇总战报推送至用户配置的 Webhook；若启用自动睡眠，先展示 **60 秒键鼠可取消倒计时** 后再安全进入睡眠。
