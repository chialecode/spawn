# 单机修改器安全管家、Cheat Engine 模式 C 与反作弊隔离指南

SPAWN 将单机修改器能力严格限定在**离线单机安全边界**内：常驻主程序绝不导入高危进程注入或内存读写 API，所有修改器与修改表仅在短生命周期隔离进程中按需运行，并在启动任何受反作弊保护网游前强制清场与冷却。

---

## 1. 四层反作弊围栏与 15 秒余温冷却

### 1.1 四层静态判定与分级矩阵

向游戏库导入游戏后，`TrainerSafetyGate` 通过四层只读检查综合判定反作弊等级：

1. **目录深度 6 静态签名扫描**：探测安装目录中的内核/用户态反作弊组件特征。
2. **内嵌 AreWeAntiCheatYet 索引**：离线匹配社区开源反作弊数据库（MIT 协议投影）。
3. **Steam 分类元数据缓存**：结合带 TTL 缓存的商店分类识别纯多人/反作弊作品。
4. **离线保守降级**：无法确认安全边界时按更严格等级兜底。

| 反作弊等级 | 典型范围 | 修改器与启动边界 |
| :--- | :--- | :--- |
| **`Tier 0`** | 纯离线单机游戏 | 完整开放 FLiNG 修改器、本地导入与 Cheat Engine 模式 C |
| **`Tier 1`** | 弱联网客户端 / 含排行榜游戏 | 物理不渲染修改器下载与启动控件；仅开放只读成就与存档备份 |
| **`Tier 2`** | 轻内核/用户态反作弊（EAC / BattlEye / VAC 等） | 启动前强制清场并经 Explorer COM 切断父子进程血缘；仅带独立离线模式的混合单机在通过实时零反作弊硬验票（`VerifiedOfflineBypass`）后允许离线使用 |
| **`Tier 3`** | 强内核反作弊竞技网游（ACE / Vanguard / Ricochet 等） | 最高戒备清场、内核驱动预检，退出后严格走完守护进程消亡与 **15 秒余温冷却** |

### 1.2 15 秒余温冷却与 2 秒急停看门狗

- **启动前清场与持久化冷却**：启动 `Tier 2/3` 游戏前，SPAWN 自动停止所有活跃修改器并锁定高敏 Worker。游戏退出后，后台持续轮询反作弊守护进程与会话内核驱动直至完全退出，再强制走完 **15 秒余温冷却窗口** 才解锁；冷却状态持久化在 `<DataRoot>\config\anticheat-guard-state.json`，即使期间重启 SPAWN 也不会绕过冷却。
- **2 秒急停看门狗**：仅在修改器处于运行状态时激活（空闲零开销）。每 **2 秒** 使用最小权限 `OpenProcess(0x1000)` 与只读驱动枚举巡检一次，一旦检测到玩家在桌面另行启动了受保护网游或反作弊进程，立即通过作业对象终止修改器进程树并发送静默托盘提醒。

---

## 2. Clean Host 隔离、`A0+A` 零注入静音与 FLiNG 发现

### 2.1 三进程物理隔离

- `Spawn.Host.exe` 与 `Spawn.OverlayHost.exe` 在构建与 CI 中强制通过 `PEReader` IAT 静态门禁，确保零内存读写、零远程线程、零低级键盘钩子导入。
- 启动修改器时，SPAWN 按需拉起 `Workers\Trainer\Spawn.TrainerWorker.exe`，经倒置跨权限 `NamedPipeJsonRpc`（双向校验宿主 PID、可执行路径与 128-bit Nonce）下发指令，并将修改器纳入带 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`（禁止 breakaway）的专用 Windows 作业对象——SPAWN 退出或急停时，修改器及其全部子进程同步彻底退出。

### 2.2 洁净室 FLiNG 发现与本地拖放导入

- **洁净室检索**：在线检索严格限定 `flingtrainer.com` 与 `archive.flingtrainer.com` 白名单域名，自动过滤推广、自动更新器及捆绑安装器链接，仅在用户显式点击后才下载压缩包并解压至隔离沙箱。
- **人机校验不绕过**：若上游站点返回 Cloudflare 验证页，SPAWN 立即零重试退回用户系统浏览器手动查看，绝不绕过站点防护。
- **本地导入与拼音搜索**：支持将已有的单机修改器 `.exe` 或 `.zip`/`.rar`/`.7z` 压缩包直接拖入窗口导入，并在侧栏与工作台使用中文、英文、拼音全拼或首字母缩写快速筛选。

### 2.3 `A0+A` 零注入默认静音

老式修改器常在启动瞬间播放刺耳背景音乐。SPAWN 在**绝不注入 DLL、绝不修改修改器 EXE 字节**的前提下，通过两层组合实现默认完全静音：

- **`A0` 启动前预静音**：在标准 FLiNG 配置目录（经 `SHGetKnownFolderPath(FOLDERID_Documents)` 解析的 `FLiNGTrainer` 目录与 `%LOCALAPPDATA%\FLiNGTrainer`）预写配置与 27 字节静音标准 MIDI 文件（SMF），避免冷启动首帧破音。
- **`A` 运行期会话静音**：通过专用 MTA 线程上的 `NAudio.Wasapi` 音频会话控制，按修改器 PID 实时静音或调节音量；必要时由隔离 Worker 补位。

---

## 3. Cheat Engine 合规模式 C 与本地 `.ct` / `.cetrainer` 托管

> **严格合规边界**：SPAWN **不内置、不随包分发、不镜像** Cheat Engine，也不提供任何外部下载链接或安装引导。模式 C 仅用于唤起用户本机已自行安装的 Cheat Engine 来加载本地修改表。

### 3.1 检测或指定本机 Cheat Engine 路径

打开「设置 → 修改器」中的 Cheat Engine 配置区：

- **自动检测**：SPAWN 只读扫描 `%ProgramFiles%\Cheat Engine*`、`%ProgramFiles(x86)%\Cheat Engine*` 以及 Windows 卸载注册表，按架构优先级校验可执行文件的 PE 头部有效性，并拒绝符号链接或含重解析点祖先的路径。
- **手动指定**：若你安装在自定义盘符，可点击「浏览选择…」手动指定本机 `.exe` 路径；SPAWN 会强制拦截网络共享（UNC）路径、相对路径穿越（`..`）和非有效 PE 文件。

### 3.2 导入本地 `.ct` / `.cetrainer` 与安全启动

1. **格式与体积校验**：支持导入本地 `.ct`（上限 `16 MiB`）、`.cetrainer`（上限 `64 MiB`，兼容 XML、`CHEAT` 二进制负载或 PE 形态）或含修改表的压缩包。
2. **XML XXE 强拦截**：解析 `.ct` / XML 表格时强制启用 `DtdProcessing.Prohibit`、`XmlResolver = null` 与实体字符上限为 `0`，根元素必须为 `<CheatTable>`，从根源阻断 XXE 注入。
3. **TOCTOU 锁与随包说明**：导入后记录文件 `SHA-256`；工作台以「修改表」徽章清晰标识，并提供折叠只读「随包说明」预览（支持一键复制）。点击「使用 Cheat Engine 启动」时，隔离 Worker 先对目标文件持读锁复核 `SHA-256`，再通过独立 `CheatEngineSandboxJob`（`KILL_ON_JOB_CLOSE` + 单参数安全转义）启动本机 Cheat Engine 并自动归入当前反作弊急停看门狗管理。

---

## 4. 非 ASCII 路径临时纯 ASCII NTFS Junction 兜底

若 Windows 用户名或默认数据目录包含中文、日文等非 ASCII 字符，部分较老的单机修改器或修改表会因编码兼容问题启动失败或热键失效。`Spawn.TrainerWorker` 会自动按以下四级顺序透明化解，无需手动重命名系统账户：

1. **原路径直通**：若沙箱路径与工作目录已是纯 7-bit ASCII，不做任何额外操作。
2. **NTFS `8.3` 短路径优先**：调用 `GetShortPathNameW` 尝试获取纯 ASCII 短路径（零文件系统副作用），复核 `SHA-256` 后直接启动。
3. **临时纯 ASCII NTFS Directory Junction**：当系统卷关闭 `8.3` 短路径时，Worker 直接调用 Win32 `DeviceIoControl(FSCTL_SET_REPARSE_POINT)`（零 `cmd.exe`、免提权）在本地 NTFS 纯 ASCII 临时根下建立指向修改器沙箱的目录联接，全程持有 `FILE_SHARE_READ` 排他写锁并再次复核 `SHA-256` 防 TOCTOU 替换。
   - **非递归摘除铁律**：会话结束时，SPAWN 先严格校验目标同时具备 `ReparsePoint` 属性与 `IO_REPARSE_TAG_MOUNT_POINT` 标记，随后仅调用非递归 `RemoveDirectoryW` 摘除空联接壳，**绝不递归删除**真实沙箱里的任何文件；异常崩溃遗留的孤立联接也会在下次启动时自动清理。
4. **手动配置纯 ASCII 沙箱目录**：若运行环境无可用本地 NTFS 临时卷，SPAWN 会优雅回退并提示你在「设置 → 修改器」中自定义一个纯英文路径（例如 `C:\SpawnSandbox`）作为永久沙箱根目录。

---

## 5. Windows Defender 单目录排除助手与 Smart App Control

单机修改器普遍采用加壳与热键模拟，常被 Windows Defender 误报隔离。SPAWN 在「设置 → 修改器」中提供**可选、最小权限**的沙箱目录排除助手：

- **严格作用域限制**：仅允许将 SPAWN 自己的修改器沙箱目录（`<DataRoot>\vault\Sandbox\Trainers` 或用户配置的纯 ASCII 沙箱根）加入排除列表，绝不排除整个磁盘，也**绝不关闭**实时保护、篡改防护或 Smart App Control。
- **先探测、后按需提权**：操作前先只读探测当前排除项、篡改防护（`TPExclusions`）、第三方杀毒被动模式与 Smart App Control 强制状态；仅当允许程序化添加且尚未排除时，才发起一次 UAC 授权，通过 WMI `MSFT_MpPreference.Add`（零 `powershell.exe`）写入并强制回读确认。
- **受限环境手动指引**：
  - 若系统开启了篡改防护锁定排除项，或由第三方杀毒接管导致 Defender 处于被动模式，可直接在「Windows 安全中心 → 病毒和威胁防护 → 管理设置 → 排除项」（`windowsdefender://exclusions`）中手动添加上述修改器沙箱目录。
  - 若 Windows 11 的 **Smart App Control（智能应用控制）** 处于强制模式，系统可能拦截无签名第三方修改器 EXE，这是操作系统级策略限制，SPAWN 仅如实提示状态，不会尝试修改或绕过。

---

## 延伸阅读

- 安全边界与漏洞上报口径：[`SECURITY.md`](../../SECURITY.md)
- 进程隔离、跨权限管道与 IAT 审计契约：[IPC 与反作弊安全契约](../design/ipc-and-security-contracts.md)
- 完整模块规格：[Progress 存档与修改器规格](../modules/progress-saves-and-trainer.md)
