using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Files;
using Xunit;

namespace SysBack.Windows.Tests.Backup;

public sealed class OnlineBackupCoordinatorTests
{
    private static readonly Guid EspTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid BasicDataTypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    private static readonly Guid WinReTypeGuid = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    private static readonly Guid SourceEspGuid = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid SourceWinGuid = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid SourceWinReGuid = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid SameDiskDataGuid = Guid.Parse("10000000-0000-0000-0000-000000000004");
    private static readonly Guid ExternalBackupPartGuid = Guid.Parse("20000000-0000-0000-0000-000000000001");

    private static readonly Guid SourceWinVolGuid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid SourceEspVolGuid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid SourceWinReVolGuid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid SameDiskDataVolGuid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000004");
    private static readonly Guid ExternalBackupVolGuid = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    [Fact]
    public async Task ExecuteAsync_SingleInstanceLockAlreadyHeld_ThrowsVolumeInUseBeforeAnyWork()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness();
        env.SingleInstance.CanAcquire = false;

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = env.ExternalTargetDir
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.VolumeInUse, ex.Error.Id);
        Assert.Equal(0, env.Snapshots.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_TargetIsSourceVolumeOrMountPointAliasToSource_RejectsWithSourceConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness();

        // Direct path on C:\
        string directOnC = Path.Combine(env.Root, "FakeC", "Backups");
        Directory.CreateDirectory(directOnC);
        env.MapDirectoryIdentity(directOnC, SourceWinVolGuid, diskNumber: 0, offset: 227540992);

        var exDirect = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = directOnC
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.SourceConflict, exDirect.Error.Id);

        // Mount-point alias path appearing under E:\MountedC\Backups whose handle resolves to SourceWinVolGuid!
        string aliasPath = Path.Combine(env.Root, "ExternalE", "MountAliasToC", "Backups");
        Directory.CreateDirectory(aliasPath);
        env.MapDirectoryIdentity(aliasPath, SourceWinVolGuid, diskNumber: 0, offset: 227540992);

        var exAlias = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = aliasPath
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.SourceConflict, exAlias.Error.Id);
        Assert.Equal(0, env.Snapshots.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_SamePhysicalDiskDifferentPartition_RequiresExplicitRiskAcknowledgement()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness();

        BackupPreflightReport preflight = env.Coordinator.RunPreflight(new OnlineBackupRequest
        {
            TargetRootDirectory = env.SameDiskDataTargetDir
        }, ct);
        Assert.True(preflight.IsSamePhysicalDiskAsSource);

        // Without AcknowledgeSamePhysicalDiskRisk -> rejected
        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = env.SameDiskDataTargetDir,
                AcknowledgeSamePhysicalDiskRisk = false
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.SourceConflict, ex.Error.Id);

        // With AcknowledgeSamePhysicalDiskRisk = true -> succeeds and flags result
        OnlineBackupResult ok = await env.Coordinator.ExecuteAsync(new OnlineBackupRequest
        {
            TargetRootDirectory = env.SameDiskDataTargetDir,
            AcknowledgeSamePhysicalDiskRisk = true
        }, cancellationToken: ct);
        Assert.True(ok.IsSamePhysicalDiskAsSource);
        Assert.True(File.Exists(ok.WimPath));
        Assert.True(File.Exists(ok.ManifestPath));
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("ReFS")]
    public async Task ExecuteAsync_UnsupportedTargetFileSystem_RejectsBeforeSnapshot(string badFs)
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness(targetFileSystem: badFs);

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = env.ExternalTargetDir
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.UnsupportedFile, ex.Error.Id);
        Assert.Equal(0, env.Snapshots.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_EfsFilesPresentOnSource_ListsPathsAndStopsBeforeCreatingVssSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness();
        env.EfsScanner.SimulatedEncryptedFiles.Add(@"C:\Users\Alice\Documents\tax-2026.efs");

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = env.ExternalTargetDir
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.UnsupportedFile, ex.Error.Id);
        Assert.Contains("tax-2026.efs", ex.Error.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, env.Snapshots.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_InsufficientTargetSpace_ReportsDeficitAndStopsBeforeSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness(targetFreeBytes: 5L * 1024 * 1024 * 1024); // Only 5 GiB free for 18 GiB used

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest
            {
                TargetRootDirectory = env.ExternalTargetDir
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.InsufficientSpace, ex.Error.Id);
        Assert.Equal(0, env.Snapshots.CreateCalls);
    }

    [Fact]
    public async Task ExecuteAsync_OnlineFullWithUnlockedBitLocker_OmitsEspAndAssignsWinReIndex2_PublishesAndVerifies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness(sourceBitLockerState: BitLockerState.Unlocked);
        var journal = new InMemoryOperationJournal();

        OnlineBackupResult result = await env.Coordinator.ExecuteAsync(new OnlineBackupRequest
        {
            TargetRootDirectory = env.ExternalTargetDir,
            IncludeEspImage = false,
            IncludeSeparateWinReImage = true
        }, journal, cancellationToken: ct);

        Assert.True(result.CapturedPlaintextFromUnlockedBitLocker);
        Assert.Equal(SourceEncryptionState.UnlockedCaptured, result.Manifest.Capture.SourceEncryption);
        Assert.Equal(CaptureMethod.Vss, result.Manifest.Capture.Method);
        Assert.NotNull(result.Manifest.Capture.VssWriters);
        Assert.Equal(2, result.Manifest.Images.Count);
        Assert.Equal(1, result.Manifest.Images[0].Index);
        Assert.Equal(ImageRole.Windows, result.Manifest.Images[0].Role);
        Assert.Equal(2, result.Manifest.Images[1].Index);
        Assert.Equal(ImageRole.WinRe, result.Manifest.Images[1].Role);
        Assert.Equal(WinReKind.SeparateImage, result.Manifest.WinRe.Kind);
        Assert.Equal(2, result.Manifest.WinRe.ImageIndex);

        Assert.Equal(1, env.Sleep.AcquireCount);
        Assert.Equal(1, env.Sleep.ReleaseCount);
        Assert.Empty(Directory.GetDirectories(env.ExternalTargetDir, "*.partial"));

        // Verify BackupRepository.VerifyFullAsync passes on the published directory!
        using VerifiedBackup verified = await env.Repository.VerifyFullAsync(result.BackupDirectoryPath, cancellationToken: ct);
        Assert.Equal(result.BackupId, verified.BackupIdentity.BackupId);
    }

    [Fact]
    public async Task ExecuteAsync_VssFailure_SnapshotInvalidation_DiskFull_OrCancellation_NeverFallsBackToLiveVolumeAndCleansOnlyOwnPartial()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new SimulatedBackupHarness();

        // Pre-existing foreign .partial folder (e.g. from an interrupted crash) MUST NOT be deleted by our failed run!
        string foreignPartial = Path.Combine(env.ExternalTargetDir, "SysBack_ForeignCrash.partial");
        Directory.CreateDirectory(foreignPartial);
        await File.WriteAllTextAsync(Path.Combine(foreignPartial, "keep.dat"), "FOREIGN", ct);

        // 1. VSS writer failure -> never touches WIM engine or live C:\
        env.Snapshots.FailCreate = true;
        var vssEx = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest { TargetRootDirectory = env.ExternalTargetDir }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.VssFailed, vssEx.Error.Id);
        Assert.Equal(0, env.Wim.CaptureCalls);
        Assert.True(Directory.Exists(foreignPartial));

        // 2. Snapshot becomes unreadable/invalidated mid-capture -> fails with VssFailed, deletes own .partial, keeps foreignPartial
        env.Snapshots.FailCreate = false;
        env.Wim.OnDuringCapture = () => env.Inspector.SnapshotReadable = false;
        var snapGoneEx = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest { TargetRootDirectory = env.ExternalTargetDir }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.VssFailed, snapGoneEx.Error.Id);
        Assert.Single(Directory.GetDirectories(env.ExternalTargetDir, "*.partial")); // only foreignPartial remains!
        Assert.Empty(env.Repository.ScanDirectory(env.ExternalTargetDir).ValidCandidates);

        // 3. Space exhausted mid-capture (Win32 ERROR_DISK_FULL = 112) -> maps to InsufficientSpace & cleans own .partial
        env.Inspector.SnapshotReadable = true;
        env.Wim.OnDuringCapture = null;
        env.Wim.SimulatedCaptureWin32Error = 112;
        var fullEx = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest { TargetRootDirectory = env.ExternalTargetDir }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.InsufficientSpace, fullEx.Error.Id);
        Assert.Single(Directory.GetDirectories(env.ExternalTargetDir, "*.partial"));

        // 4. Cancellation mid-capture -> maps to Canceled & cleans own .partial
        env.Wim.SimulatedCaptureWin32Error = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        env.Wim.OnDuringCapture = () => cts.Cancel();
        var cancelEx = await Assert.ThrowsAsync<SysBackException>(() =>
            env.Coordinator.ExecuteAsync(new OnlineBackupRequest { TargetRootDirectory = env.ExternalTargetDir }, cancellationToken: cts.Token));
        Assert.Equal(SysBackErrorId.Canceled, cancelEx.Error.Id);
        Assert.Single(Directory.GetDirectories(env.ExternalTargetDir, "*.partial"));
        Assert.Equal(env.Sleep.AcquireCount, env.Sleep.ReleaseCount);
    }

    [Fact(Explicit = true)]
    [Trait("Category", "VmAdmin")]
    public async Task IsolatedVmAdmin_EndToEndOnlineBackup_VerifyPointInTimeApply_AndStagePreservedCopyForModeA()
    {
        var ct = TestContext.Current.CancellationToken;
        EnsureRunningInIsolatedVmAsAdmin();

        string backupStoreRoot = FindVolumeByLabel("BackupStore");
        string preservedDataRoot = FindVolumeByLabel("PreservedData");

        string pitDir = @"C:\SysBackT23Sample";
        Directory.CreateDirectory(pitDir);
        string pitFile = Path.Combine(pitDir, "pit_check.txt");
        string postOnlyFile = Path.Combine(pitDir, "created_after_vss.txt");
        if (File.Exists(postOnlyFile))
        {
            File.Delete(postOnlyFile);
        }

        const string t1Content = "T1_BEFORE_VSS_SNAPSHOT_PAYLOAD_2026\n";
        const string t2Content = "T2_MUTATED_ON_LIVE_C_AFTER_VSS_SNAPSHOT\n";
        WriteFlushedUtf8(pitFile, t1Content);

        string nativeDllPath = ResolveVssNativeDllPath();
        var wimEngine = SysBack.Windows.Imaging.WimgapiEngine.CreateDefault();
        var fileResolver = new WindowsFileIdentityResolver();
        var repository = new BackupRepository(wimEngine, fileResolver);
        var realVss = new SysBack.Windows.Snapshots.VssSnapshotProvider(
            new SysBack.Windows.Snapshots.Win32VssNativeBackend(nativeDllPath));

        // Mutate live C:\ immediately after VSS DoSnapshotSet completes, BEFORE WIM capture reads the snapshot!
        var mutatingObserverVss = new PostSnapshotMutationObserver(realVss, () =>
        {
            WriteFlushedUtf8(pitFile, t2Content);
            WriteFlushedUtf8(postOnlyFile, "POST_SNAPSHOT_ONLY\n");
        });

        var coordinator = new OnlineBackupCoordinator(
            new SysBack.Windows.Devices.WindowsDeviceEnumerator(),
            mutatingObserverVss,
            wimEngine,
            repository,
            fileResolver,
            new MutexSingleInstanceGuard(),
            new Win32ExecutionStateSleepInhibitor(),
            new FileSystemEfsScanner(),
            new WindowsSourceSystemInspector());

        string backupCatalogOnBackupDisk = Path.Combine(backupStoreRoot, "SysBack");
        string journalPath = Path.Combine(backupStoreRoot, "SysBackLogs", "t23-online-backup.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);

        using var journal = SysBack.Windows.Diagnostics.FileBackedOperationJournal.CreateWithMemoryFallback(
            journalPath,
            plan: null,
            logVolumeExtents: [new VolumeDiskExtent { DiskNumber = 1, OffsetBytes = 1048576, LengthBytes = 4096 }],
            isLogVolumeReadOnly: false);

        OnlineBackupResult result = await coordinator.ExecuteAsync(
            new OnlineBackupRequest
            {
                TargetRootDirectory = backupCatalogOnBackupDisk,
                BackupNamePrefix = "Win11CleanBase",
                IncludeEspImage = false,
                IncludeSeparateWinReImage = true
            },
            journal,
            cancellationToken: ct);

        Assert.True(File.Exists(result.WimPath));
        Assert.True(File.Exists(result.ManifestPath));
        Assert.Equal(CaptureMethod.Vss, result.Manifest.Capture.Method);
        Assert.True(result.Manifest.Images.Count >= 1);
        Assert.Equal(ImageRole.Windows, result.Manifest.Images[0].Role);

        // Live C:\ has T2 mutation
        Assert.Equal(t2Content, await File.ReadAllTextAsync(pitFile, Encoding.UTF8, ct));
        Assert.True(File.Exists(postOnlyFile));

        // 1. Full readback verification & apply onto an isolated test volume on Disk 2 (160 GiB), then wipe Disk 2 back to RAW
        string isolatedMountLetter = PrepareIsolatedTestVolumeOnBlankDisk2();
        try
        {
            string applyTemp = Path.Combine(backupStoreRoot, "T23ApplyTemp");
            Directory.CreateDirectory(applyTemp);
            try
            {
                using VerifiedBackup verified = await repository.VerifyFullAsync(result.BackupDirectoryPath, cancellationToken: ct);
                await wimEngine.ApplyImageAsync(new WimApplyRequest
                {
                    WimPath = verified.WimPath,
                    ImageIndex = 1,
                    TargetRootPath = isolatedMountLetter + @"\",
                    TemporaryPath = applyTemp
                }, cancellationToken: ct);
            }
            finally
            {
                if (Directory.Exists(applyTemp))
                {
                    Directory.Delete(applyTemp, recursive: true);
                }
            }

            // Confirm ONLY the T1 snapshot version was restored!
            string restoredPitPath = Path.Combine(isolatedMountLetter + @"\", @"SysBackT23Sample\pit_check.txt");
            string restoredPostOnlyPath = Path.Combine(isolatedMountLetter + @"\", @"SysBackT23Sample\created_after_vss.txt");
            Assert.True(File.Exists(restoredPitPath));
            Assert.Equal(t1Content, await File.ReadAllTextAsync(restoredPitPath, Encoding.UTF8, ct));
            Assert.False(File.Exists(restoredPostOnlyPath));
            Assert.True(File.Exists(Path.Combine(isolatedMountLetter + @"\", @"Windows\System32\ntoskrnl.exe")));
        }
        finally
        {
            ResetBlankDisk2ToRaw();
        }

        // 2. Copy a second verified backup pair onto System Disk 0's preserved partition (D:\SysBack\<BackupName>) for Mode A!
        string backupFolderName = Path.GetFileName(result.BackupDirectoryPath.TrimEnd('\\'));
        string modeACopyDir = Path.Combine(preservedDataRoot, "SysBack", backupFolderName);
        Directory.CreateDirectory(modeACopyDir);
        File.Copy(result.WimPath, Path.Combine(modeACopyDir, Path.GetFileName(result.WimPath)), overwrite: true);
        File.Copy(result.ManifestPath, Path.Combine(modeACopyDir, Path.GetFileName(result.ManifestPath)), overwrite: true);

        using (VerifiedBackup modeAVerified = await repository.VerifyFullAsync(modeACopyDir, cancellationToken: ct))
        {
            Assert.Equal(result.BackupId, modeAVerified.BackupIdentity.BackupId);
            Assert.Equal(result.BackupIdentity.WimSha256, modeAVerified.BackupIdentity.WimSha256);
        }

        // Leave live C:\ pit_check.txt at T2 ("after backup") so future T42/T50 restores can ALSO prove rollback from T2 -> T1!
    }

    private sealed class PostSnapshotMutationObserver(ISnapshotProvider inner, Action onSnapshotCreated) : ISnapshotProvider
    {
        public async Task<ISnapshot> CreateSnapshotAsync(SnapshotRequest request, CancellationToken cancellationToken = default)
        {
            ISnapshot snap = await inner.CreateSnapshotAsync(request, cancellationToken);
            onSnapshotCreated();
            return snap;
        }
    }

    private static void EnsureRunningInIsolatedVmAsAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            throw new InvalidOperationException("VmAdmin test requires Administrator privileges.");
        }

        using var bios = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string vendor = (bios?.GetValue("SystemManufacturer") as string) ?? string.Empty;
        string product = (bios?.GetValue("SystemProductName") as string) ?? string.Empty;
        if (!vendor.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
            !product.Contains("VMware", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Safety gate blocked VmAdmin test outside VMware guest.");
        }
    }

    private static string FindVolumeByLabel(string label)
    {
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            if (d.DriveType == DriveType.Fixed &&
                d.IsReady &&
                string.Equals(d.VolumeLabel, label, StringComparison.OrdinalIgnoreCase))
            {
                return d.RootDirectory.FullName;
            }
        }

        throw new InvalidOperationException($"Required guest volume '{label}' not found.");
    }

    private static string ResolveVssNativeDllPath()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "SysBack.Vss.Native.dll");
        if (File.Exists(local))
        {
            return local;
        }

        throw new FileNotFoundException("SysBack.Vss.Native.dll not found next to test runner.", local);
    }

    private static void WriteFlushedUtf8(string path, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static string PrepareIsolatedTestVolumeOnBlankDisk2()
    {
        string script = @"
$ErrorActionPreference = 'Stop'
$d = Get-Disk | Where-Object { $_.Size -gt 150GB } | Select-Object -First 1
if (-not $d) { throw '160 GiB isolated target disk not found' }
if ($d.PartitionStyle -ne 'RAW') { Clear-Disk -Number $d.Number -RemoveData -RemoveOEM -Confirm:$false }
Initialize-Disk -Number $d.Number -PartitionStyle GPT -Confirm:$false
$p = New-Partition -DiskNumber $d.Number -Size 60GB -AssignDriveLetter
Format-Volume -Partition $p -FileSystem NTFS -NewFileSystemLabel 'T23VerifyTarget' -Confirm:$false | Out-Null
Write-Output ""$($p.DriveLetter):""
";
        return RunPowerShellGuestOnly(script).Trim();
    }

    private static void ResetBlankDisk2ToRaw()
    {
        string script = @"
$ErrorActionPreference = 'Stop'
$d = Get-Disk | Where-Object { $_.Size -gt 150GB } | Select-Object -First 1
if ($d -and $d.PartitionStyle -ne 'RAW') {
    Clear-Disk -Number $d.Number -RemoveData -RemoveOEM -Confirm:$false
}
$after = Get-Disk -Number $d.Number
if ($after.PartitionStyle -ne 'RAW') { throw ""Disk 2 failed to return to RAW: $($after.PartitionStyle)"" }
";
        _ = RunPowerShellGuestOnly(script);
    }

    private static string RunPowerShellGuestOnly(string command)
    {
        EnsureRunningInIsolatedVmAsAdmin();
        var psi = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Guest PowerShell helper failed ({proc.ExitCode}): {stdout} {stderr}");
        }

        return stdout;
    }

    [Fact]
    public void FileSystemEfsScanner_FastEnumerableReportsProgress_SkipsRootSystemDirs_AndHonorsCancellation()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "SysBack_EfsFast_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "System Volume Information"));
            File.WriteAllText(Path.Combine(tempRoot, "System Volume Information", "skip.txt"), "skip");
            Directory.CreateDirectory(Path.Combine(tempRoot, "$Recycle.Bin"));
            File.WriteAllText(Path.Combine(tempRoot, "$Recycle.Bin", "skip2.txt"), "skip2");

            string subDir = Path.Combine(tempRoot, "NormalFolder");
            Directory.CreateDirectory(subDir);
            for (int i = 0; i < 12; i++)
            {
                File.WriteAllText(Path.Combine(subDir, $"plain-{i}.txt"), "ok");
            }

            long reportedMax = -1;
            var scanner = new FileSystemEfsScanner();
            IReadOnlyList<string> found = scanner.ScanForEncryptedFiles(
                tempRoot,
                count => reportedMax = Math.Max(reportedMax, count),
                CancellationToken.None);

            Assert.Empty(found);
            Assert.True(reportedMax >= 12);

            using var canceledCts = new CancellationTokenSource();
            canceledCts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                scanner.ScanForEncryptedFiles(tempRoot, null, canceledCts.Token));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class SimulatedBackupHarness : IDisposable
    {
        private readonly Dictionary<string, (Guid VolGuid, int DiskNumber, long Offset)> _pathIdentities = new(StringComparer.OrdinalIgnoreCase);
        private ulong _nextFileId = 100;

        public SimulatedBackupHarness(
            string targetFileSystem = "NTFS",
            long targetFreeBytes = 100L * 1024 * 1024 * 1024,
            BitLockerState sourceBitLockerState = BitLockerState.NotEncrypted)
        {
            Root = Path.Combine(Path.GetTempPath(), "SysBack_T23_" + Guid.NewGuid().ToString("N"));
            ExternalTargetDir = Path.Combine(Root, "ExternalE", "SysBack");
            SameDiskDataTargetDir = Path.Combine(Root, "SameDiskD", "SysBack");
            Directory.CreateDirectory(ExternalTargetDir);
            Directory.CreateDirectory(SameDiskDataTargetDir);

            MapDirectoryIdentity(ExternalTargetDir, ExternalBackupVolGuid, diskNumber: 1, offset: 17825792);
            MapDirectoryIdentity(SameDiskDataTargetDir, SameDiskDataVolGuid, diskNumber: 0, offset: 91000000000);

            Snapshot = BuildSnapshot(targetFileSystem, targetFreeBytes, sourceBitLockerState);
            DeviceEnumerator = new FakeDeviceEnumerator(Snapshot);
            Snapshots = new FakeSnapshotProvider();
            Wim = new FakeWimEngine();
            IdentityBackend = new FakeFileIdentityBackend(_pathIdentities, () => Interlocked.Increment(ref _nextFileId));
            FileResolver = new WindowsFileIdentityResolver(IdentityBackend);
            Repository = new BackupRepository(Wim, FileResolver);
            SingleInstance = new FakeSingleInstanceGuard();
            Sleep = new FakeSleepInhibitor();
            EfsScanner = new FakeEfsScanner();
            Inspector = new FakeSourceSystemInspector();

            Coordinator = new OnlineBackupCoordinator(
                DeviceEnumerator,
                Snapshots,
                Wim,
                Repository,
                FileResolver,
                SingleInstance,
                Sleep,
                EfsScanner,
                Inspector);
        }

        public string Root { get; }
        public string ExternalTargetDir { get; }
        public string SameDiskDataTargetDir { get; }
        public DeviceSnapshot Snapshot { get; }
        public FakeDeviceEnumerator DeviceEnumerator { get; }
        public FakeSnapshotProvider Snapshots { get; }
        public FakeWimEngine Wim { get; }
        public FakeFileIdentityBackend IdentityBackend { get; }
        public WindowsFileIdentityResolver FileResolver { get; }
        public BackupRepository Repository { get; }
        public FakeSingleInstanceGuard SingleInstance { get; }
        public FakeSleepInhibitor Sleep { get; }
        public FakeEfsScanner EfsScanner { get; }
        public FakeSourceSystemInspector Inspector { get; }
        public OnlineBackupCoordinator Coordinator { get; }

        public void MapDirectoryIdentity(string path, Guid volGuid, int diskNumber, long offset) =>
            _pathIdentities[Path.GetFullPath(path)] = (volGuid, diskNumber, offset);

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
                // Ignore cleanup issues
            }
        }

        private static DeviceSnapshot BuildSnapshot(string targetFs, long targetFreeBytes, BitLockerState srcBitLocker)
        {
            const long disk0Size = 137438953472;
            const long disk1Size = 137438953472;

            var disk0 = new DiskInfo
            {
                DiskNumber = 0,
                PartitionStyle = PartitionStyle.Gpt,
                UniqueId = "sim-disk0-nvme",
                DiskGuid = Guid.Parse("d0000000-0000-0000-0000-000000000000"),
                Model = "Virtual NVMe System",
                SizeBytes = disk0Size,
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
                Partitions =
                [
                    new PartitionInfo
                    {
                        PartitionNumber = 1,
                        TypeGuid = EspTypeGuid,
                        UniqueGuid = SourceEspGuid,
                        OffsetBytes = 1048576,
                        LengthBytes = 209715200,
                        IsReadOnly = false
                    },
                    new PartitionInfo
                    {
                        PartitionNumber = 2,
                        TypeGuid = BasicDataTypeGuid,
                        UniqueGuid = SourceWinGuid,
                        OffsetBytes = 227540992,
                        LengthBytes = 90000000000,
                        IsReadOnly = false
                    },
                    new PartitionInfo
                    {
                        PartitionNumber = 3,
                        TypeGuid = WinReTypeGuid,
                        UniqueGuid = SourceWinReGuid,
                        OffsetBytes = 90227540992,
                        LengthBytes = 738197504,
                        IsReadOnly = false
                    },
                    new PartitionInfo
                    {
                        PartitionNumber = 4,
                        TypeGuid = BasicDataTypeGuid,
                        UniqueGuid = SameDiskDataGuid,
                        OffsetBytes = 91000000000,
                        LengthBytes = 45000000000,
                        IsReadOnly = false
                    }
                ]
            };

            var disk1 = new DiskInfo
            {
                DiskNumber = 1,
                PartitionStyle = PartitionStyle.Gpt,
                UniqueId = "sim-disk1-nvme",
                DiskGuid = Guid.Parse("d1000000-0000-0000-0000-000000000000"),
                Model = "Virtual NVMe Backup",
                SizeBytes = disk1Size,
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
                    new PartitionInfo
                    {
                        PartitionNumber = 1,
                        TypeGuid = BasicDataTypeGuid,
                        UniqueGuid = ExternalBackupPartGuid,
                        OffsetBytes = 17825792,
                        LengthBytes = 137000000000,
                        IsReadOnly = false
                    }
                ]
            };

            VolumeInfo[] volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = SourceEspVolGuid,
                    VolumePath = $@"\\?\Volume{{{SourceEspVolGuid}}}\",
                    DriveLetter = null,
                    MountPoints = [],
                    FileSystem = "FAT32",
                    SizeBytes = 209715200,
                    FreeBytes = 170000000,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 209715200 }]
                },
                new VolumeInfo
                {
                    VolumeGuid = SourceWinVolGuid,
                    VolumePath = $@"\\?\Volume{{{SourceWinVolGuid}}}\",
                    DriveLetter = 'C',
                    MountPoints = [@"C:\"],
                    FileSystem = "NTFS",
                    SizeBytes = 90000000000,
                    FreeBytes = 72000000000, // 18 GB used
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = srcBitLocker,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 2, OffsetBytes = 227540992, LengthBytes = 90000000000 }]
                },
                new VolumeInfo
                {
                    VolumeGuid = SourceWinReVolGuid,
                    VolumePath = $@"\\?\Volume{{{SourceWinReVolGuid}}}\",
                    DriveLetter = null,
                    MountPoints = [],
                    FileSystem = "NTFS",
                    SizeBytes = 738197504,
                    FreeBytes = 180000000, // ~558 MB used
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = 90227540992, LengthBytes = 738197504 }]
                },
                new VolumeInfo
                {
                    VolumeGuid = SameDiskDataVolGuid,
                    VolumePath = $@"\\?\Volume{{{SameDiskDataVolGuid}}}\",
                    DriveLetter = 'D',
                    MountPoints = [@"D:\"],
                    FileSystem = "NTFS",
                    SizeBytes = 45000000000,
                    FreeBytes = 40000000000,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 4, OffsetBytes = 91000000000, LengthBytes = 45000000000 }]
                },
                new VolumeInfo
                {
                    VolumeGuid = ExternalBackupVolGuid,
                    VolumePath = $@"\\?\Volume{{{ExternalBackupVolGuid}}}\",
                    DriveLetter = 'E',
                    MountPoints = [@"E:\"],
                    FileSystem = targetFs,
                    SizeBytes = 137000000000,
                    FreeBytes = targetFreeBytes,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 17825792, LengthBytes = 137000000000 }]
                }
            ];

            return new DeviceSnapshot
            {
                EnumerationId = Guid.NewGuid(),
                EnumeratedUtc = DateTimeOffset.UtcNow,
                Disks = [disk0, disk1],
                Volumes = volumes
            };
        }
    }

    private sealed class FakeDeviceEnumerator(DeviceSnapshot snapshot) : IDeviceEnumerator
    {
        public DeviceSnapshot Enumerate(CancellationToken cancellationToken = default) => snapshot;
    }

    private sealed class FakeSingleInstanceGuard : ISingleInstanceGuard
    {
        public bool CanAcquire { get; set; } = true;
        public IDisposable? TryAcquire() => CanAcquire ? new DummyLease() : null;
        private sealed class DummyLease : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeSleepInhibitor : ISleepInhibitor
    {
        public int AcquireCount { get; private set; }
        public int ReleaseCount { get; private set; }
        public IDisposable AcquirePreventSleep()
        {
            AcquireCount++;
            return new Lease(() => ReleaseCount++);
        }
        private sealed class Lease(Action onDispose) : IDisposable { public void Dispose() => onDispose(); }
    }

    private sealed class FakeEfsScanner : IEfsScanner
    {
        public List<string> SimulatedEncryptedFiles { get; } = [];
        public IReadOnlyList<string> ScanForEncryptedFiles(string rootPath, CancellationToken cancellationToken = default) =>
            SimulatedEncryptedFiles;
    }

    private sealed class FakeSourceSystemInspector : ISourceSystemInspector
    {
        public bool SnapshotReadable { get; set; } = true;
        public string ActiveWindowsRootPath => @"C:\";
        public SourceOsMetadata InspectSourceOs(string readableWindowsRootPath, string? readableSeparateWinReRootPath) =>
            new("Windows 11", "26100.1", "Professional", "x64", FirmwareMode.Uefi, "C:", null, 524288000);
        public bool IsSnapshotPathReadable(string snapshotRootPath) => SnapshotReadable;
    }

    private sealed class FakeSnapshotProvider : ISnapshotProvider
    {
        public int CreateCalls { get; private set; }
        public bool FailCreate { get; set; }

        public Task<ISnapshot> CreateSnapshotAsync(SnapshotRequest request, CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            if (FailCreate)
            {
                throw new SysBackException(new SysBackError { Id = SysBackErrorId.VssFailed, Phase = OperationPhase.Failed, Detail = "Simulated VSS writer failure." });
            }

            return Task.FromResult<ISnapshot>(new FakeSnapshot());
        }

        private sealed class FakeSnapshot : ISnapshot
        {
            public string DevicePath => @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1\";
            public Guid SnapshotId { get; } = Guid.NewGuid();
            public DateTimeOffset CreatedUtc { get; } = DateTimeOffset.UtcNow;
            public Task<IReadOnlyList<VssWriterStatus>> CompleteAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<VssWriterStatus>>([new VssWriterStatus { WriterName = "System Writer", State = "Stable" }]);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeWimEngine : IWimEngine
    {
        private readonly Dictionary<string, List<WimImageInfo>> _wims = new(StringComparer.OrdinalIgnoreCase);
        private WimCompression _lastCompression = WimCompression.Xpress;
        public int CaptureCalls { get; private set; }
        public int SimulatedCaptureWin32Error { get; set; }
        public Action? OnDuringCapture { get; set; }

        public async Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            _lastCompression = request.Compression;
            OnDuringCapture?.Invoke();
            if (cancellationToken.IsCancellationRequested)
            {
                throw new SysBackException(new SysBackError { Id = SysBackErrorId.Canceled, Phase = OperationPhase.Canceled });
            }

            if (SimulatedCaptureWin32Error != 0)
            {
                throw new SysBackException(new SysBackError { Id = SysBackErrorId.WimFailed, NativeErrorCode = SimulatedCaptureWin32Error, Phase = OperationPhase.Failed });
            }

            byte[] wimBytes = new byte[16384];
            "MSWIM\0\0\0"u8.CopyTo(wimBytes);
            RandomNumberGenerator.Fill(wimBytes.AsSpan(8));
            await File.WriteAllBytesAsync(request.WimPath, wimBytes, cancellationToken);

            var img = new WimImageInfo
            {
                Index = 1,
                BackupId = request.BackupId,
                Role = request.Role,
                Name = $"SysBack-{request.Role}",
                FileCount = 1200,
                UncompressedSizeBytes = 19000000000
            };
            _wims[Path.GetFullPath(request.WimPath)] = [img];
            return img;
        }

        public async Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            string full = Path.GetFullPath(request.WimPath);
            List<WimImageInfo> list = _wims[full];
            int idx = list.Count + 1;
            byte[] extra = RandomNumberGenerator.GetBytes(4096);
            await using (var fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                await fs.WriteAsync(extra, cancellationToken);
            }

            var img = new WimImageInfo
            {
                Index = idx,
                BackupId = request.BackupId,
                Role = request.Role,
                Name = $"SysBack-{request.Role}",
                FileCount = 5,
                UncompressedSizeBytes = 580000000
            };
            list.Add(img);
            return img;
        }

        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default)
        {
            string full = Path.GetFullPath(wimPath);
            if (!_wims.TryGetValue(full, out List<WimImageInfo>? images))
            {
                // Find by file size / moved directory in tests
                images = _wims.Values.Last();
            }

            return Task.FromResult(new WimInfo
            {
                WimPath = full,
                FileSizeBytes = new FileInfo(full).Length,
                Compression = _lastCompression,
                Images = images.ToArray()
            });
        }

        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeFileIdentityBackend(
        Dictionary<string, (Guid VolGuid, int DiskNumber, long Offset)> pathMap,
        Func<ulong> idAllocator) : IFileIdentityBackend
    {
        private readonly Dictionary<IntPtr, string> _handlePaths = [];
        private readonly Dictionary<string, ulong> _fileIds = new(StringComparer.OrdinalIgnoreCase);

        public SafeFileHandle OpenReadHandle(string path, bool openReparsePoint)
        {
            string full = Path.GetFullPath(path);
            SafeFileHandle realHandle;
            if (Directory.Exists(full))
            {
                // Open directory with FILE_FLAG_BACKUP_SEMANTICS via CreateFileW
                realHandle = OpenDirForTest(full);
            }
            else
            {
                var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                realHandle = fs.SafeFileHandle;
            }

            lock (_handlePaths)
            {
                _handlePaths[realHandle.DangerousGetHandle()] = full;
                if (!_fileIds.ContainsKey(full))
                {
                    _fileIds[full] = idAllocator();
                }
            }

            return realHandle;
        }

        public FileIdentityInfo ResolveFromHandle(SafeFileHandle handle)
        {
            string full;
            ulong fid;
            lock (_handlePaths)
            {
                full = _handlePaths[handle.DangerousGetHandle()];
                fid = _fileIds[full];
            }

            var (volGuid, diskNum, offset) = LookupVolume(full);
            long size = File.Exists(full) ? new FileInfo(full).Length : 0;
            FileAttributes attrs = File.Exists(full) ? File.GetAttributes(full) : Directory.Exists(full) ? FileAttributes.Directory : FileAttributes.Normal;

            return new FileIdentityInfo
            {
                FinalDosPath = @"\\?\" + full,
                FinalVolumeGuidPath = $@"\\?\Volume{{{volGuid}}}\{Path.GetFileName(full)}",
                VolumeGuidRootPath = $@"\\?\Volume{{{volGuid}}}\",
                VolumeGuid = volGuid,
                VolumeSerialNumber = (ulong)volGuid.GetHashCode(),
                FileIdLow = fid,
                FileIdHigh = 0,
                FileSizeBytes = size,
                Attributes = attrs,
                IsRemoteOrNetwork = false,
                DiskExtents = [new VolumeDiskExtent { DiskNumber = diskNum, OffsetBytes = offset, LengthBytes = 40000000000 }]
            };
        }

        private (Guid VolGuid, int DiskNumber, long Offset) LookupVolume(string fullPath)
        {
            string? bestKey = null;
            foreach (string key in pathMap.Keys)
            {
                if (fullPath.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                    fullPath.StartsWith(key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    if (bestKey is null || key.Length > bestKey.Length)
                    {
                        bestKey = key;
                    }
                }
            }

            return bestKey is not null ? pathMap[bestKey] : (ExternalBackupVolGuid, 1, 17825792);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        private static SafeFileHandle OpenDirForTest(string dir) =>
            CreateFileW(dir, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
    }
}
