# 质量门禁、分级验证与前台静音规范

本规范定义 SPAWN 从文档治理到 `.NET 11` 原生 C# 工程落地的自动化质量门禁体系。核心铁律：**只报告真实执行过的检查结果；缺环境、缺硬件或尚未建立的检查必须诚实标记为 `not-run`，绝不伪造或推导为 `passed`**。

---

## 1. 分级门禁体系设计（Tier 0 ~ Tier 3）

<a id="gate-tiers"></a>

为兼顾日常高频编码迭代的极速反馈与阶段交付/每周构建的严苛安全把关，SPAWN 实行**文档门禁 + 本地快速门禁（Tier 1）+ PR CI 门禁（Tier 2）+ 每周构建与整阶段交付门禁（Tier 3）**分级策略：

| 门禁层级 | 当前状态 | 触发运行场景 | 核心执行命令与检查内容 |
| :--- | :--- | :--- | :--- |
| **Level 0：文档与公开卫生门禁** | **`M1` 起已启用并强制执行**（本地必跑 + GitHub Actions 必需检查 `repository-quality`） | 任何 `.md` / `.json` / `.github` 修改、每次 `git commit` 前及所有 PR（含纯文档 PR 快路径） | `python -B scripts/check_docs.py`<br/>`git diff --check`<br/>（Python 3.12+ 标准库零依赖，校验 Gen-2 目录治理、链接锚点、四项新鲜度守卫、Workflow SHA 钉扎、PR 模板纯列表卫生与零私密/路径/同级仓泄露） |
| **Tier 1：本地快速门禁与 `pre-push`（Quick Gate）** | **`M2` 起启用，现支持智能自动分级**（`scripts/quick_gate.py`，本机 `.githooks/pre-push` 自动运行） | 每次改动的实现、审查修复与 push 前自检（低优先级静默运行） | `python -B scripts/quick_gate.py`（默认 `auto` 模式）依次静默串联：`check_docs.py` → `test_release.py` → `test_package.py` → `dotnet build Spawn.sln -c Release` → 离线网络绊线 `dotnet test Spawn.sln -c Release --no-build --blame-hang-timeout` → `git diff --check`。<br/>常规代码改动默认跳过 `Category=Installer`（`spawn-dev-test` 打包安装演练）并对 Python 工具套件使用 `--fast` 子集；**始终必跑 P0 `CleanHostArchitectureGateTests`、`MainWindow` 无头 STA 初始化、静态 Pack URI、`TypeScale`、`PlayerLanguage` 与 `ReleaseWorkflowGateTests`**。改动相对 `merge-base origin/main HEAD` 触及 `installer/`、`scripts/package.py`、`scripts/release.py`、`scripts/sign_update.cs`、`assets/icon*`、`release-keys/`、宿主 `.csproj`、`Directory.*.props`、`global.json` 或工作流时自动升级为全量。另支持 `--fast`（显式 Tier 1 快速）、`--inner`（内循环跳过 `Category=Installer` 与 `Category=SlowIntegration`）与 `--full`（整套交付门禁）。 |
| **Tier 2：PR / Push CI 必需门禁（`repository-quality`）** | **已启用并绑定 `main-protection` 规则集**（`.github/workflows/ci.yml`） | 每个 PR 与 `main` 推送 | 单一必需作业 `repository-quality`（**不设工作流级 `paths` 过滤**）：① 校验 DCO 签名；② 作业内 `scope` 步骤判定纯文档 PR（仅 `.md`、`docs/assets/*.{png,svg}`、`.github/ISSUE_TEMPLATE/*`、`docs/delivery/*.json`）时跳过 `.NET`/NSIS 步骤，仍强制执行 `check_docs.py` + `test_check_docs.py` + `test_workflows.py` + `git diff --check`；③ 非纯文档 PR 命中 NuGet `actions/cache`，依次运行 `test_release.py`、`test_package.py`、`dotnet restore`、`dotnet build -c Release --no-restore`、`dotnet test --no-build --filter "Category!=Installer" --verbosity minimal --blame-hang-timeout 60s`，随后在 `dotnet test` 之后缓存/获取固定 NSIS `3.13` 并执行 `package.py --check-nsis`（`-WX` 只编译校验，绝不在 PR CI 执行安装器）。 |
| **Tier 3：每周构建校验与整阶段交付门禁（Stage Gate）** | **已启用**（本地 `quick_gate.py --full` + 每周 `.github/workflows/release.yml` Option A） | 发布前、改到打包/安装/更新/签名链路时本地执行 `--full`；每周一 00:00 UTC 与手动 `workflow_dispatch` 运行 `Release Build Check` | 本地 `python -B scripts/quick_gate.py --full` 与每周 `release.yml` 活跃周完整运行：`dotnet list Spawn.sln package --vulnerable --include-transitive` 零已知漏洞审计 + 完整无过滤 `dotnet test`（含 `Category=Installer` 与 `Category=SlowIntegration`）+ 完整 `test_release.py` 与 `SPAWN_RUN_NSIS_RUNTIME_TESTS=1 test_package.py`（含隔离 NSIS 快捷方式重装测试）+ 签名自包含打包与 `spawn-test` 安装演练；`main` 本周无新提交的空闲周仅在 Linux 运行轻量 `audit` 作业（NuGet 漏洞审计 + `check_docs.py` + `git diff --check`）。 |

---

## 2. `scripts/check_docs.py` 机械门禁校验清单（已生效）

`scripts/check_docs.py` 仅使用 Python 3.12 标准库编写，无需安装任何第三方 pip 包（同时兼容本机 Windows PowerShell `python` 与 GitHub Actions Ubuntu/Windows runner），自动执行以下硬性检查：

1. **Gen-2 必需根入口与受控 `docs/` 子目录校验**：
   - 断言 `README.md`、`README.en.md`、`CHANGELOG.md`、`AGENTS.md`、`CLAUDE.md`（且内容严格等于 `@AGENTS.md`）、`CONTRIBUTING.md`、`DESIGN.md`、`REVIEW.md`、`SECURITY.md`、`LESSONS.md`、`LICENSE`、`THIRD-PARTY-NOTICES.txt`、`docs/README.md`、`docs/project-baseline.md`、`docs/governance/documentation-policy.md`、`docs/requirements/product-requirements.md`、`docs/engineering/delivery-plan.md`、`docs/delivery/traceability.json` 与 `scripts/check_docs.py` 全部存在；
   - 强制 `docs/` 仅允许使用受控白名单子目录（`assets`、`decisions`、`delivery`、`design`、`design-rules`、`dev-rules`、`engineering`、`evidence`、`governance`、`guides`、`modules`、`product-rules`、`reference`、`requirements`、`research`、`templates`），禁止重新引入已退役的手工 JSON 注册表；
   - 验证 `docs/` 与 `.github/` 下全部 JSON 文件语法合法。
2. **四项零依赖 CI 机械防漂移守卫**：
   - **工具链锁文件一致**：读取 `global.json` 锁定的 `.NET` 主版本（`.NET 11`），断言 `README.md` 与 `README.en.md` 精确匹配且无过时主版本引用；
   - **SQLite Schema 版本守卫**：解析 `src/Spawn.Core/SpawnDatabase.cs` 中的 `CurrentSchemaVersion`（当前 `6`），校验 `README.md`、`README.en.md` 与 `docs/design/data-model.md` 中的现行 `Schema vN` / `SQLite vN` / `CurrentSchemaVersion = N` 引用与代码一致；
   - **反幽灵依赖守卫**：核对 `Directory.Packages.props`，拦截 `README.md` / `README.en.md` 在非否定/非规划语境下肯定性宣称未安装的 `WPF-UI`、`Nodify` 或 `H.NotifyIcon`；
   - **双语 `README.md` ↔ `README.en.md` 对齐与 CE 合规守卫**：校验二级标题 `## ` 数量一致、顶部互链切换器、磁盘 `docs/assets/*` 图片集合完全一致、`README.en.md` 中所有纯中文 `docs/` 链接带 `(zh-CN)` 标记，并拦截 `README` 与用户指南中的外部 Cheat Engine 下载 URL。
3. **全仓 Markdown 相对路径链接与锚点校验**：
   - 剥离围栏代码块后解析所有内联链接 `[...](...)` 与图片引用（禁止使用不易追踪的参考式链接 `[text][ref]`）；
   - 断言所有仓库内相对路径使用正斜杠 `/`、不越界逃逸仓库根目录、目标文件真实存在，且带 `#anchor` 的标题/显式 `<a id="...">` 锚点在目标 Markdown 中真实可定位。
4. **需求与里程碑追溯一致性**：校验 `docs/delivery/traceability.json` 与 `docs/delivery/` 下全部现存阶段用例清单 `m[1-6]-stage-cases.json`（当前为 `m3-stage-cases.json`）中登记的需求编号、设计正本路径、模块规格路径、`AC-*` 验收编号（支持 `AC-12b` 形式的单字母后缀子项）与阶段验收用例引用真实有效、无悬空路径。
5. **公开卫生、敏感文件与跨项目零泄露扫描**：
   - 拦截任何误入工作区的数据库、密钥或证书文件（`.db`、`.sqlite`、`.sppk`、`.pfx`、`.p12`、`.key`、`.pem`、`.sec`、非示例 `.env`）；
   - 扫描全仓受管文本文件，硬性拦截个人机器绝对路径（如 Windows 用户目录盘符路径、个人代码盘绝对路径、Unix 用户主目录路径）、私钥/API Token 明文以及外部兄弟仓库名称或专属环境变量泄露。

---

## 3. `Spawn.Architecture.GateTests` PE 导入表零污染与打包隔离门禁（`M2` / `M3` 已启用）

<a id="iat-gate"></a>

`tests/Spawn.Architecture.GateTests` 与 `tests/Spawn.Core.UnitTests`（打包隔离用例）作为本地 `quick_gate.py` 与 GitHub Actions CI 的一票否决测试，强制执行四层静态与产物断言：

1. **MSBuild 工程引用图断言**：解析 `src/**/*.csproj`，断言 Clean Host 闭包（`Spawn.Host`、`Spawn.OverlayHost`、`Spawn.Contracts`、`Spawn.Core` 与 `Spawn.Modules.*` 含 `Spawn.Modules.Progress`）绝未直接或传递引用任何 `Spawn.*Worker` 工程及高敏 NuGet 包（`OpenCvSharp4`、`Sdcb.PaddleOCR`、`Iced`、`Maa.Framework`、`Nefarius.ViGEm.Client`）；`SharpCompress` 与 `AngleSharp` 仅允许被 `Spawn.Modules.Progress` 直接引用；全解决方案 `obj/project.assets.json` 不得出现 `Reloaded.*`、`SevenZipExtractor`、`SevenZipSharp`、`Keystone`、`Memory.dll` 等已判红包（[ADR-0006](../decisions/0006-m3-external-trainer-manager-elevation-and-ipc.md)）且零 `GPL`/`AGPL`/`LGPL` 传递依赖。
2. **Clean Host 编译产物二进制 `PEReader` IAT 符号黑名单断言**：使用 `.NET` 标准库 `System.Reflection.PortableExecutable.PEReader` 直接扫描构建产出的 `Spawn.Host`、`Spawn.OverlayHost`、`Spawn.Modules.Progress` 及其本地复制依赖程序集的原生导入表、延迟导入表与托管 P/Invoke 元数据，一旦检出以下任一高敏 Win32/NTAPI 符号立即判门禁失败：
   - 跨进程内存与执行：`ReadProcessMemory`、`WriteProcessMemory`、`VirtualAllocEx`、`VirtualProtectEx`、`CreateRemoteThread`、`CreateRemoteThreadEx`、`NtWriteVirtualMemory`、`NtReadVirtualMemory`、`QueueUserAPC`、`NtSuspendProcess`、`NtResumeProcess`；
   - 全局输入钩子与模拟注入：`SetWindowsHookExA`、`SetWindowsHookExW`、`SendInput`、`keybd_event`、`mouse_event`（此类输入动作仅允许存在于按需启停的隔离 `BlueprintWorker` / `TrainerWorker` 中，严禁存在于常驻 `Host` 或 `OverlayHost`！）。
3. **`Spawn.TrainerWorker`（`M3`）零跨进程内存 API 门禁**：`BinaryPeAudit_TrainerWorkerOutputClosure_ZeroCrossProcessMemoryOrDebugImports` 使用 `PEReader` 扫描 `Spawn.TrainerWorker.exe` / `Spawn.TrainerWorker.dll` 及其依赖，强制零跨进程内存读写、远程线程、调试与挂起符号（`ReadProcessMemory`、`WriteProcessMemory`、`NtReadVirtualMemory`、`NtWriteVirtualMemory`、`VirtualAllocEx`、`VirtualProtectEx`、`CreateRemoteThread*`、`QueueUserAPC*`、`DebugActiveProcess`、`NtSuspendProcess`、`SetThreadContext` 等），并扫描 `src/Spawn.TrainerWorker/**/*.cs` 断言零 `PROCESS_VM_*` / `PROCESS_CREATE_THREAD` / `PROCESS_ALL_ACCESS` 权限声明（仅保留作业对象、IOCP、无小键盘 `SendInput` 代理与只读查询）。
4. **`Workers\Trainer\` 打包目录隔离与合规物料门禁**：`scripts/package.py` 与 `installer/spawn.nsi` 将 `Spawn.TrainerWorker` 独立发布并打包至安装目录的 `Workers\Trainer\`，严禁将 `Spawn.TrainerWorker.*` 平铺至 Clean Host 安装根目录；`SingleInstanceAndPackageInstallerTests` 使用隔离身份 `spawn-dev-test --no-shortcuts --no-relaunch` 实测 `stage_app` 与隔离安装目录均满足 `Workers\Trainer\Spawn.TrainerWorker.exe` 就位、根目录零 `Spawn.TrainerWorker*` 泄漏、附带完整根 `THIRD-PARTY-NOTICES.txt` 且卸载只删本版本安装的文件（`RMDir /r` 只用于 `.retired`）、保留用户数据。

---

## 4. 测试与开发期命令前台无干扰（静音）硬约束

<a id="foreground-quiet"></a>

无论由人类开发者在本地运行，还是由 AI Agent 在后台执行构建、测试与门禁脚本，必须严格遵守**零前台打扰**纪律：

| 潜在干扰源 | 强制工程约束 |
| :--- | :--- |
| **命令行黑框闪烁** | `scripts/quick_gate.py` 与产品进程拉起子进程时必须显式设置 `CreateNoWindow = true` / `UseShellExecute = false`（Python `subprocess` 在 Windows 下附带 `CREATE_NO_WINDOW` 标志） |
| **抢夺窗口焦点或弹窗** | `tests/Spawn.Core.UnitTests` 全部在无头（Headless）纯内存与独立临时目录（`%TEMP%\spawn-tests-*`）执行，绝不读写 `%LOCALAPPDATA%\spawn` 或 `%LOCALAPPDATA%\spawn-dev`（安装包静默安装/卸载演练仅限使用独立身份 `spawn-dev-test` / `spawn-test`，且不触碰用户真实桌面与开始菜单），也绝不启动外部游戏 EXE 抢占用户桌面焦点；仅在请用户审核 PR 前于 PR 分支以及合并进 `main` 后按[开发版自动安装](development-workflow.md#dev-install-at-handoff)执行 `python -B scripts/package.py --install-dev` 静默驻留托盘 |
| **系统错误框与防火墙弹窗** | 门禁入口设置无错误弹窗模式；Named Pipe IPC 测试走本地唯一随机测试管道名，GOG Comet 协议测试严格仅绑定 `127.0.0.1` 随机空闲回环端口，严禁绑定 `0.0.0.0` 触发 Windows 防火墙弹窗 |
| **音频外放与系统提示音** | 测试期间严禁向物理扬声器播放成就解锁音效或触发终端响铃符 `\x07`；弹窗音效引擎在测试态或静音配置下保持 0 发声 |
| **自动打开外部应用** | 开发与测试命令严禁调用 `explorer.exe`、`Start-Process <url>` 或 `gh ... --web` 自动打开浏览器或资源管理器 |
| **CPU 满载拖慢前台** | `scripts/quick_gate.py` 默认以 `BELOW_NORMAL_PRIORITY_CLASS` 低优先级运行，子进程测试使用无窗口短命进程验证 Job Object IOCP 回调并即时清理，严禁遗留后台残留进程 |

<a id="timing-tests"></a>
### 时序敏感测试

测试在全量并行运行与 CI 机器繁忙时必须同样稳定。本节由 [LESSONS](../../LESSONS.md) 中出现 3 次的教训提升而来（旧记录 31、旧记录 90）：

- 等后台任务完成用显式就绪信号（返回的 `Task`、事件、`TaskCompletionSource`），不靠固定 `Task.Delay`；`WaitAsync` 的时限只防挂死，按 CI 最慢情况给足（数十秒），不当性能断言用。
- 同一结果有两条产生路径（例如手动扫描与文件监视器）时，不让它们在测试里赛跑：把不被测那条路径的防抖或轮询间隔调到远超测试时长，或只断言两条路径都成立的结果。
- 真正的性能断言单独运行，阈值放宽到能区分回归即可。

---

## 5. 每周构建校验工作流结构与供应链门禁（`ReleaseWorkflowGateTests`，`M3` 已启用）

<a id="release-workflow-gate"></a>

`tests/Spawn.Architecture.GateTests/ReleaseWorkflowGateTests.cs` 属于 `Spawn.Architecture.GateTests` 的常驻自动化门禁（随 `python -B scripts/quick_gate.py` 与 `dotnet test tests/Spawn.Architecture.GateTests -c Release --filter ReleaseWorkflow` 执行，对应 `M3-A-21`、[ADR-0007](../decisions/0007-weekly-release-and-signed-in-app-update.md) §3.2 与 [D-36](../decisions/confirmed-decisions.md#d-36)），仅使用 `.NET` BCL 解析 [`.github/workflows/release.yml`](../../.github/workflows/release.yml) 与 [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml)（**零新增 NuGet 依赖**），强制校验以下不可退化红线：

1. **命名、触发与并发红线**：断言 `name: Release Build Check`；`on:` 仅包含 `schedule`（`cron: "0 0 * * 1"`）与无参数 `workflow_dispatch:`（断言无 `inputs` 且无 `publish` 输入，严禁出现 `push` / `pull_request` / `pull_request_target`）；顶层必须显式声明空权限 `permissions: {}`；`concurrency` 必须锁定 `group: release-build-check` 且 `cancel-in-progress: false`。
2. **Option A 四任务图、`HEAD` 变更门控与全只读权限边界**：断言任务集合严格为 `plan`（`ubuntu-24.04`）→ `audit`（`ubuntu-24.04`，`needs: plan`，空闲周 `run_heavy != 'true'`）| `check`（`windows-2025`，`needs: plan`，活跃周或手动触发 `run_heavy == 'true'`）→ `build`（`windows-2025`，`needs: [plan, check]`，活跃周或手动触发 `run_heavy == 'true'` 且绑定 `environment: release`），四者均强制守卫 `github.ref == 'refs/heads/main'` 且绝不使用 `needs.plan.outputs.release`；`plan` 通过 GitHub API 比对 `main` 最近一次成功运行的 `head_sha`（排除当前 `GITHUB_RUN_ID`，`workflow_dispatch` 强制 `run_heavy=true`，空历史或 API 失败 fail-open 为 `run_heavy=true`）；严禁存在 `publish` 任务，`plan` 严格仅声明 `contents: read` + `actions: read`，`audit`/`check`/`build` 严格仅声明 `contents: read`，全文件零任何 `write` 权限。
3. **Actions 40 位 SHA 钉扎与缓存边界**：断言工作流全部第三方 `uses:` 均钉扎完整 40 位小写十六进制提交 SHA 且在 [`.github/actions-policy.json`](../../.github/actions-policy.json) 白名单内（`actions/checkout`、`actions/setup-dotnet` 与 `actions/cache` 与 [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) 完全同步，`actions/upload-artifact` 使用经核验的钉扎提交 SHA）；所有 `actions/checkout` 均禁用 `persist-credentials: false`；断言工作流内绝不使用 `actions/download-artifact`；`audit`/`check`/`build` 均接入 NuGet 缓存，`check`/`build` 接入 NSIS 3.13 缓存。
4. **测试隔离、漏洞审计、工具链钉扎、签名 Secret 与 7 天产物留存边界**：
   - `audit` 任务（空闲周 Linux）执行 `dotnet restore Spawn.sln -p:EnableWindowsTargeting=true`、`dotnet list Spawn.sln package --vulnerable --include-transitive --format json`、`check_docs.py` 与 `git diff --check`；
   - `check` 任务（活跃周 Windows）覆盖 NuGet/NSIS 缓存与预还原、`--vulnerable` 漏洞审计、`dotnet build Spawn.sln -c Release`、带临时目录隔离 + 静音无头标志 + 离线网络绊线（`http://127.0.0.1:9`）的无过滤全量 `dotnet test`（含 `Category=Installer`）、`scripts/test_release.py`、`SPAWN_RUN_NSIS_RUNTIME_TESTS=1 scripts/test_package.py`、`scripts/check_docs.py` 与 `git diff --check`；
   - `build` 任务不得另装或指定安装器编译器（工作流里不出现 `SPAWN_MAKENSIS_PATH` 与 Inno Setup）；`scripts/package.py` 必须钉扎官方 `nsis-3.13.zip` 的地址与 64 位 SHA-256 并在使用前核对，`installer/spawn.nsi` 拒绝 3.13 以外的 NSIS；
   - `UPDATE_SIGNING_KEY_PEM` 严禁出现在 `build` 之外，必须在 `try { ... } finally { ... Remove-Item ... -Force }` 中落盘至 `RUNNER_TEMP` 随机路径、严禁回显并执行 `scripts/release.py --build --version`，随后运行隔离 `spawn-test` 安装演练（`scripts/release.py --drill-install --version`）并保留 7 天 `actions/upload-artifact`（`retention-days: 7`、`if-no-files-found: error`、`overwrite: true` 与完整 8 件 `dist/spawn/` 产物）。
5. **只读无自动发布与 PR CI 卫生红线**：断言 `release.yml` 绝不出现 `publish` 任务、`actions/download-artifact`、`gh release`、`RELEASE_PUBLISH`、`contents: write`、`write-all`、`needs.plan.outputs.release` 或 `inputs.publish`；断言 `ci.yml` 无工作流级 `paths:` / `paths-ignore:` 过滤、作业内 `docs_only` 快路径不跳过 `check_docs.py`、NuGet 缓存位于 `dotnet restore` 之前、NSIS 缓存与 `--check-nsis` 严格位于 `dotnet test` 之后且绝不执行 `--install`；并断言 `.github/PULL_REQUEST_TEMPLATE.md` 使用纯 `- ` 列表且零 `- [ ]` 任务复选框。
6. **诚实 `not-run` 边界**：本地与 PR 门禁验证工作流结构与安全边界；真实 GitHub Actions `workflow_dispatch` 与每周一定时运行依赖 旧记录 9（`release` 环境与签名 Secret；Artifact Actions 白名单已于 2026-11-24 放行）完成（`M3-M-03`），完成前一律如实记录为 `not-run`。

---

## 6. 界面字阶与文字对比度门禁（`TypeScaleAndReadabilityGateTests`）

<a id="readability-gate"></a>

`tests/Spawn.Architecture.GateTests/TypeScaleAndReadabilityGateTests.cs` 随快速门禁运行（[D-37](../decisions/confirmed-decisions.md#d-37)、[UI 设计规范 §1.3](../design-rules/DESIGN.md#typography)）：

1. `src/Spawn.Host` 的 XAML 不得出现字面字号（`FontSize="13"` 或样式 `Setter` 字面值），只能引用 `FontSizeDisplay` / `Title` / `Section` / `Body` / `Caption` / `Meta` 六个资源；C# 不得写字面 `FontSize = 13`，只能用 `Helpers/TypeScale`。
2. `Themes/Controls.xaml` 中六个字号资源与 `TypeScale` 常量一一相等，`Caption` 不小于 `13`。
3. 浅色与深色主题的主文字、次要文字、弱提示文字在主面板、侧栏、图标栏与次级提示块底色上的对比度均 `≥ 4.5:1`，且次要文字强于弱提示文字。
4. 「显示技术细节」开关默认关闭、持久化到 `ui.show_technical_details` 并同步到 `UiPreferences`。
5. `PlayerLanguageGateTests`：`src/Spawn.Host` XAML 默认可见的 `Text` / `Content` / `ToolTip` / `Header` / `Title` 字面量不得含[术语表](../design-rules/ui-copy-and-glossary.md#glossary)「默认界面不再使用」列里的词与内部代号（`Tier`、`SHA-256`、`SPPK` 等），只能放在 `helpers:TechnicalDetail.Only` 元素内（悬停提示可用 `TechnicalDetail.ToolTipOnly`）；修改器首次来源确认文案同样不得含程序员用语。
