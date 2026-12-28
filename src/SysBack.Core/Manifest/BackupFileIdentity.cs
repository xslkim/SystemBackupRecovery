namespace SysBack.Core.Manifest;

/// <summary>
/// 备份文件对的身份绑定（backupId、文件长度与 SHA-256）。
/// 用于确认环节绑定备份文件身份，任一变化即失效；目录移动或改名不影响身份。
/// </summary>
public sealed record BackupFileIdentity
{
    public required Guid BackupId { get; init; }

    public required long WimFileSizeBytes { get; init; }

    /// <summary>完整 SHA-256，64 个十六进制字符。</summary>
    public required string WimSha256 { get; init; }

    public required long ManifestFileSizeBytes { get; init; }

    /// <summary>清单文件的完整 SHA-256，64 个十六进制字符。</summary>
    public required string ManifestSha256 { get; init; }
}
