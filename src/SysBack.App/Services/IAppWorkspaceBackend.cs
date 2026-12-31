using SysBack.Core.Devices;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;

namespace SysBack.App.Services;

public sealed record BackupPreflightInspection(
    BackupPreflightReport Report,
    IReadOnlyList<string> EncryptedFilePaths,
    bool IsRunningOnLowBatteryWithoutAc,
    IReadOnlyList<string> OtherLocalDataVolumeDescriptions);

public sealed record BackupPreflightProgress(
    string StageTitle,
    int? Percent,
    string? DetailText,
    IReadOnlyList<ProgressStageBadge>? Stages = null);

public sealed record DiscoveredBackupItem(
    BackupListEntry Entry,
    string DriveDisplayName,
    string UserNote);

public interface IAppWorkspaceBackend
{
    string ActiveWindowsRootPath { get; }

    DeviceSnapshot EnumerateDevices(CancellationToken cancellationToken = default);

    BackupPreflightInspection InspectBackupPreflight(
        OnlineBackupRequest request,
        CancellationToken cancellationToken = default);

    BackupPreflightInspection InspectBackupPreflight(
        OnlineBackupRequest request,
        IProgress<BackupPreflightProgress>? progress,
        CancellationToken cancellationToken = default) =>
        InspectBackupPreflight(request, cancellationToken);

    Task<OnlineBackupResult> ExecuteOnlineBackupAsync(
        OnlineBackupRequest request,
        string? userNote,
        IProgress<OnlineBackupProgress>? progress = null,
        CancellationToken cancellationToken = default);

    IReadOnlyList<DiscoveredBackupItem> DiscoverBackups(string? explicitCatalogDirectory = null);

    IReadOnlyList<InvalidBackupDirectoryEntry> GetLastInvalidBackupEntries();

    Task VerifyBackupFullAsync(
        string backupDirectoryPath,
        IProgress<BackupVerificationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<BackupDeletionPlan> PrepareDeleteBackupAsync(
        string backupDirectoryPath,
        CancellationToken cancellationToken = default);

    BackupDeletionResult ExecuteDeleteBackup(BackupDeletionPlan plan);

    IReadOnlyList<BrowserVolumeItem> GetBrowsableVolumes(bool forBackupTarget);

    IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath);

    BrowserFileSystemCallbacks CreateFileBrowserCallbacks(bool allowManagement) =>
        new(
            ListEntries: (dir, _) => ListSubdirectoriesSafe(dir)
                .Select(name => new BrowserFileSystemEntry(
                    name,
                    dir.EndsWith('\\') ? dir + name : dir + @"\" + name,
                    BrowserEntryKind.Directory,
                    SizeBytes: null,
                    ModifiedLocal: null))
                .ToArray());

    void RestartToAdvancedBootMenu()
    {
    }
}
