using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Files;
using Xunit;

namespace SysBack.Windows.Tests.Files;

public sealed class WindowsFileIdentityResolverTests
{
    [Fact]
    public void ResolveFromSimulatedBackend_CapturesFinalPaths128BitFileIdExtentsAndReplacementDetection()
    {
        Guid volGuid = Guid.Parse("80000000-0000-4000-8000-000000000001");
        var backend = new FakeFileIdentityBackend
        {
            ResultToReturn = CreateSampleIdentity(volGuid),
        };

        var resolver = new WindowsFileIdentityResolver(backend);
        using var dummyHandle = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        FileIdentityInfo info = resolver.ResolveFromHandle(dummyHandle);

        Assert.Equal(volGuid, info.VolumeGuid);
        Assert.False(info.IsEncryptedEfs);
        Assert.False(info.IsReparsePoint);
        Assert.False(info.IsSpannedAcrossDisks);
        Assert.Single(info.DiskExtents);
        Assert.True(info.HasSameFileIdentity(info));

        FileIdentityInfo replacedFile = info with { FileIdLow = 0x0000000000010099UL };
        Assert.False(info.HasSameFileIdentity(replacedFile));
    }

    [Fact]
    public void OpenReadAndResolve_NetworkOrSpannedOrReparsePoint_RejectsAndDisposesHandle()
    {
        Guid volGuid = Guid.Parse("80000000-0000-4000-8000-000000000001");

        // 1. Reparse point rejected when disallowReparsePoint = true
        var reparseBackend = new FakeFileIdentityBackend
        {
            ResultToReturn = CreateSampleIdentity(volGuid) with
            {
                Attributes = FileAttributes.Archive | FileAttributes.ReparsePoint,
            },
        };

        var exReparse = Assert.Throws<SysBackException>(() =>
            new WindowsFileIdentityResolver(reparseBackend).OpenReadAndResolve(@"D:\MountAlias\file.wim", disallowReparsePoint: true));
        Assert.Equal(SysBackErrorId.UnsupportedFile, exReparse.Error.Id);
        Assert.True(reparseBackend.LastOpenedHandleWasClosed);

        // 2. Remote/UNC path rejected
        var remoteBackend = new FakeFileIdentityBackend
        {
            ResultToReturn = CreateSampleIdentity(volGuid) with
            {
                FinalDosPath = @"\\?\UNC\server\share\backup.wim",
                IsRemoteOrNetwork = true,
                DiskExtents = [],
            },
        };

        var exRemote = Assert.Throws<SysBackException>(() =>
            new WindowsFileIdentityResolver(remoteBackend).OpenReadAndResolve(@"\\server\share\backup.wim"));
        Assert.Equal(SysBackErrorId.UnsupportedFile, exRemote.Error.Id);
        Assert.True(remoteBackend.LastOpenedHandleWasClosed);

        // 3. Cross-disk spanned volume rejected when rejectSpannedOrUnmappedVolume = true
        var spannedBackend = new FakeFileIdentityBackend
        {
            ResultToReturn = CreateSampleIdentity(volGuid) with
            {
                DiskExtents =
                [
                    new VolumeDiskExtent { DiskNumber = 1, OffsetBytes = 1_048_576L, LengthBytes = 10_000_000_000L },
                    new VolumeDiskExtent { DiskNumber = 2, OffsetBytes = 1_048_576L, LengthBytes = 10_000_000_000L },
                ],
            },
        };

        var exSpanned = Assert.Throws<SysBackException>(() =>
            new WindowsFileIdentityResolver(spannedBackend).OpenReadAndResolve(
                @"E:\SysBack\backup.wim",
                rejectSpannedOrUnmappedVolume: true));
        Assert.Equal(SysBackErrorId.UnsupportedFile, exSpanned.Error.Id);
        Assert.True(spannedBackend.LastOpenedHandleWasClosed);
    }

    [Fact]
    public void FileIdentityInfo_DetectsEfsAttribute()
    {
        Guid volGuid = Guid.Parse("80000000-0000-4000-8000-000000000001");
        FileIdentityInfo efsInfo = CreateSampleIdentity(volGuid) with
        {
            Attributes = FileAttributes.Archive | FileAttributes.Encrypted,
        };

        Assert.True(efsInfo.IsEncryptedEfs);
    }

    private static FileIdentityInfo CreateSampleIdentity(Guid volGuid) => new()
    {
        FinalDosPath = @"\\?\D:\Backups\SysBack\20261229-001\20261229-001.wim",
        FinalVolumeGuidPath = $@"\\?\Volume{{{volGuid}}}\Backups\SysBack\20261229-001\20261229-001.wim",
        VolumeGuidRootPath = $@"\\?\Volume{{{volGuid}}}\",
        VolumeGuid = volGuid,
        VolumeSerialNumber = 0x1234ABCDUL,
        FileIdLow = 0x0000000000010020UL,
        FileIdHigh = 0x0000000000000005UL,
        FileSizeBytes = 12_345_678_901L,
        Attributes = FileAttributes.Archive,
        IsRemoteOrNetwork = false,
        DiskExtents =
        [
            new VolumeDiskExtent
            {
                DiskNumber = 1,
                PartitionNumber = 1,
                OffsetBytes = 1_048_576L,
                LengthBytes = 500_000_000_000L,
            },
        ],
    };

    private sealed class FakeFileIdentityBackend : IFileIdentityBackend
    {
        private SafeFileHandle? _lastHandle;

        public required FileIdentityInfo ResultToReturn { get; init; }

        public bool LastOpenedHandleWasClosed => _lastHandle?.IsClosed == true;

        public SafeFileHandle OpenReadHandle(string path, bool openReparsePoint)
        {
            _lastHandle = new SafeFileHandle(new IntPtr(0x1234), ownsHandle: false);
            return _lastHandle;
        }

        public FileIdentityInfo ResolveFromHandle(SafeFileHandle handle) => ResultToReturn;
    }
}
