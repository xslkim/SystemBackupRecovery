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
        Func<VolumeInfo, string>? volumeMountResolver = null)
    {
        ArgumentNullException.ThrowIfNull(deviceEnumerator);
        ArgumentNullException.ThrowIfNull(wimEngine);
        ArgumentNullException.ThrowIfNull(sharedPipeline);

        _deviceEnumerator = deviceEnumerator;
        _wimEngine = wimEngine;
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
        var resolver = new WindowsFileIdentityResolver();
        var repo = new BackupRepository(wim, resolver);
        var shared = new BackupSharedPipeline(resolver, repo);
        return new OfflineBackupCoordinator(enumerator, wim, shared);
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
            if (bootSource.Kind == BootSourceKind.PhysicalDisk && bootSource.BootDiskNumber == disk.DiskNumber)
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
                        WindowsBuild = osMeta.WindowsBuild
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

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReportStage(progress, BackupWorkflowStage.Preflight, 4, "正在核查离线 Windows 分区状态与关机完整性…");

            DeviceSnapshot snapshot = _deviceEnumerator.Enumerate(cancellationToken);

            if (request.BootSource.Kind == BootSourceKind.PhysicalDisk &&
                request.BootSource.BootDiskNumber == request.SourceDiskNumber)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.BootDiskConflict,
                    "不能将当前正在运行的救援 U 盘自身作为离线系统备份来源。");
            }

            DiskInfo sourceDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == request.SourceDiskNumber)
                ?? throw BackupSharedPipeline.CreateError(SysBackErrorId.DeviceIdentityChanged, "未找到指定的离线系统物理硬盘。");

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
            PartitionInfo? winRePart = sourceDisk.Partitions.FirstOrDefault(p => p.TypeGuid == BackupSharedPipeline.WinRePartitionTypeGuid);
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

            // 5. EFS pre-scan on offline Windows volume before capture
            ReportStage(progress, BackupWorkflowStage.ScanningEfs, 10, "正在检查离线系统分区中是否存在单文件加密（EFS）…");
            BackupSharedPipeline.VerifyNoEfsFilesOrThrow(_efsScanner, mountedWinRoot, cancellationToken);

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
                Message = $"Starting offline backup {backupId:D} of disk {sourceDisk.DiskNumber}."
            }, cancellationToken).ConfigureAwait(false);

            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            (string finalDir, string allocPartialDir, string stem, string marker) =
                BackupSharedPipeline.AllocateExclusivePartialDirectory(
                    request.TargetRootDirectory,
                    request.BackupNamePrefix,
                    nowUtc,
                    operationId);

            partialDir = allocPartialDir;
            sessionMarkerPath = marker;
            string wimPathInPartial = Path.Combine(partialDir, stem + ".wim");
            string jsonPathInPartial = Path.Combine(partialDir, stem + ".json");
            string wimTempDir = Path.Combine(partialDir, ".wimtemp");
            Directory.CreateDirectory(wimTempDir);

            var manifestImages = new List<ManifestImage>();
            var imageSources = new List<ImageCaptureSource>();

            // Step 1: Capture offline Windows volume directly
            await WriteStepIntentAsync(activeJournal, operationId, 1, "capture-windows-offline", cancellationToken).ConfigureAwait(false);
            ReportStage(progress, BackupWorkflowStage.CapturingWindows, 15, "正在打包离线 Windows 系统分区…");
            DateTimeOffset winCapUtc = _timeProvider.GetUtcNow();

            long lastOfflineSizeTick = 0;
            long cachedOfflineWimBytes = 0;
            var winProg = new SynchronousProgress<WimProgress>(p =>
            {
                long now = Environment.TickCount64;
                if (now - lastOfflineSizeTick >= 600)
                {
                    lastOfflineSizeTick = now;
                    try
                    {
                        cachedOfflineWimBytes = File.Exists(wimPathInPartial) ? new FileInfo(wimPathInPartial).Length : 0;
                    }
                    catch
                    {
                        // Ignore transient stat error
                    }
                }

                string? detail = cachedOfflineWimBytes > 1024 * 1024
                    ? $"{p.CurrentPath} · 已写入 {(cachedOfflineWimBytes / (1024.0 * 1024.0 * 1024.0)):F2} GB"
                    : p.CurrentPath;

                int scaled = p.Percent is int pct ? 15 + (pct * 58 / 100) : 45;
                ReportStage(progress, BackupWorkflowStage.CapturingWindows, scaled, detail);
            });

            WimImageInfo winImg = await _wimEngine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = mountedWinRoot,
                WimPath = wimPathInPartial,
                TemporaryPath = wimTempDir,
                BackupId = backupId,
                Role = ImageRole.Windows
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
                    WimPath = wimPathInPartial,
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
                    WimPath = wimPathInPartial,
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

            // Step 4: Reopen WIM, compute full SHA-256, write & read-back manifest marked CaptureMethod.Offline!
            await WriteStepIntentAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);
            ReportStage(progress, BackupWorkflowStage.HashingWim, 83, "正在计算离线备份文件完整性校验值…");

            WimInfo reopened = await _wimEngine.ReadInfoAsync(wimPathInPartial, cancellationToken).ConfigureAwait(false);
            if (reopened.Images.Count != manifestImages.Count)
            {
                throw BackupSharedPipeline.CreateError(SysBackErrorId.BackupInvalid, "重新打开离线备份 WIM 时映像数量不一致。");
            }

            (long wimBytes, string wimSha256) = await BackupSharedPipeline.ComputeWimSizeAndSha256Async(
                wimPathInPartial,
                pct => ReportStage(progress, BackupWorkflowStage.HashingWim, 83 + (pct * 11 / 100), "正在完整读取并核对备份文件…"),
                cancellationToken).ConfigureAwait(false);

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
                    Compression = WimCompression.Lzx,
                    Sha256 = wimSha256
                }
            };

            ReportStage(progress, BackupWorkflowStage.WritingManifest, 95, "正在写入并回读离线备份清单…");
            await BackupSharedPipeline.WriteFlushAndReadBackManifestAsync(jsonPathInPartial, manifest, cancellationToken).ConfigureAwait(false);
            await WriteStepResultAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);

            // Step 5: Atomic publish & full handle-locked verification
            await WriteStepIntentAsync(activeJournal, operationId, 5, "publish-and-verify-offline-backup", cancellationToken).ConfigureAwait(false);
            ReportStage(progress, BackupWorkflowStage.VerifyingPublishedBackup, 97, "正在发布并执行完整回读核验…");

            BackupFileIdentity publishedId = await _sharedPipeline.PublishAndVerifyDirectoryAsync(
                partialDir,
                sessionMarkerPath,
                wimTempDir,
                finalDir,
                cancellationToken).ConfigureAwait(false);

            partialDir = null;
            sessionMarkerPath = null;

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

    public static void VerifyNotHibernatedOrFastStartupOrThrow(string mountedWindowsRootPath)
    {
        string hiberPath = Path.Combine(mountedWindowsRootPath.TrimEnd('\\') + "\\", "hiberfil.sys");
        if (!File.Exists(hiberPath))
        {
            return;
        }

        var fi = new FileInfo(hiberPath);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw BackupSharedPipeline.CreateError(
                SysBackErrorId.UnsupportedFile,
                "离线系统根目录下的 hiberfil.sys 为异常重解析点，已停止离线备份。");
        }

        if (fi.Length < 4)
        {
            return;
        }

        Span<byte> sig = stackalloc byte[4];
        try
        {
            using var fs = new FileStream(hiberPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.ReadExactly(sig);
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
            string.Equals(ascii4, "wake", StringComparison.OrdinalIgnoreCase))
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

    private static bool IsWinPeSelfVolume(VolumeInfo vol) =>
        vol.DriveLetter is 'X' or 'x' ||
        vol.DiskExtents.Count == 0 ||
        vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeOfflineWindowsRoot(string rootPath)
    {
        string trimmed = rootPath.TrimEnd('\\') + "\\";
        return File.Exists(Path.Combine(trimmed, @"Windows\System32\config\SYSTEM")) &&
               File.Exists(Path.Combine(trimmed, @"Windows\System32\config\SOFTWARE")) &&
               File.Exists(Path.Combine(trimmed, @"Windows\System32\winload.efi"));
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
