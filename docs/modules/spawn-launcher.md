# Spawn 模块规格正本：进程生命周期、自愈环境管线与离线刮削（`spawn.launcher`）

| 元数据项 | 规格定义 |
| :--- | :--- |
| **模块代号** | `spawn.launcher` |
| **承载子工程** | `Spawn.Core`（契约与反作弊分级）、`Spawn.Modules.Launcher`（启动管线与元数据刮削）、`Spawn.Host`（状态呈现，统一基于 `.NET 11` `net11.0-windows`） |
| **所属进程域与权限** | `Spawn.Host.exe`（`Medium IL 0x2000`，严守 Clean Host 零敏感导入表铁律） |
| **覆盖需求与决策** | `REQ-SPW-01` ~ `REQ-SPW-06`、`REQ-SEC-01` ~ `REQ-SEC-05`、`D-01` ~ `D-03`、`D-17`、`A-04` |
| **目标交付里程碑** | `M2`（首发核心闭环：纯净 WPF-UI 游戏库添加/识别/编辑、Steamrip 与 GOG 三级漏斗封面元数据刮削、双通道进程追踪、三态游玩计时、基础 `Anti-Cheat Guard` 及与 `spawn.achievement` 的单机成就联动） · `M4`（Pre/Post-Launch HDR/分辨率/区域转码/CPU Sets/伴生超分断电自愈高阶环境管线） |
| **关联设计正本** | [系统顶层架构](../design/system-architecture.md) · [数据模型正本](../design/data-model.md) · [IPC 与安全契约](../design/ipc-and-security-contracts.md) · [Nexus 模块规格](./nexus-mods-and-utilities.md) |
| **前期调研档案** | [卷 02 §1：进程生命周期追踪与环境接管流水线](../research/02-launcher-process-and-mod-nexus.md) |

---

## 1. 职责边界与进程权限域

### 1.1 模块职责范围（In-Scope）

1. **双引擎无损进程树生命周期状态机**：统一管理所有单机与联网游戏的启动、破壳发现、运行监控、正常退出与异常崩溃感知，确保 SPAWN 自身升级或崩溃退出时**绝不连坐误杀正在运行的游戏**，并准确穿透“启动器自杀拉起真实游戏主程序”的套壳场景。
2. **Active / Background / AFK 三态真实游玩时长引擎**：按 1 秒节拍融合前台窗口焦点、代理缩放/Overlay 窗口白名单、键鼠空闲时间、`XInput` / `RawGameController` 手柄死区突破与 `WASAPI` 会话音频峰值，精细区分真实游玩、切出后台与挂机发呆时长。
3. **Pre/Post-Launch 断电自愈环境接管管线**：在游戏启动前原子持久化系统基线快照（`environment_rollback.json`），按游戏/Profile 策略自动接管显示器分辨率/刷新率、Windows 11 系统级 HDR 开关、混合架构 CPU P-Core / AMD X3D CCD0 绑定与 `EcoQoS` 豁免、电源计划、32/64 位日韩繁区域转码（`LEProc` / `LRProc`）、`Magpie` / `Lossless Scaling` 超分伴生及 `Wallpaper Engine` 暂停静音；游戏退出或宿主冷启动自检时 100% 幂等还原。
4. **三级漏斗离线优先元数据刮削引擎**：针对无平台免安装单机包（Steamrip、GOG 离线安装包、日系同人 Galgame/RPG），通过“确定性 ID 探针（含 Unity `*_Data\Plugins\x86_64\steam_api64.cdx|.rne`、UE `ThirdParty\Steamworks` 嵌套识别与 `app.info` 提取） -> PE 头与多级正则降噪 -> 多源异步图谱与竖版海报补全”实现开箱即用的精美海报墙。
5. **多源游戏数据探查与可逆一键清理引擎（`IGameDataManagementService`）**：融合 `PCGamingWiki` Cargo/MediaWiki 规则解析缓存（`game_data_rules`，支持双语英文标题清理与多 `{{p|uid}}` 展开）、`spawn.db` `ludusavi_rules` 与用户 `save_custom_locations`、Unity `LocalLow`（含 `:` 转 `_` 非法字符映射与 `HKCU\Software\<Company>\<Product>` `PlayerPrefs` 注册表）、Unreal `Saved` 零配置推断（含便携 `<Project>\Saved` 并自动跳过 `Gameface`/`UE4Game`/`UE5Game` 等跨游戏共享内部代号，探测发行商自定义文档与 `%LOCALAPPDATA%\<Publisher>\<Game>\Saved` 目录）、Steam 官方 `userdata\<uid>\<AppId>\{remote, local, remotecache.vdf}`（严禁触碰 `760` 截图）、全流派离线模拟器（含 `RUNE`/`CODEX`/`PLAZA`/`GSE Saves`/`Goldberg`/`Online-Fix`/`SSE`/`TENOKE`/`EMPRESS`/`SKIDROW`/`Hoodlum`/`FLT`/`Razor1911`/`CreamAPI`/`RLD!`/`ALI213`/`3DM`/`GreenLuma` `HKCU`、动态 `Steam\<Group>\<AppId>` 及 INI 自定义存储路径，完整枚举同级残留如 `local\`、`filemappings.ini`、`leaderboards.ini` 与空残留目录）及安装目录失联后仍可工作的已知数据根（`SHGetKnownFolderPath` 解析 `LocalLow`/`Saved Games`/`Public Documents`）与 `HKCU` 实存补探；配合严格安全围栏（`GameDataSafetyFence`）、删除前非重解析点 `ReadOnly` 属性安全清除与 `TrashDir` 原子撤销快照，在「游戏数据」工具栏、详情头部 `⋯` 菜单与侧栏右键菜单提供安全可逆的**一键清理游戏数据**及 `RestoreLastCleanupAsync` 完整还原。

### 1.2 明确排除边界（Out-of-Scope）

- **不负责 Mod 硬链接投射与 Profile 目录重定向**：启动前的文件树就绪校验通过调用 `spawn.nexus` 暴露的 `IProfileTransactionService` 完成（见 [nexus-mods-and-utilities.md](./nexus-mods-and-utilities.md)）。
- **不持有任何高权限进程句柄或输入钩子**：本模块驻留于 `Spawn.Host.exe`（Medium IL），严禁调用 `OpenProcess(PROCESS_ALL_ACCESS / PROCESS_VM_READ)`、严禁安装 `WH_KEYBOARD_LL` / `WH_SHELL` 全局钩子、严禁订阅需管理员权限的内核 ETW 会话（`REQ-SEC-01`、`REQ-SEC-02`）。

---

## 2. 核心接口与状态机契约

### 2.1 核心领域服务接口（`Spawn.Core` / `Spawn.Modules.Launcher`）

```csharp
namespace Spawn.Modules.Launcher.Contracts;

public enum GameLifecycleState
{
    Idle = 0,
    PreFlightChecking = 1,      // 反作弊分级门禁、Worker 排空与 Mod Profile 一致性校验
    EnvironmentApplying = 2,    // 落盘 rollback 快照并切换 HDR/分辨率/电源/伴生工具
    Launching = 3,              // JobObject 直启 或 Explorer COM 血缘脱钩委派
    ShellBreakingWatch = 4,     // 启动器秒退后的 35s 目录特征破壳捕获窗口
    RunningActive = 5,          // 游戏主进程存活且处于真实交互态
    RunningBackground = 6,      // 游戏主进程存活但焦点切出后台
    RunningAfk = 7,             // 游戏处于前台但超过静默阈值无输入/无演出音频
    PostExitReclaiming = 8,     // 游戏退出后触发环境还原、存档增量快照与 Mod 配置回收
    AntiCheatCoolingDown = 9,   // Tier 2/3 伴生反作弊服务监测 + 15s 强制静默冷却
    Faulted = 10
}

public sealed record LaunchRequest(
    Guid GameId,
    Guid? ExplicitProfileId = null,
    LaunchSource Source = LaunchSource.DesktopUi,
    SunshineClientSpec? StreamSpec = null);

public interface IGameLaunchOrchestrator
{
    IReadOnlyDictionary<Guid, GameSessionSnapshot> ActiveSessions { get; }
    IObservable<GameLifecycleTransition> LifecycleStream { get; }

    Task<LaunchResult> LaunchAsync(LaunchRequest request, CancellationToken ct = default);
    Task RecoverOrphanedEnvironmentOnStartupAsync(CancellationToken ct = default);
}

public interface IAntiCheatGuardService
{
    ValueTask<AntiCheatInspectionResult> InspectGameDirectoryAsync(string installDir, CancellationToken ct = default);
    AntiCheatSystemLockState CurrentLockState { get; }
    Task EnsureWorkersDrainedForProtectedLaunchAsync(AntiCheatTier targetTier, CancellationToken ct = default);
}

public interface IMetadataScraperPipeline
{
    Task<ScrapeMatchResult> ScrapeGameAsync(
        string installDir,
        string mainExeRelativePath,
        ScrapePolicy policy,
        CancellationToken ct = default);
}
```

### 2.2 双引擎进程树与反作弊冷却主状态机

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> PreFlightChecking : LaunchAsync(GameId)
    PreFlightChecking --> Faulted : 检测到危险内核驱动(dbk64/WinRing0)且目标为 Tier 2/3
    PreFlightChecking --> EnvironmentApplying : Tier 2/3 已排空全部 Worker / Tier 0~1 就绪
    EnvironmentApplying --> Launching : environment_rollback.json 已 WriteThrough 落盘

    Launching --> RunningActive : Tier 0/1 绑定无 KILL 标志 JobObject 且主进程驻留
    Launching --> RunningActive : Tier 2/3 经 Explorer ShellExecute 脱钩拉起并定位主 PID
    Launching --> ShellBreakingWatch : 初始引导进程 15s 内退出且树内无活跃主窗口

    ShellBreakingWatch --> RunningActive : 35s 窗口内 0x1000 扫描命中同目录真实游戏进程
    ShellBreakingWatch --> PostExitReclaiming : 35s 超时未发现子进程 (判定为启动取消或闪退)

    RunningActive --> RunningBackground : 失去前台焦点且非白名单伴生窗口
    RunningBackground --> RunningActive : 重新获得焦点或白名单代理窗口置顶
    RunningActive --> RunningAfk : 键鼠与手柄无输入 >= AfkTimeout 且无演出音频峰值
    RunningAfk --> RunningActive : 检测到任意键鼠或手柄死区突破输入

    RunningActive --> PostExitReclaiming : IOCP ACTIVE_PROCESS_ZERO 或主进程句柄激发退出
    RunningBackground --> PostExitReclaiming : 主进程树全部终止
    RunningAfk --> PostExitReclaiming : 主进程树全部终止

    PostExitReclaiming --> Idle : Tier 0/1 环境与存档回收完毕
    PostExitReclaiming --> AntiCheatCoolingDown : Tier 2/3 游戏退出
    AntiCheatCoolingDown --> Idle : SGuard64/EAC/BEService 彻底消失 + 15s 倒计时归零
```

---

## 3. 数据模型与存储路径

### 3.1 SQLite 核心表契约（归属 `spawn.db`）

本模块维护游戏主档案、游玩会话流水与元数据刮削映射（完整外键约束与全局索引见 [data-model.md](../design/data-model.md)）：

| 表名 | 主键 | 关键字段与约束摘要 | 读写职责 |
| :--- | :--- | :--- | :--- |
| `games` | `id TEXT` (UUIDv7) | `title`, `sort_title`, `install_dir`, `exe_rel_path`, `work_dir`, `anti_cheat_tier INT NOT NULL DEFAULT 0`, `steam_app_id INT`, `gog_game_id TEXT`, `dlsite_code TEXT`, `vndb_id TEXT`, `bangumi_id INT`, `igdb_id INT`, `active_profile_id TEXT`, `total_active_sec INT`, `total_bg_sec INT`, `total_afk_sec INT`, `last_played_at TEXT` | `spawn.launcher` 主写；其余模块只读引用 |
| `play_sessions` | `id TEXT` (UUIDv7) | `game_id TEXT NOT NULL`, `profile_id TEXT`, `started_at TEXT NOT NULL`, `ended_at TEXT`, `active_sec INT NOT NULL`, `background_sec INT NOT NULL`, `afk_sec INT NOT NULL`, `exit_code INT`, `launch_source TEXT`, `abnormal_terminated INT DEFAULT 0` | 会话进行中每 60s 心跳增量刷盘，退出时原子封账 |
| `game_launch_policies` | `game_id TEXT` | `locale_mode TEXT` (`None`/`AutoJaJp`/`AutoZhTw`/`AutoKoKr`), `cpu_affinity_policy TEXT` (`Default`/`PreferPCores`/`PreferX3dCcd0`), `disable_eco_qos INT`, `hdr_mode TEXT` (`Keep`/`ForceEnable`/`ForceDisable`), `target_width INT`, `target_height INT`, `target_refresh_hz INT`, `upscaler_companion TEXT` (`None`/`Magpie`/`LosslessScaling`), `pause_wallpaper_engine INT`, `afk_timeout_sec INT DEFAULT 300` | 启动管线读取执行（可被激活 Profile 覆写） |
| `metadata_cache` | `cache_key TEXT` | `source_provider TEXT`, `raw_payload_json TEXT`, `confidence_score REAL`, `fetched_at TEXT`, `poster_rel_path TEXT`, `hero_rel_path TEXT`, `logo_rel_path TEXT` | 刮削管线写入，支持 100% 离线渲染海报墙 |

### 3.2 本地文件系统路径契约

遵循正式版 `%LOCALAPPDATA%\spawn` 与开发态 `%LOCALAPPDATA%\spawn-dev` 双通道物理隔离规范（`REQ-SEC-06`、`NFR-05`）：

- **环境自愈事务日志**：`%LOCALAPPDATA%\spawn\config\environment_rollback.json`（仅在环境已被接管期间存在；完整还原后立即 `File.Delete`）。
- **离线媒体资产缓存**：`%LOCALAPPDATA%\spawn\artwork\<GameId>\{poster_600x900.jpg, background.jpg, logo2x.jpg, sidebarIcon2x.png, icon.png}`（开发态自动隔离至 `spawn-dev\artwork\<GameId>\`）。
- **随包/托管转区工具槽位**：`%LOCALAPPDATA%\spawn\tools\locale-remulator\LRProc.exe`（x64）与 `%LOCALAPPDATA%\spawn\tools\locale-emulator\LEProc.exe`（x86），支持用户在设置中指向本机已有安装路径。

---

## 4. 关键算法与协议细节

### 4.1 双引擎进程树追踪与血缘脱钩算法（`REQ-SPW-01`, `REQ-SEC-04`）

1. **通道 A（`Tier 0 / Tier 1` 常规单机与弱联网客户端）—— 无连坐 `JobObject` + IOCP**：
   - 调用 `CreateJobObjectW(IntPtr.Zero, null)` 创建匿名作业对象，通过 `CreateIoCompletionPort` 绑定 `JOBOBJECT_ASSOCIATE_COMPLETION_PORT`。
   - 调用 `SetInformationJobObject(..., JobObjectExtendedLimitInformation)` 时，`BasicLimitInformation.LimitFlags` **显式仅设为 `JOB_OBJECT_LIMIT_BREAKAWAY_OK (0x0800)`**，**严禁置位 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE (0x2000)`**。一旦 `Spawn.Host.exe` 意外崩溃或用户手动关闭管理器，操作系统仅关闭句柄而绝不终止正在运行的游戏进程。
   - 后台单线程阻塞 `GetQueuedCompletionStatus`：收到 `JOB_OBJECT_MSG_NEW_PROCESS (6)` 时动态纳入会话 PID 集合；收到 `JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO (4)` 时判定整棵进程树自然归零。
2. **破壳发现状态机（Shell-Breaking Heuristic）**：
   - 若初始进程在启动后 `< 15s` 内触发 `ACTIVE_PROCESS_ZERO`（典型场景：游戏自更新器重启、GOG/DRM Wrapper 脱壳、Steam stub 转发），状态机不立即结算退出，而是转入最长 **35 秒 `ShellBreakingWatch` 慢速监听窗口**（每 `1500ms` 采样一次）。
   - 扫描算法：调用 `CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)` 遍历进程快照 -> 先剔除系统核心进程 -> 调用 `OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid)` + `QueryFullProcessImageNameW` 获取完整可执行路径 -> 若路径位于 `<GameInstallDir>` 子树下且**未命中辅助幽灵进程黑名单正则**，即捕获为真实主游戏进程并挂载 `RegisterWaitForSingleObject` 监听其 `SYNCHRONIZE` 句柄。
   - **幽灵辅助进程排除正则**：`^(UnityCrashHandler(32|64)|CrashReportClient|CrashSender\d*|ZFGameBrowser|cef_?process|steamerrorreporter|EasyAntiCheat(_EOS)?|BEService|SGuard(Svc)?64)\.exe$`（忽略大小写）。
3. **通道 B（`Tier 2 / Tier 3` 反作弊受保护游戏）—— `explorer.exe` 血缘脱钩**：
   - 严禁由 `Spawn.Host.exe` 直接调用 `CreateProcess` 或挂载 `JobObject`。
   - 通过 COM `Shell.Application`（`IShellDispatch2.ShellExecute`）委托桌面 `explorer.exe` 拉起目标可执行文件或平台协议 URI（`steam://rungameid/<AppId>`），使内核 `EPROCESS->InheritedFromUniqueProcessId` 恒指向 `explorer.exe`，随后直接复用上述 `0x1000` 只读路径匹配器追踪存活状态。

### 4.2 三态真实游玩时长判定算法（`REQ-SPW-02`）

采样循环使用无漂移 `.NET PeriodicTimer(TimeSpan.FromSeconds(1))`：

1. **有效前台焦点判定（`IsGameEffectivelyForeground`）**：
   - `GetForegroundWindow()` -> `GetWindowThreadProcessId(hwnd, out uint fgPid)`。
   - 若 `fgPid` 属于当前游戏会话 `TrackedPids`，或属于 **`TrustedProxyWindows` 白名单**（包括 `Blinue/Magpie` 缩放宿主窗口类 `Window_Magpie_967EB565-6F73-4E94-AE53-00CC42592A22`、`Lossless Scaling` 缩放窗口以及处于呼出态的 `Spawn.OverlayHost.exe`），则视为前台命中；否则累加 `background_sec += 1`。
2. **多模态输入空闲计算（键鼠 + 双栈手柄）**：
   - 键鼠空闲秒数：`GetLastInputInfo` 与 `Environment.TickCount64` 差值。
   - 手柄输入突破检测：
     - **XInput 通道**（`Vortice.XInput`）：遍历槽位 `0..3`；为消除空槽位硬件总线查询开销，对返回 `ERROR_DEVICE_NOT_CONNECTED` 的槽位实施 **5 秒冷却退避**。仅当 `wButtons != 0`、`bLeftTrigger > 30`、`bRightTrigger > 30`、左摇杆模长突破标准死区 `7849` 或右摇杆突破 `8689` 时，刷新 `lastGamepadActiveTick`（免疫摇杆轻微漂移）。
     - **DirectInput / PlayStation / Switch 通道**：订阅 `Windows.Gaming.Input.RawGameController` 按钮数组跳变与轴变化量 `> 0.12`。
   - 取 `idleSec = min(kbMouseIdleSec, gamepadIdleSec)`。
3. **视觉小说自动播放与长过场动画防误判（Audio Peak 豁免）**：
   - 当 `idleSec >= AfkTimeoutSec`（默认 `300s`）时，查询当前游戏 PID 关联的 `NAudio.Wasapi` `AudioSessionControl.AudioMeterInformation.MasterPeakValue`。
   - 若游戏配置为 Galgame/AVG 品类或处于长播片且峰值持续波动（非固定循环 BGM 静默态，最大允许豁免上限 `1800s`），仍计入 `active_sec`；否则累加 `afk_sec += 1`。

### 4.3 Pre/Post-Launch 环境自愈管线协议细节（`REQ-SPW-03` ~ `REQ-SPW-05`）

`environment_rollback.json` 采用两阶段原子落盘（先写 `.tmp` 并开启 `FileOptions.WriteThrough` 刷穿磁盘缓存，再 `File.Move(..., overwrite: true)`）：

```json
{
  "schemaVersion": 1,
  "transactionId": "0196ed40-7a1b-7000-8000-112233445566",
  "ownerHostPid": 14820,
  "gameId": "0196ec00-1234-7000-8000-abcdef012345",
  "capturedAtUtc": "2026-11-15T12:00:00Z",
  "originalHdrEnabled": false,
  "primaryMonitorDeviceName": "\\\\.\\DISPLAY1",
  "originalWidth": 3840,
  "originalHeight": 2160,
  "originalRefreshHz": 144,
  "originalPowerSchemeGuid": "381b4222-f694-41f0-9685-ff5bb260df2e",
  "wallpaperEnginePaused": true,
  "spawnedCompanionPids": [21044]
}
```

各项底层系统控制原语规范如下：

| 接管子项 | 启动前接管（Apply） | 退出后 / 崩溃重启自愈（Restore） |
| :--- | :--- | :--- |
| **显示器分辨率与刷新率** | 调用 `ChangeDisplaySettingsExW(deviceName, ref devMode, IntPtr.Zero, CDS_FULLSCREEN /* 0x04 */, IntPtr.Zero)`。`CDS_FULLSCREEN` 声明临时全屏模式，不污染注册表持久分辨率。 | 正常退出调 `ChangeDisplaySettingsExW(deviceName, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero)` 复位注册表默认值；冷启动自检比对当前 `EnumDisplaySettingsW` 若偏离快照则显式设回。 |
| **Windows 11 HDR 开关** | 通过 Windows CCD API `GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS)` + `QueryDisplayConfig` 定位主显示器 `adapterId` 与 `id`；先调用 `DisplayConfigGetDeviceInfo`（`DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO = 9`）保存原状，再构造 `DISPLAYCONFIG_SET_HDR_STATE`（Win11 24H2+ 兼容结构体，老版本回退 `DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE = 10`）调用 `DisplayConfigSetDeviceInfo` 无弹窗毫秒级切换。 | 读取快照 `originalHdrEnabled` 幂等回写原 HDR 状态。 |
| **32/64 位自动区域转码** | 用 `PEReader` 零加载解析目标 `.exe` `PEHeaders.CoffHeader.Machine`：<br>• `0x8664` (`Amd64`) -> 路由至 **`Locale_Remulator` (`LRProc.exe <ProfileGuid> "<Exe>" <Args>`)**；<br>• `0x014c` (`I386`) -> 路由至 **`Locale-Emulator` (`LEProc.exe -runas <ProfileGuid> "<Exe>" <Args>`)**；<br>自动注入日语 (`ja-JP`, CodePage `932`) / 繁中 (`950`) / 韩语 (`949`) 预设 GUID。 | 转码器仅作为启动引导器注入当前子进程树，零全局系统区域污染。 |
| **混合架构 CPU Sets 与 EcoQoS** | 调用 `GetSystemCpuSetInformation` 解析各逻辑核 `EfficiencyClass`（Intel P-Core `EfficiencyClass > 0`）与 `LastLevelCacheIndex`（AMD X3D 识别大三缓 `CCD0`）；使用**软亲和性 `SetProcessDefaultCpuSets`** 替代硬 `SetProcessAffinityMask`（避免现代多线程引擎调度死锁），并调用 `SetProcessInformation(ProcessPowerThrottling)` 将 `EcoQoS` 掩码显式清零。 | 作用域严格限定于目标游戏进程内核对象，进程销毁自动释放。 |
| **电源计划与伴生工具** | `PowerGetActiveScheme` 备份后 `PowerSetActiveScheme` 切至高性能/卓越性能；若运行 `wallpaper32/64.exe` 则执行 `-control pause` / `-control mute`；按需预写 `Magpie` `config.json`（`autoScale: true`）拉起 `Magpie.exe -t` 或注入 `Lossless Scaling` `Settings.xml` `<GameProfiles>`。 | 还原 `originalPowerSchemeGuid`；执行 Wallpaper Engine `-control play` / `-control unmute`；向 `spawnedCompanionPids` 发送优雅关闭信号。 |

### 4.4 三级漏斗离线优先元数据刮削算法（`REQ-SPW-06`）

```mermaid
flowchart LR
    Dir["扫描离线游戏目录"] --> S1["Stage 1: 本地确定性信标探针 (<5ms)"]
    S1 -->|"命中 AppID / GOG ID / RJ号"| Fetch["定点拉取详情与高清竖版海报"]
    S1 -->|"未命中确定性信标"| S2["Stage 2: PE ProductName + 多级正则降噪"]
    S2 --> S3["Stage 3: 多源并发检索 + Jaro-Winkler 打分"]
    S3 -->|"Score >= 0.85"| Fetch
    S3 -->|"0.50 <= Score < 0.85"| Review["进入 UI 多候选人工一键确认队列"]
    Fetch --> Cache["落盘 WebP 海报缓存与 metadata_cache"]
```

1. **Stage 1（确定性零误差探针）**：
   - 探测 `steam_appid.txt`、`steam_settings\steam_appid.txt`、`OnlineFix.ini`（优先读取 `RealAppId` 防 `480` Spacewar 误判）、`steam_emu.ini` / `tenoke.ini` / `codex.ini` / `ColdClientLoader.ini` / `configs.main.ini` 中的 `AppId`、Steam 正版库 `appmanifest_*.acf`；
   - 探测 GOG 离线安装包根目录 `goggame-<id>.info` JSON（解析 `gameId`、`clientId`、`name` 及 `playTasks` 主程序），并直接从同目录 `webcache.zip` 内的 `resources.json` 秒级离线直提 `icon`、`sidebarIcon2x`、`logo2x`、`background` 美工资产（缺失时回退 `goggame-*.ico` 或 PE EXE 图标）；
   - 正则匹配目录名中的同人作品唯一编号 `\b([RVB]J\d{6,8})\b`（直连 DLsite Web JSON / HTML 元数据接口）。
2. **Stage 2（多游戏合集展开、可执行文件启发式择优与脏目录名清洗）**：
   - **多游戏合集/三部曲目录自动展开与陈旧父级对账**：当扫描或按目录导入的容器顶层不具备单一游戏引擎/商店信标（即使顶层存在菜单壳 `Launcher.exe` 或启动脚本），而直接子目录（含单层压缩包套壳或嵌套合集）包含 `>= 2` 个相互独立的完整游戏根目录（各自具备 `Engine\` + `<Project>\Binaries\Win64|WinGDK\*.exe`、Unity `*_Data`、`goggame-*.info` 或独立 Steam 模拟器身份）时，自动拆分为各独立子游戏入库（与同级常规单机或深层独立单机目录并存时同样逐项展开，绝不把外层游戏库根目录误作单层合集而将合集父容器重复入库）；游戏库初始化加载与目录扫描时若发现此前残留的未手动锁定 `.exe`、无已解锁成就、未激活 `gbe_fork`、无关联修改器且无存档快照的合并父级记录，在确认 `>= 2` 款独立子游戏已入库后自动安全退役陈旧父记录，同时本地目录待入库检测将子树内已有已入库子游戏的合集目录视为已入库。
   - **可执行文件深度探查与转发壳过滤**：排除 `Redist` / `Redistributables` 等运行库目录与前置安装器/转发壳（`RockstarRedirector`、`BootstrapPackagedGame`、`UE4PrereqSetup`、`CompactAutoRunner` 等文件名及 PE 版本资源特征）；在 `maxDepth = 5` 范围内对所有位于 `Engine\` 体系下 `<Project>\Binaries\Win64|WinGDK\*.exe` 的真实虚幻主程序赋予引擎加分（无论是否带 `-Win64-Shipping` 后缀），并通过 `app_settings`（`launcher.user_pinned_exe.<GameId>`）区分用户显式指定的 `.exe` 与扫描器自动猜测值，使重扫能自动刷新过期的猜测路径而不覆盖用户手动绑定。
   - **PE 头提取与脏目录名多级清洗**：优先通过 `FileVersionInfo.GetVersionInfo(exePath).ProductName` 读取官方内嵌产品名（过滤通用引擎占位符、启动器与转发壳描述）；对文件夹名按序剥离 `[]`/`【】`/`()` 噪音、版本号与整合包尾缀（消除 `" - The Definitive Edition"` / `"- DE"` 清洗后悬空 `"- The"` 缺陷，保留重制版区分度并扩展常见系列缩写检索候选）。
3. **Stage 3（多源并发图谱与置信度阈值）**：
   - **中文与日系同人首选**：`Bangumi API v0`（`POST /v0/search/subjects`，过滤 `type = 4` 游戏，原生返回高质量中文译名与标签）+ `VNDB API v2 (Kana)`（`POST https://api.vndb.org/kana/vn`，额外获取 `length_minutes` 通关预期时长供进度卡片展示）。
   - **欧美全品类与统一海报**：`IGDB API v4` + **`SteamGridDB API v2`**（拉取 `600x900` 标准 2:3 竖版封面、`1920x620` 详情页 Hero 背景与透明 PNG Logo，统一转码缓存至本地 `cache/media/`）。
   - **置信度判定**：计算清洗后标题与候选主标题/别名的 **Jaro-Winkler 相似度 + 发行年份/开发商加权分**；`Score >= 0.85` 自动绑定落库，`0.50 <= Score < 0.85` 存入待确认候选列表供用户在详情页一键点选切换。

### 4.5 游戏挪位置后的失联检测与合并（旧记录 96）

玩家把游戏或整个游戏文件夹挪走（换盘、改名、换扫描目录）后，旧记录的 `install_dir` 已不存在，扫描新位置又会把同一款游戏导入成一条没有任何历史的新记录。处理规则：

1. **检测**：每次游戏库重新加载后、窗口重新激活时（3 秒节流）以及选中失联游戏时，在后台线程逐条检查 `install_dir` 是否存在（不阻塞界面与后续重载，断开的网络盘也不会卡住窗口）；点击启动时若标记已过期（文件夹又回来了）会先复查再启动。文件夹不在但所在硬盘 / 网络共享根目录仍可访问的记录，在侧栏标「找不到文件」、详情头部显示说明条、顶部横幅汇总数量（可在本次运行内关闭，出现新的失联游戏时再次提示）；整个硬盘或网络共享都不在的记录只标「硬盘未连接」，不进横幅、不自动配对（玩家可能只是拔了移动硬盘，另一处还装着同一款游戏）。两种情况都禁用「启动游戏」。
2. **配对**（`RelocatedGameMatcher`）：只在仍然存在的记录里找「同一款游戏」——两边都有真实 Steam AppID（排除模拟器占位的 Spacewar `480`）时要求 AppID 相同，且标题或主程序相对路径至少一项一致；其次 GOG `gameId`，同样要求标题或主程序至少一项一致；都没有时要求标题（忽略大小写与首尾空白）与游戏文件夹内主程序相对路径同时一致。恰好找到一条才算配对，多条或被多个失联记录争用时不自动配对，交给玩家「重新指定位置」。确认框会写出新位置那条在游戏库里的名字，标题不同时一目了然。
3. **合并**（`IGameLibraryService.MergeRelocatedDuplicateAsync`，玩家确认后才执行，可一键全部合并）：保留旧记录的 `GameId` 及其全部游玩记录、成就、存档备份、修改器与离线成就补丁状态，把它改到新位置（复用 `RelocateGameDirectoryAsync` 重扫），再去掉新位置那条重复记录。以下情况拒绝合并且不改动任何记录：两条不是同一款游戏、原文件夹其实还在、新位置找不到主程序、新位置那条已经有自己的游玩记录（含未结束的游玩会话）/ 存档备份 / 修改器 / 由 SPAWN 为它安装的离线成就补丁（只看该记录自己的补丁备份行；随文件夹一起挪过去的补丁文件不算，补丁备份仍归原记录）。若改位置一步失败或抛错，会把新位置重新导入，保证游戏仍可从新位置启动。合并或改位置进行中拒绝启动这两条记录。全程不移动、不删除任何游戏文件。
4. **重新指定位置 / 移除**：没有配对时，玩家可选择游戏现在所在的文件夹（选中的文件夹若已属于同一款游戏的另一条记录，则转为合并流程；属于别的游戏则拒绝），或在确认后从游戏库移除这条记录。

### 4.6 Steam 客户端统一探测与“通过 Steam 启动”（Steam Input）策略

为向缺乏原生手柄支持的单机与库内游戏提供低入侵的 **Steam Input** 手柄映射、陀螺仪与社区布局能力，同时严守 Clean Host 零敏感 API 与反作弊安全边界，`Spawn.Core` 与 `Spawn.Modules.Launcher` 提供统一 Steam 定位与双轨启动编排：

1. **统一 Steam 客户端、账号与游戏库自动探测（`ISteamClientLocator` / `SteamLibraryDiscoveryService`）**：
   - 探测优先级：`app_settings` 用户手动指定目录（自动兼容目录或直接指向 `steam.exe` 路径，供便携版/自定义安装使用） → `HKCU\Software\Valve\Steam`（`SteamPath` / `SteamExe`） → `HKLM`（32 位 / `WOW6432Node` / 64 位 `InstallPath`） → `ProgramFiles(x86)\Steam` / `ProgramFiles\Steam`。游戏库自动检测、内置原版跳杯音效（`SteamClientSoundLocator`）、Steam 本地成就缓存与游戏数据管理共用同一套定位契约；隔离测试通道（`SpawnPaths.IsIsolatedOverride`）在未显式注入定位器或覆盖目录时严格跳过宿主机真实 Steam 探测。
   - 目标账号（32 位 `AccountId` / `SteamID3`）按“用户手动偏好账号 → 运行中 Steam 的 `HKCU\...\ActiveProcess\ActiveUser`（配合 `0x1000` 只读进程校验） → `config\loginusers.vdf`（`MostRecent = "1"` 优先，其次最新 `Timestamp`） → `userdata\<id>` 目录（自动排除 `0`）”顺序解析。
   - **清单驱动 Steam 游戏库自动检测与非破坏增量入库**：通过纯托管 KeyValues1 解析器只读解析 `<SteamRoot>\steamapps\libraryfolders.vdf` / `config\libraryfolders.vdf`（兼容现代嵌套 `"path"` / `"label"` / `"mounted"` / `"apps"` 与旧版数字键格式、转义反斜杠、注释、单行花括号及离线/未连接硬盘容错），并逐库只读扫描 `steamapps\appmanifest_*.acf`（共享读模式，兼容运行中的 Steam）：仅采纳 `StateFlags` 具备 `FullyInstalled (4)` 且未处于 `Uninstalled (1)` / `Uninstalling (2048)` 的完整安装条目，拦截 `installdir` 路径穿越，自动过滤运行库与非游戏工具（如 `228980` Steamworks Common Redistributables、`480` Spacewar、`250820` SteamVR、`241100`、Proton / Steam Linux Runtime、Dedicated Server、SDK/Mod Tools 及无可执行文件原声带等），复用 `SelectBestMainExecutable` 择优主程序并优先只读复制 `<SteamRoot>\appcache\librarycache` 本地竖版封面与 Hero 资源（缺失时再回退 Steam CDN）。入库时按规范 `InstallDir` 与有效 `SteamAppId`（排除 `480`）双向去重，单应用 ACF 禁用合集展开，永不覆写已有记录的用户自定义标题、锁定主程序、启动参数与游玩/成就/存档历史；用户手动从游戏库移除 `SteamLocal` 游戏时记入 `launcher.steam_ignored_app_ids`，后续自动检测/启动自动导入不再重复提示或回灌，但在「设置 → 常规与游戏库」仍展示为「曾移除」并支持手动勾选重新导入（同时清除忽略记录）。启动时后台自动执行只读检测并在界面温和提示；「启动时自动导入新安装的 Steam 游戏」（`launcher.steam_auto_import_on_startup`）默认关闭按需开启。
2. **双轨启动模式与 `shortcuts.vdf` 无损同步（`ISteamShortcutService`）**：
   - **正版 Steam 库游戏（`PlatformSource.SteamLocal` 且 `SteamAppId > 0`，默认通过 Steam 启动）**：未设置单游戏覆写时默认采用 `GameLaunchMode.Steam`（含既有存量记录，无需重导入或数据库 Schema 迁移），直接通过 `steam://rungameid/<SteamAppId>` 经桌面 `explorer.exe` COM `ShellExecute` 委派拉起，**零修改 `shortcuts.vdf`、零重启 Steam**；单游戏仍可在「游戏属性与启动设置」显式切回 `Direct`（持久化 `launcher.launch_mode.<gameId> = "Direct"`）或经 `⋯ → 直接启动` 临时直启，且支持在设置中控制重复成就弹窗抑制（默认开启，避免 Steam 原生与 SPAWN Overlay 双重跳杯）。
   - **非 Steam 单机游戏（仅限 `Tier 0 / Tier 1`，逐游戏 Opt-in）**：纯托管 Binary KeyValues1 序列化器（`SteamShortcutsVdfSerializer`）无损读写 `userdata\<accountId>\config\shortcuts.vdf`（完整保留既有条目、字段顺序与 `0x00`–`0x08` 未知字段），写入前备份 `.spawn.bak` 并以 `FileOptions.WriteThrough` `.spawn.tmp` 原子替换；优先按已登记 `RegisteredShortcutAppId` 匹配以兼容用户在 Steam 内重命名，其次按归一化 `Exe` 路径匹配；可选将快捷方式 `AppName` 设为对应官方 `SteamAppId` 以在 Steam Input 中展示官方与社区手柄布局；最终计算 `((ulong)(uint)appid << 32) | 0x02000000UL` 并通过 `steam://rungameid/<64bitId>` 启动。
   - **兼容性前置提醒（非阻断）**：启动准备阶段只读扫描 `gbe_fork`（`steam_settings`）、`OnlineFix.ini`、通用离线模拟器（`.cdx`/`.rne`/`steam_emu.ini` 等）以及基于 `PEReader` 的内嵌 `RT_MANIFEST` / 外置 `.manifest` 提权声明（`PeElevationInspector`），向用户提示可能的手柄双输入、环境变量 AppID 冲突或 Windows UIPI 隔离限制（SPAWN 绝不自动提权 Steam）。
3. **优雅重启 Steam 确认策略**：
   - Steam 仅在启动时加载 `shortcuts.vdf` 并在退出时以内存缓存覆盖落盘：若目标条目已在 `shortcuts.vdf` 中且字段未变更，则**无需重启 Steam** 直接启动；若需首次写入或更新参数且 Steam 当前正在运行，**严禁静默强杀（绝不 `taskkill /f`）**，必须经用户显式确认后才执行 `steam.exe -shutdown` 优雅退出 → 轮询等待完全退出（超时即中止且不触碰原文件） → 原子写入 `shortcuts.vdf` → 拉起 `steam.exe` → 等待 `ActiveUser != 0` 登录就绪后再触发 `steam://rungameid/...`。
4. **Steam 扩展观察窗口与 `Tier 2/3` 反作弊硬边界**：
   - 经由 Steam 启动的游戏由 `steam.exe` 派生，SPAWN **不向 `steam.exe` 挂载 `JobObject`**，而是通过桌面外壳脱钩拉起后转入纯 `0x1000` 安装目录只读进程追踪，并启用**扩展的 Steam 冷启动观察窗口**（覆盖 Steam 登录、客户端更新与着色器预缓存耗时），防止 `ShellBreakingWatch` 过早超时导致游玩计时、自动存档监听或修改器联锁误判退出。
   - **反作弊隔离铁律**：① 正版 `SteamLocal` `Tier 2/3` 游戏通过 Steam 启动时**强制走受保护启动通道并忽略 `VerifiedOfflineBypass`**（因为 Steam 会直接拉起官方反作弊引导器），完整执行高敏 Worker 排空、`explorer.exe` 血缘脱钩与退出后 15 秒反作弊残影冷却；② 非 Steam 来源的 `Tier 2/3` 游戏**硬性禁止**通过非 Steam 快捷方式启动，避免 Steam 覆盖层注入与内核反作弊冲突。

### 4.7 通用游戏语言探测、无损切换与引擎快捷启动参数（旧记录 103）

为解决依赖 `ISteamApps::GetCurrentGameLanguage()` 的离线单机游戏（尤其是深层嵌套 `Engine\Binaries\ThirdParty\Steamworks\...` 的 UE4/5 作品）缺乏游戏内文本语言切换菜单、手工编辑易误改 `account_steamid` 或破坏编码/引号格式的问题，`Spawn.Contracts` 与 `Spawn.Modules.Launcher` 提供 `IGameLanguageService`、`GameLanguageConfigPatcher` 与 `LaunchArgumentHelper`：

1. **多流派配置探测与主/附属分离**：
   - 独立执行受限深度遍历（主树深度至 `7` 层，附属目录如 `Artbook`、`Soundtrack`、`OST`、`Bonus`、`Redist` 等扩展至 `8` 层，跳过重型资源目录与重解析点），完整覆盖现代 `gbe_fork`（`<dll_dir>\steam_settings\configs.user.ini`、`[user::general]/language` 及同目录 `supported_languages.txt` 校验；`ColdClientLoader.ini` 委托伴随 `steam_settings\`）、旧版 Goldberg（`force_language.txt` / `language.txt`）、CODEX/RUNE/PLAZA（`steam_emu.ini` / `codex.ini` / `rune.ini`，兼容取消 `#`/`;` 注释行）、TENOKE（`tenoke.ini` `[TENOKE]`/`[USER]`，**强制 TOML 双引号与 UTF-8 无 BOM 写回**）、FLT（`flt.ini` 独立扫描，不受成就探测跳过 FLT 影响）、SmartSteamEmu（`SmartSteamEmu.ini`）、Online-Fix（`OnlineFix.ini`，兼容取消注释）、ALI213（`ALI213.ini` / `Valve.ini`）、3DM（`3DMGAME.ini`，原值为 `zh-Hans-CN` 等 IETF 标记时保持 IETF 映射）、通用 Steam 模拟器（`steam_api.ini` / `skidrow.ini` / `hlm.ini` / `ds.ini` / `cream_api.ini`）及 GOG 离线版（`goggame-<id>.info` JSON `language`/`languages` 同步映射 + `language_setup.exe` 探测）。
   - 依据非附属目录优先、与主程序及 `steam_api64.dll` 同目录优先、配置专用度与目录深度对候选排序，定位唯一主配置；附属组件配置（如数字画集、原声音乐）单独列出，默认仅修改主配置，按需可选同步修改。
   - **Steam 官方正版只读识别**：扩展 `GameDirectoryScanner.TryParseAppManifestText` 解析 `appmanifest_<id>.acf` 的 `UserConfig.language`（回退 `MountedConfig.language`），仅只读展示当前语言，绝不写入 `steamapps\common` 或 `appmanifest_*.acf`。
2. **硬性安全围栏与格式无损原子回滚**：
   - 在服务层强制校验写入/还原及启动 `language_setup.exe` 的硬前提：`AntiCheatTier == Tier0`、`PlatformSource != SteamLocal`、目标安装目录（含规范路径与符号链接解析目标）不位于 `\steamapps\common\`、游戏当前未运行，且配置文件与备份路径严格位于 `InstallDir` 内无相对跳转或符号链接越界。
   - 逐行修补目标键的值，原样保留注释、空行、编码/BOM（TENOKE 强制无 BOM）、CRLF/LF 换行以及 `account_steamid`、`AppId`、DLC 列表与 GOG `playTasks`；首次修改前一次性创建 `<config>.spawn_lang.bak`（后续重复切换绝不覆盖原始备份），经 `.spawn_tmp` + `FileOptions.WriteThrough` 原子替换；`RestoreOriginalAsync` 字节级精确还原原始配置并清理 `.spawn_lang.bak`。
3. **引擎感知快捷启动参数胶囊与 `LaunchArguments` 清空语义**：
   - `LaunchArgumentHelper` 离线识别 `Unreal`、`Unity`、`Source` 与通用游戏，提供对应常用启动参数预设及纯函数去重开关 `ToggleLaunchArgumentToken`；`GameMetadataUpdate` 新增 `ClearLaunchArguments` 并与空字符串统一归一为 `null`（缺省 `null` 仍保留原值以兼容局部元数据更新）。

---

## 5. 跨模块协同契约

| 协同方向 | 交互接口 / 领域事件 | 协同语义与顺序契约 |
| :--- | :--- | :--- |
| `spawn.launcher` -> `AntiCheatGuard` | `IAntiCheatGuardService.EnsureWorkersDrainedForProtectedLaunchAsync` | **启动前置硬门禁**：在 `PreFlightChecking` 阶段若目标游戏 `Tier >= 2`，必须阻塞等待 `TrainerWorker`、`BlueprintWorker`、`WorkflowWorker` 进程彻底销毁且退出码返回后，才允许推进至 `Launching`。 |
| `spawn.launcher` -> `spawn.nexus` | `IProfileTransactionService.VerifyOrRepairActiveProfileAsync` & `HarvestMutableConfigOverridesAsync` | 启动前校验当前游戏激活 Profile 的 Junction 与 Mod 硬链接完整性；游戏进入 `PostExitReclaiming` 后立即触发 `XxHash3` 可变配置文件差异回收。 |
| `spawn.launcher` -> `spawn.progress` | `GameLifecycleTransition (RunningActive -> PostExitReclaiming)` | 游戏进程树归零瞬间通知存档引擎立即执行退出兜底增量快照，随后自动排队触发 `SPPK` 云端同步；若单机游戏配置了伴生 FLiNG 修改器，由 `spawn.progress` 监听 `RunningActive` 按需拉起 `TrainerWorker`。 |
| `spawn.launcher` -> `spawn.achievement` | `GameImportedOrRescannedEvent` & `ActiveGameSessionChangedEvent` | **`M2` 首发闭环核心联动契约**：① 游戏入库/重扫时，将 Stage 1 探针解析出的 Steamrip `AppID`、GOG `goggame-<id>.info`（`gameId`/`clientId`）及无桩/FLT DLL 特征同步移交 `spawn.achievement`，立即触发中文成就 Schema/隐藏描述/灰阶图标自动拉取、历史存量静默入库（`is_initial_seed=1`）及一键 `gbe_fork` 激活器就绪提示；② 游戏启动进入运行态时激活 `500ms` 前台文件微轮询与本地 `127.0.0.1:9977` GOG Comet 守护监听，并将 `Spawn.OverlayHost.exe` 注册进 `TrustedProxyWindows` 焦点白名单；游戏退出进入 `PostExitReclaiming` 时执行末次成就对账并释放会话绑定。 |
| `spawn.workflow` -> `spawn.launcher` | `IGameLaunchOrchestrator.LaunchAsync(Source = WorkflowScheduler)` | 夜间二次元收菜流水线或 Sunshine 串流入口复用同一套环境与反作弊检查管线，避免绕过安全联锁。 |

---

## 6. 异常恢复与反作弊熔断行为

1. **宿主断电/蓝屏/强杀后的环境自愈（Startup Orphan Recovery）**：
   - `Spawn.Host.exe` 每次启动初始化首步调用 `RecoverOrphanedEnvironmentOnStartupAsync()` 检查 `%LOCALAPPDATA%\spawn\config\environment_rollback.json`。
   - 若文件存在：先通过 `OpenProcess(0x1000)` 探测快照记录的游戏是否仍在后台存活；若游戏已不在运行，立即按快照幂等恢复系统 HDR、原生分辨率/刷新率、原电源计划与 Wallpaper Engine 播放状态，清理伴生孤儿进程后删除该快照文件（`REQ-SPW-03`）。
2. **危险内核驱动启动前阻断（`REQ-SEC-03`）**：
   - 当用户尝试启动 `Tier 2` 或 `Tier 3` 游戏时，利用 `EnumDeviceDrivers` + `GetDeviceDriverBaseName` 检查当前内核模块列表（新版 Windows 对标准用户隐藏模块列表时，回退至 SCM 活动 `SERVICE_DRIVER` 枚举 + 注册表 `ImagePath` 只读比对），并以 Toolhelp 快照检出 Cheat Engine 进程与 SPAWN 高敏 Worker；一旦发现已加载 `dbk64.sys` / `dbk32.sys`（Cheat Engine 内核驱动）、`WinRing0x64.sys` 或 `inpoutx64.sys`，**立即中断启动流程并弹出高危红框告警**，防止带毒环境启动竞技网游触发封号。
3. **内核反作弊残影 15 秒强制静默冷却（`REQ-SEC-05`, `A-04`）**：
   - 当 `Tier 2/3` 游戏窗口关闭后（典型如腾讯 ACE 安全组件 `SGuard64.exe` / `SGuardSvc64.exe` 往往在游戏主进程退出后继续在后台驻留 5~12 秒完成内存校验上报），状态机强制停留在 `AntiCheatCoolingDown`：每 1 秒以 `0x1000` 探测伴生反作弊进程列表，待其 **100% 消失后再额外倒计时 15 秒**（设置中仅允许延长、禁止缩短），期间全局锁定一切特权 Worker 拉起请求。

---

## 7. 测试与阶段验收要求

所有自动化测试承载于 `Spawn.Core.Tests`、`Spawn.Integration.Tests` 与 `Spawn.Architecture.GateTests`，严格遵守 Headless 零弹窗、零抢焦点、零修改真实显示器状态铁律（`NFR-04`、`D-17`），系统显示/电源 API 一律通过 `IDisplayEnvironmentAdapter` / `IPowerSchemeAdapter` 抽象并在集成测试中注入内存替身（Fake Adapter）：

1. **双通道进程树与破壳夹具测试（验证 `REQ-SPW-01`）**：
   - 编译两个极轻量无窗口控制台测试夹具 `FakeLauncherStub.exe`（启动 `500ms` 后拉起同目录 `FakeGameChild.exe` 并立即 `Environment.Exit(0)`）与 `FakeCrashHelper.exe`（模拟 `UnityCrashHandler64.exe` 命名）。
   - 验证：① `ShellBreakingWatch` 在 2 秒内精准捕获 `FakeGameChild.exe` 并忽略 `FakeCrashHelper.exe`；② 模拟强杀宿主监控实例后，`FakeGameChild.exe` 持续存活不受影响。
2. **三态计时器状态机确定性单元测试（验证 `REQ-SPW-02`）**：
   - 注入虚拟时钟 `TimeProvider` 与模拟输入源（`IForegroundProbe`、`IGamepadStateSource`、`IAudioPeakProbe`），构造“正常键鼠 -> 纯手柄推摇杆（突破 7849 死区）-> 呼出 `Magpie` 缩放窗口 -> 切出桌面 -> 前台静默超时 -> AVG 语音峰值豁免”完整序列，断言 `active_sec`、`background_sec`、`afk_sec` 误差为 `0` 秒。
3. **环境回滚日志断电恢复测试（验证 `REQ-SPW-03`）**：
   - 在临时测试目录构造残留 `environment_rollback.json`，冷启动 `GameLaunchOrchestrator` 并断言 `FakeDisplayAdapter.SetHdrState(false)`、`RestoreDisplayMode()` 与 `FakePowerAdapter.SetScheme()` 按幂等顺序精确调用一次且事务文件被清除。
4. **PE 架构路由与离线刮削基准测试（验证 `REQ-SPW-04`, `REQ-SPW-06`）**：
   - 构造最小合法 `PE32 (0x014c)` 与 `PE32+ (0x8664)` 头字节样本，断言 100% 分发至 `LEProc` 与 `LRProc`；
   - 构造 30 组真实脏目录命名样本（含 `RJ` 号、`goggame-*.info`、发行组后缀与版本号），断言离线识别率 `100%` 且单目录 Stage 1+2 耗时 `< 10ms`。
5. **反作弊冷却门禁联锁测试（验证 `REQ-SEC-03` ~ `REQ-SEC-05`）**：
   - 模拟 `Tier 3` 会话退出后伴生进程驻留 `4s`，验证在 `4s + 15s` 窗口内请求启动 `TrainerWorker` 100% 抛出 `AntiCheatCooldownActiveException`，窗口结束后自动放行。
6. **Steam 探测、游戏库清单自动发现、Binary VDF 序列化与快捷方式同步单元测试（100% 离线沙箱）**：
   - 注入虚拟 `ISteamEnvironmentProbe`、`ISteamProcessController` 与 `ManualTimeProvider`，覆盖目录/EXE 手动覆写与注册表多级回退、`libraryfolders.vdf`（现代嵌套/旧版数字/转义/未挂载/离线盘）与 `appmanifest_*.acf`（`StateFlags` 位掩码、路径穿越拦截、非游戏运行库/Proton/原声带过滤、无主程序跳过、本地 `appcache\librarycache` 封面直读、`InstallDir` + `SteamAppId` 双向去重、移除后忽略名单与手动重导入、`IsIsolatedOverride` 宿主隔离）、`loginusers.vdf` 解析与 Steam64/Steam32 互转、Binary KeyValues1 全字段类型（`0x00`–`0x08`）无损字节回环与 `appid`/`rungameid` 位级校验、`.spawn.bak` 原子写入、`Tier 2/3` 非 Steam 硬拦截、优雅重启确认/超时保护及合成 PE `RT_MANIFEST` 提权检测，全程零触碰本机真实 Steam 或注册表。
7. **游戏语言探测、无损切换与快捷启动参数单元测试（100% 离线合成夹具）**：
   - 覆盖 UE4/5 深度 7 `gbe_fork` 与 `Artbook`/`Soundtrack` 附属副本隔离及同步、`supported_languages.txt` 缺失告警、Goldberg 纯文本、CODEX/RUNE/Online-Fix 取消注释、TENOKE TOML 双引号与 UTF-8 无 BOM、FLT/SSE/ALI213/3DM（含 IETF 保留）/通用模拟器、GOG `goggame-*.info` 与 `language_setup.exe` 安全代理启动、Steam `appmanifest_*.acf` 只读解析、`Tier 1~3`/`steamapps\common`/运行中/路径越界安全围栏、首次 `.spawn_lang.bak` 不覆写与字节级精确还原、引擎快捷参数去重切换及 `LaunchArguments` 清空语义。
