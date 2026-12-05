# 质量门禁、两级验证与前台静音规范

本规范定义 SPAWN 从文档治理到 `.NET 10 (LTS)` 原生 C# 工程落地的自动化质量门禁体系。核心铁律：**只报告真实执行过的检查结果；缺环境、缺硬件或尚未建立的检查必须诚实标记为 `not-run`，绝不伪造或推导为 `passed`**。

---

## 1. 两级门禁体系设计（`M1`~`M2` 已启用与后续演进）

<a id="gate-tiers"></a>

为兼顾日常高频编码迭代的极速反馈与阶段交付时的严苛安全把关，SPAWN 实行**快速门禁 + 整阶段交付门禁**两级分层：

| 门禁层级 | 当前状态 | 触发运行场景 | 核心执行命令与检查内容 |
| :--- | :--- | :--- | :--- |
| **Level 0：文档与公开卫生门禁** | **`M1` 起已启用并强制执行**（本地必跑 + GitHub Actions 必需检查 `repository-quality`） | 任何 `.md` / `.json` / `.github` 修改、每次 `git commit` 前及所有 PR | `python -B scripts/check_docs.py`<br/>`git diff --check`<br/>（Python 3.12+ 标准库零依赖，`< 3s` 完成全仓校验） |
| **Level 1：日常快速门禁（Quick Gate）** | **`M2` 起已启用并强制执行**（`scripts/quick_gate.py`，本机 pre-push hook 自动运行；CI 的 `repository-quality` 跑同样的文档检查、发布与打包工具单元测试、Release 构建与全量测试，另查 DCO 与 `installer/spawn.nsi` 全身份 `-WX` 只编译检查且不在 CI 运行安装器） | 每次改动的实现、审查修复与提交前自检（低优先级静默运行，耗时 `5 分钟内`） | `python -B scripts/quick_gate.py` 依次静默串联：`check_docs.py` → `test_release.py`（发布工具离线单元测试，含 `sign_update.cs` 签名往返）→ `test_package.py`（NSIS 打包与开发版自动安装离线单元测试）→ `dotnet build Spawn.sln -c Release` → `dotnet test Spawn.sln -c Release --no-build`（覆盖全部 4 个测试工程：`Spawn.Architecture.GateTests`、`Spawn.Core.UnitTests`、`Spawn.Modules.Progress.UnitTests`、`Spawn.TrainerWorker.UnitTests`，含 `PEReader` IAT 审计与 `spawn-dev-test` 打包隔离演练；测试步骤将 `HTTP(S)_PROXY` 指向本地死端口作为离线网络绊线，**测试一律禁止访问真实网络**，外部 HTTP 一律用进程内假 `HttpMessageHandler`）→ `git diff --check`；子进程输出按 UTF-8 优先、本机代码页回退解码，兼容 GBK 控制台 |
| **Level 2：整阶段完整交付门禁（Stage Gate）** | **`M2` 起已启用并随 `M3`~`M6` 扩充** | 发布前，以及改到打包、安装、更新、签名或发布链路时，在同一源码指纹下完整执行 | Release 全量干净构建 + `Spawn.Architecture.GateTests` 真实二进制 `PEReader` IAT 全表扫描 + `Spawn.Core.UnitTests` 全流派离线模拟器/GOG Comet/原生存档/进程追踪/IPC 确定性测试（`M3`~`M6` 递增扩充 `FastCDC`、WAL 断电恢复、Junction 防误删、DAG 与蓝图 VM 测试）+ NuGet 7 天冷却与已知漏洞审计（`dotnet list package --vulnerable`） |

---

## 2. `scripts/check_docs.py` 机械门禁校验清单（已生效）

`scripts/check_docs.py` 仅使用 Python 3.12 标准库编写，无需安装任何第三方 pip 包（同时兼容本机 Windows PowerShell `python` 与 GitHub Actions Ubuntu/Windows runner），自动执行以下硬性检查：

1. **必需根入口与治理文件齐全性**：断言 `README.md`、`AGENTS.md`、`CLAUDE.md`（且内容严格等于 `@AGENTS.md`）、`CONTRIBUTING.md`、`DESIGN.md`、`REVIEW.md`、`SECURITY.md`、`LESSONS.md`、`LICENSE`、`docs/README.md`、`docs/project-baseline.md`、`docs/governance/documentation-policy.md`、`docs/governance/document-registry.json` 全部存在。
2. **文档注册表双向无遗漏对齐**：
   - 校验 `docs/governance/document-registry.json` 结构合法（`schemaVersion == 1`、`currentStage` 属于 `M1`~`M6`、无过期 `retireAfter` 滞留文档）；
   - 校验每条记录包含合法的 `path`、`kind`、`status`、`owner`、`scope`、`reviewed`（`YYYY-MM-DD`）、`basis`，且磁盘文件真实存在；
   - 反向扫描全仓所有自有 `.md` 文档（根级、`.github/`、`docs/`）与受管 `.json` 文档（`.github/*.json`、`docs/**/*.json`），任何未登记或重复登记的文件立即报错失败。
3. **全仓 Markdown 相对路径链接与锚点校验**：
   - 剥离围栏代码块后解析所有内联链接 `[...](...)` 与图片引用（禁止使用不易追踪的参考式链接 `[text][ref]`）；
   - 断言所有仓库内相对路径使用正斜杠 `/`、不越界逃逸仓库根目录、目标文件真实存在，且带 `#anchor` 的标题/显式 `<a id="...">` 锚点在目标 Markdown 中真实可定位。
4. **需求与里程碑追溯一致性**：校验 `docs/delivery/traceability.json` 与当前阶段用例清单 `docs/delivery/<currentStage>-stage-cases.json`（`M3` 为 `m3-stage-cases.json`）中登记的需求编号、设计正本路径、模块规格路径、`AC-*` 验收编号（支持 `AC-12b` 形式的单字母后缀子项）与阶段验收用例引用真实有效、无悬空路径。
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

测试在全量并行运行与 CI 机器繁忙时必须同样稳定。本节由 [LESSONS](../../LESSONS.md) 中出现 3 次的教训提升而来（[#31](https://github.com/chialecode/spawn/issues/31)、[#90](https://github.com/chialecode/spawn/issues/90)）：

- 等后台任务完成用显式就绪信号（返回的 `Task`、事件、`TaskCompletionSource`），不靠固定 `Task.Delay`；`WaitAsync` 的时限只防挂死，按 CI 最慢情况给足（数十秒），不当性能断言用。
- 同一结果有两条产生路径（例如手动扫描与文件监视器）时，不让它们在测试里赛跑：把不被测那条路径的防抖或轮询间隔调到远超测试时长，或只断言两条路径都成立的结果。
- 真正的性能断言单独运行，阈值放宽到能区分回归即可。

---

## 5. 每周构建校验工作流结构与供应链门禁（`ReleaseWorkflowGateTests`，`M3` 已启用）

<a id="release-workflow-gate"></a>

`tests/Spawn.Architecture.GateTests/ReleaseWorkflowGateTests.cs` 属于 `Spawn.Architecture.GateTests` 的常驻自动化门禁（随 `python -B scripts/quick_gate.py` 与 `dotnet test tests/Spawn.Architecture.GateTests -c Release --filter ReleaseWorkflow` 执行，对应 `M3-A-21`、[ADR-0007](../decisions/0007-weekly-release-and-signed-in-app-update.md) §3.2 与 [D-36](../decisions/confirmed-decisions.md#d-36)），仅使用 `.NET 10` BCL 解析 [`.github/workflows/release.yml`](../../.github/workflows/release.yml)（**零新增 NuGet 依赖**），强制校验以下不可退化红线：

1. **命名、触发与并发红线**：断言 `name: Release Build Check`；`on:` 仅包含 `schedule`（`cron: "0 0 * * 1"`）与无参数 `workflow_dispatch:`（断言无 `inputs` 且无 `publish` 输入，严禁出现 `push` / `pull_request` / `pull_request_target`）；顶层必须显式声明空权限 `permissions: {}`；`concurrency` 必须锁定 `group: release-build-check` 且 `cancel-in-progress: false`。
2. **三任务链、无条件每周运行与全只读权限边界**：断言任务集合严格为 `plan`（`ubuntu-24.04`）→ `check`（`windows-2025`，`needs: plan`）→ `build`（`windows-2025`，`needs: [plan, check]` 且绑定 `environment: release`），三者均强制声明 `if: github.ref == 'refs/heads/main'` 且移除 `needs.plan.outputs.release == 'true'` 跳过条件（每周一无条件执行）；严禁存在 `publish` 任务，全部任务严格仅声明 `contents: read`，全文件零任何 `write` 权限。
3. **Actions 40 位 SHA 钉扎与凭据边界**：断言工作流全部第三方 `uses:` 均钉扎完整 40 位小写十六进制提交 SHA 且在 [`.github/actions-policy.json`](../../.github/actions-policy.json) 白名单内（`actions/checkout` 与 `actions/setup-dotnet` 与 [`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) 完全同步，`actions/upload-artifact` 使用经 7 天冷却期核验的提交 SHA）；所有 `actions/checkout` 均禁用 `persist-credentials: false`；断言工作流内绝不使用 `actions/download-artifact`。
4. **测试隔离、工具链钉扎、签名 Secret 与 7 天产物留存边界**：
   - `check` 任务必须覆盖 `dotnet restore`、`dotnet build Spawn.sln -c Release`、带临时目录隔离 + 静音无头标志 + 离线网络绊线（`http://127.0.0.1:9`）的全量 `dotnet test`，以及 `scripts/test_release.py`、`scripts/test_package.py`、`scripts/check_docs.py` 与 `git diff --check`；
   - `build` 任务不得另装或指定安装器编译器（工作流里不出现 `SPAWN_MAKENSIS_PATH` 与 Inno Setup）；`scripts/package.py` 必须钉扎官方 `nsis-3.13.zip` 的地址与 64 位 SHA-256 并在使用前核对，`installer/spawn.nsi` 拒绝 3.13 以外的 NSIS；
   - `UPDATE_SIGNING_KEY_PEM` 严禁出现在 `build` 之外，必须在 `try { ... } finally { ... Remove-Item ... -Force }` 中落盘至 `RUNNER_TEMP` 随机路径、严禁回显并执行 `scripts/release.py --build --version`，随后运行隔离 `spawn-test` 安装演练（`scripts/release.py --drill-install --version`）并保留 7 天 `actions/upload-artifact`（`retention-days: 7`、`if-no-files-found: error`、`overwrite: true` 与完整 8 件 `dist/spawn/` 产物）。
5. **只读无自动发布红线**：断言工作流内绝不出现 `publish` 任务、`actions/download-artifact`、`gh release`、`RELEASE_PUBLISH`、`contents: write`、`write-all`、`needs.plan.outputs.release` 或 `inputs.publish`；构建产物校验与清单验签由 `scripts/release.py --build` 在构建阶段闭环完成。
6. **诚实 `not-run` 边界**：本地与 PR 门禁验证工作流结构与安全边界；真实 GitHub Actions `workflow_dispatch` 与每周一定时运行依赖 [#9](https://github.com/chialecode/spawn/issues/9)（`release` 环境与签名 Secret；Artifact Actions 白名单已于 2026-11-24 放行）完成（`M3-M-03`），完成前一律如实记录为 `not-run`。

---

## 6. 界面字阶与文字对比度门禁（`TypeScaleAndReadabilityGateTests`）

<a id="readability-gate"></a>

`tests/Spawn.Architecture.GateTests/TypeScaleAndReadabilityGateTests.cs` 随快速门禁运行（[D-37](../decisions/confirmed-decisions.md#d-37)、[UI 设计规范 §1.3](../design-rules/DESIGN.md#typography)）：

1. `src/Spawn.Host` 的 XAML 不得出现字面字号（`FontSize="13"` 或样式 `Setter` 字面值），只能引用 `FontSizeDisplay` / `Title` / `Section` / `Body` / `Caption` / `Meta` 六个资源；C# 不得写字面 `FontSize = 13`，只能用 `Helpers/TypeScale`。
2. `Themes/Controls.xaml` 中六个字号资源与 `TypeScale` 常量一一相等，`Caption` 不小于 `13`。
3. 浅色与深色主题的主文字、次要文字、弱提示文字在主面板、侧栏、图标栏与次级提示块底色上的对比度均 `≥ 4.5:1`，且次要文字强于弱提示文字。
4. 「显示技术细节」开关默认关闭、持久化到 `ui.show_technical_details` 并同步到 `UiPreferences`。
5. `PlayerLanguageGateTests`：`src/Spawn.Host` XAML 默认可见的 `Text` / `Content` / `ToolTip` / `Header` / `Title` 字面量不得含[术语表](../design-rules/ui-copy-and-glossary.md#glossary)「默认界面不再使用」列里的词与内部代号（`Tier`、`SHA-256`、`SPPK` 等），只能放在 `helpers:TechnicalDetail.Only` 元素内（悬停提示可用 `TechnicalDetail.ToolTipOnly`）；修改器首次来源确认文案同样不得含程序员用语。
