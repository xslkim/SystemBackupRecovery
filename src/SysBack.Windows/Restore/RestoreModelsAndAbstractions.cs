using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Windows.Backups;
using SysBack.Windows.Boot;

namespace SysBack.Windows.Restore;

public sealed record RestoreExecutionRequest
{
    public required VerifiedBackup VerifiedBackup { get; init; }

    public required OperationPlan Plan { get; init; }

    public required Confirmation Confirmation { get; init; }

    public required DeviceSnapshot ConfirmedSnapshot { get; init; }

    /// <summary>计划写入范围之外的可写工作目录（用于存放模式 A 的 ESP 留档、SYSTEM 配置单元备份与 WIMGAPI 临时文件）。</summary>
    public required string OutOfScopeWorkspaceDirectory { get; init; }

    /// <summary>可选的 T45“恢复后检查”发布目录（在 WinPE 中默认为 <c>X:\Program Files\SysBack\PostRestore</c>）。</summary>
    public string? PostRestoreSourceDirectory { get; init; }

    public bool UseBootEx2023Chain { get; init; }

    public bool AllowOverwriteThirdPartyFallbackBootx64 { get; init; } = true;
}

public sealed record RestoreProgress(
    OperationPhase Phase,
    string StageText,
    int? Percent,
    string? DetailPath = null);

public sealed record RestoreExecutionResult
{
    public required OperationPhase FinalPhase { get; init; }

    public required Guid TargetDiskGuid { get; init; }

    public required Guid TargetEspPartitionGuid { get; init; }

    public required Guid TargetWindowsPartitionGuid { get; init; }

    public Guid? TargetWinRePartitionGuid { get; init; }

    public EspArchiveResult? EspArchive { get; init; }

    public required MountedDevicesFixResult MountedDevicesFix { get; init; }

    public required UefiBootRebuildResult BootResult { get; init; }

    public required WinReConfigurationResult WinReResult { get; init; }

    public required bool PostRestoreDeployed { get; init; }

    public string? PostRestoreDeploymentWarning { get; init; }

    public required IReadOnlyList<string> PostRestoreManualSteps { get; init; }
}

public sealed class RestoreExecutionException : Exception
{
    public RestoreExecutionException(
        SysBackError error,
        OperationPhase interruptedPhase,
        IReadOnlyList<string> modifiedScopeDescriptions,
        Exception? innerException = null)
        : base(error?.Detail ?? error?.Id.ToString(), innerException)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
        InterruptedPhase = interruptedPhase;
        ModifiedScopeDescriptions = modifiedScopeDescriptions;
    }

    public SysBackError Error { get; }

    public OperationPhase InterruptedPhase { get; }

    public IReadOnlyList<string> ModifiedScopeDescriptions { get; }
}

public sealed record InterruptedRestoreRecord(
    Guid OperationId,
    OperationKind TaskKind,
    OperationPhase LastPhase,
    string? FailedOrLastStepKey,
    IReadOnlyList<string> ModifiedScopeDescriptions,
    string? ErrorDetail);

/// <summary>
/// 重进 WinPE 后的上次中断恢复记录解析器（PLAN.md §5.7、TASKS.md T42）。
/// </summary>
public static class RestoreJournalRecoveryInspector
{
    public static InterruptedRestoreRecord? TryInspectLastInterruptedRestore(IReadOnlyList<OperationJournalEntry> entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return null;
        }

        List<OperationJournalEntry> restoreEntries = entries
            .Where(e => e.TaskKind is OperationKind.RestoreModeA or OperationKind.RestoreModeB)
            .ToList();

        if (restoreEntries.Count == 0)
        {
            return null;
        }

        Guid lastOpId = restoreEntries[^1].OperationId;
        List<OperationJournalEntry> opEntries = restoreEntries.Where(e => e.OperationId == lastOpId).ToList();

        // If the operation cleanly reached OperationCompleted (AwaitingFirstBoot), it was not interrupted mid-restore
        if (opEntries.Any(e => e.Kind == JournalEntryKind.OperationCompleted && e.Phase == OperationPhase.AwaitingFirstBoot))
        {
            return null;
        }

        OperationKind kind = opEntries[0].TaskKind;
        OperationPhase lastPhase = opEntries[^1].Phase;
        string? lastStep = opEntries.LastOrDefault(e => !string.IsNullOrWhiteSpace(e.StepKey))?.StepKey;
        string? errorDetail = opEntries.LastOrDefault(e => e.Kind == JournalEntryKind.Error)?.Message;

        var modifiedScopes = new List<string>();
        foreach (OperationJournalEntry entry in opEntries)
        {
            if (entry.Kind is JournalEntryKind.StepIntent or JournalEntryKind.StepResult &&
                IsDestructiveOrMutatingStepKey(entry.StepKey))
            {
                string desc = DescribeStepImpact(entry.StepKey!);
                if (!modifiedScopes.Contains(desc, StringComparer.Ordinal))
                {
                    modifiedScopes.Add(desc);
                }
            }
        }

        return new InterruptedRestoreRecord(
            OperationId: lastOpId,
            TaskKind: kind,
            LastPhase: lastPhase,
            FailedOrLastStepKey: lastStep,
            ModifiedScopeDescriptions: modifiedScopes,
            ErrorDetail: errorDetail);
    }

    private static bool IsDestructiveOrMutatingStepKey(string? stepKey) =>
        stepKey is "clear-disk"
            or "initialize-gpt"
            or "create-esp-partition"
            or "format-esp-fat32"
            or "create-windows-partition"
            or "format-windows-ntfs"
            or "create-winre-partition"
            or "format-winre-ntfs"
            or "apply-windows-image"
            or "verify-mounted-devices"
            or "fix-mounted-devices"
            or "rebuild-uefi-boot"
            or "deploy-and-configure-winre";

    internal static string DescribeStepImpact(string stepKey) =>
        stepKey switch
        {
            "clear-disk" or "initialize-gpt" => "目标硬盘原有分区表已被清空并重新初始化",
            "create-esp-partition" or "format-esp-fat32" => "目标硬盘启动分区已被新建或格式化",
            "create-windows-partition" or "format-windows-ntfs" => "目标硬盘 Windows 系统分区已被格式化清空",
            "create-winre-partition" or "format-winre-ntfs" => "目标硬盘恢复环境分区已被新建或格式化",
            "apply-windows-image" => "已开始向目标 Windows 系统分区写入系统文件（当前可能不完整）",
            "verify-mounted-devices" or "fix-mounted-devices" => "已修改目标系统离线注册表盘符映射",
            "rebuild-uefi-boot" => "已修改目标启动分区引导文件与配置",
            "deploy-and-configure-winre" => "已写入系统自带恢复环境分区文件",
            _ => $"已执行写入步骤 {stepKey}"
        };
}

public interface IDisposableRestoreVolumeLease : IDisposable
{
    string RootDirectoryPath { get; }

    string DriveColon { get; }
}

public sealed record BoundRestoreVolumesSession(
    Guid TargetDiskGuid,
    Guid TargetEspPartitionGuid,
    Guid TargetWindowsPartitionGuid,
    Guid? TargetWinRePartitionGuid,
    bool HasPreservedRecoveryPartitionOnDisk,
    string EspRootPath,
    string EspBcdbootDriveColon,
    string WindowsRootPath,
    string? WinReRootPath,
    Action OnReleaseWinReEarly,
    Action OnDisposeAll) : IDisposable
{
    public void ReleaseWinReMountEarly() => OnReleaseWinReEarly();

    public void Dispose() => OnDisposeAll();
}

public interface IRestoreTargetVolumeBinder
{
    IDisposableRestoreVolumeLease MountExistingEspReadOnlyForArchive(int diskNumber, ByteRange espRange);

    BoundRestoreVolumesSession BindAndMountFormattedTargets(
        int diskNumber,
        ByteRange espRange,
        ByteRange windowsRange,
        ByteRange? winReRange);
}
