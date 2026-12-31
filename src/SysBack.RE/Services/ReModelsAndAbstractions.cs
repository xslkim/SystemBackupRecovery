using System.Globalization;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.OfflineBackup;
using SysBack.Windows.Restore;

namespace SysBack.RE.Services;

public enum RecoveryModeSelection
{
    ModeAOnlyWindows,
    ModeBWholeDisk
}

public enum RecoveryWizardStep
{
    SelectBackup,
    SelectTargetAndMode,
    VerifyAndPreview,
    FinalConfirm,
    Executing,
    Completed,
    Error
}

public enum DryRunWizardStep
{
    SelectBackup,
    SelectTargetAndMode,
    PreviewLayout,
    Completed,
    Error
}

public enum BootRepairWizardStep
{
    SelectTarget,
    ConfirmRepair,
    Executing,
    Completed,
    Error
}

public enum OfflineBackupWizardStep
{
    SelectSourceAndDestination,
    ConfirmBackup,
    Executing,
    Completed,
    Error
}

public sealed record ReDiscoveredBackupItem(
    string DirectoryPath,
    BackupManifest Manifest,
    int HostDiskNumber,
    string HostDiskDisplayModel,
    ByteRange HostVolumeRange);

public sealed record ReBackupDiscoverySnapshot(
    IReadOnlyList<ReDiscoveredBackupItem> ValidBackups,
    IReadOnlyList<DetectedBackupLocation> AllDetectedLocations);

public interface IReVerifiedBackupLease : IDisposable
{
    string DirectoryPath { get; }

    BackupManifest Manifest { get; }

    BackupFileIdentity BackupIdentity { get; }

    DetectedBackupLocation ActiveLocation { get; }
}

public sealed record ReAuxiliaryWorkspaceInfo(
    int DiskNumber,
    ByteRange VolumeRange,
    string WorkspaceDirectoryPath);

public sealed record BootRepairExecutionSummary(
    char TargetWindowsDriveLetter,
    int ArchivedEspFilesCount,
    string EspArchiveDirectoryPath,
    bool DefaultBootx64Verified);

/// <summary>
/// 只读恢复预检与演练后端接口（PLAN.md §1.4 第 3 项、TASKS.md T44）。
/// 编译期硬性隔离：不包含任何存储执行器、分区格式化、映像应用或引导写入方法。
/// </summary>
public interface IRecoveryReadOnlyBackend
{
    InterruptedRestoreRecord? InspectLastInterruptedRestore();

    DeviceSnapshot ProbeLiveDevicesWithoutMutatingSession();

    ReBackupDiscoverySnapshot DiscoverBackups(IReadOnlyList<string>? extraDirectories = null);

    Task<IReVerifiedBackupLease> VerifyBackupFullAsync(
        ReDiscoveredBackupItem item,
        IProgress<int>? percentProgress = null,
        CancellationToken cancellationToken = default);

    ReAuxiliaryWorkspaceInfo? ResolveOutOfScopeAuxiliaryWorkspace(
        DeviceSnapshot snapshot,
        int targetDiskNumber,
        ByteRange? modeAWinRange,
        ByteRange? modeAEspRange);

    ReusedEspRequest? InspectExistingEspForReuse(
        int diskNumber,
        PartitionInfo espPartition,
        VolumeInfo espVolume);
}

/// <summary>
/// 正式恢复写入后端接口（仅注入 <c>RecoveryWizardView</c>，绝不注入 <c>DryRunWizardView</c>）。
/// </summary>
public interface IRecoveryWriteBackend : IRecoveryReadOnlyBackend
{
    Task<RestoreExecutionResult> ExecuteConfirmedRestoreAsync(
        IReVerifiedBackupLease verifiedLease,
        OperationPlan plan,
        Confirmation confirmation,
        DeviceSnapshot confirmedSnapshot,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// “更多工具”后端接口（离线系统备份、独立启动修复、脱敏诊断包预览与导出）。
/// </summary>
public interface IReToolsBackend
{
    IReadOnlyList<OfflineWindowsInstallationCandidate> DiscoverOfflineInstallations();

    Task<OnlineBackupResult> ExecuteOfflineBackupAsync(
        OfflineBackupRequest request,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default);

    ReAuxiliaryWorkspaceInfo? ResolveOutOfScopeAuxiliaryWorkspace(
        DeviceSnapshot snapshot,
        int targetDiskNumber,
        ByteRange? modeAWinRange,
        ByteRange? modeAEspRange);

    ReusedEspRequest? InspectExistingEspForReuse(
        int diskNumber,
        PartitionInfo espPartition,
        VolumeInfo espVolume);

    Task<BootRepairExecutionSummary> ExecuteConfirmedBootRepairAsync(
        OperationPlan plan,
        Confirmation confirmation,
        DeviceSnapshot confirmedSnapshot,
        int targetDiskNumber,
        Guid windowsPartitionGuid,
        Guid espPartitionGuid,
        IProgress<string>? stageProgress = null,
        CancellationToken cancellationToken = default);

    string BuildRedactedDiagnosticsPreviewJson();

    Task<string> ExportRedactedDiagnosticsAsync(
        string targetDirectoryPath,
        CancellationToken cancellationToken = default);
}

internal static class RePlanningHelper
{
    public static WindowsSpaceBudgetRequest BuildWindowsSpaceBudget(BackupManifest manifest)
    {
        ManifestImage winImg = manifest.Images.First(i => i.Role == ImageRole.Windows);
        long minPartitionBytes = manifest.Engine == BackupEngineKind.Block && manifest.BlockImage is not null
            ? Math.Max(LayoutConstants.DefaultMinimumOsPartitionBytes, manifest.BlockImage.SourcePartitionLengthBytes)
            : LayoutConstants.DefaultMinimumOsPartitionBytes;

        return new WindowsSpaceBudgetRequest
        {
            ExpandedSizeUpperBoundBytes = winImg.ExpandedSizeUpperBoundBytes,
            SourceUsedBytes = winImg.SourceUsedBytes,
            MinimumOsPartitionBytes = minPartitionBytes
        };
    }

    public static long? ResolveWinReContentSizeBytes(BackupManifest manifest) =>
        manifest.WinRe.Kind switch
        {
            WinReKind.SeparateImage => manifest.Images.FirstOrDefault(i => i.Role == ImageRole.WinRe)?.ExpandedSizeUpperBoundBytes
                                       ?? manifest.WinRe.WimSizeBytes,
            WinReKind.WindowsImage => manifest.WinRe.WimSizeBytes,
            _ => null
        };

    public static VolumeInfo? FindSingleExtentVolume(DeviceSnapshot snapshot, int diskNumber, PartitionInfo part) =>
        snapshot.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1
            && v.DiskExtents[0].DiskNumber == diskNumber
            && v.DiskExtents[0].OffsetBytes == part.OffsetBytes
            && v.DiskExtents[0].LengthBytes == part.LengthBytes);

    public static IReadOnlyList<(PartitionInfo Partition, VolumeInfo? Volume, ByteRange Range)> FindUninspectedNonMsrPartitions(
        DeviceSnapshot snapshot,
        DiskInfo targetDisk)
    {
        var list = new List<(PartitionInfo, VolumeInfo?, ByteRange)>();
        foreach (PartitionInfo part in targetDisk.Partitions.OrderBy(p => p.OffsetBytes))
        {
            if (part.TypeGuid == LayoutConstants.GptMsrTypeGuid)
            {
                continue;
            }

            var range = new ByteRange(part.OffsetBytes, part.LengthBytes);
            VolumeInfo? vol = FindSingleExtentVolume(snapshot, targetDisk.DiskNumber, part);
            bool inspectable = vol is not null
                && vol.BitLockerState != BitLockerState.Locked
                && !string.IsNullOrWhiteSpace(vol.FileSystem)
                && !vol.IsOffline;

            if (!inspectable)
            {
                list.Add((part, vol, range));
            }
        }

        return list;
    }

    public static bool IsDiskProtectedFromSelection(
        DeviceSnapshot snapshot,
        DiskInfo disk,
        BootSourceResolution bootSource,
        IReadOnlyList<DetectedBackupLocation> allBackups,
        RecoveryModeSelection? mode,
        out string protectionReason)
    {
        if (bootSource.IsDiskProtectedBootMedia(disk))
        {
            protectionReason = "当前救援启动盘，已自动保护";
            return true;
        }

        if (disk.IsDynamic || disk.IsStorageSpaces || disk.IsVirtual)
        {
            protectionReason = "动态磁盘、存储池或虚拟磁盘文件，不受支持";
            return true;
        }

        if (disk.IsReadOnly || disk.IsOffline)
        {
            protectionReason = "磁盘处于只读写保护或脱机状态";
            return true;
        }

        if (!OperationPlanBuilder.HasReliableUniqueIdentity(snapshot, disk))
        {
            protectionReason = "缺少可核验的唯一硬件标识，已禁止写入";
            return true;
        }

        if (mode == RecoveryModeSelection.ModeBWholeDisk && allBackups.Any(b => b.DiskNumber == disk.DiskNumber))
        {
            protectionReason = "盘上存有系统备份，整盘清空已禁止";
            return true;
        }

        if (mode is null && allBackups.Any(b => b.DiskNumber == disk.DiskNumber))
        {
            // Disk has a backup: if every non-ESP/MSR partition on it is the backup volume (i.e. dedicated external backup drive), protect it
            bool hasOtherDataPartition = disk.Partitions.Any(p =>
                p.TypeGuid == LayoutConstants.GptBasicDataTypeGuid &&
                !allBackups.Any(b => b.DiskNumber == disk.DiskNumber && RangesOverlap(b.VolumeRange, new ByteRange(p.OffsetBytes, p.LengthBytes))));

            if (!hasOtherDataPartition)
            {
                protectionReason = "存有系统备份的外置备份硬盘，已自动保护";
                return true;
            }
        }

        protectionReason = string.Empty;
        return false;
    }

    public static IReadOnlyList<DiskBarSegmentViewModel> BuildModeAImpactSegments(
        DeviceSnapshot snapshot,
        DiskInfo targetDisk,
        Guid targetWinGuid,
        Guid? targetEspGuid)
    {
        var segments = new List<DiskBarSegmentViewModel>();
        foreach (PartitionInfo part in targetDisk.Partitions.OrderBy(p => p.OffsetBytes))
        {
            VolumeInfo? vol = FindSingleExtentVolume(snapshot, targetDisk.DiskNumber, part);
            string cap = FormatCapacity(part.LengthBytes);

            if (part.UniqueGuid == targetWinGuid)
            {
                segments.Add(new DiskBarSegmentViewModel(
                    UiTerminologyCatalog.PartitionWindowsDisplayName,
                    cap,
                    part.LengthBytes,
                    DiskSegmentImpactKind.Cleared));
            }
            else if (targetEspGuid.HasValue && part.UniqueGuid == targetEspGuid.Value)
            {
                segments.Add(new DiskBarSegmentViewModel(
                    UiTerminologyCatalog.PartitionBootDisplayName,
                    cap,
                    part.LengthBytes,
                    DiskSegmentImpactKind.Updated));
            }
            else
            {
                string title = DescribePartitionPlainTitle(part, vol);
                segments.Add(new DiskBarSegmentViewModel(
                    title,
                    cap,
                    part.LengthBytes,
                    DiskSegmentImpactKind.Preserved));
            }
        }

        return segments;
    }

    public static IReadOnlyList<DiskBarSegmentViewModel> BuildModeBImpactSegments(
        DeviceSnapshot snapshot,
        DiskInfo targetDisk)
    {
        if (targetDisk.Partitions.Count == 0)
        {
            return
            [
                new DiskBarSegmentViewModel(
                    "空白或未分区硬盘（将建立全新的系统分区结构）",
                    FormatCapacity(targetDisk.SizeBytes),
                    targetDisk.SizeBytes,
                    DiskSegmentImpactKind.Cleared)
            ];
        }

        var segments = new List<DiskBarSegmentViewModel>();
        foreach (PartitionInfo part in targetDisk.Partitions.OrderBy(p => p.OffsetBytes))
        {
            VolumeInfo? vol = FindSingleExtentVolume(snapshot, targetDisk.DiskNumber, part);
            bool uninspectable = part.TypeGuid != LayoutConstants.GptMsrTypeGuid
                && (vol is null || vol.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(vol.FileSystem) || vol.IsOffline);

            segments.Add(new DiskBarSegmentViewModel(
                DescribePartitionPlainTitle(part, vol),
                FormatCapacity(part.LengthBytes),
                part.LengthBytes,
                uninspectable ? DiskSegmentImpactKind.Uninspectable : DiskSegmentImpactKind.Cleared));
        }

        return segments;
    }

    public static IReadOnlyList<DiskBarSegmentViewModel> BuildBootRepairImpactSegments(
        DeviceSnapshot snapshot,
        DiskInfo targetDisk,
        Guid targetWinGuid,
        Guid targetEspGuid)
    {
        var segments = new List<DiskBarSegmentViewModel>();
        foreach (PartitionInfo part in targetDisk.Partitions.OrderBy(p => p.OffsetBytes))
        {
            VolumeInfo? vol = FindSingleExtentVolume(snapshot, targetDisk.DiskNumber, part);
            string cap = FormatCapacity(part.LengthBytes);
            DiskSegmentImpactKind impact = (part.UniqueGuid == targetWinGuid || part.UniqueGuid == targetEspGuid)
                ? DiskSegmentImpactKind.Updated
                : DiskSegmentImpactKind.Preserved;
            segments.Add(new DiskBarSegmentViewModel(
                DescribePartitionPlainTitle(part, vol),
                cap,
                part.LengthBytes,
                impact));
        }

        return segments;
    }

    public static string DescribeDiskPlainTitle(DiskInfo disk)
    {
        string model = SanitizePlainUiText(string.IsNullOrWhiteSpace(disk.Model) ? "本地硬盘" : disk.Model);
        return $"硬盘 #{disk.DiskNumber}：{model} · {FormatCapacity(disk.SizeBytes)}";
    }

    public static string DescribePartitionPlainTitle(PartitionInfo part, VolumeInfo? vol)
    {
        if (part.TypeGuid == LayoutConstants.GptEspTypeGuid)
        {
            return UiTerminologyCatalog.PartitionBootDisplayName;
        }

        if (part.TypeGuid == LayoutConstants.GptMsrTypeGuid)
        {
            return UiTerminologyCatalog.PartitionMsrDisplayName;
        }

        if (part.TypeGuid == LayoutConstants.GptWinReTypeGuid)
        {
            return UiTerminologyCatalog.PartitionWinReDisplayName;
        }

        if (vol is null || vol.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(vol.FileSystem))
        {
            return $"分区 #{part.PartitionNumber}（已加密或未识别格式）";
        }

        string letter = vol.DriveLetter is char dl ? $"{char.ToUpperInvariant(dl)}: " : string.Empty;
        string label = string.IsNullOrWhiteSpace(vol.Label)
            ? $"数据分区 #{part.PartitionNumber}"
            : SanitizePlainUiText(vol.Label);
        return $"{letter}{label}";
    }

    public static string SanitizePlainUiText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string text = raw.Trim()
            .Replace("WinRE", UiTerminologyCatalog.PartitionWinReDisplayName, StringComparison.OrdinalIgnoreCase)
            .Replace("ESP", UiTerminologyCatalog.PartitionBootDisplayName, StringComparison.OrdinalIgnoreCase)
            .Replace("WinPE", "救援环境", StringComparison.OrdinalIgnoreCase)
            .Replace("WIM", "系统备份文件", StringComparison.OrdinalIgnoreCase)
            .Replace("BCD", "启动配置", StringComparison.OrdinalIgnoreCase)
            .Replace("bcdboot", "启动修复工具", StringComparison.OrdinalIgnoreCase)
            .Replace("GPT", "新版分区表", StringComparison.OrdinalIgnoreCase)
            .Replace("MBR", "旧版分区表", StringComparison.OrdinalIgnoreCase)
            .Replace("SHA-256", "完整性校验值", StringComparison.OrdinalIgnoreCase)
            .Replace("VSS", "系统快照", StringComparison.OrdinalIgnoreCase);

        foreach (string bad in UiTerminologyCatalog.FindForbiddenMainUiTerms(text))
        {
            text = text.Replace(bad, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return string.IsNullOrWhiteSpace(text) ? "系统项目" : text;
    }

    public static string FormatCapacity(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1.0, bytes / (1024.0 * 1024.0)):F0} MB");
    }

    public static string ComputeStructuralTopologyDigest(DeviceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var parts = new List<string>(snapshot.Disks.Count + snapshot.Volumes.Count);

        foreach (DiskInfo disk in snapshot.Disks.OrderBy(d => d.DiskNumber))
        {
            parts.Add(LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(snapshot, disk.DiskNumber));
        }

        foreach (VolumeInfo opticalOrUnmapped in snapshot.Volumes
                     .Where(v => v.DiskExtents.Count == 0)
                     .OrderBy(v => v.VolumeGuid?.ToString("D") ?? string.Empty, StringComparer.Ordinal))
        {
            parts.Add($"unmapped:{opticalOrUnmapped.VolumeGuid:D}|{opticalOrUnmapped.FileSystem}|{opticalOrUnmapped.IsReadOnly}|{opticalOrUnmapped.IsOffline}");
        }

        return string.Join(";", parts);
    }

    public static void ApplySafeFocusToButton(Button targetButton, Form? hostForm = null)
    {
        Form? form = hostForm ?? targetButton.FindForm();
        if (form is not null)
        {
            form.AcceptButton = null;
        }

        Control child = targetButton;
        Control? parent = child.Parent;
        while (parent is not null)
        {
            if (parent is ContainerControl container)
            {
                container.ActiveControl = child;
                child = container;
            }

            parent = parent.Parent;
        }

        targetButton.Select();
    }

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;
}
