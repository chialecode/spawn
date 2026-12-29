# SPAWN 开发与贡献指南

AI Agent 与程序员遵循同一套规则：开工前先读 [AGENTS.md](AGENTS.md)、[项目关键事实](docs/project-baseline.md) 与[开发流程](docs/dev-rules/development-workflow.md)。进行中的工作见[工作记录](docs/dev-rules/worklog.md)。

---

## 1. 开发环境要求

SPAWN 面向 **Windows 10 (21H1, Build 19043+) / Windows 11 x64** 开发与运行。完整工具链、版本矩阵与可选验证外设详见 [技术选型与开发环境清单](docs/engineering/technology-selection.md)。

| 组件类别 | 版本要求 | 用途说明 | 快速安装命令（`winget`） |
| :--- | :--- | :--- | :--- |
| **Python 3** | `3.12+`（仅标准库） | 运行 `scripts/check_docs.py`、`scripts/quick_gate.py` 等自动化工程门禁脚本 | `winget install --id Python.Python.3.12 --source winget` |
| **.NET 11 SDK** | `11.0.100+`（`global.json` 启用 `latestMajor` 向前滚动，内置 Windows Desktop Runtime） | 编译 `Spawn.sln`（`net11.0` / `net11.0-windows`、WPF、`NamedPipeJsonRpc`、CsWin32 Source Generator、xUnit 门禁） | `winget install --id Microsoft.DotNet.SDK.11 --exact --source winget` |
| **Windows SDK & IDE / Build Tools** | `10.0.26100.0+` / VS Code + C# Dev Kit（或 VS 2026 `18.12+` / Build Tools `18`） | Win32 / DirectComposition / WASAPI 元数据、原生互操作调试与打包支持（Visual Studio 2022 不支持 `.NET 11`） | 通过 Visual Studio Installer 勾选“.NET 桌面开发”或使用 VS Code + C# Dev Kit |
| **Git** | Git `2.45+` | 本地版本管理 | `winget install Git.Git` |

> [!NOTE]
> 源码运行与测试默认走开发通道（数据根目录 `%LOCALAPPDATA%\spawn-dev` 或显式设置环境变量 `$env:SPAWN_DATA_DIR = ".local/dev-data"`），与正式版 `%LOCALAPPDATA%\spawn` 完全物理隔离。

---

## 2. 最小开发与交付闭环

1. 阅读[本地工作记录](docs/dev-rules/worklog.md)，对照需求确认本次目标和可复现的验收场景。
2. **开源先行**：新增通用能力前按 [开源与架构规则](docs/dev-rules/architecture-and-open-source.md) 核查成熟活跃且兼容 `MIT` 的开源方案；上游限制记入[上游事项台账](docs/decisions/open-questions.md)。
3. **边界内实现**：严守 `Spawn.sln` 项目引用方向（见 [仓库地图](docs/dev-rules/repo-map.md)），绝不将内存修改、输入注入或机器视觉依赖引入 `Spawn.Host` 或 `Spawn.OverlayHost`。公共契约、SQLite Schema 或行为变更必须同轮同步对应文档与 `docs/delivery/traceability.json`。
4. **本地门禁与自检**：运行下述质量门禁并对照 [REVIEW.md](REVIEW.md) 逐项自查；未执行的实机或外部环境检查诚实记录为 `not-run`。
5. **本地整合** 按[开发流程](docs/dev-rules/development-workflow.md#change-loop)复核变更、验证证据与交付条件。

---

## 3. 分支、DCO 签名与提交规范

完整规则见 [Git 工作流规范](docs/dev-rules/git-workflow.md)：

- **不可变根提交**：`main` 分支第一提交 `初始化节点` 为不可变锚点，严禁改写。
- **分支与提交** 从本机 `local` 开始，使用 Conventional Commits。
- **强制 DCO 签名**：所有提交必须包含与提交者身份一致的 `Signed-off-by` 尾注（使用 `-s` 参数）；`main-protection` 规则集要求 PR 仅允许 Squash 合并（使用 `PR_TITLE` 与 `PR_BODY`），仓库开启了网页提交签名要求，squash 合并时 GitHub 会给合并提交补上 `Signed-off-by`，PR 正文不用手写。
- **精确暂存**：一律使用 `git add -u` 或显式文件相对路径暂存，严禁使用 `git add .`。

---

## 4. 验证门禁命令

| 适用时机 | 执行命令 | 门禁职责说明 |
| :--- | :--- | :--- |
| **文档与卫生门禁（每次必跑）** | `python -B scripts/check_docs.py`<br/>`git diff --check` | 校验 Gen-2 必需治理文件与受控 `docs/` 目录、相对链接与锚点、四项新鲜度守卫（工具链/Schema/反幽灵依赖/双语 README 对齐）、拦截本机绝对路径与外部兄弟项目名泄露、校验空白与行尾规范 |
| **日常快速门禁（Tier 1 / pre-push）** | `python -B scripts/quick_gate.py`（执行一次 `git config --local core.hooksPath .githooks` 后，`git push` 前自动运行；另提供 `--fast`、`--inner` 与 `--full`） | 静默低优先级串联文档治理检查、Python 打包/发布单测、Release 编译、离线网络绊线 `dotnet test`（必跑 P0 `PEReader` IAT 与 `MainWindow` STA 初始化；常规改动默认跳过 `Category=Installer` 与重型脚本 E2E，改动触及打包/资源/宿主 `.csproj`/发布签名路径时相对 `merge-base origin/main HEAD` 自动升级为全量）与 `git diff --check` |
| **整套交付门禁（Tier 2/3，发布前或改到打包、安装、更新、签名与发布链路时）** | `python -B scripts/quick_gate.py --full`<br/>`dotnet list Spawn.sln package --vulnerable --include-transitive` | 全量构建零警告、全量 Python 测试（含 NSIS 编译与隔离重装）、全量 `Spawn.sln` 测试（含 `Category=Installer` `spawn-dev-test` 打包隔离演练与 `Category=SlowIntegration`）、`PEReader` IAT 审计及零已知漏洞 / 零 Copyleft 传递依赖核查 |

---

## 5. 变更材料模板与开源许可

- 按变更规模按需选用 [文档模板](docs/templates/README.md)：跨模块方案使用 [变更提案](docs/templates/change-proposal.md)，长期架构取舍使用 [ADR 模板](docs/templates/decision-record.md)，新增业务子域使用 [模块规格模板](docs/templates/module-spec.md)。
- 本仓库自有代码与文档采用 [MIT License](LICENSE) 授权。提交代码或文档即代表贡献者确认其原创内容符合 DCO 声明并同意按 MIT 协议分发。
- 敏感问题按[安全说明](SECURITY.md)私密报告。
