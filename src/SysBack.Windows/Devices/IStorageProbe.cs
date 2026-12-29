using SysBack.Core.Devices;

namespace SysBack.Windows.Devices;

/// <summary>底层只读存储探测接口，隔离 Win32/WMI 调用以保证单元测试不访问真实磁盘。</summary>
public interface IStorageProbe
{
    StorageProbeResult Probe(CancellationToken cancellationToken = default);
}

public sealed record StorageProbeResult
{
    public required IReadOnlyList<RawDiskProbeData> Disks { get; init; }

    public required IReadOnlyList<RawVolumeProbeData> Volumes { get; init; }

    public string? RunningSystemRootPath { get; init; }
}

public sealed record RawDiskProbeData
{
    public required int DiskNumber { get; init; }

    public string? DeviceInstanceId { get; init; }

    public string? DeviceInstanceIdUnavailableReason { get; init; }

    public string? Vendor { get; init; }

    public string? Product { get; init; }

    public string? Model { get; init; }

    public string? SerialNumber { get; init; }

    public string? SerialNumberUnavailableReason { get; init; }

    public string? HardwareUniqueDescriptor { get; init; }

    public required long SizeBytes { get; init; }

    public int? LogicalSectorSize { get; init; }

    public int? PhysicalSectorSize { get; init; }

    public string? SectorSizeUnavailableReason { get; init; }

    public required StorageBusType BusType { get; init; }

    public required PartitionStyle PartitionStyle { get; init; }

    public string? PartitionStyleUnavailableReason { get; init; }

    public Guid? DiskGuid { get; init; }

    public string? DiskGuidUnavailableReason { get; init; }

    public bool IsReadOnly { get; init; }

    public bool IsOffline { get; init; }

    public bool HasMbrLdmPartition { get; init; }

    public bool? WmiIsDynamic { get; init; }

    public bool? WmiIsSystem { get; init; }

    public bool? WmiIsBoot { get; init; }

    public required IReadOnlyList<RawPartitionProbeData> Partitions { get; init; }
}

public sealed record RawPartitionProbeData
{
    public required int PartitionNumber { get; init; }

    public Guid? TypeGuid { get; init; }

    public string? TypeGuidUnavailableReason { get; init; }

    public Guid? UniqueGuid { get; init; }

    public string? UniqueGuidUnavailableReason { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }

    public long? GptAttributes { get; init; }

    public string? Name { get; init; }

    public bool IsReadOnly { get; init; }
}

public sealed record RawVolumeProbeData
{
    public Guid? VolumeGuid { get; init; }

    public string? VolumeGuidUnavailableReason { get; init; }

    public string? VolumePath { get; init; }

    public required IReadOnlyList<string> MountPoints { get; init; }

    public string? FileSystem { get; init; }

    public string? FileSystemUnavailableReason { get; init; }

    public string? Label { get; init; }

    public long? SizeBytes { get; init; }

    public long? FreeBytes { get; init; }

    public string? CapacityUnavailableReason { get; init; }

    public bool IsReadOnly { get; init; }

    public bool IsOffline { get; init; }

    public bool IsOpticalDrive { get; init; }

    public BitLockerState BitLockerState { get; init; } = BitLockerState.Unknown;

    public string? BitLockerStateUnavailableReason { get; init; }

    public required IReadOnlyList<VolumeDiskExtent> Extents { get; init; }
}
