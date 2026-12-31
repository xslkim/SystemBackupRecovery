using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;

namespace SysBack.Windows.Devices;

/// <summary>
/// 基于 Win32 SetupAPI / DeviceIoControl / 卷枚举的严格只读存储探测器。
/// 所有句柄均以 <c>dwDesiredAccess = 0</c> 打开，绝不执行任何写入或挂载操作。
/// </summary>
public sealed class Win32StorageProbe : IStorageProbe
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;

    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlDiskIsWritable = 0x00070024;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    private const int ErrorAccessDenied = 5;
    private const int ErrorWriteProtect = 19;
    private const int ErrorNotReady = 21;
    private const int ErrorMoreData = 234;
    private const int ErrorInsufficientBuffer = 122;
    private const uint FileReadOnlyVolume = 0x00080000;
    private const uint DriveCdRom = 5;

    private static readonly Guid GuidDevInterfaceDisk = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    public StorageProbeResult Probe(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        (Dictionary<string, (BitLockerState State, string? Reason)> bitLockerByDrive, string? bitLockerGlobalError) =
            TryQueryBitLockerStatesReadOnly();

        IReadOnlyList<RawDiskProbeData> disks = ProbeDisks(cancellationToken);
        IReadOnlyList<RawVolumeProbeData> volumes = ProbeVolumes(bitLockerByDrive, bitLockerGlobalError, cancellationToken);

        return new StorageProbeResult
        {
            Disks = disks,
            Volumes = volumes,
            RunningSystemRootPath = Environment.SystemDirectory,
        };
    }

    private static IReadOnlyList<RawDiskProbeData> ProbeDisks(CancellationToken cancellationToken)
    {
        var list = new List<RawDiskProbeData>();
        Guid classGuid = GuidDevInterfaceDisk;
        IntPtr devInfoSet = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfoSet == new IntPtr(-1) || devInfoSet == IntPtr.Zero)
        {
            return list;
        }

        try
        {
            uint index = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var interfaceData = new SpDeviceInterfaceData
                {
                    CbSize = Marshal.SizeOf<SpDeviceInterfaceData>(),
                };

                if (!SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref classGuid, index, ref interfaceData))
                {
                    break;
                }

                index++;
                RawDiskProbeData? disk = ProbeSingleDiskInterface(devInfoSet, ref interfaceData);
                if (disk is not null)
                {
                    list.Add(disk);
                }
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return list;
    }

    private static RawDiskProbeData? ProbeSingleDiskInterface(IntPtr devInfoSet, ref SpDeviceInterfaceData interfaceData)
    {
        var devInfoData = new SpDevInfoData
        {
            CbSize = Marshal.SizeOf<SpDevInfoData>(),
        };

        _ = SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, IntPtr.Zero, 0, out int requiredSize, ref devInfoData);
        if (requiredSize <= 4)
        {
            return null;
        }

        IntPtr detailPtr = Marshal.AllocHGlobal(requiredSize);
        string? devicePath;
        try
        {
            Marshal.WriteInt32(detailPtr, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, detailPtr, requiredSize, out _, ref devInfoData))
            {
                return null;
            }

            devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailPtr, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(detailPtr);
        }

        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return null;
        }

        string? instanceId = null;
        string? instanceReason = null;
        var instanceSb = new StringBuilder(512);
        if (SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfoData, instanceSb, instanceSb.Capacity, out _))
        {
            instanceId = instanceSb.ToString();
        }
        else
        {
            instanceReason = FormatWin32Reason(Marshal.GetLastWin32Error());
        }

        using SafeFileHandle handle = CreateFileW(devicePath, 0, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        if (!TryGetDiskNumber(handle, out int diskNumber))
        {
            return null;
        }

        (string? vendor, string? product, string? model, string? serial, string? serialReason, StorageBusType busType) =
            QueryStorageDeviceDescriptor(handle);
        string? hardwareUniqueDesc = QueryHardwareUniqueDescriptor(handle);

        (int? logicalSector, int? physicalSector, string? sectorReason) = QuerySectorAlignment(handle);
        (long diskSizeBytes, int? geomBytesPerSector) = QueryGeometryEx(handle);
        if (logicalSector is null && geomBytesPerSector is int bps and > 0)
        {
            logicalSector = bps;
            physicalSector ??= bps;
            sectorReason = null;
        }

        bool isReadOnly = QueryIsReadOnly(handle);
        (PartitionStyle style, string? styleReason, Guid? diskGuid, string? diskGuidReason, bool hasMbrLdm, IReadOnlyList<RawPartitionProbeData> partitions) =
            QueryDriveLayout(handle);

        return new RawDiskProbeData
        {
            DiskNumber = diskNumber,
            DeviceInstanceId = instanceId,
            DeviceInstanceIdUnavailableReason = instanceReason,
            Vendor = vendor,
            Product = product,
            Model = model,
            SerialNumber = serial,
            SerialNumberUnavailableReason = serialReason,
            HardwareUniqueDescriptor = hardwareUniqueDesc,
            SizeBytes = diskSizeBytes,
            LogicalSectorSize = logicalSector,
            PhysicalSectorSize = physicalSector,
            SectorSizeUnavailableReason = sectorReason,
            BusType = busType,
            PartitionStyle = style,
            PartitionStyleUnavailableReason = styleReason,
            DiskGuid = diskGuid,
            DiskGuidUnavailableReason = diskGuidReason,
            IsReadOnly = isReadOnly,
            IsOffline = false,
            HasMbrLdmPartition = hasMbrLdm,
            Partitions = partitions,
        };
    }

    private static bool TryGetDiskNumber(SafeFileHandle handle, out int diskNumber)
    {
        byte[] buf = new byte[16];
        if (DeviceIoControl(handle, IoctlStorageGetDeviceNumber, null, 0, buf, buf.Length, out int returned, IntPtr.Zero)
            && returned >= 12)
        {
            diskNumber = BitConverter.ToInt32(buf, 4);
            return diskNumber >= 0;
        }

        diskNumber = -1;
        return false;
    }

    private static (string? Vendor, string? Product, string? Model, string? Serial, string? SerialReason, StorageBusType BusType)
        QueryStorageDeviceDescriptor(SafeFileHandle handle)
    {
        byte[] query = new byte[12]; // PropertyId = 0 (StorageDeviceProperty), QueryType = 0 (PropertyStandardQuery)
        byte[] buf = new byte[1024];

        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, buf, buf.Length, out int returned, IntPtr.Zero)
            || returned < 36)
        {
            int err = Marshal.GetLastWin32Error();
            return (null, null, null, null, FormatWin32Reason(err), StorageBusType.Unknown);
        }

        int vendorOff = BitConverter.ToInt32(buf, 12);
        int productOff = BitConverter.ToInt32(buf, 16);
        int serialOff = BitConverter.ToInt32(buf, 24);
        int rawBus = BitConverter.ToInt32(buf, 28);

        string? vendor = ReadNullTerminatedAscii(buf, returned, vendorOff);
        string? product = ReadNullTerminatedAscii(buf, returned, productOff);
        string? serial = ReadNullTerminatedAscii(buf, returned, serialOff);

        string? model = CombineModel(vendor, product);
        string? serialReason = null;
        if (serialOff <= 0)
        {
            serial = null;
            serialReason = "not-reported-by-device";
        }
        else if (string.IsNullOrWhiteSpace(serial))
        {
            serial = null;
            serialReason = "serial-empty";
        }

        return (vendor, product, model, serial, serialReason, MapBusType(rawBus));
    }

    /// <summary>
    /// 读取只读 VPD Page 0x83 (<c>StorageDeviceIdProperty = 2</c>) 设备级唯一描述符（如 NVMe 命名空间 EUI-64 / NGUID / NAA），
    /// 解决同一控制器下多块 NVMe 空白盘共用控制器序列号导致 <c>UniqueId</c> 重复的问题。
    /// </summary>
    public static string? ParseStorageDeviceIdDescriptorBuffer(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < 12)
        {
            return null;
        }

        int count = BitConverter.ToInt32(buf.Slice(8, 4));
        if (count <= 0)
        {
            return null;
        }

        string? bestValue = null;
        int bestPriority = int.MaxValue;
        int offset = 12;

        for (int i = 0; i < count && offset + 16 <= buf.Length; i++)
        {
            int codeSet = BitConverter.ToInt32(buf.Slice(offset, 4));
            int idType = BitConverter.ToInt32(buf.Slice(offset + 4, 4));
            ushort idSize = BitConverter.ToUInt16(buf.Slice(offset + 8, 2));
            ushort nextOffset = BitConverter.ToUInt16(buf.Slice(offset + 10, 2));
            int association = BitConverter.ToInt32(buf.Slice(offset + 12, 4));

            if (association == 0 && idSize > 0 && offset + 16 + idSize <= buf.Length) // 0 = StorageIdAssocDevice
            {
                ReadOnlySpan<byte> idBytes = buf.Slice(offset + 16, idSize);
                (int priority, string? formatted) = (idType, codeSet) switch
                {
                    (2, 1) => (1, $"eui.{Convert.ToHexString(idBytes)}"), // StorageIdTypeEUI64 (Binary)
                    (3, 1) => (2, $"naa.{Convert.ToHexString(idBytes)}"), // StorageIdTypeFCPHName / NAA (Binary)
                    (8, 2 or 3) => (3, Encoding.UTF8.GetString(idBytes).TrimEnd('\0').Trim()), // ScsiNameString
                    _ => (99, null)
                };

                if (!string.IsNullOrWhiteSpace(formatted) && priority < bestPriority)
                {
                    bestPriority = priority;
                    bestValue = formatted;
                }
            }

            if (nextOffset == 0)
            {
                break;
            }

            offset += nextOffset;
        }

        return bestValue;
    }

    private static string? QueryHardwareUniqueDescriptor(SafeFileHandle handle)
    {
        byte[] query = new byte[12];
        BitConverter.GetBytes(2).CopyTo(query, 0); // PropertyId = 2 (StorageDeviceIdProperty), QueryType = 0
        byte[] buf = new byte[1024];

        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, buf, buf.Length, out int returned, IntPtr.Zero)
            || returned < 28)
        {
            return null;
        }

        return ParseStorageDeviceIdDescriptorBuffer(buf.AsSpan(0, returned));
    }

    private static (int? Logical, int? Physical, string? Reason) QuerySectorAlignment(SafeFileHandle handle)
    {
        byte[] query = new byte[12];
        BitConverter.GetBytes(6).CopyTo(query, 0); // StorageAccessAlignmentProperty = 6
        byte[] buf = new byte[64];

        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, buf, buf.Length, out int returned, IntPtr.Zero)
            || returned < 28)
        {
            return (null, null, FormatWin32Reason(Marshal.GetLastWin32Error()));
        }

        int logical = BitConverter.ToInt32(buf, 16);
        int physical = BitConverter.ToInt32(buf, 20);
        if (logical <= 0 || physical <= 0)
        {
            return (null, null, "sector-alignment-invalid");
        }

        return (logical, physical, null);
    }

    private static (long SizeBytes, int? BytesPerSector) QueryGeometryEx(SafeFileHandle handle)
    {
        byte[] buf = new byte[128];
        if (DeviceIoControl(handle, IoctlDiskGetDriveGeometryEx, null, 0, buf, buf.Length, out int returned, IntPtr.Zero)
            && returned >= 32)
        {
            int bps = BitConverter.ToInt32(buf, 20);
            long diskSize = BitConverter.ToInt64(buf, 24);
            return (Math.Max(0L, diskSize), bps > 0 ? bps : null);
        }

        return (0L, null);
    }

    private static bool QueryIsReadOnly(SafeFileHandle handle)
    {
        if (DeviceIoControl(handle, IoctlDiskIsWritable, null, 0, null, 0, out _, IntPtr.Zero))
        {
            return false;
        }

        return Marshal.GetLastWin32Error() == ErrorWriteProtect;
    }

    private static (
        PartitionStyle Style,
        string? StyleReason,
        Guid? DiskGuid,
        string? DiskGuidReason,
        bool HasMbrLdm,
        IReadOnlyList<RawPartitionProbeData> Partitions)
        QueryDriveLayout(SafeFileHandle handle)
    {
        int bufferSize = 48 + (128 * 144);
        byte[] buf = new byte[bufferSize];
        bool ok = DeviceIoControl(handle, IoctlDiskGetDriveLayoutEx, null, 0, buf, buf.Length, out int returned, IntPtr.Zero);
        int err = ok ? 0 : Marshal.GetLastWin32Error();

        if (!ok && (err == ErrorMoreData || err == ErrorInsufficientBuffer))
        {
            buf = new byte[48 + (512 * 144)];
            ok = DeviceIoControl(handle, IoctlDiskGetDriveLayoutEx, null, 0, buf, buf.Length, out returned, IntPtr.Zero);
            err = ok ? 0 : Marshal.GetLastWin32Error();
        }

        if (!ok || returned < 48)
        {
            string reason = FormatWin32Reason(err);
            return (PartitionStyle.Unknown, reason, null, reason, false, []);
        }

        int rawStyle = BitConverter.ToInt32(buf, 0);
        int partitionCount = BitConverter.ToInt32(buf, 4);

        PartitionStyle style = rawStyle switch
        {
            0 => PartitionStyle.Mbr,
            1 => PartitionStyle.Gpt,
            _ => PartitionStyle.Unknown,
        };

        Guid? diskGuid = null;
        string? diskGuidReason = null;
        if (style == PartitionStyle.Gpt)
        {
            var g = new Guid(buf.AsSpan(8, 16));
            if (g != Guid.Empty)
            {
                diskGuid = g;
            }
            else
            {
                diskGuidReason = "gpt-disk-guid-empty";
            }
        }
        else if (style == PartitionStyle.Mbr)
        {
            diskGuidReason = "mbr-disk-no-gpt-guid";
        }
        else
        {
            diskGuidReason = "raw-uninitialized-disk";
        }

        const int EntrySize = 144;
        int maxEntries = Math.Min(Math.Max(0, partitionCount), (returned - 48) / EntrySize);
        var partitions = new List<RawPartitionProbeData>(maxEntries);
        bool hasMbrLdm = false;

        for (int i = 0; i < maxEntries; i++)
        {
            int entryOff = 48 + (i * EntrySize);
            int entryStyle = BitConverter.ToInt32(buf, entryOff);
            long startOffset = BitConverter.ToInt64(buf, entryOff + 8);
            long length = BitConverter.ToInt64(buf, entryOff + 16);
            int partNumber = BitConverter.ToInt32(buf, entryOff + 24);

            if (length <= 0)
            {
                continue;
            }

            if (entryStyle == 0)
            {
                byte mbrType = buf[entryOff + 32];
                if (mbrType == 0)
                {
                    continue;
                }

                if (mbrType == 0x42)
                {
                    hasMbrLdm = true;
                }

                partitions.Add(new RawPartitionProbeData
                {
                    PartitionNumber = partNumber,
                    OffsetBytes = startOffset,
                    LengthBytes = length,
                    TypeGuid = null,
                    TypeGuidUnavailableReason = "mbr-partition-no-type-guid",
                    UniqueGuid = null,
                    UniqueGuidUnavailableReason = "mbr-partition-no-unique-guid",
                });
            }
            else if (entryStyle == 1)
            {
                var typeGuid = new Guid(buf.AsSpan(entryOff + 32, 16));
                var uniqueGuid = new Guid(buf.AsSpan(entryOff + 48, 16));
                if (typeGuid == Guid.Empty)
                {
                    continue;
                }

                long attrs = BitConverter.ToInt64(buf, entryOff + 64);
                string name = Encoding.Unicode.GetString(buf, entryOff + 72, 72).TrimEnd('\0');

                partitions.Add(new RawPartitionProbeData
                {
                    PartitionNumber = partNumber,
                    OffsetBytes = startOffset,
                    LengthBytes = length,
                    TypeGuid = typeGuid,
                    UniqueGuid = uniqueGuid == Guid.Empty ? null : uniqueGuid,
                    UniqueGuidUnavailableReason = uniqueGuid == Guid.Empty ? "gpt-unique-guid-empty" : null,
                    GptAttributes = attrs,
                    Name = string.IsNullOrWhiteSpace(name) ? null : name,
                });
            }
        }

        if (style == PartitionStyle.Mbr && partitions.Count == 0 && BitConverter.ToUInt32(buf, 8) == 0u)
        {
            style = PartitionStyle.Unknown;
            diskGuidReason = "raw-uninitialized-disk";
        }

        string? styleReason = style == PartitionStyle.Unknown ? "raw-uninitialized-disk" : null;
        return (style, styleReason, diskGuid, diskGuidReason, hasMbrLdm, partitions);
    }

    private static IReadOnlyList<RawVolumeProbeData> ProbeVolumes(
        Dictionary<string, (BitLockerState State, string? Reason)> bitLockerByDrive,
        string? bitLockerGlobalError,
        CancellationToken cancellationToken)
    {
        var list = new List<RawVolumeProbeData>();
        var volumeNameSb = new StringBuilder(260);
        IntPtr findHandle = FindFirstVolumeW(volumeNameSb, (uint)volumeNameSb.Capacity);
        if (findHandle == new IntPtr(-1) || findHandle == IntPtr.Zero)
        {
            return list;
        }

        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                string volumeGuidPath = volumeNameSb.ToString();
                RawVolumeProbeData? vol = ProbeSingleVolume(volumeGuidPath, bitLockerByDrive, bitLockerGlobalError);
                if (vol is not null)
                {
                    list.Add(vol);
                }

                volumeNameSb.Clear();
                volumeNameSb.EnsureCapacity(260);
            }
            while (FindNextVolumeW(findHandle, volumeNameSb, (uint)volumeNameSb.Capacity));
        }
        finally
        {
            _ = FindVolumeClose(findHandle);
        }

        return list;
    }

    private static RawVolumeProbeData? ProbeSingleVolume(
        string volumeGuidPathWithSlash,
        Dictionary<string, (BitLockerState State, string? Reason)> bitLockerByDrive,
        string? bitLockerGlobalError)
    {
        if (string.IsNullOrWhiteSpace(volumeGuidPathWithSlash))
        {
            return null;
        }

        Guid? volumeGuid = TryParseVolumeGuidFromPath(volumeGuidPathWithSlash);
        IReadOnlyList<string> mountPoints = QueryVolumeMountPoints(volumeGuidPathWithSlash);
        uint driveType = GetDriveTypeW(volumeGuidPathWithSlash);
        bool isOptical = driveType == DriveCdRom;

        string? fileSystem = null;
        string? fsReason = null;
        string? label = null;
        bool fsReadOnly = false;

        var labelSb = new StringBuilder(261);
        var fsSb = new StringBuilder(261);
        if (GetVolumeInformationW(
                volumeGuidPathWithSlash,
                labelSb,
                labelSb.Capacity,
                out _,
                out _,
                out uint fsFlags,
                fsSb,
                fsSb.Capacity))
        {
            fileSystem = fsSb.ToString();
            label = labelSb.Length > 0 ? labelSb.ToString() : null;
            fsReadOnly = (fsFlags & FileReadOnlyVolume) != 0;
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            fsReason = err == ErrorNotReady ? "media-not-present-or-locked" : FormatWin32Reason(err);
        }

        long? totalBytes = null;
        long? freeBytes = null;
        string? capReason = null;
        if (GetDiskFreeSpaceExW(volumeGuidPathWithSlash, out _, out ulong total, out ulong free))
        {
            totalBytes = total <= long.MaxValue ? (long)total : null;
            freeBytes = free <= long.MaxValue ? (long)free : null;
        }
        else
        {
            capReason = FormatWin32Reason(Marshal.GetLastWin32Error());
        }

        IReadOnlyList<VolumeDiskExtent> extents = QueryVolumeExtents(volumeGuidPathWithSlash);

        BitLockerState blState = isOptical ? BitLockerState.NotEncrypted : BitLockerState.Unknown;
        string? blReason = isOptical ? null : (bitLockerGlobalError ?? "bitlocker-not-queried-for-unmounted-volume");

        if (!isOptical)
        {
            string? matchedKey = null;
            if (volumeGuid is Guid vg)
            {
                string guidToken = vg.ToString("D");
                if (bitLockerByDrive.ContainsKey(guidToken))
                {
                    matchedKey = guidToken;
                }
            }

            if (matchedKey is null)
            {
                string? driveKey = mountPoints.FirstOrDefault(m =>
                    m.Length >= 2 && char.IsAsciiLetter(m[0]) && m[1] == ':');
                if (driveKey is not null)
                {
                    string normalizedDrive = $"{char.ToUpperInvariant(driveKey[0])}:";
                    if (bitLockerByDrive.ContainsKey(normalizedDrive))
                    {
                        matchedKey = normalizedDrive;
                    }
                }
            }

            if (matchedKey is not null && bitLockerByDrive.TryGetValue(matchedKey, out (BitLockerState State, string? Reason) entry))
            {
                blState = entry.State;
                blReason = entry.Reason;
            }
        }

        return new RawVolumeProbeData
        {
            VolumeGuid = volumeGuid,
            VolumeGuidUnavailableReason = volumeGuid is null ? "unrecognized-volume-guid-path" : null,
            VolumePath = volumeGuidPathWithSlash,
            MountPoints = mountPoints,
            FileSystem = fileSystem,
            FileSystemUnavailableReason = fsReason,
            Label = label,
            SizeBytes = totalBytes,
            FreeBytes = freeBytes,
            CapacityUnavailableReason = capReason,
            IsReadOnly = fsReadOnly || isOptical,
            IsOffline = false,
            IsOpticalDrive = isOptical,
            BitLockerState = blState,
            BitLockerStateUnavailableReason = blState == BitLockerState.Unknown ? blReason : null,
            Extents = extents,
        };
    }

    internal static IReadOnlyList<VolumeDiskExtent> QueryVolumeExtents(string volumeGuidPathWithSlash)
    {
        string devicePath = volumeGuidPathWithSlash.TrimEnd('\\');
        using SafeFileHandle handle = CreateFileW(devicePath, 0, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return [];
        }

        byte[] buf = new byte[8 + (32 * 24)];
        if (!DeviceIoControl(handle, IoctlVolumeGetVolumeDiskExtents, null, 0, buf, buf.Length, out int returned, IntPtr.Zero)
            || returned < 8)
        {
            return [];
        }

        int count = BitConverter.ToInt32(buf, 0);
        int maxCount = Math.Min(Math.Max(0, count), (returned - 8) / 24);
        var extents = new List<VolumeDiskExtent>(maxCount);

        for (int i = 0; i < maxCount; i++)
        {
            int off = 8 + (i * 24);
            extents.Add(new VolumeDiskExtent
            {
                DiskNumber = BitConverter.ToInt32(buf, off),
                PartitionNumber = null,
                OffsetBytes = BitConverter.ToInt64(buf, off + 8),
                LengthBytes = BitConverter.ToInt64(buf, off + 16),
            });
        }

        return extents;
    }

    private static IReadOnlyList<string> QueryVolumeMountPoints(string volumeGuidPathWithSlash)
    {
        char[] buf = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(volumeGuidPathWithSlash, buf, (uint)buf.Length, out uint required))
        {
            if (Marshal.GetLastWin32Error() != ErrorMoreData || required == 0 || required > 32768)
            {
                return [];
            }

            buf = new char[required];
            if (!GetVolumePathNamesForVolumeNameW(volumeGuidPathWithSlash, buf, (uint)buf.Length, out required))
            {
                return [];
            }
        }

        var results = new List<string>();
        int start = 0;
        int limit = (int)Math.Min(required, (uint)buf.Length);
        for (int i = 0; i < limit; i++)
        {
            if (buf[i] == '\0')
            {
                if (i > start)
                {
                    results.Add(new string(buf, start, i - start));
                }

                start = i + 1;
                if (start < limit && buf[start] == '\0')
                {
                    break;
                }
            }
        }

        return results;
    }

    internal static Guid? TryParseVolumeGuidFromPath(string path)
    {
        int openBrace = path.IndexOf('{');
        int closeBrace = openBrace >= 0 ? path.IndexOf('}', openBrace + 1) : -1;
        if (openBrace >= 0 && closeBrace > openBrace)
        {
            ReadOnlySpan<char> inner = path.AsSpan(openBrace + 1, closeBrace - openBrace - 1);
            if (Guid.TryParse(inner, out Guid guid) && guid != Guid.Empty)
            {
                return guid;
            }
        }

        return null;
    }

    private static (Dictionary<string, (BitLockerState State, string? Reason)> Map, string? GlobalError)
        TryQueryBitLockerStatesReadOnly()
    {
        var map = new Dictionary<string, (BitLockerState, string?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null)
            {
                return (map, "wmi-locator-unavailable");
            }

            object? locator = Activator.CreateInstance(locatorType);
            if (locator is null)
            {
                return (map, "wmi-locator-unavailable");
            }

            object? services = locatorType.InvokeMember(
                "ConnectServer",
                BindingFlags.InvokeMethod,
                null,
                locator,
                [".", @"root\CIMV2\Security\MicrosoftVolumeEncryption"]);
            if (services is null)
            {
                return (map, "wmi-bitlocker-namespace-unavailable");
            }

            object? results = services.GetType().InvokeMember(
                "ExecQuery",
                BindingFlags.InvokeMethod,
                null,
                services,
                ["SELECT DeviceID, DriveLetter, ConversionStatus, LockStatus FROM Win32_EncryptableVolume"]);

            if (results is IEnumerable enumerable)
            {
                foreach (object? item in enumerable)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    Type itemType = item.GetType();
                    string? deviceId = itemType.InvokeMember("DeviceID", BindingFlags.GetProperty, null, item, null) as string;
                    string? driveLetter = itemType.InvokeMember("DriveLetter", BindingFlags.GetProperty, null, item, null) as string;
                    object? convObj = itemType.InvokeMember("ConversionStatus", BindingFlags.GetProperty, null, item, null);
                    object? lockObj = itemType.InvokeMember("LockStatus", BindingFlags.GetProperty, null, item, null);

                    int conv = convObj is not null ? Convert.ToInt32(convObj, System.Globalization.CultureInfo.InvariantCulture) : -1;
                    int lockStatus = lockObj is not null ? Convert.ToInt32(lockObj, System.Globalization.CultureInfo.InvariantCulture) : -1;

                    BitLockerState state = (conv, lockStatus) switch
                    {
                        (_, 1) => BitLockerState.Locked,
                        (0, 0) => BitLockerState.NotEncrypted,
                        (> 0, 0) => BitLockerState.Unlocked,
                        _ => BitLockerState.Unknown,
                    };
                    string? reason = state == BitLockerState.Unknown ? "wmi-bitlocker-indeterminate" : null;

                    if (!string.IsNullOrWhiteSpace(driveLetter))
                    {
                        map[driveLetter.Trim()] = (state, reason);
                    }

                    if (!string.IsNullOrWhiteSpace(deviceId) && TryParseVolumeGuidFromPath(deviceId) is Guid devGuid)
                    {
                        map[devGuid.ToString("D")] = (state, reason);
                    }
                }
            }

            return (map, null);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is COMException comEx && (uint)comEx.HResult == 0x80041003u)
        {
            return (map, "wmi-access-denied");
        }
        catch (COMException comEx) when ((uint)comEx.HResult == 0x80041003u)
        {
            return (map, "wmi-access-denied");
        }
        catch (UnauthorizedAccessException)
        {
            return (map, "wmi-access-denied");
        }
        catch
        {
            return (map, "wmi-unavailable");
        }
    }

    private static StorageBusType MapBusType(int raw) => raw switch
    {
        0x01 => StorageBusType.Scsi,
        0x02 => StorageBusType.Atapi,
        0x03 => StorageBusType.Ata,
        0x04 => StorageBusType.Ieee1394,
        0x05 => StorageBusType.Ssa,
        0x06 => StorageBusType.FibreChannel,
        0x07 => StorageBusType.Usb,
        0x08 => StorageBusType.Raid,
        0x09 => StorageBusType.Iscsi,
        0x0A => StorageBusType.Sas,
        0x0B => StorageBusType.Sata,
        0x0C => StorageBusType.Sd,
        0x0D => StorageBusType.Mmc,
        0x0E => StorageBusType.Virtual,
        0x0F => StorageBusType.FileBackedVirtual,
        0x10 => StorageBusType.StorageSpaces,
        0x11 => StorageBusType.Nvme,
        0x12 => StorageBusType.Scm,
        0x13 => StorageBusType.Ufs,
        _ => StorageBusType.Unknown,
    };

    private static string? ReadNullTerminatedAscii(byte[] buffer, int validLen, int offset)
    {
        if (offset <= 0 || offset >= validLen)
        {
            return null;
        }

        int end = offset;
        while (end < validLen && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    private static string? CombineModel(string? vendor, string? product)
    {
        string v = vendor?.Trim() ?? string.Empty;
        string p = product?.Trim() ?? string.Empty;
        if (v.Length == 0 && p.Length == 0)
        {
            return null;
        }

        if (v.Length == 0 || p.StartsWith(v, StringComparison.OrdinalIgnoreCase))
        {
            return p;
        }

        if (p.Length == 0)
        {
            return v;
        }

        return $"{v} {p}";
    }

    private static string FormatWin32Reason(int win32Error) =>
        win32Error == ErrorAccessDenied ? "access-denied" : $"win32-error-{win32Error}";

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int CbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public int CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet,
        ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData,
        int deviceInterfaceDetailDataSize,
        out int requiredSize,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        StringBuilder deviceInstanceId,
        int deviceInstanceIdSize,
        out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW(StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolumeW(IntPtr hFindVolume, StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName,
        [Out] char[] lpszVolumePathNames,
        uint cchBufferLength,
        out uint lpcchReturnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        int nFileSystemNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);
}
