using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;

namespace SysBack.Core.Planning;

/// <summary>
/// 写入确认绑定与执行前复核管理器（PLAN.md §5.5 第 4 项、TASKS.md T13）。
/// 热插拔、重扫、加载驱动、来源文件替换、目标盘初始布局变化或计划摘要变化均立即使确认失效。
/// </summary>
public static class ConfirmationManager
{
    public static Confirmation CreateConfirmation(
        OperationPlan plan,
        DeviceSnapshot snapshot,
        ConfirmedSourceIdentity sourceIdentity,
        Guid? confirmationId = null,
        DateTimeOffset? confirmedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(sourceIdentity);

        if (snapshot.EnumerationId == Guid.Empty)
        {
            throw CreateError(SysBackErrorId.DeviceIdentityChanged, "DeviceSnapshot EnumerationId cannot be empty.");
        }

        if (plan.Steps.Count == 0)
        {
            throw CreateError(SysBackErrorId.BackupInvalid, "OperationPlan must contain at least one step.");
        }

        ValidateSourceIdentityMatchesPlanKind(plan.Kind, sourceIdentity);

        int targetDiskNumber = plan.Steps[0].Target.DiskNumber;
        string actualInitialDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(snapshot, targetDiskNumber);
        if (!string.Equals(actualInitialDigest, plan.InitialLayoutDigest, StringComparison.Ordinal))
        {
            throw CreateError(
                SysBackErrorId.DeviceIdentityChanged,
                "Target disk initial layout in snapshot no longer matches OperationPlan.InitialLayoutDigest.");
        }

        string actualPlanDigest = LayoutDigestCalculator.ComputePlanDigest(plan.Kind, plan.Steps, plan.ProtectedRanges);
        if (!string.Equals(actualPlanDigest, plan.PlanDigest, StringComparison.Ordinal))
        {
            throw CreateError(
                SysBackErrorId.BackupInvalid,
                "OperationPlan.PlanDigest does not match computed plan digest.");
        }

        return new Confirmation
        {
            ConfirmationId = confirmationId ?? Guid.NewGuid(),
            PlanId = plan.PlanId,
            EnumerationId = snapshot.EnumerationId,
            SourceIdentity = sourceIdentity,
            InitialLayoutDigest = actualInitialDigest,
            PlanDigest = actualPlanDigest,
            ConfirmedUtc = (confirmedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
        };
    }

    public static void ValidateForExecution(
        OperationPlan plan,
        Confirmation confirmation,
        DeviceSnapshot currentSnapshot,
        ConfirmedSourceIdentity currentSourceIdentity)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmation);
        ArgumentNullException.ThrowIfNull(currentSnapshot);
        ArgumentNullException.ThrowIfNull(currentSourceIdentity);

        if (confirmation.ConfirmationId == Guid.Empty || confirmation.PlanId != plan.PlanId)
        {
            throw CreateError(SysBackErrorId.DeviceIdentityChanged, "Confirmation does not match the active OperationPlan ID.");
        }

        string recomputedPlanDigest = LayoutDigestCalculator.ComputePlanDigest(plan.Kind, plan.Steps, plan.ProtectedRanges);
        if (!string.Equals(recomputedPlanDigest, plan.PlanDigest, StringComparison.Ordinal)
            || !string.Equals(confirmation.PlanDigest, plan.PlanDigest, StringComparison.Ordinal))
        {
            throw CreateError(SysBackErrorId.DeviceIdentityChanged, "OperationPlan steps or protected ranges changed after confirmation.");
        }

        if (confirmation.EnumerationId != currentSnapshot.EnumerationId)
        {
            throw CreateError(
                SysBackErrorId.DeviceIdentityChanged,
                "Device enumeration changed (rescan, hot-plug, or driver load detected); user must re-confirm.");
        }

        ValidateSourceIdentityMatchesPlanKind(plan.Kind, confirmation.SourceIdentity);
        ValidateSourceIdentityMatchesPlanKind(plan.Kind, currentSourceIdentity);

        if (confirmation.SourceIdentity != currentSourceIdentity)
        {
            throw CreateError(
                SysBackErrorId.BackupInvalid,
                "Verified source identity (backup pair, media payload, or target Windows installation) changed after confirmation.");
        }

        if (plan.Steps.Count == 0)
        {
            throw CreateError(SysBackErrorId.BackupInvalid, "OperationPlan contains no steps.");
        }

        int targetDiskNumber = plan.Steps[0].Target.DiskNumber;
        if (currentSnapshot.Disks.All(d => d.DiskNumber != targetDiskNumber))
        {
            throw CreateError(
                SysBackErrorId.DeviceIdentityChanged,
                $"Target disk {targetDiskNumber} disappeared from current device snapshot.");
        }

        string currentInitialLayoutDigest = LayoutDigestCalculator.ComputeTargetDiskInitialLayoutDigest(currentSnapshot, targetDiskNumber);
        if (!string.Equals(currentInitialLayoutDigest, confirmation.InitialLayoutDigest, StringComparison.Ordinal)
            || !string.Equals(currentInitialLayoutDigest, plan.InitialLayoutDigest, StringComparison.Ordinal))
        {
            throw CreateError(
                SysBackErrorId.DeviceIdentityChanged,
                "Target disk partition or volume layout changed after confirmation.");
        }
    }

    private static void ValidateSourceIdentityMatchesPlanKind(OperationKind kind, ConfirmedSourceIdentity sourceIdentity)
    {
        switch (kind)
        {
            case OperationKind.RestoreModeA:
            case OperationKind.RestoreModeB:
                if (sourceIdentity is not ConfirmedSourceIdentity.Backup { Identity: BackupFileIdentity b }
                    || b.BackupId == Guid.Empty
                    || b.WimFileSizeBytes <= 0
                    || b.ManifestFileSizeBytes <= 0
                    || !BackupManifestSerializer.IsValidSha256Hex(b.WimSha256)
                    || !BackupManifestSerializer.IsValidSha256Hex(b.ManifestSha256))
                {
                    throw CreateError(
                        SysBackErrorId.BackupInvalid,
                        "Restore plan confirmation requires a valid BackupFileIdentity with 64-char SHA-256 digests.");
                }

                break;

            case OperationKind.UsbMedia:
                if (sourceIdentity is not ConfirmedSourceIdentity.MediaPayload { Identity: PayloadIdentity p }
                    || p.PayloadManifestSizeBytes <= 0
                    || p.FileCount <= 0
                    || p.TotalFileBytes <= 0
                    || !BackupManifestSerializer.IsValidSha256Hex(p.PayloadManifestSha256)
                    || !BackupManifestSerializer.IsValidSha256Hex(p.FileTreeDigest))
                {
                    throw CreateError(
                        SysBackErrorId.BackupInvalid,
                        "USB media plan confirmation requires a valid verified PayloadIdentity.");
                }

                break;

            case OperationKind.BootRepair:
                if (sourceIdentity is not ConfirmedSourceIdentity.ExistingWindowsInstallation inst
                    || inst.WindowsPartitionRange.LengthBytes <= 0
                    || (inst.WindowsPartitionGuid is null && inst.WindowsVolumeGuid is null))
                {
                    throw CreateError(
                        SysBackErrorId.BootRepairRequired,
                        "Boot repair confirmation requires a verified ExistingWindowsInstallation identity.");
                }

                break;

            default:
                throw CreateError(
                    SysBackErrorId.BackupInvalid,
                    $"OperationKind '{kind}' does not use disk-write confirmation.");
        }
    }

    private static SysBackException CreateError(SysBackErrorId id, string detail) =>
        new(new SysBackError
        {
            Id = id,
            Phase = OperationPhase.Confirmed,
            Detail = detail,
        });
}
