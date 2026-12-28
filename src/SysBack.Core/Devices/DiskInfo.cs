namespace SysBack.Core.Devices;

public enum StorageBusType
{
    Unknown,
    Scsi,
    Atapi,
    Ata,
    Ieee1394,
    Ssa,
    FibreChannel,
    Usb,
    Raid,
    Iscsi,
    Sas,
    Sata,
    Sd,
    Mmc,
    Virtual,
    FileBackedVirtual,
    StorageSpaces,
    Nvme,
    Scm,
    Ufs
}

public enum PartitionStyle
{
    Unknown,
    Mbr,
    Gpt
}

/// <summary>物理盘信息（§5.1）。盘号仅是定位提示，不能单独作为身份。</summary>
public sealed record DiskInfo
{
    /// <summary>运行时盘号，仅用于定位提示，不能作为设备身份。</summary>
    public required int DiskNumber { get; init; }

    public string? DeviceInstanceId { get; init; }

    public string? DeviceInstanceIdUnavailableReason { get; init; }

    /// <summary>分区表样式（GPT/MBR）；未知时填写原因。</summary>
    public required PartitionStyle PartitionStyle { get; init; }

    public string? PartitionStyleUnavailableReason { get; init; }

    /// <summary>可靠唯一标识（序列号或其他可核验标识）；不可得时为 null 并填写原因。</summary>
    public string? UniqueId { get; init; }

    public string? UniqueIdUnavailableReason { get; init; }

    /// <summary>GPT 磁盘 GUID；不可得时为 null 并填写原因。</summary>
    public Guid? DiskGuid { get; init; }

    public string? DiskGuidUnavailableReason { get; init; }

    public string? Model { get; init; }

    public required long SizeBytes { get; init; }

    public int? LogicalSectorSize { get; init; }

    public int? PhysicalSectorSize { get; init; }

    public string? SectorSizeUnavailableReason { get; init; }

    public required StorageBusType BusType { get; init; }

    public required bool IsDynamic { get; init; }

    public required bool IsStorageSpaces { get; init; }

    public required bool IsVirtual { get; init; }

    public required bool IsReadOnly { get; init; }

    public required bool IsOffline { get; init; }

    /// <summary>操作系统报告的“包含系统卷”标记；在 PE 中须结合启动源另行核对。</summary>
    public required bool IsSystem { get; init; }

    /// <summary>操作系统报告的“引导盘”标记；在 PE 中须结合启动源另行核对。</summary>
    public required bool IsBoot { get; init; }

    public required IReadOnlyList<PartitionInfo> Partitions { get; init; }
}
