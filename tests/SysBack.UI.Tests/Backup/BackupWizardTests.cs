using System.Windows.Forms;
using SysBack.App.Services;
using SysBack.App.Views;
using SysBack.Core.Devices;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using Xunit;

namespace SysBack.UI.Tests.Backup;

public sealed class BackupWizardTests
{
    [Fact]
    public void Step1ClickNext_ImmediatelyShowsPreflightProgressCard_HidesNextAndBack_SupportsCancel_AndAdvancesToStep2()
    {
        RunOnSta(() =>
        {
            var allowFinishGate = new ManualResetEventSlim(false);
            var enteredPreflightGate = new ManualResetEventSlim(false);
            var backend = new BlockingPreflightBackend(enteredPreflightGate, allowFinishGate);

            using var form = new Form { Width = 960, Height = 660 };
            var wizard = new BackupWizardView(backend, onReturnHome: () => { }, onNavigateMediaMaker: () => { });
            form.Controls.Add(wizard);
            form.Show();
            Application.DoEvents();

            Assert.Equal(BackupWizardStep.SelectLocation, wizard.CurrentStep);
            Assert.True(wizard.Shell.NextButton.Visible);
            Assert.True(wizard.Shell.NextButton.Enabled);

            // 1. Click Next -> must IMMEDIATELY display OperationProgressControl and hide Next/Back while scanning
            wizard.Shell.NextButton.PerformClick();
            Application.DoEvents();
            Assert.True(enteredPreflightGate.Wait(TimeSpan.FromSeconds(5)));
            Application.DoEvents();

            Assert.True(wizard.IsBusy);
            Assert.False(wizard.Shell.NextButton.Visible);
            Assert.False(wizard.Shell.NextButton.Enabled);
            Assert.False(wizard.Shell.BackButton.Visible);
            Assert.False(wizard.Shell.BackButton.Enabled);
            Assert.True(wizard.Shell.CancelButton.Visible);
            Assert.True(wizard.Shell.CancelButton.Enabled);

            OperationProgressControl? preflightProg = FindDescendant<OperationProgressControl>(wizard.Shell.BodyPanel);
            Assert.NotNull(preflightProg);

            // 2. Cancel during preflight -> returns cleanly to Step 1 without exiting wizard
            wizard.Shell.CancelButton.PerformClick();
            allowFinishGate.Set();
            SpinWaitUntil(() => !wizard.IsBusy, TimeSpan.FromSeconds(5));

            Assert.Equal(BackupWizardStep.SelectLocation, wizard.CurrentStep);
            Assert.True(wizard.Shell.NextButton.Visible);
            Assert.True(wizard.Shell.NextButton.Enabled);

            // 3. Click Next again and let preflight complete -> transitions to Step 2 ("开始备份")
            enteredPreflightGate.Reset();
            allowFinishGate.Reset();
            wizard.Shell.NextButton.PerformClick();
            Application.DoEvents();
            Assert.True(enteredPreflightGate.Wait(TimeSpan.FromSeconds(5)));
            allowFinishGate.Set();

            SpinWaitUntil(() => wizard.CurrentStep == BackupWizardStep.ConfirmPreflight && !wizard.IsBusy, TimeSpan.FromSeconds(5));

            Assert.Equal(BackupWizardStep.ConfirmPreflight, wizard.CurrentStep);
            Assert.True(wizard.Shell.NextButton.Visible);
            Assert.True(wizard.Shell.NextButton.Enabled);
            Assert.Contains("开始备份", wizard.Shell.NextButton.Text, StringComparison.Ordinal);

            // 4. Click "开始备份" -> at 15% WIM indexing phase, progress card must display live CurrentItem & elapsed time
            wizard.Shell.NextButton.PerformClick();
            SpinWaitUntil(() => backend.ActiveExecutionProgress is not null, TimeSpan.FromSeconds(5));

            backend.ActiveExecutionProgress!.Report(new OnlineBackupProgress
            {
                Stage = BackupWorkflowStage.CapturingWindows,
                Percent = 15,
                CurrentItem = "正在建立全盘文件与去重索引（已扫描 128,000 个文件）"
            });
            SpinWaitUntil(() =>
            {
                OperationProgressControl? p = FindDescendant<OperationProgressControl>(wizard.Shell.BodyPanel);
                return p is not null && p.StatusDetailText.Contains("128,000", StringComparison.Ordinal);
            }, TimeSpan.FromSeconds(3));

            OperationProgressControl? execProg = FindDescendant<OperationProgressControl>(wizard.Shell.BodyPanel);
            Assert.NotNull(execProg);
            Assert.Contains("已扫描 128,000 个文件", execProg.StatusDetailText, StringComparison.Ordinal);
            Assert.Contains("已耗时", execProg.StatusDetailText, StringComparison.Ordinal);

            backend.ReleaseExecutionGate.Set();
            SpinWaitUntil(() => !wizard.IsBusy, TimeSpan.FromSeconds(5));
        });
    }

    private static T? FindDescendant<T>(Control root) where T : Control
    {
        foreach (Control child in root.Controls)
        {
            if (child is T match)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static void SpinWaitUntil(Func<bool> predicate, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            if (predicate())
            {
                return;
            }

            Thread.Sleep(15);
        }

        Application.DoEvents();
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new InvalidOperationException("STA UI test failed.", failure);
        }
    }

    private sealed class BlockingPreflightBackend(
        ManualResetEventSlim enteredGate,
        ManualResetEventSlim allowFinishGate) : IAppWorkspaceBackend
    {
        private const long GiB = 1024L * 1024 * 1024;

        public IProgress<OnlineBackupProgress>? ActiveExecutionProgress { get; private set; }

        public ManualResetEventSlim ReleaseExecutionGate { get; } = new(false);

        public string ActiveWindowsRootPath => @"C:\";

        public DeviceSnapshot EnumerateDevices(CancellationToken cancellationToken = default) =>
            new()
            {
                EnumerationId = Guid.NewGuid(),
                EnumeratedUtc = DateTimeOffset.UtcNow,
                Disks =
                [
                    new DiskInfo
                    {
                        DiskNumber = 0,
                        UniqueId = "NVME-SYS-00",
                        Model = "System NVMe",
                        BusType = StorageBusType.Nvme,
                        PartitionStyle = PartitionStyle.Gpt,
                        SizeBytes = 500 * GiB,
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
                                OffsetBytes = 1048576,
                                LengthBytes = 200 * GiB,
                                TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                                UniqueGuid = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                                IsReadOnly = false
                            }
                        ]
                    },
                    new DiskInfo
                    {
                        DiskNumber = 1,
                        UniqueId = "USB-EXT-01",
                        Model = "External Backup SSD",
                        BusType = StorageBusType.Usb,
                        PartitionStyle = PartitionStyle.Gpt,
                        SizeBytes = 1000 * GiB,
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
                                OffsetBytes = 1048576,
                                LengthBytes = 999 * GiB,
                                TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                                UniqueGuid = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                                IsReadOnly = false
                            }
                        ]
                    }
                ],
                Volumes =
                [
                    new VolumeInfo
                    {
                        VolumePath = @"\\?\Volume{11111111-0000-0000-0000-000000000000}\",
                        DriveLetter = 'C',
                        MountPoints = [@"C:\"],
                        Label = "Windows",
                        FileSystem = "NTFS",
                        SizeBytes = 200 * GiB,
                        FreeBytes = 140 * GiB,
                        IsReadOnly = false,
                        IsOffline = false,
                        BitLockerState = BitLockerState.NotEncrypted,
                        DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 200 * GiB }]
                    },
                    new VolumeInfo
                    {
                        VolumePath = @"\\?\Volume{22222222-0000-0000-0000-000000000000}\",
                        DriveLetter = 'E',
                        MountPoints = [@"E:\"],
                        Label = "移动备份盘",
                        FileSystem = "NTFS",
                        SizeBytes = 999 * GiB,
                        FreeBytes = 800 * GiB,
                        IsReadOnly = false,
                        IsOffline = false,
                        BitLockerState = BitLockerState.NotEncrypted,
                        DiskExtents = [new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 999 * GiB }]
                    }
                ]
            };

        public BackupPreflightInspection InspectBackupPreflight(OnlineBackupRequest request, CancellationToken cancellationToken = default)
        {
            enteredGate.Set();
            allowFinishGate.Wait(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            DeviceSnapshot snap = EnumerateDevices(cancellationToken);
            DiskInfo srcDisk = snap.Disks[0];
            VolumeInfo winVol = snap.Volumes[0];
            VolumeInfo targetVol = snap.Volumes[1];

            var report = new BackupPreflightReport
            {
                SourceDisk = srcDisk,
                SourceWindowsPartition = srcDisk.Partitions[0],
                SourceWindowsVolume = winVol,
                SourceEspPartition = null,
                SourceEspVolume = null,
                SourceWinRePartition = null,
                SourceWinReVolume = null,
                TargetVolume = targetVol,
                IsSamePhysicalDiskAsSource = false,
                SourceEncryption = SourceEncryptionState.NotEncrypted,
                SeparateWinReOnlyExistsOnDedicatedPartition = false,
                SpaceEstimate = new BackupSpaceEstimate
                {
                    SelectedSourceUsedBytes = 60 * GiB,
                    TemporaryAndSafetyReserveBytes = 6 * GiB,
                    TotalRequiredBytes = 66 * GiB,
                    TargetAvailableFreeBytes = 800 * GiB
                }
            };

            return new BackupPreflightInspection(
                Report: report,
                EncryptedFilePaths: [],
                IsRunningOnLowBatteryWithoutAc: false,
                OtherLocalDataVolumeDescriptions: []);
        }

        public Task<OnlineBackupResult> ExecuteOnlineBackupAsync(OnlineBackupRequest request, string? userNote, IProgress<OnlineBackupProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            ActiveExecutionProgress = progress;
            ReleaseExecutionGate.Wait(cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }

        public IReadOnlyList<DiscoveredBackupItem> DiscoverBackups(string? explicitCatalogDirectory = null) => [];

        public IReadOnlyList<InvalidBackupDirectoryEntry> GetLastInvalidBackupEntries() => [];

        public Task VerifyBackupFullAsync(string backupDirectoryPath, IProgress<BackupVerificationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<BackupDeletionPlan> PrepareDeleteBackupAsync(string backupDirectoryPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public BackupDeletionResult ExecuteDeleteBackup(BackupDeletionPlan plan) =>
            throw new NotSupportedException();

        public IReadOnlyList<BrowserVolumeItem> GetBrowsableVolumes(bool forBackupTarget) => [];

        public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath) => [];
    }

    [Fact]
    public void BackupLocationRecommender_PrioritizesExternalHddAndSecondInternalDisk_AllowsSameDisk_AndDeprioritizesRescueUsbDataPartition()
    {
        const long mib = 1024L * 1024;
        const long gib = 1024L * mib;

        var snap = new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                new DiskInfo
                {
                    DiskNumber = 0,
                    UniqueId = "SYS-NVME-0",
                    Model = "System NVMe",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = 1000 * gib,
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
                        new PartitionInfo { PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 300 * gib, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 2, OffsetBytes = 301 * gib, LengthBytes = 600 * gib, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, IsReadOnly = false }
                    ]
                },
                new DiskInfo
                {
                    DiskNumber = 1,
                    UniqueId = "SECOND-SATA-1",
                    Model = "Second Internal SSD",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = 1000 * gib,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Sata,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = false,
                    Partitions =
                    [
                        new PartitionInfo { PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 900 * gib, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, IsReadOnly = false }
                    ]
                },
                new DiskInfo
                {
                    DiskNumber = 2,
                    UniqueId = "RESCUE-USB-2",
                    Model = "Rescue USB 128G",
                    PartitionStyle = PartitionStyle.Mbr,
                    SizeBytes = 120 * gib,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 512,
                    BusType = StorageBusType.Usb,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = false,
                    Partitions =
                    [
                        new PartitionInfo { PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 1 * gib, IsReadOnly = false },
                        new PartitionInfo { PartitionNumber = 2, OffsetBytes = (1 * gib) + (1 * mib), LengthBytes = 115 * gib, IsReadOnly = false }
                    ]
                },
                new DiskInfo
                {
                    DiskNumber = 3,
                    UniqueId = "EXT-HDD-3",
                    Model = "WD Elements Portable",
                    PartitionStyle = PartitionStyle.Gpt,
                    SizeBytes = 2000 * gib,
                    LogicalSectorSize = 512,
                    PhysicalSectorSize = 4096,
                    BusType = StorageBusType.Usb,
                    IsDynamic = false,
                    IsStorageSpaces = false,
                    IsVirtual = false,
                    IsReadOnly = false,
                    IsOffline = false,
                    IsSystem = false,
                    IsBoot = false,
                    Partitions =
                    [
                        new PartitionInfo { PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 1900 * gib, TypeGuid = LayoutConstants.GptBasicDataTypeGuid, IsReadOnly = false }
                    ]
                }
            ],
            Volumes =
            [
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = 'C', MountPoints = [@"C:\"], FileSystem = "NTFS", Label = "Windows", SizeBytes = 300 * gib, FreeBytes = 200 * gib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 300 * gib }] },
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = 'D', MountPoints = [@"D:\"], FileSystem = "NTFS", Label = "LocalData", SizeBytes = 600 * gib, FreeBytes = 500 * gib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 0, PartitionNumber = 2, OffsetBytes = 301 * gib, LengthBytes = 600 * gib }] },
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = 'E', MountPoints = [@"E:\"], FileSystem = "NTFS", Label = "SecondSSD", SizeBytes = 900 * gib, FreeBytes = 800 * gib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 1, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 900 * gib }] },
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = null, MountPoints = [], FileSystem = "FAT32", Label = "SYSBACK_PE", SizeBytes = 1 * gib, FreeBytes = 350 * mib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 1 * gib }] },
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = 'F', MountPoints = [@"F:\"], FileSystem = "NTFS", Label = "SYSBACK_DATA", SizeBytes = 115 * gib, FreeBytes = 110 * gib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = 2, OffsetBytes = (1 * gib) + (1 * mib), LengthBytes = 115 * gib }] },
                new VolumeInfo { VolumeGuid = Guid.NewGuid(), DriveLetter = 'G', MountPoints = [@"G:\"], FileSystem = "NTFS", Label = "ExternalBackup", SizeBytes = 1900 * gib, FreeBytes = 1500 * gib, IsReadOnly = false, IsOffline = false, BitLockerState = BitLockerState.NotEncrypted, DiskExtents = [new VolumeDiskExtent { DiskNumber = 3, PartitionNumber = 1, OffsetBytes = 1 * mib, LengthBytes = 1900 * gib }] }
            ]
        };

        IReadOnlyList<BackupTargetCandidate> candidates = BackupLocationRecommender.BuildCandidates(
            snap,
            @"C:\",
            estimatedRequiredBytes: 50 * gib);

        // Order of selectable volumes: G:\ (External HDD) -> E:\ (Second Internal SSD) -> D:\ (Same Disk Partition) -> F:\ (Rescue USB Data)
        BackupTargetCandidate[] selectable = candidates.Where(c => c.IsSelectable).ToArray();
        Assert.Equal(4, selectable.Length);
        Assert.Equal(@"G:\", selectable[0].RootPath);
        Assert.True(selectable[0].IsRecommended);
        Assert.True(selectable[0].IsExternalDrive);

        Assert.Equal(@"E:\", selectable[1].RootPath);
        Assert.True(selectable[1].IsRecommended);
        Assert.False(selectable[1].IsExternalDrive);

        Assert.Equal(@"D:\", selectable[2].RootPath);
        Assert.False(selectable[2].IsRecommended);
        Assert.True(selectable[2].IsSamePhysicalDiskAsSource);

        Assert.Equal(@"F:\", selectable[3].RootPath);
        Assert.False(selectable[3].IsRecommended);
        Assert.Contains("救援 U 盘", selectable[3].TitleText, StringComparison.Ordinal);
    }

    [Fact]
    public void MainAppHomeAndBackupWizard_PrioritizePromptingOfflineBackupViaRescueUsb()
    {
        RunOnSta(() =>
        {
            // 1. HomeView prioritizes recommending Rescue USB offline backup even when 0 backups exist
            using var homeForm = new Form { Width = 960, Height = 640 };
            var home = new HomeView("v1.0.0-rc13");
            homeForm.Controls.Add(home);
            homeForm.Show();
            home.UpdateReadinessState(validBackupCount: 0);
            Application.DoEvents();

            var mediaTile = Assert.IsType<IconActionTileButton>(home.MediaEntryButton);
            var backupTile = Assert.IsType<IconActionTileButton>(home.BackupEntryButton);
            Assert.True(mediaTile.IsRecommended);
            Assert.Contains("离线备份", mediaTile.BadgeText, StringComparison.Ordinal);
            Assert.False(backupTile.IsRecommended);

            string homeTexts = CollectAllTexts(home);
            Assert.Contains("离线备份", homeTexts, StringComparison.Ordinal);
            Assert.Empty(SysBack.Core.Text.UiTerminologyCatalog.FindForbiddenMainUiTerms(homeTexts));

            // 2. BackupWizardView Step 1 prominently prompts offline backup first and offers 1-click navigation to Media Maker
            var gate1 = new ManualResetEventSlim(false);
            var gate2 = new ManualResetEventSlim(true);
            var backend = new BlockingPreflightBackend(gate1, gate2);
            bool navigatedToMediaMaker = false;

            using var wizForm = new Form { Width = 960, Height = 660 };
            var wizard = new BackupWizardView(
                backend,
                onReturnHome: () => { },
                onNavigateMediaMaker: () => navigatedToMediaMaker = true);
            wizForm.Controls.Add(wizard);
            wizForm.Show();
            Application.DoEvents();

            string step1Texts = CollectAllTexts(wizard.Shell.BodyPanel);
            Assert.Contains("优先推荐", step1Texts, StringComparison.Ordinal);
            Assert.Contains("离线备份", step1Texts, StringComparison.Ordinal);
            Assert.Empty(SysBack.Core.Text.UiTerminologyCatalog.FindForbiddenMainUiTerms(step1Texts));

            Button? goMediaBtn = FindButtonContainingText(wizard.Shell.BodyPanel, "制作救援 U 盘");
            Assert.NotNull(goMediaBtn);
            goMediaBtn!.PerformClick();
            Assert.True(navigatedToMediaMaker);
        });
    }

    private static string CollectAllTexts(Control root)
    {
        var list = new List<string>();
        void Visit(Control c)
        {
            if (!c.Visible)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(c.Text))
            {
                list.Add(c.Text);
            }

            if (c is IconActionTileButton tile && !string.IsNullOrWhiteSpace(tile.BadgeText))
            {
                list.Add(tile.BadgeText);
            }

            foreach (Control child in c.Controls)
            {
                Visit(child);
            }
        }

        Visit(root);
        return string.Join("\n", list);
    }

    private static Button? FindButtonContainingText(Control root, string substring)
    {
        foreach (Control child in root.Controls)
        {
            if (child is Button btn && btn.Visible && btn.Text.Contains(substring, StringComparison.Ordinal))
            {
                return btn;
            }

            Button? nested = FindButtonContainingText(child, substring);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    [Fact]
    public void DualEngineSelector_DefaultsToBlockOnUnencryptedNtfs_AndAutomaticallyFallsBackToWimWhenBitLockerUnlocked()
    {
        RunOnSta(() =>
        {
            // 1. Unencrypted NTFS Windows volume -> defaults to Block engine and contains zero forbidden acronyms
            var g1 = new ManualResetEventSlim(false);
            var g2 = new ManualResetEventSlim(true);
            var unencryptedBackend = new BlockingPreflightBackend(g1, g2);

            using var form1 = new Form { Width = 960, Height = 660 };
            var wizard1 = new BackupWizardView(unencryptedBackend, onReturnHome: () => { }, onNavigateMediaMaker: () => { });
            form1.Controls.Add(wizard1);
            form1.Show();
            Application.DoEvents();

            Assert.Equal(BackupEngineKind.Block, wizard1.SelectedEngine);
            string texts1 = CollectAllTexts(wizard1.Shell.BodyPanel);
            Assert.Contains("极速整分区备份", texts1, StringComparison.Ordinal);
            Assert.Contains("文件级兼容备份", texts1, StringComparison.Ordinal);
            Assert.Empty(SysBack.Core.Text.UiTerminologyCatalog.FindForbiddenMainUiTerms(texts1));

            // 2. BitLocker-unlocked Windows volume -> automatically selects Wim and disables Block radio button
            var bitLockerBackend = new BitLockerUnlockedAppBackend(unencryptedBackend);
            using var form2 = new Form { Width = 960, Height = 660 };
            var wizard2 = new BackupWizardView(bitLockerBackend, onReturnHome: () => { }, onNavigateMediaMaker: () => { });
            form2.Controls.Add(wizard2);
            form2.Show();
            Application.DoEvents();

            Assert.Equal(BackupEngineKind.Wim, wizard2.SelectedEngine);
            RadioButton? blockRadio = FindRadioContainingText(wizard2.Shell.BodyPanel, "极速整分区备份");
            RadioButton? wimRadio = FindRadioContainingText(wizard2.Shell.BodyPanel, "文件级兼容备份");
            Assert.NotNull(blockRadio);
            Assert.NotNull(wimRadio);
            Assert.False(blockRadio!.Enabled);
            Assert.True(wimRadio!.Checked);

            string texts2 = CollectAllTexts(wizard2.Shell.BodyPanel);
            Assert.Empty(SysBack.Core.Text.UiTerminologyCatalog.FindForbiddenMainUiTerms(texts2));
        });
    }

    private static RadioButton? FindRadioContainingText(Control root, string substring)
    {
        foreach (Control child in root.Controls)
        {
            if (child is RadioButton rb && rb.Text.Contains(substring, StringComparison.Ordinal))
            {
                return rb;
            }

            RadioButton? nested = FindRadioContainingText(child, substring);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private sealed class BitLockerUnlockedAppBackend(IAppWorkspaceBackend inner) : IAppWorkspaceBackend
    {
        public string ActiveWindowsRootPath => inner.ActiveWindowsRootPath;

        public DeviceSnapshot EnumerateDevices(CancellationToken cancellationToken = default)
        {
            DeviceSnapshot snap = inner.EnumerateDevices(cancellationToken);
            return snap with
            {
                Volumes = snap.Volumes.Select(v =>
                    v.DriveLetter == 'C' ? v with { BitLockerState = BitLockerState.Unlocked } : v).ToArray()
            };
        }

        public BackupPreflightInspection InspectBackupPreflight(OnlineBackupRequest request, CancellationToken cancellationToken = default) =>
            inner.InspectBackupPreflight(request, cancellationToken);

        public Task<OnlineBackupResult> ExecuteOnlineBackupAsync(OnlineBackupRequest request, string? userNote, IProgress<OnlineBackupProgress>? progress = null, CancellationToken cancellationToken = default) =>
            inner.ExecuteOnlineBackupAsync(request, userNote, progress, cancellationToken);

        public IReadOnlyList<DiscoveredBackupItem> DiscoverBackups(string? explicitCatalogDirectory = null) => [];

        public IReadOnlyList<InvalidBackupDirectoryEntry> GetLastInvalidBackupEntries() => [];

        public Task VerifyBackupFullAsync(string backupDirectoryPath, IProgress<BackupVerificationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<BackupDeletionPlan> PrepareDeleteBackupAsync(string backupDirectoryPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public BackupDeletionResult ExecuteDeleteBackup(BackupDeletionPlan plan) =>
            throw new NotSupportedException();

        public IReadOnlyList<BrowserVolumeItem> GetBrowsableVolumes(bool forBackupTarget) => [];

        public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath) => [];
    }
}
