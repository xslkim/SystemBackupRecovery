using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Windows.Backup;
using SysBack.Windows.Diagnostics;

namespace SysBack.Windows.Volumes;

/// <summary>
/// 在 WinPE 中为操作日志挑选计划写入范围外、不占用 <c>X:</c> 暂存盘、且不锁定待恢复离线系统盘的可写分区
/// （PLAN.md §4.2、§5.1、§5.7；S2 §1 第 8 项；TASKS.md T31）。
/// 当无独立可写分区（例如单硬盘电脑从只读光盘启动）时，自动降级为内存与屏幕日志，避免日志文件自身占用目标硬盘。
/// </summary>
public static class OutOfScopeWorkspaceLocator
{
    public static FileBackedOperationJournal CreateOutOfScopeJournal(
        DeviceSnapshot snapshot,
        BootSourceResolution bootSource,
        TemporaryVolumeMountManager mountManager,
        OperationPlan? activeWritePlan = null,
        RedactionContext? redactionContext = null,
        Func<string, bool>? isOfflineWindowsRootCheck = null,
        Func<string, bool>? hasSysBackFolderCheck = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(bootSource);
        ArgumentNullException.ThrowIfNull(mountManager);

        Func<string, bool> checkOfflineWin = isOfflineWindowsRootCheck
            ?? (root => Directory.Exists(Path.Combine(root, "Windows", "System32", "config")));
        Func<string, bool> checkHasSysBack = hasSysBackFolderCheck
            ?? (root => Directory.Exists(Path.Combine(root, "SysBack")));

        // 识别含有 ESP 的离线系统物理盘集合：在未指定具体 Mode A 计划前，避免将全局会话日志建在待整盘恢复的系统盘上
        HashSet<int> disksWithEsp = snapshot.Disks
            .Where(d => d.Partitions.Any(p => p.TypeGuid == BackupSharedPipeline.EspPartitionTypeGuid))
            .Select(d => d.DiskNumber)
            .ToHashSet();

        var candidates = new List<(VolumeInfo Volume, int Priority)>();

        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            if (vol.IsReadOnly || vol.IsOffline || vol.BitLockerState == BitLockerState.Locked)
            {
                continue;
            }

            if (TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snapshot))
            {
                continue;
            }

            bool supportedFs = string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(vol.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(vol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase);
            if (!supportedFs || vol.DiskExtents.Count == 0)
            {
                continue;
            }

            // 禁止消耗 X:\ 内存暂存盘
            if (vol.DriveLetter is 'X' or 'x' ||
                vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // 在启动阶段尚未选择恢复计划时，不主动为无盘符隐藏/特殊数据分区分配临时盘符，且避开含 ESP 的原系统盘
            bool hasPreExistingMount = vol.DriveLetter.HasValue ||
                                       vol.MountPoints.Any(m => !m.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase));
            if (activeWritePlan is null && !hasPreExistingMount)
            {
                continue;
            }

            bool onDiskWithEsp = vol.DiskExtents.Any(e => disksWithEsp.Contains(e.DiskNumber));
            if (activeWritePlan is null && onDiskWithEsp)
            {
                continue;
            }

            if (!JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
                    activeWritePlan,
                    vol.DiskExtents,
                    vol.IsReadOnly,
                    out _))
            {
                continue;
            }

            bool isOnProtectedBootUsb = bootSource.BootDiskNumber is int bdn &&
                                        vol.DiskExtents.All(e => e.DiskNumber == bdn);
            int basePriority = isOnProtectedBootUsb ? 10 : (onDiskWithEsp ? 50 : 20);
            candidates.Add((vol, basePriority));
        }

        foreach ((VolumeInfo vol, _) in candidates.OrderBy(c => c.Priority))
        {
            try
            {
                string root = mountManager.EnsureMounted(vol);

                // 绝不在离线 Windows 系统分区根上建立会话日志句柄
                if (checkOfflineWin(root))
                {
                    continue;
                }

                // 若存在带 SysBack 备份目录的独立盘，优先选用；先检查当前候选是否含 SysBack
                if (!checkHasSysBack(root) &&
                    candidates.Count > 1 &&
                    candidates.Any(other =>
                        other.Volume != vol &&
                        other.Volume.DriveLetter is char odl &&
                        checkHasSysBack($"{char.ToUpperInvariant(odl)}:\\")))
                {
                    continue;
                }

                string journalPath = Path.Combine(
                    root,
                    "SysBackLogs",
                    $"re-session-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");

                FileBackedOperationJournal journal = FileBackedOperationJournal.CreateWithMemoryFallback(
                    journalPath,
                    activeWritePlan,
                    vol.DiskExtents,
                    vol.IsReadOnly,
                    redactionContext);

                if (!journal.IsDegradedToMemory)
                {
                    return journal;
                }

                journal.Dispose();
            }
            catch
            {
                // 尝试下一个候选卷
            }
        }

        return FileBackedOperationJournal.CreateWithMemoryFallback(
            journalFilePath: null,
            plan: activeWritePlan,
            logVolumeExtents: null,
            isLogVolumeReadOnly: true,
            redactionContext: redactionContext);
    }
}
