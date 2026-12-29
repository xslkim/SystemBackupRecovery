using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

public interface IReShellWorkspace
{
    WinPeStartupReport StartupReport { get; }

    int HardwareEpoch { get; }

    IOperationJournal Journal { get; }

    DeviceSnapshot GetLatestDevices(bool forceRescan = false);

    IReadOnlyList<VolumeInfo> GetLockedBitLockerVolumes();

    string? TryGetRecoveryKeyIdPrefix(VolumeInfo volume);

    BitLockerUnlockOutcome UnlockVolumeWithRecoveryKey(VolumeInfo volume, string recoveryKey48Digit);

    BitLockerUnlockOutcome UnlockVolumeWithPassphrase(VolumeInfo volume, string passphrase);

    DriverLoadOutcome LoadDriverAndRescan(string infFilePath);

    IReadOnlyList<BrowserVolumeItem> MountAndGetBrowsableDataVolumes();

    IReadOnlyList<string> ListSubdirectoriesSafe(string directoryPath);

    IReadOnlyList<string> ListInfFilesSafe(string directoryPath);

    void RequestSystemPowerAction(bool reboot);
}
