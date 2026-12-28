namespace SysBack.Core.Devices;

/// <summary>
/// 一次设备枚举的完整结果（§7）。所有标识不可得时保持为 null 并填写原因，不得用默认值代替。
/// </summary>
public sealed record DeviceSnapshot
{
    /// <summary>本次枚举的唯一 ID；重新枚举会产生新的 ID。</summary>
    public required Guid EnumerationId { get; init; }

    public required DateTimeOffset EnumeratedUtc { get; init; }

    public required IReadOnlyList<DiskInfo> Disks { get; init; }

    /// <summary>全部卷，包括无盘符卷和跨盘卷。</summary>
    public required IReadOnlyList<VolumeInfo> Volumes { get; init; }
}
