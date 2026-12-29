using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Windows.Diagnostics;
using Xunit;

namespace SysBack.Windows.Tests.Diagnostics;

public sealed class FileBackedOperationJournalTests
{
    [Fact]
    public async Task FileBackedJournal_PersistsIntentBeforeWriteAndRecoversAfterSimulatedPowerLoss()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBack-T14-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string journalPath = Path.Combine(tempDir, "operation.jsonl");

        try
        {
            var plan = CreateSampleModeBPlanOnDisk(targetDiskNumber: 1);
            IReadOnlyList<VolumeDiskExtent> externalLogVolumeExtents =
            [
                new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = 1, OffsetBytes = 1_048_576L, LengthBytes = 64_000_000_000L },
            ];

            Guid opId = Guid.NewGuid();
            using (FileBackedOperationJournal journal = FileBackedOperationJournal.Create(
                       journalPath,
                       plan,
                       externalLogVolumeExtents,
                       isLogVolumeReadOnly: false))
            {
                Assert.Equal(journalPath, journal.Location);
                Assert.False(journal.IsDegradedToMemory);

                // StepResult without prior StepIntent must fail immediately
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    journal.WriteResultAsync(
                        new OperationJournalEntry
                        {
                            OperationId = opId,
                            TaskKind = OperationKind.RestoreModeB,
                            TimestampUtc = DateTimeOffset.UtcNow,
                            Kind = JournalEntryKind.StepResult,
                            Phase = OperationPhase.PartitionsReady,
                            StepOrder = 1,
                            StepKey = "clear-disk",
                        },
                        TestContext.Current.CancellationToken));

                await journal.WriteIntentAsync(
                    new OperationJournalEntry
                    {
                        OperationId = opId,
                        TaskKind = OperationKind.RestoreModeB,
                        TimestampUtc = DateTimeOffset.UtcNow,
                        Kind = JournalEntryKind.StepIntent,
                        Phase = OperationPhase.WriteStarted,
                        StepOrder = 1,
                        StepKey = "clear-disk",
                        Message = "Clearing target disk key=123456-654321-111111-222222-333333-444444-555555-666666",
                    },
                    TestContext.Current.CancellationToken);

                // Verify intent is already durably flushed on disk BEFORE step execution even begins!
                string onDiskDuringStep;
                using (var liveReadStream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var liveReader = new StreamReader(liveReadStream))
                {
                    onDiskDuringStep = await liveReader.ReadToEndAsync(TestContext.Current.CancellationToken);
                }

                Assert.Contains("StepIntent", onDiskDuringStep, StringComparison.Ordinal);
                Assert.Contains("clear-disk", onDiskDuringStep, StringComparison.Ordinal);
                Assert.DoesNotContain("123456-654321", onDiskDuringStep, StringComparison.Ordinal);
            }

            // Simulate torn partial trailing bytes from power loss
            await File.AppendAllTextAsync(journalPath, "{\"OperationId\":\"truncated-power-loss", TestContext.Current.CancellationToken);

            IReadOnlyList<OperationJournalEntry> recovered = FileBackedOperationJournal.ReadPersistedEntries(journalPath);
            Assert.Single(recovered);
            InterruptedOperationSummary? summary = OperationJournalRecoveryAnalyzer.AnalyzeInterrupted(recovered);
            Assert.NotNull(summary);
            Assert.True(summary!.WasInterruptedMidStep);
            Assert.Equal("clear-disk", summary.InFlightStepKey);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task JournalAndExporter_RefuseTargetWriteRangeAndDegradeToMemoryWhenUnwritable()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBack-T14-Scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var plan = CreateSampleModeBPlanOnDisk(targetDiskNumber: 1);
            IReadOnlyList<VolumeDiskExtent> conflictingExtentsOnTargetDisk =
            [
                new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 2, OffsetBytes = 100_000_000L, LengthBytes = 50_000_000_000L },
            ];

            // Strict creation inside planned write range throws SourceConflict without creating any file
            string forbiddenJournalPath = Path.Combine(tempDir, "forbidden.jsonl");
            var ex = Assert.Throws<SysBackException>(() =>
                FileBackedOperationJournal.Create(
                    forbiddenJournalPath,
                    plan,
                    conflictingExtentsOnTargetDisk,
                    isLogVolumeReadOnly: false));
            Assert.Equal(SysBackErrorId.SourceConflict, ex.Error.Id);
            Assert.False(File.Exists(forbiddenJournalPath));

            // Fallback factory degrades gracefully to memory + screen buffer when volume is read-only or in conflict
            using FileBackedOperationJournal degraded = FileBackedOperationJournal.CreateWithMemoryFallback(
                forbiddenJournalPath,
                plan,
                conflictingExtentsOnTargetDisk,
                isLogVolumeReadOnly: true);

            Assert.True(degraded.IsDegradedToMemory);
            Assert.Null(degraded.Location);
            Assert.False(string.IsNullOrWhiteSpace(degraded.DegradationScreenNotice));
            Assert.False(File.Exists(forbiddenJournalPath));

            Guid opId = Guid.NewGuid();
            await degraded.WriteIntentAsync(
                new OperationJournalEntry
                {
                    OperationId = opId,
                    TaskKind = OperationKind.RestoreModeB,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Kind = JournalEntryKind.StepIntent,
                    Phase = OperationPhase.Verified,
                    StepOrder = 1,
                    StepKey = "dry-run-check",
                },
                TestContext.Current.CancellationToken);

            Assert.Single(degraded.GetBufferedEntries());

            // Diagnostic / dry-run bundle exporter also refuses to write into planned write scope
            DiagnosticBundle bundle = DiagnosticBundleBuilder.Build(
                producerVersion: "0.1.0",
                taskKind: OperationKind.RestoreModeB,
                currentPhase: OperationPhase.Verified,
                snapshot: null,
                journalEntries: degraded.GetBufferedEntries(),
                lastError: null);

            string forbiddenExportPath = Path.Combine(tempDir, "diag.json");
            var exportEx = await Assert.ThrowsAsync<SysBackException>(() =>
                DiagnosticBundleExporter.ExportAsync(
                    bundle,
                    forbiddenExportPath,
                    plan,
                    conflictingExtentsOnTargetDisk,
                    isDestinationReadOnly: false,
                    cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(SysBackErrorId.SourceConflict, exportEx.Error.Id);
            Assert.False(File.Exists(forbiddenExportPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static OperationPlan CreateSampleModeBPlanOnDisk(int targetDiskNumber) => new()
    {
        PlanId = Guid.NewGuid(),
        Kind = OperationKind.RestoreModeB,
        Steps =
        [
            new PlanStep
            {
                Order = 1,
                StepKey = "clear-disk",
                Target = new PlanTarget { Kind = PlanTargetKind.Disk, DiskNumber = targetDiskNumber },
                WriteRange = new ByteRange(0, 128L * 1024 * 1024 * 1024),
                Preconditions = [],
            },
        ],
        ProtectedRanges = [],
        InitialLayoutDigest = "aa",
        PlanDigest = "bb",
    };
}
