using SysBack.Core.Diagnostics;
using Xunit;

namespace SysBack.Core.Tests.Contracts;

public sealed class ErrorIdentifierTests
{
    public static TheoryData<string> RequiredErrorIds => new()
    {
        "DeviceIdentityChanged",
        "SourceConflict",
        "BootDiskConflict",
        "VolumeInUse",
        "InsufficientSpace",
        "BackupInvalid",
        "VersionUnsupported",
        "UnsupportedFile",
        "VssFailed",
        "WimFailed",
        "DriveLetterFixFailed",
        "CloudSyncGuardFailed",
        "RepartitionRequired",
        "BootRepairRequired",
        "Canceled",
    };

    [Theory]
    [MemberData(nameof(RequiredErrorIds))]
    public void ErrorId_IsDefined(string id)
    {
        Assert.True(
            Enum.TryParse<SysBackErrorId>(id, ignoreCase: false, out _),
            $"Missing SysBackErrorId.{id}");
    }
}
