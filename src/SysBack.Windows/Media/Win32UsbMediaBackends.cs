using System.Runtime.InteropServices;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Windows.Boot;
using SysBack.Windows.Storage;
using SysBack.Windows.Volumes;

namespace SysBack.Windows.Media;

/// <summary>
/// 生产环境 BCD 可移植性检查器：离线加载 BCD 配置单元（不解析本地化命令行文本），
/// 核实存在便携式 <c>\sources\boot.wim</c> 与 <c>\boot\boot.sdi</c> 引用，且不含构建机硬编码分区 GUID（<c>QualifiedPartitionDevice = 6</c>）。
/// </summary>
public sealed class Win32BcdPortabilityChecker : IBcdPortabilityChecker
{
    private readonly IOfflineRegistryHiveBackend _hiveBackend;

    public Win32BcdPortabilityChecker(IOfflineRegistryHiveBackend? hiveBackend = null)
    {
        _hiveBackend = hiveBackend ?? new Win32OfflineRegistryHiveBackend();
    }

    public void EnsurePayloadBcdPortable(string bcdStoreFilePath)
    {
        if (string.IsNullOrWhiteSpace(bcdStoreFilePath) || !File.Exists(bcdStoreFilePath))
        {
            throw CreateBcdError($"Payload BCD store not found: '{bcdStoreFilePath}'.");
        }

        // Fast binary sanity scan over raw BCD regf file:
        // 1. Must contain UTF-16LE '\sources\boot.wim' and '\boot\boot.sdi'
        // 2. Load via offline registry hive backend to verify {bootmgr} default loader uses RamdiskDevice (5), NOT QualifiedPartitionDevice (6)!
        byte[] rawBytes = File.ReadAllBytes(bcdStoreFilePath);
        string utf16Text = System.Text.Encoding.Unicode.GetString(rawBytes);

        if (!utf16Text.Contains(@"\sources\boot.wim", StringComparison.OrdinalIgnoreCase) ||
            !utf16Text.Contains(@"\boot\boot.sdi", StringComparison.OrdinalIgnoreCase))
        {
            throw CreateBcdError(@"Payload BCD store does not reference portable '\sources\boot.wim' and '\boot\boot.sdi'.");
        }

        using IOfflineRegistryHiveSession session = _hiveBackend.LoadHive(bcdStoreFilePath, writable: false);
        try
        {
            const string bootMgrKey = @"Objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}";
            string? defaultLoader = session.GetStringValue($@"{bootMgrKey}\Elements\23000003", "Element");
            if (string.IsNullOrWhiteSpace(defaultLoader))
            {
                throw CreateBcdError("Payload BCD {bootmgr} is missing default OS loader entry.");
            }

            string normGuid = defaultLoader.Trim().Trim('{', '}');
            byte[]? appDev = session.GetBinaryValue($@"Objects\{{{normGuid}}}\Elements\11000001", "Element");
            byte[]? osDev = session.GetBinaryValue($@"Objects\{{{normGuid}}}\Elements\21000001", "Element");

            if (appDev is null || appDev.Length < 20 || osDev is null || osDev.Length < 20)
            {
                throw CreateBcdError("Payload BCD OS loader is missing ApplicationDevice or OSDevice.");
            }

            // In BCD_DEVICE_DATA:
            // - DeviceType == 5 is RamdiskDevice (ramdisk=[boot]\sources\boot.wim)
            // - DeviceType == 0 is LocateDevice (ADK copype default ramdisk=[locate]\sources\boot.wim)
            // - DeviceType == 6 (QualifiedPartitionDevice) or 2 (PartitionDevice) binds to a specific build-machine disk/drive!
            uint appDevType = BitConverter.ToUInt32(appDev, 16);
            uint osDevType = BitConverter.ToUInt32(osDev, 16);
            if ((appDevType is not (0u or 5u)) || (osDevType is not (0u or 5u)))
            {
                throw CreateBcdError($"Payload BCD OS loader depends on fixed partition device (type={appDevType}/{osDevType}) instead of portable Ramdisk ([boot] or [locate]).");
            }

            // Inside a RamdiskDevice (5) BCD blob, verify the parent backing device is BootDevice (1) or LocateDevice (0),
            // NOT QualifiedPartitionDevice (6) / PartitionDevice (2)!
            if (appDevType == 5u && appDev.Length >= 60)
            {
                uint parentType = BitConverter.ToUInt32(appDev, 56);
                if (parentType is 2u or 6u)
                {
                    throw CreateBcdError("Payload BCD ramdisk parent device is bound to a build-machine partition instead of portable [boot].");
                }
            }
        }
        finally
        {
            session.Unload();
        }
    }

    private static SysBackException CreateBcdError(string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.BackupInvalid,
            Phase = OperationPhase.Verified,
            Detail = detail
        });
}

/// <summary>
/// 生产环境 U 盘卷按需临时挂载、文件刷盘复制与存储缓存刷新重开后端（PLAN.md §4.4）。
/// </summary>
public sealed class Win32UsbVolumeAccessBackend : IUsbVolumeAccessBackend
{
    private const string StorageWmiNamespace = @"root\Microsoft\Windows\Storage";

    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly IStorageExecutionBackend _storageBackend;

    public Win32UsbVolumeAccessBackend(
        IDeviceEnumerator? deviceEnumerator = null,
        IStorageExecutionBackend? storageBackend = null)
    {
        _deviceEnumerator = deviceEnumerator ?? new Devices.WindowsDeviceEnumerator();
        _storageBackend = storageBackend ?? new WmiWin32StorageExecutionBackend(_deviceEnumerator);
    }

    public IDisposableMountLease? TryMountVolumeForInspection(VolumeInfo volume)
    {
        try
        {
            var mgr = new TemporaryVolumeMountManager();
            string root = mgr.EnsureMounted(volume);
            if (!Directory.Exists(root))
            {
                mgr.Dispose();
                return null;
            }

            return new TempMountLease(mgr, root);
        }
        catch
        {
            return null;
        }
    }

    public async Task CopyPayloadToBootVolumeAsync(
        int usbDiskNumber,
        ByteRange bootPartitionRange,
        VerifiedMediaPayload payload,
        IProgress<double>? copyProgress = null,
        CancellationToken cancellationToken = default)
    {
        VolumeInfo bootVol = await WaitForBootVolumeAsync(usbDiskNumber, bootPartitionRange, cancellationToken).ConfigureAwait(false)
            ?? throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.PartitionsReady,
                Detail = "Formatted USB FAT32 boot volume could not be located for payload copy."
            });

        using IDisposableMountLease targetLease = OpenBootVolumeAccessRoot(bootVol);
        string targetRoot = targetLease.RootDirectoryPath;

        long totalBytes = Math.Max(1L, payload.Identity.TotalFileBytes + payload.Identity.PayloadManifestSizeBytes);
        long copiedBytes = 0L;
        byte[] buffer = new byte[1024 * 1024];

        foreach (VerifiedPayloadFileEntry entry in payload.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relNative = entry.RelativePathForwardSlash.Replace('/', Path.DirectorySeparatorChar);
            string srcPath = Path.Combine(payload.PayloadRootDirectory, relNative);
            string dstPath = Path.Combine(targetRoot, relNative);

            Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
            copiedBytes = await CopySingleFileFlushedAsync(srcPath, dstPath, buffer, copiedBytes, totalBytes, copyProgress, cancellationToken)
                .ConfigureAwait(false);
        }

        string srcManifest = Path.Combine(payload.PayloadRootDirectory, "payload.json");
        string dstManifest = Path.Combine(targetRoot, "payload.json");
        _ = await CopySingleFileFlushedAsync(srcManifest, dstManifest, buffer, copiedBytes, totalBytes, copyProgress, cancellationToken)
            .ConfigureAwait(false);

        TryFlushAndPurgeVolumeCacheBestEffort(bootVol.VolumePath);
        TryStripAllDosDriveLettersFromVolumeBestEffort(bootVol.VolumePath);
        copyProgress?.Report(1.0);
    }

    public (Win32DiskLayoutObservation DiskLayout, IDisposableMountLease ReopenedBootVolume) RefreshAndReopenBootVolume(
        int usbDiskNumber,
        ByteRange expectedBootRange)
    {
        // Refresh WMI disk cache so volume and partition properties are re-read from hardware
        try
        {
            using CimSession session = CimSession.Create(null);
            foreach (CimInstance d in session.QueryInstances(StorageWmiNamespace, "WQL", $"SELECT * FROM MSFT_Disk WHERE Number = {usbDiskNumber}"))
            {
                using (d)
                {
                    _ = session.InvokeMethod(d, "Refresh", null);
                }
            }
        }
        catch
        {
            // ignore WMI refresh warning; Win32 IOCTL layout check below is authoritative
        }

        Win32DiskLayoutObservation layout = _storageBackend.QueryWin32DiskLayout(usbDiskNumber);
        VolumeInfo bootVol = WaitForBootVolumeSync(usbDiskNumber, expectedBootRange)
            ?? throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.PartitionsReady,
                Detail = "USB FAT32 boot volume was missing after refresh and reopen."
            });

        TryStripAllDosDriveLettersFromVolumeBestEffort(bootVol.VolumePath);
        TryFlushAndPurgeVolumeCacheBestEffort(bootVol.VolumePath);
        return (layout, OpenBootVolumeAccessRoot(bootVol));
    }

    private static IDisposableMountLease OpenBootVolumeAccessRoot(VolumeInfo bootVol)
    {
        // Access hidden FAT32 SYSBACK_PE directly via \\?\Volume{GUID}\ without assigning any temporary DOS drive
        // letter so Windows Explorer never flashes a transient drive or pops up AutoPlay/format dialogs.
        if (!string.IsNullOrWhiteSpace(bootVol.VolumePath)
            && bootVol.VolumePath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            string directRoot = bootVol.VolumePath.EndsWith('\\') ? bootVol.VolumePath : bootVol.VolumePath + "\\";
            if (Directory.Exists(directRoot))
            {
                return new DirectVolumePathLease(directRoot);
            }
        }

        var mgr = new TemporaryVolumeMountManager();
        string reopenedRoot = mgr.EnsureMounted(bootVol);
        return new TempMountLease(mgr, reopenedRoot);
    }

    private static async Task<long> CopySingleFileFlushedAsync(
        string srcPath,
        string dstPath,
        byte[] buffer,
        long copiedSoFar,
        long totalBytes,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true);
        using var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);

        int read;
        while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copiedSoFar += read;
            progress?.Report(Math.Clamp((double)copiedSoFar / totalBytes, 0.0, 1.0));
        }

        dst.Flush(flushToDisk: true);
        return copiedSoFar;
    }

    private async Task<VolumeInfo?> WaitForBootVolumeAsync(
        int usbDiskNumber,
        ByteRange bootRange,
        CancellationToken cancellationToken)
    {
        for (int poll = 0; poll < 16; poll++)
        {
            DeviceSnapshot snap = _deviceEnumerator.Enumerate(cancellationToken);
            VolumeInfo? vol = FindVolumeOnDiskRange(snap, usbDiskNumber, bootRange);
            if (vol is not null
                && !string.IsNullOrWhiteSpace(vol.VolumePath)
                && string.Equals(vol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase))
            {
                return vol;
            }

            if (poll < 15)
            {
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private VolumeInfo? WaitForBootVolumeSync(int usbDiskNumber, ByteRange bootRange)
    {
        for (int poll = 0; poll < 16; poll++)
        {
            DeviceSnapshot snap = _deviceEnumerator.Enumerate();
            VolumeInfo? vol = FindVolumeOnDiskRange(snap, usbDiskNumber, bootRange);
            if (vol is not null
                && !string.IsNullOrWhiteSpace(vol.VolumePath)
                && string.Equals(vol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase))
            {
                return vol;
            }

            if (poll < 15)
            {
                Thread.Sleep(150);
            }
        }

        return null;
    }

    private static VolumeInfo? FindVolumeOnDiskRange(DeviceSnapshot snap, int diskNumber, ByteRange range) =>
        snap.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1
            && v.DiskExtents[0].DiskNumber == diskNumber
            && v.DiskExtents[0].OffsetBytes == range.StartByte
            && v.DiskExtents[0].LengthBytes == range.LengthBytes);

    internal static void TryStripAllDosDriveLettersFromVolumeBestEffort(string? volumeGuidPath)
    {
        if (string.IsNullOrWhiteSpace(volumeGuidPath))
        {
            return;
        }

        try
        {
            string withSlash = volumeGuidPath.EndsWith('\\') ? volumeGuidPath : volumeGuidPath + "\\";
            char[] buf = new char[1024];
            if (!GetVolumePathNamesForVolumeNameW(withSlash, buf, (uint)buf.Length, out uint returnLen) || returnLen == 0)
            {
                return;
            }

            int start = 0;
            int limit = (int)Math.Min(returnLen, (uint)buf.Length);
            for (int i = 0; i < limit; i++)
            {
                if (buf[i] == '\0')
                {
                    if (i > start)
                    {
                        string mp = new(buf, start, i - start);
                        if ((mp.Length == 2 || (mp.Length == 3 && mp[2] == '\\')) &&
                            char.IsAsciiLetter(mp[0]) &&
                            mp[1] == ':' &&
                            char.ToUpperInvariant(mp[0]) != 'X')
                        {
                            _ = DeleteVolumeMountPointW($"{char.ToUpperInvariant(mp[0])}:\\");
                        }
                    }

                    start = i + 1;
                    if (start < limit && buf[start] == '\0')
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
            // Best-effort drive-letter cleanup for hidden SYSBACK_PE boot partition
        }
    }

    private static void TryFlushAndPurgeVolumeCacheBestEffort(string? volumeGuidPath)
    {
        if (string.IsNullOrWhiteSpace(volumeGuidPath))
        {
            return;
        }

        try
        {
            string trimmed = volumeGuidPath.Trim().TrimEnd('\\');
            string devicePath = trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? @"\\.\" + trimmed[4..]
                : trimmed;

            using SafeFileHandle hVol = CreateFileW(
                devicePath,
                0x80000000u | 0x40000000u, // GENERIC_READ | GENERIC_WRITE
                0x00000001u | 0x00000002u, // FILE_SHARE_READ | FILE_SHARE_WRITE
                IntPtr.Zero,
                3u, // OPEN_EXISTING
                0u,
                IntPtr.Zero);

            if (hVol.IsInvalid)
            {
                return;
            }

            _ = FlushFileBuffers(hVol);

            // Transient lock + immediate unlock tells fastfat.sys to purge Cache Manager pages so read-back hits USB NAND
            byte[] dummy = new byte[16];
            if (DeviceIoControl(hVol, 0x00090018u, null, 0, dummy, 0, out _, IntPtr.Zero)) // FSCTL_LOCK_VOLUME
            {
                _ = DeviceIoControl(hVol, 0x0009001Cu, null, 0, dummy, 0, out _, IntPtr.Zero); // FSCTL_UNLOCK_VOLUME
            }
        }
        catch
        {
            // Best-effort cache purge; never fail USB creation if antivirus temporarily holds a handle
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName,
        [Out] char[] lpszVolumePathNames,
        uint cchBufferLength,
        out uint lpcchReturnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);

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
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private sealed class DirectVolumePathLease(string root) : IDisposableMountLease
    {
        public string RootDirectoryPath => root;

        public void Dispose()
        {
        }
    }

    private sealed class TempMountLease(TemporaryVolumeMountManager mgr, string root) : IDisposableMountLease
    {
        public string RootDirectoryPath => root;

        public void Dispose() => mgr.Dispose();
    }
}
