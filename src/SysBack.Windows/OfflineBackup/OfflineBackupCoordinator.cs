using System.Reflection;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Devices;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;
using SysBack.Windows.Volumes;

namespace SysBack.Windows.OfflineBackup;

/// <summary>
/// WinPE 离线系统备份协调器（PLAN.md §3.4、TASKS.md T43）。
/// 严格不引用任何 VSS 组件；复用 <see cref="BackupSharedPipeline"/>，
/// 从离线系统注册表读取 <c>windowsDriveLetter</c>，拒绝 WinPE <c>X:</c> 自身、休眠/快速启动未完全关机卷、脏卷或无法阻止并发写入的卷，
/// 并在清单中记录 <c>CaptureMethod.Offline</c>（<c>VssWriters = null</c>）。
/// </summary>
public sealed class OfflineBackupCoordinator
{
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly IWimEngine _wimEngine;
    private readonly IPartitionBlockEngine _blockEngine;
    private readonly WindowsFileIdentityResolver _fileIdentityResolver;
    private readonly BackupSharedPipeline _sharedPipeline;
    private readonly IEfsScanner _efsScanner;
    private readonly IOfflineSourceSystemInspector _offlineInspector;
    private readonly IOfflineVolumeHealthAndLockProvider _healthAndLockProvider;
    private readonly ISingleInstanceGuard _singleInstanceGuard;
    private readonly ISleepInhibitor _sleepInhibitor;
    private readonly TimeProvider _timeProvider;
    private readonly Func<VolumeInfo, string>? _volumeMountResolver;

    public OfflineBackupCoordinator(
        IDeviceEnumerator deviceEnumerator,
        IWimEngine wimEngine,
        BackupSharedPipeline sharedPipeline,
        IEfsScanner? efsScanner = null,
        IOfflineSourceSystemInspector? offlineInspector = null,
        IOfflineVolumeHealthAndLockProvider? healthAndLockProvider = null,
        ISingleInstanceGuard? singleInstanceGuard = null,
        ISleepInhibitor? sleepInhibitor = null,
        TimeProvider? timeProvider = null,
        Func<VolumeInfo, string>? volumeMountResolver = null,
        IPartitionBlockEngine? blockEngine = null,
        WindowsFileIdentityResolver? fileIdentityResolver = null)
    {
        ArgumentNullException.ThrowIfNull(deviceEnumerator);
        ArgumentNullException.ThrowIfNull(wimEngine);
        ArgumentNullException.ThrowIfNull(sharedPipeline);

        _deviceEnumerator = deviceEnumerator;
        _wimEngine = wimEngine;
        _blockEngine = blockEngine ?? SbkPartitionBlockEngine.CreateDefault();
        _fileIdentityResolver = fileIdentityResolver ?? new WindowsFileIdentityResolver();
        _sharedPipeline = sharedPipeline;
        _efsScanner = efsScanner ?? new FileSystemEfsScanner();
        _offlineInspector = offlineInspector ?? new Win32OfflineSourceSystemInspector();
        _healthAndLockProvider = healthAndLockProvider ?? new Win32OfflineVolumeHealthAndLockProvider();
        _singleInstanceGuard = singleInstanceGuard ?? new MutexSingleInstanceGuard();
        _sleepInhibitor = sleepInhibitor ?? new Win32ExecutionStateSleepInhibitor();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _volumeMountResolver = volumeMountResolver;
    }

    public static OfflineBackupCoordinator CreateDefault()
    {
        var enumerator = new WindowsDeviceEnumerator();
        var wim = WimgapiEngine.CreateDefault();
        var block = SbkPartitionBlockEngine.CreateDefault();
        var resolver = new WindowsFileIdentityResolver();
        var repo = new BackupRepository(wim, resolver, block);
        var shared = new BackupSharedPipeline(resolver, repo);
        return new OfflineBackupCoordinator(enumerator, wim, shared, blockEngine: block, fileIdentityResolver: resolver);
    }

    public IReadOnlyList<OfflineWindowsInstallationCandidate> DiscoverOfflineWindowsInstallations(
        BootSourceResolution bootSource,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bootSource);
        if (!bootSource.IsWinPeX64 || !bootSource.IsUefiBoot)
        {
            return [];
        }

        DeviceSnapshot snap = _deviceEnumerator.Enumerate(cancellationToken);
        var results = new List<OfflineWindowsInstallationCandidate>();
        using var tempMountMgr = new TemporaryVolumeMountManager();

        foreach (DiskInfo disk in snap.Disks.OrderBy(d => d.DiskNumber))
        {
            if (bootSource.IsDiskProtectedBootMedia(disk))
            {
                continue;
            }

            if (disk.PartitionStyle != PartitionStyle.Gpt ||
                disk.IsDynamic ||
                disk.IsStorageSpaces ||
                disk.IsVirtual ||
                disk.IsOffline ||
                disk.BusType == StorageBusType.FileBackedVirtual)
            {
                continue;
            }

            foreach (PartitionInfo part in disk.Partitions.Where(p => p.TypeGuid == LayoutConstants.GptBasicDataTypeGuid && p.UniqueGuid.HasValue))
            {
                VolumeInfo? vol = FindSingleExtentVolume(snap, disk.DiskNumber, part);
                if (vol is null || IsWinPeSelfVolume(vol) || vol.IsOffline || vol.BitLockerState == BitLockerState.Locked)
                {
                    continue;
                }

                if (!string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    string mountedRoot = ResolveMountedRoot(vol, tempMountMgr);
                    if (!LooksLikeOfflineWindowsRoot(mountedRoot))
                    {
                        continue;
                    }

                    SourceOsMetadata osMeta = _offlineInspector.InspectOfflineSourceOs(
                        mountedRoot,
                        part.UniqueGuid!.Value,
                        mountedSeparateWinReRootPath: null);

                    results.Add(new OfflineWindowsInstallationCandidate
                    {
                        DiskNumber = disk.DiskNumber,
                        DiskDisplayModel = string.IsNullOrWhiteSpace(disk.Model) ? $"硬盘 #{disk.DiskNumber}" : disk.Model.Trim(),
                        DiskSizeBytes = disk.SizeBytes,
                        WindowsPartitionGuid = part.UniqueGuid.Value,
                        WindowsPartitionOffsetBytes = part.OffsetBytes,
                        WindowsPartitionLengthBytes = part.LengthBytes,
                        CurrentPeMountedRootPath = mountedRoot,
                        OfflineRegistryWindowsDriveLetter = osMeta.WindowsDriveLetter,
                        ProductName = Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName(null, osMeta.Edition, osMeta.WindowsBuild),
                        WindowsBuild = osMeta.WindowsBuild,
                        IsBitLockerEncryptedUnlocked = vol.BitLockerState == BitLockerState.Unlocked
                    });
                }
                catch
                {
                    // Skip unreadable or non-Windows data partitions during candidate discovery
                }
            }
        }

        return results;
    }

    public async Task<OnlineBackupResult> ExecuteOfflineBackupAsync(
        OfflineBackupRequest request,
        IOperationJournal? journal = null,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.BootSource);

        if (!request.BootSource.IsWinPeX64 || !request.BootSource.IsUefiBoot || request.BootSource.Kind == BootSourceResolutionKindUnknown())
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.BootDiskConflict,
                "离线备份仅允许在已确认唯一启动源的 64 位 UEFI 救援环境中运行。");
        }

        using IDisposable? mutexLease = _singleInstanceGuard.TryAcquire();
        if (mutexLease is null)
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.VolumeInUse,
                "另一个备份或恢复任务正在运行中，请等待其结束后再试。");
        }

        using IDisposable sleepLease = _sleepInhibitor.AcquirePreventSleep();
        using var sessionMounts = new TemporaryVolumeMountManager();

        IOperationJournal activeJournal = journal ?? new InMemoryOperationJournal();
        Guid operationId = Guid.NewGuid();
        Guid backupId = Guid.NewGuid();
        string? partialDir = null;
        string? sessionMarkerPath = null;
        string? allocatedWimTempDir = null;
        string? externalWimTempMarker = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportStage(progress, BackupWorkflowStage.Preflight, 4, "正在核查离线 Windows 分区状态与关机完整性…");

            DeviceSnapshot snapshot = _deviceEnumerator.Enumerate(cancellationToken);

            // 优先按源 Windows 分区唯一 GUID 在非保护硬盘上定位（防止拔插 U 盘引起盘号漂移），再退回原盘号核对
            DiskInfo? sourceDisk = snapshot.Disks.FirstOrDefault(d =>
                d.DiskNumber == request.SourceDiskNumber &&
                d.Partitions.Any(p => p.UniqueGuid == request.SourceWindowsPartitionGuid));

            sourceDisk ??= snapshot.Disks.FirstOrDefault(d =>
                d.Partitions.Any(p => p.UniqueGuid == request.SourceWindowsPartitionGuid));

            sourceDisk ??= snapshot.Disks.FirstOrDefault(d => d.DiskNumber == request.SourceDiskNumber);

            if (sourceDisk is null)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.DeviceIdentityChanged, "未找到指定的离线系统物理硬盘。");
            }

            if (request.BootSource.IsDiskProtectedBootMedia(sourceDisk))
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.BootDiskConflict,
                    "不能将当前正在运行的救援 U 盘自身作为离线系统备份来源。");
            }

            PartitionInfo sourceWinPart = sourceDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == request.SourceWindowsPartitionGuid)
                ?? throw BackupSharedPipeline.CreateError(SysBackErrorId.DeviceIdentityChanged, "未找到指定的离线 Windows 系统分区。");

            VolumeInfo sourceWinVol = FindSingleExtentVolume(snapshot, sourceDisk.DiskNumber, sourceWinPart)
                ?? throw BackupSharedPipeline.CreateError(SysBackErrorId.VolumeInUse, "无法访问所选离线 Windows 分区卷。");

            if (IsWinPeSelfVolume(sourceWinVol))
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.BootDiskConflict,
                    "不能将当前救援内存系统（X:）作为备份来源。");
            }

            if (sourceWinVol.BitLockerState == BitLockerState.Locked)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.VolumeInUse,
                    "所选离线 Windows 分区处于 BitLocker 加密锁定状态，请先解锁后再执行离线备份。");
            }

            string mountedWinRoot = ResolveMountedRoot(sourceWinVol, sessionMounts);
            if (!LooksLikeOfflineWindowsRoot(mountedWinRoot))
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.BackupInvalid,
                    "所选分区内未找到完整的离线 Windows 系统目录。");
            }

            // 1. Verify full shutdown (reject hibernated or Fast Startup hybrid-shutdown hiberfil.sys!)
            VerifyNotHibernatedOrFastStartupOrThrow(mountedWinRoot);

            // 2. Verify filesystem dirty bit is clean (no pending chkdsk errors!)
            if (!_healthAndLockProvider.TryCheckVolumeDirtyState(sourceWinVol, out bool isDirty, out string? dirtyReason) || isDirty)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.VolumeInUse,
                    dirtyReason ?? "无法确认离线系统分区文件系统健康状态，已停止离线备份。");
            }

            // Optional separate WinRE mount for size inspection & capture
            PartitionInfo? winRePart = BackupSharedPipeline.SelectAssociatedWinRePartition(sourceDisk, sourceWinPart);
            VolumeInfo? winReVol = winRePart is not null ? FindSingleExtentVolume(snapshot, sourceDisk.DiskNumber, winRePart) : null;
            string? mountedWinReRoot = winReVol is not null ? SafeTryResolveMount(winReVol, sessionMounts) : null;

            // 3. Read windowsDriveLetter & OS metadata strictly from offline registry hives!
            SourceOsMetadata offlineOsMeta = _offlineInspector.InspectOfflineSourceOs(
                mountedWinRoot,
                request.SourceWindowsPartitionGuid,
                mountedWinReRoot);

            // 4. Shared preflight (target NTFS/exFAT check, source/alias overlap check, space budget)
            BackupPreflightReport preflight = _sharedPipeline.EvaluatePreflight(
                snapshot,
                sourceWinVol,
                request.TargetRootDirectory,
                request.IncludeEspImage,
                request.IncludeSeparateWinReImage,
                offlineOsMeta);

            if (preflight.IsSamePhysicalDiskAsSource && !request.AcknowledgeSamePhysicalDiskRisk)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.SourceConflict,
                    "离线备份保存位置与源系统位于同一块物理硬盘上；需明确确认同盘风险后才可继续，强烈建议保存到独立外置移动硬盘。");
            }

            if (!preflight.SpaceEstimate.IsSufficient)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.InsufficientSpace,
                    Phase = OperationPhase.Verified,
                    Advice = "备份目标磁盘剩余空间不足，请清理空间或更换更大容量的移动硬盘。",
                    Detail = $"Insufficient target space: required={preflight.SpaceEstimate.TotalRequiredBytes}, free={preflight.SpaceEstimate.TargetAvailableFreeBytes}."
                });
            }

            bool useBlockEngine = request.Engine == BackupEngineKind.Block;
            if (useBlockEngine && preflight.SourceEncryption != SourceEncryptionState.NotEncrypted)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.UnsupportedFile,
                    "检测到离线系统分区启用了磁盘加密；为确保恢复后加密状态稳妥一致，请改选“文件级兼容备份”模式。");
            }

            if (!useBlockEngine)
            {
                // 5. EFS pre-scan on offline Windows volume before WIM capture
                ReportStage(progress, BackupWorkflowStage.ScanningEfs, 10, "正在检查离线系统分区中是否存在单文件加密（EFS）…");
                BackupSharedPipeline.VerifyNoEfsFilesOrThrow(_efsScanner, mountedWinRoot, cancellationToken);
            }

            // 6. Acquire concurrent-write protection guard!
            using IDisposable? writeGuard = _healthAndLockProvider.TryAcquireConcurrentWriteGuard(
                sourceWinVol,
                mountedWinRoot,
                out string? lockReason);

            if (writeGuard is null)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.VolumeInUse,
                    lockReason ?? "无法阻止对离线系统分区的并发写入，已停止离线备份。");
            }

            await activeJournal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.BackupOffline,
                TimestampUtc = _timeProvider.GetUtcNow(),
                Kind = JournalEntryKind.OperationStarted,
                Phase = OperationPhase.Verified,
                Message = $"Starting offline backup {backupId:D} of disk {sourceDisk.DiskNumber} (engine={request.Engine})."
            }, cancellationToken).ConfigureAwait(false);

            using UsbTargetWriteCacheScope usbWriteCache = UsbTargetWriteCacheScope.TryEnableForTargetVolume(
                snapshot,
                preflight.SourceDisk.DiskNumber,
                preflight.TargetVolume);

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            (string finalDir, string allocPartialDir, string stem, string marker) =
                BackupSharedPipeline.AllocateExclusivePartialDirectory(
                    request.TargetRootDirectory,
                    request.BackupNamePrefix,
                    nowUtc,
                    operationId);

            partialDir = allocPartialDir;
            sessionMarkerPath = marker;
            string archiveExt = useBlockEngine ? ".sbk" : ".wim";
            string wimPathInPartial = Path.Combine(partialDir, stem + archiveExt);
            string jsonPathInPartial = Path.Combine(partialDir, stem + ".json");

            if (useBlockEngine)
            {
                // .sbk 整分区引擎本身即为 16 MiB 纯前向单遍顺序流（零回跳寻道 + 边写边算 SHA-256），
                // 直接顺序流式写入目标盘即可吃满带宽，避免先写本地暂存盘再二次拷贝导致的双倍落盘耗时。
                string blockTempDir = Path.Combine(partialDir, ".wimtemp");
                var directBlockStaging = new WimStagingAllocation(
                    CaptureWimPath: wimPathInPartial,
                    FinalPartialWimPath: wimPathInPartial,
                    WimTempDirectory: blockTempDir,
                    ExternalWorkspaceDirectory: null,
                    ExternalSessionMarkerPath: null,
                    IsStagedOnFastLocalVolume: false);

                return await ExecuteOfflineBlockCaptureAndPublishAsync(
                    request,
                    preflight,
                    sourceWinVol,
                    mountedWinRoot,
                    mountedWinReRoot,
                    offlineOsMeta,
                    sessionMounts,
                    activeJournal,
                    usbWriteCache,
                    directBlockStaging,
                    operationId,
                    backupId,
                    finalDir,
                    partialDir,
                    sessionMarkerPath,
                    wimPathInPartial,
                    jsonPathInPartial,
                    stem,
                    progress,
                    () =>
                    {
                        partialDir = null;
                        sessionMarkerPath = null;
                        allocatedWimTempDir = null;
                        externalWimTempMarker = null;
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            // 若文件级 WIM 目标位于 USB 移动硬盘，按需挂载本机尚未分配盘符的内置 NVMe/SATA 数据分区，将随机寻道重的 .wim 构建分流至内置高速盘
            if (TryMountFastInternalScratchVolumesBestEffort(snapshot, preflight, sessionMounts))
            {
                snapshot = _deviceEnumerator.Enumerate(cancellationToken);
            }

            WimStagingAllocation staging = BackupSharedPipeline.AllocateOptimalWimStagingPlan(
                snapshot,
                preflight,
                partialDir,
                stem,
                operationId,
                archiveExtension: archiveExt);
            string activeCaptureWimPath = staging.CaptureWimPath;
            string wimTempDir = staging.WimTempDirectory;
            allocatedWimTempDir = staging.ExternalWorkspaceDirectory;
            externalWimTempMarker = staging.ExternalSessionMarkerPath;

            var manifestImages = new List<ManifestImage>();
            var imageSources = new List<ImageCaptureSource>();

            // Step 1: Capture offline Windows volume directly
            await WriteStepIntentAsync(activeJournal, operationId, 1, "capture-windows-offline", cancellationToken).ConfigureAwait(false);
            ReportStage(progress, BackupWorkflowStage.CapturingWindows, 15, "正在打包离线 Windows 系统分区…");
            DateTimeOffset winCapUtc = _timeProvider.GetUtcNow();

            long cachedOfflineWimBytes = 0;
            using var sizeSampleTimer = new Timer(_ =>
            {
                try
                {
                    var fi = new FileInfo(activeCaptureWimPath);
                    if (fi.Exists)
                    {
                        Volatile.Write(ref cachedOfflineWimBytes, fi.Length);
                    }
                }
                catch
                {
                    // Ignore transient background stat error
                }
            }, null, TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(2000));

            var winProg = new SynchronousProgress<WimProgress>(p =>
            {
                long writtenBytes = Volatile.Read(ref cachedOfflineWimBytes);
                string? detail = writtenBytes > 1024 * 1024
                    ? $"{p.CurrentPath} · 已写入 {(writtenBytes / (1024.0 * 1024.0 * 1024.0)):F2} GB"
                    : p.CurrentPath;

                int scaled = p.Percent is int pct ? 15 + (pct * 58 / 100) : 45;
                ReportStage(progress, BackupWorkflowStage.CapturingWindows, scaled, detail);
            });

            WimImageInfo winImg = await _wimEngine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = mountedWinRoot,
                WimPath = activeCaptureWimPath,
                TemporaryPath = wimTempDir,
                BackupId = backupId,
                Role = ImageRole.Windows,
                Compression = request.Compression
            }, winProg, cancellationToken).ConfigureAwait(false);

            // Re-verify dirty state stayed clean throughout capture
            if (!_healthAndLockProvider.TryCheckVolumeDirtyState(sourceWinVol, out bool postDirty, out string? postReason) || postDirty)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.VolumeInUse,
                    postReason ?? "离线捕获期间检测到源分区文件系统状态异常，已中止并丢弃半成品。");
            }

            long winUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(sourceWinVol);
            long winExpanded = Math.Max(winUsed, winImg.UncompressedSizeBytes ?? winUsed);
            manifestImages.Add(new ManifestImage
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = checked((int)(winImg.FileCount ?? 0)),
                SourceUsedBytes = winUsed,
                ExpandedSizeUpperBoundBytes = winExpanded,
                SourcePartitionGuid = request.SourceWindowsPartitionGuid
            });
            imageSources.Add(new ImageCaptureSource
            {
                Index = 1,
                Source = "offline-volume",
                CapturedUtc = winCapUtc
            });
            await WriteStepResultAsync(activeJournal, operationId, 1, "capture-windows-offline", cancellationToken).ConfigureAwait(false);

            // Step 2: Optional ESP append
            if (request.IncludeEspImage)
            {
                if (preflight.SourceEspPartition?.UniqueGuid is not Guid espGuid || preflight.SourceEspVolume is null)
                {
                    throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "已选择包含启动分区，但无法读取源硬盘启动分区。");
                }

                await WriteStepIntentAsync(activeJournal, operationId, 2, "append-esp-offline", cancellationToken).ConfigureAwait(false);
                ReportStage(progress, BackupWorkflowStage.CapturingEsp, 75, "正在追加离线启动分区…");
                string espSrcRoot = ResolveMountedRoot(preflight.SourceEspVolume, sessionMounts);
                DateTimeOffset espUtc = _timeProvider.GetUtcNow();

                WimImageInfo espImg = await _wimEngine.AppendImageAsync(new WimAppendRequest
                {
                    SourceRootPath = espSrcRoot,
                    WimPath = activeCaptureWimPath,
                    TemporaryPath = wimTempDir,
                    BackupId = backupId,
                    Role = ImageRole.Esp
                }, cancellationToken: cancellationToken).ConfigureAwait(false);

                long espUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceEspVolume);
                manifestImages.Add(new ManifestImage
                {
                    Index = espImg.Index,
                    Role = ImageRole.Esp,
                    FileCount = checked((int)(espImg.FileCount ?? 0)),
                    SourceUsedBytes = espUsed,
                    ExpandedSizeUpperBoundBytes = Math.Max(espUsed, espImg.UncompressedSizeBytes ?? espUsed),
                    SourcePartitionGuid = espGuid
                });
                imageSources.Add(new ImageCaptureSource { Index = espImg.Index, Source = "offline-esp", CapturedUtc = espUtc });
                await WriteStepResultAsync(activeJournal, operationId, 2, "append-esp-offline", cancellationToken).ConfigureAwait(false);
            }

            // Step 3: Optional separate WinRE append
            int? capturedWinReIndex = null;
            if (request.IncludeSeparateWinReImage && preflight.SourceWinRePartition is not null)
            {
                if (preflight.SourceWinRePartition.UniqueGuid is not Guid reGuid || preflight.SourceWinReVolume is null)
                {
                    throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "已选择包含恢复分区，但无法读取源恢复分区。");
                }

                await WriteStepIntentAsync(activeJournal, operationId, 3, "append-winre-offline", cancellationToken).ConfigureAwait(false);
                ReportStage(progress, BackupWorkflowStage.CapturingWinRe, 79, "正在追加离线恢复功能分区…");
                string reSrcRoot = mountedWinReRoot ?? ResolveMountedRoot(preflight.SourceWinReVolume, sessionMounts);
                DateTimeOffset reUtc = _timeProvider.GetUtcNow();

                WimImageInfo reImg = await _wimEngine.AppendImageAsync(new WimAppendRequest
                {
                    SourceRootPath = reSrcRoot,
                    WimPath = activeCaptureWimPath,
                    TemporaryPath = wimTempDir,
                    BackupId = backupId,
                    Role = ImageRole.WinRe
                }, cancellationToken: cancellationToken).ConfigureAwait(false);

                capturedWinReIndex = reImg.Index;
                long reUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceWinReVolume);
                manifestImages.Add(new ManifestImage
                {
                    Index = reImg.Index,
                    Role = ImageRole.WinRe,
                    FileCount = checked((int)(reImg.FileCount ?? 0)),
                    SourceUsedBytes = reUsed,
                    ExpandedSizeUpperBoundBytes = Math.Max(reUsed, reImg.UncompressedSizeBytes ?? reUsed),
                    SourcePartitionGuid = reGuid
                });
                imageSources.Add(new ImageCaptureSource { Index = reImg.Index, Source = "offline-winre", CapturedUtc = reUtc });
                await WriteStepResultAsync(activeJournal, operationId, 3, "append-winre-offline", cancellationToken).ConfigureAwait(false);
            }

            // Step 4: Reopen WIM, commit staged WIM / flush USB cache & compute full SHA-256, write & read-back manifest!
            await WriteStepIntentAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);
            string hashStageMsg = staging.IsStagedOnFastLocalVolume
                ? "正在以大块顺序高速写入移动硬盘并同步计算校验值"
                : "正在完整读取并核对备份文件";
            ReportStage(progress, BackupWorkflowStage.HashingWim, 83, $"{hashStageMsg}…");

            WimInfo reopened = await _wimEngine.ReadInfoAsync(activeCaptureWimPath, cancellationToken).ConfigureAwait(false);
            if (reopened.Images.Count != manifestImages.Count)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.BackupInvalid, "重新打开离线备份 WIM 时映像数量不一致。");
            }

            if (!staging.IsStagedOnFastLocalVolume)
            {
                usbWriteCache.FlushTargetToPhysicalMediaBestEffort(wimPathInPartial);
            }

            (long wimBytes, string wimSha256, FileIdentityInfo hashedWimIdentity) =
                await _sharedPipeline.CommitStagedWimAndComputeSha256Async(
                    staging,
                    operationId,
                    pct => ReportStage(progress, BackupWorkflowStage.HashingWim, 83 + (pct * 13 / 100), $"{hashStageMsg}（{pct}%）…"),
                    cancellationToken).ConfigureAwait(false);

            if (staging.IsStagedOnFastLocalVolume)
            {
                allocatedWimTempDir = null;
                externalWimTempMarker = null;
                usbWriteCache.FlushTargetToPhysicalMediaBestEffort(wimPathInPartial);
            }

            WinReManifest winReManifest = BuildOfflineWinReManifest(capturedWinReIndex, offlineOsMeta);
            BackupSource sourceMeta = BackupSharedPipeline.BuildBackupSourceMetadata(
                preflight.SourceDisk,
                preflight.SourceWindowsPartition,
                preflight.SourceEspPartition,
                preflight.SourceWinRePartition,
                offlineOsMeta);

            string producerVersion = typeof(OfflineBackupCoordinator).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?.Split('+')[0]
                ?? "1.0.0";

            var manifest = new BackupManifest
            {
                SchemaVersion = BackupManifestSerializer.CurrentSchemaVersion,
                MinReaderVersion = BackupManifestSerializer.CurrentReaderVersion,
                BackupId = backupId,
                CreatedUtc = _timeProvider.GetUtcNow(),
                ProducerVersion = producerVersion,
                Source = sourceMeta,
                Capture = new BackupCapture
                {
                    Method = CaptureMethod.Offline,
                    CapturedUtc = winCapUtc,
                    VssWriters = null,
                    ExclusionPolicyVersion = WimExclusionPolicy.CurrentVersion,
                    ImageSources = imageSources,
                    SourceEncryption = preflight.SourceEncryption
                },
                Images = manifestImages,
                WinRe = winReManifest,
                Wim = new WimManifest
                {
                    FileSizeBytes = wimBytes,
                    Compression = reopened.Compression,
                    Sha256 = wimSha256
                }
            };

            ReportStage(progress, BackupWorkflowStage.WritingManifest, 97, "正在写入并回读离线备份清单…");
            await BackupSharedPipeline.WriteFlushAndReadBackManifestAsync(jsonPathInPartial, manifest, cancellationToken).ConfigureAwait(false);
            await WriteStepResultAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);

            // Step 5: Atomic publish & fast handle-locked identity/metadata verification (no redundant second 50+ GB USB read)
            await WriteStepIntentAsync(activeJournal, operationId, 5, "publish-and-verify-offline-backup", cancellationToken).ConfigureAwait(false);
            ReportStage(progress, BackupWorkflowStage.VerifyingPublishedBackup, 99, "正在发布并锁定复核备份完整性…");

            BackupFileIdentity publishedId = await _sharedPipeline.PublishAndVerifyDirectoryAfterHashingAsync(
                partialDir,
                sessionMarkerPath,
                staging.ExternalWorkspaceDirectory ?? wimTempDir,
                externalWimTempMarker,
                operationId,
                finalDir,
                hashedWimIdentity,
                wimSha256,
                cancellationToken).ConfigureAwait(false);

            partialDir = null;
            sessionMarkerPath = null;
            allocatedWimTempDir = null;
            externalWimTempMarker = null;

            await WriteStepResultAsync(activeJournal, operationId, 5, "publish-and-verify-offline-backup", cancellationToken).ConfigureAwait(false);
            await activeJournal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.BackupOffline,
                TimestampUtc = _timeProvider.GetUtcNow(),
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.Completed,
                Message = $"Offline backup {backupId:D} published and verified."
            }, CancellationToken.None).ConfigureAwait(false);
            await activeJournal.FlushAsync(CancellationToken.None).ConfigureAwait(false);

            ReportStage(progress, BackupWorkflowStage.Completed, 100, "离线系统备份已完成并通过完整性核验。");

            return new OnlineBackupResult
            {
                BackupId = backupId,
                BackupDirectoryPath = finalDir,
                WimPath = Path.Combine(finalDir, stem + ".wim"),
                ManifestPath = Path.Combine(finalDir, stem + ".json"),
                Manifest = manifest,
                BackupIdentity = publishedId,
                IsSamePhysicalDiskAsSource = preflight.IsSamePhysicalDiskAsSource,
                CapturedPlaintextFromUnlockedBitLocker = preflight.SourceEncryption == SourceEncryptionState.UnlockedCaptured,
                JournalLocation = activeJournal.Location
            };
        }
        catch (Exception ex)
        {
            BackupSharedPipeline.TryCleanupExternalWimTempDirectory(allocatedWimTempDir, externalWimTempMarker, operationId);
            BackupSharedPipeline.TryCleanupSessionPartialDirectory(partialDir, sessionMarkerPath, operationId);
            Exception classified = BackupSharedPipeline.ClassifyRuntimeFailure(ex);
            SysBackError? err = (classified as SysBackException)?.Error;

            try
            {
                await activeJournal.WriteEventAsync(new OperationJournalEntry
                {
                    OperationId = operationId,
                    TaskKind = OperationKind.BackupOffline,
                    TimestampUtc = _timeProvider.GetUtcNow(),
                    Kind = JournalEntryKind.Error,
                    Phase = err?.Id == SysBackErrorId.Canceled ? OperationPhase.Canceled : OperationPhase.Failed,
                    Message = classified.Message,
                    Error = err
                }, CancellationToken.None).ConfigureAwait(false);
                await activeJournal.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // ignore journal error
            }

            throw classified;
        }
    }

    private async Task<OnlineBackupResult> ExecuteOfflineBlockCaptureAndPublishAsync(
        OfflineBackupRequest request,
        BackupPreflightReport preflight,
        VolumeInfo sourceWinVol,
        string mountedWinRoot,
        string? mountedWinReRoot,
        SourceOsMetadata offlineOsMeta,
        TemporaryVolumeMountManager sessionMounts,
        IOperationJournal activeJournal,
        UsbTargetWriteCacheScope usbWriteCache,
        WimStagingAllocation staging,
        Guid operationId,
        Guid backupId,
        string finalDir,
        string partialDir,
        string sessionMarkerPath,
        string sbkPathInPartial,
        string jsonPathInPartial,
        string stem,
        IProgress<OnlineBackupProgress>? progress,
        Action markPublishedClean,
        CancellationToken cancellationToken)
    {
        var auxRequests = new List<BlockAuxiliarySectionRequest>(2);
        var auxTimestamps = new List<(string SourceLabel, DateTimeOffset CapturedUtc)>(2);

        if (request.IncludeEspImage)
        {
            if (preflight.SourceEspPartition?.UniqueGuid is not Guid espGuid || preflight.SourceEspVolume is null)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "已选择包含启动分区，但无法读取源硬盘启动分区。");
            }

            string espSrcRoot = ResolveMountedRoot(preflight.SourceEspVolume, sessionMounts);
            auxRequests.Add(new BlockAuxiliarySectionRequest
            {
                Role = ImageRole.Esp,
                SourceRootPath = espSrcRoot,
                SourcePartitionGuid = espGuid,
                SourceUsedBytes = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceEspVolume)
            });
            auxTimestamps.Add(("offline-esp", _timeProvider.GetUtcNow()));
        }

        if (request.IncludeSeparateWinReImage && preflight.SourceWinRePartition is not null)
        {
            if (preflight.SourceWinRePartition.UniqueGuid is not Guid reGuid || preflight.SourceWinReVolume is null)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.WimFailed, "已选择包含恢复分区，但无法读取源恢复分区。");
            }

            string reSrcRoot = mountedWinReRoot ?? ResolveMountedRoot(preflight.SourceWinReVolume, sessionMounts);
            auxRequests.Add(new BlockAuxiliarySectionRequest
            {
                Role = ImageRole.WinRe,
                SourceRootPath = reSrcRoot,
                SourcePartitionGuid = reGuid,
                SourceUsedBytes = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceWinReVolume)
            });
            auxTimestamps.Add(("offline-winre", _timeProvider.GetUtcNow()));
        }

        await WriteStepIntentAsync(activeJournal, operationId, 1, "capture-windows-block-offline", cancellationToken).ConfigureAwait(false);
        ReportStage(progress, BackupWorkflowStage.CapturingWindows, 15, "正在读取离线系统分区有效空间位图…");
        DateTimeOffset winCapUtc = _timeProvider.GetUtcNow();

        string rawVolumeDevPath = !string.IsNullOrWhiteSpace(sourceWinVol.VolumePath)
            ? sourceWinVol.VolumePath
            : $@"\\.\{mountedWinRoot.TrimEnd('\\')}";

        var blkProg = new SynchronousProgress<BlockProgress>(bp =>
        {
            int scaled = bp.Percent is int pct ? 15 + (pct * 68 / 100) : 45;
            ReportStage(progress, BackupWorkflowStage.CapturingWindows, scaled, bp.PhaseText);
        });

        BlockCaptureResult blockResult = await _blockEngine.CaptureAsync(new BlockCaptureRequest
        {
            SourceVolumeDevicePath = rawVolumeDevPath,
            SourceMountedRootPath = mountedWinRoot,
            SbkPath = staging.CaptureWimPath,
            BackupId = backupId,
            SourceWindowsPartitionGuid = request.SourceWindowsPartitionGuid,
            SourcePartitionLengthBytes = preflight.SourceWindowsPartition.LengthBytes,
            LogicalSectorSize = preflight.SourceDisk.LogicalSectorSize ?? 512,
            Compression = BlockCompressionKind.Zstd,
            AuxiliarySections = auxRequests
        }, blkProg, cancellationToken).ConfigureAwait(false);

        if (!_healthAndLockProvider.TryCheckVolumeDirtyState(sourceWinVol, out bool postDirty, out string? postReason) || postDirty)
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.VolumeInUse,
                postReason ?? "离线整分区捕获期间检测到源分区文件系统状态异常，已中止并丢弃半成品。");
        }

        await WriteStepResultAsync(activeJournal, operationId, 1, "capture-windows-block-offline", cancellationToken).ConfigureAwait(false);
        await WriteStepIntentAsync(activeJournal, operationId, 4, "verify-and-write-block-manifest", cancellationToken).ConfigureAwait(false);

        long finalSbkBytes;
        string finalSbkSha256;
        FileIdentityInfo hashedSbkIdentity;

        if (staging.IsStagedOnFastLocalVolume)
        {
            const string commitMsg = "正在以大块顺序高速写入移动硬盘并同步复核校验值";
            ReportStage(progress, BackupWorkflowStage.HashingWim, 85, $"{commitMsg}…");
            (finalSbkBytes, finalSbkSha256, hashedSbkIdentity) = await _sharedPipeline.CommitStagedWimAndComputeSha256Async(
                staging,
                operationId,
                pct => ReportStage(progress, BackupWorkflowStage.HashingWim, 85 + (pct * 11 / 100), $"{commitMsg}（{pct}%）…"),
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(finalSbkSha256, blockResult.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.BackupInvalid, "从本地高速暂存传输到目标盘后的整分区镜像校验值不一致。");
            }

            usbWriteCache.FlushTargetToPhysicalMediaBestEffort(sbkPathInPartial);
            await _blockEngine.VerifyPostWriteFastAsync(sbkPathInPartial, backupId, finalSbkBytes, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ReportStage(progress, BackupWorkflowStage.HashingWim, 92, "正在强制刷盘并抽样复核整分区镜像块索引…");
            usbWriteCache.FlushTargetToPhysicalMediaBestEffort(sbkPathInPartial);
            await _blockEngine.VerifyPostWriteFastAsync(sbkPathInPartial, backupId, blockResult.FileSizeBytes, cancellationToken).ConfigureAwait(false);
            using LockedFileIdentity sbkLock = _fileIdentityResolver.OpenReadAndResolve(sbkPathInPartial, disallowReparsePoint: true);
            finalSbkBytes = blockResult.FileSizeBytes;
            finalSbkSha256 = blockResult.Sha256Hex;
            hashedSbkIdentity = sbkLock.Identity;
        }

        var manifestImages = new List<ManifestImage>(blockResult.Sections.Count);
        var imageSources = new List<ImageCaptureSource>(blockResult.Sections.Count);
        int? capturedWinReIndex = null;

        for (int i = 0; i < blockResult.Sections.Count; i++)
        {
            BlockCaptureSectionSummary sec = blockResult.Sections[i];
            long used = sec.Role == ImageRole.Windows
                ? BackupSharedPipeline.CalculateVolumeUsedBytes(sourceWinVol)
                : sec.SourceUsedBytes;
            long expanded = Math.Max(used, sec.ExpandedSizeUpperBoundBytes);

            manifestImages.Add(new ManifestImage
            {
                Index = sec.Index,
                Role = sec.Role,
                FileCount = sec.FileCount,
                SourceUsedBytes = used,
                ExpandedSizeUpperBoundBytes = expanded,
                SourcePartitionGuid = sec.SourcePartitionGuid
            });

            if (sec.Role == ImageRole.Windows)
            {
                imageSources.Add(new ImageCaptureSource
                {
                    Index = sec.Index,
                    Source = "offline-volume-block",
                    CapturedUtc = winCapUtc
                });
            }
            else
            {
                var auxMeta = auxTimestamps[i - 1];
                imageSources.Add(new ImageCaptureSource
                {
                    Index = sec.Index,
                    Source = auxMeta.SourceLabel,
                    CapturedUtc = auxMeta.CapturedUtc
                });
                if (sec.Role == ImageRole.WinRe)
                {
                    capturedWinReIndex = sec.Index;
                }
            }
        }

        WinReManifest winReManifest = BuildOfflineWinReManifest(capturedWinReIndex, offlineOsMeta);
        BackupSource sourceMeta = BackupSharedPipeline.BuildBackupSourceMetadata(
            preflight.SourceDisk,
            preflight.SourceWindowsPartition,
            preflight.SourceEspPartition,
            preflight.SourceWinRePartition,
            offlineOsMeta);

        string producerVersion = typeof(OfflineBackupCoordinator).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+')[0]
            ?? "1.0.0";

        var manifest = new BackupManifest
        {
            SchemaVersion = BackupManifestSerializer.CurrentSchemaVersion,
            MinReaderVersion = BackupManifestSerializer.CurrentReaderVersion,
            BackupId = backupId,
            CreatedUtc = _timeProvider.GetUtcNow(),
            ProducerVersion = producerVersion,
            Engine = BackupEngineKind.Block,
            Source = sourceMeta,
            Capture = new BackupCapture
            {
                Method = CaptureMethod.Offline,
                CapturedUtc = winCapUtc,
                VssWriters = null,
                ExclusionPolicyVersion = WimExclusionPolicy.CurrentVersion,
                ImageSources = imageSources,
                SourceEncryption = SourceEncryptionState.NotEncrypted
            },
            Images = manifestImages,
            WinRe = winReManifest,
            Wim = null,
            BlockImage = new BlockImageManifest
            {
                FileSizeBytes = finalSbkBytes,
                Compression = blockResult.Compression,
                Sha256 = finalSbkSha256,
                SourcePartitionLengthBytes = blockResult.SourcePartitionLengthBytes,
                LogicalSectorSize = blockResult.LogicalSectorSize,
                BytesPerCluster = blockResult.BytesPerCluster,
                AllocatedPayloadBytes = blockResult.AllocatedPayloadBytes,
                ZeroedExcludeBytes = blockResult.ZeroedExcludeBytes,
                ChunkSizeBytes = blockResult.ChunkSizeBytes,
                ChunkCount = blockResult.ChunkCount
            }
        };

        ReportStage(progress, BackupWorkflowStage.WritingManifest, 97, "正在写入并回读离线备份清单…");
        await BackupSharedPipeline.WriteFlushAndReadBackManifestAsync(jsonPathInPartial, manifest, cancellationToken).ConfigureAwait(false);
        await WriteStepResultAsync(activeJournal, operationId, 4, "verify-and-write-block-manifest", cancellationToken).ConfigureAwait(false);

        await WriteStepIntentAsync(activeJournal, operationId, 5, "publish-and-verify-offline-backup", cancellationToken).ConfigureAwait(false);
        ReportStage(progress, BackupWorkflowStage.VerifyingPublishedBackup, 99, "正在发布并锁定复核备份完整性…");

        BackupFileIdentity publishedId = await _sharedPipeline.PublishAndVerifyDirectoryAfterHashingAsync(
            partialDir,
            sessionMarkerPath,
            staging.ExternalWorkspaceDirectory ?? staging.WimTempDirectory,
            staging.ExternalSessionMarkerPath,
            operationId,
            finalDir,
            hashedSbkIdentity,
            finalSbkSha256,
            cancellationToken).ConfigureAwait(false);

        markPublishedClean();

        await WriteStepResultAsync(activeJournal, operationId, 5, "publish-and-verify-offline-backup", cancellationToken).ConfigureAwait(false);
        await activeJournal.WriteEventAsync(new OperationJournalEntry
        {
            OperationId = operationId,
            TaskKind = OperationKind.BackupOffline,
            TimestampUtc = _timeProvider.GetUtcNow(),
            Kind = JournalEntryKind.OperationCompleted,
            Phase = OperationPhase.Completed,
            Message = $"Offline block backup {backupId:D} published and verified."
        }, CancellationToken.None).ConfigureAwait(false);
        await activeJournal.FlushAsync(CancellationToken.None).ConfigureAwait(false);

        ReportStage(progress, BackupWorkflowStage.Completed, 100, "离线整分区极速备份已完成并通过完整性核验。");

        return new OnlineBackupResult
        {
            BackupId = backupId,
            BackupDirectoryPath = finalDir,
            WimPath = Path.Combine(finalDir, stem + ".sbk"),
            ManifestPath = Path.Combine(finalDir, stem + ".json"),
            Manifest = manifest,
            BackupIdentity = publishedId,
            IsSamePhysicalDiskAsSource = preflight.IsSamePhysicalDiskAsSource,
            CapturedPlaintextFromUnlockedBitLocker = false,
            JournalLocation = activeJournal.Location
        };
    }

    public static void VerifyNotHibernatedOrFastStartupOrThrow(string mountedWindowsRootPath)
    {
        string hiberPath = Path.Combine(mountedWindowsRootPath.TrimEnd('\\') + "\\", "hiberfil.sys");

        Span<byte> sig = stackalloc byte[4];
        try
        {
            if (!ProtectedFileAccess.TryOpenReadBackupSemantics(
                    hiberPath,
                    denyConcurrentWriters: false,
                    out FileStream? fs,
                    out bool isReparsePoint,
                    out long fileLengthBytes,
                    out _))
            {
                return;
            }

            using (fs)
            {
                if (isReparsePoint)
                {
                    throw BackupSharedPipeline.CreateError(
                        SysBackErrorId.UnsupportedFile,
                        "离线系统根目录下的 hiberfil.sys 为异常重解析点，已停止离线备份。");
                }

                if (fileLengthBytes < 4)
                {
                    return;
                }

                fs.ReadExactly(sig);
            }
        }
        catch (SysBackException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.VolumeInUse,
                "无法读取离线系统分区的休眠状态文件（hiberfil.sys），无法确认系统是否已完全关机，已停止离线备份。",
                ex);
        }

        string ascii4 = Encoding.ASCII.GetString(sig);
        if (string.Equals(ascii4, "hibr", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ascii4, "wake", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ascii4, "rstr", StringComparison.OrdinalIgnoreCase))
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.VolumeInUse,
                "检测到该 Windows 系统处于“休眠”或“快速启动（混合关机）”未完全关机状态。直接离线备份休眠中的分区会导致恢复后文件系统损坏！请先拔下救援盘正常进入一次 Windows，按住键盘 Shift 键点击“关机”（或点击“重启”直接进入救援盘）后再执行离线备份。");
        }
    }

    private string ResolveMountedRoot(VolumeInfo vol, TemporaryVolumeMountManager mountMgr)
    {
        if (_volumeMountResolver is not null)
        {
            return _volumeMountResolver(vol);
        }

        return mountMgr.EnsureMounted(vol);
    }

    private string? SafeTryResolveMount(VolumeInfo vol, TemporaryVolumeMountManager mountMgr)
    {
        try
        {
            return ResolveMountedRoot(vol, mountMgr);
        }
        catch
        {
            return null;
        }
    }

    private bool TryMountFastInternalScratchVolumesBestEffort(
        DeviceSnapshot snapshot,
        BackupPreflightReport preflight,
        TemporaryVolumeMountManager mountMgr)
    {
        if (_volumeMountResolver is not null)
        {
            return false;
        }

        bool targetIsUsb = preflight.TargetVolume.DiskExtents.Any(ext =>
            BackupSharedPipeline.IsExternalOrUsbBackedDisk(snapshot.Disks.FirstOrDefault(d => d.DiskNumber == ext.DiskNumber)));
        if (!targetIsUsb)
        {
            return false;
        }

        bool mountedAny = false;
        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            if (vol.DriveLetter.HasValue ||
                vol.IsReadOnly ||
                vol.IsOffline ||
                vol.BitLockerState == BitLockerState.Locked ||
                vol.DiskExtents.Count != 1 ||
                (!string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(vol.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (vol.VolumeGuid == preflight.SourceWindowsVolume.VolumeGuid ||
                vol.VolumeGuid == preflight.SourceEspVolume?.VolumeGuid ||
                vol.VolumeGuid == preflight.SourceWinReVolume?.VolumeGuid ||
                vol.VolumeGuid == preflight.TargetVolume.VolumeGuid)
            {
                continue;
            }

            DiskInfo? hostDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == vol.DiskExtents[0].DiskNumber);
            if (hostDisk is null ||
                hostDisk.IsReadOnly ||
                hostDisk.IsOffline ||
                BackupSharedPipeline.IsExternalOrUsbBackedDisk(hostDisk) ||
                hostDisk.BusType is not (StorageBusType.Nvme or StorageBusType.Sata or StorageBusType.Sas or StorageBusType.Scsi or StorageBusType.Raid))
            {
                continue;
            }

            if (TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snapshot))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(SafeTryResolveMount(vol, mountMgr)))
            {
                mountedAny = true;
            }
        }

        return mountedAny;
    }

    private static bool IsWinPeSelfVolume(VolumeInfo vol) =>
        vol.DriveLetter is 'X' or 'x' ||
        vol.DiskExtents.Count == 0 ||
        vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeOfflineWindowsRoot(string rootPath)
    {
        string trimmed = rootPath.TrimEnd('\\') + "\\";
        return ProtectedFileAccess.FileExistsBackupSemantics(Path.Combine(trimmed, @"Windows\System32\config\SYSTEM")) &&
               ProtectedFileAccess.FileExistsBackupSemantics(Path.Combine(trimmed, @"Windows\System32\config\SOFTWARE")) &&
               ProtectedFileAccess.FileExistsBackupSemantics(Path.Combine(trimmed, @"Windows\System32\winload.efi"));
    }

    private static VolumeInfo? FindSingleExtentVolume(DeviceSnapshot snap, int diskNumber, PartitionInfo part) =>
        snap.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1 &&
            v.DiskExtents[0].DiskNumber == diskNumber &&
            (v.DiskExtents[0].PartitionNumber == part.PartitionNumber || v.DiskExtents[0].OffsetBytes == part.OffsetBytes));

    private static BootSourceKind BootSourceResolutionKindUnknown() => BootSourceKind.UnknownOrAmbiguous;

    private static WinReManifest BuildOfflineWinReManifest(int? separateIndex, SourceOsMetadata osMeta)
    {
        if (separateIndex is int idx)
        {
            return new WinReManifest
            {
                Kind = WinReKind.SeparateImage,
                ImageIndex = idx,
                ArchivePath = "Recovery/WindowsRE/winre.wim",
                WimSizeBytes = osMeta.SeparatePartitionWinReWimSizeBytes ?? (512L * 1024 * 1024)
            };
        }

        if (osMeta.InWindowsWinReWimSizeBytes is long inWinBytes and > 0)
        {
            return new WinReManifest
            {
                Kind = WinReKind.WindowsImage,
                ImageIndex = 1,
                ArchivePath = "Windows/System32/Recovery/Winre.wim",
                WimSizeBytes = inWinBytes
            };
        }

        return new WinReManifest
        {
            Kind = WinReKind.Absent,
            ImageIndex = null,
            ArchivePath = null,
            WimSizeBytes = null
        };
    }

    private static void ReportStage(IProgress<OnlineBackupProgress>? progress, BackupWorkflowStage stage, int? percent, string? item) =>
        progress?.Report(new OnlineBackupProgress { Stage = stage, Percent = percent, CurrentItem = item });

    private static async Task WriteStepIntentAsync(IOperationJournal journal, Guid opId, int order, string key, CancellationToken ct)
    {
        await journal.WriteIntentAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = OperationKind.BackupOffline,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.StepIntent,
            Phase = OperationPhase.Verified,
            StepOrder = order,
            StepKey = key,
            Message = $"Starting {key}."
        }, ct).ConfigureAwait(false);
        await journal.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteStepResultAsync(IOperationJournal journal, Guid opId, int order, string key, CancellationToken ct)
    {
        await journal.WriteResultAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = OperationKind.BackupOffline,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.StepResult,
            Phase = OperationPhase.Verified,
            StepOrder = order,
            StepKey = key,
            Message = $"Completed {key}."
        }, ct).ConfigureAwait(false);
        await journal.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
