using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.RE.Shell;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Boot;
using SysBack.Windows.Devices;
using SysBack.Windows.Diagnostics;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;
using SysBack.Windows.OfflineBackup;
using SysBack.Windows.Restore;
using SysBack.Windows.Storage;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Services;

/// <summary>
/// WinPE 救援端生产后端实现（PLAN.md §3.4、§5.1–§5.7、§9.3；TASKS.md T44）。
/// 严格不引用任何 VSS 组件；统一桥接备份发现/完整校验、恢复协调器、离线备份、独立启动修复与脱敏诊断导出。
/// </summary>
public sealed class WindowsReBackend : IRecoveryWriteBackend, IReToolsBackend
{
    private static readonly JsonSerializerOptions JournalLineOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly WindowsReShellWorkspace _workspace;
    private readonly WindowsDeviceEnumerator _deviceEnumerator = new();
    private readonly WimgapiEngine _wimEngine;
    private readonly SbkPartitionBlockEngine _blockEngine;
    private readonly WindowsFileIdentityResolver _identityResolver = new();
    private readonly BackupRepository _backupRepository;
    private readonly OfflineBackupCoordinator _offlineBackupCoordinator;
    private readonly List<OperationJournalEntry> _sessionDiagnosticEntries = [];
    private SysBackError? _lastRecordedError;

    public WindowsReBackend(WindowsReShellWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _wimEngine = WimgapiEngine.CreateDefault();
        _blockEngine = SbkPartitionBlockEngine.CreateDefault();
        _backupRepository = new BackupRepository(_wimEngine, _identityResolver, _blockEngine);
        var sharedPipeline = new BackupSharedPipeline(_identityResolver, _backupRepository);
        _offlineBackupCoordinator = new OfflineBackupCoordinator(_deviceEnumerator, _wimEngine, sharedPipeline, blockEngine: _blockEngine);
    }

    public DeviceSnapshot ProbeLiveDevicesWithoutMutatingSession() => _deviceEnumerator.Enumerate();

    public InterruptedRestoreRecord? InspectLastInterruptedRestore()
    {
        try
        {
            DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
            var candidateFiles = new List<FileInfo>();

            foreach (VolumeInfo vol in snap.Volumes)
            {
                if (vol.IsOffline || vol.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(vol.FileSystem))
                {
                    continue;
                }

                if (vol.DriveLetter is 'X' or 'x' || TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snap))
                {
                    continue;
                }

                try
                {
                    string root = _workspace.MountManager.EnsureMounted(vol);
                    string logsDir = Path.Combine(root, "SysBackLogs");
                    if (Directory.Exists(logsDir))
                    {
                        foreach (string f in Directory.EnumerateFiles(logsDir, "*.jsonl", SearchOption.TopDirectoryOnly))
                        {
                            candidateFiles.Add(new FileInfo(f));
                        }
                    }
                }
                catch
                {
                    // Skip unreadable volume
                }
            }

            foreach (FileInfo logFile in candidateFiles.OrderByDescending(f => f.LastWriteTimeUtc))
            {
                string? activeLoc = _workspace.Journal.Location;
                if (!string.IsNullOrWhiteSpace(activeLoc) &&
                    string.Equals(Path.GetFullPath(logFile.FullName), Path.GetFullPath(activeLoc), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<OperationJournalEntry> entries = ParseJournalLinesSafe(logFile.FullName);
                InterruptedRestoreRecord? interrupted = RestoreJournalRecoveryInspector.TryInspectLastInterruptedRestore(entries);
                if (interrupted is not null)
                {
                    return interrupted;
                }
            }
        }
        catch
        {
            // Never block rescue startup on old log inspection failure
        }

        return null;
    }

    public ReBackupDiscoverySnapshot DiscoverBackups(IReadOnlyList<string>? extraDirectories = null)
    {
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: true);
        var validItems = new List<ReDiscoveredBackupItem>();
        var allLocations = new List<DetectedBackupLocation>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rootsToScan = new List<(string CatalogDir, VolumeInfo Volume, DiskInfo Disk)>();

        foreach (VolumeInfo vol in snap.Volumes)
        {
            if (vol.IsOffline || vol.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(vol.FileSystem))
            {
                continue;
            }

            if (vol.DriveLetter is 'X' or 'x' || TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snap))
            {
                continue;
            }

            if (vol.DiskExtents.Count != 1)
            {
                continue;
            }

            DiskInfo? hostDisk = snap.Disks.FirstOrDefault(d => d.DiskNumber == vol.DiskExtents[0].DiskNumber);
            if (hostDisk is null)
            {
                continue;
            }

            try
            {
                string mountedRoot = _workspace.MountManager.EnsureMounted(vol);
                string defaultCatalog = Path.Combine(mountedRoot, "SysBack");
                if (Directory.Exists(defaultCatalog))
                {
                    rootsToScan.Add((defaultCatalog, vol, hostDisk));
                }

                if (extraDirectories is not null)
                {
                    foreach (string extra in extraDirectories.Where(p => !string.IsNullOrWhiteSpace(p)))
                    {
                        string fullExtra = Path.GetFullPath(extra);
                        if (fullExtra.StartsWith(mountedRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(fullExtra))
                        {
                            rootsToScan.Add((fullExtra, vol, hostDisk));
                        }
                    }
                }
            }
            catch
            {
                // Ignore unmountable volume
            }
        }

        foreach ((string catalogOrPairDir, VolumeInfo vol, DiskInfo disk) in rootsToScan)
        {
            var volRange = new ByteRange(vol.DiskExtents[0].OffsetBytes, vol.DiskExtents[0].LengthBytes);
            string diskModel = string.IsNullOrWhiteSpace(disk.Model) ? $"硬盘 #{disk.DiskNumber}" : disk.Model;

            // Check if the directory itself is a single backup folder
            TryAddSingleBackupDirectory(catalogOrPairDir, disk.DiskNumber, diskModel, volRange, seenDirs, validItems, allLocations);

            // Also scan catalog subdirectories
            try
            {
                BackupCatalogScanResult scan = _backupRepository.ScanDirectory(catalogOrPairDir);
                foreach (BackupListEntry entry in scan.ValidCandidates)
                {
                    string norm = Path.GetFullPath(entry.DirectoryPath).TrimEnd('\\');
                    if (seenDirs.Add(norm))
                    {
                        validItems.Add(new ReDiscoveredBackupItem(
                            DirectoryPath: entry.DirectoryPath,
                            Manifest: entry.Manifest,
                            HostDiskNumber: disk.DiskNumber,
                            HostDiskDisplayModel: diskModel,
                            HostVolumeRange: volRange));
                    }

                    allLocations.Add(new DetectedBackupLocation
                    {
                        DiskNumber = disk.DiskNumber,
                        VolumeRange = volRange,
                        BackupId = entry.Manifest.BackupId,
                        IsSuspectedResidual = false
                    });
                }

                if (scan.InvalidEntries.Count > 0 || scan.IgnoredPartialDirectories.Count > 0)
                {
                    allLocations.Add(new DetectedBackupLocation
                    {
                        DiskNumber = disk.DiskNumber,
                        VolumeRange = volRange,
                        BackupId = Guid.Empty,
                        IsSuspectedResidual = true
                    });
                }
            }
            catch
            {
                // Continue scanning remaining roots
            }
        }

        validItems.Sort((a, b) => b.Manifest.CreatedUtc.CompareTo(a.Manifest.CreatedUtc));
        return new ReBackupDiscoverySnapshot(validItems, allLocations);
    }

    public async Task<IReVerifiedBackupLease> VerifyBackupFullAsync(
        ReDiscoveredBackupItem item,
        IProgress<int>? percentProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        var adapter = percentProgress is null
            ? null
            : new Progress<BackupVerificationProgress>(p => percentProgress.Report(p.Percent));

        VerifiedBackup verified = await _backupRepository.VerifyFullAsync(
            item.DirectoryPath,
            adapter,
            cancellationToken).ConfigureAwait(false);

        var activeLoc = new DetectedBackupLocation
        {
            DiskNumber = item.HostDiskNumber,
            VolumeRange = item.HostVolumeRange,
            BackupId = verified.Manifest.BackupId,
            IsSuspectedResidual = false
        };

        return new WindowsVerifiedBackupLease(verified, activeLoc);
    }

    public ReAuxiliaryWorkspaceInfo? ResolveOutOfScopeAuxiliaryWorkspace(
        DeviceSnapshot snapshot,
        int targetDiskNumber,
        ByteRange? modeAWinRange,
        ByteRange? modeAEspRange)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            if (vol.IsReadOnly || vol.IsOffline || vol.BitLockerState == BitLockerState.Locked || vol.DiskExtents.Count != 1)
            {
                continue;
            }

            if (vol.DriveLetter is 'X' or 'x' || TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snapshot))
            {
                continue;
            }

            bool supportedFs = string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(vol.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(vol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase);
            if (!supportedFs)
            {
                continue;
            }

            int volDisk = vol.DiskExtents[0].DiskNumber;
            var volRange = new ByteRange(vol.DiskExtents[0].OffsetBytes, vol.DiskExtents[0].LengthBytes);

            if (modeAWinRange is ByteRange winR && modeAEspRange is ByteRange espR)
            {
                if (volDisk == targetDiskNumber && (RangesOverlap(volRange, winR) || RangesOverlap(volRange, espR)))
                {
                    continue;
                }
            }
            else
            {
                // Mode B whole-disk clear requires auxiliary workspace on a different physical disk
                if (volDisk == targetDiskNumber)
                {
                    continue;
                }
            }

            if (vol.FreeBytes is long free && free < 128L * 1024 * 1024)
            {
                continue;
            }

            try
            {
                string root = _workspace.MountManager.EnsureMounted(vol);
                if (Directory.Exists(Path.Combine(root, @"Windows\System32\config")))
                {
                    continue;
                }

                string wsDir = Path.Combine(root, "SysBackLogs", "Workspace");
                Directory.CreateDirectory(wsDir);
                return new ReAuxiliaryWorkspaceInfo(volDisk, volRange, wsDir);
            }
            catch
            {
                // Try next volume
            }
        }

        return null;
    }

    public ReusedEspRequest? InspectExistingEspForReuse(
        int diskNumber,
        PartitionInfo espPartition,
        VolumeInfo espVolume)
    {
        ArgumentNullException.ThrowIfNull(espPartition);
        ArgumentNullException.ThrowIfNull(espVolume);

        try
        {
            var binder = new Win32RestoreTargetVolumeBinder();
            using IDisposableRestoreVolumeLease lease = binder.MountExistingEspReadOnlyForArchive(
                diskNumber,
                new ByteRange(espPartition.OffsetBytes, espPartition.LengthBytes));

            var bootSizes = new List<long>();
            foreach (FileInfo fi in new DirectoryInfo(lease.RootDirectoryPath).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                bootSizes.Add(fi.Length);
            }

            if (bootSizes.Count == 0)
            {
                bootSizes.Add(3_000_000);
            }

            DriveInfo di = new(lease.RootDirectoryPath);
            DiskInfo? disk = _workspace.GetLatestDevices(forceRescan: false).Disks.FirstOrDefault(d => d.DiskNumber == diskNumber);
            return new ReusedEspRequest
            {
                LogicalSectorSize = disk?.LogicalSectorSize ?? 512,
                ClusterSizeBytes = 4096,
                AvailableFreeBytes = di.AvailableFreeSpace,
                IsFileSystemHealthy = true,
                IncomingBootFileSizes = bootSizes
            };
        }
        catch
        {
            if (espVolume.FreeBytes is long free)
            {
                DiskInfo? disk = _workspace.GetLatestDevices(forceRescan: false).Disks.FirstOrDefault(d => d.DiskNumber == diskNumber);
                return new ReusedEspRequest
                {
                    LogicalSectorSize = disk?.LogicalSectorSize ?? 512,
                    ClusterSizeBytes = 4096,
                    AvailableFreeBytes = free,
                    IsFileSystemHealthy = true,
                    IncomingBootFileSizes = [3_000_000, 1_500_000]
                };
            }

            return null;
        }
    }

    public async Task<RestoreExecutionResult> ExecuteConfirmedRestoreAsync(
        IReVerifiedBackupLease verifiedLease,
        OperationPlan plan,
        Confirmation confirmation,
        DeviceSnapshot confirmedSnapshot,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (verifiedLease is not WindowsVerifiedBackupLease realLease)
        {
            throw new ArgumentException("Expected a WindowsVerifiedBackupLease produced by WindowsReBackend.", nameof(verifiedLease));
        }

        int targetDisk = plan.Steps[0].Target.DiskNumber;
        ByteRange? modeAWin = plan.Kind == OperationKind.RestoreModeA
            ? plan.Steps.FirstOrDefault(s => s.StepKey == "apply-windows-image")?.WriteRange
            : null;
        ByteRange? modeAEsp = plan.Kind == OperationKind.RestoreModeA
            ? plan.Steps.FirstOrDefault(s => s.StepKey == "rebuild-uefi-boot")?.WriteRange
            : null;

        ReAuxiliaryWorkspaceInfo? aux = ResolveOutOfScopeAuxiliaryWorkspace(confirmedSnapshot, targetDisk, modeAWin, modeAEsp)
            ?? throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.SourceConflict,
                Phase = OperationPhase.Verified,
                Detail = "No writable out-of-scope workspace volume is available for ESP archival and temporary files."
            });

        var contextProvider = new DelegateStorageConfirmationContextProvider(() =>
            (confirmedSnapshot, new ConfirmedSourceIdentity.Backup(realLease.Verified.BackupIdentity)));

        var storageBackend = new WmiWin32StorageExecutionBackend(_deviceEnumerator);
        var storageExecutor = new WindowsStorageExecutor(storageBackend, contextProvider, _workspace.Journal);
        var coordinator = new RestoreCoordinator(storageExecutor, _wimEngine, blockEngine: _blockEngine);

        try
        {
            return await coordinator.ExecuteRestoreAsync(
                new RestoreExecutionRequest
                {
                    VerifiedBackup = realLease.Verified,
                    Plan = plan,
                    Confirmation = confirmation,
                    ConfirmedSnapshot = confirmedSnapshot,
                    OutOfScopeWorkspaceDirectory = aux.WorkspaceDirectoryPath
                },
                _workspace.Journal,
                progress,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RestoreExecutionException rex)
        {
            _lastRecordedError = rex.Error;
            throw;
        }
        catch (SysBackException sex)
        {
            _lastRecordedError = sex.Error;
            throw;
        }
    }

    public IReadOnlyList<OfflineWindowsInstallationCandidate> DiscoverOfflineInstallations() =>
        _offlineBackupCoordinator.DiscoverOfflineWindowsInstallations(_workspace.StartupReport.BootSource);

    public Task<OnlineBackupResult> ExecuteOfflineBackupAsync(
        OfflineBackupRequest request,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(
            () => _offlineBackupCoordinator.ExecuteOfflineBackupAsync(request, _workspace.Journal, progress, cancellationToken),
            cancellationToken);

    public Task<BootRepairExecutionSummary> ExecuteConfirmedBootRepairAsync(
        OperationPlan plan,
        Confirmation confirmation,
        DeviceSnapshot confirmedSnapshot,
        int targetDiskNumber,
        Guid windowsPartitionGuid,
        Guid espPartitionGuid,
        IProgress<string>? stageProgress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            DiskInfo confirmedDisk = confirmedSnapshot.Disks.FirstOrDefault(d => d.DiskNumber == targetDiskNumber)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Detail = $"Target disk {targetDiskNumber} missing from confirmed snapshot."
                });

            PartitionInfo confirmedWinPart = confirmedDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == windowsPartitionGuid)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BootRepairRequired,
                    Phase = OperationPhase.Verified,
                    Detail = "Target Windows partition was not found in confirmed snapshot."
                });

            var confirmedWinRange = new ByteRange(confirmedWinPart.OffsetBytes, confirmedWinPart.LengthBytes);
            VolumeInfo? confirmedWinVol = RePlanningHelper.FindSingleExtentVolume(confirmedSnapshot, targetDiskNumber, confirmedWinPart);

            // 1. Validate UI confirmation against active session snapshot (detects any hot-plug, driver load, or UI rescan)
            DeviceSnapshot sessionSnapshot = _workspace.GetLatestDevices(forceRescan: false);
            ConfirmationManager.ValidateForExecution(
                plan,
                confirmation,
                sessionSnapshot,
                new ConfirmedSourceIdentity.ExistingWindowsInstallation(
                    targetDiskNumber,
                    confirmedWinRange,
                    windowsPartitionGuid,
                    confirmedWinVol?.VolumeGuid));

            // 2. Independently re-enumerate live hardware right before write and verify disk identity + initial layout digest match!
            DeviceSnapshot liveSnapshot = _deviceEnumerator.Enumerate(cancellationToken);
            DiskInfo disk = liveSnapshot.Disks.FirstOrDefault(d => d.DiskNumber == targetDiskNumber)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Detail = $"Target disk {targetDiskNumber} disappeared before boot repair."
                });

            string liveLayoutDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(liveSnapshot, targetDiskNumber);
            if (!string.Equals(liveLayoutDigest, confirmation.InitialLayoutDigest, StringComparison.Ordinal) ||
                !string.Equals(disk.UniqueId, confirmedDisk.UniqueId, StringComparison.OrdinalIgnoreCase) ||
                disk.DiskGuid != confirmedDisk.DiskGuid)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Detail = "Live target disk identity or partition layout changed after confirmation."
                });
            }

            PartitionInfo winPart = disk.Partitions.FirstOrDefault(p => p.UniqueGuid == windowsPartitionGuid)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BootRepairRequired,
                    Phase = OperationPhase.Verified,
                    Detail = "Target Windows partition was not found."
                });

            PartitionInfo espPart = disk.Partitions.FirstOrDefault(p => p.UniqueGuid == espPartitionGuid)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BootRepairRequired,
                    Phase = OperationPhase.Verified,
                    Detail = "Target ESP partition was not found."
                });

            var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
            var espRange = new ByteRange(espPart.OffsetBytes, espPart.LengthBytes);

            ReAuxiliaryWorkspaceInfo aux = ResolveOutOfScopeAuxiliaryWorkspace(liveSnapshot, targetDiskNumber, winRange, espRange)
                ?? throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.SourceConflict,
                    Phase = OperationPhase.Verified,
                    Detail = "No writable out-of-scope workspace volume is available to archive existing ESP files."
                });

            Guid opId = Guid.NewGuid();
            string repairWorkDir = Path.Combine(
                aux.WorkspaceDirectoryPath,
                $"boot-repair-{DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{opId.ToString("N")[..8]}");
            Directory.CreateDirectory(repairWorkDir);

            var binder = new Win32RestoreTargetVolumeBinder();
            using BoundRestoreVolumesSession bound = binder.BindAndMountFormattedTargets(
                targetDiskNumber,
                espRange,
                winRange,
                winReRange: null);

            // Step 1: Archive existing ESP before modifying boot files
            stageProgress?.Report("正在备份原启动分区文件并核对完整性…");
            await WriteBootStepIntentAsync(opId, 1, "archive-existing-esp", OperationPhase.WriteStarted, cancellationToken).ConfigureAwait(false);
            var espArchiver = new EspArchiver();
            EspArchiveResult espArchive = espArchiver.ArchiveAndVerifyEsp(
                bound.EspRootPath,
                Path.Combine(repairWorkDir, "esp-archive"));
            await WriteBootStepResultAsync(opId, 1, "archive-existing-esp", OperationPhase.WriteStarted, cancellationToken).ConfigureAwait(false);

            // Step 2: Verify or repair offline SYSTEM\MountedDevices & compatibility junctions
            stageProgress?.Report("正在核对目标 Windows 系统盘符记录…");
            await WriteBootStepIntentAsync(opId, 2, "verify-mounted-devices", OperationPhase.WindowsApplied, cancellationToken).ConfigureAwait(false);
            var mountedService = new OfflineMountedDevicesService();
            char expectedDrive = mountedService.TryReadOfflineWindowsDriveLetter(bound.WindowsRootPath, windowsPartitionGuid) ?? 'C';
            _ = RestoreCoordinator.RepairSystemCompatibilityJunctionsBestEffort(bound.WindowsRootPath, expectedDrive);
            MountedDevicesFixResult mdResult = mountedService.VerifyOrPatchOfflineDriveLetter(
                bound.WindowsRootPath,
                expectedDrive,
                windowsPartitionGuid,
                Path.Combine(repairWorkDir, "hive-backup"));
            await WriteBootStepResultAsync(opId, 2, "verify-mounted-devices", OperationPhase.DriveMappingVerified, cancellationToken).ConfigureAwait(false);

            // Step 3: Rebuild UEFI boot and verify binary BCD + \EFI\Boot\bootx64.efi
            stageProgress?.Report("正在重建电脑启动配置并核对启动文件…");
            await WriteBootStepIntentAsync(opId, 3, "rebuild-uefi-boot", OperationPhase.DriveMappingVerified, cancellationToken).ConfigureAwait(false);
            var bootService = new UefiBootService();
            UefiBootRebuildResult bootResult = bootService.RebuildAndVerifyUefiBoot(new UefiBootRebuildRequest
            {
                WindowsVolumeRootPath = bound.WindowsRootPath,
                EspVolumeRootPath = bound.EspRootPath,
                TargetDiskGuid = bound.TargetDiskGuid,
                TargetEspPartitionGuid = bound.TargetEspPartitionGuid,
                TargetWindowsPartitionGuid = bound.TargetWindowsPartitionGuid,
                AllowOverwriteThirdPartyFallbackBootx64 = true
            });
            await WriteBootStepResultAsync(opId, 3, "rebuild-uefi-boot", OperationPhase.BootChecked, cancellationToken).ConfigureAwait(false);

            await _workspace.Journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = opId,
                TimestampUtc = DateTimeOffset.UtcNow,
                TaskKind = OperationKind.BootRepair,
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.AwaitingFirstBoot,
                Message = "Boot repair completed and binary BCD verified."
            }, cancellationToken).ConfigureAwait(false);

            return new BootRepairExecutionSummary(
                TargetWindowsDriveLetter: mdResult.TargetDriveLetter,
                ArchivedEspFilesCount: espArchive.ArchivedFileCount,
                EspArchiveDirectoryPath: espArchive.ArchiveDirectoryPath,
                DefaultBootx64Verified: bootResult.FallbackBootx64MatchesMicrosoftBootManager);
        }, cancellationToken);

    public string BuildRedactedDiagnosticsPreviewJson()
    {
        DiagnosticBundle bundle = CreateCurrentDiagnosticBundle();
        return DiagnosticBundleExporter.CreatePreviewText(bundle);
    }

    public async Task<string> ExportRedactedDiagnosticsAsync(
        string targetDirectoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectoryPath))
        {
            throw new ArgumentException("Target directory path cannot be empty.", nameof(targetDirectoryPath));
        }

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        string fullDir = Path.GetFullPath(targetDirectoryPath);
        string root = Path.GetPathRoot(fullDir) ?? string.Empty;
        char? letter = root.Length >= 2 && root[1] == ':' ? char.ToUpperInvariant(root[0]) : null;

        VolumeInfo? destVol = letter.HasValue
            ? snap.Volumes.FirstOrDefault(v => v.DriveLetter.HasValue && char.ToUpperInvariant(v.DriveLetter.Value) == letter.Value)
            : null;

        IReadOnlyList<VolumeDiskExtent> extents = destVol?.DiskExtents
            ?? [new VolumeDiskExtent { DiskNumber = -1, OffsetBytes = 0, LengthBytes = 1 }];
        bool isReadOnly = destVol?.IsReadOnly ?? false;

        DiagnosticBundle bundle = CreateCurrentDiagnosticBundle();
        string fileName = $"sysback-diagnostics-{DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.json";
        string destPath = Path.Combine(fullDir, fileName);

        await DiagnosticBundleExporter.ExportAsync(
            bundle,
            destPath,
            activePlan: null,
            destinationVolumeExtents: extents,
            isDestinationReadOnly: isReadOnly,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return destPath;
    }

    private DiagnosticBundle CreateCurrentDiagnosticBundle()
    {
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        string ver = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
        return DiagnosticBundleBuilder.Build(
            producerVersion: ver,
            taskKind: OperationKind.RestoreModeA,
            currentPhase: OperationPhase.Verified,
            snapshot: snap,
            journalEntries: _sessionDiagnosticEntries,
            lastError: _lastRecordedError);
    }

    private async Task WriteBootStepIntentAsync(Guid opId, int order, string stepKey, OperationPhase phase, CancellationToken ct)
    {
        var entry = new OperationJournalEntry
        {
            OperationId = opId,
            TimestampUtc = DateTimeOffset.UtcNow,
            TaskKind = OperationKind.BootRepair,
            Kind = JournalEntryKind.StepIntent,
            Phase = phase,
            StepOrder = order,
            StepKey = stepKey
        };
        _sessionDiagnosticEntries.Add(entry);
        await _workspace.Journal.WriteIntentAsync(entry, ct).ConfigureAwait(false);
    }

    private async Task WriteBootStepResultAsync(Guid opId, int order, string stepKey, OperationPhase phase, CancellationToken ct)
    {
        var entry = new OperationJournalEntry
        {
            OperationId = opId,
            TimestampUtc = DateTimeOffset.UtcNow,
            TaskKind = OperationKind.BootRepair,
            Kind = JournalEntryKind.StepResult,
            Phase = phase,
            StepOrder = order,
            StepKey = stepKey
        };
        _sessionDiagnosticEntries.Add(entry);
        await _workspace.Journal.WriteResultAsync(entry, ct).ConfigureAwait(false);
    }

    private void TryAddSingleBackupDirectory(
        string candidateDir,
        int diskNumber,
        string diskModel,
        ByteRange volRange,
        HashSet<string> seenDirs,
        List<ReDiscoveredBackupItem> validItems,
        List<DetectedBackupLocation> allLocations)
    {
        try
        {
            bool hasPayload = Directory.EnumerateFiles(candidateDir, "*.wim", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(candidateDir, "*.sbk", SearchOption.TopDirectoryOnly).Any();
            if (!hasPayload)
            {
                return;
            }

            BackupListEntry entry = _backupRepository.InspectQuick(candidateDir);
            string norm = Path.GetFullPath(entry.DirectoryPath).TrimEnd('\\');
            if (seenDirs.Add(norm))
            {
                validItems.Add(new ReDiscoveredBackupItem(
                    DirectoryPath: entry.DirectoryPath,
                    Manifest: entry.Manifest,
                    HostDiskNumber: diskNumber,
                    HostDiskDisplayModel: diskModel,
                    HostVolumeRange: volRange));
            }

            allLocations.Add(new DetectedBackupLocation
            {
                DiskNumber = diskNumber,
                VolumeRange = volRange,
                BackupId = entry.Manifest.BackupId,
                IsSuspectedResidual = false
            });
        }
        catch
        {
            // Not a single backup pair directory; ScanDirectory handles child directories
        }
    }

    private static List<OperationJournalEntry> ParseJournalLinesSafe(string filePath)
    {
        var entries = new List<OperationJournalEntry>();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                OperationJournalEntry? parsed = JsonSerializer.Deserialize<OperationJournalEntry>(line, JournalLineOptions);
                if (parsed is not null)
                {
                    entries.Add(parsed);
                }
            }
            catch
            {
                // Ignore truncated trailing line from sudden power loss
            }
        }

        return entries;
    }

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;

    private sealed class WindowsVerifiedBackupLease(
        VerifiedBackup verified,
        DetectedBackupLocation activeLocation) : IReVerifiedBackupLease
    {
        public VerifiedBackup Verified { get; } = verified;

        public string DirectoryPath => Verified.DirectoryPath;

        public BackupManifest Manifest => Verified.Manifest;

        public BackupFileIdentity BackupIdentity => Verified.BackupIdentity;

        public DetectedBackupLocation ActiveLocation { get; } = activeLocation;

        public void Dispose() => Verified.Dispose();
    }
}
