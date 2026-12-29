# Git 工作流与远端规则

分支、提交、DCO 和展示同步见下文。日常交付见[开发流程](development-workflow.md#change-loop)。

## 1. 第一提交与 `main` 保护

- **第一提交**：`初始化节点`（`chore: initialize repository with empty README`，0 字节 `README.md`，带 DCO 签名）永久保留，不改写；已推送到 `main` 的历史一律不 `amend`、`rebase` 或强推。

<a id="single-stage-commit"></a>
<a id="dco"></a>
## 2. 分支、提交与 DCO

本机主线为 `local`。从这里开始任务，按[开发流程](development-workflow.md#change-loop)整合和验证。`main` 与 `develop` 仅作为已有历史或显式同步目标。提交前按路径暂存，检查差异和 `git diff --cached --check`。本机用 `git commit -s`，作者、提交者、签署行统一使用项目身份。

```sh
git config --local user.name "SPAWN"
git config --local user.email "developer@spawn.invalid"
git config --local push.default nothing
git config --local core.hooksPath .githooks
```

<a id="remote-auth"></a>
<a id="github-hygiene"></a>
## 3. 远端授权与 GitHub 使用

本地记录任务和审查结果。远端仅按用户指定展示快照或发布，重新添加远端本身不授权同步。展示时明确核对目标、分支、提交范围及公开内容，逐次显式指定目标。私密资料留在仓外。历史规则集和仓库设置记录供迁移参考，恢复远端时先核对是否适用。禁止默认推送全部分支、镜像推送或改写共享历史。

[CI](../../.github/workflows/ci.yml) 和 [Release Build Check](../../.github/workflows/release.yml) 只接受无参数 `workflow_dispatch`。日常验收以本地命令为准。远端构建演练保留 `main` 限制、只读权限、签名隔离与产物验证，正式发布需单独授权。[Dependabot](../../.github/dependabot.yml) 的版本更新 PR 上限为 0。安全审计仍按项目的本地命令执行。

<a id="github-requests"></a>
### 3.1 GitHub 请求频率

`gh` 命令、GitHub API、网页操作，以及对 GitHub 远端的 `git fetch`、`pull`、`push`，都记在所选账号上，所有仓库、所有 Agent 共用。为降低被 GitHub 限流、标记或暂停的风险，按下面执行：

- **串行**：同一时间只发一个 GitHub 请求；不并行调用，不用 `&`、`xargs -P` 或并行工具调用批量发。
- **写操作有间隔、有上限**：建、改、关 issue 或 PR，评论、打标签、合并、重跑 CI、发版都算写操作。相邻两次至少间隔 10 秒，一个任务累计不超过 20 次；一次要处理 10 个以上 issue 或 PR 的批量整理，先征得用户同意再分批做。不自动循环开关 PR、刷标签或发相同评论。
- **不轮询**：不运行 `gh pr checks --watch`、`gh run watch` 等长挂命令，不写循环查询，不建定时查询 GitHub 的任务。查同一个 PR 的 CI 状态，相邻至少间隔 5 分钟，等待期间先做别的事；超过 1 小时仍没有结果，停止查询并告知用户。
- **读请求合并、复用**：一次 `--json` 取齐所需字段；本地 Git 或已有输出里有的信息不再查远端；列表查询加 `--limit`，不用 `--paginate` 遍历全部 issue、PR 或 Actions 记录。
- **Git 远端** 只按用户明确指定的展示或发布任务执行，优先使用已有本地信息。
- **出错即停**：遇到 403、429、`rate limit`、`secondary rate limit`、`abuse`，或账号被标记、暂停的提示，立即停止全部 GitHub 请求，不自动重试，不换账号或令牌绕过，把发生时间和错误信息报告给用户。

## 4. 手动构建校验（`release.yml`）

<a id="weekly-release"></a>

1. 手动执行时使用只读权限。
   - 顶层 `permissions: {}` 显式置空；`plan` 仅持 `permissions: { contents: read, actions: read }`，`audit`/`check`/`build` 仅持 `permissions: { contents: read }`，全文件零任何 `write` 权限；顶层 `concurrency` 固定为 `group: release-build-check` 且 `cancel-in-progress: false`，避免正在运行的校验被打断。
2. `main` 上的手动构建运行完整检查。
   - **`check`（`windows-2025`，`needs: plan`，`if: github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'`，`contents: read`，`CI=true`）**：手动触发全量 Windows 门禁，接入 NuGet 与固定 NSIS `3.13` 缓存，预还原 `win-x64` 发布依赖与 `Spawn.sln`、运行 `--vulnerable` 漏洞审计、`dotnet build Spawn.sln -c Release`、带临时数据目录隔离及离线网络绊线（`http://127.0.0.1:9`）的无过滤全量 `dotnet test Spawn.sln -c Release --no-build`（含 `Category=Installer` 与 `Category=SlowIntegration`），并依次运行 `python -B scripts/test_release.py`、`SPAWN_RUN_NSIS_RUNTIME_TESTS=1 python -B scripts/test_package.py`、`python -B scripts/check_docs.py` 与 `git diff --check`。
   - **`build`（`windows-2025`，`needs: [plan, check]`，`if: github.ref == 'refs/heads/main' && needs.plan.outputs.run_heavy == 'true'`，`environment: release`，`contents: read`，`CI=true`）**：接入 NuGet 与固定 NSIS `3.13` 缓存，由 `scripts/package.py --fetch-nsis` 核对钉扎 SHA-256 后就位 `.tools/nsis-3.13/`，不用 runner 预装的安装器编译器；将 `release` 环境 Secret `UPDATE_SIGNING_KEY_PEM` 仅在签名步骤写入 `RUNNER_TEMP` 随机临时文件（禁止回显、执行 `scripts/release.py --build --version <X>` 后在 `finally` 中强制删除；本机默认从仓库外 `%APPDATA%\spawn-release\update-signing.key` 读取且拒绝仓库目录内私钥），运行隔离 `spawn-test` 安装演练（`scripts/release.py --drill-install --version <X>`），复核 `dist/spawn/` 完整 8 件产物并以 `actions/upload-artifact` 留存 7 天（`retention-days: 7`、`if-no-files-found: error`、`overwrite: true`）。工作流内不含 `publish` 作业、`actions/download-artifact`、`gh release` 或 `vars.RELEASE_PUBLISH`。
3. **远端配置与手动发布边界**：
   - `release` 环境与签名 Secret（`UPDATE_SIGNING_KEY_PEM`）的远端配置，以及本机私钥存放于 `%APPDATA%\spawn-release\update-signing.key` 见 旧记录 9；远端 `RELEASE_PUBLISH` 变量已移除，不再经 CI 自动发布 GitHub Release。
   - 本机手动构建与签名工具（`scripts/release.py`）保持完好；对外正式版发布须由用户在具体动作上明确授权后手动执行，Agent 不擅自打 `v*` 标签或调用 `gh release` 发布正式版。
