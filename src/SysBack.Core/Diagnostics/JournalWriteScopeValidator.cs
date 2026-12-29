using SysBack.Core.Devices;
using SysBack.Core.Planning;

namespace SysBack.Core.Diagnostics;

/// <summary>
/// 核对操作记录、演练报告或诊断包导出位置必须位于计划写入范围之外（PLAN.md §5.1、§5.7、TASKS.md T14）。
/// </summary>
public static class JournalWriteScopeValidator
{
    public static bool IsOutsidePlannedWriteScope(
        OperationPlan? plan,
        IReadOnlyList<VolumeDiskExtent> destinationVolumeExtents,
        bool isReadOnlyVolume,
        out string? rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(destinationVolumeExtents);

        if (isReadOnlyVolume)
        {
            rejectionReason = "destination-volume-is-read-only";
            return false;
        }

        if (destinationVolumeExtents.Count == 0)
        {
            rejectionReason = "destination-volume-has-no-verifiable-disk-extents";
            return false;
        }

        if (plan is null || plan.Steps.Count == 0)
        {
            rejectionReason = null;
            return true;
        }

        bool clearsWholeTargetDisk = plan.Kind is OperationKind.RestoreModeB or OperationKind.UsbMedia
            || plan.Steps.Any(s => s.Target.Kind == PlanTargetKind.Disk);

        HashSet<int> targetedWholeDisks = clearsWholeTargetDisk
            ? plan.Steps.Select(s => s.Target.DiskNumber).ToHashSet()
            : [];

        foreach (VolumeDiskExtent destExtent in destinationVolumeExtents)
        {
            if (destExtent.LengthBytes <= 0 || destExtent.OffsetBytes < 0)
            {
                rejectionReason = "destination-volume-extent-invalid";
                return false;
            }

            if (targetedWholeDisks.Contains(destExtent.DiskNumber))
            {
                rejectionReason = $"destination-on-target-whole-disk-{destExtent.DiskNumber}";
                return false;
            }

            var destRange = new ByteRange(destExtent.OffsetBytes, destExtent.LengthBytes);
            foreach (PlanStep step in plan.Steps)
            {
                if (step.Target.DiskNumber != destExtent.DiskNumber)
                {
                    continue;
                }

                if (step.WriteRange.LengthBytes > 0 && RangesOverlap(destRange, step.WriteRange))
                {
                    rejectionReason = $"destination-overlaps-planned-step-{step.Order}-{step.StepKey}";
                    return false;
                }
            }
        }

        rejectionReason = null;
        return true;
    }

    private static bool RangesOverlap(ByteRange a, ByteRange b) =>
        a.StartByte < b.EndByteExclusive && b.StartByte < a.EndByteExclusive;
}
