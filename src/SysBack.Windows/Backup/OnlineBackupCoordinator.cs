using System.Reflection;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Windows.Backups;
using SysBack.Windows.Devices;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;
using SysBack.Windows.Snapshots;

namespace SysBack.Windows.Backup;

/// <summary>
/// Windows 端在线热备份协调器（PLAN.md §3.1、§3.3；TASKS.md T23）。
/// 串联单实例锁、防睡眠、预检、EFS 扫描、VSS 快照、多映像捕获追加、哈希、清单发布、完整读回校验与安全清理。
/// </summary>
public sealed class OnlineBackupCoordinator
{
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly ISnapshotProvider _snapshotProvider;
    private readonly IWimEngine _wimEngine;
    private readonly WindowsFileIdentityResolver _fileIdentityResolver;
    private readonly ISingleInstanceGuard _singleInstanceGuard;
    private readonly ISleepInhibitor _sleepInhibitor;
    private readonly IEfsScanner _efsScanner;
    private readonly ISourceSystemInspector _systemInspector;
    private readonly BackupSharedPipeline _sharedPipeline;
    private readonly TimeProvider _timeProvider;

    public OnlineBackupCoordinator(
        IDeviceEnumerator deviceEnumerator,
        ISnapshotProvider snapshotProvider,
        IWimEngine wimEngine,
        BackupRepository backupRepository,
        WindowsFileIdentityResolver fileIdentityResolver,
        ISingleInstanceGuard singleInstanceGuard,
        ISleepInhibitor sleepInhibitor,
        IEfsScanner efsScanner,
        ISourceSystemInspector systemInspector,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(deviceEnumerator);
        ArgumentNullException.ThrowIfNull(snapshotProvider);
        ArgumentNullException.ThrowIfNull(wimEngine);
        ArgumentNullException.ThrowIfNull(backupRepository);
        ArgumentNullException.ThrowIfNull(fileIdentityResolver);
        ArgumentNullException.ThrowIfNull(singleInstanceGuard);
        ArgumentNullException.ThrowIfNull(sleepInhibitor);
        ArgumentNullException.ThrowIfNull(efsScanner);
        ArgumentNullException.ThrowIfNull(systemInspector);

        _deviceEnumerator = deviceEnumerator;
        _snapshotProvider = snapshotProvider;
        _wimEngine = wimEngine;
        _fileIdentityResolver = fileIdentityResolver;
        _singleInstanceGuard = singleInstanceGuard;
        _sleepInhibitor = sleepInhibitor;
        _efsScanner = efsScanner;
        _systemInspector = systemInspector;
        _sharedPipeline = new BackupSharedPipeline(fileIdentityResolver, backupRepository);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static OnlineBackupCoordinator CreateDefault(string? vssNativeDllPath = null)
    {
        var wimEngine = WimgapiEngine.CreateDefault();
        var resolver = new WindowsFileIdentityResolver();
        var repo = new BackupRepository(wimEngine, resolver);
        var vss = new VssSnapshotProvider(new Win32VssNativeBackend(vssNativeDllPath));

        return new OnlineBackupCoordinator(
            new WindowsDeviceEnumerator(),
            vss,
            wimEngine,
            repo,
            resolver,
            new MutexSingleInstanceGuard(),
            new Win32ExecutionStateSleepInhibitor(),
            new FileSystemEfsScanner(),
            new WindowsSourceSystemInspector());
    }

    public BackupPreflightReport RunPreflight(
        OnlineBackupRequest request,
        CancellationToken cancellationToken = default) =>
        RunPreflightWithSnapshot(request, cancellationToken).Report;

    private (DeviceSnapshot Snapshot, BackupPreflightReport Report) RunPreflightWithSnapshot(
        OnlineBackupRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        DeviceSnapshot snapshot = _deviceEnumerator.Enumerate(cancellationToken);
        VolumeInfo activeWinVol = LocateActiveWindowsVolume(snapshot, _systemInspector.ActiveWindowsRootPath);

        DiskInfo? sourceDisk = FindSourceDisk(snapshot, activeWinVol);
        PartitionInfo? sourceWinPart = sourceDisk is not null && activeWinVol.DiskExtents.Count == 1
            ? sourceDisk.Partitions.FirstOrDefault(p =>
                p.PartitionNumber == activeWinVol.DiskExtents[0].PartitionNumber ||
                p.OffsetBytes == activeWinVol.DiskExtents[0].OffsetBytes)
            : null;
        PartitionInfo? winRePart = BackupSharedPipeline.SelectAssociatedWinRePartition(sourceDisk, sourceWinPart);
        VolumeInfo? winReVol = winRePart is not null
            ? snapshot.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Count == 1 &&
                v.DiskExtents[0].DiskNumber == activeWinVol.DiskExtents[0].DiskNumber &&
                (v.DiskExtents[0].PartitionNumber == winRePart.PartitionNumber || v.DiskExtents[0].OffsetBytes == winRePart.OffsetBytes))
            : null;

        SourceOsMetadata osMeta = _systemInspector.InspectSourceOs(
            _systemInspector.ActiveWindowsRootPath,
            winReVol?.VolumePath);

        BackupPreflightReport report = _sharedPipeline.EvaluatePreflight(
            snapshot,
            activeWinVol,
            request.TargetRootDirectory,
            request.IncludeEspImage,
            request.IncludeSeparateWinReImage,
            osMeta);

        return (snapshot, report);
    }

    public async Task<OnlineBackupResult> ExecuteAsync(
        OnlineBackupRequest request,
        IOperationJournal? journal = null,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using IDisposable singleInstanceLease = _singleInstanceGuard.TryAcquire()
            ?? throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VolumeInUse,
                Phase = OperationPhase.Verified,
                Advice = "当前已有另一个系统备份或磁盘操作正在进行。请等待其完成后再启动新的备份任务。",
                Detail = "Single-instance operation lock is already held."
            });

        using IDisposable sleepLease = _sleepInhibitor.AcquirePreventSleep();

        Guid operationId = Guid.NewGuid();
        Guid backupId = Guid.NewGuid();
        IOperationJournal activeJournal = journal ?? new InMemoryOperationJournal();

        string? partialDir = null;
        string? sessionMarkerPath = null;
        string? allocatedWimTempDir = null;
        string? externalWimTempMarker = null;

        try
        {
            ReportStage(progress, BackupWorkflowStage.Preflight, 0, "正在检查系统分区与备份目标磁盘…");
            (DeviceSnapshot preflightSnapshot, BackupPreflightReport preflight) = RunPreflightWithSnapshot(request, cancellationToken);

            if (preflight.IsSamePhysicalDiskAsSource && !request.AcknowledgeSamePhysicalDiskRisk)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.SourceConflict,
                    Phase = OperationPhase.Verified,
                    Advice = "备份目标分区与 Windows 位于同一块物理硬盘上；一旦这块硬盘整体损坏，系统和备份将同时丢失。建议改用独立外置硬盘，或在确认了解该风险后继续。",
                    Detail = "Target partition is on the same physical disk as source Windows without risk acknowledgement."
                });
            }

            if (!preflight.SpaceEstimate.IsSufficient)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.InsufficientSpace,
                    Phase = OperationPhase.Verified,
                    Advice = $"备份目标磁盘可用空间不足（需要至少 {FormatGiB(preflight.SpaceEstimate.TotalRequiredBytes)}，还差 {FormatGiB(preflight.SpaceEstimate.DeficitBytes)}）。请清理空间或更换更大容量的硬盘。",
                    Detail = $"Insufficient target space: required={preflight.SpaceEstimate.TotalRequiredBytes}, free={preflight.SpaceEstimate.TargetAvailableFreeBytes}, deficit={preflight.SpaceEstimate.DeficitBytes}."
                });
            }

            // Scan EFS BEFORE creating VSS snapshot (PLAN.md §3.3 step 1, TASKS.md T23)
            ReportStage(progress, BackupWorkflowStage.ScanningEfs, 5, "正在检查是否存在个人文件加密（EFS）…");
            BackupSharedPipeline.VerifyNoEfsFilesOrThrow(
                _efsScanner,
                _systemInspector.ActiveWindowsRootPath,
                cancellationToken);

            DateTimeOffset startedUtc = _timeProvider.GetUtcNow();
            await activeJournal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.BackupOnline,
                TimestampUtc = startedUtc,
                Kind = JournalEntryKind.OperationStarted,
                Phase = OperationPhase.Verified,
                Message = $"Online backup {backupId:D} started."
            }, cancellationToken).ConfigureAwait(false);

            using UsbTargetWriteCacheScope usbWriteCache = UsbTargetWriteCacheScope.TryEnableForTargetVolume(
                preflightSnapshot,
                preflight.SourceDisk.DiskNumber,
                preflight.TargetVolume);

            var allocated = BackupSharedPipeline.AllocateExclusivePartialDirectory(
                request.TargetRootDirectory,
                request.BackupNamePrefix,
                startedUtc,
                operationId);
            string finalDir = allocated.FinalBackupDirectory;
            partialDir = allocated.PartialDirectory;
            string stem = allocated.BackupStem;
            sessionMarkerPath = allocated.SessionMarkerPath;

            // Ensure journal path is NOT inside the .partial directory (§3.3 step 7)
            if (!string.IsNullOrWhiteSpace(activeJournal.Location))
            {
                string fullJournal = Path.GetFullPath(activeJournal.Location);
                if (fullJournal.StartsWith(partialDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.SourceConflict,
                        Phase = OperationPhase.Verified,
                        Advice = "操作日志文件不能存放在备份临时目录内。",
                        Detail = "Journal location cannot reside inside the '.partial' staging directory."
                    });
                }
            }

            string wimPathInPartial = Path.Combine(partialDir, stem + ".wim");
            string jsonPathInPartial = Path.Combine(partialDir, stem + ".json");
            WimStagingAllocation staging = BackupSharedPipeline.AllocateOptimalWimStagingPlan(
                preflightSnapshot,
                preflight,
                partialDir,
                stem,
                operationId);
            string activeCaptureWimPath = staging.CaptureWimPath;
            string wimTempDir = staging.WimTempDirectory;
            allocatedWimTempDir = staging.ExternalWorkspaceDirectory;
            externalWimTempMarker = staging.ExternalSessionMarkerPath;

            var manifestImages = new List<ManifestImage>(3);
            var imageSources = new List<ImageCaptureSource>(3);
            IReadOnlyList<VssWriterStatus> finalVssWriters;
            DateTimeOffset windowsCapturedUtc;
            SourceOsMetadata snapshotOsMeta;

            // Step 1: Create VSS copy snapshot & capture Windows strictly from snapshot (NEVER live volume!)
            ReportStage(progress, BackupWorkflowStage.CreatingSnapshot, 10, "正在创建系统卷影快照…");
            await WriteStepIntentAsync(activeJournal, operationId, 1, "capture-windows-vss", cancellationToken).ConfigureAwait(false);

            string winVolumeToSnap = preflight.SourceWindowsVolume.VolumePath
                ?? _systemInspector.ActiveWindowsRootPath;

            await using (ISnapshot snapshot = await _snapshotProvider.CreateSnapshotAsync(
                             new SnapshotRequest { VolumePath = winVolumeToSnap },
                             cancellationToken).ConfigureAwait(false))
            {
                if (!_systemInspector.IsSnapshotPathReadable(snapshot.DevicePath))
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.VssFailed,
                        Phase = OperationPhase.Failed,
                        Advice = "系统卷影快照路径不可用，为保证一致性已停止备份（不会直接读取正在运行的系统盘）。",
                        Detail = "VSS snapshot device path is unreadable immediately after creation."
                    });
                }

                windowsCapturedUtc = snapshot.CreatedUtc;
                snapshotOsMeta = _systemInspector.InspectSourceOs(
                    snapshot.DevicePath,
                    preflight.SourceWinReVolume?.VolumePath);

                ReportStage(progress, BackupWorkflowStage.CapturingWindows, 15, "正在建立全盘文件与去重索引…");
                long cachedWimBytes = 0;
                using var sizeSampleTimer = new Timer(_ =>
                {
                    try
                    {
                        var fi = new FileInfo(activeCaptureWimPath);
                        if (fi.Exists)
                        {
                            Volatile.Write(ref cachedWimBytes, fi.Length);
                        }
                    }
                    catch
                    {
                        // Ignore transient background stat error
                    }
                }, null, TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(2000));

                var winProgress = new ProgressAdapter(p =>
                {
                    if (!_systemInspector.IsSnapshotPathReadable(snapshot.DevicePath))
                    {
                        throw new SysBackException(new SysBackError
                        {
                            Id = SysBackErrorId.VssFailed,
                            Phase = OperationPhase.Failed,
                            Advice = "备份过程中系统卷影快照意外失效，操作已中止。",
                            Detail = "VSS snapshot became unreadable during WIM capture."
                        });
                    }

                    long writtenBytes = Volatile.Read(ref cachedWimBytes);
                    string? itemDetail = writtenBytes > 1024 * 1024
                        ? $"{p.CurrentPath} · 已写入 {FormatGiB(writtenBytes)}"
                        : p.CurrentPath;

                    int scaled = p.Percent is int pct ? 15 + (pct * 55 / 100) : 40;
                    ReportStage(progress, BackupWorkflowStage.CapturingWindows, scaled, itemDetail);
                });

                WimImageInfo winImg = await _wimEngine.CaptureImageAsync(
                    new WimCaptureRequest
                    {
                        SourceRootPath = snapshot.DevicePath,
                        WimPath = activeCaptureWimPath,
                        TemporaryPath = wimTempDir,
                        BackupId = backupId,
                        Role = ImageRole.Windows,
                        Compression = request.Compression
                    },
                    winProgress,
                    cancellationToken).ConfigureAwait(false);

                // Verify snapshot is still readable immediately after WIMCaptureImage finishes!
                if (!_systemInspector.IsSnapshotPathReadable(snapshot.DevicePath))
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.VssFailed,
                        Phase = OperationPhase.Failed,
                        Advice = "系统卷影快照在打包完成前失效，已丢弃不完整数据。",
                        Detail = "VSS snapshot became unreadable before BackupComplete."
                    });
                }

                ReportStage(progress, BackupWorkflowStage.CompletingSnapshot, 72, "正在核对系统写入器一致性状态…");
                finalVssWriters = await snapshot.CompleteAsync(cancellationToken).ConfigureAwait(false);

                long winUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceWindowsVolume);
                long winExpanded = Math.Max(winUsed, winImg.UncompressedSizeBytes ?? winUsed);
                manifestImages.Add(new ManifestImage
                {
                    Index = 1,
                    Role = ImageRole.Windows,
                    FileCount = checked((int)(winImg.FileCount ?? 0)),
                    SourceUsedBytes = winUsed,
                    ExpandedSizeUpperBoundBytes = winExpanded,
                    SourcePartitionGuid = preflight.SourceWindowsPartition.UniqueGuid
                        ?? throw BackupSharedPipeline.CreateError(SysBackErrorId.BackupInvalid, "源 Windows 分区缺少唯一 GUID。")
                });
                imageSources.Add(new ImageCaptureSource
                {
                    Index = 1,
                    Source = "vss-shadow",
                    CapturedUtc = windowsCapturedUtc
                });
            }

            await WriteStepResultAsync(activeJournal, operationId, 1, "capture-windows-vss", cancellationToken).ConfigureAwait(false);

            // Step 2: Optional ESP append (read directly from ESP volume GUID path, never silently omitted if requested!)
            if (request.IncludeEspImage)
            {
                if (preflight.SourceEspPartition is null ||
                    preflight.SourceEspVolume?.VolumePath is null ||
                    preflight.SourceEspPartition.UniqueGuid is null)
                {
                    throw BackupSharedPipeline.CreateError(
                        SysBackErrorId.WimFailed,
                        "已选择包含启动分区，但无法读取源磁盘上的启动分区卷路径。");
                }

                ReportStage(progress, BackupWorkflowStage.CapturingEsp, 75, "正在追加启动分区内容…");
                await WriteStepIntentAsync(activeJournal, operationId, 2, "append-esp-volume", cancellationToken).ConfigureAwait(false);

                DateTimeOffset espUtc = _timeProvider.GetUtcNow();
                WimImageInfo espImg = await _wimEngine.AppendImageAsync(
                    new WimAppendRequest
                    {
                        SourceRootPath = preflight.SourceEspVolume.VolumePath,
                        WimPath = activeCaptureWimPath,
                        TemporaryPath = wimTempDir,
                        BackupId = backupId,
                        Role = ImageRole.Esp
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                long espUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceEspVolume);
                long espExpanded = Math.Max(espUsed, espImg.UncompressedSizeBytes ?? espUsed);
                manifestImages.Add(new ManifestImage
                {
                    Index = espImg.Index,
                    Role = ImageRole.Esp,
                    FileCount = checked((int)(espImg.FileCount ?? 0)),
                    SourceUsedBytes = espUsed,
                    ExpandedSizeUpperBoundBytes = espExpanded,
                    SourcePartitionGuid = preflight.SourceEspPartition.UniqueGuid.Value
                });
                imageSources.Add(new ImageCaptureSource
                {
                    Index = espImg.Index,
                    Source = "volume-direct-esp",
                    CapturedUtc = espUtc
                });

                await WriteStepResultAsync(activeJournal, operationId, 2, "append-esp-volume", cancellationToken).ConfigureAwait(false);
            }

            // Step 3: Optional separate WinRE partition append (records actual sequential index, e.g. 2 when ESP omitted!)
            int? capturedSeparateWinReIndex = null;
            if (request.IncludeSeparateWinReImage && preflight.SourceWinRePartition is not null)
            {
                if (preflight.SourceWinReVolume?.VolumePath is null ||
                    preflight.SourceWinRePartition.UniqueGuid is null)
                {
                    throw BackupSharedPipeline.CreateError(
                        SysBackErrorId.WimFailed,
                        "已选择包含恢复环境分区，但无法读取源恢复分区卷路径。");
                }

                ReportStage(progress, BackupWorkflowStage.CapturingWinRe, 78, "正在追加 Windows 自带的恢复功能分区…");
                await WriteStepIntentAsync(activeJournal, operationId, 3, "append-winre-volume", cancellationToken).ConfigureAwait(false);

                DateTimeOffset winReUtc = _timeProvider.GetUtcNow();
                WimImageInfo winReImg = await _wimEngine.AppendImageAsync(
                    new WimAppendRequest
                    {
                        SourceRootPath = preflight.SourceWinReVolume.VolumePath,
                        WimPath = activeCaptureWimPath,
                        TemporaryPath = wimTempDir,
                        BackupId = backupId,
                        Role = ImageRole.WinRe
                    },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                capturedSeparateWinReIndex = winReImg.Index;
                long winReUsed = BackupSharedPipeline.CalculateVolumeUsedBytes(preflight.SourceWinReVolume);
                long winReExpanded = Math.Max(winReUsed, winReImg.UncompressedSizeBytes ?? winReUsed);
                manifestImages.Add(new ManifestImage
                {
                    Index = winReImg.Index,
                    Role = ImageRole.WinRe,
                    FileCount = checked((int)(winReImg.FileCount ?? 0)),
                    SourceUsedBytes = winReUsed,
                    ExpandedSizeUpperBoundBytes = winReExpanded,
                    SourcePartitionGuid = preflight.SourceWinRePartition.UniqueGuid.Value
                });
                imageSources.Add(new ImageCaptureSource
                {
                    Index = winReImg.Index,
                    Source = "volume-direct-winre",
                    CapturedUtc = winReUtc
                });

                await WriteStepResultAsync(activeJournal, operationId, 3, "append-winre-volume", cancellationToken).ConfigureAwait(false);
            }

            // Step 4: Reopen WIM to verify image indices, commit staged WIM / flush USB cache & compute full SHA-256, write & read-back JSON
            string hashStageMsg = staging.IsStagedOnFastLocalVolume
                ? "正在以大块顺序高速写入移动硬盘并同步计算校验值"
                : "正在校验备份文件数据摘要";
            ReportStage(progress, BackupWorkflowStage.HashingWim, 82, $"{hashStageMsg}…");
            await WriteStepIntentAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);

            WimInfo reopenedInfo = await _wimEngine.ReadInfoAsync(activeCaptureWimPath, cancellationToken).ConfigureAwait(false);
            if (reopenedInfo.Images.Count != manifestImages.Count)
            {
                throw BackupSharedPipeline.CreateError(
                    SysBackErrorId.BackupInvalid,
                    "重新打开 WIM 核对映像索引数量时发现不一致。");
            }

            if (!staging.IsStagedOnFastLocalVolume)
            {
                usbWriteCache.FlushTargetToPhysicalMediaBestEffort(wimPathInPartial);
            }

            var (wimBytes, wimSha256, hashedWimIdentity) =
                await _sharedPipeline.CommitStagedWimAndComputeSha256Async(
                    staging,
                    operationId,
                    pct => ReportStage(progress, BackupWorkflowStage.HashingWim, 82 + (pct * 14 / 100), $"{hashStageMsg}（{pct}%）…"),
                    cancellationToken).ConfigureAwait(false);

            if (staging.IsStagedOnFastLocalVolume)
            {
                allocatedWimTempDir = null;
                externalWimTempMarker = null;
                usbWriteCache.FlushTargetToPhysicalMediaBestEffort(wimPathInPartial);
            }

            WinReManifest winReManifest = BuildWinReManifest(
                capturedSeparateWinReIndex,
                snapshotOsMeta,
                manifestImages);

            BackupSource sourceMeta = BackupSharedPipeline.BuildBackupSourceMetadata(
                preflight.SourceDisk,
                preflight.SourceWindowsPartition,
                preflight.SourceEspPartition,
                preflight.SourceWinRePartition,
                snapshotOsMeta);

            string producerVersion = typeof(OnlineBackupCoordinator).Assembly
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
                    Method = CaptureMethod.Vss,
                    CapturedUtc = windowsCapturedUtc,
                    VssWriters = finalVssWriters,
                    ExclusionPolicyVersion = WimExclusionPolicy.CurrentVersion,
                    ImageSources = imageSources,
                    SourceEncryption = preflight.SourceEncryption
                },
                Images = manifestImages,
                WinRe = winReManifest,
                Wim = new WimManifest
                {
                    FileSizeBytes = wimBytes,
                    Compression = reopenedInfo.Compression,
                    Sha256 = wimSha256
                }
            };

            ReportStage(progress, BackupWorkflowStage.WritingManifest, 97, "正在写入并回读备份清单…");
            await BackupSharedPipeline.WriteFlushAndReadBackManifestAsync(
                jsonPathInPartial,
                manifest,
                cancellationToken).ConfigureAwait(false);

            await WriteStepResultAsync(activeJournal, operationId, 4, "hash-and-write-manifest", cancellationToken).ConfigureAwait(false);

            // Step 5: Atomic directory rename (.partial -> final) and fast handle-locked identity/metadata verification
            ReportStage(progress, BackupWorkflowStage.VerifyingPublishedBackup, 99, "正在执行最终发布与完整性复核…");
            await WriteStepIntentAsync(activeJournal, operationId, 5, "publish-and-verify-backup", cancellationToken).ConfigureAwait(false);

            BackupFileIdentity publishedIdentity = await _sharedPipeline.PublishAndVerifyDirectoryAfterHashingAsync(
                partialDir,
                sessionMarkerPath,
                staging.ExternalWorkspaceDirectory ?? wimTempDir,
                externalWimTempMarker,
                operationId,
                finalDir,
                hashedWimIdentity,
                wimSha256,
                cancellationToken).ConfigureAwait(false);

            // Partial directory was successfully renamed to finalDir
            partialDir = null;
            sessionMarkerPath = null;
            allocatedWimTempDir = null;
            externalWimTempMarker = null;

            await WriteStepResultAsync(activeJournal, operationId, 5, "publish-and-verify-backup", cancellationToken).ConfigureAwait(false);
            await activeJournal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.BackupOnline,
                TimestampUtc = _timeProvider.GetUtcNow(),
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.Completed,
                Message = $"Online backup {backupId:D} published and verified."
            }, cancellationToken).ConfigureAwait(false);
            await activeJournal.FlushAsync(cancellationToken).ConfigureAwait(false);

            ReportStage(progress, BackupWorkflowStage.Completed, 100, "系统备份已完成并通过完整性校验。");

            return new OnlineBackupResult
            {
                BackupId = backupId,
                BackupDirectoryPath = finalDir,
                WimPath = Path.Combine(finalDir, stem + ".wim"),
                ManifestPath = Path.Combine(finalDir, stem + ".json"),
                Manifest = manifest,
                BackupIdentity = publishedIdentity,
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
                    TaskKind = OperationKind.BackupOnline,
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
                // Ignore journal flush failure on unplugged target device
            }

            throw classified;
        }
    }

    private static VolumeInfo LocateActiveWindowsVolume(DeviceSnapshot snapshot, string activeRootPath)
    {
        char? letter = activeRootPath.Length >= 1 && char.IsAsciiLetter(activeRootPath[0])
            ? char.ToUpperInvariant(activeRootPath[0])
            : null;

        if (letter is char l)
        {
            VolumeInfo? byLetter = snapshot.Volumes.FirstOrDefault(v =>
                v.DriveLetter.HasValue && char.ToUpperInvariant(v.DriveLetter.Value) == l);
            if (byLetter is not null)
            {
                return byLetter;
            }
        }

        string normalized = activeRootPath.TrimEnd('\\') + @"\";
        return snapshot.Volumes.FirstOrDefault(v =>
                   v.MountPoints.Any(m => string.Equals(m.TrimEnd('\\') + @"\", normalized, StringComparison.OrdinalIgnoreCase)))
               ?? throw BackupSharedPipeline.CreateError(SysBackErrorId.DeviceIdentityChanged, "无法在当前枚举中定位正在运行的 Windows 系统卷。");
    }

    private static DiskInfo? FindSourceDisk(DeviceSnapshot snapshot, VolumeInfo winVol) =>
        winVol.DiskExtents.Count == 1
            ? snapshot.Disks.FirstOrDefault(d => d.DiskNumber == winVol.DiskExtents[0].DiskNumber)
            : null;

    private static WinReManifest BuildWinReManifest(
        int? separateWinReImageIndex,
        SourceOsMetadata osMeta,
        IReadOnlyList<ManifestImage> images)
    {
        if (separateWinReImageIndex is int sepIdx)
        {
            ManifestImage sepImg = images.First(i => i.Index == sepIdx);
            long wimSize = osMeta.SeparatePartitionWinReWimSizeBytes
                ?? Math.Min(sepImg.ExpandedSizeUpperBoundBytes, Math.Max(1, sepImg.SourceUsedBytes));
            if (wimSize > sepImg.ExpandedSizeUpperBoundBytes)
            {
                wimSize = sepImg.ExpandedSizeUpperBoundBytes;
            }

            if (wimSize > 0)
            {
                return new WinReManifest
                {
                    Kind = WinReKind.SeparateImage,
                    ImageIndex = sepIdx,
                    ArchivePath = @"Recovery\WindowsRE\winre.wim",
                    WimSizeBytes = wimSize
                };
            }
        }

        if (osMeta.InWindowsWinReWimSizeBytes is long inWinSize and > 0 &&
            inWinSize <= images[0].ExpandedSizeUpperBoundBytes)
        {
            return new WinReManifest
            {
                Kind = WinReKind.WindowsImage,
                ImageIndex = 1,
                ArchivePath = @"Windows\System32\Recovery\Winre.wim",
                WimSizeBytes = inWinSize
            };
        }

        return new WinReManifest { Kind = WinReKind.Absent };
    }

    private Task WriteStepIntentAsync(IOperationJournal journal, Guid opId, int order, string key, CancellationToken ct) =>
        journal.WriteIntentAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = OperationKind.BackupOnline,
            TimestampUtc = _timeProvider.GetUtcNow(),
            Kind = JournalEntryKind.StepIntent,
            Phase = OperationPhase.WriteStarted,
            StepOrder = order,
            StepKey = key
        }, ct);

    private Task WriteStepResultAsync(IOperationJournal journal, Guid opId, int order, string key, CancellationToken ct) =>
        journal.WriteResultAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = OperationKind.BackupOnline,
            TimestampUtc = _timeProvider.GetUtcNow(),
            Kind = JournalEntryKind.StepResult,
            Phase = OperationPhase.WriteStarted,
            StepOrder = order,
            StepKey = key
        }, ct);

    private static void ReportStage(
        IProgress<OnlineBackupProgress>? progress,
        BackupWorkflowStage stage,
        int? percent,
        string? item)
    {
        progress?.Report(new OnlineBackupProgress
        {
            Stage = stage,
            Percent = percent,
            CurrentItem = item
        });
    }

    private static string FormatGiB(long bytes) =>
        $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";

    private sealed class ProgressAdapter(Action<WimProgress> onReport) : IProgress<WimProgress>
    {
        public void Report(WimProgress value) => onReport(value);
    }
}
