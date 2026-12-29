using SysBack.Core.Devices;

namespace SysBack.Windows.Devices;

/// <summary>
/// 只读设备枚举器（PLAN.md §5.1、TASKS.md T12）。
/// 不分配盘符，不执行任何挂载或写操作；缺失字段均保持 null/Unknown 并注明原因。
/// </summary>
public sealed class WindowsDeviceEnumerator : IDeviceEnumerator
{
    private static readonly Guid GptEspTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid GptLdmMetadataGuid = Guid.Parse("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
    private static readonly Guid GptLdmDataGuid = Guid.Parse("af9b60a0-1431-4f62-bc68-3311714a69ad");

    private readonly IStorageProbe _probe;

    public WindowsDeviceEnumerator()
        : this(new Win32StorageProbe())
    {
    }

    public WindowsDeviceEnumerator(IStorageProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        _probe = probe;
    }

    public DeviceSnapshot Enumerate(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StorageProbeResult raw = _probe.Probe(cancellationToken);

        IReadOnlyList<VolumeInfo> volumes = BuildVolumes(raw.Volumes, raw.Disks);

        // Identify candidate unique IDs per disk and detect duplicates across the snapshot
        var candidateIds = new Dictionary<int, (string? Value, string? Reason)>();
        var idFrequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (RawDiskProbeData rawDisk in raw.Disks)
        {
            (string? candidate, string? reason) = ResolveCandidateUniqueId(rawDisk);
            candidateIds[rawDisk.DiskNumber] = (candidate, reason);
            if (candidate is not null)
            {
                idFrequency[candidate] = idFrequency.GetValueOrDefault(candidate) + 1;
            }
        }

        HashSet<int> bootDiskNumbers = DetermineRunningBootDiskNumbers(volumes, raw.RunningSystemRootPath);

        var disks = new List<DiskInfo>(raw.Disks.Count);
        foreach (RawDiskProbeData rawDisk in raw.Disks.OrderBy(d => d.DiskNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();

            (string? candidateId, string? idReason) = candidateIds[rawDisk.DiskNumber];
            if (candidateId is not null && idFrequency.GetValueOrDefault(candidateId) > 1)
            {
                candidateId = null;
                idReason = "duplicate-unique-id";
            }

            IReadOnlyList<PartitionInfo> partitions = BuildPartitions(rawDisk);
            bool hasLdmGptPartition = partitions.Any(p =>
                p.TypeGuid == GptLdmMetadataGuid || p.TypeGuid == GptLdmDataGuid);
            bool isDynamic = rawDisk.WmiIsDynamic == true || rawDisk.HasMbrLdmPartition || hasLdmGptPartition;
            bool isStorageSpaces = ClassifyIsStorageSpaces(rawDisk);
            bool isVirtual = ClassifyIsFileBackedOrSoftwareVirtualDisk(rawDisk);

            bool isBoot = rawDisk.WmiIsBoot ?? bootDiskNumbers.Contains(rawDisk.DiskNumber);
            bool hasEsp = partitions.Any(p => p.TypeGuid == GptEspTypeGuid);
            bool isSystem = rawDisk.WmiIsSystem ?? (isBoot && hasEsp);

            Guid? diskGuid = rawDisk.DiskGuid;
            string? diskGuidReason = rawDisk.DiskGuidUnavailableReason;
            if (diskGuid is null && string.IsNullOrEmpty(diskGuidReason))
            {
                diskGuidReason = rawDisk.PartitionStyle == PartitionStyle.Mbr
                    ? "mbr-disk-no-gpt-guid"
                    : "disk-guid-unavailable";
            }

            string? sectorReason = (rawDisk.LogicalSectorSize is null || rawDisk.PhysicalSectorSize is null)
                ? (rawDisk.SectorSizeUnavailableReason ?? "sector-size-unavailable")
                : null;

            string? styleReason = rawDisk.PartitionStyle == PartitionStyle.Unknown
                ? (rawDisk.PartitionStyleUnavailableReason ?? "partition-style-unavailable")
                : null;

            string? instanceReason = string.IsNullOrWhiteSpace(rawDisk.DeviceInstanceId)
                ? (rawDisk.DeviceInstanceIdUnavailableReason ?? "device-instance-unavailable")
                : null;

            disks.Add(new DiskInfo
            {
                DiskNumber = rawDisk.DiskNumber,
                DeviceInstanceId = string.IsNullOrWhiteSpace(rawDisk.DeviceInstanceId) ? null : rawDisk.DeviceInstanceId,
                DeviceInstanceIdUnavailableReason = instanceReason,
                PartitionStyle = rawDisk.PartitionStyle,
                PartitionStyleUnavailableReason = styleReason,
                UniqueId = candidateId,
                UniqueIdUnavailableReason = candidateId is null ? idReason : null,
                DiskGuid = diskGuid,
                DiskGuidUnavailableReason = diskGuid is null ? diskGuidReason : null,
                Model = NormalizeOptionalText(rawDisk.Model),
                SizeBytes = rawDisk.SizeBytes,
                LogicalSectorSize = rawDisk.LogicalSectorSize,
                PhysicalSectorSize = rawDisk.PhysicalSectorSize,
                SectorSizeUnavailableReason = sectorReason,
                BusType = rawDisk.BusType,
                IsDynamic = isDynamic,
                IsStorageSpaces = isStorageSpaces,
                IsVirtual = isVirtual,
                IsReadOnly = rawDisk.IsReadOnly,
                IsOffline = rawDisk.IsOffline,
                IsSystem = isSystem,
                IsBoot = isBoot,
                Partitions = partitions,
            });
        }

        return new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks = disks,
            Volumes = volumes,
        };
    }

    /// <summary>
    /// 区分当前宿主系统挂载的文件型/软件虚拟盘（VHD/VHDX/Virtual，按 §5.5、§6.1 排除）
    /// 与 VMware 等虚拟机经来宾存储控制器（NVMe/SAS/SATA/SCSI）呈现的基本磁盘。
    /// </summary>
    public static bool ClassifyIsFileBackedOrSoftwareVirtualDisk(RawDiskProbeData rawDisk)
    {
        if (rawDisk.BusType is StorageBusType.FileBackedVirtual or StorageBusType.Virtual)
        {
            return true;
        }

        string instanceId = rawDisk.DeviceInstanceId ?? string.Empty;
        if (instanceId.Contains(@"\VHDMP\", StringComparison.OrdinalIgnoreCase)
            || instanceId.StartsWith(@"ROOT\VHDMP", StringComparison.OrdinalIgnoreCase)
            || instanceId.Contains("VEN_MSFT&PROD_VIRTUAL_DISK", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(rawDisk.Vendor?.Trim(), "Msft", StringComparison.OrdinalIgnoreCase)
            && string.Equals(rawDisk.Product?.Trim(), "Virtual Disk", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool ClassifyIsStorageSpaces(RawDiskProbeData rawDisk)
    {
        if (rawDisk.BusType == StorageBusType.StorageSpaces)
        {
            return true;
        }

        string instanceId = rawDisk.DeviceInstanceId ?? string.Empty;
        if (instanceId.Contains("SPACEPORT", StringComparison.OrdinalIgnoreCase)
            || instanceId.Contains("PROD_STORAGE_SPACE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(rawDisk.Vendor?.Trim(), "Msft", StringComparison.OrdinalIgnoreCase)
            && string.Equals(rawDisk.Product?.Trim(), "Storage Space", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static (string? Value, string? Reason) ResolveCandidateUniqueId(RawDiskProbeData rawDisk)
    {
        if (!string.IsNullOrWhiteSpace(rawDisk.HardwareUniqueDescriptor))
        {
            return (rawDisk.HardwareUniqueDescriptor.Trim(), null);
        }

        if (rawDisk.SerialNumber is null)
        {
            return (null, rawDisk.SerialNumberUnavailableReason ?? "serial-unavailable");
        }

        string trimmedSerial = rawDisk.SerialNumber.Trim();
        if (trimmedSerial.Length == 0)
        {
            return (null, "serial-empty");
        }

        return (trimmedSerial, null);
    }

    private static IReadOnlyList<PartitionInfo> BuildPartitions(RawDiskProbeData rawDisk)
    {
        const long GptBasicDataReadOnlyBit = 0x1000_0000_0000_0000L;
        var list = new List<PartitionInfo>(rawDisk.Partitions.Count);

        foreach (RawPartitionProbeData p in rawDisk.Partitions.OrderBy(x => x.OffsetBytes))
        {
            bool gptReadOnly = p.GptAttributes is long attrs && (attrs & GptBasicDataReadOnlyBit) != 0;
            list.Add(new PartitionInfo
            {
                PartitionNumber = p.PartitionNumber,
                TypeGuid = p.TypeGuid,
                TypeGuidUnavailableReason = p.TypeGuid is null
                    ? (p.TypeGuidUnavailableReason ?? (rawDisk.PartitionStyle == PartitionStyle.Mbr ? "mbr-partition-no-type-guid" : "type-guid-unavailable"))
                    : null,
                UniqueGuid = p.UniqueGuid,
                UniqueGuidUnavailableReason = p.UniqueGuid is null
                    ? (p.UniqueGuidUnavailableReason ?? (rawDisk.PartitionStyle == PartitionStyle.Mbr ? "mbr-partition-no-unique-guid" : "unique-guid-unavailable"))
                    : null,
                OffsetBytes = p.OffsetBytes,
                LengthBytes = p.LengthBytes,
                GptAttributes = p.GptAttributes,
                Name = NormalizeOptionalText(p.Name),
                IsReadOnly = p.IsReadOnly || rawDisk.IsReadOnly || gptReadOnly,
            });
        }

        return list;
    }

    private static IReadOnlyList<VolumeInfo> BuildVolumes(
        IReadOnlyList<RawVolumeProbeData> rawVolumes,
        IReadOnlyList<RawDiskProbeData> rawDisks)
    {
        Dictionary<int, RawDiskProbeData> disksByNumber = rawDisks.ToDictionary(d => d.DiskNumber);
        var volumes = new List<VolumeInfo>(rawVolumes.Count);

        foreach (RawVolumeProbeData rawVol in rawVolumes)
        {
            List<string> normalizedMounts = rawVol.MountPoints
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Select(m => m.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            char? driveLetter = ExtractDriveLetter(normalizedMounts);

            var correlatedExtents = new List<VolumeDiskExtent>(rawVol.Extents.Count);
            foreach (VolumeDiskExtent ext in rawVol.Extents)
            {
                int? partNumber = ext.PartitionNumber;
                if (partNumber is null && disksByNumber.TryGetValue(ext.DiskNumber, out RawDiskProbeData? disk))
                {
                    RawPartitionProbeData? match = disk.Partitions.FirstOrDefault(p =>
                        p.OffsetBytes == ext.OffsetBytes && p.LengthBytes == ext.LengthBytes);
                    partNumber = match?.PartitionNumber;
                }

                correlatedExtents.Add(new VolumeDiskExtent
                {
                    DiskNumber = ext.DiskNumber,
                    PartitionNumber = partNumber,
                    OffsetBytes = ext.OffsetBytes,
                    LengthBytes = ext.LengthBytes,
                });
            }

            volumes.Add(new VolumeInfo
            {
                VolumeGuid = rawVol.VolumeGuid,
                VolumeGuidUnavailableReason = rawVol.VolumeGuid is null
                    ? (rawVol.VolumeGuidUnavailableReason ?? "volume-guid-unavailable")
                    : null,
                VolumePath = NormalizeOptionalText(rawVol.VolumePath),
                DriveLetter = driveLetter,
                MountPoints = normalizedMounts,
                FileSystem = NormalizeOptionalText(rawVol.FileSystem),
                FileSystemUnavailableReason = string.IsNullOrWhiteSpace(rawVol.FileSystem)
                    ? (rawVol.FileSystemUnavailableReason ?? "filesystem-unavailable")
                    : null,
                Label = NormalizeOptionalText(rawVol.Label),
                SizeBytes = rawVol.SizeBytes,
                FreeBytes = rawVol.FreeBytes,
                CapacityUnavailableReason = (rawVol.SizeBytes is null || rawVol.FreeBytes is null)
                    ? (rawVol.CapacityUnavailableReason ?? "capacity-unavailable")
                    : null,
                IsReadOnly = rawVol.IsReadOnly || rawVol.IsOpticalDrive,
                IsOffline = rawVol.IsOffline,
                BitLockerState = rawVol.BitLockerState,
                BitLockerStateUnavailableReason = rawVol.BitLockerState == BitLockerState.Unknown
                    ? (rawVol.BitLockerStateUnavailableReason ?? "bitlocker-status-unavailable")
                    : null,
                DiskExtents = correlatedExtents,
            });
        }

        return volumes;
    }

    private static HashSet<int> DetermineRunningBootDiskNumbers(
        IReadOnlyList<VolumeInfo> volumes,
        string? runningSystemRootPath)
    {
        var result = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(runningSystemRootPath)
            || runningSystemRootPath.Length < 2
            || runningSystemRootPath[1] != ':')
        {
            return result;
        }

        char sysLetter = char.ToUpperInvariant(runningSystemRootPath[0]);
        if (sysLetter == 'X')
        {
            // X: is reserved for WinPE ramdisk, not a physical OS disk
            return result;
        }

        VolumeInfo? osVolume = volumes.FirstOrDefault(v =>
            v.DriveLetter is char dl && char.ToUpperInvariant(dl) == sysLetter);
        if (osVolume is not null)
        {
            foreach (VolumeDiskExtent ext in osVolume.DiskExtents)
            {
                result.Add(ext.DiskNumber);
            }
        }

        return result;
    }

    private static char? ExtractDriveLetter(IReadOnlyList<string> mountPoints)
    {
        foreach (string mp in mountPoints)
        {
            if ((mp.Length == 2 || (mp.Length == 3 && (mp[2] == '\\' || mp[2] == '/')))
                && char.IsAsciiLetter(mp[0])
                && mp[1] == ':')
            {
                return char.ToUpperInvariant(mp[0]);
            }
        }

        return null;
    }

    private static string? NormalizeOptionalText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim();
    }
}
