using System.Globalization;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backup;

namespace SysBack.Windows.Storage;

/// <summary>
/// 存储执行器（PLAN.md §5.6、TASKS.md T40、S3 §4.1）。
/// 单实例互斥执行，按 T13 计划与确认逐步复核身份、卷区间、占用与前置条件，仅通过绑定对象调用 Storage WMI 并用 Win32 独立核对。
/// </summary>
public sealed class WindowsStorageExecutor : IStorageExecutor
{
    private readonly IStorageExecutionBackend _backend;
    private readonly IStorageConfirmationContextProvider _confirmationContextProvider;
    private readonly IOperationJournal _journal;
    private readonly ISingleInstanceGuard _singleInstanceGuard;

    public WindowsStorageExecutor(
        IStorageExecutionBackend backend,
        IStorageConfirmationContextProvider confirmationContextProvider,
        IOperationJournal journal,
        ISingleInstanceGuard? singleInstanceGuard = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(confirmationContextProvider);
        ArgumentNullException.ThrowIfNull(journal);

        _backend = backend;
        _confirmationContextProvider = confirmationContextProvider;
        _journal = journal;
        _singleInstanceGuard = singleInstanceGuard ?? new MutexSingleInstanceGuard();
    }

    public StorageExecutionSummary? LastExecutionSummary { get; private set; }

    public async Task ExecuteAsync(
        OperationPlan plan,
        Confirmation confirmation,
        IProgress<StorageExecutionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmation);

        Guid operationId = Guid.NewGuid();
        LastExecutionSummary = null;

        using IDisposable? mutexLease = _singleInstanceGuard.TryAcquire();
        if (mutexLease is null)
        {
            throw CreateStorageException(
                SysBackErrorId.VolumeInUse,
                OperationPhase.Confirmed,
                "Another SysBack backup or disk-write task is already running.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw CreateStorageException(
                SysBackErrorId.Canceled,
                OperationPhase.Confirmed,
                "Storage execution was canceled before any disk write started.");
        }

        // 1. Validate confirmation against active UI enumeration & verified source identity
        (DeviceSnapshot baselineSnapshot, ConfirmedSourceIdentity currentSourceIdentity) =
            _confirmationContextProvider.GetActiveContext();
        ConfirmationManager.ValidateForExecution(plan, confirmation, baselineSnapshot, currentSourceIdentity);

        // 2. Re-enumerate live hardware immediately prior to first step to catch silent device drift
        int targetDiskNumber = plan.Steps[0].Target.DiskNumber;
        DeviceSnapshot liveSnapshot = await _backend.EnumerateLiveDevicesAsync(cancellationToken).ConfigureAwait(false);
        DiskInfo initialLiveDisk = GetAndVerifyEligibleLiveDisk(liveSnapshot, targetDiskNumber, plan.Kind);

        string liveInitialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(liveSnapshot, targetDiskNumber);
        if (!string.Equals(liveInitialDigest, plan.InitialLayoutDigest, StringComparison.Ordinal))
        {
            throw CreateStorageException(
                SysBackErrorId.DeviceIdentityChanged,
                OperationPhase.Confirmed,
                "Live target disk hardware identity or partition layout drifted after confirmation.");
        }

        // Capture Mode A preserved partitions snapshot for invariant verification across every step
        List<PartitionInfo> initialPreservedPartitions = CaptureInitialPreservedPartitions(plan, initialLiveDisk);

        PartitionStyle expectedCurrentStyle = initialLiveDisk.PartitionStyle;
        Guid? expectedGptDiskGuid = initialLiveDisk.DiskGuid;
        uint? boundMbrSignature = null;
        string? invariantUniqueId = initialLiveDisk.UniqueId;
        long invariantDiskSizeBytes = initialLiveDisk.SizeBytes;
        bool hasEnteredDestructivePhase = false;
        var modifiedRanges = new List<ByteRange>();
        var boundPartitions = new Dictionary<long, BoundTargetPartition>();

        await _journal.WriteEventAsync(new OperationJournalEntry
        {
            OperationId = operationId,
            TaskKind = plan.Kind,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.OperationStarted,
            Phase = OperationPhase.Confirmed,
            Message = $"Storage execution validated for plan {plan.PlanId:D} on disk {targetDiskNumber}."
        }, cancellationToken).ConfigureAwait(false);

        List<PlanStep> orderedStorageSteps = plan.Steps
            .Where(s => IsStorageStep(s.StepKey))
            .OrderBy(s => s.Order)
            .ToList();

        foreach (PlanStep step in orderedStorageSteps)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                OperationPhase cancelPhase = hasEnteredDestructivePhase ? OperationPhase.WriteStarted : OperationPhase.Confirmed;
                SysBackError cancelErr = new()
                {
                    Id = SysBackErrorId.Canceled,
                    Phase = cancelPhase,
                    Detail = hasEnteredDestructivePhase
                        ? $"Canceled at safe step boundary before '{step.StepKey}'. Modified ranges count: {modifiedRanges.Count}."
                        : "Canceled before first destructive storage step."
                };
                await WriteJournalErrorSafeAsync(operationId, plan.Kind, step, cancelErr).ConfigureAwait(false);
                throw new SysBackException(cancelErr);
            }

            ReportStep(progress, step, StorageStepState.Starting, 0.0);
            ReportStep(progress, step, StorageStepState.Revalidating, 0.1);

            try
            {
                // Revalidate live device state, protected ranges, and step preconditions right before calling WMI
                DeviceSnapshot stepLiveSnap = await _backend.EnumerateLiveDevicesAsync(cancellationToken).ConfigureAwait(false);
                DiskInfo stepLiveDisk = GetAndVerifyEligibleLiveDisk(stepLiveSnap, targetDiskNumber, plan.Kind);
                Win32DiskLayoutObservation win32Before = _backend.QueryWin32DiskLayout(targetDiskNumber);

                RevalidateStepPreconditions(
                    plan,
                    step,
                    stepLiveSnap,
                    stepLiveDisk,
                    win32Before,
                    invariantDiskSizeBytes,
                    invariantUniqueId,
                    expectedCurrentStyle,
                    expectedGptDiskGuid,
                    initialPreservedPartitions);

                // Strictly write and flush StepIntent BEFORE invoking destructive backend call (§5.7, T14)
                OperationPhase activePhase = hasEnteredDestructivePhase ? OperationPhase.WriteStarted : OperationPhase.Confirmed;
                await _journal.WriteIntentAsync(new OperationJournalEntry
                {
                    OperationId = operationId,
                    TaskKind = plan.Kind,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Kind = JournalEntryKind.StepIntent,
                    Phase = activePhase,
                    StepOrder = step.Order,
                    StepKey = step.StepKey,
                    Message = $"Executing '{step.StepKey}' on disk {targetDiskNumber} range [{step.WriteRange.StartByte}, {step.WriteRange.EndByteExclusive})."
                }, cancellationToken).ConfigureAwait(false);
                await _journal.FlushAsync(cancellationToken).ConfigureAwait(false);

                if (!hasEnteredDestructivePhase)
                {
                    hasEnteredDestructivePhase = true;
                    await _journal.WriteEventAsync(new OperationJournalEntry
                    {
                        OperationId = operationId,
                        TaskKind = plan.Kind,
                        TimestampUtc = DateTimeOffset.UtcNow,
                        Kind = JournalEntryKind.PhaseChanged,
                        Phase = OperationPhase.WriteStarted,
                        StepOrder = step.Order,
                        StepKey = step.StepKey,
                        Message = "First destructive storage write starting."
                    }, cancellationToken).ConfigureAwait(false);
                }

                ReportStep(progress, step, StorageStepState.Executing, 0.3);
                modifiedRanges.Add(step.WriteRange);

                (expectedCurrentStyle, expectedGptDiskGuid, boundMbrSignature) = await ExecuteAndVerifySingleStorageStepAsync(
                    step,
                    targetDiskNumber,
                    invariantUniqueId,
                    expectedCurrentStyle,
                    expectedGptDiskGuid,
                    boundMbrSignature,
                    boundPartitions,
                    cancellationToken).ConfigureAwait(false);

                await _journal.WriteResultAsync(new OperationJournalEntry
                {
                    OperationId = operationId,
                    TaskKind = plan.Kind,
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Kind = JournalEntryKind.StepResult,
                    Phase = OperationPhase.WriteStarted,
                    StepOrder = step.Order,
                    StepKey = step.StepKey,
                    Message = $"Completed and verified '{step.StepKey}'."
                }, cancellationToken).ConfigureAwait(false);

                ReportStep(progress, step, StorageStepState.Completed, 1.0);
            }
            catch (SysBackException sbEx)
            {
                ReportStep(progress, step, StorageStepState.Failed, null);
                await WriteJournalErrorSafeAsync(operationId, plan.Kind, step, sbEx.Error).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                ReportStep(progress, step, StorageStepState.Failed, null);
                SysBackError unexpected = new()
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = hasEnteredDestructivePhase ? OperationPhase.WriteStarted : OperationPhase.Confirmed,
                    Detail = $"Storage step '{step.StepKey}' failed unexpectedly: {ex.Message}"
                };
                await WriteJournalErrorSafeAsync(operationId, plan.Kind, step, unexpected).ConfigureAwait(false);
                throw new SysBackException(unexpected, ex);
            }
        }

        // Final verification of preserved Mode A partitions
        if (initialPreservedPartitions.Count > 0)
        {
            DeviceSnapshot finalSnap = await _backend.EnumerateLiveDevicesAsync(CancellationToken.None).ConfigureAwait(false);
            DiskInfo finalDisk = GetAndVerifyEligibleLiveDisk(finalSnap, targetDiskNumber, plan.Kind);
            VerifyPreservedPartitionsIntact(initialPreservedPartitions, finalDisk);
        }

        await _journal.WriteEventAsync(new OperationJournalEntry
        {
            OperationId = operationId,
            TaskKind = plan.Kind,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = JournalEntryKind.PhaseChanged,
            Phase = OperationPhase.PartitionsReady,
            Message = "All planned storage steps completed and verified."
        }, CancellationToken.None).ConfigureAwait(false);
        await _journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);

        LastExecutionSummary = new StorageExecutionSummary
        {
            OperationId = operationId,
            Kind = plan.Kind,
            TargetDiskNumber = targetDiskNumber,
            BoundGptDiskGuid = expectedGptDiskGuid,
            BoundMbrSignature = boundMbrSignature,
            BoundPartitionsByOffset = boundPartitions
        };
    }

    public static bool IsStorageStep(string stepKey) =>
        stepKey switch
        {
            "clear-disk" or "clear-usb-disk" => true,
            "initialize-gpt" or "initialize-usb-mbr" => true,
            "create-esp-partition" or "create-msr-partition" or "create-windows-partition" or "create-winre-partition" => true,
            "create-usb-boot-partition" or "create-usb-data-partition" => true,
            "format-esp-fat32" or "format-windows-ntfs" or "format-winre-ntfs" => true,
            "format-usb-boot-fat32" or "format-usb-data-ntfs" or "format-usb-data-exfat" => true,
            _ => false
        };

    private async Task<(PartitionStyle Style, Guid? GptGuid, uint? MbrSig)> ExecuteAndVerifySingleStorageStepAsync(
        PlanStep step,
        int diskNumber,
        string? expectedUniqueId,
        PartitionStyle currentStyle,
        Guid? currentGptGuid,
        uint? currentMbrSig,
        Dictionary<long, BoundTargetPartition> boundPartitions,
        CancellationToken cancellationToken)
    {
        switch (step.StepKey)
        {
            case "clear-disk":
            case "clear-usb-disk":
            {
                StorageProviderCallResult res = _backend.ClearDisk(diskNumber, expectedUniqueId);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.VolumeInUse);

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                bool validClearedStyle = win32.PartitionStyle == PartitionStyle.Unknown
                    || (step.StepKey == "clear-usb-disk" && win32.PartitionStyle == PartitionStyle.Mbr);

                if (!validClearedStyle || win32.Partitions.Count != 0)
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Disk {diskNumber} did not transition to empty cleared state after '{step.StepKey}' (style={win32.PartitionStyle}, partitions={win32.Partitions.Count}).");
                }

                boundPartitions.Clear();
                return (win32.PartitionStyle, null, win32.MbrSignature);
            }

            case "initialize-gpt":
            {
                StorageProviderCallResult res = _backend.InitializeDisk(diskNumber, expectedUniqueId, PartitionStyle.Gpt);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.DeviceIdentityChanged);

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                if (win32.PartitionStyle != PartitionStyle.Gpt || win32.GptDiskGuid is not Guid newDiskGuid || newDiskGuid == Guid.Empty)
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Disk {diskNumber} did not report a valid GPT DiskGuid after initialize-gpt.");
                }

                // PLAN.md §5.6 & S3 §4.1 Item 3: 0 partitions -> proceed; 1 auto-MSR -> delete & re-verify 0; anything else -> STOP!
                if (win32.Partitions.Count == 1 && win32.Partitions[0].GptTypeGuid == LayoutConstants.GptMsrTypeGuid)
                {
                    Win32PartitionObservation autoMsr = win32.Partitions[0];
                    StorageProviderCallResult delRes = _backend.DeletePartition(
                        diskNumber,
                        autoMsr.OffsetBytes,
                        autoMsr.LengthBytes,
                        autoMsr.GptUniqueGuid);
                    EnsureProviderSuccess(delRes, "delete-auto-msr", SysBackErrorId.DeviceIdentityChanged);

                    win32 = _backend.QueryWin32DiskLayout(diskNumber);
                }

                if (win32.Partitions.Count != 0)
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Unexpected partition(s) remained on disk {diskNumber} immediately after GPT initialization (count={win32.Partitions.Count}).");
                }

                return (PartitionStyle.Gpt, newDiskGuid, null);
            }

            case "initialize-usb-mbr":
            {
                StorageProviderCallResult res = _backend.InitializeDisk(diskNumber, expectedUniqueId, PartitionStyle.Mbr);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.DeviceIdentityChanged);

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                if (win32.PartitionStyle != PartitionStyle.Mbr || win32.Partitions.Count != 0)
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"USB disk {diskNumber} did not report an empty MBR table after initialize-usb-mbr.");
                }

                return (PartitionStyle.Mbr, null, win32.MbrSignature);
            }

            case "create-esp-partition":
            case "create-msr-partition":
            case "create-windows-partition":
            case "create-winre-partition":
            {
                Guid gptType = step.StepKey switch
                {
                    "create-esp-partition" => LayoutConstants.GptEspTypeGuid,
                    "create-msr-partition" => LayoutConstants.GptMsrTypeGuid,
                    "create-windows-partition" => LayoutConstants.GptBasicDataTypeGuid,
                    "create-winre-partition" => LayoutConstants.GptWinReTypeGuid,
                    _ => throw new InvalidOperationException()
                };

                StorageProviderCallResult res = _backend.CreateGptPartition(
                    diskNumber,
                    expectedUniqueId,
                    step.WriteRange.StartByte,
                    step.WriteRange.LengthBytes,
                    (uint)LayoutConstants.OneMiB,
                    gptType);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.InsufficientSpace);

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                Win32PartitionObservation? created = win32.Partitions.FirstOrDefault(p =>
                    p.OffsetBytes == step.WriteRange.StartByte && p.LengthBytes == step.WriteRange.LengthBytes);

                if (created is null
                    || created.GptTypeGuid != gptType
                    || created.GptUniqueGuid is not Guid createdPartGuid
                    || createdPartGuid == Guid.Empty
                    || win32.GptDiskGuid != currentGptGuid)
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Win32 post-create verification failed for '{step.StepKey}' at [{step.WriteRange.StartByte}, {step.WriteRange.LengthBytes}).");
                }

                boundPartitions[step.WriteRange.StartByte] = new BoundTargetPartition(
                    created.OffsetBytes,
                    created.LengthBytes,
                    created.PartitionNumber,
                    createdPartGuid,
                    null,
                    null,
                    null);

                return (currentStyle, currentGptGuid, currentMbrSig);
            }

            case "create-usb-boot-partition":
            case "create-usb-data-partition":
            {
                bool isBoot = step.StepKey == "create-usb-boot-partition";
                ushort mbrType = isBoot ? (ushort)0x0C : (ushort)0x07;

                StorageProviderCallResult res = _backend.CreateMbrPartition(
                    diskNumber,
                    expectedUniqueId,
                    step.WriteRange.StartByte,
                    step.WriteRange.LengthBytes,
                    (uint)LayoutConstants.OneMiB,
                    mbrType,
                    isActive: isBoot);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.InsufficientSpace);

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                Win32PartitionObservation? created = win32.Partitions.FirstOrDefault(p =>
                    p.OffsetBytes == step.WriteRange.StartByte && p.LengthBytes == step.WriteRange.LengthBytes);

                if (created is null || (isBoot && !created.MbrBootIndicator))
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Win32 post-create MBR verification failed for '{step.StepKey}' at [{step.WriteRange.StartByte}, {step.WriteRange.LengthBytes}).");
                }

                boundPartitions[step.WriteRange.StartByte] = new BoundTargetPartition(
                    created.OffsetBytes,
                    created.LengthBytes,
                    created.PartitionNumber,
                    null,
                    null,
                    null,
                    null);

                return (currentStyle, currentGptGuid, currentMbrSig);
            }

            case "format-esp-fat32":
            case "format-windows-ntfs":
            case "format-winre-ntfs":
            case "format-usb-boot-fat32":
            case "format-usb-data-ntfs":
            case "format-usb-data-exfat":
            {
                (string fs, string label) = step.StepKey switch
                {
                    "format-esp-fat32" => ("FAT32", "SYSTEM"),
                    "format-windows-ntfs" => ("NTFS", "Windows"),
                    "format-winre-ntfs" => ("NTFS", "Recovery"),
                    "format-usb-boot-fat32" => ("FAT32", "SYSBACK_PE"),
                    "format-usb-data-ntfs" => ("NTFS", "SYSBACK_DATA"),
                    "format-usb-data-exfat" => ("exFAT", "SYSBACK_DATA"),
                    _ => throw new InvalidOperationException()
                };

                Guid? expectedPartGuid = step.Target.IsNew
                    ? (boundPartitions.TryGetValue(step.WriteRange.StartByte, out BoundTargetPartition? bp) ? bp.PartitionGuid : null)
                    : step.Target.PartitionGuid;

                StorageProviderCallResult res = _backend.FormatPartitionVolume(
                    diskNumber,
                    step.WriteRange.StartByte,
                    step.WriteRange.LengthBytes,
                    expectedPartGuid,
                    fs,
                    label);
                EnsureProviderSuccess(res, step.StepKey, SysBackErrorId.VolumeInUse);

                // Removable USB controllers may take a few hundred milliseconds after Format returns before
                // GetVolumeInformationW reports the newly mounted filesystem instead of null/empty.
                VolumeInfo? formattedVol = null;
                for (int poll = 0; poll < 16; poll++)
                {
                    DeviceSnapshot afterSnap = await _backend.EnumerateLiveDevicesAsync(cancellationToken).ConfigureAwait(false);
                    formattedVol = FindVolumeByDiskExtent(afterSnap, diskNumber, step.WriteRange);
                    if (formattedVol is not null && !string.IsNullOrWhiteSpace(formattedVol.FileSystem))
                    {
                        break;
                    }

                    if (poll < 15)
                    {
                        await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (formattedVol is null || !string.Equals(formattedVol.FileSystem, fs, StringComparison.OrdinalIgnoreCase))
                {
                    throw CreateStorageException(
                        SysBackErrorId.DeviceIdentityChanged,
                        OperationPhase.WriteStarted,
                        $"Formatted volume at offset {step.WriteRange.StartByte} did not report expected filesystem '{fs}' (actual='{formattedVol?.FileSystem ?? "<none>"}').");
                }

                // PLAN.md §5.6 item 2 & TASKS.md T40: After formatting Windows partition, verify it is NOT BitLocker-encrypted!
                if (step.StepKey == "format-windows-ntfs")
                {
                    bool stillEncrypted = formattedVol.BitLockerState == BitLockerState.Locked
                        || (!string.IsNullOrWhiteSpace(formattedVol.VolumePath)
                            && _backend.IsVolumeBitLockerEncryptedOrLocked(formattedVol.VolumePath));

                    if (stillEncrypted)
                    {
                        throw CreateStorageException(
                            SysBackErrorId.RepartitionRequired,
                            OperationPhase.WriteStarted,
                            "Target Windows partition remained BitLocker-encrypted after NTFS format; image application is prohibited.");
                    }
                }

                Win32DiskLayoutObservation win32 = _backend.QueryWin32DiskLayout(diskNumber);
                Win32PartitionObservation? partObs = win32.Partitions.FirstOrDefault(p =>
                    p.OffsetBytes == step.WriteRange.StartByte && p.LengthBytes == step.WriteRange.LengthBytes);

                boundPartitions[step.WriteRange.StartByte] = new BoundTargetPartition(
                    step.WriteRange.StartByte,
                    step.WriteRange.LengthBytes,
                    partObs?.PartitionNumber ?? step.Target.PartitionNumber ?? 0,
                    partObs?.GptUniqueGuid ?? expectedPartGuid,
                    formattedVol.VolumeGuid,
                    formattedVol.VolumePath,
                    formattedVol.FileSystem);

                return (currentStyle, currentGptGuid, currentMbrSig);
            }

            default:
                throw new InvalidOperationException($"Unhandled storage step '{step.StepKey}'.");
        }
    }

    private void RevalidateStepPreconditions(
        OperationPlan plan,
        PlanStep step,
        DeviceSnapshot liveSnap,
        DiskInfo liveDisk,
        Win32DiskLayoutObservation win32Before,
        long invariantDiskSizeBytes,
        string? invariantUniqueId,
        PartitionStyle expectedCurrentStyle,
        Guid? expectedGptDiskGuid,
        IReadOnlyList<PartitionInfo> initialPreservedPartitions)
    {
        if (liveDisk.SizeBytes != invariantDiskSizeBytes
            || !string.Equals(liveDisk.UniqueId, invariantUniqueId, StringComparison.OrdinalIgnoreCase))
        {
            throw CreateStorageException(
                SysBackErrorId.DeviceIdentityChanged,
                OperationPhase.WriteStarted,
                "Target disk hardware identity or capacity changed during execution.");
        }

        bool isEmptyClearedUsbBeforeMbrInit = step.StepKey == "initialize-usb-mbr"
            && liveDisk.Partitions.Count == 0
            && win32Before.Partitions.Count == 0
            && expectedCurrentStyle is PartitionStyle.Unknown or PartitionStyle.Mbr
            && liveDisk.PartitionStyle is PartitionStyle.Unknown or PartitionStyle.Mbr
            && win32Before.PartitionStyle is PartitionStyle.Unknown or PartitionStyle.Mbr;

        if (!isEmptyClearedUsbBeforeMbrInit
            && (liveDisk.PartitionStyle != expectedCurrentStyle || win32Before.PartitionStyle != expectedCurrentStyle))
        {
            throw CreateStorageException(
                SysBackErrorId.DeviceIdentityChanged,
                OperationPhase.WriteStarted,
                $"Target disk partition style mismatch before '{step.StepKey}' (expected={expectedCurrentStyle}, wmi={liveDisk.PartitionStyle}, win32={win32Before.PartitionStyle}).");
        }

        if (expectedCurrentStyle == PartitionStyle.Gpt
            && expectedGptDiskGuid.HasValue
            && (liveDisk.DiskGuid != expectedGptDiskGuid || win32Before.GptDiskGuid != expectedGptDiskGuid))
        {
            throw CreateStorageException(
                SysBackErrorId.DeviceIdentityChanged,
                OperationPhase.WriteStarted,
                "Target GPT DiskGuid drifted unexpectedly.");
        }

        // Verify no protected range on target disk overlaps this step's write range
        foreach (ProtectedRange pr in plan.ProtectedRanges.Where(r => r.DiskNumber == liveDisk.DiskNumber))
        {
            if (RangesOverlap(pr.Range, step.WriteRange))
            {
                throw CreateStorageException(
                    SysBackErrorId.SourceConflict,
                    OperationPhase.WriteStarted,
                    $"Planned step '{step.StepKey}' overlaps protected range '{pr.Reason}'.");
            }
        }

        if (initialPreservedPartitions.Count > 0)
        {
            VerifyPreservedPartitionsIntact(initialPreservedPartitions, liveDisk);
        }

        // Check step-level preconditions for existing partitions (e.g. Mode A format-windows-ntfs)
        if (!step.Target.IsNew && step.Target.Kind is PlanTargetKind.Partition or PlanTargetKind.Volume)
        {
            string? expectedOffStr = step.Preconditions.FirstOrDefault(p => p.Key == "partition-offset-bytes")?.ExpectedValue;
            string? expectedLenStr = step.Preconditions.FirstOrDefault(p => p.Key == "partition-length-bytes")?.ExpectedValue;
            string? expectedPartGuidStr = step.Preconditions.FirstOrDefault(p => p.Key == "partition-guid")?.ExpectedValue;

            PartitionInfo? livePart = liveDisk.Partitions.FirstOrDefault(p =>
                p.OffsetBytes == step.WriteRange.StartByte && p.LengthBytes == step.WriteRange.LengthBytes);
            Win32PartitionObservation? win32Part = win32Before.Partitions.FirstOrDefault(p =>
                p.OffsetBytes == step.WriteRange.StartByte && p.LengthBytes == step.WriteRange.LengthBytes);

            if (livePart is null || win32Part is null || livePart.IsReadOnly)
            {
                throw CreateStorageException(
                    SysBackErrorId.DeviceIdentityChanged,
                    OperationPhase.Confirmed,
                    $"Target partition for '{step.StepKey}' disappeared or became read-only.");
            }

            if ((expectedOffStr is not null && livePart.OffsetBytes.ToString(CultureInfo.InvariantCulture) != expectedOffStr)
                || (expectedLenStr is not null && livePart.LengthBytes.ToString(CultureInfo.InvariantCulture) != expectedLenStr)
                || (expectedPartGuidStr is not null && (!livePart.UniqueGuid.HasValue || !string.Equals(livePart.UniqueGuid.Value.ToString("D"), expectedPartGuidStr, StringComparison.OrdinalIgnoreCase))))
            {
                throw CreateStorageException(
                    SysBackErrorId.DeviceIdentityChanged,
                    OperationPhase.Confirmed,
                    $"Target partition identity preconditions did not match for '{step.StepKey}'.");
            }

            VolumeInfo? liveVol = FindVolumeByDiskExtent(liveSnap, liveDisk.DiskNumber, step.WriteRange);
            if (liveVol is null || liveVol.IsOffline || liveVol.IsReadOnly)
            {
                throw CreateStorageException(
                    SysBackErrorId.VolumeInUse,
                    OperationPhase.Confirmed,
                    $"Target volume for '{step.StepKey}' is missing, offline, or write-protected.");
            }

            // S3 §4.1 item 4: NEVER rely on MSFT_Volume.Format to block locked BitLocker volumes!
            if (liveVol.BitLockerState == BitLockerState.Locked)
            {
                throw CreateStorageException(
                    SysBackErrorId.RepartitionRequired,
                    OperationPhase.Confirmed,
                    "Target partition is BitLocker-locked; unlock it to verify identity before Mode A format.");
            }

            bool checkNotInUse = step.Preconditions.Any(p => p.Key == "volume-not-in-use" && p.ExpectedValue == "true");
            if (checkNotInUse && !string.IsNullOrWhiteSpace(liveVol.VolumePath))
            {
                if (!_backend.TryProbeVolumeExclusiveAccess(liveVol.VolumePath, out int win32Err))
                {
                    throw CreateStorageException(
                        SysBackErrorId.VolumeInUse,
                        OperationPhase.Confirmed,
                        $"Target volume is currently in use by another process (FSCTL_LOCK_VOLUME win32={win32Err}).",
                        win32Err);
                }
            }
        }
    }

    private static DiskInfo GetAndVerifyEligibleLiveDisk(DeviceSnapshot snapshot, int diskNumber, OperationKind kind)
    {
        DiskInfo? disk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == diskNumber);
        if (disk is null)
        {
            throw CreateStorageException(
                SysBackErrorId.DeviceIdentityChanged,
                OperationPhase.Confirmed,
                $"Target disk {diskNumber} disappeared from live device enumeration.");
        }

        if (disk.IsOffline || disk.IsReadOnly)
        {
            throw CreateStorageException(
                SysBackErrorId.VolumeInUse,
                OperationPhase.Confirmed,
                $"Target disk {diskNumber} is offline or write-protected.");
        }

        if (disk.IsDynamic || disk.IsStorageSpaces || disk.IsVirtual)
        {
            throw CreateStorageException(
                SysBackErrorId.UnsupportedFile,
                OperationPhase.Confirmed,
                $"Target disk {diskNumber} is Dynamic, Storage Spaces, or an OS-mounted virtual disk.");
        }

        if (kind == OperationKind.UsbMedia && (disk.BusType != StorageBusType.Usb || disk.IsSystem || disk.IsBoot))
        {
            throw CreateStorageException(
                SysBackErrorId.BootDiskConflict,
                OperationPhase.Confirmed,
                $"Candidate USB disk {diskNumber} is no longer an eligible external USB device.");
        }

        return disk;
    }

    private static List<PartitionInfo> CaptureInitialPreservedPartitions(OperationPlan plan, DiskInfo initialDisk)
    {
        var preservedRanges = plan.ProtectedRanges
            .Where(r => r.DiskNumber == initialDisk.DiskNumber && r.Reason == "preserved-partition")
            .Select(r => r.Range)
            .ToList();

        if (preservedRanges.Count == 0)
        {
            return [];
        }

        return initialDisk.Partitions
            .Where(p => preservedRanges.Any(r => r.StartByte == p.OffsetBytes && r.LengthBytes == p.LengthBytes))
            .ToList();
    }

    private static void VerifyPreservedPartitionsIntact(IReadOnlyList<PartitionInfo> expectedPreserved, DiskInfo currentDisk)
    {
        foreach (PartitionInfo exp in expectedPreserved)
        {
            PartitionInfo? act = currentDisk.Partitions.FirstOrDefault(p =>
                p.OffsetBytes == exp.OffsetBytes
                && p.LengthBytes == exp.LengthBytes
                && p.UniqueGuid == exp.UniqueGuid
                && p.TypeGuid == exp.TypeGuid
                && p.GptAttributes == exp.GptAttributes);

            if (act is null)
            {
                throw CreateStorageException(
                    SysBackErrorId.DeviceIdentityChanged,
                    OperationPhase.WriteStarted,
                    $"Preserved partition at offset {exp.OffsetBytes} changed or disappeared unexpectedly.");
            }
        }
    }

    private static VolumeInfo? FindVolumeByDiskExtent(DeviceSnapshot snapshot, int diskNumber, ByteRange range) =>
        snapshot.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1
            && v.DiskExtents[0].DiskNumber == diskNumber
            && v.DiskExtents[0].OffsetBytes == range.StartByte
            && v.DiskExtents[0].LengthBytes == range.LengthBytes);

    private static void EnsureProviderSuccess(StorageProviderCallResult result, string stepKey, SysBackErrorId defaultErrorId)
    {
        if (result.IsSuccess)
        {
            return;
        }

        int nativeCode = result.ExtendedErrorCode ?? unchecked((int)result.ReturnValue);
        SysBackErrorId effectiveErrorId = result.ReturnValue switch
        {
            40001u or 40002u => SysBackErrorId.VolumeInUse, // Access denied / resource busy
            41002u or 41003u or 41004u or 41005u or 41006u => SysBackErrorId.DeviceIdentityChanged, // Invalid disk/partition parameter or type (NOT insufficient space!)
            _ => defaultErrorId
        };

        throw CreateStorageException(
            effectiveErrorId,
            OperationPhase.WriteStarted,
            $"Storage WMI operation '{stepKey}' failed (rv={result.ReturnValue}, ext='{result.ExtendedStatusDescription ?? "none"}').",
            nativeCode);
    }

    private static void ReportStep(
        IProgress<StorageExecutionProgress>? progress,
        PlanStep step,
        StorageStepState state,
        double? fraction) =>
        progress?.Report(new StorageExecutionProgress
        {
            StepOrder = step.Order,
            StepKey = step.StepKey,
            State = state,
            Fraction = fraction
        });

    private async Task WriteJournalErrorSafeAsync(Guid operationId, OperationKind kind, PlanStep step, SysBackError error)
    {
        try
        {
            await _journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = kind,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.Error,
                Phase = error.Phase,
                StepOrder = step.Order,
                StepKey = step.StepKey,
                Message = error.Detail,
                Error = error
            }, CancellationToken.None).ConfigureAwait(false);
            await _journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Journal write failure must not mask the original storage exception
        }
    }

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;

    private static SysBackException CreateStorageException(
        SysBackErrorId id,
        OperationPhase phase,
        string detail,
        int? nativeErrorCode = null) =>
        new(new SysBackError
        {
            Id = id,
            Phase = phase,
            NativeErrorCode = nativeErrorCode,
            Detail = detail
        });
}
