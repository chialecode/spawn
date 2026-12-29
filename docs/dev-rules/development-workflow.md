# 开发流程

适用于 SPAWN 的需求管理、编码、验证、审查、合并与维护，程序员与 AI 同样适用。门禁见[质量门禁](quality-gates.md)，Git 与远端见 [Git 工作流](git-workflow.md)，参考与未跟踪文件见[本地文件与参考](local-files-and-references.md)。

<a id="issues"></a>
## 1. 本地待办与决定

[工作记录](worklog.md)收纳未完成工作、待实测项、主动设计判断和流程试验。对话中能完成的请求直接做。需要跨会话继续时写明复现场景、影响、下一步和验收条件。用户决定回写对应产品或技术正本，外部记录只作历史证据。

<a id="user-actions"></a>
<a id="agent-user"></a>
<a id="continuous-execution"></a>
### 1.1 什么时候找用户

- 可逆实现、依赖准备、自动验证、文档同步与本地修复连续完成。发现更合适的交互或更短的路径时，主动对照用户想取得的结果解释取舍。
- 真实账号、私密配置、硬件与主观体验先用合成样本和可用环境验证，剩余项目写明步骤、预期及 `not-run`。需要用户判断的事项在对话中说明，尚未确认的建议保留来源。
- 改变产品范围、数据语义、许可与权限边界、真实资料迁移或不可逆操作，依现有授权处理，缺少关键决定只暂停受影响步骤。展示同步、正式发布、改远端设置、签名密钥或重写历史分别以用户明确指示为准。

<a id="change-loop"></a>
<a id="agent-handoff"></a>
<a id="mvp-loop-handoff"></a>
## 2. 每次改动的流程

1. 核对 `git status --short --branch`、工作记录和当前安装来源。`local` 串联本机已交付的功能。小改动在该分支完成，独立任务用 `git switch -c <类型>/<主题> local`。有并行工作时每个任务各用一棵工作树。
2. 从用户操作追到数据写入和恢复路径，先明确验收办法。按改动范围执行本地门禁，日常入口 `python -B scripts/quick_gate.py`，发布与安装链路变动执行完整门禁。用 `git diff --check` 核对差异，按路径暂存，使用 Conventional Commits 和 `git commit -s`。
3. 按 [REVIEW](../../REVIEW.md) 实看改动与证据。高风险变更保留独立审查与用户把关，预览只在隔离环境进行。普通任务先整合最新 `local`，复验后快进或正常合并，保留已经安装过的提交。
4. 交付前检查新提交是否包含上次成功安装的提交，数据库版本是否可读。核对迁移内容和顺序，同号分叉须解决冲突，用旧样本演练升级、二次启动和失败恢复，备好一致快照。单个版本号或 Git 祖先关系各自都不能证明兼容。
5. 只在交付桌面变更时从干净的 `local` 执行 `python scripts/local_install.py install`。失败或跳过时以最后成功的安装和现场核对为准。已迁移的资料使用前向修复，必要时将匹配的程序和备份在隔离目录配对恢复。

<a id="high-risk"></a>
### 2.1 高风险清单

下列任一项按高风险处理，进行独立审查并由用户确认后合入本机交付线。

- 安装包、安装与卸载行为、开发版自动安装（`scripts/package.py`、`installer/`、卸载项）；
- 更新、签名、发布流程与密钥（应用内更新与验签、`scripts/release.py`、`release.yml`、`release-keys/`）；
- 反作弊联锁与进程隔离（`AntiCheatTier`、15 秒冷却、Clean Host 引用与 IAT 门禁白名单、`JobObject` 标志、提权与 UAC、跨完整性级别 IPC ACL）；
- `spawn.db` Schema 与迁移、`SPAWN_Vault` / 硬链接 / Junction 部署、存档备份与回滚、凭据存储；
- 游戏数据清理与删除（`GameDataManagementService`、安全围栏、回收站与还原、注册表导出）；
- 通道与数据根隔离（数据根解析、`SPAWN_DATA_DIR`、测试临时目录重定向）与云同步冲突处理（`ParentSnapshotId` 祖先链）；
- `.github/`（工作流、规则集与仓库设置镜像、Dependabot 配置）；
- 删除或弱化测试、门禁与公开内容检查。

其余（功能、界面、修复、文档、依赖小版本、重构）都是低风险。拿不准就按高风险处理。

<a id="dev-install-at-handoff"></a>
### 2.2 开发版自动安装

交付入口调用 `python -B scripts/package.py --install-dev`。开发版、正式版与安装演练使用独立身份。

1. **安全无损与快捷方式规则**：脚本先在 `dist/.staging-*/` 编译 `spawn-dev.exe`、`Spawn.OverlayHost.exe`、`Workers\Trainer\Spawn.TrainerWorker.exe` 与免 UAC 按用户 NSIS 安装包并原子替换到 `dist/spawn-dev/`（[D-35](../decisions/confirmed-decisions.md#d-35)）；支持在干净的 `local` 上运行；只读写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\app.desktop.spawn-dev`，没有这个卸载项就是首次安装，同样静默完成；从不碰正式版。快捷方式策略：首次安装创建开始菜单与桌面快捷方式（测试身份 `--no-shortcuts` 除外）；**静默覆盖重装永不创建、覆写或删除开始菜单快捷方式**（用户已删则保持缺失，仍保留则保持原样与原 `LastWriteTime` 不动），开发版静默重装仍可安装/保留桌面快捷方式（正式版静默更新不重建已删桌面快捷方式）；交互式向导与完整卸载行为不变。
2. **窗口开着时推迟**：已安装的 `spawn-dev.exe` 有可见的顶层窗口（最小化也算，隐藏到托盘不算）时说明用户正在使用，每 2 秒检查一次，最多等 10 分钟；仍开着就跳过这次安装（跳过不算失败），回执记 `reason=window_open` 。关窗后从 `local` 重试 `python scripts/local_install.py install`。窗口按已安装的 `spawn-dev.exe` 路径匹配：用 `dotnet run` 从源码运行的副本共用同一个单实例互斥量，却不算“窗口开着”，安装时同样会被请求保存退出。只在托盘运行时经 `--quit-for-update` 命名管道请其保存退出（最多 30 秒，从不强杀），装完一律以 `--background` 静默回到托盘、不弹出窗口（`StartupWindowPolicy` 对 `dev-install` 重启只进托盘，`D-23`）。
3. **回执**：写 `.local/reports/<阶段>/install-dev.json`，字段统一为 camelCase：`identity`、`installed`、`skipped`、`reason`、`error`、`firstInstall`、`oldVersion`、`newVersion`、`installLocation`、`wasRunning`、`windowOpen`、`deferred`、`deferMs`、`quitMs`、`relaunched`、`background`、`inJob`、`guidance`、`elapsedMs`、`at`，另有 `displayName`、`gitBranch`、`gitCommit`、`installedExe`、`installedTrainerWorker`、`installedNotices`、`viaShell`、`pid` 等。
4. **隔离边界**：`SPAWN_DEV_AUTO_INSTALL=0` 或 `CI=true` 时跳过；`quick_gate.py` 与单元测试严禁调用 `--install-dev` 触碰 `spawn` 或 `spawn-dev`（安装包测试用隔离身份 `--identity spawn-dev-test --no-shortcuts --no-relaunch`，或使用隔离临时快捷方式目录的 `*-test` 演练）。
5. 在本地反馈版本、提交与安装回执，失败、跳过和未验证项目分别说明。

<a id="next-step"></a>
### 2.3 收尾报告

交代用户可观察的结果、验证命令与未运行项、限制和实际安装状态。逐项列出本次主动判断、考虑过的方案与权衡，说明流程改进与复查条件。区分技术验证、独立审查和用户验收。

<a id="swarm-collaboration"></a>
## 3. 并行工作的边界

按任务需要并行。先约定共享契约，分开工作树和写入范围。锁文件、迁移序列、入口装配、安装及公共规则串行整合。审查者给出复现方法和证据，由作者修正后复核。

<a id="mvp-loop"></a>
## 4. MVP 优先与反馈循环

先贯通基本功能的端到端闭环（范围见[交付路线图](../engineering/delivery-plan.md)），再按反馈迭代：不等单一模块的边缘打磨全部清零才推进下一核心能力，也不得把缺失的主流程包装成“后续优化”。反作弊安全、防丢档与数据隔离不因 MVP 放宽。

<a id="lessons"></a>
## 5. 教训循环（`LESSONS.md`）
- [LESSONS](../../LESSONS.md) 记录已发生的失败。能固化为测试的先补测试，能删除失效步骤的就删，人工规则只保留自动检查覆盖不到的部分。
- 把使用成本高、重复或缺少效果的规则作为可验证假设写进[工作记录](worklog.md)。下次出现相同场景时复查耗时、漏检和返工，决定保留、简化或撤回，说明证据。

已提升的规则（出现 3 次）：

- **含反斜杠的代码或替换表不要经 Git Bash 的 heredoc 写入。** 本机 Agent 的命令通道会把 heredoc 里的 `\\\\` 折成 `\\`、`\\n` 折成真换行，生成的 C# 字符串、正则或 Windows 路径悄悄变样，替换脚本因匹配不到而失败，或更糟地写进错误内容；改用编辑工具直接写文件，或在脚本里用 `chr(92)` 拼反斜杠，写完用 `repr` 或 `cat -A` 核对。证据：旧记录 83、旧记录 84。

<a id="weekly"></a>
<a id="dependency-inventory"></a>
## 6. 每周维护：依赖、漏洞与无用文件

每周（或开始一批较大改动前）做一次，结果写在工作记录里：

1. **依赖更新** 按风险在本地复核版本、兼容性与许可。版本更新 PR 已暂停。
2. **盘点**：核查 `Directory.Packages.props` 直接依赖的最新上游稳定版（不再锁定旧主版本、固定补丁号或设置发布后等待期），兼容的升级后跑通 `Spawn.Architecture.GateTests` 与全量测试；升级失败就回退，在工作记录中写明尝试的版本、失败命令与复查条件。
3. **漏洞**：`dotnet list Spawn.sln package --vulnerable --include-transitive`；有修复版本的先升级，无法修复的在工作记录与[上游事项台账](../decisions/open-questions.md)写明原因与复查日期。全仓传递依赖保持零 `GPL`/`AGPL`。
4. **无用文件**：按[文档治理政策](../governance/documentation-policy.md#stage-cleanup)四分类整理工作区与生成物；仍有效的结论先写进正本或工作记录。Git 历史就是归档，需要回看时用固定提交链接。
