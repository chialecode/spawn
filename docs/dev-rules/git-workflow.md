# Git 工作流与远端规则

本文件约束 SPAWN 仓库的分支与提交、DCO、远端授权与仓库设置。流程（issue → 小 PR → CI 与独立审查 → 合并）见[开发流程](development-workflow.md#change-loop)。远端仓库为 `spawn`。

## 1. 第一提交与 `main` 保护

- **第一提交**：`初始化节点`（`chore: initialize repository with empty README`，0 字节 `README.md`，带 DCO 签名）永久保留，不改写；已推送到 `main` 的历史一律不 `amend`、`rebase` 或强推。
- **规则集 `main-protection`**（镜像 [`.github/rulesets/main.json`](../../.github/rulesets/main.json)，无绕过名单）：禁止删除与非快进推送，线性历史，`main` 只经 PR 写入，只允许 squash 合并，所有讨论必须解决；必需检查只有一个 `repository-quality`（[`.github/workflows/ci.yml`](../../.github/workflows/ci.yml)：DCO 签名、作业内纯文档快路径判定、文档与公开卫生、命中 NuGet 缓存的 Windows `.NET 11` Release 构建与非安装器测试，以及缓存固定 NSIS `3.13` 后的 `installer/spawn.nsi` 全身份 `-WX` 只编译检查；不设工作流级路径过滤，纯文档 PR 也正常产出绿灯）。
- **仓库入口**：开启 Issues（只允许协作者创建）与 Discussions，关闭 Wiki 与 Projects；PR 仅协作者可创建；允许自动合并与更新分支，合并后删除分支；网页提交要求 DCO 签名；来自 fork 的 PR 运行 workflow 前须维护者批准；安全问题走私密漏洞报告。远端设置的镜像是 [repository-settings.json](../../.github/repository-settings.json)、[rulesets/main.json](../../.github/rulesets/main.json) 与 [actions-policy.json](../../.github/actions-policy.json)，以 GitHub 实际回读为准，改远端设置时同步更新镜像；其中 `issue_creation_policy` 与 `pull_request_creation_policy` 的 REST 接口不返回，用 GraphQL 仓库字段 `issueCreationPolicy` / `pullRequestCreationPolicy` 核对。

<a id="single-stage-commit"></a>
<a id="dco"></a>
## 2. 分支、提交与 DCO

1. **分支**：从最新 `main` 切 `<type>/<issue号>-<简短描述>`（如 `fix/42-tray-restore`）；一个分支只做一个 issue。
2. **提交**：Conventional Commits，每个提交带与作者身份一致的 `Signed-off-by`（`git commit -s`）；推送前可用下面的命令核对。PR 合并时 squash 成一个提交，分支里提交几次都可以；PR 推送后的修复追加新提交，不强推改写。

```powershell
git log --format="%H | %s | %(trailers:key=Signed-off-by,valueonly)" origin/main..HEAD
```

3. **本机 pre-push 门禁**：每个克隆执行一次 `git config --local core.hooksPath .githooks`，之后每次 `git push` 前自动跑快速门禁 `python -B scripts/quick_gate.py`。确需跳过时用 `git push --no-verify`，并在 PR 里写明原因；hook 不代替远端规则集。
4. **暂存**：先跑 `python -B scripts/quick_gate.py`；用 `git status --short` 核对，再用 `git add -u` 或显式路径暂存，不用 `git add .`、`git add -A` 或 `git clean -fdx`，防止误吞 `.local/`、`bin/`、`obj/`、数据库或他人临时文件。

<a id="remote-auth"></a>
<a id="github-hygiene"></a>
## 3. 远端授权与 GitHub 使用

| 动作 | 规则 |
| :--- | :--- |
| push 分支、建 PR、更新 PR | 长期授权，Agent 直接做 |
| 合并低风险 PR | CI 与独立审查通过后由 Agent 用 `gh pr merge <号> --squash --match-head-commit <头提交>` 合并 |
| 合并[高风险](development-workflow.md#high-risk) PR | 用户合并 |
| 发布正式版、改远端设置与规则集、签名密钥、改写已推送历史 | 用户对具体动作授权（改写时用指定旧 SHA 的 `--force-with-lease`） |

- **Actions**：只允许镜像 [`.github/actions-policy.json`](../../.github/actions-policy.json) 列出的官方 action（`checkout`、`setup-dotnet`、`upload-artifact`、`download-artifact`、`cache`），远端强制固定完整 40 位 SHA 并注明版本；token 默认只读。
- **Dependabot**（[`.github/dependabot.yml`](../../.github/dependabot.yml)）：每日检查 NuGet 与 GitHub Actions 新版本（无发布后等待期），版本更新 PR 可随时尽快处理或并入[每周维护](development-workflow.md#weekly)，NuGet 兼容更新按低风险，主版本与 Actions 更新按高风险；安全修复随时尽快处理。

<a id="github-requests"></a>
### 3.1 GitHub 请求频率

`gh` 命令、GitHub API、网页操作，以及对 GitHub 远端的 `git fetch`、`pull`、`push`，都记在同一个 GitHub 账号上，所有仓库、所有 Agent 共用。为降低被 GitHub 限流、标记或暂停的风险，按下面执行：

- **串行**：同一时间只发一个 GitHub 请求；不并行调用，不用 `&`、`xargs -P` 或并行工具调用批量发。
- **写操作有间隔、有上限**：建、改、关 issue 或 PR，评论、打标签、合并、重跑 CI、发版都算写操作。相邻两次至少间隔 10 秒，一个任务累计不超过 20 次；一次要处理 10 个以上 issue 或 PR 的批量整理，先征得用户同意再分批做。不自动循环开关 PR、刷标签或发相同评论。
- **不轮询**：不运行 `gh pr checks --watch`、`gh run watch` 等长挂命令，不写循环查询，不建定时查询 GitHub 的任务。查同一个 PR 的 CI 状态，相邻至少间隔 5 分钟，等待期间先做别的事；超过 1 小时仍没有结果，停止查询并告知用户。
- **读请求合并、复用**：一次 `--json` 取齐所需字段；本地 Git 或已有输出里有的信息不再查远端；列表查询加 `--limit`，不用 `--paginate` 遍历全部 issue、PR 或 Actions 记录。
- **Git 远端**：`git fetch`、`pull` 只在开工、合并前、合并后按需各做一次；本地验证完再一次性 push 有效进展，不循环 fetch 或 push，不为每个小改动单独 push。
- **出错即停**：遇到 403、429、`rate limit`、`secondary rate limit`、`abuse`，或账号被标记、暂停的提示，立即停止全部 GitHub 请求，不自动重试，不换账号或令牌绕过，把发生时间和错误信息报告给用户。

## 4. 正式版每周构建校验流水线（`release.yml`）

<a id="weekly-release"></a>

依据 [ADR-0007](../decisions/0007-weekly-release-and-signed-in-app-update.md) §3.2 与 [D-36](../decisions/confirmed-decisions.md#d-36)，SPAWN 正式版（`spawn` 通道）通过只读工作流 [`.github/workflows/release.yml`](../../.github/workflows/release.yml)（`Release Build Check`，Option A `HEAD` 变更门控）每周一执行校验：活跃周或手动触发时完整执行 Windows 校验、签名构建与隔离安装演练并留存 7 天产物，空闲周仅在 Linux 运行轻量漏洞与文档审计，**绝不自动创建 GitHub Release 或打 `v*` 标签**：

1. **严格触发、并发与只读边界**：
   - 仅允许 `schedule`（`0 0 * * 1`，每周一 00:00 UTC / 北京时间 08:00）与无参数手动 `workflow_dispatch:`（无 `inputs` / 无 `publish` 开关）触发；**严禁**配置 `push`、`pull_request` 或 `pull_request_target` 触发。
   - 顶层 `permissions: {}` 显式置空；`plan` 仅持 `permissions: { contents: read, actions: read }`，`audit`/`check`/`build` 仅持 `permissions: { contents: read }`，全文件零任何 `write` 权限；顶层 `concurrency` 固定为 `group: release-build-check` 且 `cancel-in-progress: false`，避免正在运行的每周校验被打断。
2. **Option A 四任务只读流水线（全部守卫 `refs/heads/main`）**：
   - **`plan`（`ubuntu-24.04`，`if: github.ref == 'refs/heads/main'`，`contents: read` + `actions: read`）**：拉取完整历史与标签（`fetch-depth: 0`、`persist-credentials: false`），执行 `python3 -B scripts/release.py --plan` 计算版本号，并通过 GitHub REST API 比对 `github.sha` 与 `main` 上最近一次成功运行的 `head_sha`（排除当前 `GITHUB_RUN_ID`；`workflow_dispatch` 始终输出 `run_heavy=true`，空历史或 API 失败 fail-open 为 `run_heavy=true`）。
   - **`audit`（`ubuntu-24.04`，`needs: plan`，`if: github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy != 'true'`，`contents: read`）**：空闲周轻量审计，命中 NuGet 缓存并设置 `EnableWindowsTargeting=true`，运行 `dotnet restore Spawn.sln -p:EnableWindowsTargeting=true`、`dotnet list Spawn.sln package --vulnerable --include-transitive --format json`、`python3 -B scripts/check_docs.py` 与 `git diff --check`，跳过 Windows `check`/`build`。
   - **`check`（`windows-2025`，`needs: plan`，`if: github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'`，`contents: read`，`CI=true`）**：活跃周或手动触发全量 Windows 门禁，接入 NuGet 与固定 NSIS `3.13` 缓存，预还原 `win-x64` 发布依赖与 `Spawn.sln`、运行 `--vulnerable` 漏洞审计、`dotnet build Spawn.sln -c Release`、带临时数据目录隔离及离线网络绊线（`http://127.0.0.1:9`）的无过滤全量 `dotnet test Spawn.sln -c Release --no-build`（含 `Category=Installer` 与 `Category=SlowIntegration`），并依次运行 `python -B scripts/test_release.py`、`SPAWN_RUN_NSIS_RUNTIME_TESTS=1 python -B scripts/test_package.py`、`python -B scripts/check_docs.py` 与 `git diff --check`。
   - **`build`（`windows-2025`，`needs: [plan, check]`，`if: github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'`，`environment: release`，`contents: read`，`CI=true`）**：接入 NuGet 与固定 NSIS `3.13` 缓存，由 `scripts/package.py --fetch-nsis` 核对钉扎 SHA-256 后就位 `.tools/nsis-3.13/`，不用 runner 预装的安装器编译器；将 `release` 环境 Secret `UPDATE_SIGNING_KEY_PEM` 仅在签名步骤写入 `RUNNER_TEMP` 随机临时文件（禁止回显、执行 `scripts/release.py --build --version <X>` 后在 `finally` 中强制删除；本机默认从仓库外 `%APPDATA%\spawn-release\update-signing.key` 读取且拒绝仓库目录内私钥），运行隔离 `spawn-test` 安装演练（`scripts/release.py --drill-install --version <X>`），复核 `dist/spawn/` 完整 8 件产物并以 `actions/upload-artifact` 留存 7 天（`retention-days: 7`、`if-no-files-found: error`、`overwrite: true`）。工作流内不含 `publish` 作业、`actions/download-artifact`、`gh release` 或 `vars.RELEASE_PUBLISH`。
3. **远端配置与手动发布边界**：
   - `release` 环境与签名 Secret（`UPDATE_SIGNING_KEY_PEM`）的远端配置，以及本机私钥存放于 `%APPDATA%\spawn-release\update-signing.key` 见 旧记录 9；远端 `RELEASE_PUBLISH` 变量已移除，不再经 CI 自动发布 GitHub Release。
   - 本机手动构建与签名工具（`scripts/release.py`）保持完好；对外正式版发布须由用户在具体动作上明确授权后手动执行，Agent 不擅自打 `v*` 标签或调用 `gh release` 发布正式版。
