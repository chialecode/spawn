# 存档时间机器与自建云同步指南

SPAWN 的存档时间机器（Save Time Machine）把单机游戏存档变成类似 Git 的本地版本库：在不侵入游戏进程、不改动原始存档结构的前提下，自动捕获多版本快照、支持从任意历史节点分叉出多条路线，并通过不可变 `32 MiB SPPK` 打包文件安全同步至 S3/R2、WebDAV 或本地同步目录。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="../assets/save-branch-graph-dark.png">
  <img src="../assets/save-branch-graph-light.png" width="880" alt="SPAWN 存档时间机器界面：左侧为按游戏整理的存档侧栏，中央为纯原生 WPF 绘制的四分支彩色贝塞尔分支树与云同步状态，右侧为选中快照的详情与恢复操作栏">
</picture>

---

## 1. 存档路径识别与防撕裂抓取

### 1.1 Ludusavi 规则与自定义路径

SPAWN 内置 Ludusavi 存档规则集，在本地自动展开全部 16 种跨平台路径占位符（`<winAppData>`、`<winLocalAppData>`、`<winLocalAppDataLow>`、`<winDocuments>`、`<winPublic>`、`<winProgramData>`、`<winDir>`、`<base>`、`<root>`、`<game>`、`<home>`、`<osUserName>`、`<storeUserId>`、`<xdgData>`、`<xdgConfig>` 与无回溯 `*`/`**` 通配符），并将文件明确区分为以下三类：

| 类别 | 说明 | 默认纳入快照 |
| :--- | :--- | :---: |
| **`[save]` 存档文件** | 核心进度文件与存档槽目录 | 是 |
| **`[config]` 配置文件** | 画面、键位等本机相关配置（跨机差异大） | 可选开关 |
| **`HKCU` 注册表存档** | 部分单机写入 `HKEY_CURRENT_USER` 的存档键值，以确定性 JSON 导出 | 是 |

- 遍历时自动跳过 `ShaderCache`、`CrashDumps`、`Logs` 等临时缓存目录以及 NTFS 重解析点（符号链接/联接），防止误扫或循环递归。
- 若小众游戏未被内置规则覆盖，可在游戏存档工作台手动添加自定义文件、目录或 `HKCU` 注册表路径（存入 `save_custom_locations`）。

### 1.2 FastCDC + BLAKE3 + Zstd 块级去重

单机大作（如魂类、开放世界 RPG）的单个存档常达几十 MB，直接整份拷贝会迅速撑爆硬盘。SPAWN 采用确定性内容寻址存储（CAS）：

- **小文件直存**：小于 `2 MiB` 的存档文件整体作为单块处理，降低元数据开销。
- **大文件动态切块**：大于等于 `2 MiB` 的文件经确定性 Gear-Hash FastCDC（`MinSize = 256 KiB`、`NormalSize = 1 MiB`、`MaxSize = 4 MiB`）切分，仅变更的字节区间产生新块。
- **校验与落盘**：每个数据块计算 `BLAKE3` 哈希并经 `Zstd` 压缩，以两级分片写入 `<DataRoot>\vault\Chunks\aa\bb\<blake3>.zst`（可通过 `SPAWN_VAULT_DIR` 重定向）。相同块跨快照、跨分支永久只存一份。

### 1.3 防撕裂监听与一致性校验

开启「游中自动备份」或「退出后自动备份」时，SPAWN 通过两道机制防止抓取到半写入的损坏存档：

1. **静默防抖**：`SaveWatcherService` 默认在检测到存档目录最后一次写入静默 **`2.5 秒`**（`2500ms`）后才触发游中快照；游戏进程退出后额外等待 **`500ms`** 让句柄彻底刷盘再执行退出快照。
2. **双向量复核**：抓取时以 `FileShare.ReadWrite | FileShare.Delete` 共享方式只读打开，绝不锁死正在运行的游戏；读取前后比对 `(Length, LastWriteTimeUtc)` 元数据向量，若期间游戏再次写入则自动重试（最多 3 次），若文件被独占锁定或超过体积阈值则安全跳过并记录原因，绝不生成半截坏档。

---

## 2. Git 式分支树、分叉与防呆回滚

在左侧导航切至「存档」（或在游戏详情页进入「存档」子页签），即可看到纯原生 WPF 自绘的多轨道彩色分支图：

- **随时创建手动快照**：输入可选备注并点击「立即备份」（或回车），也可勾选钉住（星标）防止该关键节点被后续清理策略回收。
- **任意历史节点分叉（Fork）**：选中任意历史快照，点击「新建分叉」并命名路线（例如 `boss-rush`、`hidden-ending`）和配色，即可在不影响主线（`main`）的情况下从该时间点平行推进另一条剧情或挑战流派。
- **快照差异对比（Diff）**：可在右侧详情栏对比选中快照与父节点或与「当前磁盘现场」的新增、修改和删除文件清单，也可将任意历史节点一键导出至独立文件夹。
- **防呆与防丢档护栏**：
  - **游戏运行中禁止回滚**：检测到目标游戏正在运行时，回滚按钮自动锁定，杜绝运行时覆写导致存档崩溃。
  - **回滚/切分支前自动保护点**：每次执行「恢复到游戏」或「切换路线」前，SPAWN 都会自动为当前磁盘现场创建一个保护快照（`PreRollbackSafety` / `PreBranchSwitchSafety`），即使误操作也能一键回到回滚前一刻。
  - **原子落盘**：恢复过程经临时暂存与原子替换完成，不会半途破坏原文件。

---

## 3. `32 MiB SPPK` 自建云同步配置

> **存储红线**：严禁将 `%LOCALAPPDATA%\spawn\db\spawn.db`（SQLite WAL 数据库）直接放进 OneDrive、Dropbox 或 Syncthing 同步目录，否则多端并发写入极易造成 WAL 损坏。SPAWN 的云同步只传输不可变 `SPPK` 打包文件与只读 JSON 清单。

### 3.1 支持的三类存储后端

在「设置 → 存档与云同步」中添加同步端点，按需选择以下任一零依赖后端：

| 后端类型 | 典型服务 | 认证与凭据保护 | 说明 |
| :--- | :--- | :--- | :--- |
| **S3 兼容对象存储** | Cloudflare R2、AWS S3、MinIO、自建对象存储 | Access Key + Secret Key，经 Windows DPAPI 加密存至 `secrets/*.sec` | 纯 .NET BCL `SigV4` 签名，支持 Path-Style 与自定义 Region（R2 默认 `auto`） |
| **WebDAV** | 坚果云、Nextcloud、Alist、群晖 NAS | Basic 或 Bearer Token，经 Windows DPAPI 加密存储 | 使用标准 `MKCOL` / `PROPFIND` / `PUT` / `GET Range` |
| **本地目录** | OneDrive / Dropbox / iCloud / Syncthing 本地同步目录或局域网共享目录 | 无需额外凭据 | 仅在目标目录写入 `spawn-sync/packs/*.sppk` 与 JSON 元数据，安全兼容任意网盘客户端 |

### 3.2 `SPPK v1` 打包与按需拉取原理

每次推送时，SPAWN 将远端缺失的 `Zstd` 压缩块打包为不超过 **`32 MiB`** 的不可变 `.sppk` 文件（单个超大块自动独立成包）：

- 文件尾部包含固定 `48 字节/项` 的目录索引与整包 `BLAKE3` 校验值。
- 另一台设备拉取时，可通过 HTTP `Range` 仅读取尾部索引定位所需块，无需整仓重复下载。
- 远端目录结构保持极简稳定：`spawn-sync/repo.json`、`spawn-sync/packs/<packId>.sppk`、`spawn-sync/snapshots/*.json` 与 `spawn-sync/heads/*.json`。

### 3.3 64 代血缘防覆盖与分叉抉择

点击同步后，SPAWN 先执行规划（Plan），沿 `ParentSnapshotId` 向上追溯最多 **`64 代`** 祖先链，判定本机与远端的四种关系：

- **`UpToDate`（已同步）**：两端指向同一快照，无需传输。
- **`FastForwardPush`（快进推送）**：远端是本机的祖先，安全上传增量 `SPPK` 包并推进远端头指针。
- **`FastForwardPull`（快进拉取）**：本机是远端的祖先，安全下载缺失块并更新本地存档。
- **`Diverged`（双端分叉）**：例如台式机与掌机在离线状态下各自推进了进度。此时 SPAWN **绝不静默覆盖**，而是弹出分叉抉择窗：
  - **采用远端并备份本机**：将本机进度保留为一条新的钉住备份分支，再检出远端进度；
  - **保留本机并备份远端**：将远端进度拉回并保存为新的钉住备份分支，再以本机进度更新主线。

两条历史都会完整留在分支树中，日后随时可以切换回来。

---

## 4. 常见问题与延伸阅读

- **如何把旧存档和全部游戏库整体迁移到新电脑？** 见 [命令、环境变量与运维参考](../reference/cli-and-env.md#5-整库用户数据在线备份与恢复)，使用整库在线备份包即可无损迁移（本机 DPAPI 凭据不会明文带出，新机重填一次云同步密钥即可）。
- **底层表结构与 `SPPK` 二进制布局规格**：详见 [数据模型与存储契约](../design/data-model.md) 与 [Progress 模块规格](../modules/progress-saves-and-trainer.md)。
