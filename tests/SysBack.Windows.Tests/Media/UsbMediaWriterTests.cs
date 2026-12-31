using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Media;
using SysBack.Windows.Storage;
using Xunit;

namespace SysBack.Windows.Tests.Media;

public sealed class UsbMediaWriterTests : IDisposable
{
    private const long MiB = LayoutConstants.OneMiB;
    private const long GiB = LayoutConstants.OneGiB;
    private readonly string _tempRoot;

    public UsbMediaWriterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SysBack_T32_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // ignore temp cleanup failure
        }
    }

    [Fact]
    public void PayloadVerifier_ValidPayloadAndIndependentDigest_SucceedsAndComputesDeterministicIdentity()
    {
        (string payloadDir, string manifestSha) = CreateSyntheticPayloadTree("valid_payload");
        var verifier = new PayloadVerifier(new PortableMarkerBcdChecker());

        VerifiedMediaPayload v1 = verifier.VerifyPayloadDirectory(payloadDir, manifestSha);
        VerifiedMediaPayload v2 = verifier.VerifyPayloadDirectory(payloadDir, manifestSha.ToUpperInvariant());

        Assert.Equal(manifestSha, v1.Identity.PayloadManifestSha256);
        Assert.Equal(v1.Identity, v2.Identity);
        Assert.Equal(5, v1.Identity.FileCount);
    }

    [Fact]
    public void PayloadVerifier_WhenIndependentDigestMismatches_RejectsWithBackupInvalid()
    {
        (string payloadDir, _) = CreateSyntheticPayloadTree("bad_digest");
        var verifier = new PayloadVerifier(new PortableMarkerBcdChecker());

        SysBackException ex = Assert.Throws<SysBackException>(() =>
            verifier.VerifyPayloadDirectory(payloadDir, new string('f', 64)));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Theory]
    [InlineData("absolute-path")]
    [InlineData("dot-dot")]
    [InlineData("file-tampered")]
    [InlineData("extra-unlisted-file")]
    [InlineData("single-file-4gib")]
    [InlineData("bcd-drive-letter")]
    public void PayloadVerifier_RejectsInvalidPathsTamperedContentOversizedFileAndNonPortableBcd(string defect)
    {
        (string payloadDir, string manifestSha) = CreateSyntheticPayloadTree($"defect_{defect}");

        if (defect == "file-tampered")
        {
            File.AppendAllText(Path.Combine(payloadDir, @"sources\boot.wim"), "TAMPERED");
        }
        else if (defect == "extra-unlisted-file")
        {
            File.WriteAllText(Path.Combine(payloadDir, @"EFI\sneaky.efi"), "UNLISTED");
        }
        else if (defect == "bcd-drive-letter")
        {
            File.WriteAllText(Path.Combine(payloadDir, @"EFI\Microsoft\Boot\BCD"), "NONPORTABLE_DRIVE_C:");
            // Recompute manifest so hash passes and BCD portability check catches it!
            manifestSha = RewritePayloadManifest(payloadDir);
        }
        else if (defect is "absolute-path" or "dot-dot" or "single-file-4gib")
        {
            string badRel = defect switch
            {
                "absolute-path" => @"C:\Windows\System32\cmd.exe",
                "dot-dot" => @"sources\..\..\escape.bin",
                _ => "sources/boot.wim"
            };
            long badSize = defect == "single-file-4gib" ? 4L * GiB : 128;
            manifestSha = RewritePayloadManifestWithInjectedEntry(payloadDir, badRel, badSize, new string('a', 64));
        }

        var verifier = new PayloadVerifier(new PortableMarkerBcdChecker());
        Assert.Throws<SysBackException>(() => verifier.VerifyPayloadDirectory(payloadDir, manifestSha));
    }

    [Theory]
    [InlineData("unmounted-nested-backup")]
    [InlineData("orphaned-schema-version-manifest")]
    [InlineData("residual-partial")]
    [InlineData("locked-volume")]
    [InlineData("unmountable-volume")]
    [InlineData("system-disk")]
    [InlineData("hosts-payload")]
    public void UsbCandidateInspector_RejectsBackupResidualLockedUninspectableSystemAndPayloadDisks(string scenario)
    {
        string unmountedRoot = Path.Combine(_tempRoot, $"usb_vol_{scenario}");
        Directory.CreateDirectory(unmountedRoot);

        if (scenario == "unmounted-nested-backup")
        {
            string customNested = Path.Combine(unmountedRoot, @"MyPhotos\2026\DeepBackup");
            Directory.CreateDirectory(customNested);
            File.WriteAllText(Path.Combine(customNested, "HomePc.wim"), "WIM");
            File.WriteAllText(Path.Combine(customNested, "HomePc.json"), "{\"formatVersion\":1,\"backupId\":\"11111111-1111-1111-1111-111111111111\"}");
        }
        else if (scenario == "orphaned-schema-version-manifest")
        {
            string customNested = Path.Combine(unmountedRoot, @"SysBack\SysBack_20261231_001");
            Directory.CreateDirectory(customNested);
            File.WriteAllText(Path.Combine(customNested, "SysBack_20261231_001.json"), "{\"schemaVersion\":1,\"minReaderVersion\":1,\"backupId\":\"22222222-2222-2222-2222-222222222222\"}");
        }
        else if (scenario == "residual-partial")
        {
            Directory.CreateDirectory(Path.Combine(unmountedRoot, @"OtherFolder\Win11_2026.partial"));
        }

        Guid volGuid = Guid.NewGuid();
        DeviceSnapshot snap = BuildUsbSnapshot(
            usbIsSystem: scenario == "system-disk",
            usbVolLocked: scenario == "locked-volume",
            usbVolGuid: volGuid);

        var access = new FakeUsbVolumeAccess();
        if (scenario != "unmountable-volume")
        {
            access.RegisterUnmountedRoot(volGuid, unmountedRoot);
        }

        var inspector = new UsbCandidateInspector(access);
        UsbCandidateInspectionResult res = inspector.InspectCandidateDisk(
            snap,
            candidateDiskNumber: 1,
            runningProgramDiskNumbers: [0],
            temporaryWorkingDiskNumbers: [0],
            payloadSourceDiskNumbers: scenario == "hosts-payload" ? [1] : [0]);

        Assert.False(res.IsEligible);
        Assert.NotNull(res.RejectionError);
        if (scenario is "unmounted-nested-backup" or "orphaned-schema-version-manifest" or "residual-partial")
        {
            Assert.NotEmpty(res.DetectedBackups);
            Assert.Equal(SysBackErrorId.SourceConflict, res.RejectionError!.Id);
        }
    }

    [Fact]
    public async Task UsbMediaWriter_HappyPath_ExecutesStorageCopiesRefreshesReopensAndVerifiesHashesAndBcd()
    {
        (string payloadDir, string manifestSha) = CreateSyntheticPayloadTree("writer_ok");
        var bcdChecker = new PortableMarkerBcdChecker();
        var verifier = new PayloadVerifier(bcdChecker);
        VerifiedMediaPayload verified = verifier.VerifyPayloadDirectory(payloadDir, manifestSha);

        string cleanUsbVolDir = Path.Combine(_tempRoot, "clean_usb_vol");
        Directory.CreateDirectory(cleanUsbVolDir);
        File.WriteAllText(Path.Combine(cleanUsbVolDir, "readme.txt"), "harmless file");

        Guid usbVolGuid = Guid.NewGuid();
        DeviceSnapshot snap = BuildUsbSnapshot(usbIsSystem: false, usbVolLocked: false, usbVolGuid: usbVolGuid);

        var usbAccess = new FakeUsbVolumeAccess(_tempRoot);
        usbAccess.RegisterUnmountedRoot(usbVolGuid, cleanUsbVolDir);

        var inspector = new UsbCandidateInspector(usbAccess);
        UsbCandidateInspectionResult inspectRes = inspector.InspectCandidateDisk(snap, 1, [0], [0], [0]);
        Assert.True(inspectRes.IsEligible);

        OperationPlan plan = BuildSampleUsbPlan(snap, verified, inspectRes.DetectedBackups);
        var sourceId = new ConfirmedSourceIdentity.MediaPayload(verified.Identity);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(plan, snap, sourceId);

        var fakeExec = new FakeUsbStorageExecutor();
        var journal = new InMemoryOperationJournal();
        var writer = new UsbMediaWriter(fakeExec, verifier, usbAccess, bcdChecker, journal);

        UsbMediaWriteResult writeRes = await writer.WriteAndVerifyAsync(
            verified,
            manifestSha,
            plan,
            confirmation,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(writeRes.Succeeded);
        Assert.Equal(OperationPhase.FilesReadBack, writeRes.FinalPhase);
        Assert.Equal(1, fakeExec.ExecuteCallCount);
        Assert.Equal(1, usbAccess.RefreshAndReopenCount);
    }

    [Fact]
    public async Task UsbMediaWriter_WhenPayloadModifiedBeforeClear_AbortsWithZeroStorageMutations()
    {
        (string payloadDir, string manifestSha) = CreateSyntheticPayloadTree("writer_preclear_tamper");
        var bcdChecker = new PortableMarkerBcdChecker();
        var verifier = new PayloadVerifier(bcdChecker);
        VerifiedMediaPayload verified = verifier.VerifyPayloadDirectory(payloadDir, manifestSha);

        Guid usbVolGuid = Guid.NewGuid();
        DeviceSnapshot snap = BuildUsbSnapshot(false, false, usbVolGuid);
        OperationPlan plan = BuildSampleUsbPlan(snap, verified, []);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(
            plan,
            snap,
            new ConfirmedSourceIdentity.MediaPayload(verified.Identity));

        // Corrupt boot.sdi AFTER initial preview verification, BEFORE WriteAndVerifyAsync!
        File.AppendAllText(Path.Combine(payloadDir, @"Boot\boot.sdi"), "CORRUPTED_BEFORE_CLEAR");

        var fakeExec = new FakeUsbStorageExecutor();
        var usbAccess = new FakeUsbVolumeAccess(_tempRoot);
        var writer = new UsbMediaWriter(fakeExec, verifier, usbAccess, bcdChecker, new InMemoryOperationJournal());

        UsbMediaWriteException ex = await Assert.ThrowsAsync<UsbMediaWriteException>(() =>
            writer.WriteAndVerifyAsync(verified, manifestSha, plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
        Assert.Equal(0, fakeExec.ExecuteCallCount);
        Assert.Empty(ex.CompletedDestructiveSteps);
    }

    [Theory]
    [InlineData("corrupt-readback-file")]
    [InlineData("corrupt-readback-bcd")]
    [InlineData("corrupt-readback-partition")]
    public async Task UsbMediaWriter_WhenReadBackFailsAfterFormat_NeverReportsSuccess_AndListsCompletedDestructiveSteps(string fault)
    {
        (string payloadDir, string manifestSha) = CreateSyntheticPayloadTree($"writer_fault_{fault}");
        var bcdChecker = new PortableMarkerBcdChecker();
        var verifier = new PayloadVerifier(bcdChecker);
        VerifiedMediaPayload verified = verifier.VerifyPayloadDirectory(payloadDir, manifestSha);

        Guid usbVolGuid = Guid.NewGuid();
        DeviceSnapshot snap = BuildUsbSnapshot(false, false, usbVolGuid);
        OperationPlan plan = BuildSampleUsbPlan(snap, verified, []);
        Confirmation confirmation = ConfirmationManager.CreateConfirmation(
            plan,
            snap,
            new ConfirmedSourceIdentity.MediaPayload(verified.Identity));

        var fakeExec = new FakeUsbStorageExecutor();
        var usbAccess = new FakeUsbVolumeAccess(_tempRoot)
        {
            CorruptBootWimOnReopen = fault == "corrupt-readback-file",
            CorruptBcdOnReopen = fault == "corrupt-readback-bcd",
            CorruptPartitionTableOnReopen = fault == "corrupt-readback-partition"
        };
        var writer = new UsbMediaWriter(fakeExec, verifier, usbAccess, bcdChecker, new InMemoryOperationJournal());

        UsbMediaWriteException ex = await Assert.ThrowsAsync<UsbMediaWriteException>(() =>
            writer.WriteAndVerifyAsync(verified, manifestSha, plan, confirmation, cancellationToken: TestContext.Current.CancellationToken));

        Assert.NotEmpty(ex.CompletedDestructiveSteps);
        Assert.Equal(1, fakeExec.ExecuteCallCount);
        Assert.Equal(1, usbAccess.RefreshAndReopenCount);
    }

    [Theory]
    [InlineData(0u, 0u, true)]  // ADK copype default ramdisk=[locate]\sources\boot.wim
    [InlineData(5u, 1u, true)]  // Build-SysBackPeMedia ramdisk=[boot]\sources\boot.wim
    [InlineData(6u, 1u, false)] // Fixed QualifiedPartitionDevice
    [InlineData(5u, 6u, false)] // Ramdisk backed by fixed build-machine partition GUID
    public void Win32BcdPortabilityChecker_AcceptsLocateAndBootRamdisk_AndRejectsFixedBuildMachinePartition(
        uint outerDevType,
        uint parentDevType,
        bool expectPortable)
    {
        string bcdPath = Path.Combine(_tempRoot, $"bcd_{outerDevType}_{parentDevType}");
        File.WriteAllBytes(bcdPath, System.Text.Encoding.Unicode.GetBytes(@"regf..\sources\boot.wim..\boot\boot.sdi.."));

        byte[] devBlob = new byte[72];
        BitConverter.GetBytes(outerDevType).CopyTo(devBlob, 16);
        BitConverter.GetBytes(parentDevType).CopyTo(devBlob, 56);

        var fakeHive = new StubBcdHiveBackend("{7619dcc9-fafe-11d9-b411-000476eba25f}", devBlob);
        var checker = new Win32BcdPortabilityChecker(fakeHive);

        if (expectPortable)
        {
            checker.EnsurePayloadBcdPortable(bcdPath);
        }
        else
        {
            SysBackException ex = Assert.Throws<SysBackException>(() => checker.EnsurePayloadBcdPortable(bcdPath));
            Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
        }
    }

    private sealed class StubBcdHiveBackend(string loaderGuid, byte[] devBlob) : SysBack.Windows.Boot.IOfflineRegistryHiveBackend
    {
        public SysBack.Windows.Boot.IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable) =>
            new Session(loaderGuid, devBlob);

        private sealed class Session(string loaderGuid, byte[] devBlob) : SysBack.Windows.Boot.IOfflineRegistryHiveSession
        {
            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) => ["Element"];
            public string? GetStringValue(string relativeSubKeyPath, string valueName) =>
                relativeSubKeyPath.EndsWith("23000003", StringComparison.Ordinal) ? loaderGuid : null;
            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName) =>
                relativeSubKeyPath.EndsWith("11000001", StringComparison.Ordinal) || relativeSubKeyPath.EndsWith("21000001", StringComparison.Ordinal)
                    ? devBlob
                    : null;
            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data) => throw new NotSupportedException();
            public void DeleteValue(string relativeSubKeyPath, string valueName) => throw new NotSupportedException();
            public void Flush() { }
            public void Unload() { }
            public void Dispose() { }
        }
    }

    private (string Dir, string ManifestSha256) CreateSyntheticPayloadTree(string folderName)
    {
        string root = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(root, "sources"));
        Directory.CreateDirectory(Path.Combine(root, "Boot"));
        Directory.CreateDirectory(Path.Combine(root, @"EFI\Boot"));
        Directory.CreateDirectory(Path.Combine(root, @"EFI\Microsoft\Boot"));
        Directory.CreateDirectory(Path.Combine(root, "SysBack"));

        File.WriteAllText(Path.Combine(root, @"sources\boot.wim"), "SYNTHETIC_WINPE_BOOT_WIM_CONTENT");
        File.WriteAllText(Path.Combine(root, @"Boot\boot.sdi"), "SYNTHETIC_BOOT_SDI");
        File.WriteAllText(Path.Combine(root, @"EFI\Boot\bootx64.efi"), "SYNTHETIC_EFI_BOOTX64");
        File.WriteAllText(Path.Combine(root, @"EFI\Microsoft\Boot\BCD"), @"PORTABLE_BCD:ramdisk=[boot]\sources\boot.wim;\boot\boot.sdi");
        File.WriteAllText(Path.Combine(root, @"SysBack\media-marker.json"), "{\"schemaVersion\":1,\"producer\":\"SysBack\"}");

        string sha = RewritePayloadManifest(root);
        return (root, sha);
    }

    private static string RewritePayloadManifest(string root)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFileName(f), "payload.json", StringComparison.OrdinalIgnoreCase))
            .Select(f =>
            {
                string rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                byte[] bytes = File.ReadAllBytes(f);
                return new
                {
                    relativePath = rel,
                    sizeBytes = (long)bytes.Length,
                    sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                };
            })
            .OrderBy(x => x.relativePath, StringComparer.Ordinal)
            .ToArray();

        var manifest = new
        {
            schemaVersion = 1,
            mediaId = "media-test-2026",
            createdUtc = "2026-12-30T00:00:00Z",
            architecture = "amd64",
            winPeVersion = "10.0.26100.1",
            bootSignatureChain = "2011",
            totalFileCount = files.Length,
            totalPayloadBytes = files.Sum(x => x.sizeBytes),
            files
        };

        string manifestPath = Path.Combine(root, "payload.json");
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllBytes(manifestPath, jsonBytes);
        return Convert.ToHexString(SHA256.HashData(jsonBytes)).ToLowerInvariant();
    }

    private static string RewritePayloadManifestWithInjectedEntry(string root, string badRel, long badSize, string badSha)
    {
        var manifest = new
        {
            schemaVersion = 1,
            mediaId = "media-bad",
            architecture = "amd64",
            winPeVersion = "10.0.26100.1",
            bootSignatureChain = "2011",
            totalFileCount = 1,
            totalPayloadBytes = badSize,
            files = new[] { new { relativePath = badRel, sizeBytes = badSize, sha256 = badSha } }
        };
        string manifestPath = Path.Combine(root, "payload.json");
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
        File.WriteAllBytes(manifestPath, jsonBytes);
        return Convert.ToHexString(SHA256.HashData(jsonBytes)).ToLowerInvariant();
    }

    private static DeviceSnapshot BuildUsbSnapshot(bool usbIsSystem, bool usbVolLocked, Guid usbVolGuid)
    {
        return new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 0,
                    DeviceInstanceId = @"PCI\NVME\0",
                    UniqueId = "eui.SYS0000",
                    PartitionStyle = PartitionStyle.Gpt,
                    DiskGuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Nvme,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = true,
                    IsBoot = true,
                    Partitions = []
                },
                new DiskInfo
                {
                    DiskNumber = 1,
                    DeviceInstanceId = @"USBSTOR\DISK\1",
                    UniqueId = "USB_SERIAL_998877",
                    PartitionStyle = PartitionStyle.Mbr,
                    SizeBytes = 32 * GiB,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = usbIsSystem,
                    IsBoot = usbIsSystem,
                    Partitions =
                    [
                        new PartitionInfo
                        {
                            PartitionNumber = 1,
                            OffsetBytes = 1 * MiB,
                            LengthBytes = 31 * GiB,
                            IsReadOnly = false
                        }
                    ]
                }
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = usbVolGuid,
                    VolumePath = $@"\\?\Volume{{{usbVolGuid:D}}}\",
                    DriveLetter = null, // Unmounted volume to verify on-demand inspection!
                    MountPoints = [],
                    FileSystem = usbVolLocked ? null : "NTFS",
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = usbVolLocked ? BitLockerState.Locked : BitLockerState.NotEncrypted,
                    DiskExtents =
                    [
                        new VolumeDiskExtent
                        {
                            DiskNumber = 1,
                            PartitionNumber = 1,
                            OffsetBytes = 1 * MiB,
                            LengthBytes = 31 * GiB
                        }
                    ]
                }
            ]
        };
    }

    private static OperationPlan BuildSampleUsbPlan(
        DeviceSnapshot snap,
        VerifiedMediaPayload verified,
        IReadOnlyList<DetectedBackupLocation> detectedBackups)
    {
        PlanningEvaluationResult<OperationPlan> res = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
        {
            Snapshot = snap,
            CandidateUsbDiskNumber = 1,
            RunningProgramDiskNumbers = [0],
            TemporaryWorkingDiskNumbers = [0],
            PayloadSourceDiskNumbers = [0],
            AllDetectedBackups = detectedBackups,
            LayoutRequest = new UsbMediaLayoutRequest
            {
                DiskSizeBytes = 32 * GiB,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 512,
                Fat32ClusterSizeBytes = 4096,
                PayloadFileSizes = verified.Files.Select(f => f.SizeBytes).ToArray(),
                DataPartitionFileSystem = UsbDataFileSystem.Ntfs
            }
        });
        Assert.True(res.IsSuccess, res.Error?.Detail);
        return res.Value!;
    }

    private sealed class PortableMarkerBcdChecker : IBcdPortabilityChecker
    {
        public void EnsurePayloadBcdPortable(string bcdStoreFilePath)
        {
            string text = File.ReadAllText(bcdStoreFilePath);
            if (text.Contains("DRIVE_C:", StringComparison.OrdinalIgnoreCase) ||
                !text.Contains(@"\sources\boot.wim", StringComparison.OrdinalIgnoreCase) ||
                !text.Contains(@"\boot\boot.sdi", StringComparison.OrdinalIgnoreCase))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = "BCD store has non-portable drive letter dependency."
                });
            }
        }
    }

    private sealed class FakeUsbStorageExecutor : IStorageExecutor
    {
        public int ExecuteCallCount { get; private set; }

        public Task ExecuteAsync(
            OperationPlan plan,
            Confirmation confirmation,
            IProgress<StorageExecutionProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ExecuteCallCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUsbVolumeAccess : IUsbVolumeAccessBackend
    {
        private readonly Dictionary<Guid, string> _unmountedRoots = [];
        private readonly string _usbBootTargetDir;

        public FakeUsbVolumeAccess(string? tempRoot = null)
        {
            _usbBootTargetDir = Path.Combine(tempRoot ?? Path.GetTempPath(), $"sim_usb_boot_{Guid.NewGuid():N}");
        }

        public bool CorruptBootWimOnReopen { get; init; }
        public bool CorruptBcdOnReopen { get; init; }
        public bool CorruptPartitionTableOnReopen { get; init; }
        public int RefreshAndReopenCount { get; private set; }

        public void RegisterUnmountedRoot(Guid volGuid, string path) => _unmountedRoots[volGuid] = path;

        public IDisposableMountLease? TryMountVolumeForInspection(VolumeInfo volume)
        {
            if (volume.VolumeGuid is Guid g && _unmountedRoots.TryGetValue(g, out string? path))
            {
                return new Lease(path);
            }

            return null;
        }

        public Task CopyPayloadToBootVolumeAsync(
            int usbDiskNumber,
            ByteRange bootPartitionRange,
            VerifiedMediaPayload payload,
            IProgress<double>? copyProgress = null,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(_usbBootTargetDir);
            foreach (VerifiedPayloadFileEntry f in payload.Files)
            {
                string src = Path.Combine(payload.PayloadRootDirectory, f.RelativePathForwardSlash.Replace('/', Path.DirectorySeparatorChar));
                string dst = Path.Combine(_usbBootTargetDir, f.RelativePathForwardSlash.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
            }

            File.Copy(Path.Combine(payload.PayloadRootDirectory, "payload.json"), Path.Combine(_usbBootTargetDir, "payload.json"), overwrite: true);
            copyProgress?.Report(1.0);
            return Task.CompletedTask;
        }

        public (Win32DiskLayoutObservation DiskLayout, IDisposableMountLease ReopenedBootVolume) RefreshAndReopenBootVolume(
            int usbDiskNumber,
            ByteRange expectedBootRange)
        {
            RefreshAndReopenCount++;
            if (CorruptBootWimOnReopen)
            {
                File.AppendAllText(Path.Combine(_usbBootTargetDir, @"sources\boot.wim"), "BAD_FLASH_CELL");
            }

            if (CorruptBcdOnReopen)
            {
                File.WriteAllText(Path.Combine(_usbBootTargetDir, @"EFI\Microsoft\Boot\BCD"), "DRIVE_C:");
            }

            long actualLen = CorruptPartitionTableOnReopen ? expectedBootRange.LengthBytes - 4096 : expectedBootRange.LengthBytes;
            var layout = new Win32DiskLayoutObservation(
                PartitionStyle.Mbr,
                null,
                0x11223344u,
                [
                    new Win32PartitionObservation(1, expectedBootRange.StartByte, actualLen, null, null, 0UL, 0x0C, !CorruptPartitionTableOnReopen)
                ]);

            return (layout, new Lease(_usbBootTargetDir));
        }

        private sealed class Lease(string root) : IDisposableMountLease
        {
            public string RootDirectoryPath => root;
            public void Dispose() { }
        }
    }
}
