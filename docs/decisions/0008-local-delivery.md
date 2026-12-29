# ADR-0008 本地优先开发与交付

- 状态 `accepted`，2026-12-29，维护者
- 修订 [ADR-0001](0001-document-governance-and-collaboration.md) 与 [ADR-0007](0007-weekly-release-and-signed-in-app-update.md) 的协作、触发和安装时机。

## 背景与备选

远端不可用时，依赖 Issue、PR 和云端检查会中断交接。允许每条分支直接更新开发版可缩短预览时间，却可能用旧程序打开更高版本的存档数据库。选择本地集成与隔离演练，代价是交付前要整合并行工作。

## 决策与影响

[工作记录](../dev-rules/worklog.md)保存待办和未确认的取舍。按[开发流程](../dev-rules/development-workflow.md#change-loop)从已装提交向前整合，`spawn-dev-test` 用于演练，`spawn-dev` 只接受通过验证的本机主线。保留现有安装身份、存档隔离和签名要求。远端绑定与自动化独立配置，恢复展示时只同步明确选择的版本。

## 验证与复查

用 `python -B scripts/check_docs.py`、`scripts/test_workflows.py` 和 `ReleaseWorkflowGateTests` 核对入口、手动触发和权限。下一次交付复查已装来源、`spawn.db` 版本及隔离升级回执。若流程误拦截，先在演练身份复现并修订，避免覆盖现用存档。
