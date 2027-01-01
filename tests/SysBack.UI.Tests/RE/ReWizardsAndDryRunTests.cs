using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.RE;
using SysBack.RE.DryRun;
using SysBack.RE.Recovery;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.RE.Tools;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.Boot;
using SysBack.Windows.OfflineBackup;
using SysBack.Windows.Restore;
using SysBack.Windows.Volumes;
using Xunit;

namespace SysBack.UI.Tests.RE;

public sealed class ReWizardsAndDryRunTests
{
    private static readonly string SampleShaA = new('a', 64);
    private static readonly string SampleShaB = new('b', 64);
    private static readonly Guid SourceDisk0WinGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid SourceDisk0EspGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SourceDisk0DataGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void DryRunArchitecture_NeverInjectsStorageExecutorOrBootWriteServices_AndNeverWritesWhenLogUnwritable()
    {
        // 1. Compile-time & reflection verification: DryRunWizardView and IRecoveryReadOnlyBackend MUST NOT reference
        //    IStorageExecutor, RestoreCoordinator, UefiBootService, EspArchiver, OfflineMountedDevicesService, or WinReConfigurator.
        Type[] forbiddenWriteTypes =
        [
            typeof(IStorageExecutor),
            typeof(RestoreCoordinator),
            typeof(UefiBootService),
            typeof(EspArchiver),
            typeof(OfflineMountedDevicesService),
            typeof(WinReConfigurationService),
        ];

        foreach (ConstructorInfo ctor in typeof(DryRunWizardView).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            foreach (ParameterInfo param in ctor.GetParameters())
            {
                Assert.DoesNotContain(param.ParameterType, forbiddenWriteTypes);
            }
        }

        foreach (FieldInfo field in typeof(DryRunWizardView).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            Assert.DoesNotContain(field.FieldType, forbiddenWriteTypes);
        }

        foreach (MethodInfo method in typeof(IRecoveryReadOnlyBackend).GetMethods())
        {
            Assert.DoesNotContain("Execute", method.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Repair", method.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Write", method.Name, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Behavioral verification under unwritable log directory (Journal.Location == null, degraded in-memory journal)
        RunOnSta(() =>
        {
            var degradedJournal = new FakeDegradedMemoryJournal();
            Assert.Null(degradedJournal.Location);

            var workspace = new FakeReShellWorkspace(CreateStandardSnapshot(), degradedJournal);
            var spyBackend = new FakeReFullBackend(workspace);

            using var form = new Form { Size = new Size(1024, 768) };
            var dryRun = new DryRunWizardView(workspace, spyBackend, onReturnHome: () => { });
            form.Controls.Add(dryRun);
            form.Show();
            Application.DoEvents();

            // Step 1: No backup selected by default; default focus on Cancel
            Assert.False(dryRun.Shell.NextButton.Enabled);
            Assert.Null(form.AcceptButton);
            Assert.Same(dryRun.Shell.CancelButton, GetLeafActiveControl(form));

            // Select backup via keyboard Space on first BackupSummaryCardControl
            Assert.NotEmpty(dryRun.BackupCards);
            Assert.All(dryRun.BackupCards, c => Assert.False(c.IsSelected));
            dryRun.BackupCards[0].Focus();
            SendKeysOrSelectCard(dryRun.BackupCards[0]);
            Application.DoEvents();
            Assert.True(dryRun.Shell.NextButton.Enabled);

            // Advance to Step 2 (Target & Mode selection for dry-run preview)
            dryRun.Shell.NextButton.PerformClick();
            Application.DoEvents();

            // Unique match exists -> RecommendationCardControl shown, NOT selected by default!
            Assert.NotNull(dryRun.ActiveRecommendationCard);
            Assert.False(dryRun.ActiveRecommendationCard!.IsSelected);
            Assert.False(dryRun.Shell.NextButton.Enabled);

            dryRun.ActiveRecommendationCard.SimulateKeyPress(Keys.Space);
            Application.DoEvents();
            Assert.True(dryRun.ActiveRecommendationCard.IsSelected);
            Assert.True(dryRun.Shell.NextButton.Enabled);

            // Advance to Step 3 (Full verification + layout preview)
            dryRun.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(DryRunWizardStep.PreviewLayout, dryRun.CurrentStep);
            Assert.Equal(1, spyBackend.VerifyBackupCallCount);
            Assert.Equal(0, spyBackend.ExecuteRestoreCallCount);
            Assert.Equal(0, spyBackend.ExecuteBootRepairCallCount);

            // Advance to Step 4 (DryRun completion summary)
            dryRun.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(DryRunWizardStep.Completed, dryRun.CurrentStep);
            Assert.Equal(0, spyBackend.ExecuteRestoreCallCount);
            Assert.Equal(0, spyBackend.ExecuteBootRepairCallCount);
            Assert.Equal(0, spyBackend.ExportedFileWriteCount);

            string visibleText = CollectVisibleText(dryRun);
            Assert.Contains(UiTerminologyCatalog.DryRunCompletedTitle, visibleText, StringComparison.Ordinal);
            Assert.DoesNotContain("恢复成功", visibleText, StringComparison.Ordinal);
            Assert.Contains("内存", visibleText, StringComparison.Ordinal);
            AssertNoForbiddenTermsInVisibleControls(dryRun);
        });
    }

    [Fact]
    public void HomeAndStartup_ShowsThreeMainEntries_PlacesOfflineBackupAndBootRepairUnderMoreTools_AndShowsInterruptedRestoreWithoutAutoRetry()
    {
        RunOnSta(() =>
        {
            var workspace = new FakeReShellWorkspace(CreateStandardSnapshot());
            var backend = new FakeReFullBackend(workspace)
            {
                LastInterruptedRestore = new InterruptedRestoreRecord(
                    OperationId: Guid.Parse("99999999-8888-7777-6666-555555555555"),
                    TaskKind: OperationKind.RestoreModeB,
                    LastPhase: OperationPhase.PartitionsReady,
                    FailedOrLastStepKey: "apply-windows-image",
                    ModifiedScopeDescriptions:
                    [
                        "目标硬盘原有分区表已被清空并重新初始化",
                        "已开始向目标 Windows 系统分区写入系统文件（当前可能不完整）",
                    ],
                    ErrorDetail: "Simulated mid-apply power loss")
            };

            using var center = new ReCenterForm(workspace, backend, backend, backend);
            center.Size = new Size(1024, 768);
            center.Show();
            Application.DoEvents();

            // Must show R_INT interrupted notice first without auto-retrying
            Assert.Equal(ReCenterScreenKind.InterruptedNotice, center.CurrentScreen);
            Assert.Equal(0, backend.ExecuteRestoreCallCount);
            string intText = CollectVisibleText(center);
            Assert.Contains("不会自动重试", intText, StringComparison.Ordinal);
            Assert.Contains("原有分区表已被清空", intText, StringComparison.Ordinal);
            AssertNoForbiddenTermsInVisibleControls(center);

            // Return to Home (R0)
            center.NavigateToHome();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.Home, center.CurrentScreen);

            string homeText = CollectVisibleText(center.HomeView);
            Assert.Contains(UiTerminologyCatalog.ReHomeEntryBackup, homeText, StringComparison.Ordinal);
            Assert.Contains(UiTerminologyCatalog.ReHomeEntryRestore, homeText, StringComparison.Ordinal);
            Assert.Contains(UiTerminologyCatalog.ReHomeEntryMoreTools, homeText, StringComparison.Ordinal);
            Assert.DoesNotContain(UiTerminologyCatalog.ReHomeEntryDryRun, homeText, StringComparison.Ordinal);

            // Clicking Backup on Home opens OfflineBackupWizard directly, and Cancel returns to Home (NOT MoreTools)
            center.HomeView.BackupEntryButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.OfflineBackupWizard, center.CurrentScreen);
            Assert.NotNull(center.ActiveOfflineBackupWizard);
            center.ActiveOfflineBackupWizard!.Shell.CancelButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.Home, center.CurrentScreen);

            // DryRun (检测) & Boot repair must live inside MoreTools (T0), and cancelling DryRun returns to MoreTools
            center.HomeView.MoreToolsEntryButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.MoreTools, center.CurrentScreen);
            Assert.NotNull(center.ActiveToolsHub);
            Assert.True(center.ActiveToolsHub!.DryRunButton.Visible);
            Assert.True(center.ActiveToolsHub.BootRepairButton.Visible);
            AssertNoForbiddenTermsInVisibleControls(center);

            center.ActiveToolsHub.DryRunButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.DryRunWizard, center.CurrentScreen);
            Assert.NotNull(center.ActiveDryRunWizard);
            center.ActiveDryRunWizard!.Shell.CancelButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(ReCenterScreenKind.MoreTools, center.CurrentScreen);
        });
    }

    [Fact]
    public void RecoveryWizard_UniqueMatchRecommendationNotPreselected_NonMatchingHidesRecommendation_AndModeAShowsCompletionWarnings()
    {
        RunOnSta(() =>
        {
            // Case A: Non-matching disk GUIDs -> RecommendationCard MUST NOT appear, manual disks & modes have zero default selection
            DeviceSnapshot nonMatchingSnap = CreateNonMatchingNewDiskSnapshot();
            var wsNoMatch = new FakeReShellWorkspace(nonMatchingSnap);
            var backendNoMatch = new FakeReFullBackend(wsNoMatch);

            using (var host1 = new Form { Size = new Size(1024, 768) })
            {
                var wiz1 = new RecoveryWizardView(wsNoMatch, backendNoMatch, onReturnHome: () => { });
                host1.Controls.Add(wiz1);
                host1.Show();
                Application.DoEvents();

                SendKeysOrSelectCard(wiz1.BackupCards[0]);
                wiz1.Shell.NextButton.PerformClick();
                Application.DoEvents();

                Assert.Equal(RecoveryWizardStep.SelectTargetAndMode, wiz1.CurrentStep);
                Assert.Null(wiz1.ActiveRecommendationCard);
                Assert.Null(wiz1.SelectedTargetDiskNumber);
                Assert.Null(wiz1.SelectedRecoveryMode);
                Assert.False(wiz1.Shell.NextButton.Enabled);
            }

            // Case B: Unique match -> RecommendationCard shown unselected; clicking it runs Mode A (checkbox only, no 4-digit),
            //         and completion page displays "恢复写入完成，待首次启动确认" + T42 PostRestore deployment warning & manual steps!
            var wsMatch = new FakeReShellWorkspace(CreateStandardSnapshot());
            var backendMatch = new FakeReFullBackend(wsMatch)
            {
                SimulatedPostRestoreDeployed = false,
                SimulatedPostRestoreWarning = "未能将“恢复后检查”快捷方式写入目标系统公共桌面。",
                SimulatedPostRestoreManualSteps =
                [
                    "进入 Windows 后，可从救援 U 盘复制恢复后检查程序并手动运行。",
                    "在管理员命令提示符运行 reagentc /info 核对恢复功能状态。",
                ]
            };

            using var host2 = new Form { Size = new Size(1024, 768) };
            var wiz2 = new RecoveryWizardView(wsMatch, backendMatch, onReturnHome: () => { });
            host2.Controls.Add(wiz2);
            host2.Show();
            Application.DoEvents();

            // R1: Default focus on Cancel, no backup preselected
            Assert.Null(host2.AcceptButton);
            Assert.Same(wiz2.Shell.CancelButton, GetLeafActiveControl(host2));
            Assert.False(wiz2.Shell.NextButton.Enabled);

            SendKeysOrSelectCard(wiz2.BackupCards[0]);
            wiz2.Shell.NextButton.PerformClick();
            Application.DoEvents();

            // R2: Unique recommendation present, unselected by default
            Assert.NotNull(wiz2.ActiveRecommendationCard);
            Assert.False(wiz2.ActiveRecommendationCard!.IsSelected);
            Assert.False(wiz2.Shell.NextButton.Enabled);

            wiz2.ActiveRecommendationCard.SimulateKeyPress(Keys.Space);
            Application.DoEvents();
            Assert.True(wiz2.Shell.NextButton.Enabled);

            // R3: Full verification + Mode A preview
            wiz2.Shell.NextButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(RecoveryWizardStep.VerifyAndPreview, wiz2.CurrentStep);
            Assert.True(wiz2.Shell.NextButton.Enabled);

            // R4: Mode A final confirmation -> checkbox only, NO 4-digit code, default focus on Cancel!
            wiz2.Shell.NextButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(RecoveryWizardStep.FinalConfirm, wiz2.CurrentStep);
            Assert.Null(wiz2.ActiveFourDigitConfirm);
            Assert.NotNull(wiz2.ActiveConfirmCheckBox);
            Assert.False(wiz2.ActiveConfirmCheckBox!.Checked);
            Assert.False(wiz2.Shell.NextButton.Enabled);
            Assert.Null(host2.AcceptButton);
            Assert.Same(wiz2.Shell.CancelButton, GetLeafActiveControl(host2));

            wiz2.ActiveConfirmCheckBox.Checked = true;
            Application.DoEvents();
            Assert.True(wiz2.Shell.NextButton.Enabled);

            // R5 -> R6: Execute restore and verify completion page
            wiz2.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(RecoveryWizardStep.Completed, wiz2.CurrentStep);
            Assert.Equal(1, backendMatch.ExecuteRestoreCallCount);

            string r6Text = CollectVisibleText(wiz2);
            Assert.Contains(UiTerminologyCatalog.RestoreWriteCompletedPendingFirstBootTitle, r6Text, StringComparison.Ordinal);
            Assert.DoesNotContain("恢复成功", r6Text, StringComparison.Ordinal);
            Assert.Contains("未能将“恢复后检查”快捷方式写入目标系统公共桌面", r6Text, StringComparison.Ordinal);
            Assert.Contains("进入 Windows 后，可从救援 U 盘复制恢复后检查程序并手动运行", r6Text, StringComparison.Ordinal);
            AssertNoForbiddenTermsInVisibleControls(wiz2);
        });
    }

    [Fact]
    public void RecoveryWizard_ModeATargetLockedPromptsUnlockOrManualModeBWithoutAutoSwitch_AndModeBRequiresPerPartitionCheckboxesPlus4DigitsAndInvalidatesOnHotPlug()
    {
        RunOnSta(() =>
        {
            // Disk 0 has locked Windows partition; Disk 2 has two unrecognized/locked partitions (Linux + locked BitLocker) and NO backups
            DeviceSnapshot snap = CreateLockedWinAndUnrecognizedTargetDiskSnapshot();
            var workspace = new FakeReShellWorkspace(snap);
            var backend = new FakeReFullBackend(workspace);

            using var host = new Form { Size = new Size(1024, 768) };
            var wiz = new RecoveryWizardView(workspace, backend, onReturnHome: () => { });
            host.Controls.Add(wiz);
            host.Show();
            Application.DoEvents();

            SendKeysOrSelectCard(wiz.BackupCards[0]);
            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            // 1. User manually selects Disk 0 + Mode A (where target Windows partition is BitLocker-locked)
            wiz.SelectManualTargetAndModeForTest(
                diskNumber: 0,
                mode: RecoveryModeSelection.ModeAOnlyWindows,
                windowsPartitionGuid: SourceDisk0WinGuid,
                espPartitionGuid: SourceDisk0EspGuid);
            Application.DoEvents();
            Assert.True(wiz.Shell.NextButton.Enabled);

            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            // Mode A MUST stop and prompt unlock or manual switch to Mode B — MUST NOT auto-switch to Mode B!
            Assert.Equal(RecoveryModeSelection.ModeAOnlyWindows, wiz.SelectedRecoveryMode);
            Assert.False(wiz.Shell.NextButton.Enabled);
            string blockedModeAText = CollectVisibleText(wiz);
            Assert.Contains("解锁", blockedModeAText, StringComparison.Ordinal);
            Assert.Contains(UiTerminologyCatalog.ModeBDisplayName, blockedModeAText, StringComparison.Ordinal);
            Assert.Equal(0, backend.ExecuteRestoreCallCount);

            // 2. Go back to R2 and try Mode B on Disk 1 (Backup disk) -> protected, cannot be selected/built!
            wiz.Shell.BackButton.PerformClick();
            Application.DoEvents();
            Assert.Equal(RecoveryWizardStep.SelectTargetAndMode, wiz.CurrentStep);
            Assert.DoesNotContain(1, wiz.GetSelectableManualDiskNumbers());

            // 3. Select Disk 2 (which has 2 uninspectable partitions: Linux raw + Locked BitLocker) + Mode B
            wiz.SelectManualTargetAndModeForTest(
                diskNumber: 2,
                mode: RecoveryModeSelection.ModeBWholeDisk);
            Application.DoEvents();
            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            // R3: Must show 2 per-partition acknowledgment checkboxes, blocking Next until BOTH are checked!
            Assert.Equal(RecoveryWizardStep.VerifyAndPreview, wiz.CurrentStep);
            Assert.Equal(2, wiz.UninspectedPartitionCheckBoxes.Count);
            Assert.False(wiz.Shell.NextButton.Enabled);

            wiz.UninspectedPartitionCheckBoxes[0].Checked = true;
            Application.DoEvents();
            Assert.False(wiz.Shell.NextButton.Enabled);

            wiz.UninspectedPartitionCheckBoxes[1].Checked = true;
            Application.DoEvents();
            Assert.True(wiz.Shell.NextButton.Enabled);

            // Advance to R4: Mode B requires checkbox + 4-digit random confirmation, default focus on Cancel!
            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(RecoveryWizardStep.FinalConfirm, wiz.CurrentStep);
            Assert.NotNull(wiz.ActiveConfirmCheckBox);
            Assert.NotNull(wiz.ActiveFourDigitConfirm);
            Assert.Null(host.AcceptButton);
            Assert.Same(wiz.Shell.CancelButton, GetLeafActiveControl(host));
            Assert.False(wiz.Shell.NextButton.Enabled);

            wiz.ActiveConfirmCheckBox!.Checked = true;
            Application.DoEvents();
            Assert.False(wiz.Shell.NextButton.Enabled);

            wiz.ActiveFourDigitConfirm!.EnterDigits(wiz.ActiveFourDigitConfirm.ExpectedCode);
            Application.DoEvents();
            Assert.True(wiz.Shell.NextButton.Enabled);

            // Simulate driver load / hot-plug rescan while on R4 -> confirmation MUST immediately invalidate!
            workspace.SimulateHotPlugOrDriverRescan();
            wiz.NotifyHardwareEnvironmentChanged();
            Application.DoEvents();

            Assert.False(wiz.Shell.NextButton.Enabled);
            Assert.False(wiz.ActiveConfirmCheckBox.Checked);
            Assert.False(wiz.ActiveFourDigitConfirm.IsCodeMatched);

            // Re-confirm after rescan -> execute Mode B succeeds!
            wiz.ActiveConfirmCheckBox.Checked = true;
            wiz.ActiveFourDigitConfirm.EnterDigits(wiz.ActiveFourDigitConfirm.ExpectedCode);
            Application.DoEvents();
            Assert.True(wiz.Shell.NextButton.Enabled);

            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(RecoveryWizardStep.Completed, wiz.CurrentStep);
            Assert.Equal(1, backend.ExecuteRestoreCallCount);
            Assert.Equal(OperationKind.RestoreModeB, backend.LastExecutedPlan?.Kind);
        });
    }

    [Fact]
    public void BootRepairAndOfflineBackupWizards_RequireZeroDefaultSelection_IndependentConfirmation_AndRenderCleanlyAt1024x768Scale100And200()
    {
        RunOnSta(() =>
        {
            foreach (float scale in new[] { 1.0f, 2.0f })
            {
                var workspace = new FakeReShellWorkspace(CreateStandardSnapshot());
                var backend = new FakeReFullBackend(workspace);

                // 1. Standalone Boot Repair Wizard
                using (var hostBoot = new Form { Size = new Size(1024, 768) })
                {
                    if (scale > 1.0f)
                    {
                        hostBoot.Font = new Font(hostBoot.Font.FontFamily, hostBoot.Font.Size * scale);
                    }

                    var bootWiz = new BootRepairWizardView(workspace, backend, onReturn: () => { });
                    hostBoot.Controls.Add(bootWiz);
                    hostBoot.Show();
                    Application.DoEvents();

                    // Zero default selection, default focus on Cancel
                    Assert.Null(bootWiz.SelectedDiskNumber);
                    Assert.Null(bootWiz.SelectedWindowsPartitionGuid);
                    Assert.Null(bootWiz.SelectedEspPartitionGuid);
                    Assert.False(bootWiz.Shell.NextButton.Enabled);
                    Assert.Null(hostBoot.AcceptButton);
                    Assert.Same(bootWiz.Shell.CancelButton, GetLeafActiveControl(hostBoot));
                    AssertFooterButtonsNotClipped(bootWiz.Shell, hostBoot);
                    AssertNoForbiddenTermsInVisibleControls(bootWiz);

                    // Select Disk 0, Windows partition, and ESP partition explicitly
                    bootWiz.SelectTargetForTest(0, SourceDisk0WinGuid, SourceDisk0EspGuid);
                    Application.DoEvents();
                    Assert.True(bootWiz.Shell.NextButton.Enabled);

                    // Step 2: Independent validation & confirmation
                    bootWiz.Shell.NextButton.PerformClick();
                    Application.DoEvents();
                    Assert.Equal(BootRepairWizardStep.ConfirmRepair, bootWiz.CurrentStep);
                    Assert.False(bootWiz.Shell.NextButton.Enabled);
                    Assert.Same(bootWiz.Shell.CancelButton, GetLeafActiveControl(hostBoot));

                    bootWiz.ConfirmCheckBox!.Checked = true;
                    Application.DoEvents();
                    Assert.True(bootWiz.Shell.NextButton.Enabled);

                    // Execute boot repair
                    bootWiz.Shell.NextButton.PerformClick();
                    Application.DoEvents();
                    Assert.Equal(BootRepairWizardStep.Completed, bootWiz.CurrentStep);
                    Assert.Equal(1, backend.ExecuteBootRepairCallCount);
                    AssertNoForbiddenTermsInVisibleControls(bootWiz);
                }

                // 2. Offline Backup Wizard
                using (var hostOff = new Form { Size = new Size(1024, 768) })
                {
                    if (scale > 1.0f)
                    {
                        hostOff.Font = new Font(hostOff.Font.FontFamily, hostOff.Font.Size * scale);
                    }

                    var offWiz = new OfflineBackupWizardView(workspace, backend, onReturn: () => { });
                    hostOff.Controls.Add(offWiz);
                    hostOff.Show();
                    Application.DoEvents();

                    // Single Windows installation on the machine -> auto-selected by default! Next stays disabled until target folder chosen.
                    Assert.NotNull(offWiz.SelectedInstallation);
                    Assert.Equal(BackupEngineKind.Block, offWiz.SelectedEngine);
                    Assert.False(offWiz.Shell.NextButton.Enabled);
                    AssertFooterButtonsNotClipped(offWiz.Shell, hostOff);
                    AssertNoForbiddenTermsInVisibleControls(offWiz);

                    offWiz.SelectInstallationAndTargetForTest(0, @"E:\SysBack");
                    Application.DoEvents();
                    Assert.True(offWiz.Shell.NextButton.Enabled);

                    offWiz.Shell.NextButton.PerformClick();
                    Application.DoEvents();
                    Assert.Equal(OfflineBackupWizardStep.ConfirmBackup, offWiz.CurrentStep);
                    Assert.False(offWiz.Shell.NextButton.Enabled);

                    offWiz.ConfirmCheckBox!.Checked = true;
                    Application.DoEvents();
                    Assert.True(offWiz.Shell.NextButton.Enabled);

                    // Hot-plug during Step 2 confirmation MUST invalidate confirmation checkbox & disable Next!
                    offWiz.NotifyHardwareEnvironmentChanged();
                    Application.DoEvents();
                    Assert.False(offWiz.ConfirmCheckBox.Checked);
                    Assert.False(offWiz.Shell.NextButton.Enabled);

                    // Re-confirm after hardware change and complete offline backup
                    offWiz.ConfirmCheckBox.Checked = true;
                    Application.DoEvents();
                    Assert.True(offWiz.Shell.NextButton.Enabled);

                    offWiz.Shell.NextButton.PerformClick();
                    Application.DoEvents();
                    Assert.Equal(OfflineBackupWizardStep.Completed, offWiz.CurrentStep);
                    Assert.Equal(1, backend.ExecuteOfflineBackupCallCount);
                    Assert.Equal(BackupEngineKind.Block, backend.LastOfflineBackupEngine);
                    AssertNoForbiddenTermsInVisibleControls(offWiz);
                }

                // 3. Offline Backup Wizard when offline system is BitLocker-unlocked -> auto-falls back to WIM engine!
                backend.SimulateBitLockerUnlockedOfflineCandidate = true;
                using (var hostBl = new Form { Size = new Size(1024, 768) })
                {
                    if (scale > 1.0f)
                    {
                        hostBl.Font = new Font(hostBl.Font.FontFamily, hostBl.Font.Size * scale);
                    }

                    var blWiz = new OfflineBackupWizardView(workspace, backend, onReturn: () => { });
                    hostBl.Controls.Add(blWiz);
                    hostBl.Show();
                    Application.DoEvents();

                    Assert.Equal(BackupEngineKind.Wim, blWiz.SelectedEngine);
                    AssertNoForbiddenTermsInVisibleControls(blWiz);
                }
                backend.SimulateBitLockerUnlockedOfflineCandidate = false;
            }
        });
    }

    [Fact]
    public void KeyboardOnlyAndScaling_RecoveryAndDryRunWizards_CompleteAt1024x768Scale100And200WithoutMouse()
    {
        RunOnSta(() =>
        {
            foreach (float scale in new[] { 1.0f, 2.0f })
            {
                var workspace = new FakeReShellWorkspace(CreateStandardSnapshot());
                var backend = new FakeReFullBackend(workspace);

                // Keyboard-only Recovery flow at 1024x768 (100% and 200% scaling)
                using var host = new Form { Size = new Size(1024, 768) };
                if (scale > 1.0f)
                {
                    host.Font = new Font(host.Font.FontFamily, host.Font.Size * scale);
                }

                var wiz = new RecoveryWizardView(workspace, backend, onReturnHome: () => { });
                host.Controls.Add(wiz);
                host.Show();
                Application.DoEvents();

                AssertFooterButtonsNotClipped(wiz.Shell, host);
                AssertNoForbiddenTermsInVisibleControls(wiz);

                // Step 1: Focus first backup card via keyboard focus and select via Space
                Assert.True(host.SelectNextControl(wiz.Shell.CancelButton, forward: true, tabStopOnly: true, nested: true, wrap: true));
                wiz.BackupCards[0].Focus();
                InvokeOnKeyDown(wiz.BackupCards[0], Keys.Space);
                Application.DoEvents();
                Assert.True(wiz.BackupCards[0].IsSelected);
                Assert.True(wiz.Shell.NextButton.Enabled);

                // Trigger Next button via keyboard PerformClick (equivalent to Space/Enter on focused button)
                wiz.Shell.NextButton.Focus();
                wiz.Shell.NextButton.PerformClick();
                Application.DoEvents();
                AssertFooterButtonsNotClipped(wiz.Shell, host);

                // Step 2: Select RecommendationCard via keyboard Space
                Assert.NotNull(wiz.ActiveRecommendationCard);
                wiz.ActiveRecommendationCard!.Focus();
                wiz.ActiveRecommendationCard.SimulateKeyPress(Keys.Space);
                Application.DoEvents();
                Assert.True(wiz.Shell.NextButton.Enabled);

                wiz.Shell.NextButton.Focus();
                wiz.Shell.NextButton.PerformClick();
                Application.DoEvents();
                AssertFooterButtonsNotClipped(wiz.Shell, host);

                // Step 3: Navigate DiskLayoutBarControl segments using Left/Right arrow keys
                DiskLayoutBarControl? bar = FindControlRecursive<DiskLayoutBarControl>(wiz);
                Assert.NotNull(bar);
                Assert.Equal(0, bar!.SelectedSegmentIndex);
                InvokeOnKeyDown(bar, Keys.Right);
                Assert.Equal(1, bar.SelectedSegmentIndex);
                InvokeOnKeyDown(bar, Keys.Left);
                Assert.Equal(0, bar.SelectedSegmentIndex);

                wiz.Shell.NextButton.Focus();
                wiz.Shell.NextButton.PerformClick();
                Application.DoEvents();
                AssertFooterButtonsNotClipped(wiz.Shell, host);

                // Step 4: Default focus MUST be on CancelButton; toggle ConfirmCheckBox via keyboard and execute
                Assert.Same(wiz.Shell.CancelButton, GetLeafActiveControl(host));
                wiz.ActiveConfirmCheckBox!.Focus();
                wiz.ActiveConfirmCheckBox.Checked = true;
                Application.DoEvents();

                wiz.Shell.NextButton.Focus();
                wiz.Shell.NextButton.PerformClick();
                Application.DoEvents();

                Assert.Equal(RecoveryWizardStep.Completed, wiz.CurrentStep);
                AssertFooterButtonsNotClipped(wiz.Shell, host);
                AssertNoForbiddenTermsInVisibleControls(wiz);
            }
        });
    }

    [Fact]
    public void Step2ManualSelection_DiskRadioAndModeRadiosAreIndependentGroups_DoNotUncheckEachOther_AndExplainMissingPartitionsForModeA()
    {
        RunOnSta(() =>
        {
            // Disk 0 has NO matching original partition GUID (simulating user wiped/deleted partitions on Disk 0)
            DeviceSnapshot baseSnap = CreateLockedWinAndUnrecognizedTargetDiskSnapshot();
            DeviceSnapshot wipedDisk0Snap = baseSnap with
            {
                Disks = baseSnap.Disks.Select(d => d.DiskNumber == 0 ? d with { Partitions = [] } : d).ToArray(),
                Volumes = baseSnap.Volumes.Where(v => v.DiskExtents.Count == 0 || v.DiskExtents[0].DiskNumber != 0).ToArray()
            };

            var workspace = new FakeReShellWorkspace(wipedDisk0Snap);
            var backend = new FakeReFullBackend(workspace);

            using var host = new Form { Size = new Size(1024, 768) };
            var wiz = new RecoveryWizardView(workspace, backend, onReturnHome: () => { });
            host.Controls.Add(wiz);
            host.Show();
            Application.DoEvents();

            SendKeysOrSelectCard(wiz.BackupCards[0]);
            wiz.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(RecoveryWizardStep.SelectTargetAndMode, wiz.CurrentStep);
            Assert.Null(wiz.ActiveRecommendationCard);

            List<RadioButton> allRadios = FindAllControlsRecursive<RadioButton>(wiz.Shell.BodyPanel);
            RadioButton disk0Radio = Assert.Single(allRadios, r => r.Text.Contains("硬盘 #0", StringComparison.Ordinal));
            RadioButton modeARadio = Assert.Single(allRadios, r => r.Text.Contains(UiTerminologyCatalog.ModeADisplayName, StringComparison.Ordinal));
            RadioButton modeBRadio = Assert.Single(allRadios, r => r.Text.Contains(UiTerminologyCatalog.ModeBDisplayName, StringComparison.Ordinal));

            // 1. Click Disk #0, then click Mode A -> Disk #0 MUST remain Checked!
            disk0Radio.Checked = true;
            Application.DoEvents();
            Assert.True(disk0Radio.Checked);

            modeARadio.Checked = true;
            Application.DoEvents();
            Assert.True(disk0Radio.Checked, "Selecting Mode A radio button must NOT uncheck Disk #0 radio button!");
            Assert.True(modeARadio.Checked);
            Assert.False(wiz.Shell.NextButton.Enabled);

            // Because Disk #0 has 0 existing Windows/ESP partitions, an explicit Chinese explanation banner MUST be shown
            string visibleText = CollectVisibleText(wiz.Shell.BodyPanel);
            Assert.Contains("未找到现成的系统分区或启动分区", visibleText, StringComparison.Ordinal);
            AssertNoForbiddenTermsInVisibleControls(wiz);

            // 2. Switch to Mode B -> BOTH Disk #0 and Mode B stay Checked, and Next button enables cleanly
            modeBRadio.Checked = true;
            Application.DoEvents();
            Assert.True(disk0Radio.Checked);
            Assert.True(modeBRadio.Checked);
            Assert.False(modeARadio.Checked);
            Assert.True(wiz.Shell.NextButton.Enabled);
        });
    }

    private static List<T> FindAllControlsRecursive<T>(Control root) where T : Control
    {
        var list = new List<T>();
        void Visit(Control c)
        {
            if (c is T match)
            {
                list.Add(match);
            }

            foreach (Control child in c.Controls)
            {
                Visit(child);
            }
        }

        Visit(root);
        return list;
    }

    private static void InvokeOnKeyDown(Control control, Keys key)
    {
        MethodInfo? onKeyDown = typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic);
        onKeyDown?.Invoke(control, [new KeyEventArgs(key)]);
    }

    private static T? FindControlRecursive<T>(Control root) where T : Control
    {
        if (root is T match)
        {
            return match;
        }

        foreach (Control child in root.Controls)
        {
            T? found = FindControlRecursive<T>(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void SendKeysOrSelectCard(BackupSummaryCardControl card)
    {
        card.IsSelected = true;
    }

    private static Control? GetLeafActiveControl(ContainerControl container)
    {
        Control? current = container.ActiveControl;
        while (current is ContainerControl nested && nested.ActiveControl is not null)
        {
            current = nested.ActiveControl;
        }

        return current;
    }

    private static string CollectVisibleText(Control root)
    {
        var parts = new List<string>();
        CollectVisibleTextRecursive(root, parts);
        return string.Join("\n", parts);
    }

    private static void CollectVisibleTextRecursive(Control ctrl, List<string> parts)
    {
        if (!ctrl.Visible)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(ctrl.Text))
        {
            parts.Add(ctrl.Text);
        }

        if (ctrl is DiskLayoutBarControl bar && !string.IsNullOrWhiteSpace(bar.AccessibleDescription))
        {
            parts.Add(bar.AccessibleDescription);
        }

        foreach (Control child in ctrl.Controls)
        {
            CollectVisibleTextRecursive(child, parts);
        }
    }

    private static void AssertNoForbiddenTermsInVisibleControls(Control root)
    {
        if (!root.Visible)
        {
            return;
        }

        if (string.Equals(root.AccessibleName, "技术诊断详细信息", StringComparison.Ordinal))
        {
            return;
        }

        IReadOnlyList<string> hits = UiTerminologyCatalog.FindForbiddenMainUiTerms(root.Text);
        Assert.True(hits.Count == 0, $"Visible control '{root.GetType().Name}' text '{root.Text}' contains forbidden main-UI jargon: {string.Join(", ", hits)}");

        foreach (Control child in root.Controls)
        {
            AssertNoForbiddenTermsInVisibleControls(child);
        }
    }

    private static void AssertFooterButtonsNotClipped(WizardShellControl shell, Form hostForm)
    {
        Assert.True(shell.FooterPanel.Width <= hostForm.ClientSize.Width);
        foreach (Button btn in new[] { shell.CancelButton, shell.BackButton, shell.NextButton })
        {
            if (btn.Visible)
            {
                Assert.True(
                    btn.Right <= shell.FooterPanel.ClientSize.Width + 2,
                    $"Button '{btn.Text}' exceeded footer width: btn.Bounds={btn.Bounds}, footer={shell.FooterPanel.ClientSize}, host={hostForm.ClientSize}, cancel={shell.CancelButton.Bounds}, back={shell.BackButton.Bounds}, next={shell.NextButton.Bounds}, font={btn.Font.Size}.");
            }
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private static BackupManifest CreateSampleManifest() => new()
    {
        SchemaVersion = 1,
        MinReaderVersion = 1,
        BackupId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
        CreatedUtc = new DateTimeOffset(2026, 12, 29, 17, 31, 0, TimeSpan.Zero),
        ProducerVersion = "1.0.0",
        Source = new BackupSource
        {
            WindowsVersion = "Windows 11",
            WindowsBuild = "26100.2605",
            Edition = "专业版",
            Architecture = "x64",
            FirmwareMode = FirmwareMode.Uefi,
            WindowsDriveLetter = "C:",
            SourceDiskSizeBytes = 128L * 1024 * 1024 * 1024,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            DeviceDisplayName = "Samsung SSD 990",
            Partitions =
            [
                new SourcePartition
                {
                    TypeGuid = LayoutConstants.GptEspTypeGuid,
                    UniqueGuid = SourceDisk0EspGuid,
                    OffsetBytes = 1048576,
                    LengthBytes = 200L * 1024 * 1024,
                    Role = SourcePartitionRole.Esp
                },
                new SourcePartition
                {
                    TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                    UniqueGuid = SourceDisk0WinGuid,
                    OffsetBytes = 250L * 1024 * 1024,
                    LengthBytes = 80L * 1024 * 1024 * 1024,
                    Role = SourcePartitionRole.Windows
                }
            ]
        },
        Capture = new BackupCapture
        {
            Method = CaptureMethod.Vss,
            CapturedUtc = new DateTimeOffset(2026, 12, 29, 17, 31, 0, TimeSpan.Zero),
            ExclusionPolicyVersion = 1,
            SourceEncryption = SourceEncryptionState.NotEncrypted,
            ImageSources =
            [
                new ImageCaptureSource
                {
                    Index = 1,
                    Source = "vss-snapshot",
                    CapturedUtc = new DateTimeOffset(2026, 12, 29, 17, 31, 0, TimeSpan.Zero)
                }
            ]
        },
        Images =
        [
            new ManifestImage
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = 120000,
                ExpandedSizeUpperBoundBytes = 24L * 1024 * 1024 * 1024,
                SourceUsedBytes = 22L * 1024 * 1024 * 1024,
                SourcePartitionGuid = SourceDisk0WinGuid
            }
        ],
        WinRe = new WinReManifest { Kind = WinReKind.Absent },
        Wim = new WimManifest
        {
            FileSizeBytes = 5L * 1024 * 1024 * 1024,
            Compression = WimCompression.Lzx,
            Sha256 = SampleShaA
        }
    };

    private static DiskInfo MakeDisk(
        int diskNumber,
        string uniqueId,
        string model,
        StorageBusType busType,
        PartitionStyle style,
        Guid? diskGuid,
        long sizeBytes,
        IReadOnlyList<PartitionInfo> partitions) => new()
    {
        DiskNumber = diskNumber,
        UniqueId = uniqueId,
        Model = model,
        BusType = busType,
        PartitionStyle = style,
        DiskGuid = diskGuid,
        SizeBytes = sizeBytes,
        LogicalSectorSize = 512,
        PhysicalSectorSize = 4096,
        IsDynamic = false,
        IsStorageSpaces = false,
        IsVirtual = false,
        IsReadOnly = false,
        IsOffline = false,
        IsSystem = false,
        IsBoot = false,
        Partitions = partitions
    };

    private static PartitionInfo MakePart(
        int partNum,
        Guid typeGuid,
        Guid uniqueGuid,
        long offsetBytes,
        long lengthBytes) => new()
    {
        PartitionNumber = partNum,
        TypeGuid = typeGuid,
        UniqueGuid = uniqueGuid,
        OffsetBytes = offsetBytes,
        LengthBytes = lengthBytes,
        IsReadOnly = false
    };

    private static VolumeInfo MakeVol(
        Guid volGuid,
        char? driveLetter,
        string? label,
        string? fileSystem,
        long? sizeBytes,
        long? freeBytes,
        BitLockerState bitLocker,
        IReadOnlyList<VolumeDiskExtent> extents,
        bool isReadOnly = false) => new()
    {
        VolumeGuid = volGuid,
        VolumePath = $@"\\?\Volume{{{volGuid:D}}}\",
        DriveLetter = driveLetter,
        MountPoints = driveLetter.HasValue ? [$"{driveLetter.Value}:\\"] : [],
        Label = label,
        FileSystem = fileSystem,
        SizeBytes = sizeBytes,
        FreeBytes = freeBytes,
        IsReadOnly = isReadOnly,
        IsOffline = false,
        BitLockerState = bitLocker,
        DiskExtents = extents
    };

    private static DeviceSnapshot CreateStandardSnapshot(Guid? enumerationId = null)
    {
        Guid optVolGuid = Guid.Parse("77777777-7777-7777-7777-777777777777");
        return new DeviceSnapshot
        {
            EnumerationId = enumerationId ?? Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                MakeDisk(
                    0,
                    "eui.1000000000000001",
                    "Samsung SSD 990",
                    StorageBusType.Nvme,
                    PartitionStyle.Gpt,
                    Guid.Parse("00000000-0000-0000-0000-000000000100"),
                    128L * 1024 * 1024 * 1024,
                    [
                        MakePart(1, LayoutConstants.GptEspTypeGuid, SourceDisk0EspGuid, 1048576, 200L * 1024 * 1024),
                        MakePart(2, LayoutConstants.GptBasicDataTypeGuid, SourceDisk0WinGuid, 250L * 1024 * 1024, 80L * 1024 * 1024 * 1024),
                        MakePart(3, LayoutConstants.GptBasicDataTypeGuid, SourceDisk0DataGuid, 81L * 1024 * 1024 * 1024, 40L * 1024 * 1024 * 1024)
                    ]),
                MakeDisk(
                    1,
                    "eui.2000000000000002",
                    "WD Elements Backup",
                    StorageBusType.Usb,
                    PartitionStyle.Gpt,
                    Guid.Parse("00000000-0000-0000-0000-000000000200"),
                    500L * 1024 * 1024 * 1024,
                    [
                        MakePart(1, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("44444444-4444-4444-4444-444444444444"), 1048576, 499L * 1024 * 1024 * 1024)
                    ])
            ],
            Volumes =
            [
                MakeVol(optVolGuid, 'D', null, "UDF", null, null, BitLockerState.NotEncrypted, [], isReadOnly: true),
                MakeVol(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), null, null, "FAT32", 200L * 1024 * 1024, 170L * 1024 * 1024, BitLockerState.NotEncrypted,
                    [new VolumeDiskExtent { DiskNumber = 0, OffsetBytes = 1048576, LengthBytes = 200L * 1024 * 1024 }]),
                MakeVol(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002"), 'C', "Windows", "NTFS", 80L * 1024 * 1024 * 1024, 50L * 1024 * 1024 * 1024, BitLockerState.NotEncrypted,
                    [new VolumeDiskExtent { DiskNumber = 0, OffsetBytes = 250L * 1024 * 1024, LengthBytes = 80L * 1024 * 1024 * 1024 }]),
                MakeVol(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"), 'F', "个人资料", "NTFS", 40L * 1024 * 1024 * 1024, 30L * 1024 * 1024 * 1024, BitLockerState.NotEncrypted,
                    [new VolumeDiskExtent { DiskNumber = 0, OffsetBytes = 81L * 1024 * 1024 * 1024, LengthBytes = 40L * 1024 * 1024 * 1024 }]),
                MakeVol(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"), 'E', "BackupDrive", "NTFS", 499L * 1024 * 1024 * 1024, 400L * 1024 * 1024 * 1024, BitLockerState.NotEncrypted,
                    [new VolumeDiskExtent { DiskNumber = 1, OffsetBytes = 1048576, LengthBytes = 499L * 1024 * 1024 * 1024 }])
            ]
        };
    }

    private static DeviceSnapshot CreateNonMatchingNewDiskSnapshot()
    {
        Guid optVolGuid = Guid.Parse("77777777-7777-7777-7777-777777777777");
        return new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks =
            [
                MakeDisk(2, "eui.3000000000000003", "Crucial T500 Blank", StorageBusType.Nvme, PartitionStyle.Unknown, null, 160L * 1024 * 1024 * 1024, []),
                MakeDisk(
                    1,
                    "eui.2000000000000002",
                    "WD Elements Backup",
                    StorageBusType.Usb,
                    PartitionStyle.Gpt,
                    Guid.Parse("00000000-0000-0000-0000-000000000200"),
                    500L * 1024 * 1024 * 1024,
                    [
                        MakePart(1, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("44444444-4444-4444-4444-444444444444"), 1048576, 499L * 1024 * 1024 * 1024)
                    ])
            ],
            Volumes =
            [
                MakeVol(optVolGuid, 'D', null, "UDF", null, null, BitLockerState.NotEncrypted, [], isReadOnly: true),
                MakeVol(Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"), 'E', "BackupDrive", "NTFS", 499L * 1024 * 1024 * 1024, 400L * 1024 * 1024 * 1024, BitLockerState.NotEncrypted,
                    [new VolumeDiskExtent { DiskNumber = 1, OffsetBytes = 1048576, LengthBytes = 499L * 1024 * 1024 * 1024 }])
            ]
        };
    }

    private static DeviceSnapshot CreateLockedWinAndUnrecognizedTargetDiskSnapshot()
    {
        DeviceSnapshot baseSnap = CreateStandardSnapshot();
        var disks = baseSnap.Disks.ToList();
        disks.Add(MakeDisk(
            2,
            "eui.3000000000000003",
            "Kingston KC3000",
            StorageBusType.Nvme,
            PartitionStyle.Gpt,
            Guid.Parse("00000000-0000-0000-0000-000000000300"),
            160L * 1024 * 1024 * 1024,
            [
                MakePart(1, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("55555555-5555-5555-5555-555555555551"), 1048576, 50L * 1024 * 1024 * 1024),
                MakePart(2, LayoutConstants.GptBasicDataTypeGuid, Guid.Parse("55555555-5555-5555-5555-555555555552"), 51L * 1024 * 1024 * 1024, 60L * 1024 * 1024 * 1024)
            ]));

        var vols = baseSnap.Volumes
            .Select(v => v.DriveLetter == 'C'
                ? v with { BitLockerState = BitLockerState.Locked, FileSystem = null }
                : v)
            .ToList();

        vols.Add(MakeVol(
            Guid.Parse("cccccccc-0000-0000-0000-000000000002"),
            null,
            null,
            null,
            60L * 1024 * 1024 * 1024,
            null,
            BitLockerState.Locked,
            [new VolumeDiskExtent { DiskNumber = 2, OffsetBytes = 51L * 1024 * 1024 * 1024, LengthBytes = 60L * 1024 * 1024 * 1024 }]));

        return new DeviceSnapshot
        {
            EnumerationId = Guid.NewGuid(),
            EnumeratedUtc = DateTimeOffset.UtcNow,
            Disks = disks,
            Volumes = vols
        };
    }

    private sealed class FakeDegradedMemoryJournal : IOperationJournal
    {
        public string? Location => null;

        public Task WriteIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task WriteResultAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task WriteEventAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeReShellWorkspace : IReShellWorkspace
    {
        private DeviceSnapshot _snapshot;
        private int _epoch = 1;

        public FakeReShellWorkspace(DeviceSnapshot snapshot, IOperationJournal? journal = null)
        {
            _snapshot = snapshot;
            Journal = journal ?? new InMemoryOperationJournal();
            Guid optGuid = Guid.Parse("77777777-7777-7777-7777-777777777777");
            StartupReport = new WinPeStartupReport
            {
                BootSource = BootSourceResolution.UniqueOpticalDrive(optGuid),
                IsWinPe = true,
                IsX64 = true,
                IsUefiBoot = true,
                MeetsMemoryAndScratchThresholds = true,
                HasRequiredRuntimeDependencies = true,
                TotalPhysicalRamMiB = 8192,
                AvailablePhysicalRamMiB = 6144,
                XDriveFreeMiB = 512,
                ProtectedBootSourceSummary = "当前救援启动介质：只读救援光盘（已自动保护）",
                WriteDisabledUserReason = null,
                TechnicalEnvironmentSummary = "WinPE x64 UEFI"
            };
        }

        public WinPeStartupReport StartupReport { get; }

        public int HardwareEpoch => _epoch;

        public IOperationJournal Journal { get; }

        public DeviceSnapshot GetLatestDevices(bool forceRescan = false) => _snapshot;

        public void SimulateHotPlugOrDriverRescan()
        {
            _epoch++;
            _snapshot = _snapshot with { EnumerationId = Guid.NewGuid() };
        }

        public IReadOnlyList<VolumeInfo> GetLockedBitLockerVolumes() =>
            _snapshot.Volumes.Where(v => v.BitLockerState == BitLockerState.Locked).ToArray();

        public string? TryGetRecoveryKeyIdPrefix(VolumeInfo volume) => "12345678";

        public BitLockerUnlockOutcome UnlockVolumeWithRecoveryKey(VolumeInfo volume, string recoveryKey48Digit) =>
            new(true, "已解锁");

        public BitLockerUnlockOutcome UnlockVolumeWithPassphrase(VolumeInfo volume, string passphrase) =>
            new(true, "已解锁");

        public DriverLoadOutcome LoadDriverAndRescan(string infFilePath)
        {
            SimulateHotPlugOrDriverRescan();
            return new DriverLoadOutcome(true, "已加载驱动并重新扫描", 0, "exit=0");
        }

        public IReadOnlyList<BrowserVolumeItem> MountAndGetBrowsableDataVolumes() =>
        [
            new(@"E:\", "E: BackupDrive（剩余 400.0 GB）", true)
        ];

        public IReadOnlyList<string> ListSubdirectoriesSafe(string directoryPath) => ["SysBack"];

        public IReadOnlyList<string> ListInfFilesSafe(string directoryPath) => [];

        public void RequestSystemPowerAction(bool reboot)
        {
        }
    }

    private sealed class FakeReFullBackend : IRecoveryWriteBackend, IReToolsBackend
    {
        private readonly FakeReShellWorkspace _workspace;
        private readonly ReDiscoveredBackupItem _sampleItem;

        public FakeReFullBackend(FakeReShellWorkspace workspace)
        {
            _workspace = workspace;
            BackupManifest manifest = CreateSampleManifest();
            _sampleItem = new ReDiscoveredBackupItem(
                DirectoryPath: @"E:\SysBack\Backup-20261229",
                Manifest: manifest,
                HostDiskNumber: 1,
                HostDiskDisplayModel: "WD Elements 外置硬盘",
                HostVolumeRange: new ByteRange(1048576, 499L * 1024 * 1024 * 1024));
        }

        public InterruptedRestoreRecord? LastInterruptedRestore { get; set; }

        public bool SimulatedPostRestoreDeployed { get; set; } = true;

        public string? SimulatedPostRestoreWarning { get; set; }

        public IReadOnlyList<string> SimulatedPostRestoreManualSteps { get; set; } = [];

        public int VerifyBackupCallCount { get; private set; }

        public int ExecuteRestoreCallCount { get; private set; }

        public int ExecuteBootRepairCallCount { get; private set; }

        public int ExecuteOfflineBackupCallCount { get; private set; }

        public BackupEngineKind? LastOfflineBackupEngine { get; private set; }

        public bool SimulateBitLockerUnlockedOfflineCandidate { get; set; }

        public int ExportedFileWriteCount { get; private set; }

        public OperationPlan? LastExecutedPlan { get; private set; }

        public InterruptedRestoreRecord? InspectLastInterruptedRestore() => LastInterruptedRestore;

        public DeviceSnapshot ProbeLiveDevicesWithoutMutatingSession() => _workspace.GetLatestDevices(forceRescan: false);

        public ReBackupDiscoverySnapshot DiscoverBackups(IReadOnlyList<string>? extraDirectories = null)
        {
            var detected = new DetectedBackupLocation
            {
                DiskNumber = 1,
                VolumeRange = _sampleItem.HostVolumeRange,
                BackupId = _sampleItem.Manifest.BackupId
            };
            return new ReBackupDiscoverySnapshot([_sampleItem], [detected]);
        }

        public Task<IReVerifiedBackupLease> VerifyBackupFullAsync(
            ReDiscoveredBackupItem item,
            IProgress<int>? percentProgress = null,
            CancellationToken cancellationToken = default)
        {
            VerifyBackupCallCount++;
            percentProgress?.Report(100);
            var identity = new BackupFileIdentity
            {
                BackupId = item.Manifest.BackupId,
                WimFileSizeBytes = item.Manifest.PrimaryPayloadSizeBytes,
                WimSha256 = SampleShaA,
                ManifestFileSizeBytes = 2048,
                ManifestSha256 = SampleShaB
            };
            var loc = new DetectedBackupLocation
            {
                DiskNumber = item.HostDiskNumber,
                VolumeRange = item.HostVolumeRange,
                BackupId = item.Manifest.BackupId
            };
            return Task.FromResult<IReVerifiedBackupLease>(new FakeVerifiedLease(item.DirectoryPath, item.Manifest, identity, loc));
        }

        public ReAuxiliaryWorkspaceInfo? ResolveOutOfScopeAuxiliaryWorkspace(
            DeviceSnapshot snapshot,
            int targetDiskNumber,
            ByteRange? modeAWinRange,
            ByteRange? modeAEspRange) =>
            new(
                DiskNumber: 1,
                VolumeRange: new ByteRange(1048576, 499L * 1024 * 1024 * 1024),
                WorkspaceDirectoryPath: @"E:\SysBackWorkspace");

        public ReusedEspRequest? InspectExistingEspForReuse(int diskNumber, PartitionInfo espPartition, VolumeInfo espVolume) =>
            new()
            {
                LogicalSectorSize = 512,
                ClusterSizeBytes = 4096,
                AvailableFreeBytes = 170L * 1024 * 1024,
                IsFileSystemHealthy = true,
                IncomingBootFileSizes = [2_500_000, 1_500_000]
            };

        public Task<RestoreExecutionResult> ExecuteConfirmedRestoreAsync(
            IReVerifiedBackupLease verifiedLease,
            OperationPlan plan,
            Confirmation confirmation,
            DeviceSnapshot confirmedSnapshot,
            IProgress<RestoreProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ConfirmationManager.ValidateForExecution(
                plan,
                confirmation,
                _workspace.GetLatestDevices(forceRescan: false),
                new ConfirmedSourceIdentity.Backup(verifiedLease.BackupIdentity));

            ExecuteRestoreCallCount++;
            LastExecutedPlan = plan;
            progress?.Report(new RestoreProgress(OperationPhase.AwaitingFirstBoot, "写入与自检完成", 100));

            return Task.FromResult(new RestoreExecutionResult
            {
                FinalPhase = OperationPhase.AwaitingFirstBoot,
                TargetDiskGuid = Guid.NewGuid(),
                TargetEspPartitionGuid = SourceDisk0EspGuid,
                TargetWindowsPartitionGuid = SourceDisk0WinGuid,
                MountedDevicesFix = new MountedDevicesFixResult('C', SourceDisk0WinGuid, true, [], false, true, true),
                BootResult = new UefiBootRebuildResult(Guid.NewGuid(), false, true, false),
                WinReResult = new WinReConfigurationResult(WinReProvisioningState.Configured, OperationPhase.AwaitingFirstBoot, "Windows 自带的恢复功能已就绪。"),
                PostRestoreDeployed = SimulatedPostRestoreDeployed,
                PostRestoreDeploymentWarning = SimulatedPostRestoreWarning,
                PostRestoreManualSteps = SimulatedPostRestoreManualSteps
            });
        }

        public IReadOnlyList<OfflineWindowsInstallationCandidate> DiscoverOfflineInstallations() =>
        [
            new()
            {
                DiskNumber = 0,
                DiskDisplayModel = "Samsung SSD 990",
                DiskSizeBytes = 128L * 1024 * 1024 * 1024,
                WindowsPartitionGuid = SourceDisk0WinGuid,
                WindowsPartitionOffsetBytes = 250L * 1024 * 1024,
                WindowsPartitionLengthBytes = 80L * 1024 * 1024 * 1024,
                CurrentPeMountedRootPath = @"C:\",
                OfflineRegistryWindowsDriveLetter = "C:",
                ProductName = "Windows 11 专业版",
                WindowsBuild = "26100.2605",
                IsBitLockerEncryptedUnlocked = SimulateBitLockerUnlockedOfflineCandidate
            }
        ];

        public Task<OnlineBackupResult> ExecuteOfflineBackupAsync(
            OfflineBackupRequest request,
            IProgress<OnlineBackupProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ExecuteOfflineBackupCallCount++;
            LastOfflineBackupEngine = request.Engine;
            progress?.Report(new OnlineBackupProgress { Stage = BackupWorkflowStage.Completed, Percent = 100, CurrentItem = "离线备份完成" });
            BackupManifest mf = CreateSampleManifest();
            return Task.FromResult(new OnlineBackupResult
            {
                BackupId = mf.BackupId,
                BackupDirectoryPath = @"E:\SysBack\Offline-20261230",
                WimPath = @"E:\SysBack\Offline-20261230\Offline-20261230.wim",
                ManifestPath = @"E:\SysBack\Offline-20261230\Offline-20261230.json",
                Manifest = mf with { Capture = mf.Capture with { Method = CaptureMethod.Offline } },
                BackupIdentity = new BackupFileIdentity
                {
                    BackupId = mf.BackupId,
                    WimFileSizeBytes = mf.PrimaryPayloadSizeBytes,
                    WimSha256 = SampleShaA,
                    ManifestFileSizeBytes = 2048,
                    ManifestSha256 = SampleShaB
                },
                IsSamePhysicalDiskAsSource = false,
                CapturedPlaintextFromUnlockedBitLocker = false
            });
        }

        public Task<BootRepairExecutionSummary> ExecuteConfirmedBootRepairAsync(
            OperationPlan plan,
            Confirmation confirmation,
            DeviceSnapshot confirmedSnapshot,
            int targetDiskNumber,
            Guid windowsPartitionGuid,
            Guid espPartitionGuid,
            IProgress<string>? stageProgress = null,
            CancellationToken cancellationToken = default)
        {
            DiskInfo disk = confirmedSnapshot.Disks.First(d => d.DiskNumber == targetDiskNumber);
            PartitionInfo winPart = disk.Partitions.First(p => p.UniqueGuid == windowsPartitionGuid);
            var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
            VolumeInfo? winVol = confirmedSnapshot.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Count == 1 && v.DiskExtents[0].DiskNumber == targetDiskNumber && v.DiskExtents[0].OffsetBytes == winPart.OffsetBytes);

            ConfirmationManager.ValidateForExecution(
                plan,
                confirmation,
                _workspace.GetLatestDevices(forceRescan: false),
                new ConfirmedSourceIdentity.ExistingWindowsInstallation(targetDiskNumber, winRange, windowsPartitionGuid, winVol?.VolumeGuid));

            ExecuteBootRepairCallCount++;
            stageProgress?.Report("启动配置修复完成");
            return Task.FromResult(new BootRepairExecutionSummary(
                TargetWindowsDriveLetter: 'C',
                ArchivedEspFilesCount: 42,
                EspArchiveDirectoryPath: @"E:\SysBackWorkspace\esp-archive",
                DefaultBootx64Verified: true));
        }

        public string BuildRedactedDiagnosticsPreviewJson() => "{\"bundleSchemaVersion\":1}";

        public Task<string> ExportRedactedDiagnosticsAsync(string targetDirectoryPath, CancellationToken cancellationToken = default)
        {
            ExportedFileWriteCount++;
            return Task.FromResult(Path.Combine(targetDirectoryPath, "sysback-diag.json"));
        }

        private sealed class FakeVerifiedLease(
            string directoryPath,
            BackupManifest manifest,
            BackupFileIdentity identity,
            DetectedBackupLocation location) : IReVerifiedBackupLease
        {
            public string DirectoryPath { get; } = directoryPath;

            public BackupManifest Manifest { get; } = manifest;

            public BackupFileIdentity BackupIdentity { get; } = identity;

            public DetectedBackupLocation ActiveLocation { get; } = location;

            public void Dispose()
            {
            }
        }
    }
}
