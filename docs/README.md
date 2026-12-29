# SPAWN 全局文档总导航地图

[本地待办、设计取舍与流程试验](dev-rules/worklog.md)随代码交接。

基线建立日期：2026-11-15（`M1` 基础建设基线）。全仓文档分为 **用户与运维文档** 与 **架构与开发正本** 两大层次；设计规格与契约处于 `active` 仅代表开发约束生效，功能是否已落地交付以 `local` 上的代码、[需求追踪](delivery/traceability.json)与[阶段报告](evidence/2026-11-22-m3-stage-report.md)为准。

---

## 用户与运维文档

面向使用 SPAWN 的玩家、部署自建云同步或排查日常运行问题的用户，无需阅读内部架构规格即可直接上手：

| 主题 | 文档入口 | 覆盖内容 |
| :--- | :--- | :--- |
| **项目概览与快速开始** | [README](../README.md) · [变更日志](../CHANGELOG.md) | 产品能力边界（已实现 vs 规划中）、源码运行、三进程架构一览与精选界面截图 |
| **存档时间机器与云同步** | [存档时间机器与自建云同步指南](guides/save-time-machine.md) | Ludusavi 规则与自定义路径、FastCDC/BLAKE3/Zstd 去重、Git 式分支树、防呆回滚与 `32 MiB SPPK` S3/R2/WebDAV/本地同步 |
| **修改器与反作弊安全** | [单机修改器安全管家与反作弊隔离指南](guides/trainer-safety.md) | 四层反作弊与 15 秒冷却、FLiNG 洁净室托管与 `A0+A` 静音、Cheat Engine 合规模式 C（零外链）、非 ASCII NTFS Junction 与 Defender 沙箱排除指引 |
| **命令、环境变量与运维** | [命令、环境变量与运维参考](reference/cli-and-env.md) | `Spawn.Host` 启动参数、`SPAWN_*` 环境变量、双通道目录布局、主界面快捷键、整库在线备份与仓库脚本入口 |
| **安全边界与漏洞上报** | [SECURITY.md](../SECURITY.md) | 反作弊零越界承诺、当前每用户 `asInvoker` 浮层边界、凭据保护与私密漏洞报告渠道 |

---

## 架构与开发正本

### 最短接手阅读路径

首次参与开发或开启新会话时，建议按以下 5 步快速建立完整上下文（其余专题按变更触发查阅）：

1. [AGENTS.md](../AGENTS.md)（工作红线、按变更必读表、本地整合 的工作流程）
2. [项目关键事实与基线](project-baseline.md)（S.P.A.W.N. 定位、纯原生技术栈拍板、明确不做边界与恢复入口）
3. [开发流程](dev-rules/development-workflow.md) 与 [LESSONS](../LESSONS.md)（每次改动的流程、高风险清单、找用户的时机与前人踩过的坑）
4. 本次任务对应的 [工作记录](dev-rules/worklog.md)，以及相关的[上游事项台账](decisions/open-questions.md)
5. 按本次任务涉及范围查阅下方对应**系统设计正本**或**五大领域模块规格书**。

### 全仓工程文档分层索引

| 分层域 | 核心正本入口 | 权威管辖范围 |
| :--- | :--- | :--- |
| **根级协作入口** | [AGENTS](../AGENTS.md) · [CONTRIBUTING](../CONTRIBUTING.md) · [REVIEW](../REVIEW.md) · [DESIGN](../DESIGN.md) · [LESSONS](../LESSONS.md) | 工作入口、环境要求、审查口径、根级视觉索引与开发教训 |
| **文档治理** | [文档治理政策](governance/documentation-policy.md) | 单一事实正本、ADR 触发条件、每周四分类清理与去阶段标签规则、Gen-2 自动化门禁 |
| **产品与需求** | [核心产品原则](product-rules/core-product-principles.md) · [产品需求正本](requirements/product-requirements.md) | 五大长期产品不变量、`REQ-SPW/PRG/ACH/WFL/NEX/SEC` 结构化需求与验收判据 |
| **架构决策** | [决策总览](decisions/README.md) · [已确认决策](decisions/confirmed-decisions.md) · [上游事项台账](decisions/open-questions.md)<br/>[ADR-0001](decisions/0001-document-governance-and-collaboration.md) · [ADR-0002](decisions/0002-pure-native-wpf-and-nodify-ui-stack.md) · [ADR-0003](decisions/0003-anti-cheat-guard-and-process-isolation.md) · [ADR-0004](decisions/0004-cas-fastcdc-storage-and-mod-junction-topology.md) · [ADR-0005](decisions/0005-external-ecosystem-orchestration-and-uiaccess-overlay.md) · [ADR-0006](decisions/0006-m3-external-trainer-manager-elevation-and-ipc.md) · [ADR-0007](decisions/0007-weekly-release-and-signed-in-app-update.md) | 已拍板决策台账（`D-01`~`D-39`）、纯原生 WPF 裁决、反作弊物理隔离、CAS/FastCDC/Junction 存储、外生编排、M3 修改器隔离与手动构建校验 |
| **系统顶层设计** | [全景系统架构](design/system-architecture.md) · [数据模型与存储契约](design/data-model.md) · [IPC 与反作弊安全契约](design/ipc-and-security-contracts.md) · [交互与工作流设计](design/interaction-and-workflows.md) | 多进程拓扑与四级 `AntiCheatTier` 联锁、`spawn.db` SQLite WAL + `SPAWN_Vault` + `SPPK` 格式、Named Pipe SDDL + `PEReader` IAT 门禁、跨模块端到端交互流 |
| **五大业务模块规格** | [模块总览](modules/README.md) · [Spawn 启动管线](modules/spawn-launcher.md) · [Nexus Mod 与工具箱](modules/nexus-mods-and-utilities.md) · [Progress 存档与修改器](modules/progress-saves-and-trainer.md) · [Achievement 成就与 Overlay](modules/achievement-and-overlay.md) · [Workflow 代肝与蓝图](modules/workflow-and-blueprint.md) | 直接指导 `M2`~`M6` 编码实现的接口契约、状态机、解析规则表、15 大避坑措施与测试判据 |
| **视觉与工程规则** | [UI 极客设计规范](design-rules/DESIGN.md) · [界面文案规范与术语表](design-rules/ui-copy-and-glossary.md) · [开发规则索引](dev-rules/README.md)（含 [仓库地图](dev-rules/repo-map.md)、[开源准则](dev-rules/architecture-and-open-source.md)、[数据安全](dev-rules/data-and-security.md)、[开发流程](dev-rules/development-workflow.md)、[Git 工作流](dev-rules/git-workflow.md)、[本地资料](dev-rules/local-files-and-references.md)、[质量门禁](dev-rules/quality-gates.md)） | 清透浅色/极客深色纯自定义 WPF 视觉、蓝图引脚色板（M6 规划）、零夺焦 Overlay、`Spawn.sln` 依赖方向、本地流程、DCO 提交与三级门禁 |
| **选型与里程碑交付** | [技术选型与环境清单](engineering/technology-selection.md) · [M1~M6 交付路线图](engineering/delivery-plan.md) · [需求追踪矩阵](delivery/traceability.json) · [M3 阶段报告](evidence/2026-11-22-m3-stage-report.md) | 46 项开源组件合规矩阵、按引入状态区分的 NuGet 清单、本机开发环境清单、里程碑验收门槛与双向追溯 |
| **模板与历史调研（只读参考）** | [文档模板索引](templates/README.md) · [前期调研档案索引](research/README.md)（`01`~`05` 只读历史调研快照，不构成当前合同） | 标准工程模板及 M1 前的选型推导与协议逆向证据（`reference` 状态；现行事实以设计/模块正本与源码为准） |

---

## 维护与门禁约定

- 新增、重命名或退役文档必须落在 [文档治理政策](governance/documentation-policy.md) 允许的 `docs/` 子目录并保持中英 `README.md` / `README.en.md` 对齐；涉及需求或验收编号调整时同步更新 [traceability.json](delivery/traceability.json)。
- 精选界面截图由 `python -B scripts/capture_docs_shots.py` 基于 100% 合成数据离屏导出至 `docs/assets/`，并在每次 `dotnet test` 中执行布局与几何断言。
- 每次提交前在仓库根目录运行 `python -B scripts/check_docs.py` 与 `git diff --check`，确保 Gen-2 目录治理、相对链接与锚点、四项新鲜度守卫以及公开卫生门禁 100% 通过。
