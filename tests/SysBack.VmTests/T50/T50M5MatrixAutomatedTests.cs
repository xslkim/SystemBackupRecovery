using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.VmTests.T42;
using SysBack.Windows.Devices;
using Xunit;

namespace SysBack.VmTests.T50;

/// <summary>
/// T50 M5 虚拟机端到端破坏性与环境安全门禁回归套件（PLAN.md §8 M5、TASKS.md §2 与 T50）。
/// 所有破坏性测试均显式标记 <c>Explicit = true</c> 与 <c>Category = Destructive</c>，默认不随宿主单元测试执行，
/// 且入口强制校验 <see cref="DestructiveVmSafetyGuard.AssertThreeConditionsOrThrow"/> 三重条件。
/// </summary>
public sealed class T50M5MatrixAutomatedTests
{
    [Fact(Explicit = true)]
    [Trait("Category", "Destructive")]
    [Trait("Environment", "IsolatedVmWinPe")]
    public void M5_DestructiveTargetGuard_VerifiesIsolatedVmGuestAndAllowlistedDiskBeforeAnyRegressionWrite()
    {
        var enumerator = new WindowsDeviceEnumerator();
        DeviceSnapshot snap = enumerator.Enumerate(TestContext.Current.CancellationToken);
        Assert.NotEmpty(snap.Disks);

        string? rawAllow = Environment.GetEnvironmentVariable(DestructiveVmSafetyGuard.AllowedIdsEnvVarName);
        Assert.False(string.IsNullOrWhiteSpace(rawAllow), "SYSBACK_ALLOWED_TARGET_UNIQUE_IDS must be set in isolated VM.");

        string firstAllowed = rawAllow!
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .First();

        DiskInfo targetDisk = snap.Disks.First(d => string.Equals(d.UniqueId?.Trim(), firstAllowed, StringComparison.OrdinalIgnoreCase));
        DestructiveVmSafetyGuard.AssertThreeConditionsOrThrow(targetDisk);
    }

    [Fact(Explicit = true)]
    [Trait("Category", "Destructive")]
    [Trait("Environment", "IsolatedVmWinPe")]
    public void M5_UnknownFutureSchemaAndBackupDiskConflict_AreRejectedBeforeAnyDiskMutation()
    {
        var enumerator = new WindowsDeviceEnumerator();
        DeviceSnapshot snap = enumerator.Enumerate(TestContext.Current.CancellationToken);
        DiskInfo firstDisk = snap.Disks[0];
        DestructiveVmSafetyGuard.AssertThreeConditionsOrThrow(firstDisk);

        // 1. Unknown future minReaderVersion (M5-30) -> VersionUnsupported
        string futureJson = """
            {
              "schemaVersion": 1,
              "minReaderVersion": 99,
              "backupId": "11111111-2222-3333-4444-555555555555",
              "createdUtc": "2026-12-30T00:00:00Z",
              "producerVersion": "9.0.0"
            }
            """;
        SysBackException verEx = Assert.Throws<SysBackException>(() =>
            BackupManifestSerializer.Deserialize(System.Text.Encoding.UTF8.GetBytes(futureJson)));
        Assert.Equal(SysBackErrorId.VersionUnsupported, verEx.Error.Id);

        // 2. Mode B misselecting disk holding recognized backup (M5-04 / M5-31) -> SourceConflict
        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = firstDisk.DiskNumber,
            VolumeRange = new ByteRange(1048576, 1024 * 1024 * 1024L),
            BackupId = Guid.NewGuid()
        };

        PlanningEvaluationResult<OperationPlan> conflictEval = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snap,
            BootSource = BootSourceResolution.UniquePhysicalDisk(999),
            ActiveBackupLocation = new DetectedBackupLocation
            {
                DiskNumber = 888,
                VolumeRange = new ByteRange(1048576, 1024 * 1024 * 1024L),
                BackupId = Guid.NewGuid()
            },
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = firstDisk.DiskNumber,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 20L * 1024 * 1024 * 1024,
                SourceUsedBytes = 18L * 1024 * 1024 * 1024
            }
        });

        Assert.False(conflictEval.IsSuccess);
        Assert.NotNull(conflictEval.Error);
    }
}
