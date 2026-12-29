using System.Globalization;
using SysBack.Core.Devices;
using SysBack.Core.Text;
using SysBack.Windows.Backup;

namespace SysBack.App.Services;

public sealed record BackupTargetCandidate
{
    public required string RootPath { get; init; }

    public required string DefaultCatalogDirectory { get; init; }

    public required string TitleText { get; init; }

    public required string ReasonAndNextStepText { get; init; }

    public required bool IsSelectable { get; init; }

    public required bool IsRecommended { get; init; }

    public required bool IsSamePhysicalDiskAsSource { get; init; }

    public required long? FreeBytes { get; init; }

    public required long? TotalBytes { get; init; }

    public required int SortRank { get; init; }
}

/// <summary>
/// 面向初级用户的备份保存位置推荐与冲突原因生成器（PLAN.md §1.4、§1.5、§3.3；TASKS.md T24）。
/// 主界面说明文案严格使用日常中文，指出具体冲突对象、原因与下一步建议。
/// </summary>
public static class BackupLocationRecommender
{
    public static IReadOnlyList<BackupTargetCandidate> BuildCandidates(
        DeviceSnapshot snapshot,
        string activeWindowsRootPath,
        long estimatedRequiredBytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string normalizedWinRoot = NormalizeRoot(activeWindowsRootPath);

        VolumeInfo? sourceWinVol = snapshot.Volumes.FirstOrDefault(v =>
            (v.DriveLetter is char dl &&
             string.Equals($"{char.ToUpperInvariant(dl)}:\\", normalizedWinRoot, StringComparison.OrdinalIgnoreCase)) ||
            v.MountPoints.Any(mp => string.Equals(NormalizeRoot(mp), normalizedWinRoot, StringComparison.OrdinalIgnoreCase)));

        int? sourceDiskNumber = sourceWinVol?.DiskExtents.Count == 1
            ? sourceWinVol.DiskExtents[0].DiskNumber
            : null;

        long safeNeedBytes = Math.Max(estimatedRequiredBytes, 1024L * 1024 * 1024);
        string needText = FormatGigabytes(safeNeedBytes);

        var list = new List<BackupTargetCandidate>();

        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            string? mountRoot = GetPrimaryBrowsableRoot(vol);
            if (mountRoot is null)
            {
                continue;
            }

            DiskInfo? disk = vol.DiskExtents.Count == 1
                ? snapshot.Disks.FirstOrDefault(d => d.DiskNumber == vol.DiskExtents[0].DiskNumber)
                : null;

            PartitionInfo? part = disk is not null && vol.DiskExtents.Count == 1
                ? disk.Partitions.FirstOrDefault(p =>
                    p.PartitionNumber == vol.DiskExtents[0].PartitionNumber ||
                    p.OffsetBytes == vol.DiskExtents[0].OffsetBytes)
                : null;

            bool isSourceWin = (sourceWinVol is not null && SameVolume(vol, sourceWinVol)) ||
                               string.Equals(mountRoot, normalizedWinRoot, StringComparison.OrdinalIgnoreCase);

            bool isSameDisk = sourceDiskNumber is int sdn &&
                              vol.DiskExtents.Any(e => e.DiskNumber == sdn);

            bool isExternalBus = disk?.BusType is StorageBusType.Usb or StorageBusType.Sd or StorageBusType.Mmc or StorageBusType.Ieee1394;
            string volumeDisplay = BuildVolumeHeader(mountRoot, vol, disk, isExternalBus, isSameDisk, isSourceWin);
            string defaultCatalog = Path.Combine(mountRoot, "SysBack");

            if (isSourceWin)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot} 是当前正在运行的 Windows 系统分区。原因：不能把系统备份保存到正在备份的系统分区自身。下一步：请改选独立外置移动硬盘或其他数据分区。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = true,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 90
                });
                continue;
            }

            if (part?.TypeGuid == BackupSharedPipeline.EspPartitionTypeGuid ||
                part?.TypeGuid == BackupSharedPipeline.WinRePartitionTypeGuid ||
                part?.TypeGuid == BackupSharedPipeline.MsrPartitionTypeGuid)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot} 是{UiTerminologyCatalog.PartitionBootDisplayName}或{UiTerminologyCatalog.PartitionWinReDisplayName}专用小分区。原因：系统专用分区不能存放备份文件。下一步：请改选外置移动硬盘或其他大容量分区。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 95
                });
                continue;
            }

            if (vol.IsOffline || vol.IsReadOnly || (disk?.IsReadOnly ?? false) || vol.BitLockerState == BitLockerState.Locked)
            {
                string lockDetail = vol.BitLockerState == BitLockerState.Locked
                    ? "该分区已开启 BitLocker 加密且当前处于锁定状态"
                    : "该磁盘当前处于只读或脱机状态";
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot}。原因：{lockDetail}，无法写入系统备份。下一步：请先在 Windows 中解锁该分区或关闭写保护后点击“重新扫描硬盘”。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 85
                });
                continue;
            }

            if (vol.DiskExtents.Count != 1 ||
                disk is null ||
                disk.IsDynamic ||
                disk.IsStorageSpaces ||
                disk.IsVirtual ||
                disk.BusType == StorageBusType.FileBackedVirtual)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot}。原因：该位置属于跨盘合并卷、存储池或挂载的虚拟磁盘文件，不适合作为可靠的物理备份盘。下一步：请插上并选择普通外置移动硬盘或基本硬盘分区。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 88
                });
                continue;
            }

            bool supportedFs = string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(vol.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase);
            if (!supportedFs)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot}。原因：该分区的格式不支持保存超过 4 GB 的大型系统备份文件。下一步：请改选已格式化为大容量格式的移动硬盘，或将该空闲盘重新格式化后再试。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 82
                });
                continue;
            }

            if (vol.FreeBytes is not long free || free < safeNeedBytes)
            {
                string freeStr = vol.FreeBytes is long fb ? FormatGigabytes(fb) : "未知";
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[空间不足] {volumeDisplay}",
                    ReasonAndNextStepText = $"冲突对象：{mountRoot}。原因：剩余可用空间不足（当前可用 {freeStr}，本次备份预计至少需要 {needText}）。下一步：请清理该硬盘上的无关大文件，或更换更大容量的移动硬盘。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 70
                });
                continue;
            }

            if (!isSameDisk && isExternalBus)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[推荐] {volumeDisplay}",
                    ReasonAndNextStepText = $"推荐理由：独立外置物理硬盘，空间充足（预计需要约 {needText}）；即使电脑内置硬盘损坏，此备份依然安全可用。",
                    IsSelectable = true,
                    IsRecommended = true,
                    IsSamePhysicalDiskAsSource = false,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 10
                });
            }
            else if (!isSameDisk)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[推荐] {volumeDisplay}",
                    ReasonAndNextStepText = $"推荐理由：与系统盘分离的另一块独立硬盘，空间充足（预计需要约 {needText}）；原系统硬盘损坏时可从这块硬盘恢复。",
                    IsSelectable = true,
                    IsRecommended = true,
                    IsSamePhysicalDiskAsSource = false,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 20
                });
            }
            else
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = volumeDisplay,
                    ReasonAndNextStepText = $"[!] 同盘风险提示：该分区与当前 Windows 系统位于同一块物理硬盘上（预计需要约 {needText}）。若整块硬盘发生物理故障，系统和这份备份会同时丢失；仅适合临时回退系统，建议事后另存一份到移动硬盘。",
                    IsSelectable = true,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = true,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 40
                });
            }
        }

        return list
            .OrderBy(c => c.SortRank)
            .ThenByDescending(c => c.FreeBytes ?? 0)
            .ThenBy(c => c.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string FormatGigabytes(long bytes)
    {
        double gib = bytes / (1024.0 * 1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{gib:F1} GB");
    }

    private static string BuildVolumeHeader(
        string mountRoot,
        VolumeInfo vol,
        DiskInfo? disk,
        bool isExternalBus,
        bool isSameDisk,
        bool isSourceWin)
    {
        string roleTag = isSourceWin
            ? "当前系统分区"
            : isExternalBus
                ? "外置移动硬盘"
                : isSameDisk
                    ? "本机硬盘其他分区"
                    : "另一块内置硬盘";

        string labelPart = string.IsNullOrWhiteSpace(vol.Label)
            ? mountRoot.TrimEnd('\\')
            : $"{mountRoot.TrimEnd('\\')} {SanitizeUiLabel(vol.Label)}";

        string spacePart = vol.FreeBytes is long free && vol.SizeBytes is long total
            ? $"剩余 {FormatGigabytes(free)} / 共 {FormatGigabytes(total)}"
            : vol.SizeBytes is long onlyTotal
                ? $"共 {FormatGigabytes(onlyTotal)}"
                : "容量未知";

        string modelPart = !string.IsNullOrWhiteSpace(disk?.Model)
            ? $" · {SanitizeUiLabel(disk.Model!)}"
            : string.Empty;

        return $"{roleTag} ({labelPart}{modelPart}) · {spacePart}";
    }

    private static string SanitizeUiLabel(string raw)
    {
        string text = raw.Trim();
        foreach (string forbidden in UiTerminologyCatalog.FindForbiddenMainUiTerms(text))
        {
            text = text.Replace(forbidden, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return string.IsNullOrWhiteSpace(text) ? "存储设备" : text;
    }

    private static bool SameVolume(VolumeInfo a, VolumeInfo b)
    {
        if (a.VolumeGuid.HasValue && b.VolumeGuid.HasValue)
        {
            return a.VolumeGuid.Value == b.VolumeGuid.Value;
        }

        return !string.IsNullOrWhiteSpace(a.VolumePath) &&
               string.Equals(a.VolumePath, b.VolumePath, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetPrimaryBrowsableRoot(VolumeInfo vol)
    {
        if (vol.DriveLetter is char dl)
        {
            return $"{char.ToUpperInvariant(dl)}:\\";
        }

        string? firstMount = vol.MountPoints
            .FirstOrDefault(mp => !string.IsNullOrWhiteSpace(mp) && !mp.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase));
        return firstMount is not null ? NormalizeRoot(firstMount) : null;
    }

    private static string NormalizeRoot(string path)
    {
        string trimmed = path.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        return trimmed.EndsWith('\\') ? trimmed : trimmed + "\\";
    }
}
