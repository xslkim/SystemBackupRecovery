using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Backups;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;

namespace SysBack.Windows.Backup;

public sealed record WimStagingAllocation(
    string CaptureWimPath,
    string FinalPartialWimPath,
    string WimTempDirectory,
    string? ExternalWorkspaceDirectory,
    string? ExternalSessionMarkerPath,
    bool IsStagedOnFastLocalVolume);

/// <summary>
/// 不依赖任何 VSS 组件的备份共用步骤（供 T23 在线备份与 T43 WinPE 离线备份共同复用）。
/// 包含源与目标卷核验、挂载点别名防冲突、空间预算、EFS 预扫、唯一 .partial 暂存、
/// SHA-256 计算、清单写入回读、原子改名发布及仅限本会话的安全清理。
/// </summary>
public sealed class BackupSharedPipeline
{
    public static readonly Guid EspPartitionTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid MsrPartitionTypeGuid = Guid.Parse("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    public static readonly Guid WinRePartitionTypeGuid = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    private const long MinimumReserveBytes = 512L * 1024 * 1024;
    private const int HashBufferBytes = 16 * 1024 * 1024;

    private readonly WindowsFileIdentityResolver _fileIdentityResolver;
    private readonly BackupRepository _backupRepository;

    public BackupSharedPipeline(
        WindowsFileIdentityResolver fileIdentityResolver,
        BackupRepository backupRepository)
    {
        ArgumentNullException.ThrowIfNull(fileIdentityResolver);
        ArgumentNullException.ThrowIfNull(backupRepository);
        _fileIdentityResolver = fileIdentityResolver;
        _backupRepository = backupRepository;
    }

    public BackupPreflightReport EvaluatePreflight(
        DeviceSnapshot snapshot,
        VolumeInfo sourceWindowsVolume,
        string targetRootDirectory,
        bool includeEspImage,
        bool includeSeparateWinReImage,
        SourceOsMetadata osMeta)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(sourceWindowsVolume);
        ArgumentNullException.ThrowIfNull(osMeta);

        if (string.IsNullOrWhiteSpace(targetRootDirectory))
        {
            throw new ArgumentException("TargetRootDirectory must not be empty.", nameof(targetRootDirectory));
        }

        // Validate source Windows volume & physical disk
        if (!string.Equals(sourceWindowsVolume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw CreateError(SysBackErrorId.UnsupportedFile, "源 Windows 分区必须为 NTFS 文件系统。");
        }

        if (sourceWindowsVolume.IsOffline || sourceWindowsVolume.BitLockerState == BitLockerState.Locked)
        {
            throw CreateError(SysBackErrorId.VolumeInUse, "源 Windows 分区处于脱机或 BitLocker 锁定状态，请先解锁。");
        }

        if (sourceWindowsVolume.DiskExtents.Count != 1)
        {
            throw CreateError(SysBackErrorId.UnsupportedFile, "不支持跨盘卷或映射不明的系统分区。");
        }

        VolumeDiskExtent winExtent = sourceWindowsVolume.DiskExtents[0];
        DiskInfo sourceDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == winExtent.DiskNumber)
            ?? throw CreateError(SysBackErrorId.DeviceIdentityChanged, "无法定位源 Windows 分区所在的物理硬盘。");

        if (sourceDisk.PartitionStyle != PartitionStyle.Gpt ||
            sourceDisk.IsDynamic ||
            sourceDisk.IsStorageSpaces ||
            sourceDisk.BusType == StorageBusType.FileBackedVirtual)
        {
            throw CreateError(
                SysBackErrorId.VersionUnsupported,
                "SysBack v1 仅支持基本 GPT 物理磁盘上的 UEFI + x64 Windows 系统，不支持动态磁盘、存储空间或挂载的文件型虚拟盘。");
        }

        PartitionInfo sourceWinPart = MatchPartition(sourceDisk, winExtent)
            ?? throw CreateError(SysBackErrorId.DeviceIdentityChanged, "无法匹配源 Windows 分区的 GPT 条目。");

        PartitionInfo? espPart = sourceDisk.Partitions.FirstOrDefault(p => p.TypeGuid == EspPartitionTypeGuid);
        VolumeInfo? espVol = espPart is not null ? MatchVolumeForPartition(snapshot, sourceDisk.DiskNumber, espPart) : null;

        PartitionInfo? winRePart = SelectAssociatedWinRePartition(sourceDisk, sourceWinPart);
        VolumeInfo? winReVol = winRePart is not null ? MatchVolumeForPartition(snapshot, sourceDisk.DiskNumber, winRePart) : null;

        // Resolve target directory handle on nearest existing ancestor BEFORE creating directories!
        string fullTargetRoot = Path.GetFullPath(targetRootDirectory);
        string existingAncestor = FindNearestExistingAncestorDirectory(fullTargetRoot);

        using LockedFileIdentity targetHandleInfo = _fileIdentityResolver.OpenReadAndResolve(
            existingAncestor,
            disallowReparsePoint: true,
            rejectSpannedOrUnmappedVolume: true);

        VolumeInfo targetVolume = MatchVolumeByHandleIdentity(snapshot, targetHandleInfo.Identity)
            ?? throw CreateError(SysBackErrorId.UnsupportedFile, "无法定位备份目标目录所在的本地卷。");

        if (targetVolume.IsReadOnly || targetVolume.IsOffline || targetVolume.BitLockerState == BitLockerState.Locked)
        {
            throw CreateError(SysBackErrorId.VolumeInUse, "备份目标卷处于只读、脱机或 BitLocker 锁定状态。");
        }

        if (!string.Equals(targetVolume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetVolume.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase))
        {
            throw CreateError(
                SysBackErrorId.UnsupportedFile,
                $"备份目标卷文件系统为 {targetVolume.FileSystem ?? "未知"}；为支持大于 4 GiB 的系统映像，仅支持 NTFS 或 exFAT。");
        }

        // Prevent backing up into source Windows volume, selected ESP volume, or selected WinRE volume (including mount-point aliases!)
        if (IsSameOrOverlappingVolume(targetVolume, targetHandleInfo.Identity, sourceWindowsVolume) ||
            (includeEspImage && espVol is not null && IsSameOrOverlappingVolume(targetVolume, targetHandleInfo.Identity, espVol)) ||
            (includeSeparateWinReImage && winReVol is not null && IsSameOrOverlappingVolume(targetVolume, targetHandleInfo.Identity, winReVol)))
        {
            throw CreateError(
                SysBackErrorId.SourceConflict,
                "备份保存位置不能位于待备份的系统卷或其挂载点别名中，请选择其他分区或外置移动硬盘。");
        }

        bool isSamePhysicalDisk = targetVolume.DiskExtents.Any(e => e.DiskNumber == sourceDisk.DiskNumber);

        // Space budget calculation
        long winUsed = CalculateVolumeUsedBytes(sourceWindowsVolume);
        long espUsed = (includeEspImage && espVol is not null) ? CalculateVolumeUsedBytes(espVol) : 0;
        long winReUsed = (includeSeparateWinReImage && winReVol is not null) ? CalculateVolumeUsedBytes(winReVol) : 0;

        long totalUsed = checked(winUsed + espUsed + winReUsed);
        long reserve = Math.Max(MinimumReserveBytes, totalUsed / 20);
        long totalRequired = checked(totalUsed + reserve);
        long targetFree = targetVolume.FreeBytes ?? 0;

        var spaceEstimate = new BackupSpaceEstimate
        {
            SelectedSourceUsedBytes = totalUsed,
            TemporaryAndSafetyReserveBytes = reserve,
            TotalRequiredBytes = totalRequired,
            TargetAvailableFreeBytes = targetFree
        };

        SourceEncryptionState encState = sourceWindowsVolume.BitLockerState == BitLockerState.Unlocked
            ? SourceEncryptionState.UnlockedCaptured
            : SourceEncryptionState.NotEncrypted;

        bool separateOnly = osMeta.SeparatePartitionWinReWimSizeBytes is > 0 &&
            (osMeta.InWindowsWinReWimSizeBytes is null or <= 0);

        return new BackupPreflightReport
        {
            SourceDisk = sourceDisk,
            SourceWindowsPartition = sourceWinPart,
            SourceWindowsVolume = sourceWindowsVolume,
            SourceEspPartition = espPart,
            SourceEspVolume = espVol,
            SourceWinRePartition = winRePart,
            SourceWinReVolume = winReVol,
            TargetVolume = targetVolume,
            SpaceEstimate = spaceEstimate,
            IsSamePhysicalDiskAsSource = isSamePhysicalDisk,
            SourceEncryption = encState,
            SeparateWinReOnlyExistsOnDedicatedPartition = separateOnly
        };
    }

    public static void VerifyNoEfsFilesOrThrow(
        IEfsScanner efsScanner,
        string sourceRootPath,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> efsFiles = efsScanner.ScanForEncryptedFiles(sourceRootPath, cancellationToken);
        if (efsFiles.Count == 0)
        {
            return;
        }

        string sampleList = string.Join("; ", efsFiles.Take(5));
        throw new SysBackException(new SysBackError
        {
            Id = SysBackErrorId.UnsupportedFile,
            Phase = OperationPhase.Verified,
            Advice = "源系统分区中存在使用 Windows 文件加密（EFS）的个人加密文件。请先在文件属性中取消加密，或将这些文件另行保存后移出系统分区，再重新运行备份。",
            Detail = $"Detected {efsFiles.Count} EFS-encrypted file(s) before snapshot: {sampleList}"
        });
    }

    public static (string FinalBackupDirectory, string PartialDirectory, string BackupStem, string SessionMarkerPath)
        AllocateExclusivePartialDirectory(
            string targetRootDirectory,
            string? customPrefix,
            DateTimeOffset nowUtc,
            Guid operationId)
    {
        string fullRoot = Path.GetFullPath(targetRootDirectory);
        Directory.CreateDirectory(fullRoot);

        string sanitizedPrefix = SanitizeBackupNamePrefix(customPrefix);
        string timestamp = nowUtc.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        for (int attempt = 0; attempt < 32; attempt++)
        {
            string shortSuffix = Guid.NewGuid().ToString("N")[..6];
            string stem = $"{sanitizedPrefix}_{timestamp}_{shortSuffix}";
            string finalDir = Path.Combine(fullRoot, stem);
            string partialDir = finalDir + ".partial";

            if (Directory.Exists(finalDir) || Directory.Exists(partialDir) || File.Exists(finalDir) || File.Exists(partialDir))
            {
                continue;
            }

            Directory.CreateDirectory(partialDir);
            string markerPath = Path.Combine(partialDir, $".sysback-session-{operationId:N}");
            File.WriteAllText(markerPath, operationId.ToString("D"), Encoding.ASCII);
            return (finalDir, partialDir, stem, markerPath);
        }

        throw CreateError(SysBackErrorId.WimFailed, "无法在目标目录下分配唯一的备份工作目录。");
    }

    /// <summary>
    /// 当备份目标位于外置 USB 移动硬盘时，优先从本机高速内置 NVMe/SATA 数据分区（排除源 Windows/ESP/WinRE、目标盘、WinPE X: 与隐藏启动区）
    /// 分配独立暂存目录用于 <c>WIMSetTemporaryPath</c>，彻底消除机械移动硬盘同时写入暂存块与主 WIM 文件导致的磁头来回寻道抖动。
    /// 若本机无其他可写内置数据分区，则安全回退到 <c>.partial\.wimtemp</c>。
    /// </summary>
    public static bool IsExternalOrUsbBackedDisk(DiskInfo? disk) =>
        disk is not null &&
        (disk.BusType is StorageBusType.Usb or StorageBusType.Sd or StorageBusType.Mmc or StorageBusType.Ieee1394 ||
         disk.DeviceInstanceId?.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) == true ||
         disk.DeviceInstanceId?.StartsWith(@"USBSTOR\", StringComparison.OrdinalIgnoreCase) == true);

    public static (string WimTempDirectory, string? ExternalSessionMarkerPath) AllocateOptimalWimTempDirectory(
        DeviceSnapshot snapshot,
        BackupPreflightReport preflight,
        string partialDirectory,
        Guid operationId)
    {
        string fallbackDir = Path.Combine(partialDirectory, ".wimtemp");
        bool targetIsUsb = preflight.TargetVolume.DiskExtents.Any(ext =>
            IsExternalOrUsbBackedDisk(snapshot.Disks.FirstOrDefault(d => d.DiskNumber == ext.DiskNumber)));

        if (targetIsUsb)
        {
            long minScratchBytes = Math.Max(
                4L * 1024 * 1024 * 1024,
                Math.Min(16L * 1024 * 1024 * 1024, preflight.SpaceEstimate.TemporaryAndSafetyReserveBytes));

            var fastLocalCandidates = snapshot.Volumes
                .Where(v =>
                    !v.IsReadOnly &&
                    !v.IsOffline &&
                    v.BitLockerState != BitLockerState.Locked &&
                    v.DriveLetter is not ('X' or 'x') &&
                    !string.Equals(v.Label, "SYSBACK_PE", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(v.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(v.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase)) &&
                    (v.FreeBytes ?? 0) >= minScratchBytes &&
                    v.DiskExtents.Count == 1 &&
                    !VolumesOverlap(v, preflight.SourceWindowsVolume) &&
                    (preflight.SourceEspVolume is null || !VolumesOverlap(v, preflight.SourceEspVolume)) &&
                    (preflight.SourceWinReVolume is null || !VolumesOverlap(v, preflight.SourceWinReVolume)) &&
                    !VolumesOverlap(v, preflight.TargetVolume))
                .Select(v =>
                {
                    DiskInfo? hostDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == v.DiskExtents[0].DiskNumber);
                    return (Volume: v, Disk: hostDisk);
                })
                .Where(x => x.Disk is not null &&
                            !x.Disk.IsReadOnly &&
                            !x.Disk.IsOffline &&
                            !IsExternalOrUsbBackedDisk(x.Disk) &&
                            x.Disk.BusType is StorageBusType.Nvme or StorageBusType.Sata or StorageBusType.Sas or StorageBusType.Scsi or StorageBusType.Raid)
                .OrderBy(x => x.Disk!.BusType == StorageBusType.Nvme ? 0 : 1)
                .ThenByDescending(x => x.Volume.FreeBytes ?? 0);

            foreach (var candidate in fastLocalCandidates)
            {
                string? mountRoot = TryGetAccessibleDosRoot(candidate.Volume);
                if (string.IsNullOrWhiteSpace(mountRoot))
                {
                    continue;
                }

                try
                {
                    string baseTempRoot = Path.Combine(mountRoot, "SysBackTemp");
                    string sessionTempDir = Path.Combine(baseTempRoot, $".wimtemp_{operationId:N}");
                    Directory.CreateDirectory(sessionTempDir);
                    string marker = Path.Combine(sessionTempDir, $".sysback-session-{operationId:N}");
                    File.WriteAllText(marker, operationId.ToString("D"), Encoding.ASCII);
                    return (sessionTempDir, marker);
                }
                catch
                {
                    // Fall through to next candidate or fallback inside .partial
                }
            }
        }

        Directory.CreateDirectory(fallbackDir);
        return (fallbackDir, null);
    }

    /// <summary>
    /// 为备份捕获分配最优的 WIM 写入与暂存策略：
    /// 1. 若目标位于外置 USB 移动硬盘，且本机存在空间充裕的非源内置 NVMe/SATA 数据分区，则将整个 <c>.wim</c> 捕获与追加过程
    ///    暂存在高速内置 SSD 上完成（消除数十万次 32 KB 分块写入与偏移表回写跨越 USB 总线的延迟），随后以 16 MB 纯顺序流拷贝至目标盘并同步计算 SHA-256；
    /// 2. 若内置分区仅够放暂存块，则仅分流 <c>.wimtemp</c>；
    /// 3. 若本机只有单一系统分区 + 外置移动硬盘，则安全回退到 <c>.partial</c> 内，并配合 <see cref="UsbTargetWriteCacheScope"/> 合并写缓存。
    /// </summary>
    public static WimStagingAllocation AllocateOptimalWimStagingPlan(
        DeviceSnapshot snapshot,
        BackupPreflightReport preflight,
        string partialDirectory,
        string backupStem,
        Guid operationId,
        string archiveExtension = ".wim",
        bool allowLiveSystemTempForVssScratch = false)
    {
        string normalizedExt = archiveExtension.StartsWith('.') ? archiveExtension : "." + archiveExtension;
        string finalPartialWimPath = Path.Combine(partialDirectory, backupStem + normalizedExt);
        string fallbackTempDir = Path.Combine(partialDirectory, ".wimtemp");

        bool targetIsUsb = preflight.TargetVolume.DiskExtents.Any(ext =>
            IsExternalOrUsbBackedDisk(snapshot.Disks.FirstOrDefault(d => d.DiskNumber == ext.DiskNumber)));

        if (targetIsUsb)
        {
            long fullStageRequiredBytes = checked(
                preflight.SpaceEstimate.SelectedSourceUsedBytes +
                Math.Max(2L * 1024 * 1024 * 1024, preflight.SpaceEstimate.TemporaryAndSafetyReserveBytes));

            long minScratchOnlyBytes = Math.Max(
                4L * 1024 * 1024 * 1024,
                Math.Min(16L * 1024 * 1024 * 1024, preflight.SpaceEstimate.TemporaryAndSafetyReserveBytes));

            var fastLocalCandidates = snapshot.Volumes
                .Where(v =>
                    !v.IsReadOnly &&
                    !v.IsOffline &&
                    v.BitLockerState != BitLockerState.Locked &&
                    v.DriveLetter is not ('X' or 'x') &&
                    !string.Equals(v.Label, "SYSBACK_PE", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(v.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(v.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase)) &&
                    (v.FreeBytes ?? 0) >= minScratchOnlyBytes &&
                    v.DiskExtents.Count == 1 &&
                    !VolumesOverlap(v, preflight.SourceWindowsVolume) &&
                    (preflight.SourceEspVolume is null || !VolumesOverlap(v, preflight.SourceEspVolume)) &&
                    (preflight.SourceWinReVolume is null || !VolumesOverlap(v, preflight.SourceWinReVolume)) &&
                    !VolumesOverlap(v, preflight.TargetVolume))
                .Select(v =>
                {
                    DiskInfo? hostDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == v.DiskExtents[0].DiskNumber);
                    return (Volume: v, Disk: hostDisk);
                })
                .Where(x => x.Disk is not null &&
                            !x.Disk.IsReadOnly &&
                            !x.Disk.IsOffline &&
                            !IsExternalOrUsbBackedDisk(x.Disk) &&
                            x.Disk.BusType is StorageBusType.Nvme or StorageBusType.Sata or StorageBusType.Sas or StorageBusType.Scsi or StorageBusType.Raid)
                .OrderBy(x => x.Disk!.BusType == StorageBusType.Nvme ? 0 : 1)
                .ThenByDescending(x => x.Volume.FreeBytes ?? 0);

            foreach (var candidate in fastLocalCandidates)
            {
                string? mountRoot = TryGetAccessibleDosRoot(candidate.Volume);
                if (string.IsNullOrWhiteSpace(mountRoot))
                {
                    continue;
                }

                bool canFullStage = (candidate.Volume.FreeBytes ?? 0) >= fullStageRequiredBytes;
                try
                {
                    string baseTempRoot = Path.Combine(mountRoot, "SysBackTemp");
                    string sessionDir = Path.Combine(baseTempRoot, canFullStage ? $".wimstage_{operationId:N}" : $".wimtemp_{operationId:N}");
                    string tempSubDir = canFullStage ? Path.Combine(sessionDir, ".wimtemp") : sessionDir;
                    Directory.CreateDirectory(tempSubDir);

                    string marker = Path.Combine(sessionDir, $".sysback-session-{operationId:N}");
                    File.WriteAllText(marker, operationId.ToString("D"), Encoding.ASCII);

                    string captureWim = canFullStage
                        ? Path.Combine(sessionDir, backupStem + normalizedExt)
                        : finalPartialWimPath;

                    return new WimStagingAllocation(
                        CaptureWimPath: captureWim,
                        FinalPartialWimPath: finalPartialWimPath,
                        WimTempDirectory: tempSubDir,
                        ExternalWorkspaceDirectory: sessionDir,
                        ExternalSessionMarkerPath: marker,
                        IsStagedOnFastLocalVolume: canFullStage);
                }
                catch
                {
                    // Fall through to next candidate
                }
            }

            // 单分区电脑（只有 C 盘、无 D 盘）向移动机械硬盘备份 .wim 时：
            // 绝不能把 wimgapi 多线程并发读写的 .wimtemp 与主 .wim 混在同一块移动机械硬盘上（8~16 个并发临时文件流会导致磁头/叠瓦盘退化到 1~2 MB/s）！
            // 1) WinPE 离线环境下：优先使用 X:\Windows\Temp（512 MiB DDR 内存盘，20 GB/s 零寻道）；
            // 2) Windows 在线热备下：因读取源为冻结的只读 VSS 卷影快照，将小体积 .wimtemp 放在本机高速 SSD 的 %TEMP% 中（不整包暂存以免放大 VSS 写时复制区）。
            WimStagingAllocation? ramOrSsdScratch = TryAllocateRamdiskOrSystemSsdWimScratch(
                finalPartialWimPath,
                operationId,
                allowLiveSystemTempForVssScratch);
            if (ramOrSsdScratch is not null)
            {
                return ramOrSsdScratch;
            }
        }

        Directory.CreateDirectory(fallbackTempDir);
        return new WimStagingAllocation(
            CaptureWimPath: finalPartialWimPath,
            FinalPartialWimPath: finalPartialWimPath,
            WimTempDirectory: fallbackTempDir,
            ExternalWorkspaceDirectory: null,
            ExternalSessionMarkerPath: null,
            IsStagedOnFastLocalVolume: false);
    }

    private static WimStagingAllocation? TryAllocateRamdiskOrSystemSsdWimScratch(
        string finalPartialWimPath,
        Guid operationId,
        bool allowLiveSystemTempForVssScratch)
    {
        try
        {
            string sysTemp = Path.GetFullPath(Path.GetTempPath());
            string? tempRoot = Path.GetPathRoot(sysTemp);
            string? targetRoot = Path.GetPathRoot(Path.GetFullPath(finalPartialWimPath));
            if (string.IsNullOrWhiteSpace(tempRoot) ||
                string.Equals(tempRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            bool isWinPeRamdisk = tempRoot.StartsWith("X:", StringComparison.OrdinalIgnoreCase);
            if (!isWinPeRamdisk && !allowLiveSystemTempForVssScratch)
            {
                return null;
            }

            var di = new DriveInfo(tempRoot);
            if (!di.IsReady)
            {
                return null;
            }

            // WinPE X: 内存盘配置有 512 MiB ScratchSpace（留足 >= 160 MiB 即可配合 WimgapiEngine 大单文件免压缩直通）；在线 SSD %TEMP% 要求 >= 6 GiB 余量
            long minFreeRequired = isWinPeRamdisk
                ? 160L * 1024 * 1024
                : 6L * 1024 * 1024 * 1024;
            if (di.AvailableFreeSpace < minFreeRequired)
            {
                return null;
            }

            string sessionDir = Path.Combine(sysTemp, "SysBackTemp", $".wimtemp_{operationId:N}");
            Directory.CreateDirectory(sessionDir);
            string marker = Path.Combine(sessionDir, $".sysback-session-{operationId:N}");
            File.WriteAllText(marker, operationId.ToString("D"), Encoding.ASCII);

            return new WimStagingAllocation(
                CaptureWimPath: finalPartialWimPath,
                FinalPartialWimPath: finalPartialWimPath,
                WimTempDirectory: sessionDir,
                ExternalWorkspaceDirectory: sessionDir,
                ExternalSessionMarkerPath: marker,
                IsStagedOnFastLocalVolume: false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<(long FileSizeBytes, string Sha256Hex, FileIdentityInfo WimIdentity)> CommitStagedWimAndComputeSha256Async(
        WimStagingAllocation staging,
        Guid operationId,
        Action<int>? onPercent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(staging);

        if (!staging.IsStagedOnFastLocalVolume)
        {
            return await ComputeLockedWimSizeSha256AndIdentityAsync(
                staging.FinalPartialWimPath,
                onPercent,
                cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() =>
        {
            string? dstParent = Path.GetDirectoryName(staging.FinalPartialWimPath);
            if (!string.IsNullOrEmpty(dstParent))
            {
                Directory.CreateDirectory(dstParent);
            }

            long totalLength;
            string sha256Hex;

            using (var srcStream = new FileStream(
                       staging.CaptureWimPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.Read,
                       HashBufferBytes,
                       FileOptions.SequentialScan))
            {
                totalLength = srcStream.Length;
                if (totalLength <= 0)
                {
                    throw CreateError(SysBackErrorId.WimFailed, "本地暂存生成的 WIM 文件长度为 0。");
                }

                using var dstStream = new FileStream(
                    staging.FinalPartialWimPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    HashBufferBytes,
                    FileOptions.SequentialScan);

                dstStream.SetLength(totalLength);

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] activeBuf = new byte[HashBufferBytes];
                byte[] nextBuf = new byte[HashBufferBytes];
                long copied = 0;

                if (cancellationToken.IsCancellationRequested)
                {
                    throw CreateCanceled("Streaming staged WIM to target volume canceled.");
                }

                int activeLen = srcStream.Read(activeBuf, 0, activeBuf.Length);
                while (activeLen > 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw CreateCanceled("Streaming staged WIM to target volume canceled.");
                    }

                    byte[] bufToWriteAndHash = activeBuf;
                    int lenToWriteAndHash = activeLen;
                    byte[] bufForNextRead = nextBuf;
                    bool hasMore = copied + lenToWriteAndHash < totalLength;

                    Task writeTask = Task.Run(() => dstStream.Write(bufToWriteAndHash, 0, lenToWriteAndHash));
                    Task<int>? nextReadTask = hasMore
                        ? Task.Run(() => srcStream.Read(bufForNextRead, 0, bufForNextRead.Length))
                        : null;

                    sha.AppendData(bufToWriteAndHash, 0, lenToWriteAndHash);
                    writeTask.GetAwaiter().GetResult();

                    copied += lenToWriteAndHash;
                    onPercent?.Invoke((int)Math.Clamp((copied * 100L) / totalLength, 0, 100));

                    activeLen = nextReadTask is not null ? nextReadTask.GetAwaiter().GetResult() : 0;
                    (activeBuf, nextBuf) = (nextBuf, activeBuf);
                }

                if (copied != totalLength)
                {
                    throw CreateError(SysBackErrorId.WimFailed, $"向目标盘顺序写入 WIM 文件不完整（已写 {copied} / 预期 {totalLength} 字节）。");
                }

                dstStream.Flush(flushToDisk: true);
                sha256Hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            // Clean up fast local SSD staging directory immediately after verified flush to target
            TryCleanupExternalWimTempDirectory(
                staging.ExternalWorkspaceDirectory,
                staging.ExternalSessionMarkerPath,
                operationId);

            using LockedFileIdentity targetWimLock = _fileIdentityResolver.OpenReadAndResolve(
                staging.FinalPartialWimPath,
                disallowReparsePoint: true);

            if (targetWimLock.Identity.FileSizeBytes != totalLength)
            {
                throw CreateError(SysBackErrorId.BackupInvalid, "目标盘落盘后的 WIM 文件长度与流式传输长度不一致。");
            }

            return (totalLength, sha256Hex, targetWimLock.Identity);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public static void TryCleanupExternalWimTempDirectory(
        string? wimTempDirectory,
        string? externalSessionMarkerPath,
        Guid operationId)
    {
        if (string.IsNullOrWhiteSpace(wimTempDirectory) || string.IsNullOrWhiteSpace(externalSessionMarkerPath))
        {
            return;
        }

        TryCleanupSessionPartialDirectory(wimTempDirectory, externalSessionMarkerPath, operationId);
        try
        {
            string? parent = Path.GetDirectoryName(wimTempDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(parent) &&
                string.Equals(Path.GetFileName(parent), "SysBackTemp", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(parent) &&
                !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                FileAttributes attrs = File.GetAttributes(parent);
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                {
                    Directory.Delete(parent, recursive: false);
                }
            }
        }
        catch
        {
            // Best-effort cleanup of empty SysBackTemp wrapper directory
        }
    }

    public async Task<(long FileSizeBytes, string Sha256Hex, FileIdentityInfo WimIdentity)> ComputeLockedWimSizeSha256AndIdentityAsync(
        string wimPath,
        Action<int>? onPercent,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            using LockedFileIdentity wimLock = _fileIdentityResolver.OpenReadAndResolve(
                wimPath,
                disallowReparsePoint: true);

            long total = wimLock.Identity.FileSizeBytes;
            if (total <= 0)
            {
                throw CreateError(SysBackErrorId.WimFailed, "生成的 WIM 文件长度为 0。");
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] activeBuf = new byte[HashBufferBytes];
            byte[] nextBuf = new byte[HashBufferBytes];
            long offset = 0;

            if (cancellationToken.IsCancellationRequested)
            {
                throw CreateCanceled("Hashing WIM canceled.");
            }

            int initialToRead = (int)Math.Min(activeBuf.Length, total);
            int activeLen = RandomAccess.Read(wimLock.Handle, activeBuf.AsSpan(0, initialToRead), 0);

            while (activeLen > 0)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw CreateCanceled("Hashing WIM canceled.");
                }

                byte[] bufToHash = activeBuf;
                int lenToHash = activeLen;
                long nextOffset = offset + lenToHash;
                byte[] bufForNextRead = nextBuf;

                Task<int>? nextReadTask = null;
                if (nextOffset < total)
                {
                    int nextToRead = (int)Math.Min(bufForNextRead.Length, total - nextOffset);
                    SafeFileHandle handle = wimLock.Handle;
                    nextReadTask = Task.Run(() => RandomAccess.Read(handle, bufForNextRead.AsSpan(0, nextToRead), nextOffset));
                }

                sha.AppendData(bufToHash, 0, lenToHash);
                offset = nextOffset;
                onPercent?.Invoke((int)Math.Clamp((offset * 100L) / total, 0, 100));

                activeLen = nextReadTask is not null ? nextReadTask.GetAwaiter().GetResult() : 0;
                (activeBuf, nextBuf) = (nextBuf, activeBuf);
            }

            if (offset != total)
            {
                throw CreateError(SysBackErrorId.WimFailed, $"读取生成的 WIM 文件提前遇到文件尾（已读 {offset} / 预期 {total} 字节）。");
            }

            return (total, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), wimLock.Identity);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task<(long FileSizeBytes, string Sha256Hex)> ComputeWimSizeAndSha256Async(
        string wimPath,
        Action<int>? onPercent,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            using var fs = new FileStream(wimPath, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferBytes, FileOptions.SequentialScan);
            long total = fs.Length;
            if (total <= 0)
            {
                throw CreateError(SysBackErrorId.WimFailed, "生成的 WIM 文件长度为 0。");
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buf = new byte[HashBufferBytes];
            long processed = 0;

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw CreateCanceled("Hashing WIM canceled.");
                }

                int read = fs.Read(buf, 0, buf.Length);
                if (read <= 0)
                {
                    break;
                }

                sha.AppendData(buf, 0, read);
                processed += read;
                onPercent?.Invoke((int)Math.Clamp((processed * 100L) / total, 0, 100));
            }

            return (total, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task WriteFlushAndReadBackManifestAsync(
        string manifestPath,
        BackupManifest manifest,
        CancellationToken cancellationToken)
    {
        byte[] utf8 = BackupManifestSerializer.SerializeToUtf8Bytes(manifest, indented: true);
        await using (var fs = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await fs.WriteAsync(utf8, cancellationToken).ConfigureAwait(false);
            fs.Flush(flushToDisk: true);
        }

        byte[] readBack = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        if (!readBack.AsSpan().SequenceEqual(utf8))
        {
            throw CreateError(SysBackErrorId.BackupInvalid, "备份清单文件写入后回读字节不一致。");
        }

        _ = BackupManifestSerializer.Deserialize(readBack);
    }

    public async Task<BackupFileIdentity> PublishAndVerifyDirectoryAsync(
        string partialDirectory,
        string sessionMarkerPath,
        string wimTempDirectory,
        string finalDirectory,
        CancellationToken cancellationToken)
    {
        if (File.Exists(sessionMarkerPath))
        {
            File.Delete(sessionMarkerPath);
        }

        if (Directory.Exists(wimTempDirectory))
        {
            Directory.Delete(wimTempDirectory, recursive: true);
        }

        if (Directory.Exists(finalDirectory))
        {
            throw CreateError(SysBackErrorId.BackupInvalid, "目标正式备份目录已存在，禁止覆盖。");
        }

        Directory.Move(partialDirectory, finalDirectory);

        using VerifiedBackup verified = await _backupRepository
            .VerifyFullAsync(finalDirectory, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return verified.BackupIdentity;
    }

    public async Task<BackupFileIdentity> PublishAndVerifyDirectoryAfterHashingAsync(
        string partialDirectory,
        string sessionMarkerPath,
        string wimTempDirectory,
        string? externalWimTempMarkerPath,
        Guid operationId,
        string finalDirectory,
        FileIdentityInfo preMoveHashedWimIdentity,
        string preMoveWimSha256,
        CancellationToken cancellationToken)
    {
        if (File.Exists(sessionMarkerPath))
        {
            File.Delete(sessionMarkerPath);
        }

        if (externalWimTempMarkerPath is not null)
        {
            TryCleanupExternalWimTempDirectory(wimTempDirectory, externalWimTempMarkerPath, operationId);
        }
        else if (Directory.Exists(wimTempDirectory))
        {
            Directory.Delete(wimTempDirectory, recursive: true);
        }

        if (Directory.Exists(finalDirectory))
        {
            throw CreateError(SysBackErrorId.BackupInvalid, "目标正式备份目录已存在，禁止覆盖。");
        }

        Directory.Move(partialDirectory, finalDirectory);

        return await _backupRepository
            .VerifyPublishedAfterHashingAsync(
                finalDirectory,
                preMoveHashedWimIdentity,
                preMoveWimSha256,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 仅清理包含本次任务会话标记的 <c>.partial</c> 临时目录，绝不删除其他会话或既有目录（PLAN.md §3.1）。
    /// </summary>
    public static void TryCleanupSessionPartialDirectory(string? partialDirectory, string? sessionMarkerPath, Guid operationId)
    {
        if (string.IsNullOrWhiteSpace(partialDirectory) || string.IsNullOrWhiteSpace(sessionMarkerPath))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(partialDirectory) || !File.Exists(sessionMarkerPath))
            {
                return;
            }

            FileAttributes dirAttrs = File.GetAttributes(partialDirectory);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            string markerContent = File.ReadAllText(sessionMarkerPath, Encoding.ASCII).Trim();
            if (!Guid.TryParse(markerContent, out Guid recordedId) || recordedId != operationId)
            {
                return;
            }

            DeleteDirectoryNoFollowReparse(partialDirectory);
        }
        catch
        {
            // Target disk may have been physically unplugged; best-effort cleanup without masking primary error.
        }
    }

    public static BackupSource BuildBackupSourceMetadata(
        DiskInfo sourceDisk,
        PartitionInfo sourceWinPart,
        PartitionInfo? espPart,
        PartitionInfo? winRePart,
        SourceOsMetadata osMeta)
    {
        var partitions = new List<SourcePartition>(sourceDisk.Partitions.Count);
        foreach (PartitionInfo p in sourceDisk.Partitions.OrderBy(x => x.OffsetBytes))
        {
            Guid typeGuid = p.TypeGuid ?? throw CreateError(SysBackErrorId.BackupInvalid, "源磁盘存在缺少类型 GUID 的 GPT 分区。");
            Guid uniqueGuid = p.UniqueGuid ?? throw CreateError(SysBackErrorId.BackupInvalid, "源磁盘存在缺少唯一 GUID 的 GPT 分区。");

            SourcePartitionRole role;
            if (uniqueGuid == sourceWinPart.UniqueGuid)
            {
                role = SourcePartitionRole.Windows;
            }
            else if (espPart is not null && uniqueGuid == espPart.UniqueGuid)
            {
                role = SourcePartitionRole.Esp;
            }
            else if (winRePart is not null && uniqueGuid == winRePart.UniqueGuid)
            {
                role = SourcePartitionRole.WinRe;
            }
            else if (typeGuid == MsrPartitionTypeGuid)
            {
                role = SourcePartitionRole.Msr;
            }
            else
            {
                role = SourcePartitionRole.Data;
            }

            partitions.Add(new SourcePartition
            {
                TypeGuid = typeGuid,
                UniqueGuid = uniqueGuid,
                OffsetBytes = p.OffsetBytes,
                LengthBytes = p.LengthBytes,
                Role = role
            });
        }

        return new BackupSource
        {
            WindowsVersion = osMeta.WindowsVersion,
            WindowsBuild = osMeta.WindowsBuild,
            Architecture = osMeta.Architecture,
            Edition = osMeta.Edition,
            FirmwareMode = osMeta.FirmwareMode,
            SourceDiskSizeBytes = sourceDisk.SizeBytes,
            LogicalSectorSize = sourceDisk.LogicalSectorSize ?? 512,
            PhysicalSectorSize = sourceDisk.PhysicalSectorSize ?? (sourceDisk.LogicalSectorSize ?? 512),
            Partitions = partitions,
            WindowsDriveLetter = osMeta.WindowsDriveLetter,
            DeviceDisplayName = string.IsNullOrWhiteSpace(sourceDisk.Model) ? null : sourceDisk.Model.Trim()
        };
    }

    public static Exception ClassifyRuntimeFailure(Exception ex)
    {
        if (ex is SysBackException sbEx)
        {
            if (sbEx.Error.Id == SysBackErrorId.WimFailed && sbEx.Error.NativeErrorCode is int code)
            {
                if (code is 112 or 39) // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL
                {
                    return new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.InsufficientSpace,
                        NativeErrorCode = code,
                        Phase = OperationPhase.Failed,
                        Advice = "备份目标磁盘剩余空间已耗尽，未完成的临时文件已清理。请释放目标磁盘空间或更换更大容量的硬盘。",
                        Detail = sbEx.Error.Detail
                    }, sbEx);
                }

                if (code is 21 or 433 or 1167) // Device not ready / unplugged
                {
                    return new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.DeviceIdentityChanged,
                        NativeErrorCode = code,
                        Phase = OperationPhase.Failed,
                        Advice = "备份期间目标存储设备连接中断，操作已停止，不会生成半成品备份。",
                        Detail = sbEx.Error.Detail
                    }, sbEx);
                }
            }

            return sbEx;
        }

        if (ex is OperationCanceledException)
        {
            return CreateCanceled("Backup operation canceled.");
        }

        if (ex is IOException ioEx)
        {
            int win32 = ioEx.HResult & 0xFFFF;
            if (win32 is 112 or 39)
            {
                return new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.InsufficientSpace,
                    NativeErrorCode = win32,
                    Phase = OperationPhase.Failed,
                    Advice = "备份目标磁盘空间不足，未完成的临时文件已清理。",
                    Detail = ioEx.Message
                }, ioEx);
            }
        }

        return CreateError(SysBackErrorId.WimFailed, ex.Message, ex);
    }

    public static PartitionInfo? SelectAssociatedWinRePartition(DiskInfo? sourceDisk, PartitionInfo? sourceWindowsPartition)
    {
        if (sourceDisk is null)
        {
            return null;
        }

        PartitionInfo[] winRePartitions = sourceDisk.Partitions
            .Where(p => p.TypeGuid == WinRePartitionTypeGuid)
            .OrderBy(p => p.OffsetBytes)
            .ToArray();

        if (winRePartitions.Length <= 1 || sourceWindowsPartition is null)
        {
            return winRePartitions.FirstOrDefault();
        }

        long winEnd = sourceWindowsPartition.OffsetBytes + Math.Max(0L, sourceWindowsPartition.LengthBytes);
        return winRePartitions.FirstOrDefault(p => p.OffsetBytes >= winEnd)
               ?? winRePartitions[^1];
    }

    public static long CalculateVolumeUsedBytes(VolumeInfo volume)
    {
        long size = volume.SizeBytes ?? 0;
        long free = volume.FreeBytes ?? 0;
        return size > free ? size - free : size;
    }

    private static PartitionInfo? MatchPartition(DiskInfo disk, VolumeDiskExtent extent)
    {
        if (extent.PartitionNumber is int pNum)
        {
            PartitionInfo? byNum = disk.Partitions.FirstOrDefault(p => p.PartitionNumber == pNum);
            if (byNum is not null)
            {
                return byNum;
            }
        }

        return disk.Partitions.FirstOrDefault(p => p.OffsetBytes == extent.OffsetBytes);
    }

    private static VolumeInfo? MatchVolumeForPartition(DeviceSnapshot snapshot, int diskNumber, PartitionInfo part) =>
        snapshot.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1 &&
            v.DiskExtents[0].DiskNumber == diskNumber &&
            (v.DiskExtents[0].PartitionNumber == part.PartitionNumber || v.DiskExtents[0].OffsetBytes == part.OffsetBytes));

    private static VolumeInfo? MatchVolumeByHandleIdentity(DeviceSnapshot snapshot, FileIdentityInfo handleId)
    {
        if (handleId.VolumeGuid is Guid vg)
        {
            VolumeInfo? byGuid = snapshot.Volumes.FirstOrDefault(v => v.VolumeGuid == vg);
            if (byGuid is not null)
            {
                return byGuid;
            }
        }

        if (handleId.DiskExtents.Count == 1)
        {
            VolumeDiskExtent ext = handleId.DiskExtents[0];
            return snapshot.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Count == 1 &&
                v.DiskExtents[0].DiskNumber == ext.DiskNumber &&
                v.DiskExtents[0].OffsetBytes == ext.OffsetBytes);
        }

        return null;
    }

    private static bool IsSameOrOverlappingVolume(VolumeInfo targetVol, FileIdentityInfo targetId, VolumeInfo sourceVol)
    {
        if (sourceVol.VolumeGuid is not null &&
            (targetVol.VolumeGuid == sourceVol.VolumeGuid || targetId.VolumeGuid == sourceVol.VolumeGuid))
        {
            return true;
        }

        foreach (VolumeDiskExtent tExt in targetVol.DiskExtents)
        {
            foreach (VolumeDiskExtent sExt in sourceVol.DiskExtents)
            {
                if (tExt.DiskNumber == sExt.DiskNumber)
                {
                    long tEnd = checked(tExt.OffsetBytes + tExt.LengthBytes);
                    long sEnd = checked(sExt.OffsetBytes + sExt.LengthBytes);
                    if (tExt.OffsetBytes < sEnd && sExt.OffsetBytes < tEnd)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool VolumesOverlap(VolumeInfo a, VolumeInfo b)
    {
        if (a.VolumeGuid is not null && a.VolumeGuid == b.VolumeGuid)
        {
            return true;
        }

        foreach (VolumeDiskExtent ea in a.DiskExtents)
        {
            foreach (VolumeDiskExtent eb in b.DiskExtents)
            {
                if (ea.DiskNumber == eb.DiskNumber)
                {
                    long eaEnd = checked(ea.OffsetBytes + ea.LengthBytes);
                    long ebEnd = checked(eb.OffsetBytes + eb.LengthBytes);
                    if (ea.OffsetBytes < ebEnd && eb.OffsetBytes < eaEnd)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static string? TryGetAccessibleDosRoot(VolumeInfo volume)
    {
        if (volume.DriveLetter is char dl && char.IsAsciiLetter(dl))
        {
            string root = $"{char.ToUpperInvariant(dl)}:\\";
            if (Directory.Exists(root))
            {
                return root;
            }
        }

        foreach (string mp in volume.MountPoints)
        {
            if (!string.IsNullOrWhiteSpace(mp) &&
                !mp.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) &&
                !mp.StartsWith("X:", StringComparison.OrdinalIgnoreCase))
            {
                string norm = mp.EndsWith('\\') ? mp : mp + "\\";
                if (Directory.Exists(norm))
                {
                    return norm;
                }
            }
        }

        return null;
    }

    private static string FindNearestExistingAncestorDirectory(string path)
    {
        string? current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        throw CreateError(SysBackErrorId.UnsupportedFile, "备份目标路径所在的驱动器不存在。");
    }

    private static string SanitizeBackupNamePrefix(string? customPrefix)
    {
        if (string.IsNullOrWhiteSpace(customPrefix))
        {
            return "SysBack";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(customPrefix.Length);
        foreach (char c in customPrefix.Trim())
        {
            if (!invalid.Contains(c) && !char.IsControl(c) && c != '.')
            {
                sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "SysBack";
    }

    private static void DeleteDirectoryNoFollowReparse(string dirPath)
    {
        FileAttributes attrs = File.GetAttributes(dirPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        foreach (string subDir in Directory.EnumerateDirectories(dirPath))
        {
            DeleteDirectoryNoFollowReparse(subDir);
        }

        foreach (string file in Directory.EnumerateFiles(dirPath))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        Directory.Delete(dirPath, recursive: false);
    }

    internal static SysBackException CreateCanceled(string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.Canceled,
            Phase = OperationPhase.Canceled,
            Advice = "备份已按您的请求取消，临时文件已清理，您的系统盘未被改动。",
            Detail = detail
        });

    internal static SysBackException CreateError(SysBackErrorId id, string advice, Exception? inner = null, int? nativeErrorCode = null)
    {
        int? resolvedNativeCode = nativeErrorCode ?? ExtractWin32ErrorCode(inner);
        string detail = inner is null
            ? advice
            : $"{advice} [{inner.GetType().Name}: {inner.Message}]";

        return new SysBackException(
            new SysBackError
            {
                Id = id,
                NativeErrorCode = resolvedNativeCode,
                Phase = OperationPhase.Verified,
                Advice = advice,
                Detail = detail
            },
            inner);
    }

    private static int? ExtractWin32ErrorCode(Exception? ex)
    {
        if (ex is null)
        {
            return null;
        }

        if (ex is System.ComponentModel.Win32Exception w32)
        {
            return w32.NativeErrorCode;
        }

        if (ex is IOException or UnauthorizedAccessException && ex.HResult != 0)
        {
            int low16 = ex.HResult & 0xFFFF;
            return low16 > 0 ? low16 : null;
        }

        return null;
    }
}
