using SysBack.Core.Devices;
using SysBack.Core.Planning;
using SysBack.UI.Controls;
using SysBack.Windows.Media;

namespace SysBack.App.Media;

public enum MediaMakerWizardStep
{
    PrepareSource,
    SelectUsbDevice,
    ConfirmWipe,
    Executing,
    Completed,
    Failed
}

public sealed record AdkDetectionResult(
    bool IsReady,
    string? AdkRootPath,
    string? WinPeRootPath,
    string? AdkVersion,
    string? WinPeVersion,
    string SummaryText,
    bool IsDeploymentToolsInstalled = false,
    bool IsWinPeAddonInstalled = false);

public sealed record AuthenticodeVerificationResult(
    bool IsTrustedMicrosoftSignature,
    int WinVerifyTrustHr,
    string? SubjectName,
    string? RootIssuerName,
    string FailureReason);

public sealed record MediaPreparationProgress(
    string StageText,
    int? Percent,
    string? TransferMetricsText = null,
    string? ElapsedOrEtaText = null,
    IReadOnlyList<ProgressStageBadge>? Stages = null,
    bool IsNetworkDownload = false);

public sealed record MediaUsbCandidateViewModel(
    int DiskNumber,
    string DisplayTitle,
    string SerialSummary,
    string ExistingPartitionsSummary,
    bool IsEligible,
    string? RejectionReason,
    IReadOnlyList<DiskBarSegmentViewModel> ExistingSegments);

public sealed record MediaUsbScanSnapshot(
    DeviceSnapshot Snapshot,
    IReadOnlyList<MediaUsbCandidateViewModel> Candidates,
    IReadOnlyList<DetectedBackupLocation> AllDetectedBackups,
    IReadOnlyList<int> RunningProgramDiskNumbers,
    IReadOnlyList<int> TemporaryWorkingDiskNumbers,
    IReadOnlyList<int> PayloadSourceDiskNumbers);

public interface IMediaFileDownloader
{
    Task DownloadHttpsFileAsync(
        Uri httpsUri,
        string destinationFilePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IAuthenticodeSignatureVerifier
{
    AuthenticodeVerificationResult VerifyMicrosoftInstallerSignature(string filePath);
}

public interface IMediaMakerBackend
{
    AdkDetectionResult DetectAdk();

    Task<AdkDetectionResult> ProvisionAdkAsync(
        bool userAcceptedLicenseTerms,
        IProgress<MediaPreparationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<VerifiedMediaPayload> BuildLocalPayloadAsync(
        string? optionalDriversDirectory,
        bool use2023BootSignature,
        IProgress<MediaPreparationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<VerifiedMediaPayload> ImportAndVerifyPayloadAsync(
        string payloadDirectoryPath,
        string independentManifestSha256,
        CancellationToken cancellationToken = default);

    MediaUsbScanSnapshot ScanUsbCandidates(string? activePayloadDirectory);

    Task<UsbMediaWriteResult> ExecuteUsbWriteAsync(
        DeviceSnapshot confirmedSnapshot,
        VerifiedMediaPayload verifiedPayload,
        string? independentExpectedManifestSha256,
        OperationPlan usbPlan,
        Confirmation confirmation,
        IProgress<UsbWriteProgress>? progress = null,
        CancellationToken cancellationToken = default);

    IReadOnlyList<BrowserVolumeItem> GetBrowsableLocalVolumes();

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

    void RestartToAdvancedBootMenu();
}
