using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Backups;
using SysBack.Windows.Boot;
using SysBack.Windows.Files;
using SysBack.Windows.Restore;
using Xunit;

namespace SysBack.Windows.Tests.Restore;

public sealed class RestoreCoordinatorTests : IDisposable
{
    private readonly string _sandboxRoot;

    public RestoreCoordinatorTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), "SysBackT42Tests_" + Guid.NewGuid().ToString("N")[..10]);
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
    public async Task ModeA_WhenEspArchiveFails_TargetDiskReceivesZeroDestructiveCalls()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using VerifiedBackup verified = CreateRealHandleLockedVerifiedBackup(
            "modeA_esp_fail",
            includeEspImage: false,
            winReMode: WinReKind.Absent);

        (DeviceSnapshot snap, OperationPlan plan, Confirmation confirm) = BuildModeAScenario(verified);
        var storageExec = new RecordingStorageExecutor();
        var wimEngine = new FakeRestoreWimEngine();

        // Point existing ESP mount to a non-existent directory so EspArchiver fails before storage execution!
        var volumeBinder = new FakeRestoreVolumeBinder(_sandboxRoot)
        {
            MissingPreWriteEspDirectory = true
        };

        var coordinator = CreateCoordinator(storageExec, wimEngine, volumeBinder);
        string workspaceDir = Path.Combine(_sandboxRoot, "out-of-scope-work");
        var journal = new InMemoryOperationJournal();

        RestoreExecutionException ex = await Assert.ThrowsAsync<RestoreExecutionException>(() =>
            coordinator.ExecuteRestoreAsync(new RestoreExecutionRequest
            {
                VerifiedBackup = verified,
                Plan = plan,
                Confirmation = confirm,
                ConfirmedSnapshot = snap,
                OutOfScopeWorkspaceDirectory = workspaceDir
            }, journal, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.BootRepairRequired, ex.Error.Id);
        Assert.Empty(ex.ModifiedScopeDescriptions);
        Assert.Equal(0, storageExec.ExecuteCallCount);
        Assert.Empty(wimEngine.AppliedRequests);
    }

    [Fact]
    public async Task ModeA_FullPipeline_ArchivesEspFirst_AppliesWindows_VerifiesJunctions_DeploysPostRestore_AndReachesAwaitingFirstBoot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using VerifiedBackup verified = CreateRealHandleLockedVerifiedBackup(
            "modeA_ok",
            includeEspImage: false,
            winReMode: WinReKind.Absent);

        (DeviceSnapshot snap, OperationPlan plan, Confirmation confirm) = BuildModeAScenario(verified);
        var timeline = new List<string>();
        var storageExec = new RecordingStorageExecutor(timeline);
        var wimEngine = new FakeRestoreWimEngine(timeline);
        var volumeBinder = new FakeRestoreVolumeBinder(_sandboxRoot, timeline);

        string postRestoreSrc = Path.Combine(_sandboxRoot, "post-restore-src");
        Directory.CreateDirectory(postRestoreSrc);
        File.WriteAllText(Path.Combine(postRestoreSrc, "SysBack.App.exe"), "FAKE_POST_RESTORE_BINARY");

        var coordinator = CreateCoordinator(storageExec, wimEngine, volumeBinder);
        var journal = new InMemoryOperationJournal();

        RestoreExecutionResult result = await coordinator.ExecuteRestoreAsync(new RestoreExecutionRequest
        {
            VerifiedBackup = verified,
            Plan = plan,
            Confirmation = confirm,
            ConfirmedSnapshot = snap,
            OutOfScopeWorkspaceDirectory = Path.Combine(_sandboxRoot, "workspace-a"),
            PostRestoreSourceDirectory = postRestoreSrc
        }, journal, cancellationToken: ct);

        Assert.Equal(OperationPhase.AwaitingFirstBoot, result.FinalPhase);
        Assert.NotNull(result.EspArchive);
        Assert.True(result.PostRestoreDeployed);
        Assert.Null(result.PostRestoreDeploymentWarning);

        // Order check: ESP archive MUST occur strictly before storage format and before WIM apply!
        int archiveIdx = timeline.IndexOf("mount-prewrite-esp");
        int storageIdx = timeline.IndexOf("storage-execute");
        int applyIdx = timeline.IndexOf("wim-apply:1");
        Assert.True(archiveIdx >= 0 && archiveIdx < storageIdx && storageIdx < applyIdx);

        // Verify PostRestore files & Public Desktop entry were written offline into restored Windows root
        string winRoot = volumeBinder.WindowsMountRoot;
        Assert.True(File.Exists(Path.Combine(winRoot, @"ProgramData\SysBack\PostRestore\SysBack.App.exe")));
        Assert.True(File.Exists(Path.Combine(winRoot, @"ProgramData\SysBack\PostRestore\post-restore-context.json")));
        Assert.True(File.Exists(Path.Combine(winRoot, @"Users\Public\Desktop\SysBack 恢复后检查.cmd")));
    }

    [Fact]
    public async Task ModeB_AppliesWinReByActualRoleIndex3_FixesMountedDevices_AndHandlesMissingPostRestoreAsNonFatalWarning()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // Image 1 = windows, Image 2 = esp, Image 3 = winre -> coordinator MUST apply index 1 and index 3 (NOT index 2!)
        using VerifiedBackup verified = CreateRealHandleLockedVerifiedBackup(
            "modeB_role_index3",
            includeEspImage: true,
            winReMode: WinReKind.SeparateImage);

        (DeviceSnapshot snap, OperationPlan plan, Confirmation confirm) = BuildModeBScenario(verified, includeWinRe: true);
        var storageExec = new RecordingStorageExecutor();
        var wimEngine = new FakeRestoreWimEngine();
        var volumeBinder = new FakeRestoreVolumeBinder(_sandboxRoot);
        var coordinator = CreateCoordinator(storageExec, wimEngine, volumeBinder, simulateReagentcExit1287: true);
        var journal = new InMemoryOperationJournal();

        RestoreExecutionResult result = await coordinator.ExecuteRestoreAsync(new RestoreExecutionRequest
        {
            VerifiedBackup = verified,
            Plan = plan,
            Confirmation = confirm,
            ConfirmedSnapshot = snap,
            OutOfScopeWorkspaceDirectory = Path.Combine(_sandboxRoot, "workspace-b"),
            PostRestoreSourceDirectory = Path.Combine(_sandboxRoot, "missing-postrestore-dir")
        }, journal, cancellationToken: ct);

        Assert.Equal(OperationPhase.AwaitingFirstBoot, result.FinalPhase);
        Assert.Equal(WinReProvisioningState.PendingEnable, result.WinReResult.State);
        Assert.Equal([1, 3], wimEngine.AppliedRequests.Select(r => r.ImageIndex).ToArray());

        // Missing PostRestore source must NOT fail OS restore; it returns a clear warning & manual steps!
        Assert.False(result.PostRestoreDeployed);
        Assert.False(string.IsNullOrWhiteSpace(result.PostRestoreDeploymentWarning));
        Assert.NotEmpty(result.PostRestoreManualSteps);
    }

    [Fact]
    public async Task MidRestoreWimOrPeJunctionFailure_NeverAutoRetries_AndRecordsInterruptedScopeForNextPeSession()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using VerifiedBackup verified = CreateRealHandleLockedVerifiedBackup(
            "modeB_wim_fail",
            includeEspImage: false,
            winReMode: WinReKind.Absent);

        (DeviceSnapshot snap, OperationPlan plan, Confirmation confirm) = BuildModeBScenario(verified, includeWinRe: false);
        var storageExec = new RecordingStorageExecutor();
        var wimEngine = new FakeRestoreWimEngine
        {
            FailOnApplyWindows = true
        };
        var volumeBinder = new FakeRestoreVolumeBinder(_sandboxRoot);
        var coordinator = CreateCoordinator(storageExec, wimEngine, volumeBinder);
        var journal = new InMemoryOperationJournal();

        RestoreExecutionException ex = await Assert.ThrowsAsync<RestoreExecutionException>(() =>
            coordinator.ExecuteRestoreAsync(new RestoreExecutionRequest
            {
                VerifiedBackup = verified,
                Plan = plan,
                Confirmation = confirm,
                ConfirmedSnapshot = snap,
                OutOfScopeWorkspaceDirectory = Path.Combine(_sandboxRoot, "workspace-fail")
            }, journal, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.WimFailed, ex.Error.Id);
        // Must NEVER auto-retry WIM apply!
        Assert.Equal(1, wimEngine.ApplyAttemptCount);
        Assert.NotEmpty(ex.ModifiedScopeDescriptions);

        InterruptedRestoreRecord? interrupted = RestoreJournalRecoveryInspector.TryInspectLastInterruptedRestore(journal.GetEntriesSnapshot());
        Assert.NotNull(interrupted);
        Assert.Equal(OperationKind.RestoreModeB, interrupted!.TaskKind);
        Assert.Equal("apply-windows-image", interrupted.FailedOrLastStepKey);
        Assert.NotEmpty(interrupted.ModifiedScopeDescriptions);
    }

    [Fact]
    public void RepairSystemCompatibilityJunctionsBestEffort_RewritesLeakedDriveLetterOnDocumentsAndSettingsToExpectedDrive()
    {
        string simWinRoot = Path.Combine(_sandboxRoot, "junction-fix-win");
        Directory.CreateDirectory(Path.Combine(simWinRoot, "Users"));
        string docsAndSettings = Path.Combine(simWinRoot, "Documents and Settings");

        // Simulate a system where 'Documents and Settings' pointed to W:\Users or D:\Users (from PE install or temporary mount)
        CreateTestNtfsJunction(docsAndSettings, @"\??\W:\Users", @"W:\Users");

        int repaired = RestoreCoordinator.RepairSystemCompatibilityJunctionsBestEffort(simWinRoot, 'C');
        Assert.Equal(1, repaired);

        string? actualLinkTarget = new DirectoryInfo(docsAndSettings).LinkTarget;
        Assert.Equal(@"C:\Users", actualLinkTarget, ignoreCase: true);

        // Second run is idempotent (0 changes needed)
        Assert.Equal(0, RestoreCoordinator.RepairSystemCompatibilityJunctionsBestEffort(simWinRoot, 'C'));

        // Clean up junction safely without recursing into target
        Directory.Delete(docsAndSettings, recursive: false);
    }

    private static void CreateTestNtfsJunction(string dir, string substituteName, string printName)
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

        using var h = CreateJunctionFileW(dir, 0x40000000u, 7u, IntPtr.Zero, 3u, 0x02200000u, IntPtr.Zero);
        if (h.IsInvalid || !JunctionDeviceIoControl(h, 0x000900A4u, buf, buf.Length, null, 0, out _, IntPtr.Zero))
        {
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateJunctionFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool JunctionDeviceIoControl(
        Microsoft.Win32.SafeHandles.SafeFileHandle hDevice, uint dwIoControlCode, byte[]? lpInBuffer, int nInBufferSize, byte[]? lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    private RestoreCoordinator CreateCoordinator(
        IStorageExecutor storageExecutor,
        IWimEngine wimEngine,
        FakeRestoreVolumeBinder volumeBinder,
        bool simulateReagentcExit1287 = false)
    {
        var fakeHive = new InMemoryRestoreHiveBackend();
        var fakeProc = new FakeBootProcessRunner(volumeBinder, simulateReagentcExit1287);

        return new RestoreCoordinator(
            storageExecutor,
            wimEngine,
            volumeBinder,
            new EspArchiver(),
            new OfflineMountedDevicesService(fakeHive),
            new UefiBootService(fakeProc, fakeHive),
            new WinReConfigurationService(fakeProc));
    }

    private VerifiedBackup CreateRealHandleLockedVerifiedBackup(
        string folderName,
        bool includeEspImage,
        WinReKind winReMode)
    {
        string dir = Path.Combine(_sandboxRoot, "backups", folderName);
        Directory.CreateDirectory(dir);

        string wimPath = Path.Combine(dir, $"{folderName}.wim");
        string jsonPath = Path.Combine(dir, $"{folderName}.json");

        byte[] wimContent = RandomNumberGenerator.GetBytes(8192);
        "MSWIM\0\0\0"u8.CopyTo(wimContent);
        File.WriteAllBytes(wimPath, wimContent);
        string wimSha = Convert.ToHexString(SHA256.HashData(wimContent)).ToLowerInvariant();

        Guid backupId = Guid.NewGuid();
        Guid srcWinGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid srcEspGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid srcReGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");

        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;

        var images = new List<ManifestImage>
        {
            new()
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = 1200,
                ExpandedSizeUpperBoundBytes = 25 * gib,
                SourceUsedBytes = 22 * gib,
                SourcePartitionGuid = srcWinGuid
            }
        };

        var capSources = new List<ImageCaptureSource>
        {
            new() { Index = 1, Source = "vss-snapshot", CapturedUtc = DateTimeOffset.UtcNow }
        };

        int nextIdx = 2;
        if (includeEspImage)
        {
            images.Add(new ManifestImage
            {
                Index = nextIdx,
                Role = ImageRole.Esp,
                FileCount = 140,
                ExpandedSizeUpperBoundBytes = 35 * mib,
                SourceUsedBytes = 35 * mib,
                SourcePartitionGuid = srcEspGuid
            });
            capSources.Add(new ImageCaptureSource { Index = nextIdx, Source = "live-volume", CapturedUtc = DateTimeOffset.UtcNow });
            nextIdx++;
        }

        int? winReImgIdx = null;
        if (winReMode == WinReKind.SeparateImage)
        {
            winReImgIdx = nextIdx;
            images.Add(new ManifestImage
            {
                Index = nextIdx,
                Role = ImageRole.WinRe,
                FileCount = 12,
                ExpandedSizeUpperBoundBytes = 550 * mib,
                SourceUsedBytes = 550 * mib,
                SourcePartitionGuid = srcReGuid
            });
            capSources.Add(new ImageCaptureSource { Index = nextIdx, Source = "live-volume", CapturedUtc = DateTimeOffset.UtcNow });
        }

        var manifest = new BackupManifest
        {
            SchemaVersion = 1,
            MinReaderVersion = 1,
            BackupId = backupId,
            CreatedUtc = DateTimeOffset.UtcNow,
            ProducerVersion = "1.0.0",
            Source = new BackupSource
            {
                WindowsVersion = "10.0.26100",
                WindowsBuild = "26100.1742",
                Architecture = "x64",
                Edition = "Professional",
                FirmwareMode = FirmwareMode.Uefi,
                SourceDiskSizeBytes = 128 * gib,
                LogicalSectorSize = 512,
                PhysicalSectorSize = 4096,
                WindowsDriveLetter = "C:",
                Partitions =
                [
                    new SourcePartition { TypeGuid = LayoutConstants.GptEspTypeGuid, UniqueGuid = srcEspGuid, OffsetBytes = 1 * mib, LengthBytes = 100 * mib, Role = SourcePartitionRole.Esp },
                    new SourcePartition { TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = srcWinGuid, OffsetBytes = 120 * mib, LengthBytes = 80 * gib, Role = SourcePartitionRole.Windows },
                    new SourcePartition { TypeGuid = LayoutConstants.GptWinReTypeGuid, UniqueGuid = srcReGuid, OffsetBytes = 81 * gib, LengthBytes = 900 * mib, Role = SourcePartitionRole.WinRe }
                ]
            },
            Capture = new BackupCapture
            {
                Method = CaptureMethod.Vss,
                CapturedUtc = DateTimeOffset.UtcNow,
                ExclusionPolicyVersion = 1,
                SourceEncryption = SourceEncryptionState.NotEncrypted,
                VssWriters = [new VssWriterStatus { WriterName = "System Writer", State = "Stable" }],
                ImageSources = capSources
            },
            Images = images,
            WinRe = new WinReManifest
            {
                Kind = winReMode,
                ImageIndex = winReMode == WinReKind.Absent ? null : (winReImgIdx ?? 1),
                ArchivePath = winReMode == WinReKind.SeparateImage ? "Recovery/WindowsRE/winre.wim" : (winReMode == WinReKind.WindowsImage ? "Windows/System32/Recovery/Winre.wim" : null),
                WimSizeBytes = winReMode == WinReKind.Absent ? null : 540 * mib
            },
            Wim = new WimManifest
            {
                FileSizeBytes = wimContent.Length,
                Compression = WimCompression.Lzx,
                Sha256 = wimSha
            }
        };

        string jsonText = BackupManifestSerializer.Serialize(manifest);
        File.WriteAllText(jsonPath, jsonText, new UTF8Encoding(false));

        var fakeWimReader = new FakeMetadataWimEngine(backupId, images);
        var repo = new BackupRepository(fakeWimReader, new WindowsFileIdentityResolver());
        return repo.VerifyFullAsync(dir).GetAwaiter().GetResult();
    }

    private static (DeviceSnapshot Snapshot, OperationPlan Plan, Confirmation Confirmation) BuildModeAScenario(VerifiedBackup verified)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        Guid disk0Guid = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
        Guid espGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid winGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid dataGuid = Guid.Parse("44444444-4444-4444-4444-444444444444");
        Guid optGuid = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var snap = new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 0,
                    UniqueId = "NVME-DISK0-AAA",
                    DiskGuid = disk0Guid,
                    Model = "Target System NVMe",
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
                        new PartitionInfo { PartitionNumber = 2, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = winGuid, OffsetBytes = 120 * mib, LengthBytes = 80 * gib, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 3, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = dataGuid, OffsetBytes = 81 * gib, LengthBytes = 45 * gib, IsReadOnly = false }
                    ]
                }
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = espGuid,
                    VolumePath = $@"\\?\Volume{{{espGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "FAT32",
                    SizeBytes = 100 * mib,
                    FreeBytes = 70 * mib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 100 * mib }]
                },
                new VolumeInfo
                {
                    VolumeGuid = winGuid,
                    VolumePath = $@"\\?\Volume{{{winGuid:D}}}\",
                    DriveLetter = 'C',
                    MountPoints = [@"C:\"],
                    FileSystem = "NTFS",
                    SizeBytes = 80 * gib,
                    FreeBytes = 50 * gib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 2, OffsetBytes = 120 * mib, LengthBytes = 80 * gib }]
                },
                new VolumeInfo
                {
                    VolumeGuid = dataGuid,
                    VolumePath = $@"\\?\Volume{{{dataGuid:D}}}\",
                    DriveLetter = 'D',
                    MountPoints = [@"D:\"],
                    FileSystem = "NTFS",
                    SizeBytes = 45 * gib,
                    FreeBytes = 25 * gib,
                    IsReadOnly = false,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 3, OffsetBytes = 81 * gib, LengthBytes = 45 * gib }]
                },
                new VolumeInfo
                {
                    VolumeGuid = optGuid,
                    VolumePath = $@"\\?\Volume{{{optGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "UDF",
                    IsReadOnly = true,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = []
                }
            ]
        };

        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 0,
            VolumeRange = new ByteRange(81 * gib, 45 * gib),
            BackupId = verified.Manifest.BackupId
        };

        PlanningEvaluationResult<OperationPlan> planEval = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
        {
            Snapshot = snap,
            BootSource = BootSourceResolution.UniqueOpticalDrive(optGuid),
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 0,
            TargetWindowsPartitionGuid = winGuid,
            TargetEspPartitionGuid = espGuid,
            ReusedEspRequest = new ReusedEspRequest
            {
                LogicalSectorSize = 512,
                ClusterSizeBytes = 1024,
                AvailableFreeBytes = 70 * mib,
                IsFileSystemHealthy = true,
                IncomingBootFileSizes = [20 * mib, 10 * mib]
            },
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 25 * gib,
                SourceUsedBytes = 22 * gib
            },
            EspArchiveDestinationDiskNumber = 0,
            EspArchiveDestinationRange = new ByteRange(81 * gib, 45 * gib)
        });

        Assert.True(planEval.IsSuccess, planEval.Error?.Detail);
        Confirmation confirm = ConfirmationManager.CreateConfirmation(
            planEval.Value!,
            snap,
            new ConfirmedSourceIdentity.Backup(verified.BackupIdentity));

        return (snap, planEval.Value!, confirm);
    }

    private static (DeviceSnapshot Snapshot, OperationPlan Plan, Confirmation Confirmation) BuildModeBScenario(
        VerifiedBackup verified,
        bool includeWinRe)
    {
        const long gib = 1024L * 1024 * 1024;
        const long mib = 1024L * 1024;
        Guid optGuid = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var snap = new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 1,
                    UniqueId = "NVME-BACKUP-111",
                    DiskGuid = Guid.Parse("bbbbbbbb-1111-1111-1111-111111111111"),
                    Model = "Backup Disk",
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
                    Partitions = [new PartitionInfo { PartitionNumber = 1, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, UniqueGuid = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222"), OffsetBytes = 1 * mib, LengthBytes = 127 * gib, IsReadOnly = false }]
                },
                new DiskInfo
                {
                    DiskNumber = 2,
                    UniqueId = "NVME-TARGET-222",
                    Model = "Blank Target NVMe",
                    PartitionStyle = PartitionStyle.Unknown,
                    SizeBytes = 160 * gib,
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
                }
            ],
            Volumes =
            [
                new VolumeInfo
                {
                    VolumeGuid = optGuid,
                    VolumePath = $@"\\?\Volume{{{optGuid:D}}}\",
                    MountPoints = [],
                    FileSystem = "UDF",
                    IsReadOnly = true,
                    IsOffline = false,
                    BitLockerState = BitLockerState.NotEncrypted,
                    DiskExtents = []
                }
            ]
        };

        var backupLoc = new DetectedBackupLocation
        {
            DiskNumber = 1,
            VolumeRange = new ByteRange(1 * mib, 127 * gib),
            BackupId = verified.Manifest.BackupId
        };

        PlanningEvaluationResult<OperationPlan> planEval = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snap,
            BootSource = BootSourceResolution.UniqueOpticalDrive(optGuid),
            ActiveBackupLocation = backupLoc,
            AllDetectedBackups = [backupLoc],
            TargetDiskNumber = 2,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 25 * gib,
                SourceUsedBytes = 22 * gib
            },
            WinReContentSizeBytes = includeWinRe ? 550 * mib : null
        });

        Assert.True(planEval.IsSuccess, planEval.Error?.Detail);
        Confirmation confirm = ConfirmationManager.CreateConfirmation(
            planEval.Value!,
            snap,
            new ConfirmedSourceIdentity.Backup(verified.BackupIdentity));

        return (snap, planEval.Value!, confirm);
    }

    private sealed class RecordingStorageExecutor(List<string>? timeline = null) : IStorageExecutor
    {
        public int ExecuteCallCount { get; private set; }

        public Task ExecuteAsync(OperationPlan plan, Confirmation confirmation, IProgress<StorageExecutionProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ExecuteCallCount++;
            timeline?.Add("storage-execute");
            foreach (PlanStep s in plan.Steps.Take(3))
            {
                progress?.Report(new StorageExecutionProgress { StepOrder = s.Order, StepKey = s.StepKey, State = StorageStepState.Completed, Fraction = 1.0 });
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeRestoreWimEngine(List<string>? timeline = null) : IWimEngine
    {
        public List<WimApplyRequest> AppliedRequests { get; } = [];

        public int ApplyAttemptCount { get; private set; }

        public bool FailOnApplyWindows { get; init; }

        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ApplyAttemptCount++;
            timeline?.Add($"wim-apply:{request.ImageIndex}");
            if (FailOnApplyWindows && request.ImageIndex == 1)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.WimFailed,
                    Phase = OperationPhase.PartitionsReady,
                    Detail = "Simulated WIM apply I/O failure."
                });
            }

            AppliedRequests.Add(request);

            if (request.ImageIndex == 1)
            {
                Directory.CreateDirectory(Path.Combine(request.TargetRootPath, @"Windows\System32\config"));
                Directory.CreateDirectory(Path.Combine(request.TargetRootPath, @"Windows\System32\Recovery"));
                Directory.CreateDirectory(Path.Combine(request.TargetRootPath, @"Users\Public\Desktop"));
                Directory.CreateDirectory(Path.Combine(request.TargetRootPath, "ProgramData"));
                File.WriteAllText(Path.Combine(request.TargetRootPath, @"Windows\System32\winload.efi"), "FAKE_WINLOAD_EFI");
                File.WriteAllText(Path.Combine(request.TargetRootPath, @"Windows\System32\reagentc.exe"), "FAKE_REAGENTC");
                File.WriteAllText(Path.Combine(request.TargetRootPath, @"Windows\System32\config\SYSTEM"), "FAKE_SYSTEM_HIVE");
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(request.TargetRootPath, @"Recovery\WindowsRE"));
                File.WriteAllText(Path.Combine(request.TargetRootPath, @"Recovery\WindowsRE\winre.wim"), "FAKE_WINRE_WIM");
            }

            progress?.Report(new WimProgress { Operation = WimOperation.Apply, Percent = 100 });
            return Task.CompletedTask;
        }

        public Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeMetadataWimEngine(Guid backupId, IReadOnlyList<ManifestImage> images) : IWimEngine
    {
        public Task<WimInfo> ReadInfoAsync(string wimPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WimInfo
            {
                WimPath = wimPath,
                FileSizeBytes = new FileInfo(wimPath).Length,
                Compression = WimCompression.Lzx,
                Images = images.Select(i => new WimImageInfo
                {
                    Index = i.Index,
                    Role = i.Role,
                    BackupId = backupId,
                    FileCount = i.FileCount,
                    UncompressedSizeBytes = i.ExpandedSizeUpperBoundBytes
                }).ToArray()
            });

        public Task<WimImageInfo> CaptureImageAsync(WimCaptureRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<WimImageInfo> AppendImageAsync(WimAppendRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ApplyImageAsync(WimApplyRequest request, IProgress<WimProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeRestoreVolumeBinder : IRestoreTargetVolumeBinder
    {
        private readonly string _root;
        private readonly List<string>? _timeline;

        public FakeRestoreVolumeBinder(string root, List<string>? timeline = null)
        {
            _root = root;
            _timeline = timeline;
            PreWriteEspRoot = Path.Combine(root, "sim-esp-pre");
            EspMountRoot = Path.Combine(root, "sim-esp-post");
            WindowsMountRoot = Path.Combine(root, "sim-win-post");
            WinReMountRoot = Path.Combine(root, "sim-winre-post");

            Directory.CreateDirectory(Path.Combine(PreWriteEspRoot, @"EFI\Microsoft\Boot"));
            File.WriteAllText(Path.Combine(PreWriteEspRoot, @"EFI\Microsoft\Boot\bootmgfw.efi"), "OLD_BOOTMGFW");
            Directory.CreateDirectory(EspMountRoot);
            Directory.CreateDirectory(WindowsMountRoot);
            Directory.CreateDirectory(WinReMountRoot);
        }

        public bool MissingPreWriteEspDirectory { get; init; }
        public string PreWriteEspRoot { get; }
        public string EspMountRoot { get; }
        public string WindowsMountRoot { get; }
        public string WinReMountRoot { get; }

        public Guid BoundDiskGuid { get; } = Guid.Parse("cccccccc-1111-2222-3333-444444444444");
        public Guid BoundEspGuid { get; } = Guid.Parse("cccccccc-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        public Guid BoundWinGuid { get; } = Guid.Parse("cccccccc-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        public Guid BoundWinReGuid { get; } = Guid.Parse("cccccccc-dddd-dddd-dddd-dddddddddddd");

        public IDisposableRestoreVolumeLease MountExistingEspReadOnlyForArchive(int diskNumber, ByteRange espRange)
        {
            _timeline?.Add("mount-prewrite-esp");
            string dir = MissingPreWriteEspDirectory ? Path.Combine(_root, "does-not-exist-esp") : PreWriteEspRoot;
            return new FakeLease(dir, "S:");
        }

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

        private sealed class FakeLease(string root, string colon) : IDisposableRestoreVolumeLease
        {
            public string RootDirectoryPath => root;
            public string DriveColon => colon;
            public void Dispose() { }
        }
    }

    private sealed class FakeBootProcessRunner(FakeRestoreVolumeBinder binder, bool exit1287) : IExternalProcessRunner
    {
        public (int ExitCode, string StandardOutput, string StandardError) Run(string absoluteExecutablePath, IReadOnlyList<string> argumentList, TimeSpan? timeout = null)
        {
            string exeName = Path.GetFileName(absoluteExecutablePath);
            if (string.Equals(exeName, "bcdboot.exe", StringComparison.OrdinalIgnoreCase))
            {
                string bootDir = Path.Combine(binder.EspMountRoot, @"EFI\Microsoft\Boot");
                Directory.CreateDirectory(bootDir);
                File.WriteAllText(Path.Combine(bootDir, "bootmgfw.efi"), "NEW_BOOTMGFW_SIGNED");
                File.WriteAllText(Path.Combine(bootDir, "BCD"), "NEW_BCD_STORE");
                return (0, string.Empty, string.Empty);
            }

            if (string.Equals(exeName, "reagentc.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (argumentList.Contains("/setreimage"))
                {
                    File.WriteAllText(Path.Combine(binder.WindowsMountRoot, @"Windows\System32\Recovery\ReAgent.xml"), "<WindowsRE/>");
                    return (0, string.Empty, string.Empty);
                }

                if (argumentList.Contains("/enable"))
                {
                    return (exit1287 ? 1287 : 0, string.Empty, string.Empty);
                }
            }

            return (0, string.Empty, string.Empty);
        }
    }

    private sealed class InMemoryRestoreHiveBackend : IOfflineRegistryHiveBackend
    {
        private readonly Dictionary<string, byte[]> _mountedDevices = new(StringComparer.OrdinalIgnoreCase);

        public IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable)
        {
            if (hiveFilePath.EndsWith("BCD", StringComparison.OrdinalIgnoreCase))
            {
                return new FakeBcdSession();
            }

            return new FakeSystemSession(_mountedDevices);
        }

        private sealed class FakeSystemSession(Dictionary<string, byte[]> store) : IOfflineRegistryHiveSession
        {
            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) => store.Keys.ToArray();
            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName) => store.GetValueOrDefault(valueName);
            public string? GetStringValue(string relativeSubKeyPath, string valueName) => null;
            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data) => store[valueName] = (byte[])data.Clone();
            public void DeleteValue(string relativeSubKeyPath, string valueName) => store.Remove(valueName);
            public void Flush() { }
            public void Unload() { }
            public void Dispose() { }
        }

        private sealed class FakeBcdSession : IOfflineRegistryHiveSession
        {
            private static readonly Guid DiskGuid = Guid.Parse("cccccccc-1111-2222-3333-444444444444");
            private static readonly Guid EspGuid = Guid.Parse("cccccccc-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            private static readonly Guid WinGuid = Guid.Parse("cccccccc-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
            private const string LoaderGuid = "{77777777-8888-9999-aaaa-bbbbbbbbbbbb}";

            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) => ["Element"];

            public string? GetStringValue(string relativeSubKeyPath, string valueName)
            {
                if (relativeSubKeyPath.EndsWith("23000003", StringComparison.Ordinal)) return LoaderGuid;
                if (relativeSubKeyPath.EndsWith("12000002", StringComparison.Ordinal)) return @"\Windows\system32\winload.efi";
                if (relativeSubKeyPath.EndsWith("22000002", StringComparison.Ordinal)) return @"\Windows";
                return null;
            }

            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName)
            {
                if (relativeSubKeyPath.Contains("9dea862c", StringComparison.OrdinalIgnoreCase) && relativeSubKeyPath.EndsWith("11000001", StringComparison.Ordinal))
                {
                    return MakeQualPartBlob(DiskGuid, EspGuid);
                }

                if (relativeSubKeyPath.EndsWith("11000001", StringComparison.Ordinal) || relativeSubKeyPath.EndsWith("21000001", StringComparison.Ordinal))
                {
                    return MakeQualPartBlob(DiskGuid, WinGuid);
                }

                return null;
            }

            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data) => throw new NotSupportedException();
            public void DeleteValue(string relativeSubKeyPath, string valueName) => throw new NotSupportedException();
            public void Flush() { }
            public void Unload() { }
            public void Dispose() { }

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
