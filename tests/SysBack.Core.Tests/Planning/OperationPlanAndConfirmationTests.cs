using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using Xunit;

namespace SysBack.Core.Tests.Planning;

public sealed class OperationPlanAndConfirmationTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * MiB;
    private const string ValidHashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ValidHashB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static readonly Guid Disk0Guid = Guid.Parse("10000000-0000-4000-8000-000000000000");
    private static readonly Guid Disk1Guid = Guid.Parse("10000000-0000-4000-8000-000000000001");
    private static readonly Guid Disk2Guid = Guid.Parse("10000000-0000-4000-8000-000000000002");

    private static readonly Guid EspPartGuid = Guid.Parse("20000000-0000-4000-8000-000000000001");
    private static readonly Guid MsrPartGuid = Guid.Parse("20000000-0000-4000-8000-000000000002");
    private static readonly Guid WinPartGuid = Guid.Parse("20000000-0000-4000-8000-000000000003");
    private static readonly Guid DataPartGuid = Guid.Parse("20000000-0000-4000-8000-000000000004");
    private static readonly Guid LinuxOrLockedPartGuid = Guid.Parse("20000000-0000-4000-8000-000000000005");

    private static readonly Guid EspVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000001");
    private static readonly Guid WinVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000003");
    private static readonly Guid DataVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000004");
    private static readonly Guid ExtBackupVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000011");
    private static readonly Guid UsbBootVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000021");

    [Fact]
    public void BackupOnSameDiskPreservedPartition_ModeASucceedsAndProtectsBackup_ModeBRejectsEvenWithExternalCopy()
    {
        DeviceSnapshot snapshot = CreateStandardMultiDiskSnapshot();
        var backupOnPreservedPartitionD = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(80 * GiB, 40 * GiB),
            BackupId = Guid.Parse("99999999-0000-4000-8000-000000000001"),
        };
        var externalBackupOnDisk1 = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.Parse("99999999-0000-4000-8000-000000000002"),
        };

        // Mode A using the backup stored on Disk 0's preserved D: partition -> ALLOWED!
        PlanningEvaluationResult<OperationPlan> modeAResult = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = backupOnPreservedPartitionD,
            AllDetectedBackups = [backupOnPreservedPartitionD],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });

        Assert.True(modeAResult.IsSuccess);
        Assert.Contains(modeAResult.Value!.ProtectedRanges, r =>
            r.DiskNumber == 0 && r.Reason == "backup-volume" && r.Range == backupOnPreservedPartitionD.VolumeRange);

        // Mode B targeting Disk 0 while selecting external backup on Disk 1,
        // when Disk 0 STILL has a recognized backup on D: -> REJECTED! (§5.1 table row 2)
        PlanningEvaluationResult<OperationPlan> modeBRejected = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1, backupOnPreservedPartitionD],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            WinReContentSizeBytes = 600 * MiB,
        });

        Assert.False(modeBRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.SourceConflict, modeBRejected.Error!.Id);
    }

    [Fact]
    public void ModeA_ConflictWithBackupVolumeOrBootDisk_IsRejected()
    {
        DeviceSnapshot snapshot = CreateStandardMultiDiskSnapshot();
        var backupInsideTargetWindows = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(217 * MiB, 70 * GiB),
            BackupId = Guid.NewGuid(),
        };

        // 1. Active backup overlaps Mode A target Windows partition -> SourceConflict
        PlanningEvaluationResult<OperationPlan> overlapConflict = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = backupInsideTargetWindows,
            AllDetectedBackups = [backupInsideTargetWindows],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });

        Assert.False(overlapConflict.IsSuccess);
        Assert.Equal(SysBackErrorId.SourceConflict, overlapConflict.Error!.Id);

        // 2. Attempting to target the WinPE boot USB disk (Disk 2) in Mode B -> BootDiskConflict
        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.NewGuid(),
        };

        PlanningEvaluationResult<OperationPlan> bootDiskConflict = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 2,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });

        Assert.False(bootDiskConflict.IsSuccess);
        Assert.Equal(SysBackErrorId.BootDiskConflict, bootDiskConflict.Error!.Id);
    }

    [Fact]
    public void BootSource_UniqueOpticalIsoWithoutDiskExtentsAllowed_UnknownOrAmbiguousBootSourceForbidden()
    {
        Guid isoVolGuid = Guid.Parse("30000000-0000-4000-8000-000000000099");
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        var opticalVolume = new VolumeInfo
        {
            VolumeGuid = isoVolGuid,
            VolumePath = $@"\\?\Volume{{{isoVolGuid}}}\",
            DriveLetter = 'E',
            MountPoints = [@"E:\"],
            FileSystem = "UDF",
            Label = "SYSBACK_ISO",
            SizeBytes = 650 * MiB,
            FreeBytes = 0,
            IsReadOnly = true,
            IsOffline = false,
            BitLockerState = BitLockerState.NotEncrypted,
            DiskExtents = [], // Optical drive has NO hard-disk extents!
        };

        DeviceSnapshot snapshotWithIso = baseSnap with
        {
            Volumes = [.. baseSnap.Volumes, opticalVolume],
        };

        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.NewGuid(),
        };

        // 1. Unique optical ISO boot source succeeds for valid physical target Disk 0
        PlanningEvaluationResult<OperationPlan> isoBootOk = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshotWithIso,
            BootSource = BootSourceResolution.UniqueOpticalDrive(isoVolGuid),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.True(isoBootOk.IsSuccess);

        // 2. Unknown or multiple-match boot source forbids all writes -> BootDiskConflict
        PlanningEvaluationResult<OperationPlan> unknownBoot = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshotWithIso,
            BootSource = BootSourceResolution.UnknownOrAmbiguous("multiple-ramdisk-candidates"),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(unknownBoot.IsSuccess);
        Assert.Equal(SysBackErrorId.BootDiskConflict, unknownBoot.Error!.Id);
    }

    [Fact]
    public void BootSource_DetachedAfterRamdiskBoot_AllowsRestoreOnReusedDiskNumber_WhileStillProtectingReinsertedOrAdditionalRescueMedia()
    {
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.NewGuid(),
        };

        // 1. Rescue USB (originally Disk 2, SN="SN-USB-BOOT-002") was unplugged after WinPE loaded into RAM,
        //    and a brand-new blank target HDD took over Disk 2 with a different UniqueId ("SN-NEW-TARGET-HDD")!
        DiskInfo replacedDisk2 = new()
        {
            DiskNumber = 2,
            DeviceInstanceId = @"USBSTOR\DISK&VEN_NEW&PROD_HDD\2",
            UniqueId = "SN-NEW-TARGET-HDD",
            Model = "New Replacement SSD",
            PartitionStyle = PartitionStyle.Unknown,
            SizeBytes = 256 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            BusType = StorageBusType.Usb,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = false,
            IsBoot = false,
            Partitions = [],
        };

        DeviceSnapshot snapAfterSwap = baseSnap with
        {
            Disks = [.. baseSnap.Disks.Where(d => d.DiskNumber != 2), replacedDisk2],
            Volumes = [.. baseSnap.Volumes.Where(v => v.DiskExtents.All(e => e.DiskNumber != 2))],
        };

        // 1a. Detached boot source allows restoring onto Disk 0 AND onto the newly plugged Disk 2!
        BootSourceResolution detachedBoot = BootSourceResolution.DetachedAfterRamdiskBoot(
            bootDiskUniqueId: "SN-USB-BOOT-002",
            bootMediaId: "MEDIA-002");

        PlanningEvaluationResult<OperationPlan> modeBOnDisk0 = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapAfterSwap,
            BootSource = detachedBoot,
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.True(modeBOnDisk0.IsSuccess);

        PlanningEvaluationResult<OperationPlan> modeBOnReusedDisk2 = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapAfterSwap,
            BootSource = detachedBoot,
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 2,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.True(modeBOnReusedDisk2.IsSuccess);

        // 1b. Stale PhysicalDisk(2, bootDiskUniqueId="SN-USB-BOOT-002") without refresh detects disk-number reuse mismatch!
        PlanningEvaluationResult<OperationPlan> staleMismatch = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapAfterSwap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(2, bootDiskUniqueId: "SN-USB-BOOT-002"),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(staleMismatch.IsSuccess);
        Assert.Equal(SysBackErrorId.BootDiskConflict, staleMismatch.Error!.Id);

        // 2. If the original rescue USB is re-inserted at Disk 3 (same UniqueId) OR another rescue USB is at Disk 4, BOTH are protected!
        DiskInfo reinsertedUsbAt3 = baseSnap.Disks.Single(d => d.DiskNumber == 2) with
        {
            DiskNumber = 3,
            UniqueId = "SN-USB-BOOT-002",
        };
        DeviceSnapshot snapWithReinserted = snapAfterSwap with
        {
            Disks = [.. snapAfterSwap.Disks, reinsertedUsbAt3],
        };

        PlanningEvaluationResult<OperationPlan> blockedReinserted = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapWithReinserted,
            BootSource = detachedBoot,
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 3,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(blockedReinserted.IsSuccess);
        Assert.Equal(SysBackErrorId.BootDiskConflict, blockedReinserted.Error!.Id);
    }

    [Fact]
    public void UnrecognizedOrLockedPartitions_ModeAAgnosticOnNonTarget_ModeARepartitionOnTarget_ModeBRequiresPerPartitionAck()
    {
        // Add an unrecognized Linux/ext4 partition (no readable Windows FS) on Disk 0
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        DiskInfo disk0 = baseSnap.Disks.Single(d => d.DiskNumber == 0);
        var linuxPartition = new PartitionInfo
        {
            PartitionNumber = 5,
            TypeGuid = Guid.Parse("0fc63daf-8483-4772-8e79-3d69d8477de4"),
            UniqueGuid = LinuxOrLockedPartGuid,
            OffsetBytes = 120 * GiB,
            LengthBytes = 10 * GiB,
            IsReadOnly = false,
        };

        DiskInfo disk0WithLinux = disk0 with
        {
            SizeBytes = 140 * GiB,
            Partitions = [.. disk0.Partitions, linuxPartition],
        };

        DeviceSnapshot snapWithUnrecognizedNonTarget = baseSnap with
        {
            Disks = [disk0WithLinux, .. baseSnap.Disks.Where(d => d.DiskNumber != 0)],
        };

        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.NewGuid(),
        };

        // 1. Mode A ignores unrecognized NON-target partition and keeps it preserved -> SUCCESS
        PlanningEvaluationResult<OperationPlan> modeANonTargetOk = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapWithUnrecognizedNonTarget,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            EspArchiveDestinationDiskNumber = 1,
            EspArchiveDestinationRange = new ByteRange(1 * MiB, 200 * GiB),
        });
        Assert.True(modeANonTargetOk.IsSuccess);

        // 2. Mode A when TARGET Windows volume is locked/unrecognized -> RepartitionRequired!
        VolumeInfo lockedWinVol = snapWithUnrecognizedNonTarget.Volumes.Single(v => v.VolumeGuid == WinVolGuid) with
        {
            FileSystem = null,
            BitLockerState = BitLockerState.Locked,
        };
        DeviceSnapshot snapLockedTargetWin = snapWithUnrecognizedNonTarget with
        {
            Volumes = [lockedWinVol, .. snapWithUnrecognizedNonTarget.Volumes.Where(v => v.VolumeGuid != WinVolGuid)],
        };

        PlanningEvaluationResult<OperationPlan> modeALockedTarget = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapLockedTargetWin,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            EspArchiveDestinationDiskNumber = 1,
            EspArchiveDestinationRange = new ByteRange(1 * MiB, 200 * GiB),
        });
        Assert.False(modeALockedTarget.IsSuccess);
        Assert.Equal(SysBackErrorId.RepartitionRequired, modeALockedTarget.Error!.Id);

        // 3. Mode B on snapWithUnrecognizedNonTarget WITHOUT per-partition acknowledgment -> REJECTED!
        PlanningEvaluationResult<OperationPlan> modeBWithoutAck = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapWithUnrecognizedNonTarget,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            AcknowledgedUninspectedPartitionRanges = [],
        });
        Assert.False(modeBWithoutAck.IsSuccess);
        Assert.Equal(SysBackErrorId.VolumeInUse, modeBWithoutAck.Error!.Id);

        // 4. Mode B WITH explicit per-partition acknowledgment of linuxPartition range -> SUCCEEDS!
        PlanningEvaluationResult<OperationPlan> modeBWithAck = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapWithUnrecognizedNonTarget,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            AcknowledgedUninspectedPartitionRanges = [new ByteRange(linuxPartition.OffsetBytes, linuxPartition.LengthBytes)],
        });
        Assert.True(modeBWithAck.IsSuccess);
    }

    [Fact]
    public void DynamicDiskStorageSpacesNoReliableIdentityAndMultipleUnselectedEsps_AreAllRejected()
    {
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.NewGuid(),
        };

        // 1. Dynamic disk -> UnsupportedFile
        DeviceSnapshot dynamicSnap = ReplaceDisk0(baseSnap, d => d with { IsDynamic = true });
        PlanningEvaluationResult<OperationPlan> dynRes = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = dynamicSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(dynRes.IsSuccess);
        Assert.Equal(SysBackErrorId.UnsupportedFile, dynRes.Error!.Id);

        // 2. Storage Spaces -> UnsupportedFile
        DeviceSnapshot spacesSnap = ReplaceDisk0(baseSnap, d => d with { IsStorageSpaces = true });
        PlanningEvaluationResult<OperationPlan> spacesRes = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = spacesSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(spacesRes.IsSuccess);
        Assert.Equal(SysBackErrorId.UnsupportedFile, spacesRes.Error!.Id);

        // 3. No reliable unique identity (no UniqueId AND no DiskGuid) -> DeviceIdentityChanged
        DeviceSnapshot noIdSnap = ReplaceDisk0(baseSnap, d => d with
        {
            UniqueId = null,
            UniqueIdUnavailableReason = "serial-empty",
            DiskGuid = null,
            DiskGuidUnavailableReason = "mbr-disk-no-gpt-guid",
            PartitionStyle = PartitionStyle.Mbr,
            Partitions = [],
        });
        PlanningEvaluationResult<OperationPlan> noIdRes = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = noIdSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        });
        Assert.False(noIdRes.IsSuccess);
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, noIdRes.Error!.Id);

        // 4. Multiple ESPs on target disk without explicit TargetEspPartitionGuid -> rejected (no guessing!)
        Guid secondEspGuid = Guid.Parse("20000000-0000-4000-8000-000000000091");
        DeviceSnapshot multiEspSnap = ReplaceDisk0(baseSnap, d => d with
        {
            SizeBytes = 140 * GiB,
            Partitions =
            [
                .. d.Partitions,
                new PartitionInfo
                {
                    PartitionNumber = 6,
                    TypeGuid = LayoutConstants.GptEspTypeGuid,
                    UniqueGuid = secondEspGuid,
                    OffsetBytes = 125 * GiB,
                    LengthBytes = 200 * MiB,
                    IsReadOnly = false,
                },
            ],
        });

        PlanningEvaluationResult<OperationPlan> multiEspRes = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = multiEspSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = null, // Ambiguous: 2 ESPs exist!
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            EspArchiveDestinationDiskNumber = 1,
            EspArchiveDestinationRange = new ByteRange(1 * MiB, 200 * GiB),
        });
        Assert.False(multiEspRes.IsSuccess);
        Assert.Equal(SysBackErrorId.BootRepairRequired, multiEspRes.Error!.Id);
    }

    [Fact]
    public void UsbMediaPlan_RejectsSystemBackupPayloadOrLockedVolumes_AndBindsPayloadConfirmation()
    {
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        var payloadIdentity = new ConfirmedSourceIdentity.MediaPayload(new PayloadIdentity
        {
            PayloadManifestSizeBytes = 4096,
            PayloadManifestSha256 = ValidHashA,
            FileCount = 24,
            TotalFileBytes = 650 * MiB,
            FileTreeDigest = ValidHashB,
        });

        // 1. Disk 0 is system/boot NVMe disk -> BootDiskConflict
        PlanningEvaluationResult<OperationPlan> sysDiskRejected = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = baseSnap,
            CandidateUsbDiskNumber = 0,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = CreateUsbLayoutRequest(32 * GiB),
        });
        Assert.False(sysDiskRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.BootDiskConflict, sysDiskRejected.Error!.Id);

        // 2. USB Disk 2 contains a recognized backup -> SourceConflict
        var backupOnUsb = new DetectedBackupLocation
        {
            DiskNumber = 2,
            VolumeRange = new ByteRange(1 * MiB, 30 * GiB),
            BackupId = Guid.NewGuid(),
        };
        PlanningEvaluationResult<OperationPlan> usbWithBackupRejected = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = baseSnap,
            CandidateUsbDiskNumber = 2,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [backupOnUsb],
            LayoutRequest = CreateUsbLayoutRequest(32 * GiB),
        });
        Assert.False(usbWithBackupRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.SourceConflict, usbWithBackupRejected.Error!.Id);

        // 3. USB Disk 2 has a locked/uninspectable volume -> VolumeInUse
        VolumeInfo lockedUsbVol = baseSnap.Volumes.Single(v => v.VolumeGuid == UsbBootVolGuid) with
        {
            BitLockerState = BitLockerState.Locked,
            FileSystem = null,
        };
        DeviceSnapshot snapLockedUsb = baseSnap with
        {
            Volumes = [lockedUsbVol, .. baseSnap.Volumes.Where(v => v.VolumeGuid != UsbBootVolGuid)],
        };
        PlanningEvaluationResult<OperationPlan> lockedUsbRejected = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = snapLockedUsb,
            CandidateUsbDiskNumber = 2,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = CreateUsbLayoutRequest(32 * GiB),
        });
        Assert.False(lockedUsbRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.VolumeInUse, lockedUsbRejected.Error!.Id);

        // 4. Clean USB Disk 2 succeeds and binds ConfirmedSourceIdentity.MediaPayload!
        PlanningEvaluationResult<OperationPlan> cleanUsbOk = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = baseSnap,
            CandidateUsbDiskNumber = 2,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = CreateUsbLayoutRequest(32 * GiB),
        });
        Assert.True(cleanUsbOk.IsSuccess);

        Confirmation confirmation = ConfirmationManager.CreateConfirmation(
            cleanUsbOk.Value!,
            baseSnap,
            payloadIdentity);

        Assert.Null(confirmation.BackupIdentity);
        Assert.Equal(payloadIdentity, confirmation.SourceIdentity);

        // Revalidation passes with unchanged snapshot & payload
        ConfirmationManager.ValidateForExecution(cleanUsbOk.Value!, confirmation, baseSnap, payloadIdentity);

        // 5. Cleared / factory-blank 0-partition removable USB stick with Windows synthetic whole-disk RAW volume (Offset=0, FileSystem=null) MUST be allowed!
        DiskInfo clearedUsbDisk = baseSnap.Disks.Single(d => d.DiskNumber == 2) with
        {
            Partitions = [],
        };
        VolumeInfo syntheticWholeDiskRawVol = baseSnap.Volumes.Single(v => v.VolumeGuid == UsbBootVolGuid) with
        {
            DriveLetter = null,
            MountPoints = [],
            FileSystem = null,
            BitLockerState = BitLockerState.Unknown,
            DiskExtents = [new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = null, OffsetBytes = 0, LengthBytes = 32 * GiB }],
        };
        DeviceSnapshot snapClearedUsb = baseSnap with
        {
            Disks = [.. baseSnap.Disks.Where(d => d.DiskNumber != 2), clearedUsbDisk],
            Volumes = [.. baseSnap.Volumes.Where(v => v.VolumeGuid != UsbBootVolGuid), syntheticWholeDiskRawVol],
        };
        PlanningEvaluationResult<OperationPlan> clearedUsbOk = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = snapClearedUsb,
            CandidateUsbDiskNumber = 2,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = CreateUsbLayoutRequest(32 * GiB),
        });
        Assert.True(clearedUsbOk.IsSuccess);
    }

    [Fact]
    public void Confirmation_InvalidatedOnRescanHotPlugBackupReplacementOrLayoutChange()
    {
        DeviceSnapshot snapshot = CreateStandardMultiDiskSnapshot();
        var externalBackup = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.Parse("11111111-2222-4333-8444-555555555555"),
        };

        OperationPlan plan = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackup,
            AllDetectedBackups = [externalBackup],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
        }).Value!;

        var backupSource = new ConfirmedSourceIdentity.Backup(new BackupFileIdentity
        {
            BackupId = externalBackup.BackupId,
            WimFileSizeBytes = 15 * GiB,
            WimSha256 = ValidHashA,
            ManifestFileSizeBytes = 2048,
            ManifestSha256 = ValidHashB,
        });

        Confirmation confirmation = ConfirmationManager.CreateConfirmation(plan, snapshot, backupSource);
        Assert.NotNull(confirmation.BackupIdentity);

        // 1. Exact state -> valid
        ConfirmationManager.ValidateForExecution(plan, confirmation, snapshot, backupSource);

        // 2. Rescan / hot-plug / drvload produces a new EnumerationId -> DeviceIdentityChanged!
        DeviceSnapshot rescanned = snapshot with { EnumerationId = Guid.NewGuid() };
        var exRescan = Assert.Throws<SysBackException>(() =>
            ConfirmationManager.ValidateForExecution(plan, confirmation, rescanned, backupSource));
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, exRescan.Error.Id);

        // 3. Target disk initial layout changed (even if EnumerationId somehow matched) -> DeviceIdentityChanged!
        DeviceSnapshot mutatedLayout = ReplaceDisk0(snapshot, d => d with { SizeBytes = d.SizeBytes + MiB });
        var exLayout = Assert.Throws<SysBackException>(() =>
            ConfirmationManager.ValidateForExecution(plan, confirmation, mutatedLayout, backupSource));
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, exLayout.Error.Id);

        // 4. Backup file replaced (different SHA-256) -> BackupInvalid!
        var replacedSource = new ConfirmedSourceIdentity.Backup(backupSource.Identity with { WimSha256 = ValidHashB });
        var exBackup = Assert.Throws<SysBackException>(() =>
            ConfirmationManager.ValidateForExecution(plan, confirmation, snapshot, replacedSource));
        Assert.Equal(SysBackErrorId.BackupInvalid, exBackup.Error.Id);
    }

    private static DeviceSnapshot CreateStandardMultiDiskSnapshot()
    {
        var disk0 = new DiskInfo
        {
            DiskNumber = 0,
            DeviceInstanceId = @"NVME\DISK0",
            PartitionStyle = PartitionStyle.Gpt,
            UniqueId = "NVME-UNIQUE-0001",
            DiskGuid = Disk0Guid,
            Model = "Synthetic System SSD",
            SizeBytes = 128 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            BusType = StorageBusType.Nvme,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = true,
            IsBoot = true,
            Partitions =
            [
                new PartitionInfo
                {
                    PartitionNumber = 1,
                    TypeGuid = LayoutConstants.GptEspTypeGuid,
                    UniqueGuid = EspPartGuid,
                    OffsetBytes = 1 * MiB,
                    LengthBytes = 200 * MiB,
                    IsReadOnly = false,
                },
                new PartitionInfo
                {
                    PartitionNumber = 2,
                    TypeGuid = LayoutConstants.GptMsrTypeGuid,
                    UniqueGuid = MsrPartGuid,
                    OffsetBytes = 201 * MiB,
                    LengthBytes = 16 * MiB,
                    IsReadOnly = false,
                },
                new PartitionInfo
                {
                    PartitionNumber = 3,
                    TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                    UniqueGuid = WinPartGuid,
                    OffsetBytes = 217 * MiB,
                    LengthBytes = 70 * GiB,
                    IsReadOnly = false,
                },
                new PartitionInfo
                {
                    PartitionNumber = 4,
                    TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                    UniqueGuid = DataPartGuid,
                    OffsetBytes = 80 * GiB,
                    LengthBytes = 40 * GiB,
                    IsReadOnly = false,
                },
            ],
        };

        var disk1ExternalBackup = new DiskInfo
        {
            DiskNumber = 1,
            DeviceInstanceId = @"USBSTOR\BACKUP_HDD_1",
            PartitionStyle = PartitionStyle.Gpt,
            UniqueId = "USB-BACKUP-HDD-0002",
            DiskGuid = Disk1Guid,
            Model = "Synthetic Backup HDD",
            SizeBytes = 256 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            BusType = StorageBusType.Usb,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = false,
            IsBoot = false,
            Partitions =
            [
                new PartitionInfo
                {
                    PartitionNumber = 1,
                    TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                    UniqueGuid = Guid.Parse("21000000-0000-4000-8000-000000000001"),
                    OffsetBytes = 1 * MiB,
                    LengthBytes = 200 * GiB,
                    IsReadOnly = false,
                },
            ],
        };

        var disk2BootUsb = new DiskInfo
        {
            DiskNumber = 2,
            DeviceInstanceId = @"USBSTOR\RESCUE_USB_2",
            PartitionStyle = PartitionStyle.Mbr,
            UniqueId = "USB-RESCUE-0003",
            DiskGuid = null,
            DiskGuidUnavailableReason = "mbr-disk-no-gpt-guid",
            Model = "Synthetic Rescue USB",
            SizeBytes = 32 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            BusType = StorageBusType.Usb,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = false,
            IsBoot = false,
            Partitions =
            [
                new PartitionInfo
                {
                    PartitionNumber = 1,
                    TypeGuid = null,
                    TypeGuidUnavailableReason = "mbr-partition-no-type-guid",
                    UniqueGuid = null,
                    UniqueGuidUnavailableReason = "mbr-partition-no-unique-guid",
                    OffsetBytes = 1 * MiB,
                    LengthBytes = 30 * GiB,
                    IsReadOnly = false,
                },
            ],
        };

        var volumes = new List<VolumeInfo>
        {
            new()
            {
                VolumeGuid = EspVolGuid,
                VolumePath = $@"\\?\Volume{{{EspVolGuid}}}\",
                DriveLetter = null,
                MountPoints = [],
                FileSystem = "FAT32",
                SizeBytes = 200 * MiB,
                FreeBytes = 150 * MiB,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 1, OffsetBytes = 1 * MiB, LengthBytes = 200 * MiB }],
            },
            new()
            {
                VolumeGuid = WinVolGuid,
                VolumePath = $@"\\?\Volume{{{WinVolGuid}}}\",
                DriveLetter = 'C',
                MountPoints = [@"C:\"],
                FileSystem = "NTFS",
                SizeBytes = 70 * GiB,
                FreeBytes = 35 * GiB,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = 217 * MiB, LengthBytes = 70 * GiB }],
            },
            new()
            {
                VolumeGuid = DataVolGuid,
                VolumePath = $@"\\?\Volume{{{DataVolGuid}}}\",
                DriveLetter = 'D',
                MountPoints = [@"D:\"],
                FileSystem = "NTFS",
                SizeBytes = 40 * GiB,
                FreeBytes = 20 * GiB,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 4, OffsetBytes = 80 * GiB, LengthBytes = 40 * GiB }],
            },
            new()
            {
                VolumeGuid = ExtBackupVolGuid,
                VolumePath = $@"\\?\Volume{{{ExtBackupVolGuid}}}\",
                DriveLetter = 'F',
                MountPoints = [@"F:\"],
                FileSystem = "NTFS",
                SizeBytes = 200 * GiB,
                FreeBytes = 150 * GiB,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1 * MiB, LengthBytes = 200 * GiB }],
            },
            new()
            {
                VolumeGuid = UsbBootVolGuid,
                VolumePath = $@"\\?\Volume{{{UsbBootVolGuid}}}\",
                DriveLetter = 'G',
                MountPoints = [@"G:\"],
                FileSystem = "FAT32",
                SizeBytes = 30 * GiB,
                FreeBytes = 28 * GiB,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = 1, OffsetBytes = 1 * MiB, LengthBytes = 30 * GiB }],
            },
        };

        return new DeviceSnapshot
        {
            EnumerationId = Guid.Parse("aaaaaaaa-1111-4222-8333-444444444444"),
            EnumeratedUtc = new DateTimeOffset(2026, 12, 29, 11, 0, 0, TimeSpan.Zero),
            Disks = [disk0, disk1ExternalBackup, disk2BootUsb],
            Volumes = volumes,
        };
    }

    private static DeviceSnapshot ReplaceDisk0(DeviceSnapshot snapshot, Func<DiskInfo, DiskInfo> transform)
    {
        DiskInfo d0 = transform(snapshot.Disks.Single(d => d.DiskNumber == 0));
        return snapshot with
        {
            Disks = [d0, .. snapshot.Disks.Where(d => d.DiskNumber != 0)],
        };
    }

    private static WindowsSpaceBudgetRequest CreateDefaultWindowsBudget() => new()
    {
        ExpandedSizeUpperBoundBytes = 30 * GiB,
        SourceUsedBytes = 28 * GiB,
    };

    private static ReusedEspRequest CreateHealthyReusedEspRequest() => new()
    {
        LogicalSectorSize = 512,
        ClusterSizeBytes = 4096,
        AvailableFreeBytes = 100 * MiB,
        IsFileSystemHealthy = true,
        IncomingBootFileSizes = [2 * MiB, 1 * MiB],
    };

    private static UsbMediaLayoutRequest CreateUsbLayoutRequest(long diskSizeBytes) => new()
    {
        DiskSizeBytes = diskSizeBytes,
        LogicalSectorSize = 512,
        PhysicalSectorSize = 512,
        Fat32ClusterSizeBytes = 8192,
        PayloadFileSizes = [500 * MiB, 50 * MiB, 2 * MiB],
        DataPartitionFileSystem = UsbDataFileSystem.Ntfs,
    };

    [Fact]
    public void BlockEngineRestorePlans_EnforceTargetPartitionSizeAndLogicalSectorSize_InBothModeAAndModeB()
    {
        DeviceSnapshot snapshot = CreateStandardMultiDiskSnapshot();
        var externalBackupOnDisk1 = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.Parse("99999999-0000-4000-8000-000000000099"),
        };

        // Target Disk 0 has 512-byte logical sector and 70 GiB Windows partition (128 GiB total disk)
        // 1. Mode A with 80 GiB source block image -> rejected with InsufficientSpace
        PlanningEvaluationResult<OperationPlan> modeATooSmall = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 512,
            RequiredMinimumWindowsPartitionBytes = 80 * GiB,
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });
        Assert.False(modeATooSmall.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, modeATooSmall.Error!.Id);

        // 2. Mode A with 4096-byte logical sector block image onto 512e disk -> rejected with VersionUnsupported
        PlanningEvaluationResult<OperationPlan> modeASectorMismatch = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 4096,
            RequiredMinimumWindowsPartitionBytes = 50 * GiB,
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });
        Assert.False(modeASectorMismatch.IsSuccess);
        Assert.Equal(SysBackErrorId.VersionUnsupported, modeASectorMismatch.Error!.Id);

        // 3. Mode A with exact 70 GiB source block image & 512-byte sector -> succeeds
        PlanningEvaluationResult<OperationPlan> modeAExactOk = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 512,
            RequiredMinimumWindowsPartitionBytes = 70 * GiB,
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });
        Assert.True(modeAExactOk.IsSuccess);

        // 4. Mode B onto 128 GiB target disk when source block Windows partition was 127.9 GiB (e.g. 512G -> 500G after ESP+MSR+WinRE overhead) -> rejected with InsufficientSpace
        PlanningEvaluationResult<OperationPlan> modeBTooSmall = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            WinReContentSizeBytes = 600 * MiB,
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 512,
            RequiredMinimumWindowsPartitionBytes = (128 * GiB) - (200 * MiB),
        });
        Assert.False(modeBTooSmall.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, modeBTooSmall.Error!.Id);

        // 5. Mode B with 4096-byte logical sector mismatch -> rejected with VersionUnsupported
        PlanningEvaluationResult<OperationPlan> modeBSectorMismatch = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            WinReContentSizeBytes = 600 * MiB,
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 4096,
            RequiredMinimumWindowsPartitionBytes = 70 * GiB,
        });
        Assert.False(modeBSectorMismatch.IsSuccess);
        Assert.Equal(SysBackErrorId.VersionUnsupported, modeBSectorMismatch.Error!.Id);

        // 6. Mode B onto larger 128 GiB disk from 70 GiB source block image -> succeeds!
        PlanningEvaluationResult<OperationPlan> modeBLargerOk = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snapshot,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            WindowsBudget = CreateDefaultWindowsBudget(),
            WinReContentSizeBytes = 600 * MiB,
            BackupEngine = BackupEngineKind.Block,
            RequiredLogicalSectorSize = 512,
            RequiredMinimumWindowsPartitionBytes = 70 * GiB,
        });
        Assert.True(modeBLargerOk.IsSuccess);
    }

    [Fact]
    public void ModeA_CorruptedRawTargetWindowsFilesystem_AllowedWhenMatchesOriginalSourcePartitionIdentity_RejectedWhenUnknown()
    {
        DeviceSnapshot baseSnap = CreateStandardMultiDiskSnapshot();
        DeviceSnapshot corruptedRawWinSnap = baseSnap with
        {
            Volumes = baseSnap.Volumes.Select(v =>
                v.VolumeGuid == WinVolGuid ? v with { FileSystem = "RAW" } : v).ToArray()
        };

        var externalBackupOnDisk1 = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 200 * GiB),
            BackupId = Guid.Parse("99999999-0000-4000-8000-000000000088"),
        };

        // 1. Unknown/unmatched RAW partition -> rejected with RepartitionRequired (prevents wiping unknown foreign partition)
        PlanningEvaluationResult<OperationPlan> unknownRawRejected = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = corruptedRawWinSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            TargetMatchesSourceWindowsPartitionIdentity = false,
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });
        Assert.False(unknownRawRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.RepartitionRequired, unknownRawRejected.Error!.Id);

        // 2. Corrupted RAW partition whose GPT GUID + Offset + Length match the backup's own original Windows partition -> Mode A SUCCEEDS (preserves D:!)
        PlanningEvaluationResult<OperationPlan> verifiedOriginalRawOk = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = corruptedRawWinSnap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(bootDiskNumber: 2),
            ActiveBackupLocation = externalBackupOnDisk1,
            AllDetectedBackups = [externalBackupOnDisk1],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = WinPartGuid,
            TargetEspPartitionGuid = EspPartGuid,
            ReusedEspRequest = CreateHealthyReusedEspRequest(),
            WindowsBudget = CreateDefaultWindowsBudget(),
            TargetMatchesSourceWindowsPartitionIdentity = true,
            EspArchiveDestinationDiskNumber = 2,
            EspArchiveDestinationRange = new ByteRange(2 * GiB, 10 * GiB),
        });
        Assert.True(verifiedOriginalRawOk.IsSuccess);
    }
}
