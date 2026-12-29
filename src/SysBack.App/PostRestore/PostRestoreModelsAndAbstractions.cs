using SysBack.Core.Devices;
using SysBack.Windows.Boot;

namespace SysBack.App.PostRestore;

public enum PostRestoreCardSeverity
{
    Healthy,
    Attention,
    ActionNeeded
}

public sealed record PostRestoreContext
{
    public string ExpectedWindowsDriveLetter { get; init; } = "C:";

    public string RestoreMode { get; init; } = "Unknown";

    public DateTimeOffset? RestoredUtc { get; init; }

    public WinReProvisioningState? OfflineWinReState { get; init; }

    public bool SourceWasBitLockerEncrypted { get; init; }
}

public sealed record PostRestoreRawObservation(
    bool IsNormalWindowsNotWinPe,
    bool IsUefiBoot,
    bool? IsSecureBootEnabled,
    string ActualWindowsDriveLetter,
    WinReProvisioningState WinReState,
    string WinReRawNote,
    BitLockerState SystemVolumeBitLockerState);

public sealed record PostRestoreStatusCard(
    string Title,
    string BadgeText,
    PostRestoreCardSeverity Severity,
    string SummaryText,
    string NextStepAdvice);

public sealed record PostRestoreInspectionReport
{
    public required bool IsUefiBoot { get; init; }

    public required bool? IsSecureBootEnabled { get; init; }

    public required bool IsBootedFromLocalFixedDisk { get; init; }

    public required string ActualWindowsDriveLetter { get; init; }

    public required string ExpectedWindowsDriveLetter { get; init; }

    public required bool IsDriveLetterMatched { get; init; }

    public required WinReProvisioningState WinReState { get; init; }

    public required BitLockerState SystemVolumeBitLockerState { get; init; }

    public required bool SourceWasBitLockerEncrypted { get; init; }

    public required PostRestoreStatusCard BootCard { get; init; }

    public required PostRestoreStatusCard DriveLetterCard { get; init; }

    public required PostRestoreStatusCard WinReCard { get; init; }

    public required PostRestoreStatusCard BitLockerCard { get; init; }

    public required string TechnicalSummary { get; init; }
}

public interface IPostRestoreProbe
{
    PostRestoreContext? TryLoadDeployedContext();

    PostRestoreRawObservation ObserveCurrentSystem();

    (bool Succeeded, int ExitCode, string Message) TryEnableWinRe();
}
