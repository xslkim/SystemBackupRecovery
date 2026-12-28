namespace SysBack.Core.Diagnostics;

/// <summary>操作阶段（§5.7）。阶段名稳定为英文标识。</summary>
public enum OperationPhase
{
    Verified,
    Confirmed,
    WriteStarted,
    PartitionsReady,
    WindowsApplied,
    DriveMappingVerified,
    CloudSyncProtected,
    BootChecked,
    AwaitingFirstBoot,
    FilesReadBack,
    WinReConfigured,
    WinReMissing,
    WinRePendingEnable,
    WinReFailed,
    Completed,
    Failed,
    Canceled
}
