namespace SysBack.Core.Devices;

public enum BitLockerState
{
    NotEncrypted,
    Unlocked,
    Locked,
    Unknown
}

/// <summary>卷在物理盘上的字节区间（IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS）。</summary>
public sealed record VolumeDiskExtent
{
    public required int DiskNumber { get; init; }

    public int? PartitionNumber { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }
}

/// <summary>卷信息（§5.1）。包括无盘符卷、挂载点卷和跨盘卷。</summary>
public sealed record VolumeInfo
{
    /// <summary>卷 GUID；不可得时为 null 并填写原因。</summary>
    public Guid? VolumeGuid { get; init; }

    public string? VolumeGuidUnavailableReason { get; init; }

    /// <summary>卷接口路径（例如 \\?\Volume{guid}\）；不可得时为 null。</summary>
    public string? VolumePath { get; init; }

    /// <summary>盘符（例如 'C'）；无盘符卷为 null。</summary>
    public char? DriveLetter { get; init; }

    /// <summary>全部挂载点（盘符根和自定义目录挂载点）。</summary>
    public required IReadOnlyList<string> MountPoints { get; init; }

    /// <summary>文件系统名称（例如 NTFS、FAT32、exFAT）；不可得时为 null 并填写原因。</summary>
    public string? FileSystem { get; init; }

    public string? FileSystemUnavailableReason { get; init; }

    public string? Label { get; init; }

    public long? SizeBytes { get; init; }

    public long? FreeBytes { get; init; }

    public string? CapacityUnavailableReason { get; init; }

    public required bool IsReadOnly { get; init; }

    public required bool IsOffline { get; init; }

    public required BitLockerState BitLockerState { get; init; }

    public string? BitLockerStateUnavailableReason { get; init; }

    /// <summary>卷对应的全部物理盘区间；跨盘卷包含多个区间。</summary>
    public required IReadOnlyList<VolumeDiskExtent> DiskExtents { get; init; }
}
