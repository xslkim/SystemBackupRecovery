using System.Globalization;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning.Layout;

namespace SysBack.Core.Planning;

/// <summary>
/// 保护规则检查与确定性操作计划生成器（PLAN.md §4.4、§5.1–§5.5；TASKS.md T13）。
/// 只读预览与实际写盘执行共用同一套规则与计划构建纯函数。
/// </summary>
public static class OperationPlanBuilder
{
    /// <summary>
    /// 判断备份清单中的源磁盘、Windows 分区和 ESP 是否能在当前设备快照中唯一匹配（PLAN.md §1.5 第 5 项）。
    /// 无法唯一匹配时返回 null，绝不猜测。
    /// </summary>
    public static RecommendedModeAMatch? TryFindUniqueRecommendedModeAMatch(
        DeviceSnapshot snapshot,
        BackupManifest manifest,
        BootSourceResolution bootSource)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(bootSource);

        if (!bootSource.IsWinPeX64 || !bootSource.IsUefiBoot || bootSource.Kind == BootSourceKind.UnknownOrAmbiguous)
        {
            return null;
        }

        SourcePartition? srcWin = manifest.Source.Partitions.FirstOrDefault(p => p.Role == SourcePartitionRole.Windows);
        List<SourcePartition> srcEsps = manifest.Source.Partitions.Where(p => p.Role == SourcePartitionRole.Esp).ToList();
        if (srcWin is null || srcEsps.Count != 1)
        {
            return null;
        }

        SourcePartition srcEsp = srcEsps[0];
        var matches = new List<RecommendedModeAMatch>();

        foreach (DiskInfo disk in snapshot.Disks)
        {
            if (bootSource.IsDiskProtectedBootMedia(disk))
            {
                continue;
            }

            if (disk.PartitionStyle != PartitionStyle.Gpt
                || disk.IsDynamic
                || disk.IsStorageSpaces
                || disk.IsVirtual
                || disk.IsReadOnly
                || disk.IsOffline
                || !HasReliableUniqueIdentity(snapshot, disk))
            {
                continue;
            }

            PartitionInfo? matchedWin = disk.Partitions.FirstOrDefault(p =>
                p.UniqueGuid == srcWin.UniqueGuid
                && p.OffsetBytes == srcWin.OffsetBytes
                && p.LengthBytes == srcWin.LengthBytes);

            PartitionInfo? matchedEsp = disk.Partitions.FirstOrDefault(p =>
                p.UniqueGuid == srcEsp.UniqueGuid
                && p.OffsetBytes == srcEsp.OffsetBytes
                && p.LengthBytes == srcEsp.LengthBytes);

            if (matchedWin?.UniqueGuid is Guid winGuid && matchedEsp?.UniqueGuid is Guid espGuid)
            {
                matches.Add(new RecommendedModeAMatch
                {
                    TargetDiskNumber = disk.DiskNumber,
                    WindowsPartitionGuid = winGuid,
                    EspPartitionGuid = espGuid,
                });
            }
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    public static PlanningEvaluationResult<OperationPlan> BuildRestoreModeAPlan(RestoreModeAPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidatePeBootEnvironment(request.Snapshot, request.BootSource, out SysBackError? bootError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(bootError!.Id, bootError.Detail!);
        }

        if (!TryValidateEligibleTargetDisk(
                request.Snapshot,
                request.TargetDiskNumber,
                request.BootSource,
                out DiskInfo? targetDisk,
                out SysBackError? diskError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(diskError!.Id, diskError.Detail!);
        }

        if (targetDisk!.PartitionStyle != PartitionStyle.Gpt)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.RepartitionRequired,
                "Mode A requires an existing GPT target disk.");
        }

        if (targetDisk.LogicalSectorSize is null || targetDisk.PhysicalSectorSize is null)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.DeviceIdentityChanged,
                "Target disk sector geometry is unavailable.");
        }

        if (request.BackupEngine == BackupEngineKind.Block &&
            request.RequiredLogicalSectorSize is int reqModeASector &&
            targetDisk.LogicalSectorSize.Value != reqModeASector)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.VersionUnsupported,
                $"Block-level backup requires target disk logical sector size {reqModeASector} B (actual {targetDisk.LogicalSectorSize.Value} B).");
        }

        if (request.TargetWindowsPartitionGuid == Guid.Empty)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Mode A requires an explicit TargetWindowsPartitionGuid.");
        }

        PartitionInfo? winPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == request.TargetWindowsPartitionGuid);
        if (winPart is null || winPart.TypeGuid != LayoutConstants.GptBasicDataTypeGuid)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.RepartitionRequired,
                "Selected target Windows partition does not exist or is not a basic data partition.");
        }

        var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
        if (request.BackupEngine == BackupEngineKind.Block &&
            request.RequiredMinimumWindowsPartitionBytes is long minModeAWinBytes &&
            winPart.LengthBytes < minModeAWinBytes)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.InsufficientSpace,
                $"Block-level backup requires target Windows partition size >= {minModeAWinBytes} bytes (actual {winPart.LengthBytes} bytes).");
        }
        VolumeInfo? winVol = FindVolumeForPartition(request.Snapshot, targetDisk.DiskNumber, winRange);
        bool hasRecognizedOrVerifiedWinIdentity = winVol is not null &&
            (!string.IsNullOrWhiteSpace(winVol.FileSystem) &&
             !string.Equals(winVol.FileSystem, "RAW", StringComparison.OrdinalIgnoreCase) ||
             request.TargetMatchesSourceWindowsPartitionIdentity);

        if (winVol is null
            || winVol.BitLockerState == BitLockerState.Locked
            || !hasRecognizedOrVerifiedWinIdentity
            || winVol.IsOffline
            || winVol.IsReadOnly
            || winPart.IsReadOnly)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.RepartitionRequired,
                "Target Windows partition is locked, read-only, offline, or unrecognizable; unlock it or switch to Mode B.");
        }

        // Resolve ESP option (either reuse existing ESP or create in confirmed unallocated space; never guess among multiple ESPs)
        ModeAEspOption espOption;
        PartitionInfo? existingEspPart = null;
        VolumeInfo? existingEspVol = null;

        if (request.ConfirmedUnallocatedEspRange is ByteRange unallocatedRange)
        {
            if (request.TargetEspPartitionGuid is not null)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.BackupInvalid,
                    "Cannot specify both TargetEspPartitionGuid and ConfirmedUnallocatedEspRange.");
            }

            espOption = ModeAEspOption.CreateInUnallocated(unallocatedRange);
        }
        else
        {
            List<PartitionInfo> diskEsps = targetDisk.Partitions
                .Where(p => p.TypeGuid == LayoutConstants.GptEspTypeGuid)
                .ToList();

            if (request.TargetEspPartitionGuid is null)
            {
                if (diskEsps.Count > 1)
                {
                    return PlanningEvaluationResult<OperationPlan>.Failure(
                        SysBackErrorId.BootRepairRequired,
                        "Target disk contains multiple ESP partitions; user must explicitly select the matching ESP.");
                }

                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.BootRepairRequired,
                    "Mode A requires an explicitly selected ESP partition or a confirmed unallocated range.");
            }

            existingEspPart = targetDisk.Partitions.FirstOrDefault(p =>
                p.UniqueGuid == request.TargetEspPartitionGuid && p.TypeGuid == LayoutConstants.GptEspTypeGuid);
            if (existingEspPart is null)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.BootRepairRequired,
                    "Selected ESP partition was not found on the target disk.");
            }

            var existingEspRange = new ByteRange(existingEspPart.OffsetBytes, existingEspPart.LengthBytes);
            existingEspVol = FindVolumeForPartition(request.Snapshot, targetDisk.DiskNumber, existingEspRange);
            if (existingEspVol is null
                || existingEspVol.BitLockerState == BitLockerState.Locked
                || !string.Equals(existingEspVol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase)
                || existingEspVol.IsOffline
                || existingEspVol.IsReadOnly
                || existingEspPart.IsReadOnly)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.RepartitionRequired,
                    "Selected ESP partition is locked, read-only, or not a readable FAT32 volume.");
            }

            if (request.ReusedEspRequest is null)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.BackupInvalid,
                    "Reusing an existing ESP requires ReusedEspRequest.");
            }

            espOption = ModeAEspOption.ReuseExisting(existingEspRange, request.ReusedEspRequest);
        }

        List<ByteRange> existingRanges = targetDisk.Partitions
            .Select(p => new ByteRange(p.OffsetBytes, p.LengthBytes))
            .ToList();

        LayoutResult<ModeALayoutPlan> layoutResult = PartitionLayoutCalculator.EvaluateModeALayout(new ModeALayoutRequest
        {
            DiskSizeBytes = targetDisk.SizeBytes,
            LogicalSectorSize = targetDisk.LogicalSectorSize.Value,
            PhysicalSectorSize = targetDisk.PhysicalSectorSize.Value,
            ExistingPartitionRanges = existingRanges,
            TargetWindowsRange = winRange,
            WindowsBudget = request.WindowsBudget,
            EspOption = espOption,
        });

        if (!layoutResult.IsSuccess)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                layoutResult.Error!.Id,
                layoutResult.Error.Detail ?? "Mode A layout validation failed.");
        }

        ModeALayoutPlan layout = layoutResult.Value!;
        ByteRange plannedEspRange = layout.EspRange;

        // Check §5.1 conflict table Row 1: active backup and all detected backups must not overlap Windows or ESP target ranges
        List<DetectedBackupLocation> allBackups = MergeDetectedBackups(request.ActiveBackupLocation, request.AllDetectedBackups);
        foreach (DetectedBackupLocation b in allBackups)
        {
            if (b.DiskNumber == targetDisk.DiskNumber
                && (RangesOverlap(b.VolumeRange, winRange) || RangesOverlap(b.VolumeRange, plannedEspRange)))
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.SourceConflict,
                    "Planned Mode A write range overlaps an existing backup volume.");
            }
        }

        // Check ESP archive, journal, and temporary locations are outside planned write ranges
        if (!IsExternalAuxiliaryRangeSafeForModeA(
                request.EspArchiveDestinationDiskNumber,
                request.EspArchiveDestinationRange,
                targetDisk.DiskNumber,
                winRange,
                plannedEspRange))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "ESP archive destination overlaps Mode A planned write range.");
        }

        if (request.JournalDestinationDiskNumber is int jDisk
            && request.JournalDestinationRange is ByteRange jRange
            && !IsExternalAuxiliaryRangeSafeForModeA(jDisk, jRange, targetDisk.DiskNumber, winRange, plannedEspRange))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Journal destination overlaps Mode A planned write range.");
        }

        if (request.TemporaryWorkingDiskNumber is int tDisk
            && request.TemporaryWorkingRange is ByteRange tRange
            && !IsExternalAuxiliaryRangeSafeForModeA(tDisk, tRange, targetDisk.DiskNumber, winRange, plannedEspRange))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Temporary working directory overlaps Mode A planned write range.");
        }

        List<ProtectedRange> protectedRanges = BuildCommonProtectedRanges(
            request.Snapshot,
            request.BootSource,
            allBackups,
            request.JournalDestinationDiskNumber,
            request.JournalDestinationRange,
            request.TemporaryWorkingDiskNumber,
            request.TemporaryWorkingRange);

        protectedRanges.Add(new ProtectedRange
        {
            Reason = "esp-backup-copy",
            DiskNumber = request.EspArchiveDestinationDiskNumber,
            Range = request.EspArchiveDestinationRange,
        });

        foreach (PartitionInfo p in targetDisk.Partitions)
        {
            var r = new ByteRange(p.OffsetBytes, p.LengthBytes);
            if (!RangesOverlap(r, winRange) && !RangesOverlap(r, plannedEspRange))
            {
                protectedRanges.Add(new ProtectedRange
                {
                    Reason = "preserved-partition",
                    DiskNumber = targetDisk.DiskNumber,
                    Range = r,
                });
            }
        }

        IReadOnlyList<StepPrecondition> diskPreconditions = BuildDiskPreconditions(targetDisk);
        var steps = new List<PlanStep>();
        int order = 1;

        if (!layout.CreatesNewEsp && existingEspPart is not null)
        {
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "archive-existing-esp",
                Target = BuildExistingPartitionTarget(targetDisk, existingEspPart, existingEspVol),
                WriteRange = new ByteRange(existingEspPart.OffsetBytes, 0), // Read-only source archive before any mutation
                Preconditions = [.. diskPreconditions, .. BuildPartitionPreconditions(existingEspPart, existingEspVol)],
            });
        }
        else
        {
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "create-esp-partition",
                Target = new PlanTarget
                {
                    Kind = PlanTargetKind.Partition,
                    DiskNumber = targetDisk.DiskNumber,
                    DiskUniqueId = targetDisk.UniqueId,
                    DiskGuid = targetDisk.DiskGuid,
                    IsNew = true,
                },
                WriteRange = plannedEspRange,
                Preconditions = diskPreconditions,
            });
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "format-esp-fat32",
                Target = new PlanTarget
                {
                    Kind = PlanTargetKind.Volume,
                    DiskNumber = targetDisk.DiskNumber,
                    DiskUniqueId = targetDisk.UniqueId,
                    DiskGuid = targetDisk.DiskGuid,
                    IsNew = true,
                },
                WriteRange = plannedEspRange,
                Preconditions = diskPreconditions,
            });
        }

        PlanTarget winTarget = BuildExistingPartitionTarget(targetDisk, winPart, winVol);
        IReadOnlyList<StepPrecondition> winPreconditions = [.. diskPreconditions, .. BuildPartitionPreconditions(winPart, winVol)];

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "format-windows-ntfs",
            Target = winTarget,
            WriteRange = winRange,
            Preconditions = winPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "apply-windows-image",
            Target = winTarget,
            WriteRange = winRange,
            Preconditions = winPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "verify-mounted-devices",
            Target = winTarget,
            WriteRange = winRange,
            Preconditions = winPreconditions,
        });

        PlanTarget espWriteTarget = !layout.CreatesNewEsp && existingEspPart is not null
            ? BuildExistingPartitionTarget(targetDisk, existingEspPart, existingEspVol)
            : new PlanTarget
            {
                Kind = PlanTargetKind.Volume,
                DiskNumber = targetDisk.DiskNumber,
                DiskUniqueId = targetDisk.UniqueId,
                DiskGuid = targetDisk.DiskGuid,
                IsNew = true,
            };

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "rebuild-uefi-boot",
            Target = espWriteTarget,
            WriteRange = plannedEspRange,
            Preconditions = diskPreconditions,
        });

        string initialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(request.Snapshot, targetDisk.DiskNumber);
        string planDigest = LayoutDigestCalculator.ComputePlanDigest(OperationKind.RestoreModeA, steps, protectedRanges);

        return PlanningEvaluationResult<OperationPlan>.Success(new OperationPlan
        {
            PlanId = request.DeterministicPlanId ?? Guid.NewGuid(),
            Kind = OperationKind.RestoreModeA,
            Steps = steps,
            ProtectedRanges = protectedRanges,
            InitialLayoutDigest = initialDigest,
            PlanDigest = planDigest,
        });
    }

    public static PlanningEvaluationResult<OperationPlan> BuildRestoreModeBPlan(RestoreModeBPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidatePeBootEnvironment(request.Snapshot, request.BootSource, out SysBackError? bootError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(bootError!.Id, bootError.Detail!);
        }

        if (!TryValidateEligibleTargetDisk(
                request.Snapshot,
                request.TargetDiskNumber,
                request.BootSource,
                out DiskInfo? targetDisk,
                out SysBackError? diskError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(diskError!.Id, diskError.Detail!);
        }

        if (targetDisk!.LogicalSectorSize is null || targetDisk.PhysicalSectorSize is null)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.DeviceIdentityChanged,
                "Target disk sector geometry is unavailable.");
        }

        if (request.BackupEngine == BackupEngineKind.Block &&
            request.RequiredLogicalSectorSize is int reqModeBSector &&
            targetDisk.LogicalSectorSize.Value != reqModeBSector)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.VersionUnsupported,
                $"Block-level backup requires target disk logical sector size {reqModeBSector} B (actual {targetDisk.LogicalSectorSize.Value} B).");
        }

        // §5.1 Table Row 2: Mode B rejects if ANY partition on target disk holds ANY backup (including when using an external copy!)
        List<DetectedBackupLocation> allBackups = MergeDetectedBackups(request.ActiveBackupLocation, request.AllDetectedBackups);
        if (allBackups.Any(b => b.DiskNumber == targetDisk.DiskNumber))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Target physical disk contains a recognized or residual SysBack backup; Mode B whole-disk clear is prohibited.");
        }

        if (request.JournalDestinationDiskNumber == targetDisk.DiskNumber
            || request.TemporaryWorkingDiskNumber == targetDisk.DiskNumber)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Journal or temporary working location cannot reside on the Mode B target disk.");
        }

        // §5.1 & §10: Every locked or unrecognized non-MSR partition on target disk must have explicit per-partition acknowledgment
        foreach (PartitionInfo part in targetDisk.Partitions)
        {
            if (part.TypeGuid == LayoutConstants.GptMsrTypeGuid)
            {
                continue;
            }

            var partRange = new ByteRange(part.OffsetBytes, part.LengthBytes);
            VolumeInfo? vol = FindVolumeForPartition(request.Snapshot, targetDisk.DiskNumber, partRange);
            bool isInspectable = vol is not null
                && vol.BitLockerState != BitLockerState.Locked
                && !string.IsNullOrWhiteSpace(vol.FileSystem)
                && !vol.IsOffline;

            if (!isInspectable)
            {
                bool acknowledged = request.AcknowledgedUninspectedPartitionRanges.Any(ack => ack == partRange);
                if (!acknowledged)
                {
                    return PlanningEvaluationResult<OperationPlan>.Failure(
                        SysBackErrorId.VolumeInUse,
                        $"Uninspected or locked partition at offset {part.OffsetBytes} (length {part.LengthBytes}) requires explicit user acknowledgment before Mode B clear.");
                }
            }
        }

        WindowsSpaceBudgetRequest effectiveModeBBudget =
            request.BackupEngine == BackupEngineKind.Block && request.RequiredMinimumWindowsPartitionBytes is long minModeBWinBytes
                ? request.WindowsBudget with
                {
                    MinimumOsPartitionBytes = Math.Max(request.WindowsBudget.MinimumOsPartitionBytes, minModeBWinBytes)
                }
                : request.WindowsBudget;

        LayoutResult<ModeBLayoutPlan> layoutResult = PartitionLayoutCalculator.CalculateModeBLayout(new ModeBLayoutRequest
        {
            DiskSizeBytes = targetDisk.SizeBytes,
            LogicalSectorSize = targetDisk.LogicalSectorSize.Value,
            PhysicalSectorSize = targetDisk.PhysicalSectorSize.Value,
            WindowsBudget = effectiveModeBBudget,
            WinReContentSizeBytes = request.WinReContentSizeBytes,
            SizingPolicy = request.SizingPolicy,
            SourceWindowsPartitionLengthBytes = request.SourceWindowsPartitionLengthBytes,
        });

        if (!layoutResult.IsSuccess)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                layoutResult.Error!.Id,
                layoutResult.Error.Detail ?? "Mode B layout calculation failed.");
        }

        ModeBLayoutPlan layout = layoutResult.Value!;
        if (request.BackupEngine == BackupEngineKind.Block &&
            request.RequiredMinimumWindowsPartitionBytes is long minWinExact)
        {
            PlannedPartition? winPlannedCheck = layout.Partitions.FirstOrDefault(p => p.Role == PlannedPartitionRole.Windows);
            if (winPlannedCheck is null || winPlannedCheck.LengthBytes < minWinExact)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    $"Block-level Mode B target Windows partition ({winPlannedCheck?.LengthBytes ?? 0} bytes) is smaller than source Windows partition ({minWinExact} bytes).");
            }
        }
        List<ProtectedRange> protectedRanges = BuildCommonProtectedRanges(
            request.Snapshot,
            request.BootSource,
            allBackups,
            request.JournalDestinationDiskNumber,
            request.JournalDestinationRange,
            request.TemporaryWorkingDiskNumber,
            request.TemporaryWorkingRange);

        IReadOnlyList<StepPrecondition> diskPreconditions = BuildDiskPreconditions(targetDisk);
        var wholeDiskTarget = new PlanTarget
        {
            Kind = PlanTargetKind.Disk,
            DiskNumber = targetDisk.DiskNumber,
            DiskUniqueId = targetDisk.UniqueId,
            DiskGuid = targetDisk.DiskGuid,
            IsNew = false,
        };
        var wholeDiskRange = new ByteRange(0, targetDisk.SizeBytes);

        var steps = new List<PlanStep>();
        int order = 1;

        if (targetDisk.PartitionStyle != PartitionStyle.Unknown || targetDisk.Partitions.Count > 0)
        {
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "clear-disk",
                Target = wholeDiskTarget,
                WriteRange = wholeDiskRange,
                Preconditions = diskPreconditions,
            });
        }

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "initialize-gpt",
            Target = wholeDiskTarget,
            WriteRange = wholeDiskRange,
            Preconditions = diskPreconditions,
        });

        PlannedPartition? plannedEsp = null;
        PlannedPartition? plannedWin = null;
        PlannedPartition? plannedWinRe = null;

        foreach (PlannedPartition p in layout.Partitions)
        {
            string roleSlug = p.Role switch
            {
                PlannedPartitionRole.Esp => "esp",
                PlannedPartitionRole.Msr => "msr",
                PlannedPartitionRole.Windows => "windows",
                PlannedPartitionRole.WinRe => "winre",
                _ => "partition",
            };

            var newPartTarget = new PlanTarget
            {
                Kind = PlanTargetKind.Partition,
                DiskNumber = targetDisk.DiskNumber,
                DiskUniqueId = targetDisk.UniqueId,
                IsNew = true,
            };

            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = $"create-{roleSlug}-partition",
                Target = newPartTarget,
                WriteRange = p.Range,
                Preconditions = diskPreconditions,
            });

            if (p.Role != PlannedPartitionRole.Msr)
            {
                steps.Add(new PlanStep
                {
                    Order = order++,
                    StepKey = $"format-{roleSlug}-{p.FileSystem.ToLowerInvariant()}",
                    Target = newPartTarget with { Kind = PlanTargetKind.Volume },
                    WriteRange = p.Range,
                    Preconditions = diskPreconditions,
                });
            }

            if (p.Role == PlannedPartitionRole.Esp)
            {
                plannedEsp = p;
            }
            else if (p.Role == PlannedPartitionRole.Windows)
            {
                plannedWin = p;
            }
            else if (p.Role == PlannedPartitionRole.WinRe)
            {
                plannedWinRe = p;
            }
        }

        var newWinVolTarget = new PlanTarget
        {
            Kind = PlanTargetKind.Volume,
            DiskNumber = targetDisk.DiskNumber,
            DiskUniqueId = targetDisk.UniqueId,
            IsNew = true,
        };

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "apply-windows-image",
            Target = newWinVolTarget,
            WriteRange = plannedWin!.Range,
            Preconditions = diskPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "fix-mounted-devices",
            Target = newWinVolTarget,
            WriteRange = plannedWin.Range,
            Preconditions = diskPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "rebuild-uefi-boot",
            Target = newWinVolTarget,
            WriteRange = plannedEsp!.Range,
            Preconditions = diskPreconditions,
        });

        if (plannedWinRe is not null)
        {
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "deploy-and-configure-winre",
                Target = newWinVolTarget,
                WriteRange = plannedWinRe.Range,
                Preconditions = diskPreconditions,
            });
        }

        string initialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(request.Snapshot, targetDisk.DiskNumber);
        string planDigest = LayoutDigestCalculator.ComputePlanDigest(OperationKind.RestoreModeB, steps, protectedRanges);

        return PlanningEvaluationResult<OperationPlan>.Success(new OperationPlan
        {
            PlanId = request.DeterministicPlanId ?? Guid.NewGuid(),
            Kind = OperationKind.RestoreModeB,
            Steps = steps,
            ProtectedRanges = protectedRanges,
            InitialLayoutDigest = initialDigest,
            PlanDigest = planDigest,
        });
    }

    public static PlanningEvaluationResult<OperationPlan> BuildUsbMediaPlan(UsbMediaPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        DiskInfo? usbDisk = request.Snapshot.Disks.FirstOrDefault(d => d.DiskNumber == request.CandidateUsbDiskNumber);
        if (usbDisk is null)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.DeviceIdentityChanged,
                $"Candidate USB disk {request.CandidateUsbDiskNumber} was not found.");
        }

        if (usbDisk.IsSystem || usbDisk.IsBoot)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.BootDiskConflict,
                "Candidate disk contains the running system or boot partition.");
        }

        if (usbDisk.BusType != StorageBusType.Usb)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                $"Candidate disk bus type is '{usbDisk.BusType}'; USB media writer only accepts USB storage devices.");
        }

        if (usbDisk.IsDynamic || usbDisk.IsStorageSpaces || usbDisk.IsVirtual)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.UnsupportedFile,
                "Dynamic, Storage Spaces, or file-backed virtual disks cannot be used for USB media.");
        }

        if (usbDisk.IsReadOnly || usbDisk.IsOffline)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.VolumeInUse,
                "Candidate USB disk is write-protected or offline.");
        }

        if (!HasReliableUniqueIdentity(request.Snapshot, usbDisk))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.DeviceIdentityChanged,
                "Candidate USB disk does not report a unique verifiable identifier.");
        }

        if (request.RunningProgramDiskNumbers.Contains(usbDisk.DiskNumber)
            || request.TemporaryWorkingDiskNumbers.Contains(usbDisk.DiskNumber)
            || request.PayloadSourceDiskNumbers.Contains(usbDisk.DiskNumber))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Candidate USB disk hosts the running program, temporary files, or payload source.");
        }

        if (request.AllDetectedBackups.Any(b => b.DiskNumber == usbDisk.DiskNumber))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "Candidate USB disk contains a SysBack backup or suspected residual backup.");
        }

        // §4.4 Item 2: Every existing data partition/volume on the candidate USB disk must be inspectable and unlocked
        List<VolumeInfo> usbVolumes = request.Snapshot.Volumes
            .Where(v => v.DiskExtents.Any(e => e.DiskNumber == usbDisk.DiskNumber))
            .ToList();

        foreach (VolumeInfo vol in usbVolumes)
        {
            if (vol.BitLockerState == BitLockerState.Locked || vol.IsOffline)
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.VolumeInUse,
                    "Candidate USB disk contains a locked or uninspectable volume; refusing to clear.");
            }

            if (string.IsNullOrWhiteSpace(vol.FileSystem))
            {
                // Removable USB flash drives with 0 partitions expose a synthetic whole-disk RAW placeholder volume (Offset == 0)
                if (usbDisk.Partitions.Count == 0 &&
                    vol.DiskExtents.All(e => e.DiskNumber != usbDisk.DiskNumber || e.OffsetBytes == 0))
                {
                    continue;
                }

                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.VolumeInUse,
                    "Candidate USB disk contains a locked or uninspectable volume; refusing to clear.");
            }
        }

        foreach (PartitionInfo part in usbDisk.Partitions)
        {
            if (part.TypeGuid == LayoutConstants.GptMsrTypeGuid)
            {
                continue;
            }

            var partRange = new ByteRange(part.OffsetBytes, part.LengthBytes);
            VolumeInfo? mapped = FindVolumeForPartition(request.Snapshot, usbDisk.DiskNumber, partRange);
            if (mapped is null || mapped.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(mapped.FileSystem))
            {
                return PlanningEvaluationResult<OperationPlan>.Failure(
                    SysBackErrorId.VolumeInUse,
                    "Candidate USB disk contains an unmounted or uninspectable partition; refusing to clear.");
            }
        }

        LayoutResult<UsbMediaLayoutPlan> layoutResult = PartitionLayoutCalculator.CalculateUsbLayout(request.LayoutRequest with
        {
            DiskSizeBytes = usbDisk.SizeBytes,
            LogicalSectorSize = usbDisk.LogicalSectorSize ?? request.LayoutRequest.LogicalSectorSize,
            PhysicalSectorSize = usbDisk.PhysicalSectorSize ?? request.LayoutRequest.PhysicalSectorSize,
        });

        if (!layoutResult.IsSuccess)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                layoutResult.Error!.Id,
                layoutResult.Error.Detail ?? "USB layout calculation failed.");
        }

        UsbMediaLayoutPlan layout = layoutResult.Value!;

        var protectedRanges = new List<ProtectedRange>();
        foreach (DiskInfo otherDisk in request.Snapshot.Disks.Where(d => d.DiskNumber != usbDisk.DiskNumber))
        {
            if (otherDisk.IsSystem || otherDisk.IsBoot)
            {
                protectedRanges.Add(new ProtectedRange
                {
                    Reason = "system-boot-disk",
                    DiskNumber = otherDisk.DiskNumber,
                    Range = new ByteRange(0, otherDisk.SizeBytes),
                });
            }
        }

        foreach (DetectedBackupLocation b in request.AllDetectedBackups)
        {
            protectedRanges.Add(new ProtectedRange
            {
                Reason = "backup-volume",
                DiskNumber = b.DiskNumber,
                Range = b.VolumeRange,
            });
        }

        IReadOnlyList<StepPrecondition> diskPreconditions = BuildDiskPreconditions(usbDisk);
        var wholeUsbTarget = new PlanTarget
        {
            Kind = PlanTargetKind.Disk,
            DiskNumber = usbDisk.DiskNumber,
            DiskUniqueId = usbDisk.UniqueId,
            DiskGuid = usbDisk.DiskGuid,
            IsNew = false,
        };
        var wholeUsbRange = new ByteRange(0, usbDisk.SizeBytes);

        var bootRange = new ByteRange(layout.BootPartition.OffsetBytes, layout.BootPartition.LengthBytes);
        var newUsbPartTarget = new PlanTarget
        {
            Kind = PlanTargetKind.Partition,
            DiskNumber = usbDisk.DiskNumber,
            DiskUniqueId = usbDisk.UniqueId,
            IsNew = true,
        };

        var steps = new List<PlanStep>();
        int order = 1;

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "clear-usb-disk",
            Target = wholeUsbTarget,
            WriteRange = wholeUsbRange,
            Preconditions = diskPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "initialize-usb-mbr",
            Target = wholeUsbTarget,
            WriteRange = wholeUsbRange,
            Preconditions = diskPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "create-usb-boot-partition",
            Target = newUsbPartTarget,
            WriteRange = bootRange,
            Preconditions = diskPreconditions,
        });

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "format-usb-boot-fat32",
            Target = newUsbPartTarget with { Kind = PlanTargetKind.Volume },
            WriteRange = bootRange,
            Preconditions = diskPreconditions,
        });

        if (layout.DataPartition is UsbPlannedPartition dataPart)
        {
            var dataRange = new ByteRange(dataPart.OffsetBytes, dataPart.LengthBytes);
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = "create-usb-data-partition",
                Target = newUsbPartTarget,
                WriteRange = dataRange,
                Preconditions = diskPreconditions,
            });
            steps.Add(new PlanStep
            {
                Order = order++,
                StepKey = $"format-usb-data-{dataPart.FileSystem.ToLowerInvariant()}",
                Target = newUsbPartTarget with { Kind = PlanTargetKind.Volume },
                WriteRange = dataRange,
                Preconditions = diskPreconditions,
            });
        }

        steps.Add(new PlanStep
        {
            Order = order++,
            StepKey = "copy-and-verify-payload",
            Target = newUsbPartTarget with { Kind = PlanTargetKind.Volume },
            WriteRange = bootRange,
            Preconditions = diskPreconditions,
        });

        string initialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(request.Snapshot, usbDisk.DiskNumber);
        string planDigest = LayoutDigestCalculator.ComputePlanDigest(OperationKind.UsbMedia, steps, protectedRanges);

        return PlanningEvaluationResult<OperationPlan>.Success(new OperationPlan
        {
            PlanId = request.DeterministicPlanId ?? Guid.NewGuid(),
            Kind = OperationKind.UsbMedia,
            Steps = steps,
            ProtectedRanges = protectedRanges,
            InitialLayoutDigest = initialDigest,
            PlanDigest = planDigest,
        });
    }

    public static PlanningEvaluationResult<OperationPlan> BuildBootRepairPlan(BootRepairPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!ValidatePeBootEnvironment(request.Snapshot, request.BootSource, out SysBackError? bootError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(bootError!.Id, bootError.Detail!);
        }

        if (!TryValidateEligibleTargetDisk(
                request.Snapshot,
                request.TargetDiskNumber,
                request.BootSource,
                out DiskInfo? targetDisk,
                out SysBackError? diskError))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(diskError!.Id, diskError.Detail!);
        }

        if (targetDisk!.PartitionStyle != PartitionStyle.Gpt)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.RepartitionRequired,
                "Boot repair requires a GPT disk.");
        }

        PartitionInfo? winPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == request.TargetWindowsPartitionGuid);
        PartitionInfo? espPart = targetDisk.Partitions.FirstOrDefault(p =>
            p.UniqueGuid == request.TargetEspPartitionGuid && p.TypeGuid == LayoutConstants.GptEspTypeGuid);

        if (winPart is null || espPart is null)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.BootRepairRequired,
                "Selected Windows or ESP partition does not exist on target disk.");
        }

        var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
        var espRange = new ByteRange(espPart.OffsetBytes, espPart.LengthBytes);
        VolumeInfo? winVol = FindVolumeForPartition(request.Snapshot, targetDisk.DiskNumber, winRange);
        VolumeInfo? espVol = FindVolumeForPartition(request.Snapshot, targetDisk.DiskNumber, espRange);

        if (winVol is null || winVol.BitLockerState == BitLockerState.Locked || string.IsNullOrWhiteSpace(winVol.FileSystem)
            || espVol is null || espVol.BitLockerState == BitLockerState.Locked || !string.Equals(espVol.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.BootRepairRequired,
                "Target Windows or ESP volume is locked or unreadable.");
        }

        LayoutResult<ReusedEspEvaluation> espEval = PartitionLayoutCalculator.EvaluateReusedEsp(request.ReusedEspRequest);
        if (!espEval.IsSuccess)
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(espEval.Error!.Id, espEval.Error.Detail ?? "ESP space insufficient.");
        }

        if (!IsExternalAuxiliaryRangeSafeForModeA(
                request.EspArchiveDestinationDiskNumber,
                request.EspArchiveDestinationRange,
                targetDisk.DiskNumber,
                winRange,
                espRange))
        {
            return PlanningEvaluationResult<OperationPlan>.Failure(
                SysBackErrorId.SourceConflict,
                "ESP archive destination overlaps target Windows or ESP range.");
        }

        List<ProtectedRange> protectedRanges = BuildCommonProtectedRanges(
            request.Snapshot,
            request.BootSource,
            request.AllDetectedBackups,
            null,
            null,
            null,
            null);

        IReadOnlyList<StepPrecondition> diskPreconditions = BuildDiskPreconditions(targetDisk);
        var steps = new List<PlanStep>
        {
            new()
            {
                Order = 1,
                StepKey = "archive-existing-esp",
                Target = BuildExistingPartitionTarget(targetDisk, espPart, espVol),
                WriteRange = new ByteRange(espRange.StartByte, 0),
                Preconditions = [.. diskPreconditions, .. BuildPartitionPreconditions(espPart, espVol)],
            },
            new()
            {
                Order = 2,
                StepKey = "verify-mounted-devices",
                Target = BuildExistingPartitionTarget(targetDisk, winPart, winVol),
                WriteRange = winRange,
                Preconditions = [.. diskPreconditions, .. BuildPartitionPreconditions(winPart, winVol)],
            },
            new()
            {
                Order = 3,
                StepKey = "rebuild-uefi-boot",
                Target = BuildExistingPartitionTarget(targetDisk, espPart, espVol),
                WriteRange = espRange,
                Preconditions = [.. diskPreconditions, .. BuildPartitionPreconditions(espPart, espVol)],
            },
        };

        string initialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(request.Snapshot, targetDisk.DiskNumber);
        string planDigest = LayoutDigestCalculator.ComputePlanDigest(OperationKind.BootRepair, steps, protectedRanges);

        return PlanningEvaluationResult<OperationPlan>.Success(new OperationPlan
        {
            PlanId = request.DeterministicPlanId ?? Guid.NewGuid(),
            Kind = OperationKind.BootRepair,
            Steps = steps,
            ProtectedRanges = protectedRanges,
            InitialLayoutDigest = initialDigest,
            PlanDigest = planDigest,
        });
    }

    public static bool HasReliableUniqueIdentity(DeviceSnapshot snapshot, DiskInfo disk)
    {
        if (!string.IsNullOrWhiteSpace(disk.UniqueId))
        {
            int sameIdCount = snapshot.Disks.Count(d =>
                string.Equals(d.UniqueId, disk.UniqueId, StringComparison.OrdinalIgnoreCase));
            if (sameIdCount == 1)
            {
                return true;
            }
        }

        if (disk.DiskGuid is Guid diskGuid && diskGuid != Guid.Empty && !string.IsNullOrWhiteSpace(disk.DeviceInstanceId))
        {
            int sameGuidCount = snapshot.Disks.Count(d => d.DiskGuid == diskGuid);
            int sameInstanceCount = snapshot.Disks.Count(d =>
                string.Equals(d.DeviceInstanceId, disk.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
            if (sameGuidCount == 1 && sameInstanceCount == 1)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ValidatePeBootEnvironment(
        DeviceSnapshot snapshot,
        BootSourceResolution bootSource,
        out SysBackError? error)
    {
        if (!bootSource.IsWinPeX64 || !bootSource.IsUefiBoot)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.Verified,
                Detail = "Recovery write operations are only allowed in 64-bit WinPE booted in UEFI mode.",
            };
            return false;
        }

        if (bootSource.Kind == BootSourceKind.UnknownOrAmbiguous)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.BootDiskConflict,
                Phase = OperationPhase.Verified,
                Detail = $"WinPE boot source could not be uniquely identified ({bootSource.DiagnosticReason ?? "unknown"}); writes are prohibited.",
            };
            return false;
        }

        if (bootSource.Kind == BootSourceKind.PhysicalDisk)
        {
            DiskInfo? bootDisk = bootSource.BootDiskNumber is int bootNum
                ? snapshot.Disks.FirstOrDefault(d => d.DiskNumber == bootNum)
                : null;
            if (bootDisk is null)
            {
                error = new SysBackError
                {
                    Id = SysBackErrorId.BootDiskConflict,
                    Phase = OperationPhase.Verified,
                    Detail = "Resolved WinPE physical boot disk was not found in current device snapshot.",
                };
                return false;
            }

            if (!string.IsNullOrWhiteSpace(bootSource.BootDiskUniqueId) &&
                !string.IsNullOrWhiteSpace(bootDisk.UniqueId) &&
                !string.Equals(bootDisk.UniqueId.Trim(), bootSource.BootDiskUniqueId, StringComparison.OrdinalIgnoreCase))
            {
                error = new SysBackError
                {
                    Id = SysBackErrorId.BootDiskConflict,
                    Phase = OperationPhase.Verified,
                    Detail = "Physical disk number previously held by WinPE boot USB now belongs to a different disk; refresh boot source before writing.",
                };
                return false;
            }
        }
        else if (bootSource.Kind == BootSourceKind.OpticalDrive)
        {
            VolumeInfo? opticalVol = snapshot.Volumes.FirstOrDefault(v => v.VolumeGuid == bootSource.OpticalVolumeGuid);
            if (opticalVol is null || !opticalVol.IsReadOnly || opticalVol.DiskExtents.Count > 0)
            {
                error = new SysBackError
                {
                    Id = SysBackErrorId.BootDiskConflict,
                    Phase = OperationPhase.Verified,
                    Detail = "Optical boot source volume is missing, writable, or unexpectedly mapped to a physical hard disk.",
                };
                return false;
            }
        }
        else if (bootSource.Kind != BootSourceKind.DetachedAfterRamdiskBoot)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.BootDiskConflict,
                Phase = OperationPhase.Verified,
                Detail = $"Unsupported WinPE boot source kind '{bootSource.Kind}'.",
            };
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryValidateEligibleTargetDisk(
        DeviceSnapshot snapshot,
        int targetDiskNumber,
        BootSourceResolution bootSource,
        out DiskInfo? targetDisk,
        out SysBackError? error)
    {
        targetDisk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == targetDiskNumber);
        if (targetDisk is null)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Detail = $"Target disk {targetDiskNumber} does not exist in device snapshot.",
            };
            return false;
        }

        if (bootSource.IsDiskProtectedBootMedia(targetDisk))
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.BootDiskConflict,
                Phase = OperationPhase.Verified,
                Detail = "Target disk is the currently booted rescue media disk.",
            };
            return false;
        }

        if (targetDisk.IsDynamic || targetDisk.IsStorageSpaces || targetDisk.IsVirtual)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.UnsupportedFile,
                Phase = OperationPhase.Verified,
                Detail = "Target disk is Dynamic, Storage Spaces, or an OS-mounted file-backed virtual disk.",
            };
            return false;
        }

        if (targetDisk.IsOffline || targetDisk.IsReadOnly)
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.VolumeInUse,
                Phase = OperationPhase.Verified,
                Detail = "Target disk is offline or write-protected.",
            };
            return false;
        }

        if (!HasReliableUniqueIdentity(snapshot, targetDisk))
        {
            error = new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Detail = "Target disk has no reliable unique identifier.",
            };
            return false;
        }

        error = null;
        return true;
    }

    private static VolumeInfo? FindVolumeForPartition(DeviceSnapshot snapshot, int diskNumber, ByteRange partitionRange) =>
        snapshot.Volumes.FirstOrDefault(v =>
            v.DiskExtents.Count == 1
            && v.DiskExtents[0].DiskNumber == diskNumber
            && v.DiskExtents[0].OffsetBytes == partitionRange.StartByte
            && v.DiskExtents[0].LengthBytes == partitionRange.LengthBytes);

    private static List<DetectedBackupLocation> MergeDetectedBackups(
        DetectedBackupLocation active,
        IReadOnlyList<DetectedBackupLocation> all)
    {
        var list = new List<DetectedBackupLocation>(all.Count + 1) { active };
        foreach (DetectedBackupLocation item in all)
        {
            if (item != active)
            {
                list.Add(item);
            }
        }

        return list;
    }

    private static bool IsExternalAuxiliaryRangeSafeForModeA(
        int auxDiskNumber,
        ByteRange auxRange,
        int targetDiskNumber,
        ByteRange targetWinRange,
        ByteRange targetEspRange)
    {
        if (auxRange.LengthBytes <= 0 || auxRange.StartByte < 0)
        {
            return false;
        }

        if (auxDiskNumber != targetDiskNumber)
        {
            return true;
        }

        return !RangesOverlap(auxRange, targetWinRange) && !RangesOverlap(auxRange, targetEspRange);
    }

    private static List<ProtectedRange> BuildCommonProtectedRanges(
        DeviceSnapshot snapshot,
        BootSourceResolution bootSource,
        IReadOnlyList<DetectedBackupLocation> allBackups,
        int? journalDisk,
        ByteRange? journalRange,
        int? tempDisk,
        ByteRange? tempRange)
    {
        var ranges = new List<ProtectedRange>();

        foreach (DiskInfo disk in snapshot.Disks)
        {
            if (bootSource.IsDiskProtectedBootMedia(disk))
            {
                ranges.Add(new ProtectedRange
                {
                    Reason = "boot-media",
                    DiskNumber = disk.DiskNumber,
                    Range = new ByteRange(0, disk.SizeBytes),
                });
            }
        }

        foreach (DetectedBackupLocation b in allBackups)
        {
            ranges.Add(new ProtectedRange
            {
                Reason = "backup-volume",
                DiskNumber = b.DiskNumber,
                Range = b.VolumeRange,
            });
        }

        if (journalDisk is int jDisk && journalRange is ByteRange jRange)
        {
            ranges.Add(new ProtectedRange
            {
                Reason = "journal",
                DiskNumber = jDisk,
                Range = jRange,
            });
        }

        if (tempDisk is int tDisk && tempRange is ByteRange tRange)
        {
            ranges.Add(new ProtectedRange
            {
                Reason = "temporary",
                DiskNumber = tDisk,
                Range = tRange,
            });
        }

        return ranges;
    }

    private static IReadOnlyList<StepPrecondition> BuildDiskPreconditions(DiskInfo disk)
    {
        var list = new List<StepPrecondition>
        {
            new()
            {
                Key = "disk-size-bytes",
                ExpectedValue = disk.SizeBytes.ToString(CultureInfo.InvariantCulture),
            },
            new()
            {
                Key = "disk-partition-style",
                ExpectedValue = disk.PartitionStyle.ToString(),
            },
        };

        if (!string.IsNullOrWhiteSpace(disk.UniqueId))
        {
            list.Add(new StepPrecondition
            {
                Key = "disk-unique-id",
                ExpectedValue = disk.UniqueId,
            });
        }

        if (disk.DiskGuid is Guid diskGuid)
        {
            list.Add(new StepPrecondition
            {
                Key = "disk-guid",
                ExpectedValue = diskGuid.ToString("D"),
            });
        }

        return list;
    }

    private static IReadOnlyList<StepPrecondition> BuildPartitionPreconditions(PartitionInfo part, VolumeInfo? vol)
    {
        var list = new List<StepPrecondition>
        {
            new()
            {
                Key = "partition-offset-bytes",
                ExpectedValue = part.OffsetBytes.ToString(CultureInfo.InvariantCulture),
            },
            new()
            {
                Key = "partition-length-bytes",
                ExpectedValue = part.LengthBytes.ToString(CultureInfo.InvariantCulture),
            },
            new()
            {
                Key = "volume-not-in-use",
                ExpectedValue = "true",
            },
        };

        if (part.UniqueGuid is Guid partGuid)
        {
            list.Add(new StepPrecondition
            {
                Key = "partition-guid",
                ExpectedValue = partGuid.ToString("D"),
            });
        }

        if (vol?.VolumeGuid is Guid volGuid)
        {
            list.Add(new StepPrecondition
            {
                Key = "volume-guid",
                ExpectedValue = volGuid.ToString("D"),
            });
        }

        return list;
    }

    private static PlanTarget BuildExistingPartitionTarget(DiskInfo disk, PartitionInfo part, VolumeInfo? vol) =>
        new()
        {
            Kind = PlanTargetKind.Partition,
            DiskNumber = disk.DiskNumber,
            DiskUniqueId = disk.UniqueId,
            DiskGuid = disk.DiskGuid,
            PartitionGuid = part.UniqueGuid,
            PartitionNumber = part.PartitionNumber,
            VolumeGuid = vol?.VolumeGuid,
            IsNew = false,
        };

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;
}
