using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Windows.Storage;

namespace SysBack.Windows.Media;

public sealed record VerifiedPayloadFileEntry(
    string RelativePathForwardSlash,
    long SizeBytes,
    string Sha256Hex);

public sealed record VerifiedMediaPayload
{
    public required string PayloadRootDirectory { get; init; }

    public required string MediaId { get; init; }

    public required string Architecture { get; init; }

    public required string BootSignatureChain { get; init; }

    public required string WinPeVersion { get; init; }

    public required PayloadIdentity Identity { get; init; }

    public required IReadOnlyList<VerifiedPayloadFileEntry> Files { get; init; }
}

public sealed record UsbCandidateInspectionResult(
    int DiskNumber,
    bool IsEligible,
    SysBackError? RejectionError,
    IReadOnlyList<DetectedBackupLocation> DetectedBackups);

public sealed record UsbWriteProgress(
    OperationPhase Phase,
    string StageText,
    double Fraction);

public sealed record UsbMediaWriteResult
{
    public required bool Succeeded { get; init; }

    public required OperationPhase FinalPhase { get; init; }

    /// <summary>当发生破坏性清盘/分区后读回或复制失败时，明确列出已执行的破坏性步骤，禁止误报成功（§4.4、T32）。</summary>
    public required IReadOnlyList<string> CompletedDestructiveSteps { get; init; }

    public SysBackError? Error { get; init; }
}

/// <summary>携带已执行破坏性步骤清单的 U 盘写入异常（供 T33 界面精确展示改动范围）。</summary>
public sealed class UsbMediaWriteException : Exception
{
    public UsbMediaWriteException(
        SysBackError error,
        IReadOnlyList<string> completedDestructiveSteps,
        Exception? innerException = null)
        : base(error?.Detail ?? error?.Id.ToString(), innerException)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
        CompletedDestructiveSteps = completedDestructiveSteps;
    }

    public SysBackError Error { get; }

    public IReadOnlyList<string> CompletedDestructiveSteps { get; }
}

/// <summary>BCD 可移植性检查器（确认无构建机盘符依赖，且指向便携 ramdisk 路径 \sources\boot.wim 与 \boot\boot.sdi）。</summary>
public interface IBcdPortabilityChecker
{
    void EnsurePayloadBcdPortable(string bcdStoreFilePath);
}

/// <summary>用于扫描无盘符卷及复制后刷新重开目标 FAT32 启动卷的文件系统访问抽象（单元测试用模拟实现，不直通真实 U 盘）。</summary>
public interface IUsbVolumeAccessBackend
{
    /// <summary>以只读检查目的按需临时挂载无盘符卷，返回可读根目录与释放句柄；无法挂载或不可读时返回 null。</summary>
    IDisposableMountLease? TryMountVolumeForInspection(VolumeInfo volume);

    /// <summary>将已验证的 payload 文件树与 <c>payload.json</c> 复制到格式化后的启动分区并刷盘。</summary>
    Task CopyPayloadToBootVolumeAsync(
        int usbDiskNumber,
        ByteRange bootPartitionRange,
        VerifiedMediaPayload payload,
        IProgress<double>? copyProgress = null,
        CancellationToken cancellationToken = default);

    /// <summary>刷新存储缓存、卸载并重新打开目标 U 盘及启动分区以执行独立读回校验（§4.4 第 5 项）。</summary>
    (Win32DiskLayoutObservation DiskLayout, IDisposableMountLease ReopenedBootVolume) RefreshAndReopenBootVolume(
        int usbDiskNumber,
        ByteRange expectedBootRange);
}

public interface IDisposableMountLease : IDisposable
{
    string RootDirectoryPath { get; }
}
