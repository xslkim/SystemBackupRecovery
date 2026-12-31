using SysBack.Core.Manifest;

namespace SysBack.Core.Imaging;

/// <summary>
/// WIM 引擎（§3.6）：捕获、追加、读取信息和应用，全部支持进度与取消。
/// 默认采用高速 XPRESS 压缩（兼顾可选 LZX 高压缩），捕获、追加和应用均使用 WIM_FLAG_NO_RP_FIX；应用启用 WIM_FLAG_VERIFY。
/// </summary>
public interface IWimEngine
{
    /// <summary>创建新的 WIM（默认 XPRESS 高速压缩，可选 LZX）并捕获首个 image（通常为 windows）。</summary>
    Task<WimImageInfo> CaptureImageAsync(
        WimCaptureRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>向已有 WIM 追加一个 image（例如 esp 或 winre）。</summary>
    Task<WimImageInfo> AppendImageAsync(
        WimAppendRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>读取 WIM 头部和 XML 描述中的 image 信息。</summary>
    Task<WimInfo> ReadInfoAsync(
        string wimPath,
        CancellationToken cancellationToken = default);

    /// <summary>将指定 image 按空目标根目录应用，启用数据验证。</summary>
    Task ApplyImageAsync(
        WimApplyRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public enum WimOperation
{
    Capture,
    Append,
    ReadInfo,
    Apply
}

public sealed record WimProgress
{
    public required WimOperation Operation { get; init; }

    public string? CurrentPath { get; init; }

    /// <summary>进度百分比 0..100；无法估算时为 null。</summary>
    public int? Percent { get; init; }

    public long? ProcessedBytes { get; init; }

    public long? TotalBytes { get; init; }
}

/// <summary>捕获首个 image 的请求；WIM 文件由引擎创建，禁止覆盖已存在文件。</summary>
public sealed record WimCaptureRequest
{
    /// <summary>捕获源根路径（快照设备根路径或受控目录映射）。</summary>
    public required string SourceRootPath { get; init; }

    /// <summary>要创建的 WIM 绝对路径。</summary>
    public required string WimPath { get; init; }

    /// <summary>任务专用的 WIMGAPI 临时目录（WIMSetTemporaryPath）。</summary>
    public required string TemporaryPath { get; init; }

    public required Guid BackupId { get; init; }

    public required ImageRole Role { get; init; }

    /// <summary>WIM 压缩算法；默认采用高速 <see cref="WimCompression.Xpress"/>（速度较 LZX 快 4–8 倍），亦支持 <see cref="WimCompression.Lzx"/>。</summary>
    public WimCompression Compression { get; init; } = WimCompression.Xpress;
}

/// <summary>向已有 WIM 追加 image 的请求。</summary>
public sealed record WimAppendRequest
{
    /// <summary>捕获源根路径（快照设备根路径或受控目录映射）。</summary>
    public required string SourceRootPath { get; init; }

    /// <summary>要追加的已有 WIM 绝对路径。</summary>
    public required string WimPath { get; init; }

    /// <summary>任务专用的 WIMGAPI 临时目录（WIMSetTemporaryPath）。</summary>
    public required string TemporaryPath { get; init; }

    public required Guid BackupId { get; init; }

    public required ImageRole Role { get; init; }

    /// <summary>WIM 压缩算法；默认采用高速 <see cref="WimCompression.Xpress"/>（速度较 LZX 快 4–8 倍），亦支持 <see cref="WimCompression.Lzx"/>。</summary>
    public WimCompression Compression { get; init; } = WimCompression.Xpress;
}

public sealed record WimApplyRequest
{
    /// <summary>已验证的 WIM 绝对路径。</summary>
    public required string WimPath { get; init; }

    /// <summary>要应用的 1 起始 image 索引。</summary>
    public required int ImageIndex { get; init; }

    /// <summary>空目标根目录（卷根路径）。</summary>
    public required string TargetRootPath { get; init; }

    /// <summary>任务专用临时目录；不需要时为 null。</summary>
    public string? TemporaryPath { get; init; }
}

public sealed record WimImageInfo
{
    public required int Index { get; init; }

    public Guid? BackupId { get; init; }

    public ImageRole? Role { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public long? UncompressedSizeBytes { get; init; }

    public long? FileCount { get; init; }
}

public sealed record WimInfo
{
    public required string WimPath { get; init; }

    public required long FileSizeBytes { get; init; }

    public required WimCompression Compression { get; init; }

    public required IReadOnlyList<WimImageInfo> Images { get; init; }
}
