using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using Xunit;

namespace SysBack.Core.Tests.Diagnostics;

public sealed class DiagnosticsRedactionAndBundleTests
{
    [Fact]
    public void DiagnosticBundlePreview_ExcludesAllSecretsPiiPathsGuidsSerialsLabelsAndRawManifest()
    {
        const string secretBitLockerKey = "123456-654321-111111-222222-333333-444444-555555-666666";
        const string secretPassword = "MySuperSecretPassword!99";
        const string secretUserName = "AliceZhang";
        const string secretHostName = "ALICE-THINKPAD-X1";
        const string secretVolumeLabel = "AlicePrivateVault";
        const string secretSerial = "S6B2NS0T998877X";
        const string secretPath = @"C:\Users\AliceZhang\Documents\Payroll\backup.wim";
        Guid diskGuid = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee");
        Guid partGuid = Guid.Parse("12121212-3434-4567-8901-232323232323");
        Guid volGuid = Guid.Parse("98989898-7676-4545-8383-101010101010");

        var snapshot = new DeviceSnapshot
        {
            EnumerationId = Guid.Parse("f0f0f0f0-e1e1-4d2d-8c3c-b4b4b4b4b4b4"),
            EnumeratedUtc = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero),
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 0,
                    DeviceInstanceId = $@"NVME\VEN_SAMSUNG&SN_{secretSerial}\0001",
                    PartitionStyle = PartitionStyle.Gpt,
                    UniqueId = secretSerial,
                    DiskGuid = diskGuid,
                    Model = $"VendorModel-{secretSerial}",
                    SizeBytes = 512L * 1024 * 1024 * 1024,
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
                            TypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"),
                            UniqueGuid = partGuid,
                            OffsetBytes = 1_048_576L,
                            LengthBytes = 209_715_200L,
                            Name = secretVolumeLabel,
                            IsReadOnly = false,
                        },
                    ],
                },
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = volGuid,
                    VolumePath = $@"\\?\Volume{{{volGuid}}}\",
                    DriveLetter = 'C',
                    MountPoints = [@"C:\", $@"C:\Users\{secretUserName}\Mount\"],
                    FileSystem = "NTFS",
                    Label = secretVolumeLabel,
                    SizeBytes = 500L * 1024 * 1024 * 1024,
                    FreeBytes = 200L * 1024 * 1024 * 1024,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.Unlocked,
                    DiskExtents =
                    [
                        new VolumeDiskExtent
                        {
                            DiskNumber = 0,
                            PartitionNumber = 1,
                            OffsetBytes = 1_048_576L,
                            LengthBytes = 209_715_200L,
                        },
                    ],
                },
            ],
        };

        Guid opId = Guid.Parse("77777777-6666-4555-8444-333333333333");
        var entries = new List<OperationJournalEntry>
        {
            new()
            {
                OperationId = opId,
                TaskKind = OperationKind.RestoreModeA,
                TimestampUtc = new DateTimeOffset(2026, 12, 29, 10, 1, 0, TimeSpan.Zero),
                Kind = JournalEntryKind.Error,
                Phase = OperationPhase.Failed,
                StepOrder = 2,
                StepKey = "apply-image",
                Message = $"Failed on host {secretHostName} user {secretUserName} at {secretPath} key={secretBitLockerKey} password={secretPassword}",
                Error = new SysBackError
                {
                    Id = SysBackErrorId.WimFailed,
                    NativeErrorCode = -2147024891,
                    Phase = OperationPhase.Failed,
                    Detail = $"Path {secretPath} serial {secretSerial} guid {diskGuid} label {secretVolumeLabel}",
                },
            },
        };

        var redactionContext = RedactionContext.FromDeviceSnapshot(
            snapshot,
            userName: secretUserName,
            hostName: secretHostName);

        DiagnosticBundle bundle = DiagnosticBundleBuilder.Build(
            producerVersion: "0.1.0",
            taskKind: OperationKind.RestoreModeA,
            currentPhase: OperationPhase.Failed,
            snapshot: snapshot,
            journalEntries: entries,
            lastError: entries[0].Error,
            redactionContext: redactionContext,
            generatedUtc: new DateTimeOffset(2026, 12, 29, 10, 2, 0, TimeSpan.Zero));

        string previewJson = DiagnosticBundleBuilder.SerializePreviewJson(bundle);

        Assert.Contains("\"producerVersion\": \"0.1.0\"", previewJson, StringComparison.Ordinal);
        Assert.Contains("\"errorId\": \"WimFailed\"", previewJson, StringComparison.Ordinal);
        Assert.Contains("\"roleCategory\": \"esp\"", previewJson, StringComparison.Ordinal);

        // Verify strict §9.3 exclusions
        Assert.DoesNotContain(secretBitLockerKey, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("123456-654321", previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretPassword, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretUserName, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretHostName, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretVolumeLabel, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretSerial, previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\Users", previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Payroll", previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(diskGuid.ToString("D"), previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(partGuid.ToString("D"), previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(volGuid.ToString("D"), previewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(opId.ToString("D"), previewJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void JournalWriteScopeValidator_RejectsLocationsOverlappingPlannedWriteRanges()
    {
        var modeAPlan = new OperationPlan
        {
            PlanId = Guid.NewGuid(),
            Kind = OperationKind.RestoreModeA,
            Steps =
            [
                new PlanStep
                {
                    Order = 1,
                    StepKey = "format-volume",
                    Target = new PlanTarget { Kind = PlanTargetKind.Partition, DiskNumber = 0, PartitionNumber = 3 },
                    WriteRange = new ByteRange(200_000_000L, 100_000_000_000L),
                    Preconditions = [],
                },
            ],
            ProtectedRanges = [],
            InitialLayoutDigest = "00",
            PlanDigest = "11",
        };

        // Overlaps Mode A target Windows partition -> rejected
        bool insideTarget = JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
            modeAPlan,
            [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = 200_000_000L, LengthBytes = 100_000_000_000L }],
            isReadOnlyVolume: false,
            out string? reason1);
        Assert.False(insideTarget);
        Assert.NotNull(reason1);

        // Separate preserved partition on Disk 0 in Mode A -> allowed
        bool preservedPartitionInModeA = JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
            modeAPlan,
            [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 4, OffsetBytes = 120_000_000_000L, LengthBytes = 50_000_000_000L }],
            isReadOnlyVolume: false,
            out _);
        Assert.True(preservedPartitionInModeA);

        // In Mode B (whole-disk clear), ANY partition on Disk 0 is rejected!
        var modeBPlan = modeAPlan with { Kind = OperationKind.RestoreModeB };
        bool sameDiskInModeB = JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
            modeBPlan,
            [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 4, OffsetBytes = 120_000_000_000L, LengthBytes = 50_000_000_000L }],
            isReadOnlyVolume: false,
            out string? reason2);
        Assert.False(sameDiskInModeB);
        Assert.NotNull(reason2);
    }

    [Fact]
    public async Task InMemoryOperationJournal_EnforcesIntentBeforeResultAndTracksInterruptedStep()
    {
        var journal = new InMemoryOperationJournal();
        Guid opId = Guid.NewGuid();

        var resultWithoutIntent = new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = OperationKind.RestoreModeB,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.StepResult,
            Phase = OperationPhase.PartitionsReady,
            StepOrder = 1,
            StepKey = "clear-disk",
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            journal.WriteResultAsync(resultWithoutIntent, TestContext.Current.CancellationToken));

        var intent1 = resultWithoutIntent with
        {
            Kind = JournalEntryKind.StepIntent,
            Phase = OperationPhase.WriteStarted,
        };
        await journal.WriteIntentAsync(intent1, TestContext.Current.CancellationToken);

        InterruptedOperationSummary? midCrash = OperationJournalRecoveryAnalyzer.AnalyzeInterrupted(journal.GetEntriesSnapshot());
        Assert.NotNull(midCrash);
        Assert.True(midCrash!.WasInterruptedMidStep);
        Assert.Equal(1, midCrash.InFlightStepOrder);
        Assert.Equal("clear-disk", midCrash.InFlightStepKey);

        await journal.WriteResultAsync(resultWithoutIntent, TestContext.Current.CancellationToken);
        await journal.WriteEventAsync(
            new OperationJournalEntry
            {
                OperationId = opId,
                TaskKind = OperationKind.RestoreModeB,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.AwaitingFirstBoot,
            },
            TestContext.Current.CancellationToken);

        InterruptedOperationSummary? completed = OperationJournalRecoveryAnalyzer.AnalyzeInterrupted(journal.GetEntriesSnapshot());
        Assert.Null(completed);
    }
}
