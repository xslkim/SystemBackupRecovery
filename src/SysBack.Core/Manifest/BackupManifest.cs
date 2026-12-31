namespace SysBack.Core.Manifest;

/// <summary>
/// 备份清单，对应 PLAN.md §3.2（JSON schema <c>sysback/1</c>）。
/// 不可变；所有大小和偏移均以字节计。
/// </summary>
public sealed record BackupManifest
{
    /// <summary>格式版本，初版固定为 1。</summary>
    public required int SchemaVersion { get; init; }

    /// <summary>最低读取器版本，初版固定为 1。</summary>
    public required int MinReaderVersion { get; init; }

    /// <summary>备份 UUID。</summary>
    public required Guid BackupId { get; init; }

    /// <summary>创建时间（UTC）。</summary>
    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>生成工具版本。</summary>
    public required string ProducerVersion { get; init; }

    /// <summary>备份镜像引擎类型；缺省为 <see cref="BackupEngineKind.Wim"/>（完全兼容既有 v1 清单）。</summary>
    public BackupEngineKind Engine { get; init; } = BackupEngineKind.Wim;

    public required BackupSource Source { get; init; }

    public required BackupCapture Capture { get; init; }

    /// <summary>映像列表（1 起始索引）；image 1 必须为 windows。</summary>
    public required IReadOnlyList<ManifestImage> Images { get; init; }

    public required WinReManifest WinRe { get; init; }

    /// <summary>当 <see cref="Engine"/> 为 <see cref="BackupEngineKind.Wim"/> 时必填；块级引擎下为 null。</summary>
    public WimManifest? Wim { get; init; }

    /// <summary>当 <see cref="Engine"/> 为 <see cref="BackupEngineKind.Block"/> 时必填；文件级引擎下为 null。</summary>
    public BlockImageManifest? BlockImage { get; init; }

    public long PrimaryPayloadSizeBytes => Engine == BackupEngineKind.Block
        ? (BlockImage?.FileSizeBytes ?? 0L)
        : (Wim?.FileSizeBytes ?? 0L);

    public string PrimaryPayloadSha256 => Engine == BackupEngineKind.Block
        ? (BlockImage?.Sha256 ?? string.Empty)
        : (Wim?.Sha256 ?? string.Empty);
}

public enum BackupEngineKind
{
    Wim = 0,
    Block = 1
}

public enum BlockCompressionKind
{
    Zstd = 0,
    None = 1
}

public enum FirmwareMode
{
    Uefi
}

public enum SourcePartitionRole
{
    Windows,
    Esp,
    WinRe,
    Recovery,
    Msr,
    Data,
    Other
}

/// <summary>源系统信息（§3.2 source）。</summary>
public sealed record BackupSource
{
    public required string WindowsVersion { get; init; }

    public required string WindowsBuild { get; init; }

    public required string Architecture { get; init; }

    public required string Edition { get; init; }

    public required FirmwareMode FirmwareMode { get; init; }

    public required long SourceDiskSizeBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int PhysicalSectorSize { get; init; }

    /// <summary>源磁盘的分区列表。</summary>
    public required IReadOnlyList<SourcePartition> Partitions { get; init; }

    /// <summary>源系统内的 Windows 盘符（例如 "C:"），取自该系统注册表的 SystemRoot。</summary>
    public required string WindowsDriveLetter { get; init; }

    /// <summary>设备显示名，单独可选。</summary>
    public string? DeviceDisplayName { get; init; }
}

public sealed record SourcePartition
{
    public required Guid TypeGuid { get; init; }

    public required Guid UniqueGuid { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }

    public required SourcePartitionRole Role { get; init; }
}

public enum CaptureMethod
{
    Vss,
    Offline
}

public enum SourceEncryptionState
{
    NotEncrypted,

    /// <summary>BitLocker 已解锁，卷以明文文件进入 WIM。</summary>
    UnlockedCaptured
}

/// <summary>捕获信息（§3.2 capture）。</summary>
public sealed record BackupCapture
{
    public required CaptureMethod Method { get; init; }

    /// <summary>Windows 捕获时间（UTC）。</summary>
    public required DateTimeOffset CapturedUtc { get; init; }

    /// <summary>VSS 写入器状态；离线备份时为 null，不伪造 VSS 状态。</summary>
    public IReadOnlyList<VssWriterStatus>? VssWriters { get; init; }

    public required int ExclusionPolicyVersion { get; init; }

    /// <summary>各 image 的实际来源及时间。</summary>
    public required IReadOnlyList<ImageCaptureSource> ImageSources { get; init; }

    public required SourceEncryptionState SourceEncryption { get; init; }
}

public sealed record VssWriterStatus
{
    public required string WriterName { get; init; }

    public required string State { get; init; }
}

public sealed record ImageCaptureSource
{
    public required int Index { get; init; }

    public required string Source { get; init; }

    public required DateTimeOffset CapturedUtc { get; init; }
}

public enum ImageRole
{
    Windows,
    Esp,
    WinRe
}

/// <summary>清单中的 image 描述（§3.2 images[]）。</summary>
public sealed record ManifestImage
{
    /// <summary>实际 image 索引，从 1 开始。</summary>
    public required int Index { get; init; }

    public required ImageRole Role { get; init; }

    public required int FileCount { get; init; }

    /// <summary>展开上限估计（字节）。</summary>
    public required long ExpandedSizeUpperBoundBytes { get; init; }

    /// <summary>源已用字节。</summary>
    public required long SourceUsedBytes { get; init; }

    /// <summary>来源分区 GUID。</summary>
    public required Guid SourcePartitionGuid { get; init; }
}

public enum WinReKind
{
    SeparateImage,
    WindowsImage,
    Absent
}

/// <summary>WinRE 位置描述（§3.2 winre）。</summary>
public sealed record WinReManifest
{
    public required WinReKind Kind { get; init; }

    /// <summary>映像索引；<see cref="WinReKind.Absent"/> 时为 null。</summary>
    public int? ImageIndex { get; init; }

    /// <summary>归档内文件位置；<see cref="WinReKind.Absent"/> 时为 null。</summary>
    public string? ArchivePath { get; init; }

    /// <summary>winre.wim 大小（字节）；<see cref="WinReKind.Absent"/> 时为 null。</summary>
    public long? WimSizeBytes { get; init; }
}

public enum WimCompression
{
    Lzx,
    Xpress
}

/// <summary>WIM 文件描述（§3.2 wim）。</summary>
public sealed record WimManifest
{
    public required long FileSizeBytes { get; init; }

    public required WimCompression Compression { get; init; }

    /// <summary>完整 SHA-256，64 个十六进制字符。</summary>
    public required string Sha256 { get; init; }
}

/// <summary>整分区有效块镜像文件（<c>.sbk</c>）描述。</summary>
public sealed record BlockImageManifest
{
    public required long FileSizeBytes { get; init; }

    public required BlockCompressionKind Compression { get; init; }

    /// <summary>完整 SHA-256，64 个十六进制字符。</summary>
    public required string Sha256 { get; init; }

    /// <summary>源 Windows 分区精确字节总长（恢复时目标分区长度必须 >= 此值）。</summary>
    public required long SourcePartitionLengthBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int BytesPerCluster { get; init; }

    public required long AllocatedPayloadBytes { get; init; }

    public required long ZeroedExcludeBytes { get; init; }

    public required int ChunkSizeBytes { get; init; }

    public required int ChunkCount { get; init; }
}
