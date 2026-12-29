# 2026-12-29 共享契约变更：`Confirmation` 支持多类型已核验来源身份绑定（T13）

## 背景

T00 初始定义的 `Confirmation.BackupIdentity` 为必填 `BackupFileIdentity`（仅描述 `.wim` 与备份清单 `.json`）。按 `PLAN.md` §4.3、§4.4、§5.6、§5.7 与 `TASKS.md` T13、T32、T40、T44：

1. **U 盘制作（`OperationKind.UsbMedia`）** 同样经过 T13 生成计划与确认，并交由 `IStorageExecutor.ExecuteAsync(OperationPlan, Confirmation, ...)` 清盘分区；其写入前提是核验 `payload.json` 及整套介质源文件摘要，不存在备份 WIM/JSON。
2. **独立引导修复（`OperationKind.BootRepair`）** 可对已存在的离线 Windows 分区与启动分区独立执行校验和确认，同样不读取备份文件对。
3. `TASKS.md` T13 明确要求：“变更签名须先获同意，不得伪造备份身份或跳过确认。”

## 维护者决定（2026-12-29 已批准）

在 `SysBack.Core.Planning` 引入封闭多态记录 `ConfirmedSourceIdentity`（外部不可派生，保持非空必填）：

- `ConfirmedSourceIdentity.Backup(BackupFileIdentity Identity)`：供 `RestoreModeA`、`RestoreModeB` 绑定已完整校验的备份文件对；
- `ConfirmedSourceIdentity.MediaPayload(PayloadIdentity Identity)`：供 `UsbMedia` 绑定 `payload.json` 长度/SHA-256、文件总数、总字节数与规范化文件树聚合 SHA-256；
- `ConfirmedSourceIdentity.ExistingWindowsInstallation(...)`：供独立 `BootRepair` 绑定已核实的离线 Windows 分区区间与 GUID；
- `Confirmation` 将必填属性更新为 `ConfirmedSourceIdentity SourceIdentity`，同时保留只读属性 `BackupFileIdentity? BackupIdentity` 以便恢复路径直接读取。

## 对后续任务的影响

- **T13**：`ConfirmationManager` 强制校验 `OperationPlan.Kind` 与 `ConfirmedSourceIdentity` 子类型严格一一对应，并对全部 SHA-256 与尺寸字段执行格式校验。
- **T32**：清盘前校验完 `payload.json`（及跨机导入时的独立清单摘要）与全部介质文件后，构造 `ConfirmedSourceIdentity.MediaPayload` 生成 `Confirmation` 传给 `IStorageExecutor`。
- **T40**：`IStorageExecutor` 统一通过 `ConfirmationManager` 复核 `Confirmation`，无需为 `UsbMedia` 做空引用特例或伪造 `BackupFileIdentity`。
- **T42 / T44**：恢复模式 A/B 使用 `ConfirmedSourceIdentity.Backup`；独立引导修复使用 `ConfirmedSourceIdentity.ExistingWindowsInstallation`。
