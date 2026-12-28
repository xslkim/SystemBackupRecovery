namespace SysBack.Core.Diagnostics;

/// <summary>固定错误标识（§7）。界面与日志使用同一组英文标识。</summary>
public enum SysBackErrorId
{
    DeviceIdentityChanged,
    SourceConflict,
    BootDiskConflict,
    VolumeInUse,
    InsufficientSpace,
    BackupInvalid,
    VersionUnsupported,
    UnsupportedFile,
    VssFailed,
    WimFailed,
    DriveLetterFixFailed,
    CloudSyncGuardFailed,
    RepartitionRequired,
    BootRepairRequired,
    Canceled
}

/// <summary>诊断错误（§7、§9.3）。</summary>
public sealed record SysBackError
{
    public required SysBackErrorId Id { get; init; }

    /// <summary>原生错误码（HRESULT、Win32、WMI 或 WIMGAPI 返回码）；没有时为 null。</summary>
    public int? NativeErrorCode { get; init; }

    public required OperationPhase Phase { get; init; }

    /// <summary>处理建议（面向用户的简体中文文案；没有时为 null）。</summary>
    public string? Advice { get; init; }

    /// <summary>诊断细节；不得包含密码、恢复密钥、完整序列号、用户名或主机名。</summary>
    public string? Detail { get; init; }
}

/// <summary>携带 <see cref="SysBackError"/> 的异常，用于跨层报告已分类的失败。</summary>
public sealed class SysBackException : Exception
{
    public SysBackException(SysBackError error, Exception? innerException = null)
        : base(error?.Detail ?? error?.Id.ToString(), innerException)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
    }

    public SysBackError Error { get; }
}
