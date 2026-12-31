using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Boot;
using SysBack.Windows.Devices;
using SysBack.Windows.Diagnostics;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;
using SysBack.Windows.OfflineBackup;
using SysBack.Windows.Restore;
using Xunit;

namespace SysBack.Windows.Tests.Imaging;

public sealed class SbkPartitionBlockEngineTests : IDisposable
{
    private const int SectorSize = 512;
    private const int ClusterSize = 4096;
    private readonly string _sandboxRoot;

    public SbkPartitionBlockEngineTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), "SysBackSbkTests_" + Guid.NewGuid().ToString("N")[..10]);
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
                // Ignore temp cleanup
            }
        }
    }

    [Fact]
    public void NtfsVolumeBitmapPlanner_PinsBootAndMft_ExcludesPageableIntoZeroRanges_BridgesMicroGapsWithoutCrossingZeroRange_AndIncludesTrailingBackupVbrSectors()
    {
        // 1024 clusters * 4096 B = 4,194,304 B, plus 3 trailing 512 B sectors (1536 B) including the NTFS Backup VBR at final sector
        const long totalClusters = 1024;
        const long partitionBytes = (totalClusters * ClusterSize) + (3 * SectorSize);

        var geom = new NtfsVolumeGeometry
        {
            VolumeSerialNumber = 0x1122334455667788L,
            NumberSectors = (totalClusters * ClusterSize) / SectorSize,
            TotalClusters = totalClusters,
            FreeClusters = 800,
            BytesPerSector = SectorSize,
            BytesPerCluster = ClusterSize,
            MftStartLcn = 32,
            Mft2StartLcn = 512
        };

        byte[] bitmap = new byte[(int)((totalClusters + 7) / 8)];

        // Deliberately leave LCN 0..1 ($Boot) and MftStartLcn (32) cleared in raw bitmap to verify mandatory pinning!
        // Also allocate clusters 10..14 and 20..24 (gap of 5 clusters = 20 KiB <= 64 KiB -> MUST be bridged!)
        for (int c = 10; c < 15; c++)
        {
            SetClusterBit(bitmap, c);
        }

        for (int c = 20; c < 25; c++)
        {
            SetClusterBit(bitmap, c);
        }

        // Allocate clusters 100..120, with pagefile.sys occupying 105..110 (5 clusters = 20 KiB <= 64 KiB):
        // Even though 20 KiB <= 64 KiB, bridging MUST NOT cross a ZeroFillRange!
        for (int c = 100; c < 120; c++)
        {
            SetClusterBit(bitmap, c);
        }

        // Pass an adversarial pageable interval covering LCN 0..2 and MFT start cluster 32 to verify pinned clusters are NEVER zeroed!
        IReadOnlyList<NtfsClusterInterval> pageable =
        [
            new NtfsClusterInterval(0, 3),
            new NtfsClusterInterval(32, 1),
            new NtfsClusterInterval(105, 5)
        ];

        NtfsBitmapCapturePlan plan = NtfsVolumeBitmapPlanner.BuildCapturePlan(
            geom,
            partitionBytes,
            bitmap,
            pageable,
            maxChunkSizeBytes: 128 * 1024,
            maxBridgeGapBytes: 64 * 1024);

        // Only clusters 105..109 (5 clusters = 20,480 B) should become a ZeroFillRange
        PlannedZeroFillRange singleZero = Assert.Single(plan.ZeroRanges);
        Assert.Equal(105L * ClusterSize, singleZero.PartitionByteOffset);
        Assert.Equal(5L * ClusterSize, singleZero.ByteLength);
        Assert.Equal(5L * ClusterSize, plan.TotalZeroedExcludeBytes);

        // 1. $Boot (clusters 0..1 = 8192 B), clusters 10..24, and $MFT (cluster 32) all have gaps <= 64 KiB and NO zero range between them ->
        // bridged into one contiguous 33-cluster run [0..33), then sliced at maxChunkSizeBytes (32 clusters = 128 KiB) + 1 cluster (4 KiB)!
        Assert.Equal(0L, plan.DataChunks[0].PartitionByteOffset);
        Assert.Equal(32 * ClusterSize, plan.DataChunks[0].ByteLength);
        Assert.Equal(32L * ClusterSize, plan.DataChunks[1].PartitionByteOffset);
        Assert.Equal(1 * ClusterSize, plan.DataChunks[1].ByteLength);

        // 2. Zero range [105..110) must NOT be overlapped by any data chunk!
        foreach (PlannedDataReadChunk chunk in plan.DataChunks)
        {
            long cStart = chunk.PartitionByteOffset;
            long cEnd = cStart + chunk.ByteLength;
            long zStart = singleZero.PartitionByteOffset;
            long zEnd = zStart + singleZero.ByteLength;
            Assert.False(cStart < zEnd && zStart < cEnd, $"Data chunk [{cStart}..{cEnd}) overlapped ZeroFillRange [{zStart}..{zEnd})!");
        }

        // 3. Final chunk must capture the trailing 3 non-cluster sectors [totalClusters * 4096 .. partitionBytes)
        PlannedDataReadChunk tailChunk = plan.DataChunks[^1];
        Assert.Equal(totalClusters * ClusterSize, tailChunk.PartitionByteOffset);
        Assert.Equal(3 * SectorSize, tailChunk.ByteLength);
    }

    [Fact]
    public async Task CaptureVerifyAndSameSizeRestore_RoundTripsAllocatedClusters_ZeroesPagefileAndHiberfil_PatchesHiddenSectors_WritesTrailingBackupVbr_AndHandlesHighEntropyRawChunks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SyntheticNtfsFixture fx = CreateSyntheticNtfsFixture();
        var backend = new SimulatedNtfsBlockDeviceBackend(fx);
        var engine = new SbkPartitionBlockEngine(backend);

        string auxWinReSrc = Path.Combine(_sandboxRoot, "aux-winre-src");
        Directory.CreateDirectory(Path.Combine(auxWinReSrc, @"Recovery\WindowsRE"));
        File.WriteAllText(Path.Combine(auxWinReSrc, @"Recovery\WindowsRE\winre.wim"), "SYNTHETIC_WINRE_WIM_PAYLOAD_12345");
        File.WriteAllText(Path.Combine(auxWinReSrc, @"Recovery\WindowsRE\boot.sdi"), "SYNTHETIC_BOOT_SDI_67890");
        // System Volume Information must be safely skipped without opening children
        Directory.CreateDirectory(Path.Combine(auxWinReSrc, "System Volume Information"));
        File.WriteAllText(Path.Combine(auxWinReSrc, @"System Volume Information\WPSettings.dat"), "DO_NOT_CAPTURE");

        Guid backupId = Guid.NewGuid();
        Guid winPartGuid = Guid.NewGuid();
        Guid winRePartGuid = Guid.NewGuid();
        string sbkPath = Path.Combine(_sandboxRoot, "system_block.sbk");

        BlockCaptureResult cap = await engine.CaptureAsync(new BlockCaptureRequest
        {
            SourceVolumeDevicePath = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\",
            SourceMountedRootPath = @"C:\",
            SbkPath = sbkPath,
            BackupId = backupId,
            SourceWindowsPartitionGuid = winPartGuid,
            SourcePartitionLengthBytes = fx.PartitionBytes.LongLength,
            LogicalSectorSize = SectorSize,
            Compression = BlockCompressionKind.Zstd,
            ChunkSizeBytes = 1024 * 1024, // 1 MiB chunks so our 16 MiB synthetic partition exercises multi-batch parallel Zstd + Raw
            AuxiliarySections =
            [
                new BlockAuxiliarySectionRequest
                {
                    Role = ImageRole.WinRe,
                    SourceRootPath = auxWinReSrc,
                    SourcePartitionGuid = winRePartGuid,
                    SourceUsedBytes = 4096
                }
            ]
        }, cancellationToken: ct);

        // Verify capture sequencing: QuerySafePageableFileExtents happened BEFORE TryAcquireAdvisoryVolumeLock!
        int pageableQueryIdx = backend.OperationTimeline.IndexOf("query-pageable:pagefile.sys");
        int advisoryLockIdx = backend.OperationTimeline.IndexOf("advisory-lock");
        Assert.True(pageableQueryIdx >= 0 && advisoryLockIdx > pageableQueryIdx);

        // Verify forward-only single-pass SHA-256 matches actual file on disk byte-for-byte
        byte[] onDiskSbk = await File.ReadAllBytesAsync(sbkPath, ct);
        string actualSha = Convert.ToHexString(SHA256.HashData(onDiskSbk)).ToLowerInvariant();
        Assert.Equal(onDiskSbk.LongLength, cap.FileSizeBytes);
        Assert.Equal(actualSha, cap.Sha256Hex);
        Assert.Equal(fx.ExpectedZeroedBytes, cap.ZeroedExcludeBytes);
        Assert.Equal(2, cap.Sections.Count);

        await engine.VerifyPostWriteFastAsync(sbkPath, backupId, cap.FileSizeBytes, ct);
        BlockArchiveInfo info = await engine.ReadInfoAsync(sbkPath, ct);
        Assert.Equal(backupId, info.BackupId);
        Assert.Equal(cap.ChunkCount, info.ChunkCount);
        Assert.Equal(2, info.Sections.Count);

        // Same-size Mode A restore onto a dirty target partition (pre-filled with 0xAA) at GPT offset 272 MiB (HiddenSectors = 557,056)
        const long targetOffsetBytes = 272L * 1024 * 1024;
        const uint expectedHiddenSectors = (uint)(targetOffsetBytes / SectorSize);
        backend.InitializeTargetPartition(fx.PartitionBytes.Length, fillByte: 0xAA);
        string mountedWinTarget = Path.Combine(_sandboxRoot, "mounted-modeA-win");
        Directory.CreateDirectory(mountedWinTarget);

        await engine.ApplyWindowsPartitionAsync(new BlockApplyRequest
        {
            SbkPath = sbkPath,
            TargetVolumeDevicePath = @"\\.\W:",
            TargetMountedRootPath = mountedWinTarget,
            TargetPartitionOffsetBytes = targetOffsetBytes,
            TargetPartitionLengthBytes = fx.PartitionBytes.LongLength,
            TargetLogicalSectorSize = SectorSize
        }, cancellationToken: ct);

        Assert.Equal(1, backend.RemountCallCount);
        Assert.Equal(0, backend.ExtendCallCount);

        byte[] restored = backend.TargetPartitionBytes!;

        // 1. Primary VBR (offset 0) AND Trailing Backup VBR (final 512 B sector) have patched HiddenSectors (0x1C)
        Assert.Equal(expectedHiddenSectors, BinaryPrimitives.ReadUInt32LittleEndian(restored.AsSpan(0x1C, 4)));
        int finalSectorOff = restored.Length - SectorSize;
        Assert.Equal("NTFS    ", Encoding.ASCII.GetString(restored, finalSectorOff + 3, 8));
        Assert.Equal(expectedHiddenSectors, BinaryPrimitives.ReadUInt32LittleEndian(restored.AsSpan(finalSectorOff + 0x1C, 4)));

        // 2. Every allocated non-pageable cluster (including the incompressible random 1 MiB run!) matches source byte-for-byte
        foreach (int c in fx.AllocatedNonPageableClusters)
        {
            int off = c * ClusterSize;
            if (c == 0)
            {
                // Cluster 0 matches source except patched 4-byte HiddenSectors at 0x1C..0x1F
                Assert.True(fx.PartitionBytes.AsSpan(0, 0x1C).SequenceEqual(restored.AsSpan(0, 0x1C)));
                Assert.True(fx.PartitionBytes.AsSpan(0x20, ClusterSize - 0x20).SequenceEqual(restored.AsSpan(0x20, ClusterSize - 0x20)));
            }
            else
            {
                Assert.True(
                    fx.PartitionBytes.AsSpan(off, ClusterSize).SequenceEqual(restored.AsSpan(off, ClusterSize)),
                    $"Allocated cluster {c} mismatch after Zstd/Raw block restore!");
            }
        }

        // 3. Excluded pagefile.sys & hiberfil.sys head and tail clusters were explicitly zeroed (0x00, NOT source 0xCC and NOT target 0xAA!)
        foreach (NtfsClusterInterval interval in fx.PageableClusters)
        {
            int headOff = (int)(interval.StartCluster * ClusterSize);
            int tailOff = (int)((interval.EndClusterExclusive - 1) * ClusterSize);
            Assert.All(restored.AsSpan(headOff, ClusterSize).ToArray(), b => Assert.Equal(0, b));
            Assert.All(restored.AsSpan(tailOff, ClusterSize).ToArray(), b => Assert.Equal(0, b));
        }

        // 4. Far unallocated clusters (> 64 KiB away from allocated runs) were never copied from source (remain target fill 0xAA, not source 0xDD)
        int farFreeOffset = 3900 * ClusterSize;
        Assert.Equal(0xAA, restored[farFreeOffset]);
    }

    [Fact]
    public async Task LargerTargetPartitionRestore_CallsExtendVolumeInLogicalSectors_AndExtractsAuxiliaryWinReSection()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SyntheticNtfsFixture fx = CreateSyntheticNtfsFixture();
        var backend = new SimulatedNtfsBlockDeviceBackend(fx);
        var engine = new SbkPartitionBlockEngine(backend);

        string auxWinReSrc = Path.Combine(_sandboxRoot, "aux-winre-modeB");
        Directory.CreateDirectory(Path.Combine(auxWinReSrc, @"Recovery\WindowsRE"));
        byte[] winRePayload = Encoding.UTF8.GetBytes("WINRE_PAYLOAD_" + new string('R', 8192));
        await File.WriteAllBytesAsync(Path.Combine(auxWinReSrc, @"Recovery\WindowsRE\winre.wim"), winRePayload, ct);
        Directory.CreateDirectory(Path.Combine(auxWinReSrc, "System Volume Information"));
        await File.WriteAllTextAsync(Path.Combine(auxWinReSrc, @"System Volume Information\skip.txt"), "SKIP", ct);

        string sbkPath = Path.Combine(_sandboxRoot, "modeB_larger.sbk");
        await engine.CaptureAsync(new BlockCaptureRequest
        {
            SourceVolumeDevicePath = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7",
            SourceMountedRootPath = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7",
            SbkPath = sbkPath,
            BackupId = Guid.NewGuid(),
            SourceWindowsPartitionGuid = Guid.NewGuid(),
            SourcePartitionLengthBytes = fx.PartitionBytes.LongLength,
            LogicalSectorSize = SectorSize,
            Compression = BlockCompressionKind.Zstd,
            ChunkSizeBytes = 1024 * 1024,
            AuxiliarySections =
            [
                new BlockAuxiliarySectionRequest
                {
                    Role = ImageRole.WinRe,
                    SourceRootPath = auxWinReSrc,
                    SourcePartitionGuid = Guid.NewGuid(),
                    SourceUsedBytes = winRePayload.LongLength
                }
            ]
        }, cancellationToken: ct);

        // VSS shadow copy path must NOT attempt advisory volume lock
        Assert.DoesNotContain("advisory-lock", backend.OperationTimeline);

        // Restore onto a LARGER 32 MiB target partition (source was ~16 MiB)
        const int largerTargetBytes = 32 * 1024 * 1024;
        backend.InitializeTargetPartition(largerTargetBytes, fillByte: 0x00);
        string mountedWinTarget = Path.Combine(_sandboxRoot, "mounted-modeB-win");
        Directory.CreateDirectory(mountedWinTarget);

        await engine.ApplyWindowsPartitionAsync(new BlockApplyRequest
        {
            SbkPath = sbkPath,
            TargetVolumeDevicePath = @"\\.\W:",
            TargetMountedRootPath = mountedWinTarget,
            TargetPartitionOffsetBytes = 272L * 1024 * 1024,
            TargetPartitionLengthBytes = largerTargetBytes,
            TargetLogicalSectorSize = SectorSize
        }, cancellationToken: ct);

        Assert.Equal(1, backend.RemountCallCount);
        Assert.Equal(1, backend.ExtendCallCount);
        // Critical Pitfall #4 check: FSCTL_EXTEND_VOLUME receives LOGICAL SECTORS (32 MiB / 512 = 65,536), NOT bytes!
        Assert.Equal(largerTargetBytes / SectorSize, backend.LastExtendedTotalSectors);

        // Extract embedded Separate WinRE auxiliary section into new Mode B WinRE root
        string extractedWinReDir = Path.Combine(_sandboxRoot, "extracted-winre");
        await engine.ExtractAuxiliarySectionAsync(new BlockAuxiliaryExtractRequest
        {
            SbkPath = sbkPath,
            Role = ImageRole.WinRe,
            TargetRootPath = extractedWinReDir
        }, ct);

        string extractedWim = Path.Combine(extractedWinReDir, @"Recovery\WindowsRE\winre.wim");
        Assert.True(File.Exists(extractedWim));
        Assert.Equal(winRePayload, await File.ReadAllBytesAsync(extractedWim, ct));
        Assert.False(Directory.Exists(Path.Combine(extractedWinReDir, "System Volume Information")));
    }

    [Fact]
    public async Task EdgeCaseGuards_RejectBitLockerFveHeader_RejectDirtyOfflineVolume_AbortOnBadSector_DetectSingleBitChunkCorruption_AndEnforceTargetGeometry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. BitLocker "-FVE-FS-" ciphertext VBR at Sector 0 -> rejected with VolumeInUse
        SyntheticNtfsFixture fveFx = CreateSyntheticNtfsFixture();
        "-FVE-FS-"u8.CopyTo(fveFx.PartitionBytes.AsSpan(3, 8));
        var fveEngine = new SbkPartitionBlockEngine(new SimulatedNtfsBlockDeviceBackend(fveFx));
        SysBackException fveEx = await Assert.ThrowsAsync<SysBackException>(() =>
            fveEngine.CaptureAsync(new BlockCaptureRequest
            {
                SourceVolumeDevicePath = @"\\.\C:",
                SourceMountedRootPath = @"C:\",
                SbkPath = Path.Combine(_sandboxRoot, "fve_reject.sbk"),
                BackupId = Guid.NewGuid(),
                SourceWindowsPartitionGuid = Guid.NewGuid(),
                SourcePartitionLengthBytes = fveFx.PartitionBytes.LongLength,
                LogicalSectorSize = SectorSize
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.VolumeInUse, fveEx.Error.Id);

        // 2. Dirty offline NTFS volume -> rejected with VolumeInUse
        SyntheticNtfsFixture dirtyFx = CreateSyntheticNtfsFixture();
        var dirtyBackend = new SimulatedNtfsBlockDeviceBackend(dirtyFx) { SimulatedIsDirty = true };
        var dirtyEngine = new SbkPartitionBlockEngine(dirtyBackend);
        SysBackException dirtyEx = await Assert.ThrowsAsync<SysBackException>(() =>
            dirtyEngine.CaptureAsync(new BlockCaptureRequest
            {
                SourceVolumeDevicePath = @"\\.\F:",
                SourceMountedRootPath = @"F:\",
                SbkPath = Path.Combine(_sandboxRoot, "dirty_reject.sbk"),
                BackupId = Guid.NewGuid(),
                SourceWindowsPartitionGuid = Guid.NewGuid(),
                SourcePartitionLengthBytes = dirtyFx.PartitionBytes.LongLength,
                LogicalSectorSize = SectorSize
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.VolumeInUse, dirtyEx.Error.Id);

        // 3. Hardware bad sector (ERROR_CRC = 23) at allocated cluster 210 -> aborts immediately without silent zeroing
        SyntheticNtfsFixture crcFx = CreateSyntheticNtfsFixture();
        var crcBackend = new SimulatedNtfsBlockDeviceBackend(crcFx)
        {
            SimulatedBadClusterOffsetBytes = 210L * ClusterSize
        };
        var crcEngine = new SbkPartitionBlockEngine(crcBackend);
        SysBackException crcEx = await Assert.ThrowsAsync<SysBackException>(() =>
            crcEngine.CaptureAsync(new BlockCaptureRequest
            {
                SourceVolumeDevicePath = @"\\.\F:",
                SourceMountedRootPath = @"F:\",
                SbkPath = Path.Combine(_sandboxRoot, "crc_abort.sbk"),
                BackupId = Guid.NewGuid(),
                SourceWindowsPartitionGuid = Guid.NewGuid(),
                SourcePartitionLengthBytes = crcFx.PartitionBytes.LongLength,
                LogicalSectorSize = SectorSize
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.WimFailed, crcEx.Error.Id);
        Assert.Equal(23, crcEx.Error.NativeErrorCode);

        // 4. Valid capture -> test smaller target, 4Kn sector mismatch, and 1-bit payload corruption detection
        SyntheticNtfsFixture okFx = CreateSyntheticNtfsFixture();
        var okBackend = new SimulatedNtfsBlockDeviceBackend(okFx);
        var okEngine = new SbkPartitionBlockEngine(okBackend);
        string validSbk = Path.Combine(_sandboxRoot, "valid_for_guards.sbk");

        await okEngine.CaptureAsync(new BlockCaptureRequest
        {
            SourceVolumeDevicePath = @"\\.\F:",
            SourceMountedRootPath = @"F:\",
            SbkPath = validSbk,
            BackupId = Guid.NewGuid(),
            SourceWindowsPartitionGuid = Guid.NewGuid(),
            SourcePartitionLengthBytes = okFx.PartitionBytes.LongLength,
            LogicalSectorSize = SectorSize,
            ChunkSizeBytes = 512 * 1024
        }, cancellationToken: ct);

        string targetMount = Path.Combine(_sandboxRoot, "guard-mount");
        Directory.CreateDirectory(targetMount);

        // 4a. Smaller target partition -> InsufficientSpace
        SysBackException smallEx = await Assert.ThrowsAsync<SysBackException>(() =>
            okEngine.ApplyWindowsPartitionAsync(new BlockApplyRequest
            {
                SbkPath = validSbk,
                TargetVolumeDevicePath = @"\\.\W:",
                TargetMountedRootPath = targetMount,
                TargetPartitionOffsetBytes = 1048576,
                TargetPartitionLengthBytes = okFx.PartitionBytes.LongLength - 4096,
                TargetLogicalSectorSize = SectorSize
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.InsufficientSpace, smallEx.Error.Id);

        // 4b. Mismatched 4Kn logical sector size -> VersionUnsupported
        SysBackException sectorEx = await Assert.ThrowsAsync<SysBackException>(() =>
            okEngine.ApplyWindowsPartitionAsync(new BlockApplyRequest
            {
                SbkPath = validSbk,
                TargetVolumeDevicePath = @"\\.\W:",
                TargetMountedRootPath = targetMount,
                TargetPartitionOffsetBytes = 1048576,
                TargetPartitionLengthBytes = okFx.PartitionBytes.LongLength,
                TargetLogicalSectorSize = 4096
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.VersionUnsupported, sectorEx.Error.Id);

        // 4c. Flip 1 bit inside the middle of the compressed chunk stream -> detected by per-chunk SHA-256!
        string corruptedSbk = Path.Combine(_sandboxRoot, "corrupted_bitflip.sbk");
        byte[] corruptedBytes = await File.ReadAllBytesAsync(validSbk, ct);
        corruptedBytes[128 + 64] ^= 0x01; // Flip 1 bit inside Chunk 0 payload right after 128-byte header
        await File.WriteAllBytesAsync(corruptedSbk, corruptedBytes, ct);

        okBackend.InitializeTargetPartition(okFx.PartitionBytes.Length, fillByte: 0x00);
        SysBackException corruptEx = await Assert.ThrowsAsync<SysBackException>(() =>
            okEngine.ApplyWindowsPartitionAsync(new BlockApplyRequest
            {
                SbkPath = corruptedSbk,
                TargetVolumeDevicePath = @"\\.\W:",
                TargetMountedRootPath = targetMount,
                TargetPartitionOffsetBytes = 1048576,
                TargetPartitionLengthBytes = okFx.PartitionBytes.LongLength,
                TargetLogicalSectorSize = SectorSize
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, corruptEx.Error.Id);
    }

    [Fact]
    public async Task EndToEnd_OfflineBackupCoordinator_BackupRepository_And_RestoreCoordinator_ModeB_BlockEngineRoundTrip()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const long MiB = 1024L * 1024L;
        const long GiB = 1024L * MiB;

        SyntheticNtfsFixture fx = CreateSyntheticNtfsFixture();
        var simBlockBackend = new SimulatedNtfsBlockDeviceBackend(fx);
        var blockEngine = new SbkPartitionBlockEngine(simBlockBackend);
        var unusedWimEngine = new StubNoOpWimEngine();
        var resolver = new WindowsFileIdentityResolver();
        var repository = new BackupRepository(unusedWimEngine, resolver, blockEngine);
        var sharedPipeline = new BackupSharedPipeline(resolver, repository);

        string offlineWinMount = Path.Combine(_sandboxRoot, "offline-src-win");
        Directory.CreateDirectory(Path.Combine(offlineWinMount, @"Windows\System32\config"));
        await File.WriteAllTextAsync(Path.Combine(offlineWinMount, @"Windows\System32\winload.efi"), "OFFLINE_WINLOAD", ct);
        await File.WriteAllTextAsync(Path.Combine(offlineWinMount, @"Windows\System32\config\SYSTEM"), "OFFLINE_SYSTEM", ct);
        await File.WriteAllTextAsync(Path.Combine(offlineWinMount, @"Windows\System32\config\SOFTWARE"), "OFFLINE_SOFTWARE", ct);

        string offlineWinReMount = Path.Combine(_sandboxRoot, "offline-src-winre");
        Directory.CreateDirectory(Path.Combine(offlineWinReMount, @"Recovery\WindowsRE"));
        byte[] expectedWinReWimBytes = Encoding.UTF8.GetBytes("SEPARATE_WINRE_WIM_FROM_SBK_CONTAINER");
        await File.WriteAllBytesAsync(Path.Combine(offlineWinReMount, @"Recovery\WindowsRE\winre.wim"), expectedWinReWimBytes, ct);

        string catalogRoot = Path.Combine(_sandboxRoot, "BackupCatalog");
        Directory.CreateDirectory(catalogRoot);

        using LockedFileIdentity hostHandle = resolver.OpenReadAndResolve(_sandboxRoot, disallowReparsePoint: false);
        VolumeDiskExtent hostExt = hostHandle.Identity.DiskExtents.FirstOrDefault()
            ?? new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1 * MiB, LengthBytes = 200 * GiB };
        int targetDiskNum = hostExt.DiskNumber == 0 ? 0 : hostExt.DiskNumber;
        int sourceDiskNum = targetDiskNum == 0 ? 5 : 0;

        Guid srcDiskGuid = Guid.Parse("55000000-0000-4000-8000-000000000000");
        Guid srcEspGuid = Guid.Parse("55000000-0000-4000-8000-000000000001");
        Guid srcWinGuid = Guid.Parse("55000000-0000-4000-8000-000000000003");
        Guid srcWinReGuid = Guid.Parse("55000000-0000-4000-8000-000000000004");
        Guid optBootGuid = Guid.Parse("77000000-0000-4000-8000-0000000000ee");

        var backupSnap = new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = sourceDiskNum,
                    UniqueId = "SIM-SRC-NVME-001",
                    DiskGuid = srcDiskGuid,
                    Model = "Simulated Source NVMe",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = 128 * GiB,
                    LogicalSectorSize = SectorSize,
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
                        new PartitionInfo { PartitionNumber = 1, TypeGuid = LayoutConstants.GptEspTypeGuid, UniqueGuid = srcEspGuid, OffsetBytes = 1 * MiB, LengthBytes = 260 * MiB, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 2, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = srcWinGuid, OffsetBytes = 277 * MiB, LengthBytes = fx.PartitionBytes.LongLength, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 3, TypeGuid = LayoutConstants.GptWinReTypeGuid, UniqueGuid = srcWinReGuid, OffsetBytes = 512 * MiB, LengthBytes = 1 * GiB, GptAttributes = LayoutConstants.WinReGptAttributes, IsReadOnly = false }
                    ]
                },
                new DiskInfo
                {
                    DiskNumber = targetDiskNum,
                    UniqueId = "SIM-TGT-HOST-DISK",
                    DiskGuid = Guid.Parse("66000000-0000-4000-8000-000000000000"),
                    Model = "Backup Target Disk",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = hostExt.OffsetBytes + hostExt.LengthBytes + (16 * MiB),
                    LogicalSectorSize = SectorSize,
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
                        new PartitionInfo
                        {
                            PartitionNumber = hostExt.PartitionNumber ?? 1,
                            TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                            UniqueGuid = Guid.Parse("66000000-0000-4000-8000-000000000001"),
                            OffsetBytes = hostExt.OffsetBytes,
                            LengthBytes = hostExt.LengthBytes,
                            IsReadOnly = false
                        }
                    ]
                }
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = optBootGuid,
                    VolumePath = $@"\\?\Volume{{{optBootGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "UDF",
                    IsReadOnly = true,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = []
                },
                new VolumeInfo
                {
                    VolumeGuid = Guid.Parse("77000000-0000-4000-8000-000000000001"),
                    VolumePath = @"\\?\Volume{77000000-0000-4000-8000-000000000001}\",
                    MountPoints = [],
                    FileSystem = "FAT32",
                    SizeBytes = 260 * MiB,
                    FreeBytes = 220 * MiB,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = sourceDiskNum, PartitionNumber = 1, OffsetBytes = 1 * MiB, LengthBytes = 260 * MiB }]
                },
                new VolumeInfo
                {
                    VolumeGuid = Guid.Parse("77000000-0000-4000-8000-000000000003"),
                    VolumePath = @"\\?\Volume{77000000-0000-4000-8000-000000000003}\",
                    DriveLetter = 'F',
                    MountPoints = [@"F:\"],
                    Label = "Windows",
                    FileSystem = "NTFS",
                    SizeBytes = fx.PartitionBytes.LongLength,
                    FreeBytes = fx.PartitionBytes.LongLength / 2,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = sourceDiskNum, PartitionNumber = 2, OffsetBytes = 277 * MiB, LengthBytes = fx.PartitionBytes.LongLength }]
                },
                new VolumeInfo
                {
                    VolumeGuid = Guid.Parse("77000000-0000-4000-8000-000000000004"),
                    VolumePath = @"\\?\Volume{77000000-0000-4000-8000-000000000004}\",
                    MountPoints = [],
                    Label = "Recovery",
                    FileSystem = "NTFS",
                    SizeBytes = 1 * GiB,
                    FreeBytes = 400 * MiB,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = sourceDiskNum, PartitionNumber = 3, OffsetBytes = 512 * MiB, LengthBytes = 1 * GiB }]
                },
                new VolumeInfo
                {
                    VolumeGuid = hostHandle.Identity.VolumeGuid ?? Guid.Parse("77000000-0000-4000-8000-000000000099"),
                    DriveLetter = char.ToUpperInvariant(Path.GetPathRoot(catalogRoot)![0]),
                    MountPoints = [Path.GetPathRoot(catalogRoot)!],
                    Label = "BackupCatalogVol",
                    FileSystem = "NTFS",
                    SizeBytes = hostExt.LengthBytes,
                    FreeBytes = Math.Max(64 * GiB, hostExt.LengthBytes / 2),
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [hostExt with { DiskNumber = targetDiskNum }]
                }
            ]
        };

        var offlineCoordinator = new OfflineBackupCoordinator(
            new FixedSnapshotEnumerator(backupSnap),
            unusedWimEngine,
            sharedPipeline,
            new FileSystemEfsScanner(),
            new StubOfflineInspector(expectedWinReWimBytes.LongLength),
            new StubHealthyLockProvider(),
            singleInstanceGuard: new MutexSingleInstanceGuard($"Local\\SysBack_SbkRoundTrip_{Guid.NewGuid():N}"),
            volumeMountResolver: vol => vol.Label == "Recovery" ? offlineWinReMount : offlineWinMount,
            blockEngine: blockEngine);

        // 1. Offline Block Backup creates <stem>.sbk + <stem>.json without touching WIM engine!
        OnlineBackupResult backupRes = await offlineCoordinator.ExecuteOfflineBackupAsync(
            new OfflineBackupRequest
            {
                SourceDiskNumber = sourceDiskNum,
                SourceWindowsPartitionGuid = srcWinGuid,
                TargetRootDirectory = catalogRoot,
                BootSource = BootSourceResolution.UniqueOpticalDrive(optBootGuid),
                IncludeEspImage = false,
                IncludeSeparateWinReImage = true,
                Engine = BackupEngineKind.Block
            },
            new InMemoryOperationJournal(),
            cancellationToken: ct);

        Assert.EndsWith(".sbk", backupRes.WimPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(backupRes.WimPath));
        Assert.True(File.Exists(backupRes.ManifestPath));
        Assert.Equal(BackupEngineKind.Block, backupRes.Manifest.Engine);
        Assert.Null(backupRes.Manifest.Wim);
        Assert.NotNull(backupRes.Manifest.BlockImage);
        Assert.Equal(WinReKind.SeparateImage, backupRes.Manifest.WinRe.Kind);
        Assert.Equal(0, unusedWimEngine.CaptureCalls);

        // 2. Also verify BitLocker-unlocked offline source is strictly rejected for Block engine!
        DeviceSnapshot bitLockerSnap = backupSnap with
        {
            Volumes = backupSnap.Volumes.Select(v =>
                v.DriveLetter == 'F' ? v with { BitLockerState = BitLockerState.Unlocked } : v).ToArray()
        };
        var bitLockerOfflineCoord = new OfflineBackupCoordinator(
            new FixedSnapshotEnumerator(bitLockerSnap),
            unusedWimEngine,
            sharedPipeline,
            new FileSystemEfsScanner(),
            new StubOfflineInspector(expectedWinReWimBytes.LongLength),
            new StubHealthyLockProvider(),
            singleInstanceGuard: new MutexSingleInstanceGuard($"Local\\SysBack_SbkBl_{Guid.NewGuid():N}"),
            volumeMountResolver: vol => vol.Label == "Recovery" ? offlineWinReMount : offlineWinMount,
            blockEngine: blockEngine);

        SysBackException blReject = await Assert.ThrowsAsync<SysBackException>(() =>
            bitLockerOfflineCoord.ExecuteOfflineBackupAsync(
                new OfflineBackupRequest
                {
                    SourceDiskNumber = sourceDiskNum,
                    SourceWindowsPartitionGuid = srcWinGuid,
                    TargetRootDirectory = catalogRoot,
                    BootSource = BootSourceResolution.UniqueOpticalDrive(optBootGuid),
                    Engine = BackupEngineKind.Block
                },
                cancellationToken: ct));
        Assert.Equal(SysBackErrorId.UnsupportedFile, blReject.Error.Id);

        // 3. BackupRepository ScanDirectory, InspectQuick, VerifyFullAsync, and Mode B RestoreCoordinator round-trip!
        BackupCatalogScanResult scan = repository.ScanDirectory(catalogRoot);
        BackupListEntry scannedEntry = Assert.Single(scan.ValidCandidates);
        Assert.Equal(backupRes.BackupId, scannedEntry.Manifest.BackupId);
        Assert.Equal(BackupEngineKind.Block, scannedEntry.Manifest.Engine);

        using (VerifiedBackup verified = await repository.VerifyFullAsync(backupRes.BackupDirectoryPath, cancellationToken: ct))
        {
            Assert.Equal(backupRes.WimPath, verified.WimPath);
            Assert.Equal(BackupEngineKind.Block, verified.Manifest.Engine);

            // Build Mode B Restore plan onto a blank 64 GiB target disk (larger than ~16 MiB source block partition!)
            int restoreTargetDiskNum = sourceDiskNum == 0 ? 2 : 0;
            if (restoreTargetDiskNum == targetDiskNum)
            {
                restoreTargetDiskNum = targetDiskNum + 1;
            }

            var restoreSnap = new DeviceSnapshot
            {
                EnumerationId = Guid.NewGuid(),
                EnumeratedUtc = DateTimeOffset.UtcNow,
                Disks =
                [
                    .. backupSnap.Disks.Where(d => d.DiskNumber == targetDiskNum),
                    new DiskInfo
                    {
                        DiskNumber = restoreTargetDiskNum,
                        UniqueId = "SIM-NEW-SSD-64G",
                        DiskGuid = Guid.Parse("88000000-0000-4000-8000-000000000000"),
                        Model = "New Blank 64G NVMe",
                        PartitionStyle = PartitionStyle.Gpt,
                        SizeBytes = 64 * GiB,
                        LogicalSectorSize = SectorSize,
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
                    }
                ],
                Volumes = backupSnap.Volumes.Where(v => v.Label == "BackupCatalogVol" || v.VolumeGuid == optBootGuid).ToArray()
            };

            var activeLoc = new DetectedBackupLocation
            {
                DiskNumber = targetDiskNum,
                VolumeRange = new ByteRange(hostExt.OffsetBytes, hostExt.LengthBytes),
                BackupId = verified.Manifest.BackupId
            };

            ManifestImage winManifestImg = verified.Manifest.Images.Single(i => i.Role == ImageRole.Windows);
            ManifestImage winReManifestImg = verified.Manifest.Images.Single(i => i.Role == ImageRole.WinRe);

            PlanningEvaluationResult<OperationPlan> planEval = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
            {
                Snapshot = restoreSnap,
                BootSource = BootSourceResolution.UniqueOpticalDrive(optBootGuid),
                ActiveBackupLocation = activeLoc,
                AllDetectedBackups = [activeLoc],
                TargetDiskNumber = restoreTargetDiskNum,
                WindowsBudget = new WindowsSpaceBudgetRequest
                {
                    ExpandedSizeUpperBoundBytes = winManifestImg.ExpandedSizeUpperBoundBytes,
                    SourceUsedBytes = winManifestImg.SourceUsedBytes
                },
                WinReContentSizeBytes = winReManifestImg.ExpandedSizeUpperBoundBytes,
                BackupEngine = BackupEngineKind.Block,
                RequiredLogicalSectorSize = verified.Manifest.BlockImage!.LogicalSectorSize,
                RequiredMinimumWindowsPartitionBytes = verified.Manifest.BlockImage.SourcePartitionLengthBytes
            });
            Assert.True(planEval.IsSuccess, planEval.Error?.Detail);
            OperationPlan modeBPlan = planEval.Value!;

            Confirmation confirmation = ConfirmationManager.CreateConfirmation(
                modeBPlan,
                restoreSnap,
                new ConfirmedSourceIdentity.Backup(verified.BackupIdentity));

            var binder = new SimulatedBlockRestoreBinder(_sandboxRoot);
            simBlockBackend.InitializeTargetPartition(32 * 1024 * 1024, fillByte: 0x00, acceptOutOfBufferRangeWrites: true);
            simBlockBackend.OnEnsureRemounted = mountedRoot =>
            {
                Directory.CreateDirectory(Path.Combine(mountedRoot, @"Windows\System32\config"));
                Directory.CreateDirectory(Path.Combine(mountedRoot, @"Windows\System32\Recovery"));
                Directory.CreateDirectory(Path.Combine(mountedRoot, @"Users\Public\Desktop"));
                Directory.CreateDirectory(Path.Combine(mountedRoot, "ProgramData"));
                File.WriteAllText(Path.Combine(mountedRoot, @"Windows\System32\winload.efi"), "RESTORED_WINLOAD_EFI");
                File.WriteAllText(Path.Combine(mountedRoot, @"Windows\System32\reagentc.exe"), "RESTORED_REAGENTC_EXE");
                File.WriteAllText(Path.Combine(mountedRoot, @"Windows\System32\config\SYSTEM"), "RESTORED_SYSTEM_HIVE");
            };

            var hiveBackend = new SimulatedRestoreHiveBackend();
            var procRunner = new SimulatedBootAndReagentcRunner(binder);
            var restoreCoordinator = new RestoreCoordinator(
                new NoOpStorageExecutor(),
                unusedWimEngine,
                binder,
                new EspArchiver(),
                new OfflineMountedDevicesService(hiveBackend),
                new UefiBootService(procRunner, hiveBackend),
                new WinReConfigurationService(procRunner),
                blockEngine: blockEngine);

            RestoreExecutionResult restoreRes = await restoreCoordinator.ExecuteRestoreAsync(
                new RestoreExecutionRequest
                {
                    VerifiedBackup = verified,
                    Plan = modeBPlan,
                    Confirmation = confirmation,
                    ConfirmedSnapshot = restoreSnap,
                    OutOfScopeWorkspaceDirectory = Path.Combine(_sandboxRoot, "restore-workspace")
                },
                new InMemoryOperationJournal(),
                cancellationToken: ct);

            Assert.Equal(OperationPhase.AwaitingFirstBoot, restoreRes.FinalPhase);
            Assert.Equal(0, unusedWimEngine.ApplyCalls);
            Assert.True(simBlockBackend.ExtendCallCount >= 1);

            // Verify Separate WinRE was extracted from the .sbk container into Mode B WinRE partition!
            string restoredWinReFile = Path.Combine(binder.WinReMountRoot, @"Recovery\WindowsRE\winre.wim");
            Assert.True(File.Exists(restoredWinReFile));
            Assert.Equal(expectedWinReWimBytes, await File.ReadAllBytesAsync(restoredWinReFile, ct));
        }

        // 4. BackupRepository PrepareDeleteAsync & ExecuteDelete cleanly delete the .sbk + .json pair!
        BackupDeletionPlan delPlan = await repository.PrepareDeleteAsync(backupRes.BackupDirectoryPath, ct);
        BackupDeletionResult delRes = repository.ExecuteDelete(delPlan);
        Assert.True(delRes.DirectoryRemoved);
        Assert.False(Directory.Exists(backupRes.BackupDirectoryPath));
    }

    private static SyntheticNtfsFixture CreateSyntheticNtfsFixture()
    {
        // 4096 clusters * 4096 B = 16 MiB, plus 3 trailing 512 B sectors (1536 B) = 16,778,752 B
        const int totalClusters = 4096;
        const int totalBytes = (totalClusters * ClusterSize) + (3 * SectorSize);
        byte[] part = new byte[totalBytes];

        // Fill unallocated background with 0xDD so tests can verify unallocated clusters are NOT copied
        Array.Fill(part, (byte)0xDD);

        // Write valid NTFS VBR at Sector 0 and trailing Backup VBR at very last sector
        WriteSyntheticNtfsBootSector(part.AsSpan(0, SectorSize), hiddenSectors: 2048, totalSectors: (ulong)(totalClusters * (ClusterSize / SectorSize)));
        part.AsSpan(0, SectorSize).CopyTo(part.AsSpan(totalBytes - SectorSize, SectorSize));

        byte[] bitmap = new byte[(totalClusters + 7) / 8];
        var allocatedNonPageable = new List<int>();

        // Allocate clusters 0..31 ($Boot, $MFT, compressible metadata)
        for (int c = 0; c < 32; c++)
        {
            SetClusterBit(bitmap, c);
            allocatedNonPageable.Add(c);
            if (c > 0)
            {
                FillClusterPattern(part, c, (byte)(0x10 + (c % 7)));
            }
        }

        // Allocate clusters 200..240 (compressible user files)
        for (int c = 200; c < 240; c++)
        {
            SetClusterBit(bitmap, c);
            allocatedNonPageable.Add(c);
            FillClusterPattern(part, c, (byte)(0x40 + (c % 11)));
        }

        // Allocate clusters 500..756 (1 MiB high-entropy pseudo-random incompressible chunk -> exercises EntryKindRaw!)
        var rng = new Random(20270101);
        for (int c = 500; c < 756; c++)
        {
            SetClusterBit(bitmap, c);
            allocatedNonPageable.Add(c);
            rng.NextBytes(part.AsSpan(c * ClusterSize, ClusterSize));
        }

        // Allocate pagefile.sys [1200..1264) and hiberfil.sys [1500..1532) filled with 0xCC canary
        var pageable = new List<NtfsClusterInterval>
        {
            new(1200, 64),
            new(1500, 32)
        };

        foreach (NtfsClusterInterval interval in pageable)
        {
            for (int c = (int)interval.StartCluster; c < (int)interval.EndClusterExclusive; c++)
            {
                SetClusterBit(bitmap, c);
                part.AsSpan(c * ClusterSize, ClusterSize).Fill(0xCC);
            }
        }

        var geom = new NtfsVolumeGeometry
        {
            VolumeSerialNumber = 0x55AA123487654321L,
            NumberSectors = (totalClusters * ClusterSize) / SectorSize,
            TotalClusters = totalClusters,
            FreeClusters = totalClusters - allocatedNonPageable.Count - 96,
            BytesPerSector = SectorSize,
            BytesPerCluster = ClusterSize,
            MftStartLcn = 4,
            Mft2StartLcn = 16
        };

        return new SyntheticNtfsFixture(
            geom,
            part,
            bitmap,
            pageable,
            allocatedNonPageable,
            ExpectedZeroedBytes: (64L + 32L) * ClusterSize);
    }

    private static void WriteSyntheticNtfsBootSector(Span<byte> sector, uint hiddenSectors, ulong totalSectors)
    {
        sector.Clear();
        sector[0] = 0xEB;
        sector[1] = 0x52;
        sector[2] = 0x90;
        "NTFS    "u8.CopyTo(sector.Slice(3, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(sector.Slice(0x0B, 2), SectorSize);
        sector[0x0D] = ClusterSize / SectorSize; // Sectors per cluster = 8
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(0x1C, 4), hiddenSectors);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(0x28, 8), totalSectors);
        BinaryPrimitives.WriteInt64LittleEndian(sector.Slice(0x30, 8), 4L);  // $MFT LCN
        BinaryPrimitives.WriteInt64LittleEndian(sector.Slice(0x38, 8), 16L); // $MFTMirr LCN
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }

    private static void FillClusterPattern(byte[] part, int clusterIndex, byte seed)
    {
        Span<byte> span = part.AsSpan(clusterIndex * ClusterSize, ClusterSize);
        span.Fill(seed);
        BinaryPrimitives.WriteInt32LittleEndian(span[..4], clusterIndex);
    }

    private static void SetClusterBit(byte[] bitmap, int cluster) =>
        bitmap[cluster >> 3] |= (byte)(1 << (cluster & 7));

    private sealed record SyntheticNtfsFixture(
        NtfsVolumeGeometry Geometry,
        byte[] PartitionBytes,
        byte[] ClusterBitmap,
        IReadOnlyList<NtfsClusterInterval> PageableClusters,
        IReadOnlyList<int> AllocatedNonPageableClusters,
        long ExpectedZeroedBytes);

    private sealed class SimulatedNtfsBlockDeviceBackend(SyntheticNtfsFixture fixture) : INtfsBlockDeviceBackend
    {
        public List<string> OperationTimeline { get; } = [];

        public bool SimulatedIsDirty { get; set; }

        public long? SimulatedBadClusterOffsetBytes { get; set; }

        public byte[]? TargetPartitionBytes { get; private set; }

        public bool AcceptOutOfBufferRangeWrites { get; private set; }

        public int RemountCallCount { get; private set; }

        public int ExtendCallCount { get; private set; }

        public long LastExtendedTotalSectors { get; private set; }

        public Action<string>? OnEnsureRemounted { get; set; }

        public void InitializeTargetPartition(int sizeBytes, byte fillByte, bool acceptOutOfBufferRangeWrites = false)
        {
            TargetPartitionBytes = new byte[sizeBytes];
            Array.Fill(TargetPartitionBytes, fillByte);
            AcceptOutOfBufferRangeWrites = acceptOutOfBufferRangeWrites;
        }

        public INtfsReadVolumeSession OpenSourceVolumeRead(string volumeDevicePath)
        {
            OperationTimeline.Add("open-read");
            return new SimReadSession(this, fixture);
        }

        public INtfsRawWriteVolumeSession OpenTargetVolumeLockedRawWrite(string targetVolumeDevicePath)
        {
            OperationTimeline.Add("open-raw-write");
            return new SimWriteSession(this);
        }

        public void EnsureRestoredVolumeRemounted(string targetVolumeDevicePath, string targetMountedRootPath)
        {
            RemountCallCount++;
            OperationTimeline.Add("ensure-remounted");
            OnEnsureRemounted?.Invoke(targetMountedRootPath);
        }

        public void ExtendMountedNtfsVolumeToPartitionSectors(
            string targetVolumeDevicePath,
            string targetMountedRootPath,
            long totalPartitionSectors,
            int logicalSectorSize)
        {
            ExtendCallCount++;
            LastExtendedTotalSectors = totalPartitionSectors;
            OperationTimeline.Add($"extend-sectors:{totalPartitionSectors}");
        }

        private sealed class SimReadSession(SimulatedNtfsBlockDeviceBackend owner, SyntheticNtfsFixture fx) : INtfsReadVolumeSession
        {
            private bool _locked;

            public NtfsVolumeGeometry QueryNtfsGeometry() => fx.Geometry;

            public byte[] QueryFullClusterBitmap(long totalClusters)
            {
                owner.OperationTimeline.Add("query-bitmap");
                return fx.ClusterBitmap.ToArray();
            }

            public IReadOnlyList<NtfsClusterInterval> QuerySafePageableFileExtents(string mountedRootPath, string rootFileName)
            {
                owner.OperationTimeline.Add($"query-pageable:{rootFileName}");
                // Simulate real Win32 kernel behavior: if volume was locked BEFORE opening root files, CreateFileW fails with ERROR_ACCESS_DENIED!
                if (_locked)
                {
                    return [];
                }

                return rootFileName.ToLowerInvariant() switch
                {
                    "pagefile.sys" => [fx.PageableClusters[0]],
                    "hiberfil.sys" => [fx.PageableClusters[1]],
                    _ => []
                };
            }

            public bool IsVolumeDirty() => owner.SimulatedIsDirty;

            public bool TryAcquireAdvisoryVolumeLock()
            {
                owner.OperationTimeline.Add("advisory-lock");
                _locked = true;
                return true;
            }

            public void ReadExactBytesAtOffset(long byteOffset, Span<byte> destination, int clusterSizeBytes)
            {
                if (owner.SimulatedBadClusterOffsetBytes is long badOff &&
                    badOff >= byteOffset &&
                    badOff < byteOffset + destination.Length)
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.WimFailed,
                        NativeErrorCode = 23, // ERROR_CRC
                        Phase = OperationPhase.WriteStarted,
                        Detail = $"Simulated ERROR_CRC at offset {badOff}."
                    });
                }

                fx.PartitionBytes.AsSpan(checked((int)byteOffset), destination.Length).CopyTo(destination);
            }

            public void Dispose()
            {
                _locked = false;
            }
        }

        private sealed class SimWriteSession(SimulatedNtfsBlockDeviceBackend owner) : INtfsRawWriteVolumeSession
        {
            public void WriteExactBytesAtOffset(long byteOffset, ReadOnlySpan<byte> data)
            {
                byte[] buf = owner.TargetPartitionBytes
                    ?? throw new InvalidOperationException("Target partition buffer not initialized.");

                if (byteOffset + data.Length <= buf.Length)
                {
                    data.CopyTo(buf.AsSpan((int)byteOffset, data.Length));
                }
                else if (!owner.AcceptOutOfBufferRangeWrites)
                {
                    throw new ArgumentOutOfRangeException(nameof(byteOffset));
                }
            }

            public void FlushAndUnlock() => owner.OperationTimeline.Add("flush-unlock");

            public void Dispose()
            {
            }
        }
    }

    private sealed class StubNoOpWimEngine : IWimEngine
    {
        public int CaptureCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            throw new NotSupportedException("WIM engine must not be called in Block mode.");
        }

        public Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("WIM engine must not be called in Block mode.");

        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            throw new NotSupportedException("WIM engine must not be called in Block mode.");
        }

        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("WIM engine must not be called in Block mode.");
    }

    private sealed class FixedSnapshotEnumerator(DeviceSnapshot snap) : IDeviceEnumerator
    {
        public DeviceSnapshot Enumerate(CancellationToken cancellationToken = default) => snap;
    }

    private sealed class StubOfflineInspector(long winReBytes) : IOfflineSourceSystemInspector
    {
        public bool IsOfflineWindowsSystemRoot(string mountedRootPath) => true;

        public string? TryReadOfflineProductDisplayName(string mountedWindowsRootPath) => "Windows 11 专业版";

        public string? TryReadOfflineBuildString(string mountedWindowsRootPath) => "26100.2605";

        public string? TryReadOfflineDriveLetter(string mountedWindowsRootPath, Guid windowsPartitionGuid) => "C:";

        public SourceOsMetadata InspectOfflineSourceOs(string mountedWindowsRootPath, Guid windowsPartitionGuid, string? mountedSeparateWinReRootPath) =>
            new(
                WindowsVersion: "10.0.26100",
                WindowsBuild: "26100.2605",
                Architecture: "x64",
                Edition: "Professional",
                FirmwareMode: FirmwareMode.Uefi,
                WindowsDriveLetter: "C:",
                InWindowsWinReWimSizeBytes: null,
                SeparatePartitionWinReWimSizeBytes: winReBytes);
    }

    private sealed class StubHealthyLockProvider : IOfflineVolumeHealthAndLockProvider
    {
        public bool TryCheckVolumeDirtyState(VolumeInfo volume, out bool isDirty, out string? failureReason)
        {
            isDirty = false;
            failureReason = null;
            return true;
        }

        public IDisposable? TryAcquireConcurrentWriteGuard(VolumeInfo volume, string mountedRootPath, out string? failureReason)
        {
            failureReason = null;
            return new DummyGuard();
        }

        private sealed class DummyGuard : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class NoOpStorageExecutor : IStorageExecutor
    {
        public Task ExecuteAsync(OperationPlan plan, Confirmation confirmation, IProgress<StorageExecutionProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SimulatedBlockRestoreBinder : IRestoreTargetVolumeBinder
    {
        public SimulatedBlockRestoreBinder(string root)
        {
            EspMountRoot = Path.Combine(root, "sim-modeB-esp");
            WindowsMountRoot = Path.Combine(root, "sim-modeB-win");
            WinReMountRoot = Path.Combine(root, "sim-modeB-winre");
            Directory.CreateDirectory(EspMountRoot);
            Directory.CreateDirectory(WindowsMountRoot);
            Directory.CreateDirectory(WinReMountRoot);
        }

        public string EspMountRoot { get; }

        public string WindowsMountRoot { get; }

        public string WinReMountRoot { get; }

        public Guid BoundDiskGuid { get; } = Guid.Parse("99000000-1111-4000-8000-000000000000");

        public Guid BoundEspGuid { get; } = Guid.Parse("99000000-2222-4000-8000-000000000001");

        public Guid BoundWinGuid { get; } = Guid.Parse("99000000-3333-4000-8000-000000000003");

        public Guid BoundWinReGuid { get; } = Guid.Parse("99000000-4444-4000-8000-000000000004");

        public IDisposableRestoreVolumeLease MountExistingEspReadOnlyForArchive(int diskNumber, ByteRange espRange) =>
            throw new NotSupportedException();

        public BoundRestoreVolumesSession BindAndMountFormattedTargets(
            int diskNumber,
            ByteRange espRange,
            ByteRange windowsRange,
            ByteRange? winReRange) =>
            new(
                TargetDiskGuid: BoundDiskGuid,
                TargetEspPartitionGuid: BoundEspGuid,
                TargetWindowsPartitionGuid: BoundWinGuid,
                TargetWinRePartitionGuid: winReRange.HasValue ? BoundWinReGuid : null,
                HasPreservedRecoveryPartitionOnDisk: false,
                EspRootPath: EspMountRoot,
                EspBcdbootDriveColon: "S:",
                WindowsRootPath: WindowsMountRoot,
                WinReRootPath: winReRange.HasValue ? WinReMountRoot : null,
                OnReleaseWinReEarly: () => { },
                OnDisposeAll: () => { });
    }

    private sealed class FakeSystem32ToolDir
    {
        public FakeSystem32ToolDir(string root)
        {
            Path = System.IO.Path.Combine(root, "fake-sys32-tools");
            Directory.CreateDirectory(Path);
            File.WriteAllText(System.IO.Path.Combine(Path, "bcdboot.exe"), "STUB");
            File.WriteAllText(System.IO.Path.Combine(Path, "reagentc.exe"), "STUB");
        }

        public string Path { get; }
    }

    private sealed class SimulatedBootAndReagentcRunner(SimulatedBlockRestoreBinder binder) : IExternalProcessRunner
    {
        public (int ExitCode, string StandardOutput, string StandardError) Run(
            string absoluteExecutablePath,
            IReadOnlyList<string> argumentList,
            TimeSpan? timeout = null)
        {
            string exe = Path.GetFileName(absoluteExecutablePath);
            if (string.Equals(exe, "bcdboot.exe", StringComparison.OrdinalIgnoreCase))
            {
                string bootDir = Path.Combine(binder.EspMountRoot, @"EFI\Microsoft\Boot");
                string fallbackDir = Path.Combine(binder.EspMountRoot, @"EFI\Boot");
                Directory.CreateDirectory(bootDir);
                Directory.CreateDirectory(fallbackDir);
                File.WriteAllText(Path.Combine(bootDir, "bootmgfw.efi"), "MICROSOFT_BOOTMGFW_SIGNED");
                File.WriteAllText(Path.Combine(fallbackDir, "bootx64.efi"), "MICROSOFT_BOOTMGFW_SIGNED");
                File.WriteAllText(Path.Combine(bootDir, "BCD"), "BINARY_BCD_STORE");
            }
            else if (string.Equals(exe, "reagentc.exe", StringComparison.OrdinalIgnoreCase) &&
                     argumentList.Contains("/setreimage"))
            {
                Directory.CreateDirectory(Path.Combine(binder.WindowsMountRoot, @"Windows\System32\Recovery"));
                File.WriteAllText(Path.Combine(binder.WindowsMountRoot, @"Windows\System32\Recovery\ReAgent.xml"), "<WindowsRE/>");
            }

            return (0, string.Empty, string.Empty);
        }
    }

    private sealed class SimulatedRestoreHiveBackend : IOfflineRegistryHiveBackend
    {
        private readonly Dictionary<string, byte[]> _mountedDevices = new(StringComparer.OrdinalIgnoreCase);

        public IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable)
        {
            if (hiveFilePath.EndsWith("BCD", StringComparison.OrdinalIgnoreCase))
            {
                return new FakeBcdHiveSession();
            }

            return new FakeSystemHiveSession(_mountedDevices);
        }

        private sealed class FakeSystemHiveSession(Dictionary<string, byte[]> store) : IOfflineRegistryHiveSession
        {
            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) => store.Keys.ToArray();

            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName) => store.GetValueOrDefault(valueName);

            public string? GetStringValue(string relativeSubKeyPath, string valueName) => null;

            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data) => store[valueName] = (byte[])data.Clone();

            public void DeleteValue(string relativeSubKeyPath, string valueName) => store.Remove(valueName);

            public void Flush()
            {
            }

            public void Unload()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class FakeBcdHiveSession : IOfflineRegistryHiveSession
        {
            private static readonly Guid DiskGuid = Guid.Parse("99000000-1111-4000-8000-000000000000");
            private static readonly Guid EspGuid = Guid.Parse("99000000-2222-4000-8000-000000000001");
            private static readonly Guid WinGuid = Guid.Parse("99000000-3333-4000-8000-000000000003");
            private const string LoaderGuid = "{aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee}";

            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) => ["Element"];

            public string? GetStringValue(string relativeSubKeyPath, string valueName)
            {
                if (relativeSubKeyPath.EndsWith("23000003", StringComparison.Ordinal))
                {
                    return LoaderGuid;
                }

                if (relativeSubKeyPath.EndsWith("12000002", StringComparison.Ordinal))
                {
                    return @"\Windows\system32\winload.efi";
                }

                if (relativeSubKeyPath.EndsWith("22000002", StringComparison.Ordinal))
                {
                    return @"\Windows";
                }

                return null;
            }

            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName)
            {
                if (relativeSubKeyPath.Contains("9dea862c", StringComparison.OrdinalIgnoreCase) &&
                    relativeSubKeyPath.EndsWith("11000001", StringComparison.Ordinal))
                {
                    return MakeQualPartBlob(DiskGuid, EspGuid);
                }

                if (relativeSubKeyPath.EndsWith("11000001", StringComparison.Ordinal) ||
                    relativeSubKeyPath.EndsWith("21000001", StringComparison.Ordinal))
                {
                    return MakeQualPartBlob(DiskGuid, WinGuid);
                }

                return null;
            }

            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data) => throw new NotSupportedException();

            public void DeleteValue(string relativeSubKeyPath, string valueName) => throw new NotSupportedException();

            public void Flush()
            {
            }

            public void Unload()
            {
            }

            public void Dispose()
            {
            }

            private static byte[] MakeQualPartBlob(Guid disk, Guid part)
            {
                byte[] b = new byte[64];
                BitConverter.GetBytes(6u).CopyTo(b, 16);
                part.ToByteArray().CopyTo(b, 20);
                disk.ToByteArray().CopyTo(b, 36);
                return b;
            }
        }
    }
}
