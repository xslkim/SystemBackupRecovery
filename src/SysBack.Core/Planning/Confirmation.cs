using SysBack.Core.Manifest;

namespace SysBack.Core.Planning;

/// <summary>
/// 写入确认，绑定本次确认时的设备枚举 ID、备份文件身份、初始布局摘要和计划摘要；
/// 任一变化即使确认失效（§5.5 第 4 项）。
/// </summary>
public sealed record Confirmation
{
    public required Guid ConfirmationId { get; init; }

    public required Guid PlanId { get; init; }

    /// <summary>确认时所依据的设备枚举 ID。</summary>
    public required Guid EnumerationId { get; init; }

    public required BackupFileIdentity BackupIdentity { get; init; }

    public required string InitialLayoutDigest { get; init; }

    public required string PlanDigest { get; init; }

    public required DateTimeOffset ConfirmedUtc { get; init; }
}
