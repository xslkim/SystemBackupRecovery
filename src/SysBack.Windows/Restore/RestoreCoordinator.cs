using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Windows.Backups;
using SysBack.Windows.Boot;
using SysBack.Windows.Imaging;

namespace SysBack.Windows.Restore;

/// <summary>
/// 模式 A（保留其他分区只恢复 Windows）与模式 B（整盘清空重建 GPT 恢复）端到端恢复协调器
/// （PLAN.md §3.5、§5.2–§5.7；TASKS.md T42）。
/// </summary>
public sealed class RestoreCoordinator
{
    private const string DefaultWinPePostRestoreSourceDir = @"X:\Program Files\SysBack\PostRestore";

    private static readonly (string JunctionRelativePath, string ExpectedTargetRelativePath)[] KnownSystemJunctionSpecs =
    [
        ("Documents and Settings", "Users"),
        (@"Users\All Users", "ProgramData"),
        (@"Users\Default User", @"Users\Default"),
        (@"ProgramData\Application Data", "ProgramData"),
        (@"ProgramData\Desktop", @"Users\Public\Desktop"),
        (@"ProgramData\Documents", @"Users\Public\Documents"),
        (@"ProgramData\Start Menu", @"ProgramData\Microsoft\Windows\Start Menu"),
        (@"ProgramData\Templates", @"ProgramData\Microsoft\Windows\Templates")
    ];

    private static readonly JsonSerializerOptions PostRestoreContextJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IStorageExecutor _storageExecutor;
    private readonly IWimEngine _wimEngine;
    private readonly IPartitionBlockEngine _blockEngine;
    private readonly IRestoreTargetVolumeBinder _volumeBinder;
    private readonly EspArchiver _espArchiver;
    private readonly OfflineMountedDevicesService _mountedDevicesService;
    private readonly UefiBootService _uefiBootService;
    private readonly WinReConfigurationService _winReService;

    public RestoreCoordinator(
        IStorageExecutor storageExecutor,
        IWimEngine wimEngine,
        IRestoreTargetVolumeBinder? volumeBinder = null,
        EspArchiver? espArchiver = null,
        OfflineMountedDevicesService? mountedDevicesService = null,
        UefiBootService? uefiBootService = null,
        WinReConfigurationService? winReService = null,
        IPartitionBlockEngine? blockEngine = null)
    {
        ArgumentNullException.ThrowIfNull(storageExecutor);
        ArgumentNullException.ThrowIfNull(wimEngine);

        _storageExecutor = storageExecutor;
        _wimEngine = wimEngine;
        _blockEngine = blockEngine ?? SbkPartitionBlockEngine.CreateDefault();
        _volumeBinder = volumeBinder ?? new Win32RestoreTargetVolumeBinder();
        _espArchiver = espArchiver ?? new EspArchiver();
        _mountedDevicesService = mountedDevicesService ?? new OfflineMountedDevicesService();
        _uefiBootService = uefiBootService ?? new UefiBootService();
        _winReService = winReService ?? new WinReConfigurationService();
    }

    public async Task<RestoreExecutionResult> ExecuteRestoreAsync(
        RestoreExecutionRequest request,
        IOperationJournal journal,
        IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(request.VerifiedBackup);
        ArgumentNullException.ThrowIfNull(request.Plan);
        ArgumentNullException.ThrowIfNull(request.Confirmation);
        ArgumentNullException.ThrowIfNull(request.ConfirmedSnapshot);

        if (request.Plan.Kind is not (OperationKind.RestoreModeA or OperationKind.RestoreModeB))
        {
            throw new ArgumentException("RestoreCoordinator only executes RestoreModeA or RestoreModeB plans.", nameof(request));
        }

        Guid operationId = Guid.NewGuid();
        OperationPhase currentPhase = OperationPhase.Verified;
        var modifiedScopes = new List<string>();
        PlanStep? currentStep = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 1. Pre-write revalidation of handle-locked VerifiedBackup & Confirmation (ZERO target writes on failure!)
            progress?.Report(new RestoreProgress(OperationPhase.Verified, "正在写入前再次复核备份句柄身份与用户确认…", 3));
            request.VerifiedBackup.ReverifyOpenIdentity();

            ConfirmationManager.ValidateForExecution(
                request.Plan,
                request.Confirmation,
                request.ConfirmedSnapshot,
                new ConfirmedSourceIdentity.Backup(request.VerifiedBackup.BackupIdentity));

            currentPhase = OperationPhase.Confirmed;

            if (string.IsNullOrWhiteSpace(request.OutOfScopeWorkspaceDirectory))
            {
                throw CreateError(SysBackErrorId.SourceConflict, currentPhase, "OutOfScopeWorkspaceDirectory is required.");
            }

            string workRoot = Path.Combine(
                Path.GetFullPath(request.OutOfScopeWorkspaceDirectory),
                $"restore-{DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{operationId.ToString("N")[..8]}");
            Directory.CreateDirectory(workRoot);

            int targetDiskNumber = request.Plan.Steps[0].Target.DiskNumber;
            PlanStep applyWinStep = FindRequiredStep(request.Plan, "apply-windows-image");
            PlanStep bootStep = FindRequiredStep(request.Plan, "rebuild-uefi-boot");
            PlanStep mountedDevStep = request.Plan.Steps.FirstOrDefault(s => s.StepKey is "verify-mounted-devices" or "fix-mounted-devices")
                ?? throw CreateError(SysBackErrorId.BackupInvalid, currentPhase, "Plan is missing MountedDevices step.");
            PlanStep? archiveEspStep = request.Plan.Steps.FirstOrDefault(s => s.StepKey == "archive-existing-esp");
            PlanStep? winReStep = request.Plan.Steps.FirstOrDefault(s => s.StepKey == "deploy-and-configure-winre");

            ByteRange windowsRange = applyWinStep.WriteRange;
            ByteRange espRange = bootStep.WriteRange;
            ByteRange? winReRange = winReStep?.WriteRange;

            await journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = request.Plan.Kind,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.OperationStarted,
                Phase = OperationPhase.Confirmed,
                Message = $"Starting {request.Plan.Kind} for backup {request.VerifiedBackup.Manifest.BackupId:D} onto disk {targetDiskNumber}."
            }, cancellationToken).ConfigureAwait(false);

            // 2. Mode A Reusing Existing ESP: MUST archive & SHA-256 verify ESP to external media BEFORE any destructive disk/volume write!
            EspArchiveResult? espArchiveResult = null;
            if (archiveEspStep is not null)
            {
                currentStep = archiveEspStep;
                progress?.Report(new RestoreProgress(OperationPhase.Confirmed, "正在格式化前独立留档并核验现有启动分区文件…", 8));

                await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, archiveEspStep,
                    "Archiving existing ESP files to out-of-scope workspace before any target write.", cancellationToken).ConfigureAwait(false);

                string espArchiveDir = Path.Combine(workRoot, "esp-archive");
                using (IDisposableRestoreVolumeLease preEspLease = _volumeBinder.MountExistingEspReadOnlyForArchive(targetDiskNumber, espRange))
                {
                    espArchiveResult = _espArchiver.ArchiveAndVerifyEsp(preEspLease.RootDirectoryPath, espArchiveDir);
                }

                await WriteStepResultAsync(journal, operationId, request.Plan.Kind, currentPhase, archiveEspStep,
                    $"Archived and SHA-256 verified {espArchiveResult.ArchivedFileCount} ESP files ({espArchiveResult.TotalArchivedBytes} bytes).", cancellationToken).ConfigureAwait(false);
            }

            // 3. Destructive Storage Execution (Mode A format / optional new ESP, or Mode B Clear -> GPT -> ESP/MSR/Windows/optional WinRE)
            currentPhase = OperationPhase.WriteStarted;
            progress?.Report(new RestoreProgress(currentPhase, "正在按确认计划准备目标分区…", 15));

            var storageProg = new SynchronousProgress<StorageExecutionProgress>(sp =>
            {
                string desc = RestoreJournalRecoveryInspector.DescribeStepImpact(sp.StepKey);
                if (!modifiedScopes.Contains(desc, StringComparer.Ordinal))
                {
                    modifiedScopes.Add(desc);
                }
            });

            await _storageExecutor.ExecuteAsync(request.Plan, request.Confirmation, storageProg, cancellationToken).ConfigureAwait(false);
            if (modifiedScopes.Count == 0)
            {
                modifiedScopes.Add(request.Plan.Kind == OperationKind.RestoreModeA
                    ? "目标硬盘 Windows 系统分区已被格式化清空"
                    : "目标硬盘原有分区表已被清空并重建新分区");
            }

            currentPhase = OperationPhase.PartitionsReady;

            // 4. Bind newly formatted target partitions and mount temporary drive letters
            using BoundRestoreVolumesSession boundTargets = _volumeBinder.BindAndMountFormattedTargets(
                targetDiskNumber,
                espRange,
                windowsRange,
                winReRange);

            string wimTempDir = Path.Combine(workRoot, "wim-temp");
            Directory.CreateDirectory(wimTempDir);

            // 5. Engine-aware Windows Partition & Optional Separate WinRE Restoration
            ManifestImage windowsImage = request.VerifiedBackup.Manifest.Images.FirstOrDefault(i => i.Role == ImageRole.Windows)
                ?? throw CreateError(SysBackErrorId.BackupInvalid, currentPhase, "Backup manifest contains no Windows role image.");

            request.VerifiedBackup.ReverifyOpenIdentity();
            currentStep = applyWinStep;
            AddModifiedScopeOnce(modifiedScopes, RestoreJournalRecoveryInspector.DescribeStepImpact(applyWinStep.StepKey));

            if (request.VerifiedBackup.Manifest.Engine == BackupEngineKind.Block)
            {
                await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, applyWinStep,
                    "Applying block-level NTFS Windows partition image (.sbk) and reconciling partition size.", cancellationToken).ConfigureAwait(false);

                int targetLogicalSector = request.ConfirmedSnapshot.Disks
                    .FirstOrDefault(d => d.DiskNumber == targetDiskNumber)?.LogicalSectorSize
                    ?? request.VerifiedBackup.Manifest.Source.LogicalSectorSize;

                string targetWinDevPath = $@"\\.\{boundTargets.WindowsRootPath.TrimEnd('\\')}";
                var blkApplyProg = new SynchronousProgress<BlockProgress>(bp =>
                {
                    int? pct = bp.Percent.HasValue ? 22 + (int)Math.Round(bp.Percent.Value * 0.55) : null;
                    progress?.Report(new RestoreProgress(OperationPhase.PartitionsReady, "正在极速还原系统分区数据块…", pct, bp.PhaseText));
                });

                await _blockEngine.ApplyWindowsPartitionAsync(new BlockApplyRequest
                {
                    SbkPath = request.VerifiedBackup.WimPath,
                    TargetVolumeDevicePath = targetWinDevPath,
                    TargetMountedRootPath = boundTargets.WindowsRootPath,
                    TargetPartitionOffsetBytes = windowsRange.StartByte,
                    TargetPartitionLengthBytes = windowsRange.LengthBytes,
                    TargetLogicalSectorSize = targetLogicalSector
                }, blkApplyProg, cancellationToken).ConfigureAwait(false);

                await WriteStepResultAsync(journal, operationId, request.Plan.Kind, OperationPhase.WindowsApplied, applyWinStep,
                    "Windows block-level partition image applied, verified, and reconciled to target partition bounds.", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, applyWinStep,
                    $"Applying Windows WIM image index {windowsImage.Index} to target Windows partition.", cancellationToken).ConfigureAwait(false);

                var wimApplyProg = new SynchronousProgress<WimProgress>(wp =>
                {
                    int? pct = wp.Percent.HasValue ? 22 + (int)Math.Round(wp.Percent.Value * 0.55) : null;
                    progress?.Report(new RestoreProgress(OperationPhase.PartitionsReady, "正在还原 Windows 系统文件（含完整性核对）…", pct, wp.CurrentPath));
                });

                // Never auto-retry on WIM apply failure (§5.7, T42)
                await _wimEngine.ApplyImageAsync(new WimApplyRequest
                {
                    WimPath = request.VerifiedBackup.WimPath,
                    ImageIndex = windowsImage.Index,
                    TargetRootPath = boundTargets.WindowsRootPath,
                    TemporaryPath = wimTempDir
                }, wimApplyProg, cancellationToken).ConfigureAwait(false);

                await WriteStepResultAsync(journal, operationId, request.Plan.Kind, OperationPhase.WindowsApplied, applyWinStep,
                    "Windows WIM image applied and verified.", cancellationToken).ConfigureAwait(false);
            }

            currentPhase = OperationPhase.WindowsApplied;

            // Optional separate WinRE restoration in Mode B
            if (request.Plan.Kind == OperationKind.RestoreModeB &&
                winReStep is not null &&
                !string.IsNullOrWhiteSpace(boundTargets.WinReRootPath) &&
                request.VerifiedBackup.Manifest.WinRe.Kind == WinReKind.SeparateImage)
            {
                ManifestImage? separateWinReImage = request.VerifiedBackup.Manifest.Images.FirstOrDefault(i => i.Role == ImageRole.WinRe);
                if (separateWinReImage is not null)
                {
                    currentStep = winReStep;
                    progress?.Report(new RestoreProgress(currentPhase, "正在还原系统自带恢复环境分区文件…", 80));

                    if (request.VerifiedBackup.Manifest.Engine == BackupEngineKind.Block)
                    {
                        await _blockEngine.ExtractAuxiliarySectionAsync(new BlockAuxiliaryExtractRequest
                        {
                            SbkPath = request.VerifiedBackup.WimPath,
                            Role = ImageRole.WinRe,
                            TargetRootPath = boundTargets.WinReRootPath
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _wimEngine.ApplyImageAsync(new WimApplyRequest
                        {
                            WimPath = request.VerifiedBackup.WimPath,
                            ImageIndex = separateWinReImage.Index,
                            TargetRootPath = boundTargets.WinReRootPath,
                            TemporaryPath = wimTempDir
                        }, progress: null, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // 6. Normalize/repair standard Windows compatibility junctions (e.g. 'Documents and Settings' -> 'C:\Users')
            // WITHOUT following reparse points (handles OEM/PE-deployed systems or WIMGAPI temporary drive-letter fixups!),
            // then verify/patch offline MountedDevices!
            char expectedDriveLetter = ParseExpectedWindowsDriveLetter(request.VerifiedBackup.Manifest.Source.WindowsDriveLetter);
            RepairSystemCompatibilityJunctionsBestEffort(boundTargets.WindowsRootPath, expectedDriveLetter);

            currentStep = mountedDevStep;
            progress?.Report(new RestoreProgress(currentPhase, "正在核对并修正系统盘符离线注册表映射…", 84));
            await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, mountedDevStep,
                $"Verifying or patching offline SYSTEM\\MountedDevices for {expectedDriveLetter}: -> {boundTargets.TargetWindowsPartitionGuid:D}.", cancellationToken).ConfigureAwait(false);

            string hiveBackupDir = Path.Combine(workRoot, "system-hive-backup");
            MountedDevicesFixResult mountedFix = _mountedDevicesService.VerifyOrPatchOfflineDriveLetter(
                boundTargets.WindowsRootPath,
                expectedDriveLetter,
                boundTargets.TargetWindowsPartitionGuid,
                hiveBackupDir);

            AddModifiedScopeOnce(modifiedScopes, RestoreJournalRecoveryInspector.DescribeStepImpact(mountedDevStep.StepKey));
            await WriteStepResultAsync(journal, operationId, request.Plan.Kind, OperationPhase.DriveMappingVerified, mountedDevStep,
                $"MountedDevices verified (alreadyMatching={mountedFix.GuidWasAlreadyMatching}, removedConflicts={mountedFix.RemovedConflictingValueNames.Count}).", cancellationToken).ConfigureAwait(false);

            currentPhase = OperationPhase.DriveMappingVerified;

            // 7. Rebuild UEFI Boot & verify binary BCD store targets strictly (never auto-retry!)
            currentStep = bootStep;
            progress?.Report(new RestoreProgress(currentPhase, "正在重建启动分区引导并校验二进制启动配置…", 90));
            AddModifiedScopeOnce(modifiedScopes, RestoreJournalRecoveryInspector.DescribeStepImpact(bootStep.StepKey));

            await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, bootStep,
                "Rebuilding UEFI boot files and verifying binary BCD hive device targets.", cancellationToken).ConfigureAwait(false);

            UefiBootRebuildResult bootResult = _uefiBootService.RebuildAndVerifyUefiBoot(new UefiBootRebuildRequest
            {
                WindowsVolumeRootPath = boundTargets.WindowsRootPath,
                EspVolumeRootPath = boundTargets.EspRootPath,
                TargetDiskGuid = boundTargets.TargetDiskGuid,
                TargetEspPartitionGuid = boundTargets.TargetEspPartitionGuid,
                TargetWindowsPartitionGuid = boundTargets.TargetWindowsPartitionGuid,
                UseBootEx2023Chain = request.UseBootEx2023Chain,
                AllowOverwriteThirdPartyFallbackBootx64 = request.AllowOverwriteThirdPartyFallbackBootx64
            });

            await WriteStepResultAsync(journal, operationId, request.Plan.Kind, OperationPhase.BootChecked, bootStep,
                $"UEFI boot verified (loader={bootResult.DefaultOsLoaderGuid:D}, bootEx={bootResult.UsedBootEx2023Chain}).", cancellationToken).ConfigureAwait(false);

            currentPhase = OperationPhase.BootChecked;

            // 8. WinRE check (Mode A) or offline provisioning + release temporary R: mount & enforce 0x8000000000000001 (Mode B)
            progress?.Report(new RestoreProgress(currentPhase, "正在检查或配置系统自带恢复环境…", 94));
            WinReConfigurationResult winReResult;

            if (request.Plan.Kind == OperationKind.RestoreModeA)
            {
                winReResult = _winReService.InspectModeAPreservedWinRe(
                    boundTargets.WindowsRootPath,
                    boundTargets.HasPreservedRecoveryPartitionOnDisk);
            }
            else if (winReStep is not null && !string.IsNullOrWhiteSpace(boundTargets.WinReRootPath))
            {
                currentStep = winReStep;
                AddModifiedScopeOnce(modifiedScopes, RestoreJournalRecoveryInspector.DescribeStepImpact(winReStep.StepKey));
                await WriteStepIntentAsync(journal, operationId, request.Plan.Kind, currentPhase, winReStep,
                    "Configuring Mode B WinRE image and offline reagentc registration.", cancellationToken).ConfigureAwait(false);

                winReResult = _winReService.ConfigureModeBWinRe(
                    boundTargets.WindowsRootPath,
                    boundTargets.WinReRootPath,
                    bootResult.DefaultOsLoaderGuid);

                boundTargets.ReleaseWinReMountEarly();

                await WriteStepResultAsync(journal, operationId, request.Plan.Kind, winReResult.Phase, winReStep,
                    $"Mode B WinRE state={winReResult.State} (setRc={winReResult.SetReimageExitCode}, enableRc={winReResult.EnableExitCode}).", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                winReResult = _winReService.ConfigureModeBWinRe(
                    boundTargets.WindowsRootPath,
                    mountedWinReRootPath: null,
                    bootResult.DefaultOsLoaderGuid);
            }

            // 9. Offline deployment of T45 PostRestore checker & Public Desktop shortcut (non-fatal warning if unavailable/fails!)
            progress?.Report(new RestoreProgress(currentPhase, "正在向目标系统投放“恢复后检查”桌面入口…", 97));
            (bool postRestoreOk, string? postRestoreWarn, IReadOnlyList<string> manualSteps) = TryDeployPostRestoreOffline(
                boundTargets.WindowsRootPath,
                expectedDriveLetter,
                request.Plan.Kind == OperationKind.RestoreModeA ? "ModeA" : "ModeB",
                winReResult.State,
                request.VerifiedBackup.Manifest.Capture.SourceEncryption == SourceEncryptionState.UnlockedCaptured,
                request.PostRestoreSourceDirectory ?? DefaultWinPePostRestoreSourceDir);

            // 10. Final post-write self-check before declaring AwaitingFirstBoot (§3.6, §5.7)
            PerformFinalOfflineSelfCheck(boundTargets.WindowsRootPath, boundTargets.EspRootPath);

            currentPhase = OperationPhase.AwaitingFirstBoot;
            await journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = request.Plan.Kind,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.AwaitingFirstBoot,
                Message = "Restore write and boot verification completed; awaiting cold first boot confirmation."
            }, CancellationToken.None).ConfigureAwait(false);
            await journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);

            progress?.Report(new RestoreProgress(OperationPhase.AwaitingFirstBoot, "恢复写入完成，待首次启动确认", 100));

            return new RestoreExecutionResult
            {
                FinalPhase = OperationPhase.AwaitingFirstBoot,
                TargetDiskGuid = boundTargets.TargetDiskGuid,
                TargetEspPartitionGuid = boundTargets.TargetEspPartitionGuid,
                TargetWindowsPartitionGuid = boundTargets.TargetWindowsPartitionGuid,
                TargetWinRePartitionGuid = boundTargets.TargetWinRePartitionGuid,
                EspArchive = espArchiveResult,
                MountedDevicesFix = mountedFix,
                BootResult = bootResult,
                WinReResult = winReResult,
                PostRestoreDeployed = postRestoreOk,
                PostRestoreDeploymentWarning = postRestoreWarn,
                PostRestoreManualSteps = manualSteps
            };
        }
        catch (SysBackException sbEx)
        {
            await RecordFailureSafeAsync(journal, operationId, request.Plan.Kind, currentPhase, currentStep, sbEx.Error, modifiedScopes).ConfigureAwait(false);
            throw new RestoreExecutionException(sbEx.Error, currentPhase, modifiedScopes, sbEx);
        }
        catch (OperationCanceledException oce)
        {
            var cancelErr = new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                Phase = currentPhase,
                Detail = modifiedScopes.Count == 0
                    ? "恢复操作已在写入开始前取消，目标硬盘未做任何改动。"
                    : $"恢复操作在中途已取消，目标硬盘部分区域已被改写：{string.Join("；", modifiedScopes)}。"
            };
            await RecordFailureSafeAsync(journal, operationId, request.Plan.Kind, currentPhase, currentStep, cancelErr, modifiedScopes).ConfigureAwait(false);
            throw new RestoreExecutionException(cancelErr, currentPhase, modifiedScopes, oce);
        }
        catch (Exception ex)
        {
            var unexpectedErr = new SysBackError
            {
                Id = currentPhase >= OperationPhase.DriveMappingVerified ? SysBackErrorId.BootRepairRequired : SysBackErrorId.WimFailed,
                Phase = currentPhase,
                Detail = ex.Message
            };
            await RecordFailureSafeAsync(journal, operationId, request.Plan.Kind, currentPhase, currentStep, unexpectedErr, modifiedScopes).ConfigureAwait(false);
            throw new RestoreExecutionException(unexpectedErr, currentPhase, modifiedScopes, ex);
        }
    }

    /// <summary>
    /// 在不跟随重解析点的前提下，检查离线 Windows 分区上的内置系统兼容联接点（如 <c>Documents and Settings</c> → <c>C:\Users</c>）。
    /// 若发现原系统曾由第三方 PE 部署工具写入了其他盘符（如 <c>D:\Users</c>、<c>W:\Users</c>）或残留临时挂载盘符，自动就地修正回目标系统盘符，绝不因历史兼容联接点盘符偏差导致整机恢复功亏一篑。
    /// </summary>
    public static int RepairSystemCompatibilityJunctionsBestEffort(string windowsRootPath, char expectedWindowsDriveLetter)
    {
        char expectedUpper = char.ToUpperInvariant(expectedWindowsDriveLetter);
        string expectedDosPrefix = $"{expectedUpper}:\\";
        string expectedNtPrefix = $@"\??\{expectedUpper}:\";
        string trimmedRoot = windowsRootPath.TrimEnd('\\');
        int repairedCount = 0;

        foreach ((string relJunction, string expectedTargetRel) in KnownSystemJunctionSpecs)
        {
            string junctionFullPath = Path.Combine(trimmedRoot, relJunction);
            try
            {
                if (!TryReadMountPointSubstituteName(junctionFullPath, out string? subName) ||
                    string.IsNullOrWhiteSpace(subName))
                {
                    continue;
                }

                // Already pointing to \??\C:\... or C:\... -> nothing to repair
                if (subName.StartsWith(expectedNtPrefix, StringComparison.OrdinalIgnoreCase) ||
                    subName.StartsWith(expectedDosPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Check if SubstituteName is \??\<WrongLetter>:\<rest> or <WrongLetter>:\<rest>
                string? restAfterDrive = null;
                if (subName.StartsWith(@"\??\", StringComparison.Ordinal) &&
                    subName.Length >= 7 &&
                    char.IsAsciiLetter(subName[4]) &&
                    subName[5] == ':' &&
                    subName[6] == '\\')
                {
                    restAfterDrive = subName[7..].TrimEnd('\\');
                }
                else if (subName.Length >= 3 &&
                         char.IsAsciiLetter(subName[0]) &&
                         subName[1] == ':' &&
                         subName[2] == '\\')
                {
                    restAfterDrive = subName[3..].TrimEnd('\\');
                }

                if (restAfterDrive is null)
                {
                    continue;
                }

                // Only rewrite if it targets the expected built-in Windows relative directory (or an existing directory inside restored Windows volume)
                bool matchesExpectedTarget = string.Equals(restAfterDrive, expectedTargetRel, StringComparison.OrdinalIgnoreCase) ||
                    Directory.Exists(Path.Combine(trimmedRoot, restAfterDrive));
                if (!matchesExpectedTarget)
                {
                    continue;
                }

                string targetSubPath = string.IsNullOrWhiteSpace(restAfterDrive) ? expectedTargetRel : restAfterDrive;
                string newPrintName = $"{expectedUpper}:\\{targetSubPath}";
                string newSubstituteName = $@"\??\{newPrintName}";
                if (TryWriteMountPointJunctionTarget(junctionFullPath, newSubstituteName, newPrintName))
                {
                    repairedCount++;
                }
            }
            catch
            {
                // Best-effort repair on optional legacy compatibility junction; never abort OS restore after Windows files are applied!
            }
        }

        return repairedCount;
    }

    private static bool TryReadMountPointSubstituteName(string junctionDirPath, out string? substituteName)
    {
        substituteName = null;
        const uint FileReadAttributes = 0x00000080;
        const uint ShareAll = 0x00000001 | 0x00000002 | 0x00000004;
        const uint OpenExisting = 3;
        const uint BackupAndOpenReparse = 0x02000000 | 0x00200000;
        const uint FsctlGetReparsePoint = 0x000900A8;
        const uint IoReparseTagMountPoint = 0xA0000003;

        using SafeFileHandle h = CreateFileW(
            junctionDirPath,
            FileReadAttributes,
            ShareAll,
            IntPtr.Zero,
            OpenExisting,
            BackupAndOpenReparse,
            IntPtr.Zero);

        if (h.IsInvalid)
        {
            return false;
        }

        byte[] outBuf = new byte[4096];
        if (!DeviceIoControlBytes(h, FsctlGetReparsePoint, null, 0, outBuf, outBuf.Length, out int returned, IntPtr.Zero) ||
            returned < 16)
        {
            return false;
        }

        uint tag = BitConverter.ToUInt32(outBuf, 0);
        if (tag != IoReparseTagMountPoint)
        {
            return false;
        }

        ushort subOff = BitConverter.ToUInt16(outBuf, 8);
        ushort subLen = BitConverter.ToUInt16(outBuf, 10);
        if (16 + subOff + subLen > returned)
        {
            return false;
        }

        substituteName = Encoding.Unicode.GetString(outBuf, 16 + subOff, subLen);
        return true;
    }

    private static bool TryWriteMountPointJunctionTarget(string junctionDirPath, string substituteName, string printName)
    {
        const uint GenericWrite = 0x40000000;
        const uint ShareAll = 0x00000001 | 0x00000002 | 0x00000004;
        const uint OpenExisting = 3;
        const uint BackupAndOpenReparse = 0x02000000 | 0x00200000;
        const uint FsctlSetReparsePoint = 0x000900A4;
        const uint IoReparseTagMountPoint = 0xA0000003;

        FileAttributes origAttrs = FileAttributes.Directory;
        bool hadReadOnly = false;
        try
        {
            origAttrs = File.GetAttributes(junctionDirPath);
            if ((origAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(junctionDirPath, origAttrs & ~FileAttributes.ReadOnly);
                hadReadOnly = true;
            }
        }
        catch
        {
            // Ignore attribute pre-read failure
        }

        try
        {
            byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
            byte[] prnBytes = Encoding.Unicode.GetBytes(printName);
            ushort subLen = checked((ushort)subBytes.Length);
            ushort prnOff = checked((ushort)(subLen + 2));
            ushort prnLen = checked((ushort)prnBytes.Length);
            ushort dataLen = checked((ushort)(8 + subLen + 2 + prnLen + 2));
            byte[] inBuf = new byte[8 + dataLen];

            BitConverter.GetBytes(IoReparseTagMountPoint).CopyTo(inBuf, 0);
            BitConverter.GetBytes(dataLen).CopyTo(inBuf, 4);
            BitConverter.GetBytes((ushort)0).CopyTo(inBuf, 8);
            BitConverter.GetBytes(subLen).CopyTo(inBuf, 10);
            BitConverter.GetBytes(prnOff).CopyTo(inBuf, 12);
            BitConverter.GetBytes(prnLen).CopyTo(inBuf, 14);
            Array.Copy(subBytes, 0, inBuf, 16, subLen);
            Array.Copy(prnBytes, 0, inBuf, 16 + prnOff, prnLen);

            using SafeFileHandle h = CreateFileW(
                junctionDirPath,
                GenericWrite,
                ShareAll,
                IntPtr.Zero,
                OpenExisting,
                BackupAndOpenReparse,
                IntPtr.Zero);

            if (h.IsInvalid)
            {
                return false;
            }

            return DeviceIoControlBytes(h, FsctlSetReparsePoint, inBuf, inBuf.Length, null, 0, out _, IntPtr.Zero);
        }
        finally
        {
            if (hadReadOnly)
            {
                try
                {
                    File.SetAttributes(junctionDirPath, origAttrs);
                }
                catch
                {
                    // Ignore restore attribute error
                }
            }
        }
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

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControlBytes(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    private static (bool Deployed, string? Warning, IReadOnlyList<string> ManualSteps) TryDeployPostRestoreOffline(
        string windowsRootPath,
        char expectedDriveLetter,
        string restoreMode,
        WinReProvisioningState offlineWinReState,
        bool sourceWasBitLockerEncrypted,
        string postRestoreSourceDir)
    {
        string[] manualFallbackSteps =
        [
            $"1. 首次启动进入桌面后，请打开“此电脑”确认系统运行在 {char.ToUpperInvariant(expectedDriveLetter)}: 盘；",
            "2. 若需确认系统自带恢复功能，请以管理员身份打开命令提示符运行 reagentc /info（若显示禁用可运行 reagentc /enable）；",
            "3. 若原系统开启过 BitLocker 硬盘加密，恢复后当前处于未加密状态，可在“Windows 设置 → 隐私和安全性 → 设备加密”重新开启并保存新恢复密钥。"
        ];

        try
        {
            if (string.IsNullOrWhiteSpace(postRestoreSourceDir) ||
                !Directory.Exists(postRestoreSourceDir) ||
                !File.Exists(Path.Combine(postRestoreSourceDir, "SysBack.App.exe")))
            {
                return (
                    false,
                    "当前救援介质中未附带“恢复后检查”独立程序目录（不影响 Windows 正常启动与使用）。",
                    manualFallbackSteps);
            }

            string root = windowsRootPath.TrimEnd('\\');

            // Security rule (§3.5): NEVER follow reparse points on offline target directories when writing files!
            string[] mustNotBeReparseSegments =
            [
                Path.Combine(root, "ProgramData"),
                Path.Combine(root, @"ProgramData\SysBack"),
                Path.Combine(root, @"ProgramData\SysBack\PostRestore"),
                Path.Combine(root, "Users"),
                Path.Combine(root, @"Users\Public"),
                Path.Combine(root, @"Users\Public\Desktop")
            ];

            foreach (string seg in mustNotBeReparseSegments)
            {
                EnsureDirectoryExistsAndNotReparsePoint(seg);
            }

            string targetAppDir = Path.Combine(root, @"ProgramData\SysBack\PostRestore");
            CopyDirectoryWithoutReparsePoints(postRestoreSourceDir, targetAppDir);

            string contextPath = Path.Combine(targetAppDir, "post-restore-context.json");
            byte[] contextJson = JsonSerializer.SerializeToUtf8Bytes(new
            {
                expectedWindowsDriveLetter = $"{char.ToUpperInvariant(expectedDriveLetter)}:",
                restoreMode,
                restoredUtc = DateTimeOffset.UtcNow,
                offlineWinReState,
                sourceWasBitLockerEncrypted
            }, PostRestoreContextJsonOptions);
            File.WriteAllBytes(contextPath, contextJson);

            string targetExeInBootedOs = $@"{char.ToUpperInvariant(expectedDriveLetter)}:\ProgramData\SysBack\PostRestore\SysBack.App.exe";
            string launcherCmdPath = Path.Combine(root, @"Users\Public\Desktop\SysBack 恢复后检查.cmd");
            if (File.Exists(launcherCmdPath) && (File.GetAttributes(launcherCmdPath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Refusing to overwrite a reparse point on Public Desktop.");
            }

            string cmdContent =
                "@echo off\r\n" +
                $"start \"\" \"{targetExeInBootedOs}\" --task post-restore\r\n";
            File.WriteAllText(launcherCmdPath, cmdContent, Encoding.Default);

            return (true, null, []);
        }
        catch (Exception ex)
        {
            return (
                false,
                $"未能向目标系统桌面自动投放“恢复后检查”快捷入口（{ex.Message}），不影响系统正常启动。",
                manualFallbackSteps);
        }
    }

    private static void EnsureDirectoryExistsAndNotReparsePoint(string dirPath)
    {
        var di = new DirectoryInfo(dirPath);
        if (di.Exists)
        {
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Offline target directory '{dirPath}' is a reparse point; refusing offline file deployment.");
            }

            return;
        }

        Directory.CreateDirectory(dirPath);
    }

    private static void CopyDirectoryWithoutReparsePoints(string sourceDir, string targetDir)
    {
        var srcInfo = new DirectoryInfo(sourceDir);
        foreach (FileSystemInfo fsi in srcInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            string rel = Path.GetRelativePath(sourceDir, fsi.FullName);
            string dst = Path.Combine(targetDir, rel);
            if (fsi is DirectoryInfo)
            {
                EnsureDirectoryExistsAndNotReparsePoint(dst);
            }
            else if (fsi is FileInfo fi)
            {
                string? parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent))
                {
                    EnsureDirectoryExistsAndNotReparsePoint(parent);
                }

                if (File.Exists(dst) && (File.GetAttributes(dst) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"Target file '{dst}' is a reparse point.");
                }

                fi.CopyTo(dst, overwrite: true);
                File.SetAttributes(dst, FileAttributes.Normal);
            }
        }
    }

    private static void PerformFinalOfflineSelfCheck(string windowsRootPath, string espRootPath)
    {
        string winload = Path.Combine(windowsRootPath, @"Windows\System32\winload.efi");
        string systemHive = Path.Combine(windowsRootPath, @"Windows\System32\config\SYSTEM");
        string bootmgfw = Path.Combine(espRootPath, @"EFI\Microsoft\Boot\bootmgfw.efi");
        string bcd = Path.Combine(espRootPath, @"EFI\Microsoft\Boot\BCD");

        if (!File.Exists(winload) || new FileInfo(winload).Length == 0 ||
            !File.Exists(systemHive) || new FileInfo(systemHive).Length == 0)
        {
            throw CreateError(
                SysBackErrorId.WimFailed,
                OperationPhase.BootChecked,
                "Final offline self-check failed: target Windows winload.efi or SYSTEM registry hive is missing.");
        }

        if (!File.Exists(bootmgfw) || new FileInfo(bootmgfw).Length == 0 ||
            !File.Exists(bcd) || new FileInfo(bcd).Length == 0)
        {
            throw CreateError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.BootChecked,
                "Final offline self-check failed: target ESP bootmgfw.efi or BCD store is missing.");
        }
    }

    private static char ParseExpectedWindowsDriveLetter(string raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) && char.IsAsciiLetter(raw.Trim()[0]))
        {
            char upper = char.ToUpperInvariant(raw.Trim()[0]);
            if (upper != 'X')
            {
                return upper;
            }
        }

        return 'C';
    }

    private static PlanStep FindRequiredStep(OperationPlan plan, string stepKey) =>
        plan.Steps.FirstOrDefault(s => s.StepKey == stepKey)
        ?? throw CreateError(SysBackErrorId.BackupInvalid, OperationPhase.Confirmed, $"OperationPlan is missing required step '{stepKey}'.");

    private static void AddModifiedScopeOnce(List<string> scopes, string description)
    {
        if (!scopes.Contains(description, StringComparer.Ordinal))
        {
            scopes.Add(description);
        }
    }

    private static async Task WriteStepIntentAsync(
        IOperationJournal journal,
        Guid opId,
        OperationKind kind,
        OperationPhase phase,
        PlanStep step,
        string msg,
        CancellationToken ct)
    {
        await journal.WriteIntentAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = kind,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.StepIntent,
            Phase = phase,
            StepOrder = step.Order,
            StepKey = step.StepKey,
            Message = msg
        }, ct).ConfigureAwait(false);
        await journal.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteStepResultAsync(
        IOperationJournal journal,
        Guid opId,
        OperationKind kind,
        OperationPhase phase,
        PlanStep step,
        string msg,
        CancellationToken ct)
    {
        await journal.WriteResultAsync(new OperationJournalEntry
        {
            OperationId = opId,
            TaskKind = kind,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.StepResult,
            Phase = phase,
            StepOrder = step.Order,
            StepKey = step.StepKey,
            Message = msg
        }, ct).ConfigureAwait(false);
        await journal.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task RecordFailureSafeAsync(
        IOperationJournal journal,
        Guid opId,
        OperationKind kind,
        OperationPhase phase,
        PlanStep? step,
        SysBackError err,
        IReadOnlyList<string> modifiedScopes)
    {
        try
        {
            await journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = opId,
                TaskKind = kind,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.Error,
                Phase = phase,
                StepOrder = step?.Order,
                StepKey = step?.StepKey,
                Message = $"{err.Detail} | ModifiedScopes=[{string.Join("; ", modifiedScopes)}]",
                Error = err
            }, CancellationToken.None).ConfigureAwait(false);
            await journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // ignore secondary journal failure
        }
    }

    private static SysBackException CreateError(SysBackErrorId id, OperationPhase phase, string detail) =>
        new(new SysBackError
        {
            Id = id,
            Phase = phase,
            Detail = detail
        });

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
