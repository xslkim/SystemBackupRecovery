using SysBack.Core.Manifest;

namespace SysBack.Core.Planning;

/// <summary>已校验的启动介质 payload 目录及文件树身份摘要（§4.3、§4.4、T13）。</summary>
public sealed record PayloadIdentity
{
    public required long PayloadManifestSizeBytes { get; init; }

    /// <summary>payload.json 的完整 SHA-256（64 个十六进制字符）。</summary>
    public required string PayloadManifestSha256 { get; init; }

    public required int FileCount { get; init; }

    public required long TotalFileBytes { get; init; }

    /// <summary>整套源文件规范化相对路径、字节长度与各自 SHA-256 列表的聚合 SHA-256（64 个十六进制字符）。</summary>
    public required string FileTreeDigest { get; init; }
}

/// <summary>
/// 写入确认所绑定的已核验来源身份（维护者已批准变更：覆盖备份恢复、U 盘介质制作与独立引导修复，禁止伪造或留空）。
/// </summary>
public abstract record ConfirmedSourceIdentity
{
    private protected ConfirmedSourceIdentity()
    {
    }

    /// <summary>模式 A / 模式 B 恢复所绑定的已验证备份文件对（WIM + JSON）。</summary>
    public sealed record Backup(BackupFileIdentity Identity) : ConfirmedSourceIdentity;

    /// <summary>制作启动 U 盘所绑定的已核验 WinPE payload 清单与文件树摘要。</summary>
    public sealed record MediaPayload(PayloadIdentity Identity) : ConfirmedSourceIdentity;

    /// <summary>独立引导修复所绑定的目标离线 Windows 安装分区身份。</summary>
    public sealed record ExistingWindowsInstallation(
        int DiskNumber,
        ByteRange WindowsPartitionRange,
        Guid? WindowsPartitionGuid,
        Guid? WindowsVolumeGuid) : ConfirmedSourceIdentity;
}

/// <summary>
/// 写入确认，绑定本次确认时的设备枚举 ID、已核验来源身份、目标初始布局摘要和计划摘要；
/// 任一变化即使确认失效（§5.5 第 4 项）。
/// </summary>
public sealed record Confirmation
{
    public required Guid ConfirmationId { get; init; }

    public required Guid PlanId { get; init; }

    /// <summary>确认时所依据的设备枚举 ID。</summary>
    public required Guid EnumerationId { get; init; }

    /// <summary>与计划类型严格一一对应的已核验来源身份。</summary>
    public required ConfirmedSourceIdentity SourceIdentity { get; init; }

    /// <summary>当来源为系统备份时返回对应的备份文件对身份；U 盘制作或独立引导修复时为 null。</summary>
    public BackupFileIdentity? BackupIdentity =>
        (SourceIdentity as ConfirmedSourceIdentity.Backup)?.Identity;

    public required string InitialLayoutDigest { get; init; }

    public required string PlanDigest { get; init; }

    public required DateTimeOffset ConfirmedUtc { get; init; }
}
