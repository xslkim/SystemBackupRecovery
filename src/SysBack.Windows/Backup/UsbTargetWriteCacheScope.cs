using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;

namespace SysBack.Windows.Backup;

/// <summary>
/// 针对外置 USB / UASP 热插拔移动硬盘备份目标的会话级写缓存加速与退出强刷守卫。
/// <para>
/// Windows / WinPE 默认对外置热插拔存储启用“快速删除”策略（<c>DeviceHotplug = TRUE</c>、<c>WriteCacheEnabled = FALSE</c>），
/// 导致 <c>ntfs.sys</c> / <c>exfat.sys</c> 与 <c>disk.sys</c> 对 <c>wimgapi.dll</c> 的每一次 32 KB 分块写入与偏移表回写均强制走同步直写（机械移动硬盘吞吐跌至 3–5 MB/s）。
/// </para>
/// <para>
/// 本守卫严格排除源系统盘，仅在备份目标盘为独立可写外置/热插拔物理盘时，临时在会话期间启用写缓存合并（等同设备管理器“更好的性能”策略），
/// 在哈希核验前及 <see cref="Dispose"/> 退出时强制执行文件与卷级 <c>FlushFileBuffers</c>（触发底层 <c>SCSI SYNCHRONIZE CACHE</c> 物理落盘），
/// 并无条件恢复该外置盘原本的热插拔与缓存策略。
/// </para>
/// </summary>
internal sealed class UsbTargetWriteCacheScope : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint IoctlStorageGetHotplugInfo = 0x002D0C14;
    private const uint IoctlStorageSetHotplugInfo = 0x002DCC18;
    private const uint IoctlDiskGetCacheInformation = 0x000740D4;
    private const uint IoctlDiskSetCacheInformation = 0x0007C0D8;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    private readonly int? _usbDiskNumber;
    private readonly VolumeInfo _targetVolume;
    private readonly StorageHotplugInfo? _originalHotplug;
    private readonly DiskCacheInformation? _originalCache;
    private int _disposed;

    private UsbTargetWriteCacheScope(
        int? usbDiskNumber,
        VolumeInfo targetVolume,
        StorageHotplugInfo? originalHotplug,
        DiskCacheInformation? originalCache)
    {
        _usbDiskNumber = usbDiskNumber;
        _targetVolume = targetVolume;
        _originalHotplug = originalHotplug;
        _originalCache = originalCache;
    }

    public static UsbTargetWriteCacheScope TryEnableForTargetVolume(
        DeviceSnapshot snapshot,
        int sourceDiskNumber,
        VolumeInfo targetVolume)
    {
        if (targetVolume.IsReadOnly || targetVolume.DiskExtents.Count != 1)
        {
            return new UsbTargetWriteCacheScope(null, targetVolume, null, null);
        }

        int diskNum = targetVolume.DiskExtents[0].DiskNumber;
        if (diskNum == sourceDiskNumber)
        {
            return new UsbTargetWriteCacheScope(null, targetVolume, null, null);
        }

        DiskInfo? hostDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == diskNum);
        if (hostDisk is null || hostDisk.IsReadOnly)
        {
            return new UsbTargetWriteCacheScope(null, targetVolume, null, null);
        }

        bool isKnownExternal = BackupSharedPipeline.IsExternalOrUsbBackedDisk(hostDisk);
        StorageHotplugInfo? savedHotplug = null;
        DiskCacheInformation? savedCache = null;

        try
        {
            using SafeFileHandle diskHandle = CreateFileW(
                $@"\\.\PhysicalDrive{diskNum}",
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (diskHandle.IsInvalid)
            {
                return new UsbTargetWriteCacheScope(null, targetVolume, null, null);
            }

            bool hasHotplugInfo = TryGetHotplugInfo(diskHandle, out StorageHotplugInfo curHotplug);
            if (!isKnownExternal && (!hasHotplugInfo || curHotplug.DeviceHotplug == 0))
            {
                return new UsbTargetWriteCacheScope(null, targetVolume, null, null);
            }

            if (hasHotplugInfo && curHotplug.DeviceHotplug != 0)
            {
                StorageHotplugInfo boostedHotplug = curHotplug;
                boostedHotplug.Size = (uint)Marshal.SizeOf<StorageHotplugInfo>();
                boostedHotplug.DeviceHotplug = 0;
                if (TrySetHotplugInfo(diskHandle, ref boostedHotplug))
                {
                    savedHotplug = curHotplug;
                }
            }

            if (TryGetDiskCacheInfo(diskHandle, out DiskCacheInformation curCache) && curCache.WriteCacheEnabled == 0)
            {
                DiskCacheInformation boostedCache = curCache;
                boostedCache.ParametersSavable = 0;
                boostedCache.ReadCacheEnabled = 1;
                boostedCache.WriteCacheEnabled = 1;
                if (TrySetDiskCacheInfo(diskHandle, ref boostedCache))
                {
                    savedCache = curCache;
                }
            }

            if (savedHotplug.HasValue || savedCache.HasValue)
            {
                _ = DeviceIoControlEmpty(diskHandle, IoctlDiskUpdateProperties, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
        }
        catch
        {
            // Non-fatal best-effort optimization (e.g. virtual/simulated disks or USB bridges that reject cache IOCTLs)
        }

        return new UsbTargetWriteCacheScope(
            savedHotplug.HasValue || savedCache.HasValue ? diskNum : null,
            targetVolume,
            savedHotplug,
            savedCache);
    }

    public void FlushTargetToPhysicalMediaBestEffort(string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                using SafeFileHandle fh = CreateFileW(
                    filePath,
                    GenericWrite,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    0,
                    IntPtr.Zero);
                if (!fh.IsInvalid)
                {
                    _ = FlushFileBuffers(fh);
                }
            }
            catch
            {
                // Best-effort file flush
            }
        }

        string? volDevice = ResolveVolumeDevicePath(_targetVolume);
        if (!string.IsNullOrWhiteSpace(volDevice))
        {
            try
            {
                using SafeFileHandle vh = CreateFileW(
                    volDevice,
                    GenericWrite,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    0,
                    IntPtr.Zero);
                if (!vh.IsInvalid)
                {
                    _ = FlushFileBuffers(vh);
                }
            }
            catch
            {
                // Best-effort volume flush
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FlushTargetToPhysicalMediaBestEffort(filePath: null);

        if (_usbDiskNumber is not int diskNum)
        {
            return;
        }

        try
        {
            using SafeFileHandle diskHandle = CreateFileW(
                $@"\\.\PhysicalDrive{diskNum}",
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (diskHandle.IsInvalid)
            {
                return;
            }

            if (_originalCache is DiskCacheInformation origCache)
            {
                origCache.ParametersSavable = 0;
                _ = TrySetDiskCacheInfo(diskHandle, ref origCache);
            }

            if (_originalHotplug is StorageHotplugInfo origHotplug)
            {
                origHotplug.Size = (uint)Marshal.SizeOf<StorageHotplugInfo>();
                _ = TrySetHotplugInfo(diskHandle, ref origHotplug);
            }

            _ = DeviceIoControlEmpty(diskHandle, IoctlDiskUpdateProperties, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch
        {
            // Device may have been disconnected on error path
        }
    }

    private static string? ResolveVolumeDevicePath(VolumeInfo vol)
    {
        if (vol.VolumeGuid is Guid g)
        {
            return $@"\\.\Volume{{{g:D}}}";
        }

        if (!string.IsNullOrWhiteSpace(vol.VolumePath))
        {
            string trimmed = vol.VolumePath.TrimEnd('\\');
            if (trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\.\" + trimmed[4..];
            }
        }

        if (vol.DriveLetter is char dl && char.IsAsciiLetter(dl))
        {
            return $@"\\.\{char.ToUpperInvariant(dl)}:";
        }

        return null;
    }

    private static bool TryGetHotplugInfo(SafeFileHandle hDisk, out StorageHotplugInfo info)
    {
        info = default;
        return DeviceIoControlHotplugOut(
            hDisk,
            IoctlStorageGetHotplugInfo,
            IntPtr.Zero,
            0,
            out info,
            (uint)Marshal.SizeOf<StorageHotplugInfo>(),
            out _,
            IntPtr.Zero);
    }

    private static bool TrySetHotplugInfo(SafeFileHandle hDisk, ref StorageHotplugInfo info) =>
        DeviceIoControlHotplugIn(
            hDisk,
            IoctlStorageSetHotplugInfo,
            ref info,
            (uint)Marshal.SizeOf<StorageHotplugInfo>(),
            IntPtr.Zero,
            0,
            out _,
            IntPtr.Zero);

    private static bool TryGetDiskCacheInfo(SafeFileHandle hDisk, out DiskCacheInformation info)
    {
        info = default;
        return DeviceIoControlCacheOut(
            hDisk,
            IoctlDiskGetCacheInformation,
            IntPtr.Zero,
            0,
            out info,
            (uint)Marshal.SizeOf<DiskCacheInformation>(),
            out _,
            IntPtr.Zero);
    }

    private static bool TrySetDiskCacheInfo(SafeFileHandle hDisk, ref DiskCacheInformation info) =>
        DeviceIoControlCacheIn(
            hDisk,
            IoctlDiskSetCacheInformation,
            ref info,
            (uint)Marshal.SizeOf<DiskCacheInformation>(),
            IntPtr.Zero,
            0,
            out _,
            IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageHotplugInfo
    {
        public uint Size;
        public byte MediaRemovable;
        public byte MediaHotplug;
        public byte DeviceHotplug;
        public byte WriteCacheEnableOverride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskCacheInformation
    {
        public byte ParametersSavable;
        public byte ReadCacheEnabled;
        public byte WriteCacheEnabled;
        public int ReadRetentionPriority;
        public int WriteRetentionPriority;
        public ushort DisablePrefetchTransferLength;
        public byte PrefetchScalar;
        // Preserves all 8 bytes (offsets 16..23) of the ntdddisk.h ScalarPrefetch / BlockPrefetch union
        public ulong PrefetchUnionRaw;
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
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlHotplugOut(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out StorageHotplugInfo lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlHotplugIn(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref StorageHotplugInfo lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlCacheOut(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out DiskCacheInformation lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlCacheIn(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref DiskCacheInformation lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlEmpty(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
