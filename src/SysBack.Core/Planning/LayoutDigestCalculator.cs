using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Devices;

namespace SysBack.Core.Planning;

/// <summary>
/// 目标磁盘初始布局摘要与操作计划摘要的确定性纯函数计算器（§5.5 第 4 项、§7）。
/// </summary>
public static class LayoutDigestCalculator
{
    public static string ComputeTargetDiskInitialLayoutDigest(DeviceSnapshot snapshot, int targetDiskNumber)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        DiskInfo? disk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == targetDiskNumber)
            ?? throw new ArgumentException($"Target disk {targetDiskNumber} is not present in DeviceSnapshot.", nameof(targetDiskNumber));

        var sb = new StringBuilder(1024);
        sb.Append("disk:")
          .Append(disk.DiskNumber.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(disk.UniqueId ?? string.Empty).Append('|')
          .Append(disk.DeviceInstanceId ?? string.Empty).Append('|')
          .Append(disk.PartitionStyle).Append('|')
          .Append(disk.DiskGuid?.ToString("D") ?? string.Empty).Append('|')
          .Append(disk.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(disk.LogicalSectorSize?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
          .Append(disk.PhysicalSectorSize?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
          .Append(disk.BusType).Append('|')
          .Append(disk.IsDynamic).Append('|')
          .Append(disk.IsStorageSpaces).Append('|')
          .Append(disk.IsVirtual).Append('|')
          .Append(disk.IsReadOnly).Append('|')
          .Append(disk.IsOffline).Append('\n');

        foreach (PartitionInfo part in disk.Partitions.OrderBy(p => p.OffsetBytes).ThenBy(p => p.PartitionNumber))
        {
            sb.Append("part:")
              .Append(part.PartitionNumber.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(part.TypeGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(part.UniqueGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(part.OffsetBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(part.LengthBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(part.GptAttributes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
              .Append(part.IsReadOnly).Append('\n');
        }

        List<VolumeInfo> mappedVolumes = snapshot.Volumes
            .Where(v => v.DiskExtents.Any(e => e.DiskNumber == targetDiskNumber))
            .OrderBy(v => v.VolumeGuid?.ToString("D") ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(v => v.DiskExtents.Where(e => e.DiskNumber == targetDiskNumber).Min(e => e.OffsetBytes))
            .ToList();

        foreach (VolumeInfo vol in mappedVolumes)
        {
            sb.Append("vol:")
              .Append(vol.VolumeGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(vol.FileSystem ?? string.Empty).Append('|')
              .Append(vol.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
              .Append(vol.IsReadOnly).Append('|')
              .Append(vol.IsOffline).Append('|')
              .Append(vol.BitLockerState).Append('|');

            foreach (VolumeDiskExtent ext in vol.DiskExtents.OrderBy(e => e.DiskNumber).ThenBy(e => e.OffsetBytes))
            {
                sb.Append(ext.DiskNumber.ToString(CultureInfo.InvariantCulture)).Append(':')
                  .Append(ext.OffsetBytes.ToString(CultureInfo.InvariantCulture)).Append(':')
                  .Append(ext.LengthBytes.ToString(CultureInfo.InvariantCulture)).Append(',');
            }

            sb.Append('\n');
        }

        return Sha256Hex(sb.ToString());
    }

    public static string ComputePlanDigest(
        OperationKind kind,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<ProtectedRange> protectedRanges)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(protectedRanges);

        var sb = new StringBuilder(1024);
        sb.Append("kind:").Append(kind).Append('\n');

        foreach (PlanStep step in steps)
        {
            sb.Append("step:")
              .Append(step.Order.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(step.StepKey).Append('|')
              .Append(step.Target.Kind).Append('|')
              .Append(step.Target.DiskNumber.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(step.Target.DiskUniqueId ?? string.Empty).Append('|')
              .Append(step.Target.DiskGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(step.Target.PartitionGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(step.Target.PartitionNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append('|')
              .Append(step.Target.VolumeGuid?.ToString("D") ?? string.Empty).Append('|')
              .Append(step.Target.IsNew).Append('|')
              .Append(step.WriteRange.StartByte.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(step.WriteRange.LengthBytes.ToString(CultureInfo.InvariantCulture)).Append('|');

            foreach (StepPrecondition pre in step.Preconditions)
            {
                sb.Append(pre.Key).Append('=').Append(pre.ExpectedValue).Append(';');
            }

            sb.Append('\n');
        }

        foreach (ProtectedRange pr in protectedRanges
                     .OrderBy(r => r.DiskNumber)
                     .ThenBy(r => r.Range.StartByte)
                     .ThenBy(r => r.Range.LengthBytes)
                     .ThenBy(r => r.Reason, StringComparer.Ordinal))
        {
            sb.Append("prot:")
              .Append(pr.DiskNumber.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(pr.Range.StartByte.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(pr.Range.LengthBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(pr.Reason).Append('\n');
        }

        return Sha256Hex(sb.ToString());
    }

    private static string Sha256Hex(string canonicalText)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalText));
        return Convert.ToHexStringLower(hash);
    }
}
