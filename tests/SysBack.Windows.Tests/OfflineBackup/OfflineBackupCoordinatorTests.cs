using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Files;
using SysBack.Windows.OfflineBackup;
using Xunit;

namespace SysBack.Windows.Tests.OfflineBackup;

public sealed class OfflineBackupCoordinatorTests : IDisposable
{
    private readonly string _sandboxRoot;

    public OfflineBackupCoordinatorTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), "SysBackT43Tests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(_sandboxRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_sandboxRoot))
        {
            try
            {
                Directory.Delete(_sandboxRoot, recursive: true);
            }
            catch
            {
                // ignore temp cleanup
            }
        }
    }

    [Fact]
    public void Architecture_OfflineBackupTypes_NeverReferenceVssOrSnapshotProvider()
    {
        Type[] offlineTypes = typeof(OfflineBackupCoordinator).Assembly
            .GetTypes()
            .Where(t => t.Namespace is not null && t.Namespace.StartsWith("SysBack.Windows.OfflineBackup", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(offlineTypes);

        foreach (Type t in offlineTypes)
        {
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                Assert.False(IsVssRelatedType(f.FieldType), $"Field {t.FullName}.{f.Name} references VSS type {f.FieldType.FullName}");
            }

            foreach (ConstructorInfo ctor in t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                foreach (ParameterInfo p in ctor.GetParameters())
                {
                    Assert.False(IsVssRelatedType(p.ParameterType), $"Ctor {t.FullName} param {p.Name} references VSS type {p.ParameterType.FullName}");
                }
            }
        }
    }

    [Fact]
    public void DiscoverCandidates_ExcludesWinPeXDriveAndBootUsbDisk_AndReadsWindowsDriveLetterFromOfflineRegistry()
    {
        (DeviceSnapshot snap, BootSourceResolution bootSource, string mountedWinRoot, string targetBackupDir) =
            BuildWinPeSnapshotWithOfflineWindowsMountedAtF();
        _ = targetBackupDir;

        var fakeInspector = new FakeOfflineSourceInspector(offlineRegistryDriveLetter: "C:");
        var fakeHealth = new FakeOfflineHealthProvider();
        var coordinator = CreateCoordinator(snap, mountedWinRoot, fakeInspector, fakeHealth);

        IReadOnlyList<OfflineWindowsInstallationCandidate> candidates =
            coordinator.DiscoverOfflineWindowsInstallations(bootSource, TestContext.Current.CancellationToken);

        // Must exclude WinPE X: and Boot USB Disk 9, finding ONLY Disk 0's offline Windows installation!
        OfflineWindowsInstallationCandidate single = Assert.Single(candidates);
        Assert.Equal(0, single.DiskNumber);
        Assert.Equal(mountedWinRoot, single.CurrentPeMountedRootPath);
        // windowsDriveLetter MUST be "C:" from offline registry, NEVER "F:" from WinPE!
        Assert.Equal("C:", single.OfflineRegistryWindowsDriveLetter);
    }

    [Theory]
    [InlineData("hibernated-hibr")]
    [InlineData("faststartup-wake")]
    [InlineData("dirty-chkdsk")]
    [InlineData("concurrent-write-unprotected")]
    public async Task ExecuteAsync_RejectsHibernatedFastStartupDirtyOrUnlockableVolumesBeforeCapture(string failureCase)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceSnapshot snap, BootSourceResolution bootSource, string mountedWinRoot, string targetBackupDir) =
            BuildWinPeSnapshotWithOfflineWindowsMountedAtF();

        if (failureCase == "hibernated-hibr")
        {
            File.WriteAllBytes(Path.Combine(mountedWinRoot, "hiberfil.sys"), "HIBR\x01\x02\x03\x04"u8.ToArray());
        }
        else if (failureCase == "faststartup-wake")
        {
            File.WriteAllBytes(Path.Combine(mountedWinRoot, "hiberfil.sys"), "wake\x01\x02\x03\x04"u8.ToArray());
        }

        var fakeInspector = new FakeOfflineSourceInspector(offlineRegistryDriveLetter: "C:");
        var fakeHealth = new FakeOfflineHealthProvider
        {
            IsDirty = failureCase == "dirty-chkdsk",
            CanPreventConcurrentWrites = failureCase != "concurrent-write-unprotected"
        };
        var fakeWim = new FakeOfflineCaptureWimEngine();
        var coordinator = CreateCoordinator(snap, mountedWinRoot, fakeInspector, fakeHealth, fakeWim);

        Guid winPartGuid = snap.Disks.First(d => d.DiskNumber == 0).Partitions.First(p => p.PartitionNumber == 2).UniqueGuid!.Value;
        SysBackException ex = await Assert.ThrowsAsync<SysBackException>(() =>
            coordinator.ExecuteOfflineBackupAsync(new OfflineBackupRequest
            {
                BootSource = bootSource,
                SourceDiskNumber = 0,
                SourceWindowsPartitionGuid = winPartGuid,
                TargetRootDirectory = targetBackupDir,
                IncludeEspImage = false,
                IncludeSeparateWinReImage = false,
                AcknowledgeSamePhysicalDiskRisk = true
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.VolumeInUse, ex.Error.Id);
        Assert.Equal(0, fakeWim.CaptureCalls);
    }

    [Fact]
    public async Task ExecuteAsync_CleanShutdownVolume_MarksManifestOfflineWithNullVssWriters_AndPassesFullRepositoryVerification()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (DeviceSnapshot snap, BootSourceResolution bootSource, string mountedWinRoot, string targetBackupDir) =
            BuildWinPeSnapshotWithOfflineWindowsMountedAtF();

        // Cleanly shut down hiberfil.sys has zeroed header (no HIBR/WAKE signature)
        File.WriteAllBytes(Path.Combine(mountedWinRoot, "hiberfil.sys"), new byte[64]);

        var fakeInspector = new FakeOfflineSourceInspector(offlineRegistryDriveLetter: "C:");
        var fakeHealth = new FakeOfflineHealthProvider();
        var fakeWim = new FakeOfflineCaptureWimEngine();
        var coordinator = CreateCoordinator(snap, mountedWinRoot, fakeInspector, fakeHealth, fakeWim);

        Guid winPartGuid = snap.Disks.First(d => d.DiskNumber == 0).Partitions.First(p => p.PartitionNumber == 2).UniqueGuid!.Value;
        OnlineBackupResult result = await coordinator.ExecuteOfflineBackupAsync(new OfflineBackupRequest
        {
            BootSource = bootSource,
            SourceDiskNumber = 0,
            SourceWindowsPartitionGuid = winPartGuid,
            TargetRootDirectory = targetBackupDir,
            BackupNamePrefix = "OfflineWinPeTest",
            IncludeEspImage = false,
            IncludeSeparateWinReImage = true,
            AcknowledgeSamePhysicalDiskRisk = true
        }, cancellationToken: ct);

        Assert.Equal(CaptureMethod.Offline, result.Manifest.Capture.Method);
        Assert.Null(result.Manifest.Capture.VssWriters);
        Assert.Equal("C:", result.Manifest.Source.WindowsDriveLetter);
        Assert.Equal(1, fakeWim.CaptureCalls);
        Assert.True(File.Exists(result.WimPath));
        Assert.True(File.Exists(result.ManifestPath));

        // Verify BackupRepository.VerifyFullAsync accepts the published offline backup!
        var repo = new BackupRepository(fakeWim, new WindowsFileIdentityResolver());
        using VerifiedBackup verified = await repo.VerifyFullAsync(result.BackupDirectoryPath, cancellationToken: ct);
        Assert.Equal(CaptureMethod.Offline, verified.Manifest.Capture.Method);
        Assert.Equal("C:", verified.Manifest.Source.WindowsDriveLetter);
    }

    [Fact]
    public void Win32OfflineVolumeHealthAndLockProvider_SucceedsOnMountedVolumeWithoutFsctlLockError5_BlocksWriters_AndAllowsReaders()
    {
        string fakeWinRoot = Path.Combine(_sandboxRoot, "MountedOfflineWin");
        string cfgDir = Path.Combine(fakeWinRoot, "Windows", "System32", "config");
        Directory.CreateDirectory(cfgDir);
        string systemHive = Path.Combine(cfgDir, "SYSTEM");
        string softwareHive = Path.Combine(cfgDir, "SOFTWARE");
        File.WriteAllBytes(systemHive, [1, 2, 3, 4]);
        File.WriteAllBytes(softwareHive, [5, 6, 7, 8]);

        string rootDrive = Path.GetPathRoot(_sandboxRoot) ?? @"C:\";
        char driveLetter = char.ToUpperInvariant(rootDrive[0]);
        var liveMountedVol = new VolumeInfo
        {
            VolumePath = null,
            DriveLetter = driveLetter,
            MountPoints = [rootDrive],
            Label = "MountedTest",
            FileSystem = "NTFS",
            SizeBytes = 100L * 1024 * 1024 * 1024,
            FreeBytes = 50L * 1024 * 1024 * 1024,
            IsReadOnly = false,
            IsOffline = false,
            BitLockerState = BitLockerState.NotEncrypted,
            DiskExtents = []
        };

        var provider = new Win32OfflineVolumeHealthAndLockProvider();

        // 1. On a mounted volume (where FSCTL_LOCK_VOLUME fails with ERROR_ACCESS_DENIED 5!), guard must succeed
        using (IDisposable? guard = provider.TryAcquireConcurrentWriteGuard(liveMountedVol, fakeWinRoot, out string? reason))
        {
            Assert.True(guard is not null, $"Expected write guard to succeed on mounted volume, but failed: {reason}");

            // Concurrent read (like WIMCaptureImage) must succeed
            using (var reader = new FileStream(systemHive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.Equal(4, reader.Length);
            }

            // Concurrent write must be blocked by sharing violation
            Assert.Throws<IOException>(() =>
                new FileStream(systemHive, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
        }

        // 2. If another process already holds SYSTEM open for writing, guard must reject and return null
        using (var activeWriter = new FileStream(systemHive, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            IDisposable? blocked = provider.TryAcquireConcurrentWriteGuard(liveMountedVol, fakeWinRoot, out string? blockedReason);
            Assert.Null(blocked);
            Assert.False(string.IsNullOrWhiteSpace(blockedReason));
        }

        // 3. Friendly Chinese Windows SKU translation ("Core" + 26100 -> "Windows 11 家庭版")
        Assert.Equal("Windows 11 家庭版", Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName("Windows 10 Home", "Core", "26100.2894"));
        Assert.Equal("Windows 11 家庭中文版", Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName("Windows 10 Home China", "CoreCountrySpecific", "26100"));
        Assert.Equal("Windows 10 专业版", Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName("Windows 10 Pro", "Professional", "19045"));
    }

    private static bool IsVssRelatedType(Type type)
    {
        string fullName = type.FullName ?? type.Name;
        return fullName.Contains("Vss", StringComparison.OrdinalIgnoreCase) ||
               fullName.Contains("ISnapshotProvider", StringComparison.OrdinalIgnoreCase) ||
               fullName.Contains("Snapshots", StringComparison.OrdinalIgnoreCase);
    }

    private OfflineBackupCoordinator CreateCoordinator(
        DeviceSnapshot snap,
        string mountedWinRoot,
        IOfflineSourceSystemInspector inspector,
        IOfflineVolumeHealthAndLockProvider health,
        FakeOfflineCaptureWimEngine? wimEngine = null)
    {
        FakeOfflineCaptureWimEngine wim = wimEngine ?? new FakeOfflineCaptureWimEngine();
        var resolver = new WindowsFileIdentityResolver();
        var repo = new BackupRepository(wim, resolver);
        var shared = new BackupSharedPipeline(resolver, repo);

        // Ensure target backup dir resides on current host NTFS volume so WindowsFileIdentityResolver resolves real handle extents
        using LockedFileIdentity hostHandle = resolver.OpenReadAndResolve(_sandboxRoot, disallowReparsePoint: false);
        VolumeDiskExtent hostExt = hostHandle.Identity.DiskExtents.FirstOrDefault()
            ?? new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 100L * 1024 * 1024 * 1024 };

        DeviceSnapshot patchedSnap = PatchTargetBackupVolumeToMatchHostHandle(snap, hostHandle.Identity.VolumeGuid, hostExt);

        return new OfflineBackupCoordinator(
            new FixedEnumerator(patchedSnap),
            wim,
            shared,
            new FileSystemEfsScanner(),
            inspector,
            health,
            singleInstanceGuard: new MutexSingleInstanceGuard($"Local\\SysBack_T43Test_{Guid.NewGuid():N}"),
            volumeMountResolver: vol => vol.DriveLetter == 'F' ? mountedWinRoot : Path.Combine(_sandboxRoot, "winre-src"));
    }

    private static DeviceSnapshot PatchTargetBackupVolumeToMatchHostHandle(
        DeviceSnapshot snap,
        Guid? hostVolGuid,
        VolumeDiskExtent hostExtent)
    {
        var updatedDisks = snap.Disks.Select(d =>
            d.DiskNumber == 1
                ? d with
                {
                    DiskNumber = hostExtent.DiskNumber == 0 ? 1 : hostExtent.DiskNumber,
                    Partitions =
                    [
                        new PartitionInfo
                        {
                            PartitionNumber = hostExtent.PartitionNumber ?? 1,
                            TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                            UniqueGuid = Guid.Parse("88888888-8888-8888-8888-888888888888"),
                            OffsetBytes = hostExtent.OffsetBytes,
                            LengthBytes = hostExtent.LengthBytes,
                            IsReadOnly = false
                        }
                    ]
                }
                : (hostExtent.DiskNumber == 0 && d.DiskNumber == 0
                    ? d with { DiskNumber = 5 }
                    : d)).ToArray();

        int srcDiskNum = hostExtent.DiskNumber == 0 ? 5 : 0;
        int tgtDiskNum = hostExtent.DiskNumber == 0 ? 0 : hostExtent.DiskNumber;
        if (updatedDisks.All(d => d.DiskNumber != tgtDiskNum))
        {
            updatedDisks =
            [
                .. updatedDisks,
                new DiskInfo
                {
                    DiskNumber = tgtDiskNum,
                    UniqueId = "TARGET-DISK-HOST",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = hostExtent.OffsetBytes + hostExtent.LengthBytes + (10L * 1024 * 1024),
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Nvme,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = false,
                    Partitions = [new PartitionInfo { PartitionNumber = 1, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = Guid.Parse("88888888-8888-8888-8888-888888888888"), OffsetBytes = hostExtent.OffsetBytes, LengthBytes = hostExtent.LengthBytes, IsReadOnly = false }]
                }
            ];
        }

        var updatedVols = snap.Volumes.Select(v =>
        {
            if (v.Label == "BackupTarget")
            {
                return v with
                {
                    VolumeGuid = hostVolGuid ?? v.VolumeGuid,
                    DiskExtents = [hostExtent with { DiskNumber = tgtDiskNum }]
                };
            }

            if (v.DriveLetter == 'F' || v.Label == "WinRE")
            {
                return v with
                {
                    DiskExtents = v.DiskExtents.Select(e => e with { DiskNumber = srcDiskNum }).ToArray()
                };
            }

            return v;
        }).ToArray();

        if (srcDiskNum != 0)
        {
            // Keep source disk at 0 ONLY when hostExtent isn't on disk 0; wait - our test passes SourceDiskNumber = 0!
            // If hostExtent.DiskNumber == 0, keep source disk = 0 at high offset 900 GiB so extents never overlap!
            const long highOff = 900L * 1024 * 1024 * 1024;
            return BuildDisjointSameDiskZeroFallback(snap, hostVolGuid, hostExtent, highOff);
        }

        return snap with { Disks = updatedDisks, Volumes = updatedVols };
    }

    private static DeviceSnapshot BuildDisjointSameDiskZeroFallback(
        DeviceSnapshot snap,
        Guid? hostVolGuid,
        VolumeDiskExtent hostExtent,
        long srcWinOffset)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        Guid espGuid = Guid.Parse("11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid winGuid = Guid.Parse("22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Guid reGuid = Guid.Parse("33333333-cccc-cccc-cccc-cccccccccccc");

        var disk0 = new DiskInfo
        {
            DiskNumber = 0,
            UniqueId = "OFFLINE-SRC-DISK0",
            DiskGuid = Guid.Parse("00000000-1111-2222-3333-444444444444"),
            Model = "Offline Source NVMe",
            PartitionStyle = PartitionStyle.Gpt,
            SizeBytes = 2000 * gib,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            BusType = StorageBusType.Nvme,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = false,
            IsBoot = false,
            Partitions =
            [
                new PartitionInfo { PartitionNumber = 1, TypeGuid = LayoutConstants.GptEspTypeGuid, UniqueGuid = espGuid, OffsetBytes = srcWinOffset - (200 * mib), LengthBytes = 100 * mib, IsReadOnly = false },
                new PartitionInfo { PartitionNumber = 2, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = winGuid, OffsetBytes = srcWinOffset, LengthBytes = 60 * gib, IsReadOnly = false },
                new PartitionInfo { PartitionNumber = 3, TypeGuid = LayoutConstants.GptWinReTypeGuid, UniqueGuid = reGuid, OffsetBytes = srcWinOffset + (61 * gib), LengthBytes = 800 * mib, IsReadOnly = false }
            ]
        };

        var disk1 = new DiskInfo
        {
            DiskNumber = hostExtent.DiskNumber,
            UniqueId = "BACKUP-DISK-HOST",
            PartitionStyle = PartitionStyle.Gpt,
            SizeBytes = 2000 * gib,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            BusType = StorageBusType.Nvme,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = false,
            IsBoot = false,
            Partitions = []
        };

        DiskInfo[] disks = hostExtent.DiskNumber == 0 ? [disk0] : [disk0, disk1];

        var vols = new List<VolumeInfo>
        {
            // WinPE X: ramdisk -> MUST NEVER be listed as offline Windows candidate!
            new()
            {
                VolumeGuid = Guid.Parse("xxxxxxxx-0000-0000-0000-000000000000".Replace('x', 'a')),
                VolumePath = @"X:\",
                DriveLetter = 'X',
                MountPoints = [@"X:\"],
                FileSystem = "NTFS",
                Label = "Boot",
                SizeBytes = 1 * gib,
                FreeBytes = 512 * mib,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = []
            },
            // Offline Windows mounted at F: in WinPE (true drive letter in offline registry is C:!)
            new()
            {
                VolumeGuid = winGuid,
                VolumePath = $@"\\?\Volume{{{winGuid:D}}}\",
                DriveLetter = 'F',
                MountPoints = [@"F:\"],
                FileSystem = "NTFS",
                Label = "OS",
                SizeBytes = 60 * gib,
                FreeBytes = 45 * gib,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 2, OffsetBytes = srcWinOffset, LengthBytes = 60 * gib }]
            },
            new()
            {
                VolumeGuid = reGuid,
                VolumePath = $@"\\?\Volume{{{reGuid:D}}}\",
                MountPoints = [],
                FileSystem = "NTFS",
                Label = "WinRE",
                SizeBytes = 800 * mib,
                FreeBytes = 250 * mib,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = srcWinOffset + (61 * gib), LengthBytes = 800 * mib }]
            },
            new()
            {
                VolumeGuid = hostVolGuid ?? Guid.Parse("77777777-7777-7777-7777-777777777777"),
                VolumePath = $@"\\?\Volume{{{(hostVolGuid ?? Guid.Parse("77777777-7777-7777-7777-777777777777")):D}}}\",
                DriveLetter = 'G',
                MountPoints = [@"G:\"],
                FileSystem = "NTFS",
                Label = "BackupTarget",
                SizeBytes = 500 * gib,
                FreeBytes = 400 * gib,
                IsReadOnly = false,
                IsOffline = false,
                BitLockerState = BitLockerState.NotEncrypted,
                DiskExtents = [hostExtent]
            }
        };

        return snap with { Disks = disks, Volumes = vols };
    }

    private (DeviceSnapshot Snapshot, BootSourceResolution BootSource, string MountedWinRoot, string TargetBackupDir)
        BuildWinPeSnapshotWithOfflineWindowsMountedAtF()
    {
        string mountedWinRoot = Path.Combine(_sandboxRoot, "offline-win-f");
        Directory.CreateDirectory(Path.Combine(mountedWinRoot, @"Windows\System32\config"));
        File.WriteAllText(Path.Combine(mountedWinRoot, @"Windows\System32\config\SYSTEM"), "OFFLINE_SYSTEM");
        File.WriteAllText(Path.Combine(mountedWinRoot, @"Windows\System32\config\SOFTWARE"), "OFFLINE_SOFTWARE");
        File.WriteAllText(Path.Combine(mountedWinRoot, @"Windows\System32\winload.efi"), "OFFLINE_WINLOAD");

        string winReSrc = Path.Combine(_sandboxRoot, "winre-src");
        Directory.CreateDirectory(Path.Combine(winReSrc, @"Recovery\WindowsRE"));
        File.WriteAllText(Path.Combine(winReSrc, @"Recovery\WindowsRE\winre.wim"), "OFFLINE_WINRE_WIM");

        string targetBackupDir = Path.Combine(_sandboxRoot, "target-backups");
        Directory.CreateDirectory(targetBackupDir);

        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        Guid espGuid = Guid.Parse("11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid winGuid = Guid.Parse("22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Guid reGuid = Guid.Parse("33333333-cccc-cccc-cccc-cccccccccccc");

        var snap = new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 0,
                    UniqueId = "OFFLINE-SRC-DISK0",
                    DiskGuid = Guid.Parse("00000000-1111-2222-3333-444444444444"),
                    Model = "Offline Source NVMe",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = 128 * gib,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Nvme,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = false,
                    Partitions =
                    [
                        new PartitionInfo { PartitionNumber = 1, TypeGuid = LayoutConstants.GptEspTypeGuid, UniqueGuid = espGuid, OffsetBytes = 1 * mib, LengthBytes = 100 * mib, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 2, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = winGuid, OffsetBytes = 120 * mib, LengthBytes = 60 * gib, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 3, TypeGuid = LayoutConstants.GptWinReTypeGuid, UniqueGuid = reGuid, OffsetBytes = 61 * gib, LengthBytes = 800 * mib, IsReadOnly = false }
                    ]
                },
                new DiskInfo
                {
                    DiskNumber = 9,
                    UniqueId = "USB-RESCUE-BOOT-9",
                    Model = "SysBack Rescue USB",
                    PartitionStyle = PartitionStyle.Mbr,
                    SizeBytes = 32 * gib,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = true,
                    Partitions = [new PartitionInfo { PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 2 * gib, IsReadOnly = false }]
                }
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000"),
                    VolumePath = @"X:\",
                    DriveLetter = 'X',
                    MountPoints = [@"X:\"],
                    FileSystem = "NTFS",
                    Label = "Boot",
                    SizeBytes = 1 * gib,
                    FreeBytes = 512 * mib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = []
                },
                new VolumeInfo
                {
                    VolumeGuid = winGuid,
                    VolumePath = $@"\\?\Volume{{{winGuid:D}}}\",
                    DriveLetter = 'F',
                    MountPoints = [@"F:\"],
                    FileSystem = "NTFS",
                    Label = "OS",
                    SizeBytes = 60 * gib,
                    FreeBytes = 45 * gib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 2, OffsetBytes = 120 * mib, LengthBytes = 60 * gib }]
                },
                new VolumeInfo
                {
                    VolumeGuid = reGuid,
                    VolumePath = $@"\\?\Volume{{{reGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "NTFS",
                    Label = "WinRE",
                    SizeBytes = 800 * mib,
                    FreeBytes = 250 * mib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = 61 * gib, LengthBytes = 800 * mib }]
                },
                new VolumeInfo
                {
                    VolumeGuid = Guid.Parse("77777777-7777-7777-7777-777777777777"),
                    VolumePath = @"\\?\Volume{77777777-7777-7777-7777-777777777777}\",
                    DriveLetter = 'G',
                    MountPoints = [@"G:\"],
                    FileSystem = "NTFS",
                    Label = "BackupTarget",
                    SizeBytes = 500 * gib,
                    FreeBytes = 400 * gib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 499 * gib }]
                }
            ]
        };

        return (snap, BootSourceResolution.UniquePhysicalDisk(9), mountedWinRoot, targetBackupDir);
    }

    private sealed class FixedEnumerator(DeviceSnapshot snap) : IDeviceEnumerator
    {
        public DeviceSnapshot Enumerate(CancellationToken cancellationToken = default) => snap;
    }

    private sealed class FakeOfflineSourceInspector(string offlineRegistryDriveLetter) : IOfflineSourceSystemInspector
    {
        public SourceOsMetadata InspectOfflineSourceOs(
            string mountedWindowsRootPath,
            Guid sourceWindowsPartitionGuid,
            string? mountedSeparateWinReRootPath) =>
            new(
                WindowsVersion: "10.0.26100",
                WindowsBuild: "26100.1742",
                Edition: "Professional",
                Architecture: "x64",
                FirmwareMode: FirmwareMode.Uefi,
                WindowsDriveLetter: offlineRegistryDriveLetter,
                InWindowsWinReWimSizeBytes: null,
                SeparatePartitionWinReWimSizeBytes: mountedSeparateWinReRootPath is not null ? 550L * 1024 * 1024 : null);
    }

    private sealed class FakeOfflineHealthProvider : IOfflineVolumeHealthAndLockProvider
    {
        public bool IsDirty { get; init; }

        public bool CanPreventConcurrentWrites { get; init; } = true;

        public bool TryCheckVolumeDirtyState(VolumeInfo volume, out bool isDirty, out string? failureReason)
        {
            isDirty = IsDirty;
            failureReason = IsDirty ? "检测到待修复的文件系统错误标记。" : null;
            return true;
        }

        public IDisposable? TryAcquireConcurrentWriteGuard(VolumeInfo volume, string mountedWindowsRootPath, out string? failureReason)
        {
            if (!CanPreventConcurrentWrites)
            {
                failureReason = "源分区存在其他活动写入句柄，无法阻止并发修改。";
                return null;
            }

            failureReason = null;
            return new DummyGuard();
        }

        private sealed class DummyGuard : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class FakeOfflineCaptureWimEngine : IWimEngine
    {
        private readonly List<WimImageInfo> _captured = [];

        public int CaptureCalls { get; private set; }

        public Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            _captured.Clear();
            byte[] fakeWim = new byte[4096];
            RandomNumberGenerator.Fill(fakeWim);
            "MSWIM\0\0\0"u8.CopyTo(fakeWim);
            File.WriteAllBytes(request.WimPath, fakeWim);

            var info = new WimImageInfo
            {
                Index = 1,
                BackupId = request.BackupId,
                Role = request.Role,
                FileCount = 1500,
                UncompressedSizeBytes = 15L * 1024 * 1024 * 1024
            };
            _captured.Add(info);
            return Task.FromResult(info);
        }

        public Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var info = new WimImageInfo
            {
                Index = _captured.Count + 1,
                BackupId = request.BackupId,
                Role = request.Role,
                FileCount = 15,
                UncompressedSizeBytes = 550L * 1024 * 1024
            };
            _captured.Add(info);
            return Task.FromResult(info);
        }

        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WimInfo
            {
                WimPath = wimPath,
                FileSizeBytes = new FileInfo(wimPath).Length,
                Compression = WimCompression.Lzx,
                Images = _captured.ToArray()
            });

        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
