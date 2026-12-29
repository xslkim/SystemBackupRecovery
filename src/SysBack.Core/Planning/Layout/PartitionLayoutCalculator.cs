using System.Numerics;
using SysBack.Core.Diagnostics;

namespace SysBack.Core.Planning.Layout;

/// <summary>
/// 分区布局与容量纯函数计算器（PLAN.md §4.4 第 3 项、§5.2、§5.3；TASKS.md T11）。
/// 全部使用字节整数运算并检查溢出，相同输入恒产生相同输出。
/// </summary>
public static class PartitionLayoutCalculator
{
    public static LayoutResult<GptUsableBounds> CalculateGptUsableBounds(
        long diskSizeBytes,
        int logicalSectorSize,
        int physicalSectorSize)
    {
        if (!IsValidSectorGeometry(logicalSectorSize, physicalSectorSize))
        {
            return LayoutResult<GptUsableBounds>.Failure(
                SysBackErrorId.BackupInvalid,
                $"Invalid disk sector geometry ({logicalSectorSize}/{physicalSectorSize}).");
        }

        if (diskSizeBytes <= 0)
        {
            return LayoutResult<GptUsableBounds>.Failure(
                SysBackErrorId.BackupInvalid,
                "Disk size must be positive.");
        }

        try
        {
            long entryTableAlignedBytes = AlignUpChecked(LayoutConstants.GptPartitionEntryArrayBytes, logicalSectorSize);
            long primaryReservedBytes = checked((2L * logicalSectorSize) + entryTableAlignedBytes);
            long backupReservedBytes = checked(logicalSectorSize + entryTableAlignedBytes);

            if (diskSizeBytes <= checked(primaryReservedBytes + backupReservedBytes))
            {
                return LayoutResult<GptUsableBounds>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "Disk is too small to hold primary and backup GPT headers.",
                    checked(primaryReservedBytes + backupReservedBytes + LayoutConstants.OneMiB),
                    diskSizeBytes);
            }

            long firstUsableByte = primaryReservedBytes;
            long lastUsableByteExclusive = checked(diskSizeBytes - backupReservedBytes);
            long firstAlignedOffset = AlignUpChecked(firstUsableByte, LayoutConstants.OneMiB);
            long lastAlignedEndExclusive = AlignDown(lastUsableByteExclusive, LayoutConstants.OneMiB);

            if (lastAlignedEndExclusive <= firstAlignedOffset)
            {
                return LayoutResult<GptUsableBounds>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "Disk has no 1 MiB-aligned usable GPT space.",
                    checked(firstAlignedOffset + LayoutConstants.OneMiB + backupReservedBytes),
                    diskSizeBytes);
            }

            return LayoutResult<GptUsableBounds>.Success(new GptUsableBounds(
                diskSizeBytes,
                logicalSectorSize,
                physicalSectorSize,
                firstUsableByte,
                lastUsableByteExclusive,
                firstAlignedOffset,
                lastAlignedEndExclusive));
        }
        catch (OverflowException)
        {
            return LayoutResult<GptUsableBounds>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while computing GPT usable bounds.");
        }
    }

    public static LayoutResult<long> CalculateNewEspSizeBytes(int logicalSectorSize, int physicalSectorSize)
    {
        if (!IsValidSectorGeometry(logicalSectorSize, physicalSectorSize))
        {
            return LayoutResult<long>.Failure(
                SysBackErrorId.BackupInvalid,
                $"Invalid sector geometry ({logicalSectorSize}/{physicalSectorSize}).");
        }

        long size = logicalSectorSize == 4096
            ? LayoutConstants.NewEspMinSize4KnBytes
            : LayoutConstants.NewEspMinSize512Bytes;

        return LayoutResult<long>.Success(size);
    }

    /// <summary>
    /// 复用既有 ESP 空间评估（§5.3）：不按总容量拒绝（兼容 100 MiB 旧 ESP），
    /// 仅按实际剩余空间 &gt;= 待写入启动文件簇占用总和 + BCD 与日志 + 至少 8 MiB 余量判断，不把待覆盖旧文件计为可用空间。
    /// </summary>
    public static LayoutResult<ReusedEspEvaluation> EvaluateReusedEsp(ReusedEspRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.LogicalSectorSize is not (512 or 4096))
        {
            return LayoutResult<ReusedEspEvaluation>.Failure(
                SysBackErrorId.BackupInvalid,
                "Invalid logical sector size for ESP.");
        }

        if (request.ClusterSizeBytes < request.LogicalSectorSize
            || request.ClusterSizeBytes > 64 * 1024 * 1024
            || !BitOperations.IsPow2(request.ClusterSizeBytes))
        {
            return LayoutResult<ReusedEspEvaluation>.Failure(
                SysBackErrorId.BackupInvalid,
                "Invalid FAT32 cluster size for reused ESP.");
        }

        if (!request.IsFileSystemHealthy)
        {
            return LayoutResult<ReusedEspEvaluation>.Failure(
                SysBackErrorId.BootRepairRequired,
                "Existing ESP file system is unhealthy and cannot be safely reused.");
        }

        if (request.AvailableFreeBytes < 0 || request.BcdAndLogReserveBytes <= 0 || request.IncomingBootFileSizes is null)
        {
            return LayoutResult<ReusedEspEvaluation>.Failure(
                SysBackErrorId.BackupInvalid,
                "Invalid reused ESP space estimation inputs.");
        }

        try
        {
            long filesClusterBytes = 0L;
            foreach (long fileSize in request.IncomingBootFileSizes)
            {
                if (fileSize < 0)
                {
                    return LayoutResult<ReusedEspEvaluation>.Failure(
                        SysBackErrorId.BackupInvalid,
                        "Incoming boot file size cannot be negative.");
                }

                if (fileSize > LayoutConstants.Fat32MaxSingleFileSizeBytes)
                {
                    return LayoutResult<ReusedEspEvaluation>.Failure(
                        SysBackErrorId.UnsupportedFile,
                        "Boot file exceeds FAT32 single-file limit (4 GiB - 1 B).");
                }

                if (fileSize > 0)
                {
                    long occupied = AlignUpChecked(fileSize, request.ClusterSizeBytes);
                    filesClusterBytes = checked(filesClusterBytes + occupied);
                }
            }

            long bcdClusterBytes = AlignUpChecked(request.BcdAndLogReserveBytes, request.ClusterSizeBytes);
            long marginBytes = Math.Max(request.SafetyMarginBytes, LayoutConstants.ReusedEspMinFreeMarginBytes);
            long requiredFreeBytes = checked(filesClusterBytes + bcdClusterBytes + marginBytes);

            if (request.AvailableFreeBytes < requiredFreeBytes)
            {
                return LayoutResult<ReusedEspEvaluation>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "Existing ESP does not have enough free space for boot files, BCD, and 8 MiB safety margin.",
                    requiredFreeBytes,
                    request.AvailableFreeBytes);
            }

            return LayoutResult<ReusedEspEvaluation>.Success(new ReusedEspEvaluation
            {
                BootFilesClusterBytes = filesClusterBytes,
                BcdAndLogClusterBytes = bcdClusterBytes,
                SafetyMarginBytes = marginBytes,
                RequiredFreeBytes = requiredFreeBytes,
                AvailableFreeBytes = request.AvailableFreeBytes,
            });
        }
        catch (OverflowException)
        {
            return LayoutResult<ReusedEspEvaluation>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while calculating reused ESP space requirement.");
        }
    }

    /// <summary>计算 Windows NTFS 目标分区所需的最小 1 MiB 对齐容量（§5.3）。</summary>
    public static LayoutResult<long> CalculateWindowsRequiredBytes(WindowsSpaceBudgetRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.ExpandedSizeUpperBoundBytes <= 0
            || request.SourceUsedBytes <= 0
            || request.ExpandedSizeUpperBoundBytes < request.SourceUsedBytes
            || request.ExtraExpansionAllowanceBytes < 0
            || request.MinimumOsPartitionBytes < 0)
        {
            return LayoutResult<long>.Failure(
                SysBackErrorId.BackupInvalid,
                "Windows image space estimate is missing, negative, or inconsistent.");
        }

        try
        {
            long baseContentBytes = checked(
                Math.Max(request.ExpandedSizeUpperBoundBytes, request.SourceUsedBytes)
                + request.ExtraExpansionAllowanceBytes);

            long twoPercent = checked((baseContentBytes / 50L) + (baseContentBytes % 50L == 0 ? 0L : 1L));
            long ntfsOverheadBytes = Math.Max(
                LayoutConstants.WindowsMinNtfsOverheadBytes,
                AlignUpChecked(twoPercent, LayoutConstants.OneMiB));

            long runtimeMarginBytes = Math.Max(
                request.RequestedRuntimeMarginBytes,
                LayoutConstants.WindowsMinRuntimeMarginBytes);

            long rawRequired = checked(baseContentBytes + ntfsOverheadBytes + runtimeMarginBytes);
            long effectiveRequired = Math.Max(rawRequired, request.MinimumOsPartitionBytes);
            long alignedRequired = AlignUpChecked(effectiveRequired, LayoutConstants.OneMiB);

            return LayoutResult<long>.Success(alignedRequired);
        }
        catch (OverflowException)
        {
            return LayoutResult<long>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while calculating Windows partition space budget.");
        }
    }

    /// <summary>模式 A 选定 Windows 分区与复用/新建 ESP 检查（§5.2、§5.3）。</summary>
    public static LayoutResult<ModeALayoutPlan> EvaluateModeALayout(ModeALayoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.WindowsBudget is null || request.EspOption is null || request.ExistingPartitionRanges is null)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Mode A layout request is missing required arguments.");
        }

        LayoutResult<GptUsableBounds> boundsResult = CalculateGptUsableBounds(
            request.DiskSizeBytes,
            request.LogicalSectorSize,
            request.PhysicalSectorSize);
        if (!boundsResult.IsSuccess)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(boundsResult.Error!.Id, boundsResult.Error.Detail ?? "Invalid disk bounds.");
        }

        GptUsableBounds bounds = boundsResult.Value;

        if (!ValidateNonOverlappingRangesWithinGpt(request.ExistingPartitionRanges, bounds, out string? rangeError))
        {
            return LayoutResult<ModeALayoutPlan>.Failure(SysBackErrorId.BackupInvalid, rangeError!);
        }

        if (!ContainsExactRange(request.ExistingPartitionRanges, request.TargetWindowsRange))
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Target Windows partition is not present in the target disk's existing partition table.");
        }

        LayoutResult<long> winBudgetResult = CalculateWindowsRequiredBytes(request.WindowsBudget);
        if (!winBudgetResult.IsSuccess)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                winBudgetResult.Error!.Id,
                winBudgetResult.Error.Detail ?? "Invalid Windows space budget.");
        }

        long requiredWinBytes = winBudgetResult.Value;
        if (request.TargetWindowsRange.LengthBytes < requiredWinBytes)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                SysBackErrorId.InsufficientSpace,
                "Selected Windows partition is smaller than the required Windows recovery budget.",
                requiredWinBytes,
                request.TargetWindowsRange.LengthBytes);
        }

        if (request.EspOption.Action == ModeAEspAction.ReuseExisting)
        {
            ByteRange espRange = request.EspOption.CandidateRange;
            if (!ContainsExactRange(request.ExistingPartitionRanges, espRange))
            {
                return LayoutResult<ModeALayoutPlan>.Failure(
                    SysBackErrorId.BackupInvalid,
                    "Selected ESP partition is not present on the target disk.");
            }

            if (RangesOverlap(espRange, request.TargetWindowsRange))
            {
                return LayoutResult<ModeALayoutPlan>.Failure(
                    SysBackErrorId.SourceConflict,
                    "Selected ESP partition overlaps the target Windows partition.");
            }

            LayoutResult<ReusedEspEvaluation> espEval = EvaluateReusedEsp(request.EspOption.ReuseRequest!);
            if (!espEval.IsSuccess)
            {
                return LayoutResult<ModeALayoutPlan>.Failure(
                    espEval.Error!.Id,
                    espEval.Error.Detail ?? "Reused ESP validation failed.");
            }

            return LayoutResult<ModeALayoutPlan>.Success(new ModeALayoutPlan
            {
                UsableBounds = bounds,
                WindowsRange = request.TargetWindowsRange,
                RequiredWindowsBytes = requiredWinBytes,
                EspRange = espRange,
                CreatesNewEsp = false,
                ReusedEspEvaluation = espEval.Value,
            });
        }

        // Create new ESP in confirmed contiguous unallocated space without moving or shrinking existing partitions
        ByteRange unallocated = request.EspOption.CandidateRange;
        long unallocatedEnd;
        try
        {
            if (unallocated.StartByte < 0 || unallocated.LengthBytes <= 0)
            {
                return LayoutResult<ModeALayoutPlan>.Failure(
                    SysBackErrorId.BackupInvalid,
                    "Unallocated ESP candidate range must have positive length.");
            }

            unallocatedEnd = unallocated.EndByteExclusive;
        }
        catch (OverflowException)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Unallocated ESP candidate range overflows Int64.");
        }

        foreach (ByteRange existing in request.ExistingPartitionRanges)
        {
            if (RangesOverlap(unallocated, existing))
            {
                return LayoutResult<ModeALayoutPlan>.Failure(
                    SysBackErrorId.RepartitionRequired,
                    "Unallocated ESP candidate range overlaps an existing partition; Mode A never moves or shrinks partitions.");
            }
        }

        long espSize = CalculateNewEspSizeBytes(request.LogicalSectorSize, request.PhysicalSectorSize).Value;
        long clampedStart = Math.Max(unallocated.StartByte, bounds.FirstUsableByte);
        long clampedEnd = Math.Min(unallocatedEnd, bounds.LastUsableByteExclusive);

        try
        {
            long alignedStart = AlignUpChecked(clampedStart, LayoutConstants.OneMiB);
            long alignedEnd = AlignDown(clampedEnd, LayoutConstants.OneMiB);

            if (alignedEnd <= alignedStart || alignedEnd - alignedStart < espSize)
            {
                long availableAligned = Math.Max(0L, alignedEnd - alignedStart);
                return LayoutResult<ModeALayoutPlan>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "Unallocated gap is too small for a new 1 MiB-aligned ESP.",
                    espSize,
                    availableAligned);
            }

            var plannedEspRange = new ByteRange(alignedStart, espSize);
            return LayoutResult<ModeALayoutPlan>.Success(new ModeALayoutPlan
            {
                UsableBounds = bounds,
                WindowsRange = request.TargetWindowsRange,
                RequiredWindowsBytes = requiredWinBytes,
                EspRange = plannedEspRange,
                CreatesNewEsp = true,
                ReusedEspEvaluation = null,
            });
        }
        catch (OverflowException)
        {
            return LayoutResult<ModeALayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while aligning new ESP range.");
        }
    }

    /// <summary>模式 B 整盘重建 GPT 布局计算（ESP -&gt; MSR -&gt; Windows -&gt; 可选 WinRE，§5.2、§5.3）。</summary>
    public static LayoutResult<ModeBLayoutPlan> CalculateModeBLayout(ModeBLayoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.WindowsBudget is null)
        {
            return LayoutResult<ModeBLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Mode B layout request requires WindowsBudget.");
        }

        if (request.WinReContentSizeBytes is < 0)
        {
            return LayoutResult<ModeBLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "WinRE content size cannot be negative.");
        }

        LayoutResult<GptUsableBounds> boundsResult = CalculateGptUsableBounds(
            request.DiskSizeBytes,
            request.LogicalSectorSize,
            request.PhysicalSectorSize);
        if (!boundsResult.IsSuccess)
        {
            return LayoutResult<ModeBLayoutPlan>.Failure(
                boundsResult.Error!.Id,
                boundsResult.Error.Detail ?? "Invalid disk bounds.");
        }

        LayoutResult<long> winBudgetResult = CalculateWindowsRequiredBytes(request.WindowsBudget);
        if (!winBudgetResult.IsSuccess)
        {
            return LayoutResult<ModeBLayoutPlan>.Failure(
                winBudgetResult.Error!.Id,
                winBudgetResult.Error.Detail ?? "Invalid Windows space budget.");
        }

        GptUsableBounds bounds = boundsResult.Value;
        long requiredWinBytes = winBudgetResult.Value;

        try
        {
            long espSize = CalculateNewEspSizeBytes(request.LogicalSectorSize, request.PhysicalSectorSize).Value;
            long espOffset = bounds.FirstAlignedOffsetBytes;

            long msrSize = LayoutConstants.NewMsrSizeBytes;
            long msrOffset = checked(espOffset + espSize);

            long winOffset = checked(msrOffset + msrSize);

            long winReSize = 0L;
            if (request.WinReContentSizeBytes is long winReContent and > 0)
            {
                long winReMargin = Math.Max(request.WinReFreeMarginBytes, LayoutConstants.WinReMinFreeMarginBytes);
                winReSize = AlignUpChecked(
                    checked(winReContent + LayoutConstants.WinReNtfsOverheadBytes + winReMargin),
                    LayoutConstants.OneMiB);
            }

            long minimumAlignedEndRequired = checked(winOffset + requiredWinBytes + winReSize);
            if (bounds.LastAlignedEndExclusiveBytes < minimumAlignedEndRequired)
            {
                long backupReserved = checked(request.DiskSizeBytes - bounds.LastUsableByteExclusive);
                long minDiskSizeRequired = checked(minimumAlignedEndRequired + backupReserved);
                return LayoutResult<ModeBLayoutPlan>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "Target disk does not have enough usable GPT capacity for Mode B layout.",
                    minDiskSizeRequired,
                    request.DiskSizeBytes);
            }

            long availableAfterMsr = checked(bounds.LastAlignedEndExclusiveBytes - winOffset);
            long windowsSize;

            if (request.SizingPolicy == WindowsPartitionSizingPolicy.MatchSourceSize)
            {
                if (request.SourceWindowsPartitionLengthBytes is null or <= 0)
                {
                    return LayoutResult<ModeBLayoutPlan>.Failure(
                        SysBackErrorId.BackupInvalid,
                        "MatchSourceSize policy requires a positive SourceWindowsPartitionLengthBytes.");
                }

                long alignedSourceSize = AlignUpChecked(request.SourceWindowsPartitionLengthBytes.Value, LayoutConstants.OneMiB);
                if (alignedSourceSize < requiredWinBytes)
                {
                    return LayoutResult<ModeBLayoutPlan>.Failure(
                        SysBackErrorId.InsufficientSpace,
                        "Source Windows partition size is smaller than the required Windows recovery budget.",
                        requiredWinBytes,
                        alignedSourceSize);
                }

                if (checked(alignedSourceSize + winReSize) > availableAfterMsr)
                {
                    return LayoutResult<ModeBLayoutPlan>.Failure(
                        SysBackErrorId.InsufficientSpace,
                        "Target disk cannot accommodate source Windows partition size plus system partitions.",
                        checked(winOffset + alignedSourceSize + winReSize),
                        bounds.LastAlignedEndExclusiveBytes);
                }

                windowsSize = alignedSourceSize;
            }
            else
            {
                windowsSize = checked(availableAfterMsr - winReSize);
            }

            var partitions = new List<PlannedPartition>(winReSize > 0 ? 4 : 3)
            {
                new PlannedPartition
                {
                    Role = PlannedPartitionRole.Esp,
                    OffsetBytes = espOffset,
                    LengthBytes = espSize,
                    TypeGuid = LayoutConstants.GptEspTypeGuid,
                    FileSystem = "FAT32",
                    GptAttributes = null,
                },
                new PlannedPartition
                {
                    Role = PlannedPartitionRole.Msr,
                    OffsetBytes = msrOffset,
                    LengthBytes = msrSize,
                    TypeGuid = LayoutConstants.GptMsrTypeGuid,
                    FileSystem = "RAW",
                    GptAttributes = null,
                },
                new PlannedPartition
                {
                    Role = PlannedPartitionRole.Windows,
                    OffsetBytes = winOffset,
                    LengthBytes = windowsSize,
                    TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                    FileSystem = "NTFS",
                    GptAttributes = null,
                },
            };

            long lastPartitionEnd = checked(winOffset + windowsSize);
            if (winReSize > 0)
            {
                partitions.Add(new PlannedPartition
                {
                    Role = PlannedPartitionRole.WinRe,
                    OffsetBytes = lastPartitionEnd,
                    LengthBytes = winReSize,
                    TypeGuid = LayoutConstants.GptWinReTypeGuid,
                    FileSystem = "NTFS",
                    GptAttributes = LayoutConstants.WinReGptAttributes,
                });
                lastPartitionEnd = checked(lastPartitionEnd + winReSize);
            }

            long trailingUnallocated = checked(bounds.LastAlignedEndExclusiveBytes - lastPartitionEnd);
            return LayoutResult<ModeBLayoutPlan>.Success(new ModeBLayoutPlan
            {
                UsableBounds = bounds,
                RequiredWindowsBytes = requiredWinBytes,
                Partitions = partitions,
                TrailingUnallocatedBytes = trailingUnallocated,
            });
        }
        catch (OverflowException)
        {
            return LayoutResult<ModeBLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while calculating Mode B partition layout.");
        }
    }

    /// <summary>启动 U 盘 MBR + FAT32 启动分区 + 可选 NTFS/exFAT 数据分区布局计算（§4.4 第 3 项）。</summary>
    public static LayoutResult<UsbMediaLayoutPlan> CalculateUsbLayout(UsbMediaLayoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsValidSectorGeometry(request.LogicalSectorSize, request.PhysicalSectorSize))
        {
            return LayoutResult<UsbMediaLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Invalid USB disk sector geometry.");
        }

        if (request.DiskSizeBytes <= 0
            || request.PayloadFileSizes is null
            || request.PayloadFileSizes.Count == 0)
        {
            return LayoutResult<UsbMediaLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "USB layout requires positive disk size and non-empty payload file list.");
        }

        if (request.Fat32ClusterSizeBytes < request.LogicalSectorSize
            || request.Fat32ClusterSizeBytes > 64 * 1024 * 1024
            || !BitOperations.IsPow2(request.Fat32ClusterSizeBytes))
        {
            return LayoutResult<UsbMediaLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Invalid FAT32 cluster size for USB boot partition.");
        }

        try
        {
            long mbrMaxAddressableBytes = checked((long)uint.MaxValue * request.LogicalSectorSize);
            if (request.DiskSizeBytes > mbrMaxAddressableBytes)
            {
                return LayoutResult<UsbMediaLayoutPlan>.Failure(
                    SysBackErrorId.VersionUnsupported,
                    "USB disk capacity exceeds MBR 32-bit sector addressing capability.");
            }

            long payloadClusterBytes = 0L;
            foreach (long fileSize in request.PayloadFileSizes)
            {
                if (fileSize < 0)
                {
                    return LayoutResult<UsbMediaLayoutPlan>.Failure(
                        SysBackErrorId.BackupInvalid,
                        "Payload file size cannot be negative.");
                }

                if (fileSize > LayoutConstants.Fat32MaxSingleFileSizeBytes)
                {
                    return LayoutResult<UsbMediaLayoutPlan>.Failure(
                        SysBackErrorId.UnsupportedFile,
                        "Payload contains a file >= 4 GiB, exceeding the FAT32 single-file limit (4 GiB - 1 B).");
                }

                if (fileSize > 0)
                {
                    long occupied = AlignUpChecked(fileSize, request.Fat32ClusterSizeBytes);
                    payloadClusterBytes = checked(payloadClusterBytes + occupied);
                }
            }

            long fatOverhead = Math.Max(
                LayoutConstants.UsbBootMinFat32OverheadBytes,
                AlignUpChecked(checked((payloadClusterBytes / 32L) + 1L), LayoutConstants.OneMiB));

            long safetyMargin = Math.Max(request.BootSafetyMarginBytes, LayoutConstants.UsbBootMinSafetyMarginBytes);
            long computedBootSize = AlignUpChecked(
                checked(payloadClusterBytes + fatOverhead + safetyMargin),
                LayoutConstants.OneMiB);

            long bootSizeBytes = Math.Max(LayoutConstants.UsbBootMinSizeBytes, computedBootSize);
            if (bootSizeBytes > LayoutConstants.UsbBootMaxFat32FormatterBytes)
            {
                return LayoutResult<UsbMediaLayoutPlan>.Failure(
                    SysBackErrorId.VersionUnsupported,
                    "Calculated FAT32 boot partition exceeds Windows 32 GiB FAT32 formatting limit.");
            }

            long bootOffsetBytes = LayoutConstants.OneMiB;
            long alignedDiskEnd = AlignDown(request.DiskSizeBytes, LayoutConstants.OneMiB);
            long requiredEndForBoot = checked(bootOffsetBytes + bootSizeBytes);

            if (alignedDiskEnd < requiredEndForBoot)
            {
                return LayoutResult<UsbMediaLayoutPlan>.Failure(
                    SysBackErrorId.InsufficientSpace,
                    "USB device capacity is smaller than the required FAT32 boot partition.",
                    requiredEndForBoot,
                    request.DiskSizeBytes);
            }

            var bootPartition = new UsbPlannedPartition(
                PlannedPartitionRole.UsbBootFat32,
                bootOffsetBytes,
                bootSizeBytes,
                "FAT32");

            UsbPlannedPartition? dataPartition = null;
            if (request.DataPartitionFileSystem != UsbDataFileSystem.None)
            {
                long remainingAligned = checked(alignedDiskEnd - requiredEndForBoot);
                if (remainingAligned >= LayoutConstants.UsbDataMinPartitionBytes)
                {
                    string fsName = request.DataPartitionFileSystem == UsbDataFileSystem.ExFat ? "exFAT" : "NTFS";
                    dataPartition = new UsbPlannedPartition(
                        PlannedPartitionRole.UsbData,
                        requiredEndForBoot,
                        remainingAligned,
                        fsName);
                }
            }

            return LayoutResult<UsbMediaLayoutPlan>.Success(new UsbMediaLayoutPlan
            {
                BootPartition = bootPartition,
                DataPartition = dataPartition,
                PayloadClusterOccupiedBytes = payloadClusterBytes,
            });
        }
        catch (OverflowException)
        {
            return LayoutResult<UsbMediaLayoutPlan>.Failure(
                SysBackErrorId.BackupInvalid,
                "Arithmetic overflow while calculating USB media layout.");
        }
    }

    private static bool IsValidSectorGeometry(int logicalSectorSize, int physicalSectorSize) =>
        logicalSectorSize is 512 or 4096
        && physicalSectorSize >= logicalSectorSize
        && physicalSectorSize <= 65536
        && BitOperations.IsPow2(physicalSectorSize);

    private static long AlignUpChecked(long value, long alignment)
    {
        long remainder = value % alignment;
        return remainder == 0 ? value : checked(value + (alignment - remainder));
    }

    private static long AlignDown(long value, long alignment) =>
        value - (value % alignment);

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;

    private static bool ContainsExactRange(IReadOnlyList<ByteRange> ranges, ByteRange target) =>
        ranges.Any(r => r.StartByte == target.StartByte && r.LengthBytes == target.LengthBytes);

    private static bool ValidateNonOverlappingRangesWithinGpt(
        IReadOnlyList<ByteRange> ranges,
        GptUsableBounds bounds,
        out string? error)
    {
        var sorted = new List<(long Start, long End)>(ranges.Count);
        foreach (ByteRange r in ranges)
        {
            if (r.StartByte < bounds.FirstUsableByte || r.LengthBytes <= 0)
            {
                error = "Existing partition starts before GPT usable area or has non-positive length.";
                return false;
            }

            long end;
            try
            {
                end = r.EndByteExclusive;
            }
            catch (OverflowException)
            {
                error = "Existing partition range overflows Int64.";
                return false;
            }

            if (end > bounds.LastUsableByteExclusive)
            {
                error = "Existing partition extends into backup GPT area.";
                return false;
            }

            sorted.Add((r.StartByte, end));
        }

        sorted.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].Start < sorted[i - 1].End)
            {
                error = "Existing partitions on disk overlap.";
                return false;
            }
        }

        error = null;
        return true;
    }
}
