using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Windows.Backup;
using SysBack.Windows.Boot;

namespace SysBack.Windows.OfflineBackup;

/// <summary>
/// 离线 Windows 系统元数据读取器：通过离线 <c>SYSTEM\MountedDevices</c> 与 <c>SOFTWARE</c> 配置单元读取原系统盘符和版本，
/// 绝不读取当前运行中的 WinPE 注册表或 WinPE 分配的临时盘符（PLAN.md §3.2、§3.4；TASKS.md T43）。
/// </summary>
public sealed class Win32OfflineSourceSystemInspector : IOfflineSourceSystemInspector
{
    private readonly IOfflineRegistryHiveBackend _hiveBackend;
    private readonly OfflineMountedDevicesService _mountedDevicesService;

    public Win32OfflineSourceSystemInspector(IOfflineRegistryHiveBackend? hiveBackend = null)
    {
        _hiveBackend = hiveBackend ?? new Win32OfflineRegistryHiveBackend();
        _mountedDevicesService = new OfflineMountedDevicesService(_hiveBackend);
    }

    public SourceOsMetadata InspectOfflineSourceOs(
        string mountedWindowsRootPath,
        Guid sourceWindowsPartitionGuid,
        string? mountedSeparateWinReRootPath)
    {
        if (string.IsNullOrWhiteSpace(mountedWindowsRootPath))
        {
            throw CreateMetaError(SysBackErrorId.BackupInvalid, "离线系统分区根路径为空。");
        }

        string root = mountedWindowsRootPath.TrimEnd('\\') + "\\";
        string softwareHivePath = Path.Combine(root, @"Windows\System32\config\SOFTWARE");
        string winloadEfiPath = Path.Combine(root, @"Windows\System32\winload.efi");

        if (!File.Exists(softwareHivePath) || !File.Exists(winloadEfiPath))
        {
            throw CreateMetaError(
                SysBackErrorId.VersionUnsupported,
                "所选分区缺少 UEFI 启动加载器（winload.efi）或注册表配置单元，无法作为 UEFI x64 Windows 系统备份。");
        }

        VerifyOfflineBinaryIsX64(winloadEfiPath);

        char? mountedDevLetter = _mountedDevicesService.TryReadOfflineWindowsDriveLetter(root, sourceWindowsPartitionGuid);

        string productName = "Windows";
        string edition = "Professional";
        string currentBuild = "26100";
        string ubrSuffix = string.Empty;
        string majorMinor = "10.0";
        char? pathNameLetter = null;

        using (IOfflineRegistryHiveSession session = _hiveBackend.LoadHive(softwareHivePath, writable: false))
        {
            try
            {
                const string cvKey = @"Microsoft\Windows NT\CurrentVersion";
                productName = session.GetStringValue(cvKey, "ProductName") ?? productName;
                edition = session.GetStringValue(cvKey, "EditionID") ?? productName;
                currentBuild = session.GetStringValue(cvKey, "CurrentBuild")
                    ?? session.GetStringValue(cvKey, "CurrentBuildNumber")
                    ?? currentBuild;

                string? ubr = session.GetStringValue(cvKey, "UBR");
                if (!string.IsNullOrWhiteSpace(ubr))
                {
                    ubrSuffix = "." + ubr.Trim();
                }

                string? pathName = session.GetStringValue(cvKey, "PathName");
                if (!string.IsNullOrWhiteSpace(pathName) &&
                    pathName.Length >= 2 &&
                    char.IsAsciiLetter(pathName[0]) &&
                    pathName[1] == ':')
                {
                    char cand = char.ToUpperInvariant(pathName[0]);
                    if (cand != 'X')
                    {
                        pathNameLetter = cand;
                    }
                }
            }
            finally
            {
                session.Unload();
            }
        }

        char resolvedLetter = mountedDevLetter ?? pathNameLetter
            ?? throw CreateMetaError(
                SysBackErrorId.DriveLetterFixFailed,
                "无法从离线系统注册表中确认原 Windows 系统盘符，已停止离线备份以避免记录错误的救援环境盘符。");

        string fullWinVer = $"{majorMinor}.{currentBuild}";
        string fullBuild = $"{currentBuild}{ubrSuffix}";

        long? inWinReSize = TryGetNonZeroFileLength(Path.Combine(root, @"Windows\System32\Recovery\Winre.wim"));
        long? sepWinReSize = !string.IsNullOrWhiteSpace(mountedSeparateWinReRootPath)
            ? TryGetNonZeroFileLength(Path.Combine(mountedSeparateWinReRootPath.TrimEnd('\\') + "\\", @"Recovery\WindowsRE\winre.wim"))
            : null;

        return new SourceOsMetadata(
            WindowsVersion: fullWinVer,
            WindowsBuild: fullBuild,
            Edition: string.IsNullOrWhiteSpace(edition) ? productName : edition,
            Architecture: "x64",
            FirmwareMode: FirmwareMode.Uefi,
            WindowsDriveLetter: $"{char.ToUpperInvariant(resolvedLetter)}:",
            InWindowsWinReWimSizeBytes: inWinReSize,
            SeparatePartitionWinReWimSizeBytes: sepWinReSize);
    }

    private static void VerifyOfflineBinaryIsX64(string peBinaryPath)
    {
        using var fs = new FileStream(peBinaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 256)
        {
            throw CreateMetaError(SysBackErrorId.VersionUnsupported, "离线系统启动文件已损坏。");
        }

        Span<byte> mz = stackalloc byte[64];
        fs.ReadExactly(mz);
        if (mz[0] != 0x4D || mz[1] != 0x5A)
        {
            throw CreateMetaError(SysBackErrorId.VersionUnsupported, "离线系统启动文件格式无效。");
        }

        int peOffset = BitConverter.ToInt32(mz.Slice(60, 4));
        if (peOffset < 64 || peOffset + 6 > fs.Length)
        {
            throw CreateMetaError(SysBackErrorId.VersionUnsupported, "离线系统启动文件 PE 头部无效。");
        }

        fs.Position = peOffset;
        Span<byte> peHdr = stackalloc byte[6];
        fs.ReadExactly(peHdr);
        ushort machine = BitConverter.ToUInt16(peHdr.Slice(4, 2));
        if (machine != 0x8664)
        {
            throw CreateMetaError(
                SysBackErrorId.VersionUnsupported,
                $"SysBack v1 仅支持 64 位（x64）Windows 系统（检测到架构标识 0x{machine:X4}）。");
        }
    }

    private static long? TryGetNonZeroFileLength(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 0 ? fi.Length : null;
        }
        catch
        {
            return null;
        }
    }

    private static SysBackException CreateMetaError(SysBackErrorId id, string detail) =>
        new(new SysBackError
        {
            Id = id,
            Phase = OperationPhase.Verified,
            Advice = detail,
            Detail = detail
        });
}

/// <summary>
/// Win32 离线源卷文件系统脏标记（<c>FSCTL_IS_VOLUME_DIRTY</c>）检查与防并发写入锁保护器（PLAN.md §3.4、TASKS.md T43）。
/// </summary>
public sealed class Win32OfflineVolumeHealthAndLockProvider : IOfflineVolumeHealthAndLockProvider
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const uint FsctlIsVolumeDirty = 0x00090078;

    public bool TryCheckVolumeDirtyState(VolumeInfo volume, out bool isDirty, out string? failureReason)
    {
        isDirty = false;
        failureReason = null;

        string? devicePath = NormalizeDeviceVolumePathNoTrailingSlash(volume);
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            failureReason = "无法解析离线系统分区的设备卷路径，无法核实文件系统健康状态。";
            return false;
        }

        using SafeFileHandle hVol = CreateFileW(
            devicePath,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (hVol.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            failureReason = $"无法打开离线系统分区核实文件系统状态（错误码 {err}）。";
            return false;
        }

        bool ok = DeviceIoControl(
            hVol,
            FsctlIsVolumeDirty,
            IntPtr.Zero,
            0,
            out uint dirtyFlags,
            sizeof(uint),
            out uint bytesReturned,
            IntPtr.Zero);

        if (!ok || bytesReturned < sizeof(uint))
        {
            int err = Marshal.GetLastWin32Error();
            failureReason = $"无法读取离线系统分区的文件系统一致性标记（错误码 {err}）。";
            return false;
        }

        if (dirtyFlags != 0)
        {
            isDirty = true;
            failureReason = $"检测到离线系统分区存在待修复的文件系统错误或未正常卸载标记（0x{dirtyFlags:X}）。请先正常进入 Windows 完全关机，或运行 chkdsk 修复后再备份。";
        }

        return true;
    }

    public IDisposable? TryAcquireConcurrentWriteGuard(
        VolumeInfo volume,
        string mountedWindowsRootPath,
        out string? failureReason)
    {
        failureReason = null;
        string? devicePath = NormalizeDeviceVolumePathNoTrailingSlash(volume);
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            failureReason = "无法获取离线系统分区设备路径，无法确认并发写入保护。";
            return null;
        }

        // 1. Probe FSCTL_LOCK_VOLUME first: succeeds ONLY if zero external open handles exist on the volume!
        using (SafeFileHandle hLock = CreateFileW(
                   devicePath,
                   GenericRead | GenericWrite,
                   FileShareRead | FileShareWrite,
                   IntPtr.Zero,
                   OpenExisting,
                   0,
                   IntPtr.Zero))
        {
            if (hLock.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                failureReason = $"无法独占核查源系统分区占用状态（错误码 {err}）。请关闭所有正在访问该分区的命令行或浏览窗口后重试。";
                return null;
            }

            bool locked = DeviceIoControl(
                hLock,
                FsctlLockVolume,
                IntPtr.Zero,
                0,
                out uint _,
                0,
                out uint _,
                IntPtr.Zero);

            if (!locked)
            {
                int err = Marshal.GetLastWin32Error();
                failureReason = $"源系统分区当前被其他进程占用（错误码 {err}），无法阻止并发写入，已停止离线备份。";
                return null;
            }

            _ = DeviceIoControl(hLock, FsctlUnlockVolume, IntPtr.Zero, 0, out uint _, 0, out uint _, IntPtr.Zero);
        }

        // 2. Hold read-only FileShare.Read (NO FileShare.Write!) guard handles on offline registry hives during WIM capture
        var heldStreams = new List<FileStream>();
        try
        {
            string root = mountedWindowsRootPath.TrimEnd('\\') + "\\";
            foreach (string rel in new[] { @"Windows\System32\config\SYSTEM", @"Windows\System32\config\SOFTWARE" })
            {
                string full = Path.Combine(root, rel);
                if (File.Exists(full))
                {
                    heldStreams.Add(new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
            }

            return new WriteGuardLease(heldStreams);
        }
        catch (Exception ex)
        {
            foreach (FileStream s in heldStreams)
            {
                s.Dispose();
            }

            failureReason = $"无法为离线系统核心文件建立防写入保护句柄：{ex.Message}";
            return null;
        }
    }

    private static string? NormalizeDeviceVolumePathNoTrailingSlash(VolumeInfo volume)
    {
        if (!string.IsNullOrWhiteSpace(volume.VolumePath))
        {
            string trimmed = volume.VolumePath.Trim().TrimEnd('\\');
            if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return @"\\.\" + trimmed[4..];
            }

            if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        if (volume.DriveLetter is char dl && char.IsAsciiLetter(dl))
        {
            return $@"\\.\{char.ToUpperInvariant(dl)}:";
        }

        return null;
    }

    private sealed class WriteGuardLease(IReadOnlyList<FileStream> streams) : IDisposable
    {
        public void Dispose()
        {
            foreach (FileStream s in streams)
            {
                try
                {
                    s.Dispose();
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out uint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
