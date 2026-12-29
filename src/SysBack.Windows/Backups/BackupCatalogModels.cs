using SysBack.Core.Manifest;
using SysBack.Windows.Files;

namespace SysBack.Windows.Backups;

/// <summary>快速列表扫描项（仅用于界面筛选展示，不可直接用于恢复写盘）。</summary>
public sealed record BackupListEntry
{
    public required string DirectoryPath { get; init; }

    public required string WimPath { get; init; }

    public required string ManifestPath { get; init; }

    public required BackupManifest Manifest { get; init; }

    /// <summary>快速扫描固定为 <c>false</c>，完整校验须通过 <see cref="BackupRepository.VerifyFullAsync"/>。</summary>
    public bool IsFullyVerified => false;
}

public sealed record InvalidBackupDirectoryEntry(
    string DirectoryPath,
    string Reason);

public sealed record BackupCatalogScanResult(
    IReadOnlyList<BackupListEntry> ValidCandidates,
    IReadOnlyList<InvalidBackupDirectoryEntry> InvalidEntries,
    IReadOnlyList<string> IgnoredPartialDirectories);

public sealed record BackupVerificationProgress(
    long HashedBytes,
    long TotalBytes,
    int Percent);

/// <summary>备份删除预览计划：在真正删除前列出将删除的已核实文件及将被保留的同目录无关条目（§6.5）。</summary>
public sealed record BackupDeletionPlan
{
    public required string DirectoryPath { get; init; }

    public required Guid BackupId { get; init; }

    public required string WimPath { get; init; }

    public required string ManifestPath { get; init; }

    public required FileIdentityInfo WimIdentity { get; init; }

    public required FileIdentityInfo ManifestIdentity { get; init; }

    public required IReadOnlyList<string> FilesToDelete { get; init; }

    public required IReadOnlyList<string> PreservedUnrelatedEntries { get; init; }
}

public sealed record BackupDeletionResult(
    IReadOnlyList<string> DeletedFiles,
    bool DirectoryRemoved,
    IReadOnlyList<string> PreservedEntries);
