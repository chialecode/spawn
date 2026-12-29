# 本地忽略工作区与外部参考资料规则

生效日期：2026-11-15。本文件规范 `.local/` 本地隔离目录、构建产物管理、外部只读参考发现协议以及公开仓库的隐私卫生边界。

---

## 1. 本地研究索引

<a id="local-reference"></a>

通过 `python scripts/research.py find "功能领域"` 读取本仓研究索引。源码与设计资料只读，建议和评价留在同目录的 `proposals.md` 与 `notes/`。公开文档保留独立结论与必要许可归属。索引随工程的私有备份恢复。

## 2. 仓库内外部文件存放边界矩阵

| 文件/数据类别 | 标准存放位置 | Git 管控策略与卫生要求 |
| :--- | :--- | :--- |
| **治理规则、架构设计、模块规格、源码与合成测试夹具** | 仓库受管目录（根、`docs/`、`src/`、`tests/`、`scripts/`） | 正常纳入 Git 跟踪；遵守 [文档治理政策](../governance/documentation-policy.md) 受控 `docs/` 子目录白名单；零隐私、零绝对路径 |
| **手工开发调试数据库与本地 Vault 沙箱** | `.local/dev-data/` 与 `.local/dev-vault/`（通过 `SPAWN_DATA_DIR` 指向） | 已被 [`.gitignore`](../../.gitignore) 排除，严禁入库；与用户正式版 `%LOCALAPPDATA%\spawn` 彻底隔离 |
| **门禁执行原始日志、性能分位数采样与覆盖率产物** | `.local/reports/<阶段小写>/`（如 `.local/reports/m2/`） | 已被 `.gitignore` 排除；仅将脱敏后的统计摘要与退出码写进 PR；需要长期留存的写进 `docs/evidence/<日期>-<主题>.md` |
| **个人真实存档样本、本地修改器测试包、临时脚本** | `.local/scratch/` 或 `.local/samples/` | 已被 `.gitignore` 排除；自动化单元测试只能使用仓库 `tests/` 下构造的确定性合成样本，不得依赖 `.local/` 私有样本 |
| **MSBuild 中间产物与发布安装包** | `bin/`、`obj/`、`TestResults/`、`dist/` | 已被 `.gitignore` 排除；`dist/` 仅保留当前通道最新生成的安装包以节约磁盘空间 |
| **云同步密钥、API Token、一次性自签证书私钥** | DPAPI 密文位于 `%LOCALAPPDATA%\spawn[-dev]\secrets\<credential-id>.sec`；自签私钥仅驻留内存即用即毁 | **全仓严禁出现 `.env`（`.env.example` 除外）、`.pfx`、`.p12`、`.key`、`.pem`、`.sec`、`.db`、`.sqlite`、`.sppk` 文件**，由 `check_docs.py` 硬性扫描拦截 |

---

## 3. 未跟踪文件保护与阶段清理准则

<a id="file-cleanup"></a>

1. **谨慎对待未知未跟踪文件**：发现工作区存在非本人创建的未跟踪目录或文件时，先通过 `git status --short` 与 `git check-ignore -v` 核实归属，绝不擅自删除或用 `git add .` 混入提交。
2. **每周四分类整理**：每周维护时按 [文档治理政策](../governance/documentation-policy.md#stage-cleanup) 对工作区与 `.local/reports/` 历史过程产物执行 **原样保留 / 原地精炼 / 提炼后删除 / 直接删除** 整理，确保仓库始终清爽紧凑、单一事实正本零冗余。
