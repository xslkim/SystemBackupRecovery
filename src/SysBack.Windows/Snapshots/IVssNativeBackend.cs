namespace SysBack.Windows.Snapshots;

/// <summary>VSS 原生阶段标识，与 <c>SysBackVssNative.h</c> 中的枚举一一对应。</summary>
public enum VssNativeStage
{
    None = 0,
    CreateComponents = 1,
    InitializeForBackup = 2,
    SetContext = 3,
    SetBackupState = 4,
    GatherWriterMetadata = 5,
    StartSnapshotSet = 6,
    AddToSnapshotSet = 7,
    PrepareForBackup = 8,
    CheckWritersAfterPrepare = 9,
    DoSnapshotSet = 10,
    CheckWritersAfterDoSnapshot = 11,
    GetSnapshotProperties = 12,
    BackupComplete = 13,
    CheckWritersAfterComplete = 14,
    DeleteSnapshots = 15
}

public sealed record VssNativeWriterInfo(
    string WriterName,
    int StateCode,
    string StateName,
    int FailureHResult);

public sealed record VssNativeCreateOutcome(
    int HResult,
    VssNativeStage Stage,
    IntPtr SessionHandle,
    Guid SnapshotSetId,
    Guid SnapshotId,
    string DeviceObject,
    IReadOnlyList<VssNativeWriterInfo> Writers);

public sealed record VssNativeCompleteOutcome(
    int HResult,
    VssNativeStage Stage,
    IReadOnlyList<VssNativeWriterInfo> Writers);

public sealed record VssNativeCloseOutcome(
    int AbortHResult,
    int DeleteHResult,
    int DeletedCount);

/// <summary>封装对 <c>SysBack.Vss.Native.dll</c> C ABI 的底层调用，便于宿主普通权限模拟测试。</summary>
public interface IVssNativeBackend
{
    VssNativeCreateOutcome CreateCopySnapshot(string volumePath, uint timeoutMilliseconds, Action<IntPtr>? onSessionAllocated = null);

    VssNativeCompleteOutcome CompleteBackup(IntPtr sessionHandle, uint timeoutMilliseconds);

    void RequestCancel(IntPtr sessionHandle);

    VssNativeCloseOutcome CloseSession(IntPtr sessionHandle, bool completedSuccessfully);
}

public sealed record VssSnapshotOptions
{
    /// <summary>单阶段 VSS 异步等待超时时间（默认 3 分钟）。</summary>
    public TimeSpan StageTimeout { get; init; } = TimeSpan.FromMinutes(3);
}
