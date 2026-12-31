using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Backup;

namespace SysBack.Windows.Imaging;

public sealed record NtfsVolumeGeometry
{
    public required long VolumeSerialNumber { get; init; }

    public required long NumberSectors { get; init; }

    public required long TotalClusters { get; init; }

    public required long FreeClusters { get; init; }

    public required int BytesPerSector { get; init; }

    public required int BytesPerCluster { get; init; }

    public required long MftStartLcn { get; init; }

    public required long Mft2StartLcn { get; init; }
}

public readonly record struct NtfsClusterInterval(long StartCluster, long ClusterCount)
{
    public long EndClusterExclusive => checked(StartCluster + ClusterCount);
}

public interface INtfsReadVolumeSession : IDisposable
{
    NtfsVolumeGeometry QueryNtfsGeometry();

    /// <summary>读取整个 NTFS 卷的簇占用位图（1 = 已分配，0 = 未分配；索引 0 对应 LCN 0，bit 0 = LCN 0）。</summary>
    byte[] QueryFullClusterBitmap(long totalClusters);

    /// <summary>查询卷根系统分页/休眠文件的非驻留物理簇区间；若文件不存在、为重解析点、多硬链接或不可安全跳过则返回空。</summary>
    IReadOnlyList<NtfsClusterInterval> QuerySafePageableFileExtents(string mountedRootPath, string rootFileName);

    /// <summary>检查卷脏标记（离线一致性保护；快照卷不支持时返回 <c>false</c> 表示未置脏）。</summary>
    bool IsVolumeDirty();

    /// <summary>在完成根级分页/休眠文件区间查询后尝试获取建议性卷锁（若已有只读防写句柄占用则返回 <c>false</c>）。</summary>
    bool TryAcquireAdvisoryVolumeLock();

    /// <summary>按精确分区字节偏移读取数据；遇到物理坏道时精确定位损坏簇偏移并抛出 <see cref="SysBackException"/>。</summary>
    void ReadExactBytesAtOffset(long byteOffset, Span<byte> destination, int clusterSizeBytes);
}

public interface INtfsRawWriteVolumeSession : IDisposable
{
    void WriteExactBytesAtOffset(long byteOffset, ReadOnlySpan<byte> data);

    void FlushAndUnlock();
}

public interface INtfsBlockDeviceBackend
{
    INtfsReadVolumeSession OpenSourceVolumeRead(string volumeDevicePath);

    INtfsRawWriteVolumeSession OpenTargetVolumeLockedRawWrite(string targetVolumeDevicePath);

    void EnsureRestoredVolumeRemounted(string targetVolumeDevicePath, string targetMountedRootPath);

    void ExtendMountedNtfsVolumeToPartitionSectors(
        string targetVolumeDevicePath,
        string targetMountedRootPath,
        long totalPartitionSectors,
        int logicalSectorSize);
}

/// <summary>
/// Win32 内核级 NTFS 卷位图查询、扩展边界只读流、锁卷卸卷裸写与 <c>FSCTL_EXTEND_VOLUME</c> 在线无损扩容实现。
/// </summary>
public sealed class Win32NtfsBlockDeviceBackend : INtfsBlockDeviceBackend
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const uint FsctlDismountVolume = 0x00090020;
    private const uint FsctlGetNtfsVolumeData = 0x00090064;
    private const uint FsctlGetVolumeBitmap = 0x0009006F;
    private const uint FsctlGetRetrievalPointers = 0x00090073;
    private const uint FsctlIsVolumeDirty = 0x00090078;
    private const uint FsctlAllowExtendedDasdIo = 0x00090083;
    private const uint FsctlExtendVolume = 0x000900F0;

    private const int ErrorMoreData = 234;
    private const int ErrorCrc = 23;
    private const int ErrorSectorNotFound = 27;
    private const int ErrorIoDevice = 1117;

    public static string NormalizeRawVolumeDevicePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Volume device path cannot be empty.", nameof(rawPath));
        }

        string trimmed = rawPath.Trim().TrimEnd('\\');
        if (trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\.\" + trimmed[4..];
        }

        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $@"\\.\{char.ToUpperInvariant(trimmed[0])}:";
        }

        return trimmed;
    }

    public INtfsReadVolumeSession OpenSourceVolumeRead(string volumeDevicePath)
    {
        string normalized = NormalizeRawVolumeDevicePath(volumeDevicePath);
        SafeFileHandle handle = CreateFileW(
            normalized,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagSequentialScan,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VolumeInUse,
                NativeErrorCode = err,
                Phase = OperationPhase.Verified,
                Advice = "无法打开源系统分区设备进行整分区读取，请确认分区未被独占锁定且已解锁。",
                Detail = $"CreateFileW('{normalized}') for raw read failed with Win32 error {err}."
            });
        }

        try
        {
            // 允许读取直到物理分区的最后一个扇区（包含 TotalClusters 边界之外的 NTFS 备份引导扇区）
            _ = DeviceIoControlEmpty(handle, FsctlAllowExtendedDasdIo, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            return new Win32ReadVolumeSession(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public INtfsRawWriteVolumeSession OpenTargetVolumeLockedRawWrite(string targetVolumeDevicePath)
    {
        string normalized = NormalizeRawVolumeDevicePath(targetVolumeDevicePath);
        SafeFileHandle handle = CreateFileW(
            normalized,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VolumeInUse,
                NativeErrorCode = err,
                Phase = OperationPhase.PartitionsReady,
                Advice = "无法打开目标 Windows 分区执行整分区恢复写入。",
                Detail = $"CreateFileW('{normalized}') for raw write failed with Win32 error {err}."
            });
        }

        try
        {
            _ = FlushFileBuffers(handle);

            bool locked = false;
            int lastLockErr = 0;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                if (DeviceIoControlEmpty(handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                {
                    locked = true;
                    break;
                }

                lastLockErr = Marshal.GetLastWin32Error();
                if (attempt == 3)
                {
                    // Dismount transient shell/WMI observer on newly formatted target partition, then re-try lock
                    _ = DeviceIoControlEmpty(handle, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                }

                Thread.Sleep(120);
            }

            if (!DeviceIoControlEmpty(handle, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero) && !locked)
            {
                int dismountErr = Marshal.GetLastWin32Error();
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.VolumeInUse,
                    NativeErrorCode = lastLockErr != 0 ? lastLockErr : dismountErr,
                    Phase = OperationPhase.PartitionsReady,
                    Advice = "目标分区正被其他进程占用，无法安全锁定并卸载以执行整分区还原。",
                    Detail = $"FSCTL_LOCK_VOLUME ({lastLockErr}) and FSCTL_DISMOUNT_VOLUME ({dismountErr}) failed on '{normalized}'."
                });
            }

            if (!DeviceIoControlEmpty(handle, FsctlAllowExtendedDasdIo, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                int dasdErr = Marshal.GetLastWin32Error();
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.WimFailed,
                    NativeErrorCode = dasdErr,
                    Phase = OperationPhase.PartitionsReady,
                    Detail = $"FSCTL_ALLOW_EXTENDED_DASD_IO failed on '{normalized}' with Win32 error {dasdErr}."
                });
            }

            return new Win32RawWriteVolumeSession(handle, locked);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void EnsureRestoredVolumeRemounted(string targetVolumeDevicePath, string targetMountedRootPath)
    {
        // 触发 ntfs.sys 重新挂载刚解锁的 NTFS 文件系统（VPB_MOUNTED）并自动完成 $LogFile 恢复
        string probeDir = Path.Combine(targetMountedRootPath.TrimEnd('\\') + "\\", "Windows");
        for (int poll = 0; poll < 20; poll++)
        {
            if (Directory.Exists(probeDir))
            {
                return;
            }

            Thread.Sleep(150);
        }

        throw new SysBackException(new SysBackError
        {
            Id = SysBackErrorId.WimFailed,
            Phase = OperationPhase.PartitionsReady,
            Advice = "整分区还原写入后未能正常挂载目标 Windows 文件系统。",
            Detail = $"Restored NTFS volume '{targetVolumeDevicePath}' did not expose '{probeDir}' after unlock/remount."
        });
    }

    public void ExtendMountedNtfsVolumeToPartitionSectors(
        string targetVolumeDevicePath,
        string targetMountedRootPath,
        long totalPartitionSectors,
        int logicalSectorSize)
    {
        if (totalPartitionSectors <= 0 || logicalSectorSize is not (512 or 4096))
        {
            throw new ArgumentOutOfRangeException(nameof(totalPartitionSectors), "Invalid target sector count for FSCTL_EXTEND_VOLUME.");
        }

        EnsureRestoredVolumeRemounted(targetVolumeDevicePath, targetMountedRootPath);

        string normalized = NormalizeRawVolumeDevicePath(targetVolumeDevicePath);
        using SafeFileHandle hExtend = CreateFileW(
            normalized,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (hExtend.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.WimFailed,
                NativeErrorCode = err,
                Phase = OperationPhase.PartitionsReady,
                Detail = $"CreateFileW('{normalized}') for FSCTL_EXTEND_VOLUME failed with Win32 error {err}."
            });
        }

        // FSCTL_EXTEND_VOLUME 接收的参数单位严格为“逻辑扇区总数（LONGLONG）”而非字节数！
        long sectorsArg = totalPartitionSectors;
        if (!DeviceIoControlLongIn(
                hExtend,
                FsctlExtendVolume,
                ref sectorsArg,
                sizeof(long),
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero))
        {
            int extErr = Marshal.GetLastWin32Error();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.WimFailed,
                NativeErrorCode = extErr,
                Phase = OperationPhase.PartitionsReady,
                Advice = "已还原系统分区数据，但自动扩展新分区剩余容量失败。",
                Detail = $"FSCTL_EXTEND_VOLUME({totalPartitionSectors} sectors) failed with Win32 error {extErr}."
            });
        }

        _ = FlushFileBuffers(hExtend);
    }

    private sealed class Win32ReadVolumeSession(SafeFileHandle handle) : INtfsReadVolumeSession
    {
        private bool _holdsVolumeLock;
        private int _disposed;

        public bool TryAcquireAdvisoryVolumeLock()
        {
            if (_holdsVolumeLock)
            {
                return true;
            }

            if (DeviceIoControlEmpty(handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            {
                _holdsVolumeLock = true;
                return true;
            }

            return false;
        }

        public NtfsVolumeGeometry QueryNtfsGeometry()
        {
            if (!DeviceIoControlNtfsDataOut(
                    handle,
                    FsctlGetNtfsVolumeData,
                    IntPtr.Zero,
                    0,
                    out NtfsVolumeDataBuffer raw,
                    (uint)Marshal.SizeOf<NtfsVolumeDataBuffer>(),
                    out uint returned,
                    IntPtr.Zero) || returned < Marshal.SizeOf<NtfsVolumeDataBuffer>())
            {
                int err = Marshal.GetLastWin32Error();
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    NativeErrorCode = err,
                    Phase = OperationPhase.Verified,
                    Advice = "无法读取源系统分区的 NTFS 结构信息（极速整分区模式仅支持标准未加密 NTFS 系统分区）。",
                    Detail = $"FSCTL_GET_NTFS_VOLUME_DATA failed with Win32 error {err}."
                });
            }

            if (raw.BytesPerSector is not (512u or 4096u) ||
                raw.BytesPerCluster < raw.BytesPerSector ||
                raw.BytesPerCluster > 2u * 1024u * 1024u ||
                !BitOperations.IsPow2(raw.BytesPerCluster) ||
                raw.TotalClusters <= 0 ||
                raw.NumberSectors <= 0)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    Phase = OperationPhase.Verified,
                    Detail = $"Unsupported NTFS geometry: sector={raw.BytesPerSector}, cluster={raw.BytesPerCluster}, totalClusters={raw.TotalClusters}."
                });
            }

            return new NtfsVolumeGeometry
            {
                VolumeSerialNumber = raw.VolumeSerialNumber,
                NumberSectors = raw.NumberSectors,
                TotalClusters = raw.TotalClusters,
                FreeClusters = raw.FreeClusters,
                BytesPerSector = (int)raw.BytesPerSector,
                BytesPerCluster = (int)raw.BytesPerCluster,
                MftStartLcn = raw.MftStartLcn,
                Mft2StartLcn = raw.Mft2StartLcn
            };
        }

        public byte[] QueryFullClusterBitmap(long totalClusters)
        {
            if (totalClusters <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalClusters));
            }

            long totalBitmapBytes = (totalClusters + 7L) / 8L;
            if (totalBitmapBytes > 512L * 1024L * 1024L)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.UnsupportedFile, "源分区簇数量超出单卷位图上限。");
            }

            byte[] fullBitmap = new byte[checked((int)totalBitmapBytes)];

            // 以 4 MiB 滑动窗口分页调用 FSCTL_GET_VOLUME_BITMAP，支持数 TB 大分区且恒定仅用 4 MiB 缓冲
            const int windowBufSize = 16 + (4 * 1024 * 1024);
            byte[] ioctlBuf = new byte[windowBufSize];
            long nextLcn = 0;

            while (nextLcn < totalClusters)
            {
                if ((nextLcn & 7L) != 0)
                {
                    throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "NTFS 位图分页查询起始簇未按 8 簇字节对齐。");
                }

                long inputStartingLcn = nextLcn;
                bool ok = DeviceIoControlBytesOut(
                    handle,
                    FsctlGetVolumeBitmap,
                    ref inputStartingLcn,
                    sizeof(long),
                    ioctlBuf,
                    (uint)ioctlBuf.Length,
                    out uint bytesReturned,
                    IntPtr.Zero);

                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err != ErrorMoreData)
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.WimFailed,
                        NativeErrorCode = err,
                        Phase = OperationPhase.Verified,
                        Advice = "读取系统分区有效空间占用位图失败。",
                        Detail = $"FSCTL_GET_VOLUME_BITMAP at LCN {nextLcn} failed with Win32 error {err}."
                    });
                }

                if (bytesReturned <= 16)
                {
                    throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "FSCTL_GET_VOLUME_BITMAP 返回的缓冲区不足 16 字节头部。");
                }

                long actualStartLcn = BitConverter.ToInt64(ioctlBuf, 0);
                long remainingBits = BitConverter.ToInt64(ioctlBuf, 8);
                if (actualStartLcn != nextLcn || remainingBits <= 0)
                {
                    break;
                }

                int payloadBytesAvailable = (int)bytesReturned - 16;
                int remainingBytesNeeded = (int)Math.Min(payloadBytesAvailable, fullBitmap.Length - (int)(nextLcn / 8L));
                if (remainingBytesNeeded <= 0)
                {
                    break;
                }

                // 若未到达末尾，按整字节（8 个簇）步进，确保下一次 StartingLcn 严格 8 对齐
                bool hasMore = !ok && err == ErrorMoreData;
                int copyBytes = hasMore ? remainingBytesNeeded : Math.Min(remainingBytesNeeded, (int)((remainingBits + 7L) / 8L));
                Buffer.BlockCopy(ioctlBuf, 16, fullBitmap, (int)(nextLcn / 8L), copyBytes);
                nextLcn += copyBytes * 8L;
            }

            return fullBitmap;
        }

        public IReadOnlyList<NtfsClusterInterval> QuerySafePageableFileExtents(string mountedRootPath, string rootFileName)
        {
            if (string.IsNullOrWhiteSpace(mountedRootPath) || string.IsNullOrWhiteSpace(rootFileName))
            {
                return [];
            }

            string fullPath = Path.Combine(mountedRootPath.TrimEnd('\\') + "\\", rootFileName);
            using SafeFileHandle hFile = CreateFileW(
                fullPath,
                FileReadAttributes,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (hFile.IsInvalid)
            {
                return [];
            }

            if (!GetFileInformationByHandle(hFile, out ByHandleFileInfo info))
            {
                return [];
            }

            const uint InvalidAttrsMask =
                0x00000010u | // FILE_ATTRIBUTE_DIRECTORY
                0x00000200u | // FILE_ATTRIBUTE_SPARSE_FILE
                0x00000400u | // FILE_ATTRIBUTE_REPARSE_POINT
                0x00000800u | // FILE_ATTRIBUTE_COMPRESSED
                0x00004000u;  // FILE_ATTRIBUTE_ENCRYPTED

            if ((info.FileAttributes & InvalidAttrsMask) != 0 || info.NumberOfLinks != 1)
            {
                return [];
            }

            long fileSize = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            if (fileSize < 64 * 1024)
            {
                return [];
            }

            var intervals = new List<NtfsClusterInterval>();
            byte[] outBuf = new byte[16 + (1024 * 16)];
            long startVcn = 0;

            while (true)
            {
                long vcnArg = startVcn;
                bool ok = DeviceIoControlBytesOut(
                    hFile,
                    FsctlGetRetrievalPointers,
                    ref vcnArg,
                    sizeof(long),
                    outBuf,
                    (uint)outBuf.Length,
                    out uint returned,
                    IntPtr.Zero);

                int err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && err != ErrorMoreData)
                {
                    return [];
                }

                if (returned < 32)
                {
                    break;
                }

                uint extentCount = BitConverter.ToUInt32(outBuf, 0);
                long curVcn = BitConverter.ToInt64(outBuf, 8);
                int maxCountInBuf = ((int)returned - 16) / 16;
                int count = (int)Math.Min(extentCount, (uint)maxCountInBuf);
                if (count <= 0)
                {
                    break;
                }

                for (int i = 0; i < count; i++)
                {
                    int off = 16 + (i * 16);
                    long nextVcn = BitConverter.ToInt64(outBuf, off);
                    long lcn = BitConverter.ToInt64(outBuf, off + 8);
                    long len = nextVcn - curVcn;

                    // 严格排除稀疏空洞（lcn == -1）且绝不触碰 LCN 0（$Boot）
                    if (lcn > 0 && len > 0)
                    {
                        intervals.Add(new NtfsClusterInterval(lcn, len));
                    }

                    curVcn = nextVcn;
                }

                if (ok)
                {
                    break;
                }

                startVcn = curVcn;
            }

            return intervals;
        }

        public bool IsVolumeDirty()
        {
            if (!DeviceIoControlUintOut(
                    handle,
                    FsctlIsVolumeDirty,
                    IntPtr.Zero,
                    0,
                    out uint dirtyFlags,
                    sizeof(uint),
                    out uint returned,
                    IntPtr.Zero) || returned < sizeof(uint))
            {
                return false;
            }

            return (dirtyFlags & 0x1u) != 0;
        }

        public void ReadExactBytesAtOffset(long byteOffset, Span<byte> destination, int clusterSizeBytes)
        {
            int totalRead = 0;
            while (totalRead < destination.Length)
            {
                try
                {
                    int read = RandomAccess.Read(handle, destination[totalRead..], byteOffset + totalRead);
                    if (read <= 0)
                    {
                        throw new SysBackException(new SysBackError
                        {
                            Id = SysBackErrorId.WimFailed,
                            Phase = OperationPhase.WriteStarted,
                            Advice = "读取源系统分区数据块时提前遇到卷末尾，操作已停止。",
                            Detail = $"Unexpected EOF reading source volume at byte offset {byteOffset + totalRead}."
                        });
                    }

                    totalRead += read;
                }
                catch (IOException ioEx)
                {
                    int win32Err = ioEx.HResult & 0xFFFF;
                    long badOffset = LocateExactFailingClusterOffset(byteOffset + totalRead, destination.Length - totalRead, Math.Max(512, clusterSizeBytes));
                    bool isHardwareMediaErr = win32Err is ErrorCrc or ErrorSectorNotFound or ErrorIoDevice;
                    throw new SysBackException(
                        new SysBackError
                        {
                            Id = SysBackErrorId.WimFailed,
                            NativeErrorCode = win32Err != 0 ? win32Err : ioEx.HResult,
                            Phase = OperationPhase.WriteStarted,
                            Advice = isHardwareMediaErr
                                ? "检测到源系统硬盘存在物理坏道或介质读取错误，为防止生成损坏的备份已立即中止。请先备份重要个人文档并检查硬盘健康状态。"
                                : "读取源系统分区数据块时发生磁盘 I/O 错误，备份已停止。",
                            Detail = $"Raw volume read failed near byte offset {badOffset} (Win32={win32Err}): {ioEx.Message}"
                        },
                        ioEx);
                }
            }
        }

        private long LocateExactFailingClusterOffset(long startOffset, int length, int stepBytes)
        {
            byte[] probe = new byte[stepBytes];
            for (long pos = startOffset; pos < startOffset + length; pos += stepBytes)
            {
                try
                {
                    int toProbe = (int)Math.Min(stepBytes, (startOffset + length) - pos);
                    _ = RandomAccess.Read(handle, probe.AsSpan(0, toProbe), pos);
                }
                catch
                {
                    return pos;
                }
            }

            return startOffset;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_holdsVolumeLock && !handle.IsClosed && !handle.IsInvalid)
            {
                _ = DeviceIoControlEmpty(handle, FsctlUnlockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }

            handle.Dispose();
        }
    }

    private sealed class Win32RawWriteVolumeSession(SafeFileHandle handle, bool holdsVolumeLock) : INtfsRawWriteVolumeSession
    {
        private bool _unlocked;
        private int _disposed;

        public void WriteExactBytesAtOffset(long byteOffset, ReadOnlySpan<byte> data)
        {
            try
            {
                RandomAccess.Write(handle, data, byteOffset);
            }
            catch (Exception ex)
            {
                int win32Err = ex.HResult & 0xFFFF;
                throw new SysBackException(
                    new SysBackError
                    {
                        Id = SysBackErrorId.WimFailed,
                        NativeErrorCode = win32Err != 0 ? win32Err : ex.HResult,
                        Phase = OperationPhase.PartitionsReady,
                        Advice = "向目标系统分区写入还原数据块失败，请检查目标硬盘连接状态或坏道情况。",
                        Detail = $"Raw volume write failed at offset {byteOffset} (len={data.Length}): {ex.Message}"
                    },
                    ex);
            }
        }

        public void FlushAndUnlock()
        {
            if (_unlocked)
            {
                return;
            }

            _ = FlushFileBuffers(handle);
            if (holdsVolumeLock)
            {
                _ = DeviceIoControlEmpty(handle, FsctlUnlockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }

            _unlocked = true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                FlushAndUnlock();
            }
            catch
            {
                // Best-effort unlock on error path
            }

            handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NtfsVolumeDataBuffer
    {
        public long VolumeSerialNumber;
        public long NumberSectors;
        public long TotalClusters;
        public long FreeClusters;
        public long TotalReserved;
        public uint BytesPerSector;
        public uint BytesPerCluster;
        public uint BytesPerFileRecordSegment;
        public uint ClustersPerFileRecordSegment;
        public long MftValidDataLength;
        public long MftStartLcn;
        public long Mft2StartLcn;
        public long MftZoneStart;
        public long MftZoneEnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInfo
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInfo lpFileInformation);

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

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlLongIn(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref long lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlUintOut(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out uint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlNtfsDataOut(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        out NtfsVolumeDataBuffer lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlBytesOut(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref long lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
