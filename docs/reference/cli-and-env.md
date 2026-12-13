# 命令、环境变量与运维参考

本文汇总 SPAWN 当前主线中真实生效的命令行启动参数、`SPAWN_*` 环境变量、双通道目录布局、主界面快捷键、整库在线备份与仓库脚本入口。所有条目均以源码实现为准。

---

## 1. 桌面端命令行参数（`Spawn.Host`）

以下参数由 [`SingleInstanceCoordinator.cs`](../../src/Spawn.Core/SingleInstanceCoordinator.cs) 与 [`App.xaml.cs`](../../src/Spawn.Host/App.xaml.cs) 解析，同时适用于已安装的 `spawn.exe` / `spawn-dev.exe` 与源码运行 `dotnet run --project src/Spawn.Host -- <参数>`：

| 参数 | 作用与默认行为 |
| :--- | :--- |
| `--background` / `--minimized` | 静默启动至原生 Win32 系统托盘，不弹出主窗口、不抢占前台焦点 |
| `--activate` | 若主实例已在运行，通过同用户命名管道唤醒并前置主窗口（无参数二次启动也会自动触发唤醒） |
| `--quit-for-update` | 经 `<Identity>-control` 命名管道请求运行中的主实例保存状态并优雅退出，等待互斥量释放（绝不强杀正在运行的游戏） |
| `--restart-reason <reason>` | 配合 `--quit-for-update` 写入重启状态标记（如 `update` 或 `dev-install`），供更新后自动决定是否恢复主窗 |
| `--after-update` | 标识本次启动来自安装器或应用内更新完成后的自动拉起，配合重启标记决定窗口显示策略 |
| `--identity <id>` | 显式覆盖实例身份名（也支持 `--identity=<id>`），用于隔离互斥量、控制管道与数据目录 |

> 内部子进程由 `Spawn.Host` 自动托管，不建议手动直接执行：`Spawn.OverlayHost.exe` 接受 `--pipe`、`--parent-pid`、`--headless`；`Workers\Trainer\Spawn.TrainerWorker.exe` 接受 `--host-pid`、`--pipe`、`--nonce`。

---

## 2. 环境变量速查（`SPAWN_*`）

### 2.1 数据目录与通道隔离

| 环境变量 | 默认值 / 生效条件 | 作用说明 |
| :--- | :--- | :--- |
| `SPAWN_DATA_DIR` | 未设置时依次检查 `<app_root>\.spawn-portable`（便携模式 `<app_root>\data`）或 `%LOCALAPPDATA%\<identity>` | 覆盖本地数据根目录；设置后自动切换为隔离模式（默认身份 `spawn-test`），绝不触碰正式版或开发版数据 |
| `SPAWN_VAULT_DIR` | 默认 `<DataRoot>\vault` | 单独重定向 `SPAWN_Vault` 内容寻址块仓库、成就图标与修改器沙箱根目录 |
| `SPAWN_CHANNEL` | 由编译期通道属性决定（`release` / `dev` / `source`） | 供测试与源码运行场景覆盖通道标识（已签名正式版以编译常量为准） |
| `SPAWN_IDENTITY` | 正式版 `spawn` / 开发与源码 `spawn-dev` | 覆盖默认实例身份名（优先级低于 `--identity` 参数） |

### 2.2 静音、无头测试与文档截图导出

| 环境变量 | 取值 | 作用说明 |
| :--- | :--- | :--- |
| `SPAWN_TEST_HEADLESS` | `1` / `true` | 标记无头测试环境，禁止自动弹出主窗与系统弹窗（**正式版发布二进制始终忽略此变量**，防止误隐藏用户窗口） |
| `SPAWN_HEADLESS_TEST` | `1` / `true` | 与 `SPAWN_TEST_HEADLESS` 等价，同时供 `Spawn.OverlayHost` 启用无头静音模式 |
| `SPAWN_MUTE_AUDIO` | `1` | 强制禁用成就提示音与音频设备初始化，保持测试门禁 100% 静音 |
| `SPAWN_EXPORT_DOCS_SHOTS` | `1` / `true` | 运行 `UiShotsGateTests` 时将合成渲染的精选 PNG 导出至 `docs/assets/`（未设置时仅在内存校验，不写工作树） |
| `SPAWN_DOCS_SHOTS_DIR` | 默认 `<repo>/docs/assets` | 配合 `SPAWN_EXPORT_DOCS_SHOTS=1` 自定义截图导出目录 |
| `SPAWN_NETWORK_TRIPWIRE` | 由 `quick_gate.py` 自动注入 | 记录本地离线代理绊线地址（`http://127.0.0.1:9`），确保自动化测试 100% 离线运行 |
| `SPAWN_TEST_FAST` | `1` | 配合测试脚本跳过耗时安装器或集成子集 |
| `SPAWN_RUN_NSIS_RUNTIME_TESTS` | `1` | 在具备本地 NSIS 环境时显式开启安装包运行时演练用例 |

### 2.3 本地开发与打包辅助

| 环境变量 | 作用说明 |
| :--- | :--- |
| `SPAWN_REFERENCE_DIR` | 覆盖 `scripts/check_docs.py` 查找只读本地参考索引的目录路径 |
| `SPAWN_MAKENSIS_PATH` | 显式指定 `makensis.exe` 路径（未设置时 `scripts/fetch_nsis.py` 与 `scripts/package.py` 自动查找锁定版 `.tools/nsis-3.13`） |
| `SPAWN_UPDATE_SIGNING_KEY` | 供正式版发布流程（`scripts/release.py --build`）读取 ECDSA P-256 签名私钥（严禁提交至仓库） |

---

## 3. 双通道与本地目录布局

SPAWN 采用每用户无提权安装（NSIS 3.13，`RequestExecutionLevel user`），正式版与开发版从二进制、目录、注册表到 IPC 管道完全物理隔离：

| 维度 | 正式版（`spawn`） | 开发版 / 源码运行（`spawn-dev`） | 自动化演练身份 |
| :--- | :--- | :--- | :--- |
| **安装目录** | `%LOCALAPPDATA%\Programs\spawn` | `%LOCALAPPDATA%\Programs\spawn-dev` | 临时隔离目录 |
| **数据根目录** | `%LOCALAPPDATA%\spawn`（便携标记 `.spawn-portable` 存在时落 `<app_root>\data`） | `%LOCALAPPDATA%\spawn-dev`（便携标记 `.spawn-portable` 存在时落 `<app_root>\data`） | `SPAWN_DATA_DIR` 临时目录 |
| **单实例互斥量** | `spawn-instance` | `spawn-dev-instance` | `<identity>-instance` |
| **控制命名管道** | `spawn-control` | `spawn-dev-control` | `<identity>-control` |
| **应用内自动更新** | 支持 ECDSA P-256 签名校验与自动更新 | 永不自查更新（由开发流程手动重装） | 关闭 |
| **任务栏 / 托盘图标** | 标准深灰白 `S` 图标 | 右下角带琥珀色 `DEV` 角标 | 带 `DEV` 角标 |

`<DataRoot>` 内部目录结构（由 [`SpawnPaths.cs`](../../src/Spawn.Core/SpawnPaths.cs) 统一管理）：

```text
%LOCALAPPDATA%\spawn[-dev]\
├── db\spawn.db                      # SQLite WAL Schema v6（严禁放入网盘同步目录）
├── config\                          # anticheat-guard-state.json / update-restart-state.json
├── backups\pre-update\              # 应用内更新前自动原子快照（排除 secrets/credentials、拒绝符号链接逃逸）
├── secrets\*.sec                    # Windows DPAPI 绑定通道熵加密的本机凭据（S3/WebDAV/Steam Key）
├── artwork\                         # 按游戏分目录缓存的封面与图标
├── cache\                           # gbe_fork / trainers / updates 下载与校验缓存
├── trash\                           # 可逆「一键清理游戏数据」的回收站恢复快照
├── logs\                            # 本地运行诊断日志（零凭据脱敏）
└── vault\                           # SPAWN_Vault（可用 SPAWN_VAULT_DIR 单独迁移至大容量盘）
    ├── Chunks\<aa>\<bb>\<blake3>.zst # FastCDC + BLAKE3 + Zstd 去重存档块
    ├── Saves\                       # 存档暂存与工作区
    ├── Schemas\Icons\               # 成就彩色与 SkiaSharp 灰阶图标缓存
    ├── Sandbox\Trainers\            # 隔离修改器与本地 .ct/.cetrainer 托管沙箱
    └── Snapshots\PreTrainer\        # 修改器启动前历史快照
```

---

## 4. 主界面快捷键与桌面交互

以下交互已在 [`MainWindow.xaml.cs`](../../src/Spawn.Host/Views/MainWindow.xaml.cs) 实现：

| 按键 / 手势 | 作用域 | 行为 |
| :--- | :--- | :--- |
| `Esc` | 全局 / 浮层弹窗 / 窄窗抽屉 | 依次关闭当前打开的悬浮菜单（`⋯` / 反作弊盾牌弹层）或收起窄窗侧栏抽屉 |
| `Esc` | 侧栏与成就/存档/修改器搜索框 | 清空当前搜索框内容（中文输入法候选组词期间安全忽略，不打断打字） |
| `Enter` | 侧栏搜索框 | 当筛选结果唯一时直接选中该游戏 |
| `Enter` | 设置页「手动导入路径」输入框 | 立即触发导入（输入法组词期间安全忽略） |
| 文件/文件夹拖放 | 主窗口任意区域 | 拖入游戏目录或 `.exe` 直接导入游戏库；在修改器页签拖入修改器压缩包或 `.ct`/`.cetrainer` 直接安全导入 |
| 标题栏双击 / 悬停最大化按钮 | 主窗口顶栏 | 双击切换最大化/还原；悬停最大化按钮支持 Windows 11 原生贴靠布局（`HTMAXBUTTON`） |
| 点击关闭按钮（`×`） | 主窗口 | 默认最小化至原生 Win32 系统托盘继续监听成就与游玩时长；右键托盘图标可重新打开或彻底退出 |

---

## 5. 整库用户数据在线备份与恢复

在「设置 → 备份与恢复」中可执行整库在线导出与导入（由 [`UserDataBackupService.cs`](../../src/Spawn.Core/UserDataBackupService.cs) 实现）：

- **在线一致性导出**：通过 SQLite Online Backup API 导出干净的 `spawn.db` 快照及白名单资产（配置、存档 CAS 块、封面缓存等）为标准 `.zip` 备份包，无需退出应用。
- **本机凭据严格剥离与保留**：导出时**绝不打包** `secrets/*.sec`；导入恢复时也会**完整保留**目标机器上现有的 `secrets/*.sec` 凭据文件，避免密文跨机失效或密钥意外扩散。
- **忙碌拦截与预备份回滚**：当检测到有游戏运行、修改器活跃、存档备份/恢复、游戏数据清理或应用更新进行中时，自动拒绝导入；执行导入前自动为当前本地数据创建回滚预备份，若校验失败或半途异常自动无损还原。

---

## 6. 仓库开发与质量门禁脚本入口（`scripts/`）

全部脚本仅依赖 Python 3.12+ 标准库与本机 `.NET 11 SDK`，默认低优先级静默无弹窗运行：

| 命令 | 用途 |
| :--- | :--- |
| `python -B scripts/check_docs.py` | Gen-2 文档治理、相对链接/锚点、需求追溯、新鲜度与 `THIRD-PARTY-NOTICES.txt` 覆盖守卫、工作区 + Git Index 双快照公开卫生门禁 |
| `python -B scripts/quick_gate.py` | 日常分级本地质量门禁（默认 `auto` 按变更路径与项目反向依赖裁剪测试；支持 `--fast`、`--inner`、`--full`、`--ci-scope`） |
| `python -B scripts/fetch_nsis.py` | 独立零第三方依赖 NSIS 3.13 SHA-256 校验拉取器（防 Zip-Slip 原子解压至 `.tools/nsis-3.13`） |
| `python -B scripts/capture_docs_shots.py` | 使用 100% 合成数据离屏渲染并导出 `docs/assets/*.png`（`--check` 仅在临时目录验图不改工作树） |
| `python -B scripts/package.py --help` | 构建每用户无 UAC NSIS 3.13 安装包，支持 `--channel`、`--identity`、`--install`、`--uninstall`、`--fetch-nsis`、`--check-nsis`、`--verify-receipt` |
| `python -B scripts/release.py --help` | 正式版发布规划与签名构建辅助（`--plan` / `--build`） |
| `python -B scripts/generate_icons.py --check` | 校验双通道品牌图标（正式版 / 琥珀色 `DEV` 版）SVG 与栅格产物一致性 |
| `python -B -m unittest discover -s scripts -p "test_*.py"` | 运行全部 Python 门禁、工作流契约、打包与发布脚本离线单元测试 |
