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

    public bool IsExternalDrive { get; init; }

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

        HashSet<int> rescueUsbDiskNumbers = snapshot.Volumes
            .Where(v => string.Equals(v.Label?.Trim(), "SYSBACK_PE", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(v.FileSystem?.Trim(), "FAT32", StringComparison.OrdinalIgnoreCase))
            .SelectMany(v => v.DiskExtents.Select(e => e.DiskNumber))
            .ToHashSet();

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
            bool isRescueUsbDisk = disk is not null && rescueUsbDiskNumbers.Contains(disk.DiskNumber);
            string volumeDisplay = BuildVolumeHeader(mountRoot, vol, disk, isExternalBus, isSameDisk, isSourceWin, isRescueUsbDisk);
            string defaultCatalog = Path.Combine(mountRoot, "SysBack");

            if (isSourceWin)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"{mountRoot} 是当前正在运行的系统盘，不能备份到自身 → 请改选移动硬盘或其他分区。",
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
                part?.TypeGuid == BackupSharedPipeline.MsrPartitionTypeGuid ||
                (string.Equals(vol.Label?.Trim(), "SYSBACK_PE", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(vol.FileSystem?.Trim(), "FAT32", StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"{mountRoot} 是系统或救援启动专用分区，不能存备份 → 请改选移动硬盘或其他大分区。",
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
                    ? "已开启加密且当前处于锁定状态"
                    : "当前处于只读或脱机状态";
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[不可选] {volumeDisplay}",
                    ReasonAndNextStepText = $"{mountRoot} {lockDetail} → 请先解锁或关闭写保护后点“重新扫描”。",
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
                    ReasonAndNextStepText = $"{mountRoot} 为跨盘合并卷或虚拟磁盘文件 → 请改选本机其他普通分区或移动硬盘。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    IsExternalDrive = isExternalBus,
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
                    ReasonAndNextStepText = $"{mountRoot} 分区格式不支持超过 4 GB 的大文件 → 请改选其他大容量分区（NTFS/exFAT）或移动硬盘。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    IsExternalDrive = isExternalBus,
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
                    ReasonAndNextStepText = $"{mountRoot} 空间不够（约需 {needText}，仅剩 {freeStr}）→ 请清理文件或换更大硬盘。",
                    IsSelectable = false,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = isSameDisk,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 70
                });
                continue;
            }

            if (!isSameDisk && isRescueUsbDisk)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = volumeDisplay,
                    ReasonAndNextStepText = $"[!] 这是救援 U 盘上的日常资料区（约需 {needText}）；存入系统备份后该 U 盘将受保护无法重做启动盘，建议优先存到独立移动硬盘。",
                    IsSelectable = true,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = false,
                    IsExternalDrive = true,
                    FreeBytes = vol.FreeBytes,
                    TotalBytes = vol.SizeBytes,
                    SortRank = 45
                });
            }
            else if (!isSameDisk && isExternalBus)
            {
                list.Add(new BackupTargetCandidate
                {
                    RootPath = mountRoot,
                    DefaultCatalogDirectory = defaultCatalog,
                    TitleText = $"[推荐] {volumeDisplay}",
                    ReasonAndNextStepText = $"[✓] 独立移动硬盘，电脑内置硬盘坏了也不受影响（约需 {needText}）。",
                    IsSelectable = true,
                    IsRecommended = true,
                    IsSamePhysicalDiskAsSource = false,
                    IsExternalDrive = true,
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
                    ReasonAndNextStepText = $"[✓] 本机另一块独立硬盘，与系统盘物理分开，空间充足可直接备份（约需 {needText}）。",
                    IsSelectable = true,
                    IsRecommended = true,
                    IsSamePhysicalDiskAsSource = false,
                    IsExternalDrive = false,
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
                    ReasonAndNextStepText = $"[!] 当前系统硬盘上的其他分区，支持直接备份（约需 {needText}）；勾选同盘风险提示即可继续，建议事后另存一份到外置盘。",
                    IsSelectable = true,
                    IsRecommended = false,
                    IsSamePhysicalDiskAsSource = true,
                    IsExternalDrive = false,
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
        bool isSourceWin,
        bool isRescueUsbDisk)
    {
        string roleTag = isSourceWin
            ? "当前系统分区"
            : isRescueUsbDisk
                ? "救援 U 盘资料区"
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
