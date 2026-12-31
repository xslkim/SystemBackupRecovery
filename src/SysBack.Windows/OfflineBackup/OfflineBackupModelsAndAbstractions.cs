using SysBack.Core.Devices;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Windows.Backup;

namespace SysBack.Windows.OfflineBackup;

public sealed record OfflineWindowsInstallationCandidate
{
    public required int DiskNumber { get; init; }

    public required string DiskDisplayModel { get; init; }

    public required long DiskSizeBytes { get; init; }

    public required Guid WindowsPartitionGuid { get; init; }

    public required long WindowsPartitionOffsetBytes { get; init; }

    public required long WindowsPartitionLengthBytes { get; init; }

    public required string CurrentPeMountedRootPath { get; init; }

    /// <summary>从离线系统注册表读取的原系统内盘符（如 <c>"C:"</c>），绝不采用 WinPE 临时分配的盘符（§3.2、T43）。</summary>
    public required string OfflineRegistryWindowsDriveLetter { get; init; }

    public required string ProductName { get; init; }

    public required string WindowsBuild { get; init; }
}

public sealed record OfflineBackupRequest
{
    public required BootSourceResolution BootSource { get; init; }

    public required int SourceDiskNumber { get; init; }

    public required Guid SourceWindowsPartitionGuid { get; init; }

    public required string TargetRootDirectory { get; init; }

    public string? BackupNamePrefix { get; init; }

    public bool IncludeEspImage { get; init; }

    public bool IncludeSeparateWinReImage { get; init; } = true;

    public bool AcknowledgeSamePhysicalDiskRisk { get; init; }

    /// <summary>WIM 压缩模式；默认采用高速 <see cref="WimCompression.Xpress"/>，可选 <see cref="WimCompression.Lzx"/>。</summary>
    public WimCompression Compression { get; init; } = WimCompression.Xpress;

    public string? JournalFilePath { get; init; }
}

public interface IOfflineSourceSystemInspector
{
    SourceOsMetadata InspectOfflineSourceOs(
        string mountedWindowsRootPath,
        Guid sourceWindowsPartitionGuid,
        string? mountedSeparateWinReRootPath);
}

public interface IOfflineVolumeHealthAndLockProvider
{
    bool TryCheckVolumeDirtyState(VolumeInfo volume, out bool isDirty, out string? failureReason);

    IDisposable? TryAcquireConcurrentWriteGuard(
        VolumeInfo volume,
        string mountedWindowsRootPath,
        out string? failureReason);
}
