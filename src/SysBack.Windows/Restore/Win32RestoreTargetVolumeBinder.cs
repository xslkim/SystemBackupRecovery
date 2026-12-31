using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Devices;
using SysBack.Windows.Storage;
using SysBack.Windows.Volumes;

namespace SysBack.Windows.Restore;

/// <summary>
/// 生产环境恢复目标卷绑定与临时盘符挂载器（PLAN.md §5.1 第 2 项、§5.4、§5.6；TASKS.md T42）。
/// 通过 Win32 分区表与设备枚举精确匹配目标偏移/长度与 GPT GUID，按需分配空闲临时盘符并在会话结束时严格只卸载本次分配的盘符。
/// </summary>
public sealed class Win32RestoreTargetVolumeBinder : IRestoreTargetVolumeBinder
{
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly IStorageExecutionBackend _storageBackend;

    public Win32RestoreTargetVolumeBinder(
        IDeviceEnumerator? deviceEnumerator = null,
        IStorageExecutionBackend? storageBackend = null)
    {
        _deviceEnumerator = deviceEnumerator ?? new WindowsDeviceEnumerator();
        _storageBackend = storageBackend ?? new WmiWin32StorageExecutionBackend(_deviceEnumerator);
    }

    public IDisposableRestoreVolumeLease MountExistingEspReadOnlyForArchive(int diskNumber, ByteRange espRange)
    {
        DeviceSnapshot snap = _deviceEnumerator.Enumerate();
        VolumeInfo espVol = FindSingleExtentVolumeOrThrow(snap, diskNumber, espRange, "existing ESP");

        var mountMgr = new TemporaryVolumeMountManager();
        try
        {
            string root = mountMgr.EnsureMounted(espVol);
            return new TempMgrLease(mountMgr, root);
        }
        catch
        {
            mountMgr.Dispose();
            throw;
        }
    }

    public BoundRestoreVolumesSession BindAndMountFormattedTargets(
        int diskNumber,
        ByteRange espRange,
        ByteRange windowsRange,
        ByteRange? winReRange)
    {
        DeviceSnapshot snap = _deviceEnumerator.Enumerate();
        Win32DiskLayoutObservation win32 = _storageBackend.QueryWin32DiskLayout(diskNumber);

        DiskInfo? disk = snap.Disks.FirstOrDefault(d => d.DiskNumber == diskNumber);
        Guid diskGuid = win32.GptDiskGuid ?? disk?.DiskGuid ?? Guid.Empty;
        if (diskGuid == Guid.Empty)
        {
            throw CreateBindError($"Target disk {diskNumber} does not report a valid GPT DiskGuid after storage execution.");
        }

        Guid espGuid = FindPartitionGuidOrThrow(win32, espRange, "ESP");
        Guid winGuid = FindPartitionGuidOrThrow(win32, windowsRange, "Windows");
        Guid? winReGuid = winReRange.HasValue ? FindPartitionGuidOrThrow(win32, winReRange.Value, "WinRE") : null;

        bool hasPreservedRecovery = win32.Partitions.Any(p =>
            p.GptTypeGuid == LayoutConstants.GptWinReTypeGuid &&
            (!winReRange.HasValue || p.OffsetBytes != winReRange.Value.StartByte));

        VolumeInfo espVol = FindSingleExtentVolumeOrThrow(snap, diskNumber, espRange, "ESP");
        VolumeInfo winVol = FindSingleExtentVolumeOrThrow(snap, diskNumber, windowsRange, "Windows");
        VolumeInfo? winReVol = winReRange.HasValue
            ? FindSingleExtentVolumeOrThrow(snap, diskNumber, winReRange.Value, "WinRE")
            : null;

        var mainMountMgr = new TemporaryVolumeMountManager();
        TemporaryVolumeMountManager? winReMountMgr = winReVol is not null ? new TemporaryVolumeMountManager() : null;

        try
        {
            string espRoot = mainMountMgr.EnsureMounted(espVol);
            string winRoot = mainMountMgr.EnsureMounted(winVol);
            string? winReRoot = winReVol is not null && winReMountMgr is not null
                ? winReMountMgr.EnsureMounted(winReVol)
                : null;

            string espColon = $"{char.ToUpperInvariant(espRoot[0])}:";

            void ReleaseWinReEarly()
            {
                winReMountMgr?.Dispose();
                if (winReGuid is Guid rg)
                {
                    // Re-enforce 0x8000000000000001 GPT attributes after reagentc & unmounting temporary R: (§5.3, §5.4)
                    _ = _storageBackend.SetAndVerifyGptPartitionAttributes(
                        diskNumber,
                        rg,
                        unchecked((ulong)LayoutConstants.WinReGptAttributes));
                }
            }

            void DisposeAll()
            {
                try
                {
                    winReMountMgr?.Dispose();
                }
                finally
                {
                    mainMountMgr.Dispose();
                }
            }

            return new BoundRestoreVolumesSession(
                TargetDiskGuid: diskGuid,
                TargetEspPartitionGuid: espGuid,
                TargetWindowsPartitionGuid: winGuid,
                TargetWinRePartitionGuid: winReGuid,
                HasPreservedRecoveryPartitionOnDisk: hasPreservedRecovery,
                EspRootPath: espRoot,
                EspBcdbootDriveColon: espColon,
                WindowsRootPath: winRoot,
                WinReRootPath: winReRoot,
                OnReleaseWinReEarly: ReleaseWinReEarly,
                OnDisposeAll: DisposeAll);
        }
        catch
        {
            winReMountMgr?.Dispose();
            mainMountMgr.Dispose();
            throw;
        }
    }

    private static Guid FindPartitionGuidOrThrow(Win32DiskLayoutObservation win32, ByteRange range, string roleName)
    {
        Win32PartitionObservation? obs = win32.Partitions.FirstOrDefault(p =>
            p.OffsetBytes == range.StartByte && p.LengthBytes == range.LengthBytes);

        if (obs?.GptUniqueGuid is not Guid g || g == Guid.Empty)
        {
            throw CreateBindError($"Could not resolve GPT UniqueGuid for formatted {roleName} partition at offset {range.StartByte}.");
        }

        return g;
    }

    private VolumeInfo FindSingleExtentVolumeOrThrow(DeviceSnapshot initialSnap, int diskNumber, ByteRange range, string roleName)
    {
        DeviceSnapshot current = initialSnap;
        for (int poll = 0; poll < 16; poll++)
        {
            VolumeInfo? match = current.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Count == 1 &&
                v.DiskExtents[0].DiskNumber == diskNumber &&
                v.DiskExtents[0].OffsetBytes == range.StartByte &&
                v.DiskExtents[0].LengthBytes == range.LengthBytes);

            if (match is not null)
            {
                return match;
            }

            if (poll < 15)
            {
                Thread.Sleep(150);
                current = _deviceEnumerator.Enumerate();
            }
        }

        throw CreateBindError($"Could not locate volume extent for {roleName} partition on disk {diskNumber} at offset {range.StartByte}.");
    }

    private static SysBackException CreateBindError(string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.DeviceIdentityChanged,
            Phase = OperationPhase.PartitionsReady,
            Detail = detail
        });

    private sealed class TempMgrLease(TemporaryVolumeMountManager mgr, string root) : IDisposableRestoreVolumeLease
    {
        public string RootDirectoryPath => root;

        public string DriveColon => $"{char.ToUpperInvariant(root[0])}:";

        public void Dispose() => mgr.Dispose();
    }
}
