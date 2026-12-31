using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Backups;
using Xunit;

namespace SysBack.Windows.Tests.Backups;

public sealed class BackupRepositoryTests
{
    private static readonly Guid SampleWinPartGuid = Guid.Parse("11111111-aaaa-bbbb-cccc-000000000001");
    private static readonly Guid SampleEspPartGuid = Guid.Parse("22222222-aaaa-bbbb-cccc-000000000002");

    [Fact]
    public async Task ScanQuickVerifyAndMoveRename_ValidPairPasses_AndRemainsRecognizableAfterDirectoryAndPairRename()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestSandbox();
        var backupId = Guid.Parse("12345678-9abc-def0-1234-56789abcdef0");

        string catalogRoot = temp.CreateSubDir("SysBack");
        string partialDir = Path.Combine(catalogRoot, "SysBack_20261229_Temp.partial");
        Directory.CreateDirectory(partialDir);
        await File.WriteAllBytesAsync(Path.Combine(partialDir, "partial.wim"), [1, 2, 3], ct);

        string backupDir = Path.Combine(catalogRoot, "Backup_20261229_01");
        var created = await WriteSyntheticBackupPairAsync(backupDir, "Backup_20261229_01", backupId, wimSize: 65536, ct);

        var fakeWim = new StubWimEngine(created.WimInfo);
        var repo = new BackupRepository(fakeWim);

        // 1. ScanDirectory ignores .partial and finds valid candidate (IsFullyVerified == false)
        BackupCatalogScanResult scan = repo.ScanDirectory(catalogRoot);
        Assert.Single(scan.ValidCandidates);
        Assert.False(scan.ValidCandidates[0].IsFullyVerified);
        Assert.Single(scan.IgnoredPartialDirectories);

        // 2. Move & rename directory AND rename file pair together -> must still verify!
        string movedDir = Path.Combine(temp.Root, "MovedFolder_中文改名");
        Directory.Move(backupDir, movedDir);
        File.Move(Path.Combine(movedDir, "Backup_20261229_01.wim"), Path.Combine(movedDir, "CustomRenamed.wim"));
        File.Move(Path.Combine(movedDir, "Backup_20261229_01.json"), Path.Combine(movedDir, "CustomRenamed.json"));
        fakeWim.ExpectedInfo = created.WimInfo with { WimPath = Path.Combine(movedDir, "CustomRenamed.wim") };

        BackupListEntry quick = repo.InspectQuick(movedDir);
        Assert.Equal(backupId, quick.Manifest.BackupId);
        Assert.False(quick.IsFullyVerified);

        var progressValues = new List<int>();
        using VerifiedBackup verified = await repo.VerifyFullAsync(
            movedDir,
            new SyncProgress<BackupVerificationProgress>(p => progressValues.Add(p.Percent)),
            ct);

        Assert.Equal(backupId, verified.BackupIdentity.BackupId);
        Assert.Equal(created.ExpectedWimSha256, verified.BackupIdentity.WimSha256);
        Assert.Equal(65536, verified.BackupIdentity.WimFileSizeBytes);
        Assert.Contains(100, progressValues);
        verified.ReverifyOpenIdentity();
    }

    [Fact]
    public async Task VerifyFullAsync_HoldsReadLocks_BlockingWriteDeleteReplaceAndDirectoryRenameUntilDisposed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestSandbox();
        var backupId = Guid.Parse("abcdef01-2345-6789-abcd-ef0123456789");
        string backupDir = temp.CreateSubDir("GuardedBackup");
        var created = await WriteSyntheticBackupPairAsync(backupDir, "Guarded", backupId, wimSize: 16384, ct);

        var repo = new BackupRepository(new StubWimEngine(created.WimInfo));
        using (VerifiedBackup verified = await repo.VerifyFullAsync(backupDir, cancellationToken: ct))
        {
            // Attempt to overwrite/replace WIM -> blocked by OS sharing violation
            Assert.Throws<IOException>(() =>
                new FileStream(verified.WimPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite));

            // Attempt to delete WIM or JSON -> blocked by OS sharing violation
            Assert.ThrowsAny<IOException>(() => File.Delete(verified.WimPath));
            Assert.ThrowsAny<IOException>(() => File.Delete(verified.ManifestPath));

            // Attempt to rename/move parent directory -> blocked by directory guard handle
            Assert.ThrowsAny<IOException>(() =>
                Directory.Move(backupDir, Path.Combine(temp.Root, "SwappedDir")));

            // Concurrent read with FileShare.Read (e.g., WIMGAPI GENERIC_READ) MUST still succeed!
            await using var concurrentReader = new FileStream(verified.WimPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.Equal(16384, concurrentReader.Length);
        }

        // After Dispose(), handles are released cleanly
        string renamedAfterDispose = Path.Combine(temp.Root, "RenamedAfterDispose");
        Directory.Move(backupDir, renamedAfterDispose);
        Assert.True(Directory.Exists(renamedAfterDispose));
    }

    [Fact]
    public async Task VerifyFullAndQuick_RejectMissingJson_NameMismatch_PartialDir_LengthMismatch_IndexMismatch_AndMiddleCorruption()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestSandbox();
        var backupId = Guid.Parse("33333333-4444-5555-6666-777777777777");

        // Case 1: Missing JSON (缺 JSON)
        string missingJsonDir = temp.CreateSubDir("MissingJson");
        await File.WriteAllBytesAsync(Path.Combine(missingJsonDir, "only.wim"), [1, 2, 3, 4], ct);
        var baseRepo = new BackupRepository(new StubWimEngine(null));
        var ex1 = await Assert.ThrowsAsync<SysBackException>(() => baseRepo.VerifyFullAsync(missingJsonDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex1.Error.Id);

        // Case 2: Name mismatch (名称不匹配)
        string mismatchNameDir = temp.CreateSubDir("NameMismatch");
        var pair2 = await WriteSyntheticBackupPairAsync(mismatchNameDir, "alpha", backupId, 8192, ct);
        File.Move(Path.Combine(mismatchNameDir, "alpha.json"), Path.Combine(mismatchNameDir, "beta.json"));
        var ex2 = await Assert.ThrowsAsync<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(pair2.WimInfo)).VerifyFullAsync(mismatchNameDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex2.Error.Id);

        // Case 3: .partial directory directly targeted (.partial 目录)
        string partialDir = temp.CreateSubDir("InProgress.partial");
        var pair3 = await WriteSyntheticBackupPairAsync(partialDir, "InProgress", backupId, 8192, ct);
        Assert.Throws<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(pair3.WimInfo)).InspectQuick(partialDir));
        var ex3 = await Assert.ThrowsAsync<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(pair3.WimInfo)).VerifyFullAsync(partialDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex3.Error.Id);

        // Case 4: Length mismatch (长度不符)
        string lenDir = temp.CreateSubDir("LengthMismatch");
        var pair4 = await WriteSyntheticBackupPairAsync(lenDir, "len", backupId, 8192, ct);
        await File.WriteAllBytesAsync(Path.Combine(lenDir, "len.wim"), new byte[4096], ct);
        Assert.Throws<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(pair4.WimInfo)).InspectQuick(lenDir));
        var ex4 = await Assert.ThrowsAsync<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(pair4.WimInfo)).VerifyFullAsync(lenDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex4.Error.Id);

        // Case 5: WIM XML index / role / count mismatch (索引错配)
        string idxDir = temp.CreateSubDir("IndexMismatch");
        var pair5 = await WriteSyntheticBackupPairAsync(idxDir, "idx", backupId, 8192, ct);
        WimInfo mismatchedWimInfo = new()
        {
            WimPath = Path.Combine(idxDir, "idx.wim"),
            FileSizeBytes = 8192,
            Compression = WimCompression.Lzx,
            Images =
            [
                pair5.WimInfo.Images[0],
                new WimImageInfo
                {
                    Index = 2,
                    BackupId = backupId,
                    Role = ImageRole.Esp,
                    FileCount = 10,
                    UncompressedSizeBytes = 1024
                }
            ]
        };
        var ex5 = await Assert.ThrowsAsync<SysBackException>(() =>
            new BackupRepository(new StubWimEngine(mismatchedWimInfo)).VerifyFullAsync(idxDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex5.Error.Id);

        // Case 6: Middle-of-WIM byte tampering with identical length (WIM 中段改动)
        string midCorruptDir = temp.CreateSubDir("MidCorrupt");
        var pair6 = await WriteSyntheticBackupPairAsync(midCorruptDir, "mid", backupId, 32768, ct);
        var midRepo = new BackupRepository(new StubWimEngine(pair6.WimInfo));

        // Fast list check passes (same length, valid JSON)
        BackupListEntry fastOk = midRepo.InspectQuick(midCorruptDir);
        Assert.False(fastOk.IsFullyVerified);

        // Flip 1 byte right in the middle of mid.wim (offset 16384) without changing length
        using (var rw = new FileStream(Path.Combine(midCorruptDir, "mid.wim"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rw.Position = 16384;
            int b = rw.ReadByte();
            rw.Position = 16384;
            rw.WriteByte((byte)(b ^ 0xFF));
        }

        var ex6 = await Assert.ThrowsAsync<SysBackException>(() =>
            midRepo.VerifyFullAsync(midCorruptDir, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex6.Error.Id);
    }

    [Fact]
    public async Task DeleteBackup_RemovesOnlyVerifiedPair_PreservesUnrelatedFiles_AndDoesNotFollowReparsePoints()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestSandbox();
        var backupId = Guid.Parse("77777777-8888-9999-aaaa-bbbbbbbbbbbb");

        // Case A: Clean backup directory -> removes pair AND removes now-empty directory
        string cleanDir = temp.CreateSubDir("CleanDelete");
        var cleanPair = await WriteSyntheticBackupPairAsync(cleanDir, "clean", backupId, 4096, ct);
        var cleanRepo = new BackupRepository(new StubWimEngine(cleanPair.WimInfo));

        BackupDeletionPlan cleanPlan = await cleanRepo.PrepareDeleteAsync(cleanDir, ct);
        Assert.Equal(2, cleanPlan.FilesToDelete.Count);
        Assert.Empty(cleanPlan.PreservedUnrelatedEntries);

        BackupDeletionResult cleanRes = cleanRepo.ExecuteDelete(cleanPlan);
        Assert.Equal(2, cleanRes.DeletedFiles.Count);
        Assert.True(cleanRes.DirectoryRemoved);
        Assert.False(Directory.Exists(cleanDir));

        // Case B: Directory also contains an unrelated user note AND an NTFS junction pointing to protected external files!
        string externalProtectedDir = temp.CreateSubDir("ProtectedTarget");
        string externalImportantFile = Path.Combine(externalProtectedDir, "do_not_delete.txt");
        await File.WriteAllTextAsync(externalImportantFile, "PROTECTED_USER_DATA", ct);

        string mixedDir = temp.CreateSubDir("MixedDelete");
        var mixedPair = await WriteSyntheticBackupPairAsync(mixedDir, "mixed", backupId, 4096, ct);
        string unrelatedNote = Path.Combine(mixedDir, "user-notes.txt");
        await File.WriteAllTextAsync(unrelatedNote, "KEEP_ME", ct);
        string junctionInsideBackup = Path.Combine(mixedDir, "NestedJunction");
        CreateNtfsJunction(junctionInsideBackup, @"\??\" + Path.GetFullPath(externalProtectedDir), externalProtectedDir);

        var mixedRepo = new BackupRepository(new StubWimEngine(mixedPair.WimInfo));
        BackupDeletionPlan mixedPlan = await mixedRepo.PrepareDeleteAsync(mixedDir, ct);
        Assert.Equal(2, mixedPlan.FilesToDelete.Count);
        Assert.Equal(2, mixedPlan.PreservedUnrelatedEntries.Count);

        BackupDeletionResult mixedRes = mixedRepo.ExecuteDelete(mixedPlan);
        Assert.Equal(2, mixedRes.DeletedFiles.Count);
        Assert.False(mixedRes.DirectoryRemoved);
        Assert.False(File.Exists(Path.Combine(mixedDir, "mixed.wim")));
        Assert.False(File.Exists(Path.Combine(mixedDir, "mixed.json")));
        Assert.True(File.Exists(unrelatedNote));
        Assert.True(Directory.Exists(junctionInsideBackup));
        Assert.True(File.Exists(externalImportantFile));

        // Remove junction safely before sandbox disposal
        Directory.Delete(junctionInsideBackup, recursive: false);

        // Case C: Replacing file after PrepareDelete -> ExecuteDelete detects identity mismatch and refuses!
        string swapDir = temp.CreateSubDir("SwapBeforeDelete");
        var swapPair = await WriteSyntheticBackupPairAsync(swapDir, "swap", backupId, 4096, ct);
        var swapRepo = new BackupRepository(new StubWimEngine(swapPair.WimInfo));
        BackupDeletionPlan swapPlan = await swapRepo.PrepareDeleteAsync(swapDir, ct);

        string swapWimPath = Path.Combine(swapDir, "swap.wim");
        File.Delete(swapWimPath);
        await File.WriteAllBytesAsync(swapWimPath, new byte[8192], ct); // new file identity / size!

        var swapEx = Assert.Throws<SysBackException>(() => swapRepo.ExecuteDelete(swapPlan));
        Assert.Equal(SysBackErrorId.DeviceIdentityChanged, swapEx.Error.Id);
        Assert.True(File.Exists(swapWimPath));
    }

    private static async Task<(BackupManifest Manifest, WimInfo WimInfo, string ExpectedWimSha256)> WriteSyntheticBackupPairAsync(
        string directory,
        string stem,
        Guid backupId,
        int wimSize,
        CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        string wimPath = Path.Combine(directory, stem + ".wim");
        string jsonPath = Path.Combine(directory, stem + ".json");

        byte[] wimBytes = new byte[wimSize];
        new Random(42).NextBytes(wimBytes);
        // Write valid WIM signature MSWIM\0\0\0
        "MSWIM\0\0\0"u8.CopyTo(wimBytes);
        await File.WriteAllBytesAsync(wimPath, wimBytes, ct);
        string wimSha = Convert.ToHexString(SHA256.HashData(wimBytes)).ToLowerInvariant();

        DateTimeOffset now = new(2026, 12, 29, 14, 0, 0, TimeSpan.Zero);
        var manifest = new BackupManifest
        {
            SchemaVersion = 1,
            MinReaderVersion = 1,
            BackupId = backupId,
            CreatedUtc = now,
            ProducerVersion = "1.0.0",
            Source = new BackupSource
            {
                WindowsVersion = "Windows 11",
                WindowsBuild = "26100.1",
                Architecture = "x64",
                Edition = "Professional",
                FirmwareMode = FirmwareMode.Uefi,
                SourceDiskSizeBytes = 137438953472,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                WindowsDriveLetter = "C:",
                Partitions =
                [
                    new SourcePartition
                    {
                        TypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b"),
                        UniqueGuid = SampleEspPartGuid,
                        OffsetBytes = 1048576,
                        LengthBytes = 209715200,
                        Role = SourcePartitionRole.Esp
                    },
                    new SourcePartition
                    {
                        TypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"),
                        UniqueGuid = SampleWinPartGuid,
                        OffsetBytes = 227540992,
                        LengthBytes = 90000000000,
                        Role = SourcePartitionRole.Windows
                    }
                ]
            },
            Capture = new BackupCapture
            {
                Method = CaptureMethod.Vss,
                CapturedUtc = now,
                VssWriters = [new VssWriterStatus { WriterName = "System Writer", State = "Stable" }],
                ExclusionPolicyVersion = 1,
                ImageSources = [new ImageCaptureSource { Index = 1, Source = "vss-shadow", CapturedUtc = now }],
                SourceEncryption = SourceEncryptionState.NotEncrypted
            },
            Images =
            [
                new ManifestImage
                {
                    Index = 1,
                    Role = ImageRole.Windows,
                    FileCount = 1500,
                    SourceUsedBytes = 18000000000,
                    ExpandedSizeUpperBoundBytes = 20000000000,
                    SourcePartitionGuid = SampleWinPartGuid
                }
            ],
            WinRe = new WinReManifest { Kind = WinReKind.Absent },
            Wim = new WimManifest
            {
                FileSizeBytes = wimSize,
                Compression = WimCompression.Lzx,
                Sha256 = wimSha
            }
        };

        byte[] jsonBytes = BackupManifestSerializer.SerializeToUtf8Bytes(manifest);
        await File.WriteAllBytesAsync(jsonPath, jsonBytes, ct);

        var wimInfo = new WimInfo
        {
            WimPath = wimPath,
            FileSizeBytes = wimSize,
            Compression = WimCompression.Lzx,
            Images =
            [
                new WimImageInfo
                {
                    Index = 1,
                    BackupId = backupId,
                    Role = ImageRole.Windows,
                    Name = "SysBack-windows",
                    FileCount = 1500,
                    UncompressedSizeBytes = 20000000000
                }
            ]
        };

        return (manifest, wimInfo, wimSha);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    private static void CreateNtfsJunction(string dir, string substituteName, string printName)
    {
        Directory.CreateDirectory(dir);
        byte[] sub = Encoding.Unicode.GetBytes(substituteName);
        byte[] prn = Encoding.Unicode.GetBytes(printName);
        ushort subLen = (ushort)sub.Length;
        ushort prnOff = (ushort)(subLen + 2);
        ushort prnLen = (ushort)prn.Length;
        ushort dataLen = (ushort)(8 + subLen + 2 + prnLen + 2);
        byte[] buf = new byte[8 + dataLen];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buf, 0);
        BitConverter.GetBytes(dataLen).CopyTo(buf, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 8);
        BitConverter.GetBytes(subLen).CopyTo(buf, 10);
        BitConverter.GetBytes(prnOff).CopyTo(buf, 12);
        BitConverter.GetBytes(prnLen).CopyTo(buf, 14);
        Array.Copy(sub, 0, buf, 16, subLen);
        Array.Copy(prn, 0, buf, 16 + prnOff, prnLen);

        using SafeFileHandle h = CreateFileW(dir, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid || !DeviceIoControl(h, 0x000900A4, buf, buf.Length, null, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    [Fact]
    public async Task VerifyPublishedAfterHashingAsync_ReusesPreMoveSha256When128BitFileIdMatches_AndSupportsXpress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestSandbox();
        var backupId = Guid.NewGuid();
        string partialDir = temp.CreateSubDir("SysBack_20261231_001.partial");
        string finalDir = Path.Combine(temp.Root, "SysBack_20261231_001");

        var pair = await WriteSyntheticBackupPairAsync(partialDir, "SysBack_20261231_001", backupId, 16384, ct);
        BackupManifest xpressManifest = pair.Manifest with
        {
            Wim = pair.Manifest.Wim! with { Compression = WimCompression.Xpress }
        };
        await File.WriteAllBytesAsync(
            Path.Combine(partialDir, "SysBack_20261231_001.json"),
            BackupManifestSerializer.SerializeToUtf8Bytes(xpressManifest),
            ct);

        WimInfo xpressWimInfo = pair.WimInfo with { Compression = WimCompression.Xpress };
        var resolver = new SysBack.Windows.Files.WindowsFileIdentityResolver();
        var repo = new BackupRepository(new StubWimEngine(xpressWimInfo), resolver);
        var pipeline = new SysBack.Windows.Backup.BackupSharedPipeline(resolver, repo);

        var (wimBytes, wimSha, wimIdBeforeMove) = await pipeline.ComputeLockedWimSizeSha256AndIdentityAsync(
            Path.Combine(partialDir, "SysBack_20261231_001.wim"),
            onPercent: null,
            ct);
        Assert.Equal(16384, wimBytes);
        Assert.Equal(pair.ExpectedWimSha256, wimSha);

        Directory.Move(partialDir, finalDir);

        BackupFileIdentity verifiedId = await repo.VerifyPublishedAfterHashingAsync(
            finalDir,
            wimIdBeforeMove,
            wimSha,
            ct);
        Assert.Equal(backupId, verifiedId.BackupId);
        Assert.Equal(wimSha, verifiedId.WimSha256);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class StubWimEngine(WimInfo? info) : IWimEngine
    {
        public WimInfo? ExpectedInfo { get; set; } = info;

        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default) =>
            ExpectedInfo is not null
                ? Task.FromResult(ExpectedInfo with { WimPath = wimPath })
                : throw new SysBackException(new SysBackError { Id = SysBackErrorId.BackupInvalid, Phase = OperationPhase.Verified });

        public Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class TempTestSandbox : IDisposable
    {
        public TempTestSandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "SysBack_T22_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string CreateSubDir(string name)
        {
            string p = Path.Combine(Root, name);
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }
}
