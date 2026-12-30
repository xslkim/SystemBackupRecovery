using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Backups;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;

namespace SysBack.Windows.Backup;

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
    private const int HashBufferBytes = 4 * 1024 * 1024;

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

        PartitionInfo? winRePart = sourceDisk.Partitions.FirstOrDefault(p => p.TypeGuid == WinRePartitionTypeGuid);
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

    internal static SysBackException CreateError(SysBackErrorId id, string advice, Exception? inner = null) =>
        new(
            new SysBackError
            {
                Id = id,
                Phase = OperationPhase.Verified,
                Advice = advice,
                Detail = advice
            },
            inner);
}
