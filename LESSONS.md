# 教训

开发中踩过、值得后来者避开的坑。每条：**规则** → 原因 → 证据（PR 号或日期）→ 出现次数。出现 3 次的提升进[开发规则](docs/dev-rules/development-workflow.md#lessons)或 [AGENTS](AGENTS.md)，并从这里删除。对其他项目也适用的教训，去那些仓库开 issue 分享。

## 本机环境

- **从 Agent 命令里启动常驻程序要先脱离作业对象。** Agent 的命令沙箱结束时会结束作业里的全部进程，托盘常驻的开发版会被一起关掉；开发版安装脚本经桌面外壳启动并核对进程不在活动作业里。证据：2026-11-22。出现 1 次。
- **在 Windows 上用 Python 或脚本改文本文件要保留原换行符。** Python 的 `Path.write_text` 默认按平台换行，会把整个文件的 LF 换成 CRLF，文档检查与源码匹配型测试随之失败。读写用字节或 `newline=""`。证据：2026-11-24 另一个项目。出现 1 次。
- **中文 Windows 的默认代码页（cp936）会让文本模式子进程解码失败。** 调用 `git`、`gh`、`dotnet` 取输出时显式 `encoding="utf-8", errors="replace"`，打印前设 `PYTHONIOENCODING=utf-8`。证据：2026-11-24。出现 1 次。

## 测试与 CI

- **测试里不要写死会过期的日期。** 固定的过期时间、证书有效期或“未来”日期到期后测试会突然失败；用相对当前时间计算。证据：2026-11-24 另一个项目的 CI。出现 1 次。
- **在临时目录跑 `git` 的测试要先清掉继承的 `GIT_*` 环境变量。** 在 `git worktree` 或 Git 钩子（如 `pre-push`）里运行测试时，Git 会导出 `GIT_DIR`、`GIT_WORK_TREE`、`GIT_COMMON_DIR` 等变量，临时仓库里的 `git init`、`git config`、`git commit` 与 `git tag` 会落到外层仓库与共享 `.git/config` 上；测试进程与派生的 `git` 子进程要统一剔除 `GIT_DIR`、`GIT_WORK_TREE`、`GIT_INDEX_FILE`、`GIT_COMMON_DIR`、`GIT_OBJECT_DIRECTORY`、`GIT_ALTERNATE_OBJECT_DIRECTORIES`。证据：[#44](https://github.com/chialecode/spawn/pull/44)、[#45](https://github.com/chialecode/spawn/pull/45)、[#46](https://github.com/chialecode/spawn/pull/46)。出现 1 次。
- **叠在其他 PR 分支上的 PR 没有 CI 结果。** `ci.yml` 只对目标为 `main` 的 PR 触发，叠放 PR 在下层合并、base 自动改到 `main` 之前只有 DCO 检查；提交前在本机跑完快速门禁，PR 里写明 CI 待 base 改到 `main` 后回填。证据：[#87](https://github.com/chialecode/spawn/pull/87)、[#88](https://github.com/chialecode/spawn/pull/88)。出现 1 次。

## WPF 界面

- **把绑定挪进另一个 XAML 文件前，先确认那里声明了同名转换器。** `MainWindow.xaml`、`SaveWorkbenchControl.xaml`、`SavesOverviewControl.xaml` 等各有自己的资源字典，`StrNotEmptyToVis` 这类 `StaticResource` 转换器不会跨控件继承；漏声明时编译能过，打开窗口即抛 `XamlParseException` 闪退。`MainWindow_HeadlessStaInitializeComponent_SucceedsWithoutShowingWindow` 能抓到，改 XAML 后至少跑它。证据：[#84](https://github.com/chialecode/spawn/issues/84)。出现 1 次。
- **`ContextMenu` / `Menu` 样式严禁把 `ItemContainerStyle` 设为 `TargetType="MenuItem"`，且须在 `<Style.Resources>` 注册 `{x:Static MenuItem.SeparatorStyleKey}`。** WPF 的 `MenuBase` 把 `MenuItem` 和 `Separator` 都当成自身容器，右键展开生成子容器时 `ItemsControl.ApplyItemContainerStyle` 会把 `MenuItem` 样式强套到未显式设样式的 `<Separator>` 上，立即抛 `InvalidOperationException` 闪退；仅写隐式 `<Style TargetType="Separator">` 也会被 `MenuItem.PrepareMenuItem` 覆盖回系统 Aero2 样式。改在 `<Style.Resources>` 放隐式 `MenuItem` 样式与 `x:Key="{x:Static MenuItem.SeparatorStyleKey}"`（`ThemeMenuSeparatorStyle`），改右键菜单后跑 `ContextMenuStyleRegressionTests`。证据：[#124](https://github.com/chialecode/spawn/issues/124)。出现 1 次。

## 打包与安装

- **安装器的压缩算法也要过许可证白名单。** NSIS 的安装器外壳与 zlib 模块是 zlib/libpng 许可，但 LZMA 模块是带链接例外的 CPL-1.0，不在白名单里；本仓的安装包统一用 zlib。证据：[#11](https://github.com/chialecode/spawn/issues/11)。出现 1 次。
- **NSIS 的 `/D=` 必须是命令行最后一个参数且不加引号。** 安装器把 `/D=` 之后的整段原样当作目录，路径带空格也一样；用参数列表拼命令会给它加引号，静默安装就装错地方。命令行拼成字符串，`/D=<目录>` 放在末尾。证据：[#11](https://github.com/chialecode/spawn/issues/11)。出现 1 次。
- **叠放 PR 送审前装开发版，要先把最新 `main` 合进 PR 分支。** 叠放分支只含下层 PR 的改动，不含之后合进 `main` 的修复；直接从它打包装机，用户会在开发版里看到 `main` 上已经修好的问题重新出现（#88 送审时装的版本缺 #85，gbe_fork 激活横幅又冒出来）。把 `main` 合进 PR 分支后再装；叠了多层时从最底层分支往上依次合（直接合进顶层，顶层 PR 的差异会混进 `main` 的改动）。确实合不进来时，在 PR 里写明装的是哪个提交、缺哪些已合并的修复。证据：[#85](https://github.com/chialecode/spawn/pull/85)、[#88](https://github.com/chialecode/spawn/pull/88)。出现 1 次。
- **XAML 与 C# 的 Pack URI 严禁硬编码 `/Spawn.Host;component/` 或 `/Spawn.OverlayHost;component/`。** 打包脚本通过 `-p:SpawnHostAssemblyName=spawn` / `spawn-dev` 重命名宿主程序集，硬编码原程序集名在 `dotnet test` 下能过、装机后启动即抛 `FileNotFoundException` 闪退；XAML 里一律用相对路径（如 `../../Themes/Controls.xaml`），C# 里用 `typeof(...).Assembly.GetName().Name` 动态拼装。证据：[#54](https://github.com/chialecode/spawn/issues/54)。出现 1 次。
