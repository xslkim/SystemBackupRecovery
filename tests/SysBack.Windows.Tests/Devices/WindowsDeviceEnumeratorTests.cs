using SysBack.Core.Devices;
using SysBack.Windows.Devices;
using Xunit;

namespace SysBack.Windows.Tests.Devices;

public sealed class WindowsDeviceEnumeratorTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * MiB;

    [Fact]
    public void Enumerate_DistinguishesFileBackedVirtualDiskFromVmwareGuestControllerBasicDisk()
    {
        var probe = new FakeStorageProbe
        {
            Disks =
            [
                new RawDiskProbeData
                {
                    DiskNumber = 0,
                    DeviceInstanceId = @"PCI\VEN_15AD&DEV_07F0\0000",
                    Model = "VMware Virtual NVMe Disk",
                    Vendor = "VMware",
                    Product = "VMware Virtual NVMe Disk",
                    SerialNumber = "VMW-SYNTH-NVME-0001",
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Nvme,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("10000000-0000-4000-8000-000000000001"),
                    IsReadOnly = false,
                    IsOffline = false,
                    Partitions =
                    [
                        new RawPartitionProbeData
                        {
                            PartitionNumber = 1,
                            OffsetBytes = 1 * MiB,
                            LengthBytes = 200 * MiB,
                            TypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"),
                            UniqueGuid = Guid.Parse("20000000-0000-4000-8000-000000000001"),
                        },
                        new RawPartitionProbeData
                        {
                            PartitionNumber = 2,
                            OffsetBytes = 201 * MiB,
                            LengthBytes = 100 * GiB,
                            TypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"),
                            UniqueGuid = Guid.Parse("20000000-0000-4000-8000-000000000002"),
                        },
                    ],
                },
                new RawDiskProbeData
                {
                    DiskNumber = 1,
                    DeviceInstanceId = @"SCSI\DISK&VEN_MSFT&PROD_VIRTUAL_DISK\2&1F4ADFFE&0&000001",
                    Model = "Msft Virtual Disk",
                    Vendor = "Msft",
                    Product = "Virtual Disk",
                    SerialNumber = "VHDX-SYNTH-0002",
                    SizeBytes = 64 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.FileBackedVirtual,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("10000000-0000-4000-8000-000000000002"),
                    IsReadOnly = false,
                    IsOffline = false,
                    Partitions = [],
                },
            ],
            Volumes =
            [
                new RawVolumeProbeData
                {
                    VolumeGuid = Guid.Parse("30000000-0000-4000-8000-000000000001"),
                    VolumePath = @"\\?\Volume{30000000-0000-4000-8000-000000000001}\",
                    MountPoints = [@"C:\"],
                    FileSystem = "NTFS",
                    Label = "OS",
                    SizeBytes = 100 * GiB,
                    FreeBytes = 60 * GiB,
                    BitLockerState = BitLockerState.Unlocked,
                    Extents =
                    [
                        new VolumeDiskExtent
                        {
                            DiskNumber = 0,
                            PartitionNumber = 2,
                            OffsetBytes = 201 * MiB,
                            LengthBytes = 100 * GiB,
                        },
                    ],
                },
            ],
            RunningSystemRootPath = @"C:\Windows",
        };

        var enumerator = new WindowsDeviceEnumerator(probe);
        DeviceSnapshot snapshot = enumerator.Enumerate(TestContext.Current.CancellationToken);

        Assert.NotEqual(Guid.Empty, snapshot.EnumerationId);
        Assert.Equal(2, snapshot.Disks.Count);

        DiskInfo vmwareGuestDisk = snapshot.Disks.Single(d => d.DiskNumber == 0);
        DiskInfo hostMountedVhdx = snapshot.Disks.Single(d => d.DiskNumber == 1);

        Assert.False(vmwareGuestDisk.IsVirtual);
        Assert.True(vmwareGuestDisk.IsBoot);
        Assert.True(vmwareGuestDisk.IsSystem);
        Assert.True(hostMountedVhdx.IsVirtual);
    }

    [Fact]
    public void Enumerate_EmptyOrDuplicateSerialNumbers_SetsNullUniqueIdWithExplicitReason()
    {
        const string duplicateSerial = "DUP-USB-BRIDGE-9999";
        var probe = new FakeStorageProbe
        {
            Disks =
            [
                new RawDiskProbeData
                {
                    DiskNumber = 1,
                    DeviceInstanceId = @"USBSTOR\DISK&VEN_GENERIC&PROD_BRIDGE\1",
                    SerialNumber = "   ",
                    SizeBytes = 32 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    PartitionStyle = PartitionStyle.Mbr,
                    Partitions = [],
                },
                new RawDiskProbeData
                {
                    DiskNumber = 2,
                    DeviceInstanceId = @"USBSTOR\DISK&VEN_GENERIC&PROD_BRIDGE\2",
                    SerialNumber = duplicateSerial,
                    SizeBytes = 64 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("40000000-0000-4000-8000-000000000002"),
                    Partitions = [],
                },
                new RawDiskProbeData
                {
                    DiskNumber = 3,
                    DeviceInstanceId = @"USBSTOR\DISK&VEN_GENERIC&PROD_BRIDGE\3",
                    SerialNumber = duplicateSerial,
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("40000000-0000-4000-8000-000000000003"),
                    Partitions = [],
                },
            ],
            Volumes = [],
        };

        var enumerator = new WindowsDeviceEnumerator(probe);
        DeviceSnapshot snapshot = enumerator.Enumerate(TestContext.Current.CancellationToken);

        DiskInfo emptySerialDisk = snapshot.Disks.Single(d => d.DiskNumber == 1);
        Assert.Null(emptySerialDisk.UniqueId);
        Assert.Equal("serial-empty", emptySerialDisk.UniqueIdUnavailableReason);

        DiskInfo dupA = snapshot.Disks.Single(d => d.DiskNumber == 2);
        DiskInfo dupB = snapshot.Disks.Single(d => d.DiskNumber == 3);
        Assert.Null(dupA.UniqueId);
        Assert.Null(dupB.UniqueId);
        Assert.Equal("duplicate-unique-id", dupA.UniqueIdUnavailableReason);
        Assert.Equal("duplicate-unique-id", dupB.UniqueIdUnavailableReason);
    }

    [Fact]
    public void Enumerate_CrossDiskVolumeCustomMountPointsHiddenVolumesAndOpticalDriveWithoutExtents()
    {
        var probe = new FakeStorageProbe
        {
            Disks =
            [
                new RawDiskProbeData
                {
                    DiskNumber = 0,
                    DeviceInstanceId = @"SCSI\DISK\0",
                    SerialNumber = "SYNTH-DISK-A",
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Sata,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("50000000-0000-4000-8000-000000000001"),
                    Partitions =
                    [
                        // LDM metadata partition -> marks disk as Dynamic!
                        new RawPartitionProbeData
                        {
                            PartitionNumber = 1,
                            OffsetBytes = 1 * MiB,
                            LengthBytes = 1 * MiB,
                            TypeGuid = Guid.Parse("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3"),
                            UniqueGuid = Guid.Parse("51000000-0000-4000-8000-000000000001"),
                        },
                    ],
                },
                new RawDiskProbeData
                {
                    DiskNumber = 1,
                    DeviceInstanceId = @"SCSI\DISK\1",
                    SerialNumber = "SYNTH-DISK-B",
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Sata,
                    PartitionStyle = PartitionStyle.Unknown,
                    PartitionStyleUnavailableReason = "access-denied",
                    DiskGuidUnavailableReason = "access-denied",
                    Partitions = [],
                },
            ],
            Volumes =
            [
                // Hidden volume without drive letter
                new RawVolumeProbeData
                {
                    VolumeGuid = Guid.Parse("60000000-0000-4000-8000-000000000001"),
                    VolumePath = @"\\?\Volume{60000000-0000-4000-8000-000000000001}\",
                    MountPoints = [],
                    FileSystem = "FAT32",
                    SizeBytes = 100 * MiB,
                    FreeBytes = 70 * MiB,
                    BitLockerState = BitLockerState.Unknown,
                    BitLockerStateUnavailableReason = "wmi-access-denied",
                    Extents =
                    [
                        new VolumeDiskExtent
                        {
                            DiskNumber = 0,
                            PartitionNumber = 2,
                            OffsetBytes = 2 * MiB,
                            LengthBytes = 100 * MiB,
                        },
                    ],
                },
                // Spanned cross-disk volume mounted only under a directory mount point
                new RawVolumeProbeData
                {
                    VolumeGuid = Guid.Parse("60000000-0000-4000-8000-000000000002"),
                    VolumePath = @"\\?\Volume{60000000-0000-4000-8000-000000000002}\",
                    MountPoints = [@"C:\Mounts\Archive\"],
                    FileSystem = "NTFS",
                    SizeBytes = 80 * GiB,
                    FreeBytes = 40 * GiB,
                    BitLockerState = BitLockerState.NotEncrypted,
                    Extents =
                    [
                        new VolumeDiskExtent { DiskNumber = 0, OffsetBytes = 200 * MiB, LengthBytes = 40 * GiB },
                        new VolumeDiskExtent { DiskNumber = 1, OffsetBytes = 200 * MiB, LengthBytes = 40 * GiB },
                    ],
                },
                // Read-only optical drive (ISO in WinPE) with no hard-disk byte extents
                new RawVolumeProbeData
                {
                    VolumeGuid = Guid.Parse("60000000-0000-4000-8000-000000000003"),
                    VolumePath = @"\\?\Volume{60000000-0000-4000-8000-000000000003}\",
                    MountPoints = [@"E:\"],
                    FileSystem = "UDF",
                    Label = "SYSBACK_PE",
                    IsReadOnly = true,
                    IsOpticalDrive = true,
                    BitLockerState = BitLockerState.NotEncrypted,
                    Extents = [],
                },
            ],
        };

        var enumerator = new WindowsDeviceEnumerator(probe);
        DeviceSnapshot snapshot = enumerator.Enumerate(TestContext.Current.CancellationToken);

        Assert.True(snapshot.Disks.Single(d => d.DiskNumber == 0).IsDynamic);

        DiskInfo restrictedDisk = snapshot.Disks.Single(d => d.DiskNumber == 1);
        Assert.Equal(PartitionStyle.Unknown, restrictedDisk.PartitionStyle);
        Assert.Equal("access-denied", restrictedDisk.PartitionStyleUnavailableReason);
        Assert.Null(restrictedDisk.DiskGuid);
        Assert.Equal("access-denied", restrictedDisk.DiskGuidUnavailableReason);

        VolumeInfo hiddenVol = snapshot.Volumes.Single(v => v.VolumeGuid == Guid.Parse("60000000-0000-4000-8000-000000000001"));
        Assert.Null(hiddenVol.DriveLetter);
        Assert.Empty(hiddenVol.MountPoints);
        Assert.Equal(BitLockerState.Unknown, hiddenVol.BitLockerState);
        Assert.Equal("wmi-access-denied", hiddenVol.BitLockerStateUnavailableReason);

        VolumeInfo spannedMountedVol = snapshot.Volumes.Single(v => v.VolumeGuid == Guid.Parse("60000000-0000-4000-8000-000000000002"));
        Assert.Null(spannedMountedVol.DriveLetter);
        Assert.Contains(@"C:\Mounts\Archive\", spannedMountedVol.MountPoints);
        Assert.Equal(2, spannedMountedVol.DiskExtents.Count);

        VolumeInfo opticalVol = snapshot.Volumes.Single(v => v.VolumeGuid == Guid.Parse("60000000-0000-4000-8000-000000000003"));
        Assert.Equal('E', opticalVol.DriveLetter);
        Assert.True(opticalVol.IsReadOnly);
        Assert.Empty(opticalVol.DiskExtents);
    }

    [Fact]
    public void Enumerate_DiskNumberReuseAcrossHotSwap_ChangesEnumerationIdAndDeviceIdentity()
    {
        var probe = new FakeStorageProbe
        {
            Disks =
            [
                new RawDiskProbeData
                {
                    DiskNumber = 2,
                    DeviceInstanceId = @"USBSTOR\DISK\FIRST",
                    SerialNumber = "SYNTH-USB-FIRST",
                    SizeBytes = 32 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("70000000-0000-4000-8000-000000000001"),
                    Partitions = [],
                },
            ],
            Volumes = [],
        };

        var enumerator = new WindowsDeviceEnumerator(probe);
        DeviceSnapshot beforeSwap = enumerator.Enumerate(TestContext.Current.CancellationToken);

        probe.Disks =
        [
            new RawDiskProbeData
            {
                DiskNumber = 2, // Same runtime DiskNumber reused by OS!
                DeviceInstanceId = @"USBSTOR\DISK\SECOND",
                SerialNumber = "SYNTH-USB-SECOND",
                SizeBytes = 32 * GiB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 512,
                BusType = StorageBusType.Usb,
                PartitionStyle = PartitionStyle.Gpt,
                DiskGuid = Guid.Parse("70000000-0000-4000-8000-000000000002"),
                Partitions = [],
            },
        ];

        DeviceSnapshot afterSwap = enumerator.Enumerate(TestContext.Current.CancellationToken);

        Assert.NotEqual(beforeSwap.EnumerationId, afterSwap.EnumerationId);
        Assert.Equal(beforeSwap.Disks[0].DiskNumber, afterSwap.Disks[0].DiskNumber);
        Assert.NotEqual(beforeSwap.Disks[0].UniqueId, afterSwap.Disks[0].UniqueId);
        Assert.NotEqual(beforeSwap.Disks[0].DiskGuid, afterSwap.Disks[0].DiskGuid);

        // Masking helper never leaks the raw serial number
        string masked = DeviceIdentityMasker.MaskSerialOrUniqueId("SYNTH-USB-SECOND");
        Assert.DoesNotContain("SYNTH-USB-SECOND", masked, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseStorageDeviceIdDescriptorBuffer_ExtractsDeviceEui64_AndIgnoresControllerAssociation()
    {
        // Build 2 STORAGE_IDENTIFIER entries:
        // Entry 0: Association = 2 (Target/Controller) -> must be ignored!
        // Entry 1: Association = 0 (Device), CodeSet = 1 (Binary), Type = 2 (EUI64), 16 bytes
        byte[] eui16 = Convert.FromHexString("C351C466454541F4000C29627210CABD");
        byte[] buf = new byte[12 + 24 + 32];
        BitConverter.GetBytes(1).CopyTo(buf, 0);          // Version
        BitConverter.GetBytes(buf.Length).CopyTo(buf, 4); // Size
        BitConverter.GetBytes(2).CopyTo(buf, 8);          // NumberOfIdentifiers = 2

        // Entry 0 at offset 12 (size 24)
        BitConverter.GetBytes(1).CopyTo(buf, 12);         // CodeSet = Binary
        BitConverter.GetBytes(2).CopyTo(buf, 16);         // Type = EUI64
        BitConverter.GetBytes((ushort)8).CopyTo(buf, 20); // IdentifierSize = 8
        BitConverter.GetBytes((ushort)24).CopyTo(buf, 22);// NextOffset = 24
        BitConverter.GetBytes(2).CopyTo(buf, 24);         // Association = 2 (Target/Controller -> ignore!)

        // Entry 1 at offset 36 (size 32)
        BitConverter.GetBytes(1).CopyTo(buf, 36);          // CodeSet = Binary
        BitConverter.GetBytes(2).CopyTo(buf, 40);          // Type = EUI64
        BitConverter.GetBytes((ushort)16).CopyTo(buf, 44); // IdentifierSize = 16
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 46);  // NextOffset = 0
        BitConverter.GetBytes(0).CopyTo(buf, 48);          // Association = 0 (Device!)
        eui16.CopyTo(buf, 52);                             // Identifier at +16

        string? parsed = Win32StorageProbe.ParseStorageDeviceIdDescriptorBuffer(buf);
        Assert.Equal("eui.C351C466454541F4000C29627210CABD", parsed);
    }

    [Fact(Explicit = true)]
    [Trait("Category", "HostReadOnlyProbe")]
    public void HostNormalPrivilegeReadOnlyEnumeration_CompletesAndMasksAllSerialNumbers()
    {
        var enumerator = new WindowsDeviceEnumerator();
        DeviceSnapshot snapshot = enumerator.Enumerate(TestContext.Current.CancellationToken);

        Assert.NotEqual(Guid.Empty, snapshot.EnumerationId);
        Assert.NotEmpty(snapshot.Disks);
        Assert.NotEmpty(snapshot.Volumes);

        ITestOutputHelper? output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"HostReadOnlyProbe: disks={snapshot.Disks.Count}, volumes={snapshot.Volumes.Count}");
        foreach (DiskInfo disk in snapshot.Disks)
        {
            string maskedId = DeviceIdentityMasker.MaskSerialOrUniqueId(disk.UniqueId);
            if (!string.IsNullOrEmpty(disk.UniqueId))
            {
                Assert.DoesNotContain(disk.UniqueId, maskedId, StringComparison.OrdinalIgnoreCase);
            }

            if (disk.PartitionStyle == PartitionStyle.Unknown)
            {
                Assert.False(string.IsNullOrWhiteSpace(disk.PartitionStyleUnavailableReason));
            }

            output?.WriteLine(
                $"  Disk#{disk.DiskNumber}: bus={disk.BusType} sizeGiB={disk.SizeBytes / GiB} " +
                $"sector={disk.LogicalSectorSize}/{disk.PhysicalSectorSize}(reason={disk.SectorSizeUnavailableReason}) " +
                $"style={disk.PartitionStyle}(reason={disk.PartitionStyleUnavailableReason}) " +
                $"id={maskedId}(reason={disk.UniqueIdUnavailableReason}) " +
                $"isBoot={disk.IsBoot} isSystem={disk.IsSystem} isVirtual={disk.IsVirtual} parts={disk.Partitions.Count}");
        }

        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            if (vol.BitLockerState == BitLockerState.Unknown)
            {
                Assert.False(string.IsNullOrWhiteSpace(vol.BitLockerStateUnavailableReason));
            }

            output?.WriteLine(
                $"  Volume: drive={vol.DriveLetter} fs={vol.FileSystem}(reason={vol.FileSystemUnavailableReason}) " +
                $"bl={vol.BitLockerState}(reason={vol.BitLockerStateUnavailableReason}) extents={vol.DiskExtents.Count}");
        }
    }

    private sealed class FakeStorageProbe : IStorageProbe
    {
        public IReadOnlyList<RawDiskProbeData> Disks { get; set; } = [];

        public IReadOnlyList<RawVolumeProbeData> Volumes { get; set; } = [];

        public string? RunningSystemRootPath { get; set; }

        public StorageProbeResult Probe(CancellationToken cancellationToken) =>
            new()
            {
                Disks = Disks,
                Volumes = Volumes,
                RunningSystemRootPath = RunningSystemRootPath,
            };
    }
}
