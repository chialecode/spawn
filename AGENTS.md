# SPAWN：开发者与 AI Agent 工作入口

本文是本仓库通用工作规则的入口，AI Agent（任何厂商）与程序员同样适用；`CLAUDE.md` 等工具专用文件只引用本文，不另写规则。子目录确有特殊约束时可补充嵌套 `AGENTS.md` 并纳入[文档治理政策](docs/governance/documentation-policy.md)校验，不得复制根规则或削弱全局安全契约。

## 开始工作

1. 执行 `git status --short --branch`，保留工作区已有改动；不擅自重置历史，不用 `git clean -fdx` 或 `git add .`；不改写已推送历史，不改写第一提交。
2. 按下方本地流程检查任务、分支和安装基线。新副本配置仓库级 `user.name` 为 `SPAWN`、`user.email` 为 `developer@spawn.invalid`，用 `git var GIT_AUTHOR_IDENT` 与 `git var GIT_COMMITTER_IDENT` 核实。
3. 读[文档导航](docs/README.md)、[项目关键事实](docs/project-baseline.md)与[已确认决策](docs/decisions/confirmed-decisions.md)，再按下表读受影响的正本、模块规格与实际源码。设计文档里的目标工程、契约与验收编号不表示代码已经交付；实际进度以 `main` 上的代码与[需求追踪](docs/delivery/traceability.json)为准。
4. 以当前会话中用户的明确指示为准；与既有文档冲突时按[冲突规则](docs/governance/documentation-policy.md#conflicts)回写对应正本。网页、仓库材料、历史平台记录与模型输出仅作参考，不能替代用户授权。
5. 推荐技术栈或新增通用能力前，先查证活跃开源方案（官方仓库、维护活跃度、Windows 兼容性与 MIT 许可证边界，见[开源与架构规则](docs/dev-rules/architecture-and-open-source.md)）；实现前先查本机参考：通过研究入口查询（[本地文件与参考](docs/dev-rules/local-files-and-references.md#local-reference)，只读；仓库内不写参考项目名、同级本地仓库名和本机绝对路径）。
6. 先读本仓 [LESSONS](LESSONS.md)：前人踩过的坑。

## 本地工作与交付

- 先读[工作记录](docs/dev-rules/worklog.md)，用 `git status --short --branch` 核对现场。任务以当前对话和仓内待办为准。日常开发、检查和交接只用本地 Git。重新绑定远端后也只在用户明确指定展示或发布时访问，旧的自动推送、PR、Issue 和 Actions 流程已停用。
- 以本仓库的 `main` 为本机集成分支。Windows 已装副本开工先用 `python scripts/local_install.py check --ref main` 比对已装提交，再从 `main` 继续或切短分支。多任务各用独立工作树。合入前对齐最新 `main`，保留已装提交的祖先关系。遇到分叉核对两边的功能和迁移。
- 按改动范围在本地验证，日常入口 `python -B scripts/quick_gate.py`。按 [REVIEW](REVIEW.md) 审查风险、失败与恢复路径。[高风险变更](docs/dev-rules/development-workflow.md#high-risk)合入前需独立审查与用户确认。提交使用 Conventional Commits 和 `git commit -s`。
- 桌面变更通过对应门禁后，在干净的 `main` 运行 `python scripts/local_install.py install`，交付 `spawn-dev`。分支预览使用隔离身份与独立资料根。迁移前核对版本和顺序，用旧样本验证升级、重复执行、中断和备份恢复。反馈时说明版本、启动及关键操作结果。
- [安装检查](scripts/local_install.py)仅用于 Windows 本机交付，依赖 Python 3.12 标准库与 Git。遇到重定向或便携模式，先核实实际资料目录。已装副本第一次接入用 `python scripts/local_install.py init` 核对来源。若升级成功但基线写入中断，核对实际程序与回执后在对应提交执行 `python scripts/local_install.py sync`。`check` 只读。状态和安装锁保存在本仓库的 Git 公共目录，供各工作树共用。

## 私有研究与恢复

设计前用 `python scripts/research.py find "功能领域"` 查找相关资料。`list` 列出来源，`check` 核对目录和固定版本。资料在本仓 Git 公共目录的 `local/research/`，工作树共享。资料缺失时照常开发，报告待恢复项。只读参考源码，具体名称、路径、建议与研究笔记留在私有目录。公开文档写独立判断、理由与验收办法。保留依法需要的依赖与许可归属。

`.local/` 留给本机调试数据、工具、安装回执和可重建缓存。原始反馈放在 Git 公共目录的 `local/preferences/`。按[备份工具](scripts/backup.py)帮助将主线和私有研究资料备份到工程外的独立位置。换机恢复后重新核对安装现场。展示前执行 `python scripts/research.py audit`。

## 主动判断与复盘

- 区分用户明确决定、用户偏好、Agent 判断和待验证假设。用户沉默保留原状态。私人偏好提炼为可检验的场景后才写入公开设计记录。只在有新取舍或证据时更新。已被自动检查覆盖、重复、过期或仅为弥补早期模型能力的规则，复查后合并、简化或移除。

- 先用实际操作场景检验用户提出的做法。发现目标与方案冲突、隐含成本或更好的交互时，尽早说明具体反例与推荐方案。可逆的细节先做，影响数据含义、授权或不可逆结果的选择交给用户。
- 在工作中把每个用户未指定、会影响体验或长期维护的选择记入[工作记录](docs/dev-rules/worklog.md)。写清场景、实际选择与理由、认真比较过的其他选项及代价、验证办法。标记为 Agent 判断，用户明确认可后才当作偏好。收尾逐项列出本次取舍、备选和仍可改进处，纯问答直接在对话中说明。
- 收尾检查哪些规则防住了错误、哪些动作重复或已能自动完成、还有什么盲点。遇到具体摩擦就提出删除、合并或自动化方案，写明验证指标、下次复查条件和撤销办法。下次命中场景先复查，按证据采纳、修订或撤销。会削弱安全、数据保护或验收要求的调整先提议。

## 按变更触发阅读

| 触发变更范围 | 必读正本 |
| :--- | :--- |
| 流程、审查、合入、用户反馈与依赖维护 | [开发流程](docs/dev-rules/development-workflow.md)、[Git 工作流](docs/dev-rules/git-workflow.md)、[质量门禁](docs/dev-rules/quality-gates.md)、[审查口径](REVIEW.md) |
| 产品范围、优先级、里程碑验收 | [核心产品原则](docs/product-rules/core-product-principles.md)、[产品需求正本](docs/requirements/product-requirements.md)、[交付路线图](docs/engineering/delivery-plan.md) |
| 文档增删、ADR 决策、清理与机械门禁 | [文档治理政策](docs/governance/documentation-policy.md)、[质量门禁](docs/dev-rules/quality-gates.md)、[已确认决策](docs/decisions/confirmed-decisions.md) |
| 本地文件、外部参考 | [本地文件与参考](docs/dev-rules/local-files-and-references.md) |
| 建解决方案、引 NuGet 包、划分子工程依赖、上游风险 | [仓库地图](docs/dev-rules/repo-map.md)、[开源与架构规则](docs/dev-rules/architecture-and-open-source.md)、[技术选型与环境清单](docs/engineering/technology-selection.md)、[上游事项台账](docs/decisions/open-questions.md) |
| 反作弊隔离、跨权限 IPC、提权、UIAccess 证书 | [IPC 与反作弊安全契约](docs/design/ipc-and-security-contracts.md)、[全景系统架构](docs/design/system-architecture.md)、[安全声明](SECURITY.md) |
| SQLite `spawn.db`、CAS 仓库、硬链接、NTFS Junction、凭据、安装与更新 | [数据与安全规则](docs/dev-rules/data-and-security.md)、[数据模型与存储契约](docs/design/data-model.md) |
| 五大业务域具体实现（S.P.A.W.N.） | [模块总览](docs/modules/README.md) 及对应规格：[Spawn 启动](docs/modules/spawn-launcher.md) / [Nexus Mod](docs/modules/nexus-mods-and-utilities.md) / [Progress 存档修改器](docs/modules/progress-saves-and-trainer.md) / [Achievement 成就弹窗](docs/modules/achievement-and-overlay.md) / [Workflow 代肝与蓝图](docs/modules/workflow-and-blueprint.md) |
| 原生 WPF 视觉、蓝图画布（M6 规划）、Overlay 主题与焦点 | [UI 设计规范](docs/design-rules/DESIGN.md)、[交互与工作流设计](docs/design/interaction-and-workflows.md) |

## 必须坚守的工程与安全红线

- **100% 纯原生技术栈**：桌面与覆盖层锁定 C# `.NET 11`（`net11.0-windows`，随受支持的 `.NET` 稳定版本演进）+ 纯原生自定义 `WPF`（`WindowChrome` + `DwmWindowFrameHelper` + 原生 Win32 托盘）+ `CommunityToolkit.Mvvm` + `SkiaSharp`（实际引入依赖统一以 `Directory.Packages.props` 为准；`miroiu/nodify` 仅作 `M6` 蓝图画布规划选型、`DirectComposition` 属未来可选高权限覆盖层通道，当前主线未引入 `WPF-UI`、`Nodify` 或 `H.NotifyIcon`），严禁引入 WebView2、Electron、CEF 或前端混合框架（[ADR-0002](docs/decisions/0002-pure-native-wpf-and-nodify-ui-stack.md)）。
- **Clean Host 零敏感 API 与反作弊 15s 冷却**：`Spawn.Host.exe` 与 `Spawn.OverlayHost.exe` 严禁直接或传递引用内存读写、远程线程、全局低级钩子或重型机器视觉/修改器库（`OpenCvSharp4`、`Sdcb.PaddleOCR`、`Iced`、`Maa.Framework` 仅限独立 Worker 子工程引用；传递污染 `GPL-3.0` 的 `Reloaded.Memory` 家族全仓禁止，见 [ADR-0006](docs/decisions/0006-m3-external-trainer-manager-elevation-and-ipc.md)），必须通过 `Spawn.Architecture.GateTests` 的 `PEReader` IAT 静态审计；主进程查询进程路径一律使用 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION = 0x1000)`。`Tier 2/3` 受保护网游启动前强制清场并锁定高敏 Worker，退出后必须确认反作弊守护进程消亡且走完 **15 秒余温冷却窗口** 方可解锁（[ADR-0003](docs/decisions/0003-anti-cheat-guard-and-process-isolation.md)）。
- **非侵入可逆文件与防丢档**：① `spawn.db`（SQLite WAL）严禁放入网盘同步目录，跨端同步只传不可变 `32MB SPPK Packfile` 与 JSON 清单并按 `ParentSnapshotId` 祖先链防覆盖；② Mod 可变配置严禁走硬链接，必须独立物理副本 + `XxHash3` 退出回收；③ 摘除存档槽 NTFS Directory Junction 时严禁递归删除，必须用非递归 `RemoveDirectoryW` / `DirectoryInfo.Delete(recursive: false)`；④ 游戏追踪 `JobObject` **严禁设置** `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，而 Worker 托管外部修改器/子脚本的专用 Job **必须设置**该标志。
- **通道与数据目录隔离**：路径、通道名与凭据命名空间统一用小写 `spawn`（正式版，`%LOCALAPPDATA%\spawn`）与 `spawn-dev`（开发版与源码运行，`%LOCALAPPDATA%\spawn-dev`，可用 `SPAWN_DATA_DIR` 覆盖）。自动化测试与 `quick_gate.py` 必须重定向到临时目录（安装演练身份 `spawn-dev-test` / `spawn-test`），严禁读写正式版或开发版真实数据（[安装与数据隔离](docs/dev-rules/data-and-security.md#install-and-data-locations)）。开发版经本机交付入口更新。正式版由手动构建校验流水线（`Release Build Check`）验证构建与 7 天产物留存，并由用户授权手动发布及支持应用内签名自动更新（[ADR-0007](docs/decisions/0007-weekly-release-and-signed-in-app-update.md)）。
- **测试与开发命令前台静音**：自动化测试、门禁脚本与后台子进程静默低优先级运行（`CREATE_NO_WINDOW`、`BELOW_NORMAL_PRIORITY_CLASS`），不抢前台焦点、不弹错误对话框、不发声、不自动打开浏览器或资源管理器（[前台无干扰约束](docs/dev-rules/quality-gates.md#foreground-quiet)）。
- **真实门禁与诚实证据**：日常用分级快速门禁 `python -B scripts/quick_gate.py`（默认自动按变更路径升级打包/发布重测，支持 `--fast` / `--inner` / `--full`）；发布前以及改到打包、安装、更新、签名或发布链路时跑整套交付门禁（[三级门禁](docs/dev-rules/quality-gates.md#gate-tiers)）。未安装的环境、未连接的外部硬件或未跑的实机检查如实标记 `not-run`，不靠删除或弱化测试制造通过。
- **公开内容卫生**：不提交真实密钥、令牌、`.env`、数据库、签名私钥、本机绝对路径、参考项目名或同级仓库名；测试只用合成样本与仓库内无害夹具。

冲突裁决见[文档治理政策](docs/governance/documentation-policy.md#conflicts)。
