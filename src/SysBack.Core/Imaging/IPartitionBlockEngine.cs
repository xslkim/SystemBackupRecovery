using SysBack.Core.Manifest;

namespace SysBack.Core.Imaging;

public sealed record BlockAuxiliarySectionRequest
{
    public required ImageRole Role { get; init; }

    public required string SourceRootPath { get; init; }

    public required Guid SourcePartitionGuid { get; init; }

    public required long SourceUsedBytes { get; init; }
}

public sealed record BlockCaptureRequest
{
    /// <summary>只读卷设备路径（例如 <c>\\.\Volume{GUID}</c> 或 <c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN</c>，无末尾反斜杠）。</summary>
    public required string SourceVolumeDevicePath { get; init; }

    /// <summary>同一时间点卷的文件系统根路径（用于查询 <c>pagefile.sys</c> / <c>hiberfil.sys</c> / <c>swapfile.sys</c> 的物理簇区间）。</summary>
    public required string SourceMountedRootPath { get; init; }

    public required string SbkPath { get; init; }

    public required Guid BackupId { get; init; }

    public required Guid SourceWindowsPartitionGuid { get; init; }

    public required long SourcePartitionLengthBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public BlockCompressionKind Compression { get; init; } = BlockCompressionKind.Zstd;

    public int ChunkSizeBytes { get; init; } = 4 * 1024 * 1024;

    public IReadOnlyList<BlockAuxiliarySectionRequest> AuxiliarySections { get; init; } = [];
}

public sealed record BlockCaptureSectionSummary
{
    public required int Index { get; init; }

    public required ImageRole Role { get; init; }

    public required int FileCount { get; init; }

    public required long SourceUsedBytes { get; init; }

    public required long ExpandedSizeUpperBoundBytes { get; init; }

    public required Guid SourcePartitionGuid { get; init; }
}

public sealed record BlockCaptureResult
{
    public required long FileSizeBytes { get; init; }

    public required string Sha256Hex { get; init; }

    public required BlockCompressionKind Compression { get; init; }

    public required long SourcePartitionLengthBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int BytesPerCluster { get; init; }

    public required long AllocatedPayloadBytes { get; init; }

    public required long ZeroedExcludeBytes { get; init; }

    public required int ChunkSizeBytes { get; init; }

    public required int ChunkCount { get; init; }

    public required IReadOnlyList<BlockCaptureSectionSummary> Sections { get; init; }
}

public sealed record BlockArchiveInfo
{
    public required string SbkPath { get; init; }

    public required long FileSizeBytes { get; init; }

    public required Guid BackupId { get; init; }

    public required Guid SourceWindowsPartitionGuid { get; init; }

    public required BlockCompressionKind Compression { get; init; }

    public required long SourcePartitionLengthBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int BytesPerCluster { get; init; }

    public required long AllocatedPayloadBytes { get; init; }

    public required long ZeroedExcludeBytes { get; init; }

    public required int ChunkSizeBytes { get; init; }

    public required int ChunkCount { get; init; }

    public required IReadOnlyList<BlockCaptureSectionSummary> Sections { get; init; }
}

public sealed record BlockApplyRequest
{
    public required string SbkPath { get; init; }

    /// <summary>目标已格式化分区的卷设备路径（如 <c>\\.\W:</c> 或 <c>\\.\Volume{GUID}</c>）。</summary>
    public required string TargetVolumeDevicePath { get; init; }

    /// <summary>目标 Windows 分区挂载根目录（如 <c>W:\</c>），用于解锁重挂载后验证目录可读与触发在线扩容。</summary>
    public required string TargetMountedRootPath { get; init; }

    public required long TargetPartitionOffsetBytes { get; init; }

    public required long TargetPartitionLengthBytes { get; init; }

    public required int TargetLogicalSectorSize { get; init; }
}

public sealed record BlockAuxiliaryExtractRequest
{
    public required string SbkPath { get; init; }

    public required ImageRole Role { get; init; }

    public required string TargetRootPath { get; init; }
}

public sealed record BlockProgress
{
    public required string PhaseText { get; init; }

    public int? Percent { get; init; }

    public long ProcessedBytes { get; init; }

    public long TotalBytes { get; init; }
}

/// <summary>
/// 整分区 NTFS 位图有效块镜像（<c>.sbk</c>）捕获、快速落盘复核、元数据读取与裸块扩容还原引擎契约。
/// </summary>
public interface IPartitionBlockEngine
{
    Task<BlockCaptureResult> CaptureAsync(
        BlockCaptureRequest request,
        IProgress<BlockProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<BlockArchiveInfo> ReadInfoAsync(
        string sbkPath,
        CancellationToken cancellationToken = default);

    Task VerifyPostWriteFastAsync(
        string sbkPath,
        Guid expectedBackupId,
        long expectedFileSizeBytes,
        CancellationToken cancellationToken = default);

    Task ApplyWindowsPartitionAsync(
        BlockApplyRequest request,
        IProgress<BlockProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task ExtractAuxiliarySectionAsync(
        BlockAuxiliaryExtractRequest request,
        CancellationToken cancellationToken = default);
}
