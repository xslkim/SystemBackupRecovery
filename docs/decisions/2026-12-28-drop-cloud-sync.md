# 2026-12-28 范围变更：v1 不处理云文件与 OneDrive

维护者决定：v1 不扫描、不跳过、不暂停云文件，也不做恢复后的重新链接。备份与恢复只针对本地系统。

## 改动

- `PLAN.md`：删除 §3.2 的 `skippedCloudFiles`、§3.3 前置检查与捕获中的云文件条目、§3.5 的三条云同步条目、§5.7 的“云同步已处理”阶段、§6 两行、§8 的 M0 与 M5 相关行；“恢复后检查”入口保留为启动、盘符、WinRE、BitLocker 四项状态。
- `TASKS.md`：删除 S4；T45 改为“恢复后检查”；T23、T42 去掉云同步依赖与步骤；E01 去掉测试账号；错误标识列表去掉 `CloudSyncGuardFailed`；第 10 节记录本决定。
- 共享契约（T00）：删除 `SysBackErrorId.CloudSyncGuardFailed`、`OperationPhase.CloudSyncProtected`、`BackupCapture.SkippedCloudFiles` 及 `SkippedCloudFiles` 类型；`ErrorIdentifierTests` 的必需标识由 15 个改为 14 个。

## 已知影响

使用 OneDrive“仅联机”文件的用户，这些文件不会进入备份；恢复后 OneDrive 可能把备份后新增或缺失的文件视为本地删除并从云端移除。v1 不做检测、提示或保护。
