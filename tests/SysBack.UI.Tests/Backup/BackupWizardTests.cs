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
}
