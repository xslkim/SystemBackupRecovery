using System.Windows.Forms;
using SysBack.App.Media;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Devices;
using SysBack.Windows.Diagnostics;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;
using SysBack.Windows.Media;

namespace SysBack.App.Services;

/// <summary>
/// Windows 端界面真实工作区服务实现（连接 T12 设备枚举、T14 日志、T21/T22 备份校验删除与 T23 在线备份）。
/// 普通权限下浏览、扫描与完整校验不加载任何 VSS 原生组件；仅在提升后执行在线备份时按需加载。
/// </summary>
public sealed class WindowsAppWorkspaceBackend : IAppWorkspaceBackend
{
    private readonly WindowsDeviceEnumerator _deviceEnumerator = new();
    private readonly WindowsFileIdentityResolver _identityResolver = new();
    private readonly WimgapiEngine _wimEngine = WimgapiEngine.CreateDefault();
    private readonly SbkPartitionBlockEngine _blockEngine = SbkPartitionBlockEngine.CreateDefault();
    private readonly BackupRepository _backupRepository;
    private readonly BackupSharedPipeline _sharedPipeline;
    private readonly FileSystemEfsScanner _efsScanner = new();
    private readonly WindowsSourceSystemInspector _systemInspector = new();
    private readonly Lock _scanLock = new();
    private IReadOnlyList<InvalidBackupDirectoryEntry> _lastInvalidEntries = [];

    public WindowsAppWorkspaceBackend()
    {
        _backupRepository = new BackupRepository(_wimEngine, _identityResolver, _blockEngine);
        _sharedPipeline = new BackupSharedPipeline(_identityResolver, _backupRepository);
    }

    public string ActiveWindowsRootPath => _systemInspector.ActiveWindowsRootPath;

    public DeviceSnapshot EnumerateDevices(CancellationToken cancellationToken = default) =>
        _deviceEnumerator.Enumerate(cancellationToken);

    public BackupPreflightInspection InspectBackupPreflight(
        OnlineBackupRequest request,
        CancellationToken cancellationToken = default) =>
        InspectBackupPreflight(request, progress: null, cancellationToken);

    public BackupPreflightInspection InspectBackupPreflight(
        OnlineBackupRequest request,
        IProgress<BackupPreflightProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        progress?.Report(new BackupPreflightProgress(
            StageTitle: "正在检查系统分区与启动环境…",
            Percent: null,
            DetailText: "正在读取磁盘与分区布局",
            Stages:
            [
                new ProgressStageBadge("1. 检查系统与分区", IsCompleted: false, IsActive: true),
                new ProgressStageBadge("2. 核算目标盘空间", IsCompleted: false, IsActive: false),
                new ProgressStageBadge("3. 检查单文件加密状态", IsCompleted: false, IsActive: false)
            ]));

        DeviceSnapshot snapshot = _deviceEnumerator.Enumerate(cancellationToken);
        VolumeInfo activeWinVol = LocateActiveWindowsVolume(snapshot, _systemInspector.ActiveWindowsRootPath);
        DiskInfo? sourceDisk = FindSourceDisk(snapshot, activeWinVol);
        PartitionInfo? sourceWinPart = sourceDisk is not null && activeWinVol.DiskExtents.Count == 1
            ? sourceDisk.Partitions.FirstOrDefault(p =>
                p.PartitionNumber == activeWinVol.DiskExtents[0].PartitionNumber ||
                p.OffsetBytes == activeWinVol.DiskExtents[0].OffsetBytes)
            : null;
        PartitionInfo? winRePart = BackupSharedPipeline.SelectAssociatedWinRePartition(sourceDisk, sourceWinPart);
        VolumeInfo? winReVol = winRePart is not null
            ? snapshot.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Count == 1 &&
                v.DiskExtents[0].DiskNumber == activeWinVol.DiskExtents[0].DiskNumber &&
                (v.DiskExtents[0].PartitionNumber == winRePart.PartitionNumber ||
                 v.DiskExtents[0].OffsetBytes == winRePart.OffsetBytes))
            : null;

        SourceOsMetadata osMeta = _systemInspector.InspectSourceOs(
            _systemInspector.ActiveWindowsRootPath,
            winReVol?.VolumePath);

        progress?.Report(new BackupPreflightProgress(
            StageTitle: "正在核算保存位置剩余可用空间…",
            Percent: null,
            DetailText: "正在核对备份容量余量",
            Stages:
            [
                new ProgressStageBadge("1. 检查系统与分区", IsCompleted: true, IsActive: false),
                new ProgressStageBadge("2. 核算目标盘空间", IsCompleted: false, IsActive: true),
                new ProgressStageBadge("3. 检查单文件加密状态", IsCompleted: false, IsActive: false)
            ]));

        BackupPreflightReport report = _sharedPipeline.EvaluatePreflight(
            snapshot,
            activeWinVol,
            request.TargetRootDirectory,
            request.IncludeEspImage,
            request.IncludeSeparateWinReImage,
            osMeta);

        IReadOnlyList<string> efsFiles = [];
        if (request.Engine != Core.Manifest.BackupEngineKind.Block)
        {
            IReadOnlyList<ProgressStageBadge> efsStages =
            [
                new ProgressStageBadge("1. 检查系统与分区", IsCompleted: true, IsActive: false),
                new ProgressStageBadge("2. 核算目标盘空间", IsCompleted: true, IsActive: false),
                new ProgressStageBadge("3. 检查单文件加密状态", IsCompleted: false, IsActive: true)
            ];

            progress?.Report(new BackupPreflightProgress(
                StageTitle: "正在检查系统盘是否存在单文件加密…",
                Percent: null,
                DetailText: "正在快速扫描系统分区文件",
                Stages: efsStages));

            long lastReportTick = Environment.TickCount64;
            efsFiles = _efsScanner.ScanForEncryptedFiles(
                _systemInspector.ActiveWindowsRootPath,
                count =>
                {
                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= 100)
                    {
                        lastReportTick = now;
                        progress?.Report(new BackupPreflightProgress(
                            StageTitle: "正在检查系统盘是否存在单文件加密…",
                            Percent: null,
                            DetailText: $"已快速扫描 {count:N0} 个系统文件",
                            Stages: efsStages));
                    }
                },
                cancellationToken);
        }

        bool lowBatteryNoAc = CheckLowBatteryWithoutAc();
        IReadOnlyList<string> otherDataVolumes = BuildExcludedDataVolumesSummary(snapshot, activeWinVol);

        return new BackupPreflightInspection(
            Report: report,
            EncryptedFilePaths: efsFiles,
            IsRunningOnLowBatteryWithoutAc: lowBatteryNoAc,
            OtherLocalDataVolumeDescriptions: otherDataVolumes);
    }

    public async Task<OnlineBackupResult> ExecuteOnlineBackupAsync(
        OnlineBackupRequest request,
        string? userNote,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        OnlineBackupCoordinator coordinator;
        try
        {
            coordinator = OnlineBackupCoordinator.CreateDefault(ResolveVssNativeDllPath());
        }
        catch (FileNotFoundException ex)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VssFailed,
                Phase = OperationPhase.Failed,
                Advice = "未找到系统快照支撑组件文件，请确认程序发布目录完整，或使用救援 U 盘执行离线备份。",
                Detail = ex.Message
            }, ex);
        }

        DeviceSnapshot snapshot = _deviceEnumerator.Enumerate(cancellationToken);
        VolumeInfo? targetVol = TryFindContainingVolume(snapshot, request.TargetRootDirectory);
        string journalPath = Path.Combine(
            Path.GetFullPath(request.TargetRootDirectory),
            "logs",
            $"backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");

        using FileBackedOperationJournal journal = FileBackedOperationJournal.CreateWithMemoryFallback(
            journalFilePath: journalPath,
            plan: null,
            logVolumeExtents: targetVol?.DiskExtents,
            isLogVolumeReadOnly: targetVol?.IsReadOnly ?? false);

        OnlineBackupRequest effectiveRequest = request with
        {
            JournalFilePath = journal.Location
        };

        OnlineBackupResult result = await Task.Run(
            () => coordinator.ExecuteAsync(effectiveRequest, journal, progress, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(userNote))
        {
            BackupNoteStore.SaveNote(request.TargetRootDirectory, result.BackupId, userNote);
        }

        return result;
    }

    public IReadOnlyList<DiscoveredBackupItem> DiscoverBackups(string? explicitCatalogDirectory = null)
    {
        var items = new List<DiscoveredBackupItem>();
        var invalids = new List<InvalidBackupDirectoryEntry>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(explicitCatalogDirectory))
        {
            CollectFromDirectory(explicitCatalogDirectory, ResolveDriveLabel(explicitCatalogDirectory), items, invalids, seenDirs);
        }
        else
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    {
                        continue;
                    }

                    string sysBackRoot = Path.Combine(drive.RootDirectory.FullName, "SysBack");
                    if (!Directory.Exists(sysBackRoot))
                    {
                        continue;
                    }

                    string label = SafeFormatDriveLabel(drive);
                    CollectFromDirectory(sysBackRoot, label, items, invalids, seenDirs);
                }
                catch
                {
                    // 忽略无权限或瞬时不可读驱动器
                }
            }
        }

        lock (_scanLock)
        {
            _lastInvalidEntries = invalids;
        }

        return items
            .OrderByDescending(i => i.Entry.Manifest.CreatedUtc)
            .ToArray();
    }

    public IReadOnlyList<InvalidBackupDirectoryEntry> GetLastInvalidBackupEntries()
    {
        lock (_scanLock)
        {
            return _lastInvalidEntries.ToArray();
        }
    }

    public void RestartToAdvancedBootMenu() =>
        new WindowsMediaMakerBackend().RestartToAdvancedBootMenu();

    public async Task VerifyBackupFullAsync(
        string backupDirectoryPath,
        IProgress<BackupVerificationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using VerifiedBackup verified = await Task.Run(
            () => _backupRepository.VerifyFullAsync(backupDirectoryPath, progress, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<BackupDeletionPlan> PrepareDeleteBackupAsync(
        string backupDirectoryPath,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => _backupRepository.PrepareDeleteAsync(backupDirectoryPath, cancellationToken), cancellationToken);

    public BackupDeletionResult ExecuteDeleteBackup(BackupDeletionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        BackupDeletionResult result = _backupRepository.ExecuteDelete(plan);

        string? catalogRoot = Path.GetDirectoryName(plan.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(catalogRoot))
        {
            BackupNoteStore.RemoveNote(catalogRoot, plan.BackupId);
        }

        return result;
    }

    public IReadOnlyList<BrowserVolumeItem> GetBrowsableVolumes(bool forBackupTarget)
    {
        if (forBackupTarget)
        {
            try
            {
                DeviceSnapshot snap = _deviceEnumerator.Enumerate();
                IReadOnlyList<BackupTargetCandidate> candidates = BackupLocationRecommender.BuildCandidates(
                    snap,
                    _systemInspector.ActiveWindowsRootPath,
                    estimatedRequiredBytes: 4L * 1024 * 1024 * 1024);

                return candidates
                    .Select(c => new BrowserVolumeItem(c.RootPath, c.TitleText, c.IsSelectable))
                    .ToArray();
            }
            catch
            {
                // 普通权限或特殊环境下退回 DriveInfo 只读浏览
            }
        }

        string activeRoot = NormalizeRoot(_systemInspector.ActiveWindowsRootPath);
        var results = new List<BrowserVolumeItem>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                {
                    continue;
                }

                string root = NormalizeRoot(drive.RootDirectory.FullName);
                bool isSource = string.Equals(root, activeRoot, StringComparison.OrdinalIgnoreCase);
                bool selectable = !forBackupTarget || !isSource;
                string label = SafeFormatDriveLabel(drive);
                string free = BackupLocationRecommender.FormatGigabytes(drive.AvailableFreeSpace);
                results.Add(new BrowserVolumeItem(
                    root,
                    isSource && forBackupTarget
                        ? $"{label}（当前系统分区，不可用于存放备份）"
                        : $"{label}（可用 {free}）",
                    selectable));
            }
            catch
            {
                // 跳过不可读驱动器
            }
        }

        return results;
    }

    public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath)
    {
        return SafeLocalFileBrowserService.ListEntriesSafe(parentPath, includeHiddenAndSystem: false, hidePartialTempDirs: true)
            .Where(e => e.IsDirectory)
            .Select(e => e.Name)
            .ToArray();
    }

    public BrowserFileSystemCallbacks CreateFileBrowserCallbacks(bool allowManagement) =>
        new(
            ListEntries: (dir, includeHidden) => SafeLocalFileBrowserService
                .ListEntriesSafe(dir, includeHidden, hidePartialTempDirs: true)
                .Select(e => new BrowserFileSystemEntry(
                    e.Name,
                    e.FullPath,
                    e.IsDirectory ? BrowserEntryKind.Directory : BrowserEntryKind.File,
                    e.SizeBytes,
                    e.ModifiedLocal,
                    e.IsHiddenOrSystem,
                    e.IsReparsePoint))
                .ToArray(),
            CreateDirectory: allowManagement
                ? (parent, name) =>
                {
                    LocalFileBrowserResult r = SafeLocalFileBrowserService.CreateDirectorySafe(parent, name);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            RenameEntry: allowManagement
                ? (path, newName) =>
                {
                    LocalFileBrowserResult r = SafeLocalFileBrowserService.RenameEntrySafe(path, newName);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            DeleteEntry: allowManagement
                ? (path, isDir) =>
                {
                    LocalFileBrowserResult r = SafeLocalFileBrowserService.DeleteEntrySafe(path, isDir);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null);

    private void CollectFromDirectory(
        string targetPath,
        string driveDisplay,
        List<DiscoveredBackupItem> validItems,
        List<InvalidBackupDirectoryEntry> invalidItems,
        HashSet<string> seenDirs)
    {
        string full = Path.GetFullPath(targetPath);
        if (!Directory.Exists(full))
        {
            return;
        }

        // 支持用户直接选中某个具体备份子目录，也支持选中外层总目录（如 E:\SysBack）
        bool hasDirectPair = Directory.GetFiles(full, "*.wim", SearchOption.TopDirectoryOnly).Length > 0 ||
                             Directory.GetFiles(full, "*.sbk", SearchOption.TopDirectoryOnly).Length > 0 ||
                             Directory.GetFiles(full, "*.json", SearchOption.TopDirectoryOnly).Length > 0;

        if (hasDirectPair)
        {
            try
            {
                BackupListEntry single = _backupRepository.InspectQuick(full);
                if (seenDirs.Add(single.DirectoryPath))
                {
                    string? parentRoot = Path.GetDirectoryName(single.DirectoryPath);
                    IReadOnlyDictionary<Guid, string> notes = parentRoot is not null
                        ? BackupNoteStore.LoadNotes(parentRoot)
                        : new Dictionary<Guid, string>();
                    notes.TryGetValue(single.Manifest.BackupId, out string? note);
                    validItems.Add(new DiscoveredBackupItem(single, driveDisplay, note ?? string.Empty));
                }
            }
            catch (SysBackException ex)
            {
                invalidItems.Add(new InvalidBackupDirectoryEntry(full, SanitizeInvalidReason(ex.Error.Id)));
            }
            catch
            {
                invalidItems.Add(new InvalidBackupDirectoryEntry(full, "备份文件不完整或无法读取"));
            }

            return;
        }

        BackupCatalogScanResult scan = _backupRepository.ScanDirectory(full);
        IReadOnlyDictionary<Guid, string> catalogNotes = BackupNoteStore.LoadNotes(full);

        foreach (BackupListEntry entry in scan.ValidCandidates)
        {
            if (seenDirs.Add(entry.DirectoryPath))
            {
                catalogNotes.TryGetValue(entry.Manifest.BackupId, out string? note);
                validItems.Add(new DiscoveredBackupItem(entry, driveDisplay, note ?? string.Empty));
            }
        }

        foreach (InvalidBackupDirectoryEntry inv in scan.InvalidEntries)
        {
            invalidItems.Add(new InvalidBackupDirectoryEntry(inv.DirectoryPath, "备份文件对缺失、长度不符或内容已损坏"));
        }
    }

    private static string SanitizeInvalidReason(SysBackErrorId id) => id switch
    {
        SysBackErrorId.VersionUnsupported => "该备份由更高版本的工具创建，当前版本暂不支持",
        _ => "备份文件对缺失、长度不符或内容已损坏"
    };

    private static string? ResolveVssNativeDllPath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "SysBack.Vss.Native.dll");
        if (File.Exists(local))
        {
            return local;
        }

        // 开发期直接从仓库构建输出回退查找
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "SysBack.Vss.Native", "bin", "x64", "Release", "SysBack.Vss.Native.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return local;
    }

    private static bool CheckLowBatteryWithoutAc()
    {
        try
        {
            PowerStatus ps = SystemInformation.PowerStatus;
            if (ps.PowerLineStatus == PowerLineStatus.Offline &&
                (ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0)
            {
                return ps.BatteryLifePercent is > 0f and < 0.35f;
            }
        }
        catch
        {
            // 虚拟机或台式机无电池传感器时按电源正常处理
        }

        return false;
    }

    private static IReadOnlyList<string> BuildExcludedDataVolumesSummary(DeviceSnapshot snapshot, VolumeInfo activeWinVol)
    {
        var list = new List<string>();
        foreach (VolumeInfo v in snapshot.Volumes)
        {
            if (v.DriveLetter is not char dl)
            {
                continue;
            }

            if (activeWinVol.VolumeGuid.HasValue && v.VolumeGuid == activeWinVol.VolumeGuid)
            {
                continue;
            }

            if (activeWinVol.DriveLetter is char winDl && char.ToUpperInvariant(dl) == char.ToUpperInvariant(winDl))
            {
                continue;
            }

            string label = string.IsNullOrWhiteSpace(v.Label) ? "本地分区" : SanitizeText(v.Label!);
            string size = v.SizeBytes is long sb ? $"（{BackupLocationRecommender.FormatGigabytes(sb)}）" : string.Empty;
            list.Add($"{char.ToUpperInvariant(dl)}: {label}{size}");
        }

        return list;
    }

    private static VolumeInfo LocateActiveWindowsVolume(DeviceSnapshot snapshot, string activeWindowsRoot)
    {
        string normalized = NormalizeRoot(activeWindowsRoot);
        VolumeInfo? match = snapshot.Volumes.FirstOrDefault(v =>
            (v.DriveLetter is char dl &&
             string.Equals($"{char.ToUpperInvariant(dl)}:\\", normalized, StringComparison.OrdinalIgnoreCase)) ||
            v.MountPoints.Any(mp => string.Equals(NormalizeRoot(mp), normalized, StringComparison.OrdinalIgnoreCase)));

        return match ?? throw new SysBackException(new SysBackError
        {
            Id = SysBackErrorId.DeviceIdentityChanged,
            Phase = OperationPhase.Verified,
            Advice = "无法在当前磁盘列表中定位正在运行的 Windows 系统分区，请使用管理员权限重新打开程序。",
            Detail = $"Active Windows volume '{normalized}' not found in DeviceSnapshot."
        });
    }

    private static DiskInfo? FindSourceDisk(DeviceSnapshot snapshot, VolumeInfo winVol) =>
        winVol.DiskExtents.Count == 1
            ? snapshot.Disks.FirstOrDefault(d => d.DiskNumber == winVol.DiskExtents[0].DiskNumber)
            : null;

    private static VolumeInfo? TryFindContainingVolume(DeviceSnapshot snapshot, string targetPath)
    {
        string full = Path.GetFullPath(targetPath);
        return snapshot.Volumes
            .SelectMany(v =>
            {
                var roots = new List<string>(v.MountPoints.Count + 1);
                if (v.DriveLetter is char dl)
                {
                    roots.Add($"{char.ToUpperInvariant(dl)}:\\");
                }

                roots.AddRange(v.MountPoints);
                return roots.Select(mp => (Volume: v, Root: NormalizeRoot(mp)));
            })
            .Where(x => full.StartsWith(x.Root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Root.Length)
            .Select(x => x.Volume)
            .FirstOrDefault();
    }

    private static string ResolveDriveLabel(string directoryPath)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (!string.IsNullOrWhiteSpace(root))
            {
                return SafeFormatDriveLabel(new DriveInfo(root));
            }
        }
        catch
        {
            // ignore
        }

        return "本地存储位置";
    }

    private static string SafeFormatDriveLabel(DriveInfo drive)
    {
        string letter = drive.Name.TrimEnd('\\');
        try
        {
            string volLabel = drive.IsReady ? SanitizeText(drive.VolumeLabel) : string.Empty;
            return string.IsNullOrWhiteSpace(volLabel) ? letter : $"{letter} {volLabel}";
        }
        catch
        {
            return letter;
        }
    }

    private static string SanitizeText(string raw)
    {
        string clean = raw.Trim();
        foreach (string bad in UiTerminologyCatalog.FindForbiddenMainUiTerms(clean))
        {
            clean = clean.Replace(bad, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return clean;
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
