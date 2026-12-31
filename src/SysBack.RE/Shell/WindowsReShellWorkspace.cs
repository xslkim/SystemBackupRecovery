using System.Diagnostics;
using System.Globalization;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Devices;
using SysBack.Windows.Diagnostics;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// WinPE 救援端外壳工作区实现（PLAN.md §4.2、§5.1 第 1/2 项；TASKS.md T31）。
/// 统一托管启动源判定、设备枚举、按需临时盘符分配（退出时严格只卸载本次新建挂载）、
/// BitLocker 密码与 48 位恢复密钥解锁、<c>drvload</c> 驱动加载与范围外操作记录。
/// </summary>
public sealed class WindowsReShellWorkspace : IReShellWorkspace, IDisposable
{
    private readonly WindowsDeviceEnumerator _deviceEnumerator = new();
    private readonly TemporaryVolumeMountManager _mountManager = new();
    private readonly BitLockerVolumeUnlocker _bitLockerUnlocker = new();
    private readonly PeDriverLoader _driverLoader;
    private readonly FileBackedOperationJournal _journal;
    private readonly WinPeStartupReport _startupBaselineReport;
    private WinPeStartupReport _currentStartupReport;
    private DeviceSnapshot _latestSnapshot;

    public WindowsReShellWorkspace()
    {
        SysBack.Windows.Backup.Win32ExecutionStateSleepInhibitor.TryActivateWinPeHighPerformanceSchemeBestEffort();
        WinPeStartupReport rawStartup = new WinPeStartupInspector().Inspect();
        _driverLoader = new PeDriverLoader(_deviceEnumerator);
        _latestSnapshot = _deviceEnumerator.Enumerate();
        _startupBaselineReport = WinPeStartupInspector.BindStartupHardwareIdentity(rawStartup, _latestSnapshot);
        _currentStartupReport = _startupBaselineReport;
        _journal = OutOfScopeWorkspaceLocator.CreateOutOfScopeJournal(
            _latestSnapshot,
            _currentStartupReport.BootSource,
            _mountManager);
    }

    public WinPeStartupReport StartupReport => _currentStartupReport;

    public int HardwareEpoch => _driverLoader.HardwareEpoch;

    public IOperationJournal Journal => _journal;

    public TemporaryVolumeMountManager MountManager => _mountManager;

    public DeviceSnapshot GetLatestDevices(bool forceRescan = false)
    {
        if (forceRescan)
        {
            _latestSnapshot = _deviceEnumerator.Enumerate();
            RefreshLiveSessionState();
        }

        return _latestSnapshot;
    }

    public IReadOnlyList<VolumeInfo> GetLockedBitLockerVolumes()
    {
        DeviceSnapshot snap = GetLatestDevices(forceRescan: true);
        IReadOnlySet<string> mmiLockedTokens = _bitLockerUnlocker.GetLockedVolumeTokens();

        return snap.Volumes
            .Where(v => !string.IsNullOrWhiteSpace(v.VolumePath) && IsVolumeLocked(v, mmiLockedTokens))
            .ToArray();
    }

    public string? TryGetRecoveryKeyIdPrefix(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return _bitLockerUnlocker.TryGetRecoveryKeyIdPrefix(volume.VolumePath ?? string.Empty);
    }

    public BitLockerUnlockOutcome UnlockVolumeWithRecoveryKey(VolumeInfo volume, string recoveryKey48Digit)
    {
        ArgumentNullException.ThrowIfNull(volume);
        BitLockerUnlockOutcome outcome = _bitLockerUnlocker.UnlockWithRecoveryKey(
            volume.VolumePath ?? string.Empty,
            recoveryKey48Digit);

        if (outcome.Succeeded)
        {
            _latestSnapshot = _deviceEnumerator.Enumerate();
            RefreshLiveSessionState();
        }

        return outcome;
    }

    public BitLockerUnlockOutcome UnlockVolumeWithPassphrase(VolumeInfo volume, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(volume);
        BitLockerUnlockOutcome outcome = _bitLockerUnlocker.UnlockWithPassphrase(
            volume.VolumePath ?? string.Empty,
            passphrase);

        if (outcome.Succeeded)
        {
            _latestSnapshot = _deviceEnumerator.Enumerate();
            RefreshLiveSessionState();
        }

        return outcome;
    }

    public DriverLoadOutcome LoadDriverAndRescan(string infFilePath)
    {
        DriverLoadOutcome outcome = _driverLoader.LoadDriverAndRescan(infFilePath);
        if (_driverLoader.LatestRescannedSnapshot is not null)
        {
            _latestSnapshot = _driverLoader.LatestRescannedSnapshot;
            RefreshLiveSessionState();
        }

        return outcome;
    }

    private void RefreshLiveSessionState()
    {
        _currentStartupReport = WinPeStartupInspector.RefreshForLiveHardware(_startupBaselineReport, _latestSnapshot);
        _ = _journal.CheckBackingMediumOrDegrade();
    }

    public IReadOnlyList<BrowserVolumeItem> MountAndGetBrowsableDataVolumes()
    {
        DeviceSnapshot snap = GetLatestDevices(forceRescan: true);
        IReadOnlySet<string> mmiLockedTokens = _bitLockerUnlocker.GetLockedVolumeTokens();
        var items = new List<BrowserVolumeItem>();

        foreach (VolumeInfo vol in snap.Volumes)
        {
            if (vol.DriveLetter is 'X' or 'x' ||
                vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snap))
            {
                continue;
            }

            if (IsVolumeLocked(vol, mmiLockedTokens))
            {
                string lockedSize = vol.SizeBytes is long sz ? FormatGiB(sz) : "容量未知";
                items.Add(new BrowserVolumeItem(
                    vol.VolumePath ?? "locked",
                    $"已加密锁定的分区（{lockedSize} · 请先点击解锁加密分区）",
                    IsSelectable: false));
                continue;
            }

            if (vol.IsOffline || string.IsNullOrWhiteSpace(vol.FileSystem))
            {
                continue;
            }

            try
            {
                string root = _mountManager.EnsureMounted(vol);
                string label = string.IsNullOrWhiteSpace(vol.Label) ? "数据分区" : SanitizeLabel(vol.Label!);
                string cap = vol.FreeBytes is long fr && vol.SizeBytes is long tot
                    ? $"剩余 {FormatGiB(fr)} / 共 {FormatGiB(tot)}"
                    : vol.SizeBytes is long onlyTot
                        ? $"共 {FormatGiB(onlyTot)}"
                        : "可读分区";

                items.Add(new BrowserVolumeItem(
                    root,
                    $"{root.TrimEnd('\\')} {label}（{cap}）",
                    IsSelectable: true));
            }
            catch
            {
                // 跳过无法挂载的异常卷
            }
        }

        return items;
    }

    public IReadOnlyList<string> ListSubdirectoriesSafe(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return [];
        }

        try
        {
            var result = new List<string>();
            foreach (string sub in Directory.EnumerateDirectories(directoryPath))
            {
                try
                {
                    var info = new DirectoryInfo(sub);
                    if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                    {
                        continue;
                    }

                    result.Add(info.Name);
                }
                catch
                {
                    // ignore inaccessible directory
                }
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<string> ListInfFilesSafe(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directoryPath, "*.inf", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public BrowserFileSystemCallbacks CreateFileBrowserCallbacks(bool allowManagement) =>
        new(
            ListEntries: (dir, includeHidden) => SysBack.Windows.Files.SafeLocalFileBrowserService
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
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.CreateDirectorySafe(parent, name);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            RenameEntry: allowManagement
                ? (path, newName) =>
                {
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.RenameEntrySafe(path, newName);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            DeleteEntry: allowManagement
                ? (path, isDir) =>
                {
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.DeleteEntrySafe(path, isDir);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null);

    public void RequestSystemPowerAction(bool reboot)
    {
        // 严格保护宿主机：仅在确认处于 WinPE (MiniNT) 环境时才允许调用 wpeutil 重启或关机！
        if (!StartupReport.IsWinPe)
        {
            return;
        }

        string wpeutil = Path.Combine(Environment.SystemDirectory, "wpeutil.exe");
        if (!File.Exists(wpeutil))
        {
            return;
        }

        // 先移除本次会话临时挂载再关机/重启
        _mountManager.RemoveAllSessionMounts();

        var psi = new ProcessStartInfo
        {
            FileName = wpeutil,
            Arguments = reboot ? "Reboot" : "Shutdown",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using Process? proc = Process.Start(psi);
    }

    public void Dispose()
    {
        _journal.Dispose();
        _mountManager.Dispose();
    }

    private static bool IsVolumeLocked(VolumeInfo v, IReadOnlySet<string> mmiLockedTokens)
    {
        if (v.BitLockerState == BitLockerState.Locked)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(v.VolumePath) &&
            mmiLockedTokens.Contains(BitLockerVolumeUnlocker.NormalizeToken(v.VolumePath)))
        {
            return true;
        }

        if (v.DriveLetter is char dl &&
            mmiLockedTokens.Contains($"{char.ToUpperInvariant(dl)}:"))
        {
            return true;
        }

        return false;
    }

    private static string FormatGiB(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB");

    private static string SanitizeLabel(string raw)
    {
        string clean = raw.Trim();
        foreach (string bad in UiTerminologyCatalog.FindForbiddenMainUiTerms(clean))
        {
            clean = clean.Replace(bad, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return string.IsNullOrWhiteSpace(clean) ? "数据分区" : clean;
    }
}
