using SysBack.Core.Devices;
using SysBack.Core.Manifest;

namespace SysBack.Windows.Backup;

public enum BackupWorkflowStage
{
    Preflight,
    ScanningEfs,
    CreatingSnapshot,
    CapturingWindows,
    CapturingEsp,
    CapturingWinRe,
    CompletingSnapshot,
    HashingWim,
    WritingManifest,
    VerifyingPublishedBackup,
    Completed
}

public sealed record OnlineBackupRequest
{
    /// <summary>备份存放父目录（例如 <c>E:\SysBack</c>），将在其下新建唯一子目录。</summary>
    public required string TargetRootDirectory { get; init; }

    /// <summary>可选自定义备份名称前缀；为空时默认使用 <c>SysBack</c>。</summary>
    public string? BackupNamePrefix { get; init; }

    /// <summary>是否将启动分区（ESP）一并追加进 WIM（默认 false，仅在恢复时留档现有 ESP）。</summary>
    public bool IncludeEspImage { get; init; }

    /// <summary>是否包含独立恢复分区（WinRE 仅存在于独立分区时默认 true）。</summary>
    public bool IncludeSeparateWinReImage { get; init; } = true;

    /// <summary>当目标分区与源系统位于同一块物理硬盘时，用户是否已确认单盘故障风险（§3.3 第 1 项）。</summary>
    public bool AcknowledgeSamePhysicalDiskRisk { get; init; }

    /// <summary>备份镜像引擎；支持 <see cref="BackupEngineKind.Block"/>（极速整分区有效块）与 <see cref="BackupEngineKind.Wim"/>（文件级兼容）。</summary>
    public BackupEngineKind Engine { get; init; } = BackupEngineKind.Wim;

    /// <summary>WIM 压缩模式；默认采用高速 <see cref="WimCompression.Xpress"/>（速度较 LZX 快 4–8 倍），亦支持 <see cref="WimCompression.Lzx"/>。</summary>
    public WimCompression Compression { get; init; } = WimCompression.Xpress;

    /// <summary>可选操作记录文件路径（必须位于 <c>.partial</c> 临时目录及源卷之外）。</summary>
    public string? JournalFilePath { get; init; }
}

public sealed record BackupSpaceEstimate
{
    public required long SelectedSourceUsedBytes { get; init; }

    public required long TemporaryAndSafetyReserveBytes { get; init; }

    public required long TotalRequiredBytes { get; init; }

    public required long TargetAvailableFreeBytes { get; init; }

    public long DeficitBytes => Math.Max(0, TotalRequiredBytes - TargetAvailableFreeBytes);

    public bool IsSufficient => TargetAvailableFreeBytes >= TotalRequiredBytes;
}

public sealed record BackupPreflightReport
{
    public required DiskInfo SourceDisk { get; init; }

    public required PartitionInfo SourceWindowsPartition { get; init; }

    public required VolumeInfo SourceWindowsVolume { get; init; }

    public PartitionInfo? SourceEspPartition { get; init; }

    public VolumeInfo? SourceEspVolume { get; init; }

    public PartitionInfo? SourceWinRePartition { get; init; }

    public VolumeInfo? SourceWinReVolume { get; init; }

    public required VolumeInfo TargetVolume { get; init; }

    public required BackupSpaceEstimate SpaceEstimate { get; init; }

    public required bool IsSamePhysicalDiskAsSource { get; init; }

    public required SourceEncryptionState SourceEncryption { get; init; }

    public required bool SeparateWinReOnlyExistsOnDedicatedPartition { get; init; }
}

public sealed record OnlineBackupProgress
{
    public required BackupWorkflowStage Stage { get; init; }

    public int? Percent { get; init; }

    public string? CurrentItem { get; init; }
}

public sealed record OnlineBackupResult
{
    public required Guid BackupId { get; init; }

    public required string BackupDirectoryPath { get; init; }

    public required string WimPath { get; init; }

    public required string ManifestPath { get; init; }

    public required BackupManifest Manifest { get; init; }

    public required BackupFileIdentity BackupIdentity { get; init; }

    public required bool IsSamePhysicalDiskAsSource { get; init; }

    public required bool CapturedPlaintextFromUnlockedBitLocker { get; init; }

    public string? JournalLocation { get; init; }
}

public sealed record SourceOsMetadata(
    string WindowsVersion,
    string WindowsBuild,
    string Edition,
    string Architecture,
    FirmwareMode FirmwareMode,
    string WindowsDriveLetter,
    long? InWindowsWinReWimSizeBytes,
    long? SeparatePartitionWinReWimSizeBytes);

public interface ISingleInstanceGuard
{
    IDisposable? TryAcquire();
}

public interface ISleepInhibitor
{
    IDisposable AcquirePreventSleep();
}

public interface IEfsScanner
{
    IReadOnlyList<string> ScanForEncryptedFiles(string rootPath, CancellationToken cancellationToken = default);
}

public interface ISourceSystemInspector
{
    string ActiveWindowsRootPath { get; }

    SourceOsMetadata InspectSourceOs(string readableWindowsRootPath, string? readableSeparateWinReRootPath);

    bool IsSnapshotPathReadable(string snapshotRootPath);
}
