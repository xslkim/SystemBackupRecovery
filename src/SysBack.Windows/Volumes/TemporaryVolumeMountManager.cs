using System.Runtime.InteropServices;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Backup;

namespace SysBack.Windows.Volumes;

public interface IVolumeMountBackend
{
    bool IsDriveLetterInUse(char letter);

    bool SetMountPoint(string driveRoot, string volumeGuidPath);

    string? TryGetMountedVolumeGuidPath(string driveRoot);

    bool DeleteMountPoint(string driveRoot);
}

public sealed class Win32VolumeMountBackend : IVolumeMountBackend
{
    public bool IsDriveLetterInUse(char letter)
    {
        char upper = char.ToUpperInvariant(letter);
        uint bitmask = GetLogicalDrives();
        int bit = upper - 'A';
        if (bit is >= 0 and < 26 && (bitmask & (1u << bit)) != 0)
        {
            return true;
        }

        return TryGetMountedVolumeGuidPath($"{upper}:\\") is not null;
    }

    public bool SetMountPoint(string driveRoot, string volumeGuidPath) =>
        SetVolumeMountPointW(EnsureTrailingBackslash(driveRoot), EnsureTrailingBackslash(volumeGuidPath));

    public string? TryGetMountedVolumeGuidPath(string driveRoot)
    {
        var sb = new StringBuilder(128);
        return GetVolumeNameForVolumeMountPointW(EnsureTrailingBackslash(driveRoot), sb, (uint)sb.Capacity)
            ? EnsureTrailingBackslash(sb.ToString())
            : null;
    }

    public bool DeleteMountPoint(string driveRoot) =>
        DeleteVolumeMountPointW(EnsureTrailingBackslash(driveRoot));

    private static string EnsureTrailingBackslash(string s) => s.EndsWith('\\') ? s : s + "\\";

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        [Out] StringBuilder lpszVolumeName,
        uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);
}

/// <summary>
/// 按需临时卷盘符挂载管理器（PLAN.md §5.1 第 2 项；TASKS.md T31）。
/// 1. 已有盘符或目录挂载点的卷直接复用，不登记为临时挂载；
/// 2. 不自动挂载 ESP / MSR / WinRE 等隐藏系统分区；X: 始终保留给 WinPE；
/// 3. 挂载后立即复核卷 GUID 映射；退出或 Dispose 时严格只移除本次会话新建的临时挂载！
/// </summary>
public sealed class TemporaryVolumeMountManager : IDisposable
{
    private static readonly char[] CandidateDriveLetters =
    [
        'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N',
        'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'Y', 'Z', 'D', 'C'
    ];

    private readonly IVolumeMountBackend _backend;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, string> _sessionMountByVolumeGuidPath = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public TemporaryVolumeMountManager(IVolumeMountBackend? backend = null)
    {
        _backend = backend ?? new Win32VolumeMountBackend();
    }

    public IReadOnlyList<(string DriveRoot, string VolumeGuidPath)> ActiveSessionMounts
    {
        get
        {
            lock (_sync)
            {
                return _sessionMountByVolumeGuidPath
                    .Select(kv => (DriveRoot: kv.Value, VolumeGuidPath: kv.Key))
                    .ToArray();
            }
        }
    }

    public static bool IsHiddenSystemPartition(VolumeInfo volume, DeviceSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(volume);

        if (string.Equals(volume.Label?.Trim(), "SYSBACK_PE", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(volume.FileSystem?.Trim(), "FAT32", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (snapshot is null || volume.DiskExtents.Count != 1)
        {
            return false;
        }

        VolumeDiskExtent ext = volume.DiskExtents[0];
        DiskInfo? disk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == ext.DiskNumber);
        PartitionInfo? part = disk?.Partitions.FirstOrDefault(p =>
            p.PartitionNumber == ext.PartitionNumber || p.OffsetBytes == ext.OffsetBytes);

        if (part?.TypeGuid is not Guid tg)
        {
            return false;
        }

        return tg == BackupSharedPipeline.EspPartitionTypeGuid ||
               tg == BackupSharedPipeline.MsrPartitionTypeGuid ||
               tg == BackupSharedPipeline.WinRePartitionTypeGuid;
    }

    public string EnsureMounted(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);

        // 1. 已有盘符（且非 X:）或目录挂载点时直接复用，绝不纳入退出卸载列表
        if (volume.DriveLetter is char existingDl && char.ToUpperInvariant(existingDl) != 'X')
        {
            return $"{char.ToUpperInvariant(existingDl)}:\\";
        }

        string? existingMount = volume.MountPoints.FirstOrDefault(mp =>
            !string.IsNullOrWhiteSpace(mp) &&
            !mp.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) &&
            !mp.StartsWith("X:", StringComparison.OrdinalIgnoreCase));
        if (existingMount is not null)
        {
            return EnsureTrailingBackslash(existingMount);
        }

        if (string.IsNullOrWhiteSpace(volume.VolumePath))
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Advice = "目标分区缺少卷路径标识，无法安全建立临时访问挂载。",
                Detail = "VolumeInfo.VolumePath is null or empty."
            });
        }

        string volGuidPath = EnsureTrailingBackslash(volume.VolumePath);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_sessionMountByVolumeGuidPath.TryGetValue(volGuidPath, out string? alreadyMountedRoot))
            {
                string? currentTarget = _backend.TryGetMountedVolumeGuidPath(alreadyMountedRoot);
                if (string.Equals(currentTarget, volGuidPath, StringComparison.OrdinalIgnoreCase))
                {
                    return alreadyMountedRoot;
                }

                _sessionMountByVolumeGuidPath.Remove(volGuidPath);
            }

            char? chosenLetter = null;
            foreach (char candidate in CandidateDriveLetters)
            {
                // X: 永远保留给 WinPE；A: / B: 不在候选列表内
                if (candidate == 'X')
                {
                    continue;
                }

                if (!_backend.IsDriveLetterInUse(candidate))
                {
                    chosenLetter = candidate;
                    break;
                }
            }

            if (chosenLetter is not char letter)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.VolumeInUse,
                    Phase = OperationPhase.Verified,
                    Advice = "当前没有空闲盘符可用于临时挂载分区，请拔除多余存储设备后重试。",
                    Detail = "No free drive letter available for temporary mount."
                });
            }

            string driveRoot = $"{letter}:\\";
            if (!_backend.SetMountPoint(driveRoot, volGuidPath))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.VolumeInUse,
                    Phase = OperationPhase.Verified,
                    Advice = "无法为所选分区分配临时访问路径，该分区可能已被锁定或脱机。",
                    Detail = $"SetVolumeMountPointW failed for {driveRoot} -> {volGuidPath}."
                });
            }

            // 挂载后立即复核实际映射是否指向同一卷 GUID
            string? verifiedGuidPath = _backend.TryGetMountedVolumeGuidPath(driveRoot);
            if (!string.Equals(verifiedGuidPath, volGuidPath, StringComparison.OrdinalIgnoreCase))
            {
                _ = _backend.DeleteMountPoint(driveRoot);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Advice = "临时盘符映射复核不一致，已立即撤销挂载并中止操作。",
                    Detail = $"Mount verification mismatch on {driveRoot}: expected {volGuidPath}, actual {verifiedGuidPath ?? "null"}."
                });
            }

            _sessionMountByVolumeGuidPath[volGuidPath] = driveRoot;
            return driveRoot;
        }
    }

    public void RemoveAllSessionMounts()
    {
        lock (_sync)
        {
            foreach ((string expectedVolGuidPath, string driveRoot) in _sessionMountByVolumeGuidPath.ToArray())
            {
                try
                {
                    string? actualVolGuidPath = _backend.TryGetMountedVolumeGuidPath(driveRoot);
                    if (string.Equals(actualVolGuidPath, expectedVolGuidPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = _backend.DeleteMountPoint(driveRoot);
                    }
                }
                catch
                {
                    // 清理路径不抛出异常阻断退出
                }
            }

            _sessionMountByVolumeGuidPath.Clear();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            RemoveAllSessionMounts();
            _disposed = true;
        }
    }

    private static string EnsureTrailingBackslash(string s) => s.EndsWith('\\') ? s : s + "\\";
}
