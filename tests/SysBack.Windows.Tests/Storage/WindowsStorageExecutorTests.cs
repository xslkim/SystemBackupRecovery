using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backup;
using SysBack.Windows.Storage;
using Xunit;

namespace SysBack.Windows.Tests.Storage;

public sealed class WindowsStorageExecutorTests
{
    private const long MiB = LayoutConstants.OneMiB;
    private const long GiB = LayoutConstants.OneGiB;
    private static readonly string ValidShaA = new('a', 64);
    private static readonly string ValidShaB = new('b', 64);

    [Fact]
    public void HiddenMbrTypeConversion_MapsFat32AndNtfsToHiddenDuringRawCreation_AndRestoresStandardTypesAfterFormat()
    {
        // FAT32 LBA (0x0C) <-> Hidden FAT32 LBA (0x1C); NTFS/exFAT (0x07) <-> Hidden IFS (0x17)
        Assert.Equal((ushort)0x1C, WmiWin32StorageExecutionBackend.ToHiddenMbrType(0x0C));
        Assert.Equal((ushort)0x17, WmiWin32StorageExecutionBackend.ToHiddenMbrType(0x07));
        Assert.Equal((ushort)0x0C, WmiWin32StorageExecutionBackend.ToVisibleMbrType(0x1C));
        Assert.Equal((ushort)0x07, WmiWin32StorageExecutionBackend.ToVisibleMbrType(0x17));
        Assert.Equal((ushort)0x0C, WmiWin32StorageExecutionBackend.ToVisibleMbrType(0x0C));
        Assert.Equal((ushort)0xEF, WmiWin32StorageExecutionBackend.ToHiddenMbrType(0xEF));

        // MSFT_Disk::CreatePartition ValueMap strictly allows {1, 4, 5, 6, 7, 12} (NEVER raw 0x1C=28 or 0x17=23 -> error 41006!)
        Assert.True(WmiWin32StorageExecutionBackend.IsSupportedWmiCreatePartitionMbrType(0x0C));
        Assert.True(WmiWin32StorageExecutionBackend.IsSupportedWmiCreatePartitionMbrType(0x07));
        Assert.False(WmiWin32StorageExecutionBackend.IsSupportedWmiCreatePartitionMbrType(0x1C));
        Assert.False(WmiWin32StorageExecutionBackend.IsSupportedWmiCreatePartitionMbrType(0x17));
    }

    [Fact]
    public async Task ModeA_ReuseEsp_FormatsOnlyWindowsPartition_PreservesDataPartition_AndLogsIntentBeforeWrite()
    {
        var sim = new SimulatedStorageBackend();
        Guid espPartGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid winPartGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid dataPartGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");
        Guid diskGuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        sim.SetGptDisk(
            diskNumber: 0,
            uniqueId: "eui.SIM0001",
            sizeBytes: 128 * GiB,
            diskGuid: diskGuid,
            partitions:
            [
                new SimPartition(1, 1 * MiB, 100 * MiB, LayoutConstants.GptEspTypeGuid, espPartGuid, 0x8000000000000000UL, "FAT32", "SYSTEM"),
                new SimPartition(2, 101 * MiB, 16 * MiB, LayoutConstants.GptMsrTypeGuid, Guid.Parse("44444444-4444-4444-4444-444444444444"), 0UL, null, null),
                new SimPartition(3, 117 * MiB, 80 * GiB, LayoutConstants.GptBasicDataTypeGuid, winPartGuid, 0UL, "NTFS", "OldWin"),
                new SimPartition(4, 81 * GiB, 40 * GiB, LayoutConstants.GptBasicDataTypeGuid, dataPartGuid, 0UL, "NTFS", "PreservedData")
            ]);
        sim.SetOpticalBootVolume(Guid.Parse("99999999-9999-9999-9999-999999999999"));

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        BootSourceResolution bootSource = BootSourceResolution.UniqueOpticalDrive(Guid.Parse("99999999-9999-9999-9999-999999999999"));
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(81 * GiB, 40 * GiB),
            BackupId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
        };

        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = baseline,
            BootSource = bootSource,
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = winPartGuid,
            TargetEspPartitionGuid = espPartGuid,
            ReusedEspRequest = new ReusedEspRequest
            {
                LogicalSectorSize = 512,
                ClusterSizeBytes = 1024,
                AvailableFreeBytes = 64 * MiB,
                IsFileSystemHealthy = true,
                IncomingBootFileSizes = [34 * MiB]
            },
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 30 * GiB,
                SourceUsedBytes = 28 * GiB
            },
            EspArchiveDestinationDiskNumber = 0,
            EspArchiveDestinationRange = new ByteRange(81 * GiB, 40 * GiB)
        });
        Assert.True(planRes.IsSuccess);

        ConfirmedSourceIdentity sourceId = CreateSampleBackupSourceIdentity(backupLoc.BackupId);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(planRes.Value!, baseline, sourceId);

        var journal = new RecordingJournal(sim.EventTimeline);
        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, sourceId)),
            journal);

        var progressEvents = new List<StorageExecutionProgress>();
        await executor.ExecuteAsync(planRes.Value!, confirmation, new SynchronousProgress(progressEvents), TestContext.Current.CancellationToken);

        Assert.Single(sim.FormattedRanges);
        Assert.Equal(117 * MiB, sim.FormattedRanges[0].OffsetBytes);
        Assert.Equal("NTFS", sim.FormattedRanges[0].FileSystem);

        // Preserved partition GUID, offset, size, and attributes untouched
        SimPartition preserved = sim.GetPartitionByGuid(0, dataPartGuid);
        Assert.Equal(81 * GiB, preserved.OffsetBytes);
        Assert.Equal(40 * GiB, preserved.LengthBytes);
        Assert.Equal("PreservedData", preserved.Label);

        // Verify StepIntent was logged strictly BEFORE the WMI Format mutation
        int intentIdx = sim.EventTimeline.IndexOf("journal:intent:format-windows-ntfs");
        int wmiIdx = sim.EventTimeline.IndexOf("wmi:format:122683392:NTFS");
        Assert.True(intentIdx >= 0 && wmiIdx > intentIdx);
        Assert.Contains(progressEvents, p => p.StepKey == "format-windows-ntfs" && p.State == StorageStepState.Completed);
    }

    [Fact]
    public async Task ModeA_MissingEsp_CreatesNewEspInUnallocatedSpace_AndFormatsFat32AndWindowsNtfs()
    {
        var sim = new SimulatedStorageBackend();
        Guid winPartGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid dataPartGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");
        Guid diskGuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        // Leave [1 MiB, 201 MiB) unallocated for new 200 MiB ESP!
        sim.SetGptDisk(
            diskNumber: 0,
            uniqueId: "eui.SIM0002",
            sizeBytes: 128 * GiB,
            diskGuid: diskGuid,
            partitions:
            [
                new SimPartition(1, 201 * MiB, 80 * GiB, LayoutConstants.GptBasicDataTypeGuid, winPartGuid, 0UL, "NTFS", "OldWin"),
                new SimPartition(2, 81 * GiB, 40 * GiB, LayoutConstants.GptBasicDataTypeGuid, dataPartGuid, 0UL, "NTFS", "PreservedData")
            ]);
        sim.SetOpticalBootVolume(Guid.Parse("99999999-9999-9999-9999-999999999999"));

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        BootSourceResolution bootSource = BootSourceResolution.UniqueOpticalDrive(Guid.Parse("99999999-9999-9999-9999-999999999999"));
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(81 * GiB, 40 * GiB),
            BackupId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
        };

        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = baseline,
            BootSource = bootSource,
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = winPartGuid,
            ConfirmedUnallocatedEspRange = new ByteRange(1 * MiB, 200 * MiB),
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 30 * GiB,
                SourceUsedBytes = 28 * GiB
            },
            EspArchiveDestinationDiskNumber = 0,
            EspArchiveDestinationRange = new ByteRange(81 * GiB, 40 * GiB)
        });
        Assert.True(planRes.IsSuccess);

        ConfirmedSourceIdentity sourceId = CreateSampleBackupSourceIdentity(backupLoc.BackupId);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(planRes.Value!, baseline, sourceId);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, sourceId)),
            new RecordingJournal(sim.EventTimeline));

        await executor.ExecuteAsync(planRes.Value!, confirmation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, sim.FormattedRanges.Count);
        Assert.Equal((1 * MiB, "FAT32"), (sim.FormattedRanges[0].OffsetBytes, sim.FormattedRanges[0].FileSystem));
        Assert.Equal((201 * MiB, "NTFS"), (sim.FormattedRanges[1].OffsetBytes, sim.FormattedRanges[1].FileSystem));
        Assert.NotNull(executor.LastExecutionSummary);
        Assert.True(executor.LastExecutionSummary!.BoundPartitionsByOffset.ContainsKey(1 * MiB));
    }

    [Fact]
    public async Task ModeA_WhenBitLockerVolumeRemainsEncryptedAfterFormat_ThrowsRepartitionRequired()
    {
        var sim = new SimulatedStorageBackend { KeepVolumeEncryptedAfterFormat = true };
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeAScenarioAsync(sim);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SysBackErrorId.RepartitionRequired, ex.Error.Id);
    }

    [Fact]
    public async Task ModeA_WhenVolumeOccupiedOnExclusiveLockProbe_StopsBeforeFormatWithVolumeInUse()
    {
        var sim = new SimulatedStorageBackend { FailExclusiveVolumeProbe = true };
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeAScenarioAsync(sim);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SysBackErrorId.VolumeInUse, ex.Error.Id);
        Assert.Empty(sim.FormattedRanges);
    }

    [Fact]
    public async Task ModeB_OnBlankRawDisk_SkipsClear_InitializesGpt_AndCreatesAllFourPartitions()
    {
        var sim = new SimulatedStorageBackend { AutoCreateMsrOnGptInitialize = false };
        sim.SetRawDisk(diskNumber: 2, uniqueId: "eui.BLANK160", sizeBytes: 160 * GiB);
        sim.SetGptDisk(
            diskNumber: 1,
            uniqueId: "eui.BACKUP128",
            sizeBytes: 128 * GiB,
            diskGuid: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 120 * GiB, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("66666666-6666-6666-6666-666666666666"), 0UL, "NTFS", "BackupStore")
            ]);
        sim.SetOpticalBootVolume(Guid.Parse("99999999-9999-9999-9999-999999999999"));

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 120 * GiB),
            BackupId = Guid.Parse("77777777-7777-7777-7777-777777777777")
        };

        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = baseline,
            BootSource = BootSourceResolution.UniqueOpticalDrive(Guid.Parse("99999999-9999-9999-9999-999999999999")),
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 2,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 35 * GiB,
                SourceUsedBytes = 30 * GiB
            },
            WinReContentSizeBytes = 600 * MiB
        });
        Assert.True(planRes.IsSuccess);
        Assert.DoesNotContain(planRes.Value!.Steps, s => s.StepKey == "clear-disk");

        ConfirmedSourceIdentity src = CreateSampleBackupSourceIdentity(backupLoc.BackupId);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(planRes.Value!, baseline, src);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        await executor.ExecuteAsync(planRes.Value!, confirmation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, sim.ClearCallCount);
        Assert.Equal(1, sim.InitializeCallCount);
        Win32DiskLayoutObservation layout = sim.QueryWin32DiskLayout(2);
        Assert.Equal(PartitionStyle.Gpt, layout.PartitionStyle);
        Assert.Equal(4, layout.Partitions.Count);
        Assert.NotNull(executor.LastExecutionSummary?.BoundGptDiskGuid);
    }

    [Fact]
    public async Task ModeB_OnPartitionedDisk_WithAutoCreatedMsr_ClearsDeletesAutoMsr_AndRecreatesExactLayout()
    {
        var sim = new SimulatedStorageBackend { AutoCreateMsrOnGptInitialize = true };
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeBOnPartitionedDiskAsync(sim);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        await executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, sim.ClearCallCount);
        Assert.Equal(1, sim.InitializeCallCount);
        Assert.Equal(1, sim.DeletePartitionCallCount); // Auto-created MSR deleted cleanly
        Assert.Equal(4, sim.QueryWin32DiskLayout(2).Partitions.Count);
    }

    [Fact]
    public async Task ModeB_WhenInitializeGptCreatesUnexpectedNonMsrPartition_StopsImmediately()
    {
        var sim = new SimulatedStorageBackend { InjectUnexpectedDataPartitionOnGptInitialize = true };
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeBOnPartitionedDiskAsync(sim);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, ex.Error.Id);
        Assert.Empty(sim.FormattedRanges);
    }

    [Fact]
    public async Task ModeB_WhenFormatStepFailsWithProviderError_StopsImmediatelyWithoutFormattingRemainingVolumes()
    {
        var sim = new SimulatedStorageBackend { FailFormatOnFileSystem = "NTFS" };
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeBOnPartitionedDiskAsync(sim);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));

        // ESP FAT32 succeeded, Windows NTFS failed -> WinRE NTFS was never attempted!
        Assert.Single(sim.FormattedRanges);
        Assert.Equal("FAT32", sim.FormattedRanges[0].FileSystem);
    }

    [Fact]
    public async Task ModeB_WhenLiveDiskUniqueIdChangesAfterConfirmation_StopsBeforeClearWithDeviceIdentityChanged()
    {
        var sim = new SimulatedStorageBackend();
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeBOnPartitionedDiskAsync(sim);

        // Mutate live hardware UniqueId behind the scenes after confirmation!
        sim.MutateDiskUniqueId(2, "eui.SWAPPED_DISK_ID");

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, ex.Error.Id);
        Assert.Equal(0, sim.ClearCallCount);
    }

    [Fact]
    public async Task UsbMedia_ClearsAndInitializesMbr_CreatesActiveFat32BootAndNtfsDataPartitions()
    {
        var sim = new SimulatedStorageBackend();
        sim.SetGptDisk(
            diskNumber: 0,
            uniqueId: "eui.SYSDISK",
            sizeBytes: 128 * GiB,
            diskGuid: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 100 * GiB, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("12121212-1212-1212-1212-121212121212"), 0UL, "NTFS", "OS")
            ],
            isSystem: true,
            isBoot: true);
        sim.SetUsbMbrDisk(
            diskNumber: 3,
            uniqueId: "USB\\VID_0781&PID_5581\\SN123456",
            sizeBytes: 32 * GiB,
            mbrSignature: 0x12345678u,
            partitions:
            [
                new SimPartition(1, 1 * MiB, 31 * GiB, null, null, 0UL, "FAT32", "OLDUSB")
            ]);

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = baseline,
            CandidateUsbDiskNumber = 3,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = new UsbMediaLayoutRequest
            {
                DiskSizeBytes = 32 * GiB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 512,
                Fat32ClusterSizeBytes = 4096,
                PayloadFileSizes = [650 * MiB, 4 * MiB],
                DataPartitionFileSystem = UsbDataFileSystem.Ntfs
            }
        });
        Assert.True(planRes.IsSuccess);

        var payloadId = new ConfirmedSourceIdentity.MediaPayload(new PayloadIdentity
        {
            PayloadManifestSizeBytes = 2048,
            PayloadManifestSha256 = ValidShaA,
            FileCount = 2,
            TotalFileBytes = 654 * MiB,
            FileTreeDigest = ValidShaB
        });
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(planRes.Value!, baseline, payloadId);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, payloadId)),
            new RecordingJournal(sim.EventTimeline));

        await executor.ExecuteAsync(planRes.Value!, confirmation, cancellationToken: TestContext.Current.CancellationToken);

        Win32DiskLayoutObservation usbLayout = sim.QueryWin32DiskLayout(3);
        Assert.Equal(PartitionStyle.Mbr, usbLayout.PartitionStyle);
        Assert.Equal(2, usbLayout.Partitions.Count);
        Assert.True(usbLayout.Partitions[0].MbrBootIndicator);
        Assert.Equal(2, sim.FormattedRanges.Count);
        Assert.Equal("FAT32", sim.FormattedRanges[0].FileSystem);
        Assert.Equal("NTFS", sim.FormattedRanges[1].FileSystem);
    }

    [Fact]
    public async Task UsbMedia_OnRemovableStickStayingEmptyMbrAfterClear_WithPostFormatMountLatency_Succeeds()
    {
        var sim = new SimulatedStorageBackend
        {
            RemovableUsbStaysEmptyMbrAfterClear = true,
            PostFormatPendingEnumerationPolls = 2
        };
        sim.SetGptDisk(
            diskNumber: 0,
            uniqueId: "eui.SYSDISK",
            sizeBytes: 128 * GiB,
            diskGuid: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 100 * GiB, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("12121212-1212-1212-1212-121212121212"), 0UL, "NTFS", "OS")
            ],
            isSystem: true,
            isBoot: true);
        sim.SetUsbMbrDisk(
            diskNumber: 1,
            uniqueId: "SYNTH_USB_SN_32GB_001",
            sizeBytes: 31457280000L,
            mbrSignature: 0x11223344u,
            partitions:
            [
                new SimPartition(1, 1 * MiB, 31456231424L, null, null, 0UL, "FAT32", "SYNTH-USB")
            ]);

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = baseline,
            CandidateUsbDiskNumber = 1,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = [],
            LayoutRequest = new UsbMediaLayoutRequest
            {
                DiskSizeBytes = 31457280000L,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 512,
                Fat32ClusterSizeBytes = 4096,
                PayloadFileSizes = [630 * MiB, 4 * MiB],
                DataPartitionFileSystem = UsbDataFileSystem.Ntfs
            }
        });
        Assert.True(planRes.IsSuccess);

        var payloadId = new ConfirmedSourceIdentity.MediaPayload(new PayloadIdentity
        {
            PayloadManifestSizeBytes = 2048,
            PayloadManifestSha256 = ValidShaA,
            FileCount = 2,
            TotalFileBytes = 634 * MiB,
            FileTreeDigest = ValidShaB
        });
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(planRes.Value!, baseline, payloadId);

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, payloadId)),
            new RecordingJournal(sim.EventTimeline));

        await executor.ExecuteAsync(planRes.Value!, confirmation, cancellationToken: TestContext.Current.CancellationToken);

        Win32DiskLayoutObservation usbLayout = sim.QueryWin32DiskLayout(1);
        Assert.Equal(PartitionStyle.Mbr, usbLayout.PartitionStyle);
        Assert.Equal(2, usbLayout.Partitions.Count);
        Assert.True(usbLayout.Partitions[0].MbrBootIndicator);
        Assert.Equal(2, sim.FormattedRanges.Count);
        Assert.Equal("FAT32", sim.FormattedRanges[0].FileSystem);
        Assert.Equal("NTFS", sim.FormattedRanges[1].FileSystem);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSingleInstanceMutexUnavailable_ThrowsVolumeInUseWithZeroMutations()
    {
        var sim = new SimulatedStorageBackend();
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeAScenarioAsync(sim);

        var busyGuard = new BusySingleInstanceGuard();
        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline),
            busyGuard);

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() => executor.ExecuteAsync(plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(SysBackErrorId.VolumeInUse, ex.Error.Id);
        Assert.Empty(sim.FormattedRanges);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCanceledBeforeFirstWrite_ThrowsCanceledWithZeroMutations()
    {
        var sim = new SimulatedStorageBackend();
        (OperationPlan plan, Confirmation confirmation, DeviceSnapshot baseline, ConfirmedSourceIdentity src) =
            await BuildStandardModeAScenarioAsync(sim);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var executor = new WindowsStorageExecutor(
            sim,
            new DelegateStorageConfirmationContextProvider(() => (baseline, src)),
            new RecordingJournal(sim.EventTimeline));

        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() =>
            executor.ExecuteAsync(plan, confirmation, cancellationToken: cts.Token));
        Assert.Equal(SysBackErrorId.Canceled, ex.Error.Id);
        Assert.Empty(sim.FormattedRanges);
    }

    private static ConfirmedSourceIdentity CreateSampleBackupSourceIdentity(Guid backupId) =>
        new ConfirmedSourceIdentity.Backup(new BackupFileIdentity
        {
            BackupId = backupId,
            WimFileSizeBytes = 4L * GiB,
            WimSha256 = ValidShaA,
            ManifestFileSizeBytes = 4096,
            ManifestSha256 = ValidShaB
        });

    private static async Task<(OperationPlan Plan, Confirmation Confirmation, DeviceSnapshot Baseline, ConfirmedSourceIdentity Source)>
        BuildStandardModeAScenarioAsync(SimulatedStorageBackend sim)
    {
        Guid espPartGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid winPartGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid dataPartGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");

        sim.SetGptDisk(
            diskNumber: 0,
            uniqueId: "eui.SIM_MODEA",
            sizeBytes: 128 * GiB,
            diskGuid: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 100 * MiB, LayoutConstants.GptEspTypeGuid, espPartGuid, 0UL, "FAT32", "SYSTEM"),
                new SimPartition(2, 117 * MiB, 80 * GiB, LayoutConstants.GptBasicDataTypeGuid, winPartGuid, 0UL, "NTFS", "Windows"),
                new SimPartition(3, 81 * GiB, 40 * GiB, LayoutConstants.GptBasicDataTypeGuid, dataPartGuid, 0UL, "NTFS", "Data")
            ]);
        sim.SetOpticalBootVolume(Guid.Parse("99999999-9999-9999-9999-999999999999"));

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(81 * GiB, 40 * GiB),
            BackupId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
        };

        OperationPlan plan = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = baseline,
            BootSource = BootSourceResolution.UniqueOpticalDrive(Guid.Parse("99999999-9999-9999-9999-999999999999")),
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = winPartGuid,
            TargetEspPartitionGuid = espPartGuid,
            ReusedEspRequest = new ReusedEspRequest
            {
                LogicalSectorSize = 512,
                ClusterSizeBytes = 1024,
                AvailableFreeBytes = 60 * MiB,
                IsFileSystemHealthy = true,
                IncomingBootFileSizes = [34 * MiB]
            },
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 30 * GiB,
                SourceUsedBytes = 25 * GiB
            },
            EspArchiveDestinationDiskNumber = 0,
            EspArchiveDestinationRange = new ByteRange(81 * GiB, 40 * GiB)
        }).Value!;

        ConfirmedSourceIdentity src = CreateSampleBackupSourceIdentity(backupLoc.BackupId);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(plan, baseline, src);
        return (plan, confirmation, baseline, src);
    }

    private static async Task<(OperationPlan Plan, Confirmation Confirmation, DeviceSnapshot Baseline, ConfirmedSourceIdentity Source)>
        BuildStandardModeBOnPartitionedDiskAsync(SimulatedStorageBackend sim)
    {
        sim.SetGptDisk(
            diskNumber: 1,
            uniqueId: "eui.BACKUP128",
            sizeBytes: 128 * GiB,
            diskGuid: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 120 * GiB, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("66666666-6666-6666-6666-666666666666"), 0UL, "NTFS", "BackupStore")
            ]);
        sim.SetGptDisk(
            diskNumber: 2,
            uniqueId: "eui.TARGET160",
            sizeBytes: 160 * GiB,
            diskGuid: Guid.Parse("88888888-8888-8888-8888-888888888888"),
            partitions:
            [
                new SimPartition(1, 1 * MiB, 50 * GiB, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("13131313-1313-1313-1313-131313131313"), 0UL, "NTFS", "OldData")
            ]);
        sim.SetOpticalBootVolume(Guid.Parse("99999999-9999-9999-9999-999999999999"));

        DeviceSnapshot baseline = await sim.EnumerateLiveDevicesAsync(TestContext.Current.CancellationToken);
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * MiB, 120 * GiB),
            BackupId = Guid.Parse("77777777-7777-7777-7777-777777777777")
        };

        OperationPlan plan = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = baseline,
            BootSource = BootSourceResolution.UniqueOpticalDrive(Guid.Parse("99999999-9999-9999-9999-999999999999")),
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 2,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 35 * GiB,
                SourceUsedBytes = 30 * GiB
            },
            WinReContentSizeBytes = 600 * MiB
        }).Value!;

        ConfirmedSourceIdentity src = CreateSampleBackupSourceIdentity(backupLoc.BackupId);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(plan, baseline, src);
        return (plan, confirmation, baseline, src);
    }

    private sealed class BusySingleInstanceGuard : ISingleInstanceGuard
    {
        public IDisposable? TryAcquire() => null;
    }

    private sealed class SynchronousProgress(List<StorageExecutionProgress> sink) : IProgress<StorageExecutionProgress>
    {
        public void Report(StorageExecutionProgress value) => sink.Add(value);
    }

    private sealed class RecordingJournal(List<string> timeline) : IOperationJournal
    {
        public string? Location => @"E:\SysBackLogs\test.jsonl";

        public Task WriteIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
        {
            timeline.Add($"journal:intent:{entry.StepKey}");
            return Task.CompletedTask;
        }

        public Task WriteResultAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
        {
            timeline.Add($"journal:result:{entry.StepKey}");
            return Task.CompletedTask;
        }

        public Task WriteEventAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
        {
            timeline.Add($"journal:event:{entry.Phase}");
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed record SimPartition(
        int Number,
        long OffsetBytes,
        long LengthBytes,
        Guid? GptTypeGuid,
        Guid? GptUniqueGuid,
        ulong GptAttributes,
        string? FileSystem,
        string? Label,
        byte? MbrType = null,
        bool MbrActive = false,
        Guid? VolumeGuid = null)
    {
        public Guid ResolvedVolumeGuid { get; init; } = VolumeGuid ?? Guid.NewGuid();
    }

    private sealed class SimDisk
    {
        public required int DiskNumber { get; init; }
        public required string UniqueId { get; set; }
        public required long SizeBytes { get; init; }
        public required PartitionStyle Style { get; set; }
        public required StorageBusType BusType { get; init; }
        public Guid? GptGuid { get; set; }
        public uint? MbrSig { get; set; }
        public bool IsSystem { get; init; }
        public bool IsBoot { get; init; }
        public List<SimPartition> Partitions { get; } = [];
    }

    private sealed class SimulatedStorageBackend : IStorageExecutionBackend
    {
        private readonly Dictionary<int, SimDisk> _disks = [];
        private Guid? _opticalVolGuid;

        public List<string> EventTimeline { get; } = [];
        public List<(int DiskNumber, long OffsetBytes, string FileSystem)> FormattedRanges { get; } = [];

        public bool KeepVolumeEncryptedAfterFormat { get; set; }
        public bool FailExclusiveVolumeProbe { get; set; }
        public bool AutoCreateMsrOnGptInitialize { get; set; }
        public bool InjectUnexpectedDataPartitionOnGptInitialize { get; set; }
        public string? FailFormatOnFileSystem { get; set; }
        public bool RemovableUsbStaysEmptyMbrAfterClear { get; set; }
        public int PostFormatPendingEnumerationPolls { get; set; }

        private int _remainingFormatPendingPolls;

        public int ClearCallCount { get; private set; }
        public int InitializeCallCount { get; private set; }
        public int DeletePartitionCallCount { get; private set; }

        public void SetOpticalBootVolume(Guid volGuid) => _opticalVolGuid = volGuid;

        public void SetRawDisk(int diskNumber, string uniqueId, long sizeBytes)
        {
            _disks[diskNumber] = new SimDisk
            {
                DiskNumber = diskNumber,
                UniqueId = uniqueId,
                SizeBytes = sizeBytes,
                Style = PartitionStyle.Unknown,
                BusType = StorageBusType.Nvme
            };
        }

        public void SetGptDisk(
            int diskNumber,
            string uniqueId,
            long sizeBytes,
            Guid diskGuid,
            IReadOnlyList<SimPartition> partitions,
            bool isSystem = false,
            bool isBoot = false)
        {
            var d = new SimDisk
            {
                DiskNumber = diskNumber,
                UniqueId = uniqueId,
                SizeBytes = sizeBytes,
                Style = PartitionStyle.Gpt,
                BusType = StorageBusType.Nvme,
                GptGuid = diskGuid,
                IsSystem = isSystem,
                IsBoot = isBoot
            };
            d.Partitions.AddRange(partitions);
            _disks[diskNumber] = d;
        }

        public void SetUsbMbrDisk(
            int diskNumber,
            string uniqueId,
            long sizeBytes,
            uint mbrSignature,
            IReadOnlyList<SimPartition> partitions)
        {
            var d = new SimDisk
            {
                DiskNumber = diskNumber,
                UniqueId = uniqueId,
                SizeBytes = sizeBytes,
                Style = PartitionStyle.Mbr,
                BusType = StorageBusType.Usb,
                MbrSig = mbrSignature
            };
            d.Partitions.AddRange(partitions);
            _disks[diskNumber] = d;
        }

        public void MutateDiskUniqueId(int diskNumber, string newUniqueId) =>
            _disks[diskNumber].UniqueId = newUniqueId;

        public SimPartition GetPartitionByGuid(int diskNumber, Guid partGuid) =>
            _disks[diskNumber].Partitions.Single(p => p.GptUniqueGuid == partGuid);

        public Task<DeviceSnapshot> EnumerateLiveDevicesAsync(CancellationToken cancellationToken = default)
        {
            var disks = new List<DiskInfo>();
            var volumes = new List<VolumeInfo>();
            bool maskNewlyFormattedFs = false;
            if (_remainingFormatPendingPolls > 0)
            {
                _remainingFormatPendingPolls--;
                maskNewlyFormattedFs = true;
            }

            foreach (SimDisk d in _disks.Values.OrderBy(x => x.DiskNumber))
            {
                // Mimic Win32StorageProbe.QueryDriveLayout: Mbr + 0 partitions + MbrSig==0 reports Unknown
                PartitionStyle probeStyle = (d.Style == PartitionStyle.Mbr && d.Partitions.Count == 0 && (d.MbrSig ?? 0u) == 0u)
                    ? PartitionStyle.Unknown
                    : d.Style;
                var pList = d.Partitions
                    .OrderBy(p => p.OffsetBytes)
                    .Select(p => new PartitionInfo
                    {
                        PartitionNumber = p.Number,
                        OffsetBytes = p.OffsetBytes,
                        LengthBytes = p.LengthBytes,
                        TypeGuid = p.GptTypeGuid,
                        UniqueGuid = p.GptUniqueGuid,
                        GptAttributes = (long)p.GptAttributes,
                        IsReadOnly = false
                    })
                    .ToList();

                disks.Add(new DiskInfo
                {
                    DiskNumber = d.DiskNumber,
                    DeviceInstanceId = $@"PCI\SIMDISK\{d.DiskNumber}",
                    UniqueId = d.UniqueId,
                    Model = "Simulated Virtual Disk",
                    SizeBytes = d.SizeBytes,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    PartitionStyle = probeStyle,
                    DiskGuid = d.GptGuid,
                    BusType = d.BusType,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = d.IsSystem,
                    IsBoot = d.IsBoot,
                    Partitions = pList
                });

                foreach (SimPartition p in d.Partitions.Where(x => x.GptTypeGuid != LayoutConstants.GptMsrTypeGuid))
                {
                    bool isLastFormatted = FormattedRanges.Count > 0
                        && FormattedRanges[^1].DiskNumber == d.DiskNumber
                        && FormattedRanges[^1].OffsetBytes == p.OffsetBytes;
                    string? reportedFs = (maskNewlyFormattedFs && isLastFormatted) ? null : p.FileSystem;

                    volumes.Add(new VolumeInfo
                    {
                        VolumeGuid = p.ResolvedVolumeGuid,
                        VolumePath = $@"\\?\Volume{{{p.ResolvedVolumeGuid:D}}}\",
                        MountPoints = [],
                        FileSystem = reportedFs,
                        Label = p.Label,
                        SizeBytes = p.LengthBytes,
                        FreeBytes = p.LengthBytes / 2,
                        IsReadOnly = false,
                        IsOffline = false,
                        BitLockerState = BitLockerState.NotEncrypted,
                        DiskExtents =
                        [
                            new VolumeDiskExtent
                            {
                                DiskNumber = d.DiskNumber,
                                PartitionNumber = p.Number,
                                OffsetBytes = p.OffsetBytes,
                                LengthBytes = p.LengthBytes
                            }
                        ]
                    });
                }
            }

            if (_opticalVolGuid is Guid optGuid)
            {
                volumes.Add(new VolumeInfo
                {
                    VolumeGuid = optGuid,
                    VolumePath = $@"\\?\Volume{{{optGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "UDF",
                    Label = "SYSBACK_PE",
                    IsReadOnly = true,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = []
                });
            }

            return Task.FromResult(new DeviceSnapshot
            {
                EnumerationId = Guid.NewGuid(),
                EnumeratedUtc = DateTimeOffset.UtcNow,
                Disks = disks,
                Volumes = volumes
            });
        }

        public Win32DiskLayoutObservation QueryWin32DiskLayout(int diskNumber)
        {
            SimDisk d = _disks[diskNumber];
            return new Win32DiskLayoutObservation(
                d.Style,
                d.GptGuid,
                d.MbrSig,
                d.Partitions
                    .OrderBy(p => p.OffsetBytes)
                    .Select(p => new Win32PartitionObservation(
                        p.Number,
                        p.OffsetBytes,
                        p.LengthBytes,
                        p.GptTypeGuid,
                        p.GptUniqueGuid,
                        p.GptAttributes,
                        p.MbrType,
                        p.MbrActive))
                    .ToArray());
        }

        public bool TryProbeVolumeExclusiveAccess(string volumeGuidPath, out int win32Error)
        {
            if (FailExclusiveVolumeProbe)
            {
                win32Error = 32; // ERROR_SHARING_VIOLATION
                return false;
            }

            win32Error = 0;
            return true;
        }

        public bool IsVolumeBitLockerEncryptedOrLocked(string volumeGuidPath) => KeepVolumeEncryptedAfterFormat;

        public StorageProviderCallResult ClearDisk(int diskNumber, string? expectedUniqueId)
        {
            ClearCallCount++;
            EventTimeline.Add($"wmi:clear:{diskNumber}");
            SimDisk d = _disks[diskNumber];
            if (RemovableUsbStaysEmptyMbrAfterClear && d.BusType == StorageBusType.Usb)
            {
                d.Style = PartitionStyle.Mbr;
                d.GptGuid = null;
                d.MbrSig = 0u;
                d.Partitions.Clear();
                return StorageProviderCallResult.Ok();
            }

            d.Style = PartitionStyle.Unknown;
            d.GptGuid = null;
            d.MbrSig = null;
            d.Partitions.Clear();
            return StorageProviderCallResult.Ok();
        }

        public StorageProviderCallResult InitializeDisk(int diskNumber, string? expectedUniqueId, PartitionStyle targetStyle)
        {
            InitializeCallCount++;
            EventTimeline.Add($"wmi:init:{diskNumber}:{targetStyle}");
            SimDisk d = _disks[diskNumber];
            d.Style = targetStyle;
            d.Partitions.Clear();
            if (targetStyle == PartitionStyle.Gpt)
            {
                d.GptGuid = Guid.NewGuid();
                if (AutoCreateMsrOnGptInitialize)
                {
                    d.Partitions.Add(new SimPartition(1, 17408, 16 * MiB, LayoutConstants.GptMsrTypeGuid, Guid.NewGuid(), 0UL, null, null));
                }
                else if (InjectUnexpectedDataPartitionOnGptInitialize)
                {
                    d.Partitions.Add(new SimPartition(1, 1 * MiB, 32 * MiB, LayoutConstants.GptBasicDataTypeGuid, Guid.NewGuid(), 0UL, "NTFS", "Unexpected"));
                }
            }
            else if (targetStyle == PartitionStyle.Mbr)
            {
                d.MbrSig = 0xCAFEBABEu;
            }

            return StorageProviderCallResult.Ok();
        }

        public StorageProviderCallResult DeletePartition(int diskNumber, long offsetBytes, long lengthBytes, Guid? expectedPartitionGuid)
        {
            DeletePartitionCallCount++;
            EventTimeline.Add($"wmi:delete-part:{offsetBytes}");
            SimDisk d = _disks[diskNumber];
            d.Partitions.RemoveAll(p => p.OffsetBytes == offsetBytes && p.LengthBytes == lengthBytes);
            return StorageProviderCallResult.Ok();
        }

        public StorageProviderCallResult CreateGptPartition(
            int diskNumber,
            string? expectedUniqueId,
            long offsetBytes,
            long sizeBytes,
            uint alignmentBytes,
            Guid gptTypeGuid)
        {
            EventTimeline.Add($"wmi:create-gpt:{offsetBytes}:{sizeBytes}:{alignmentBytes}");
            SimDisk d = _disks[diskNumber];
            int nextNum = d.Partitions.Count == 0 ? 1 : d.Partitions.Max(p => p.Number) + 1;
            d.Partitions.Add(new SimPartition(nextNum, offsetBytes, sizeBytes, gptTypeGuid, Guid.NewGuid(), 0UL, null, null));
            return StorageProviderCallResult.Ok();
        }

        public StorageProviderCallResult CreateMbrPartition(
            int diskNumber,
            string? expectedUniqueId,
            long offsetBytes,
            long sizeBytes,
            uint alignmentBytes,
            ushort mbrType,
            bool isActive)
        {
            EventTimeline.Add($"wmi:create-mbr:{offsetBytes}:{sizeBytes}:{mbrType}:{isActive}");
            SimDisk d = _disks[diskNumber];
            int nextNum = d.Partitions.Count == 0 ? 1 : d.Partitions.Max(p => p.Number) + 1;
            d.Partitions.Add(new SimPartition(nextNum, offsetBytes, sizeBytes, null, null, 0UL, null, null, (byte)mbrType, isActive));
            return StorageProviderCallResult.Ok();
        }

        public StorageProviderCallResult FormatPartitionVolume(
            int diskNumber,
            long partitionOffsetBytes,
            long partitionLengthBytes,
            Guid? expectedPartitionGuid,
            string fileSystem,
            string label)
        {
            EventTimeline.Add($"wmi:format:{partitionOffsetBytes}:{fileSystem}");
            if (string.Equals(FailFormatOnFileSystem, fileSystem, StringComparison.OrdinalIgnoreCase))
            {
                return new StorageProviderCallResult(4, "Simulated format failure", 42000);
            }

            SimDisk d = _disks[diskNumber];
            int idx = d.Partitions.FindIndex(p => p.OffsetBytes == partitionOffsetBytes && p.LengthBytes == partitionLengthBytes);
            if (idx < 0)
            {
                return new StorageProviderCallResult(2, "Partition not found");
            }

            d.Partitions[idx] = d.Partitions[idx] with { FileSystem = fileSystem, Label = label };
            FormattedRanges.Add((diskNumber, partitionOffsetBytes, fileSystem));
            _remainingFormatPendingPolls = PostFormatPendingEnumerationPolls;
            return StorageProviderCallResult.Ok();
        }

        public ulong SetAndVerifyGptPartitionAttributes(int diskNumber, Guid partitionUniqueGuid, ulong gptAttributes)
        {
            SimDisk d = _disks[diskNumber];
            int idx = d.Partitions.FindIndex(p => p.GptUniqueGuid == partitionUniqueGuid);
            d.Partitions[idx] = d.Partitions[idx] with { GptAttributes = gptAttributes };
            return gptAttributes;
        }
    }
}
