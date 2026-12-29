using System.Drawing;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Windows.Forms;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using Xunit;

namespace SysBack.UI.Tests.Controls;

public sealed class SharedUiControlsTests
{
    [Fact]
    public void UiAssembly_NeverUsesShellFileDialogsOrDeviceApis()
    {
        Assembly uiAssembly = typeof(WizardShellControl).Assembly;

        string[] forbiddenRefs = ["SysBack.Windows", "System.Management", "Microsoft.Management.Infrastructure"];
        string[] badRefs = uiAssembly.GetReferencedAssemblies()
            .Select(r => r.Name ?? string.Empty)
            .Where(name => forbiddenRefs.Any(f => name.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Assert.Empty(badRefs);

        using FileStream stream = File.OpenRead(uiAssembly.Location);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();

        string[] forbiddenDialogTypes = ["OpenFileDialog", "SaveFileDialog", "FolderBrowserDialog", "FileDialog", "DriveInfo"];
        var violations = new List<string>();

        foreach (TypeReferenceHandle handle in reader.TypeReferences)
        {
            TypeReference tr = reader.GetTypeReference(handle);
            string typeName = reader.GetString(tr.Name);
            if (forbiddenDialogTypes.Contains(typeName, StringComparer.Ordinal))
            {
                violations.Add(typeName);
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void RecommendationCard_StartsUnselectedAndActivatesViaKeyboardSpace()
    {
        RunOnSta(() =>
        {
            using var form = CreateTestHostForm(1024, 768);
            var card = new RecommendationCardControl
            {
                Dock = DockStyle.Top,
                PlanTitle = UiTerminologyCatalog.ModeADisplayName,
                MatchExplanation = "已确认这是备份原来的那块硬盘（Samsung SSD 990 · 1863 GB）。",
                ImpactSummary = "将更新启动分区并覆盖 C: Windows 系统分区；保留 D: 个人资料不变。",
            };
            form.Controls.Add(card);
            form.CreateControl();
            card.CreateControl();

            // Must NEVER be pre-selected!
            Assert.False(card.IsSelected);

            card.SimulateKeyPress(Keys.Space);
            Assert.True(card.IsSelected);
        });
    }

    [Fact]
    public void DiskLayoutBar_UsesNonColorOnlyEncodingAndSupportsKeyboardSegmentInspection()
    {
        RunOnSta(() =>
        {
            using var form = CreateTestHostForm(1024, 768);
            var bar = new DiskLayoutBarControl
            {
                Dock = DockStyle.Top,
            };
            bar.SetDiskLayout(
                diskTitle: "Samsung SSD 990 · 1863 GB（内置硬盘）",
                segments:
                [
                    new DiskBarSegmentViewModel("启动分区", "200 MB", 200, DiskSegmentImpactKind.Updated),
                    new DiskBarSegmentViewModel("C: Windows 系统", "100 GB", 102_400, DiskSegmentImpactKind.Cleared),
                    new DiskBarSegmentViewModel("D: 个人资料", "1762 GB", 1_804_288, DiskSegmentImpactKind.Preserved),
                    new DiskBarSegmentViewModel("分区 #4", "500 MB", 500, DiskSegmentImpactKind.Uninspectable),
                ]);

            form.Controls.Add(bar);
            form.CreateControl();

            // Every impact kind has a distinct symbol + pattern + Chinese status label (not color alone!)
            var badges = Enum.GetValues<DiskSegmentImpactKind>()
                .Select(DiskLayoutBarControl.GetVisualBadgeDescriptor)
                .ToList();
            Assert.Equal(4, badges.Select(b => b.SymbolPrefix).Distinct().Count());
            Assert.Equal(4, badges.Select(b => b.PatternKind).Distinct().Count());
            Assert.All(badges, b => Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(b.ChineseStatusLabel)));

            Assert.Equal(0, bar.SelectedSegmentIndex);
            bar.MoveSegmentSelection(delta: 1);
            Assert.Equal(1, bar.SelectedSegmentIndex);
            Assert.Contains("将被清空", bar.SelectedSegmentSummaryText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void FourDigitConfirmAndWizardShell_DefaultFocusSafeCancelAndLockBackDuringWrite()
    {
        RunOnSta(() =>
        {
            using var form = CreateTestHostForm(1024, 768);
            var wizard = new WizardShellControl { Dock = DockStyle.Fill };
            var confirm = new FourDigitConfirmControl("Crucial T500 · 1000 GB", expectedCode: "7392")
            {
                Dock = DockStyle.Top,
            };

            wizard.BodyPanel.Controls.Add(confirm);
            form.Controls.Add(wizard);
            form.Show();

            wizard.ApplyConfirmationPageSafety(form);

            // Default focus MUST be on Cancel button, and Form.AcceptButton MUST be null!
            Assert.Null(form.AcceptButton);
            Assert.Same(wizard.CancelButton, GetLeafActiveControl(form));

            Assert.False(confirm.IsCodeMatched);
            confirm.EnterDigits("73a9"); // non-digit filtered -> "739"
            Assert.Equal("739", confirm.EnteredText);
            Assert.False(confirm.IsCodeMatched);

            confirm.EnterDigits("7392");
            Assert.True(confirm.IsCodeMatched);

            // Once disk write begins, Back button disappears immediately
            Assert.True(wizard.BackButton.Visible);
            wizard.LockNavigationDuringWrite();
            Assert.False(wizard.BackButton.Visible);
        });
    }

    [Fact]
    public void RecoveryKeyInput_AutoGroupsValidatesMod11AndClearsSensitiveMemory()
    {
        RunOnSta(() =>
        {
            using var form = CreateTestHostForm(1024, 768);
            var keyControl = new RecoveryKeyInputControl(keyIdPrefix8: "A1B2C3D4")
            {
                Dock = DockStyle.Top,
            };
            form.Controls.Add(keyControl);
            form.Show();

            Assert.Contains("A1B2C3D4", keyControl.GuidanceText, StringComparison.Ordinal);
            Assert.Contains("https://aka.ms/myrecoverykey", keyControl.GuidanceText, StringComparison.Ordinal);

            keyControl.SetFullRecoveryKeyInput("110000-220000-330001-440000-550000-660000-121000-242000");
            Assert.False(keyControl.IsValidRecoveryKey);
            Assert.Contains("第 3 组", keyControl.ValidationStatusText, StringComparison.Ordinal);

            keyControl.SetFullRecoveryKeyInput("110000220000330000440000550000660000121000242000");
            Assert.True(keyControl.IsValidRecoveryKey);

            keyControl.ClearSensitiveInput();
            Assert.False(keyControl.IsValidRecoveryKey);
            Assert.Equal(string.Empty, keyControl.GetNormalized48Digits());
        });
    }

    [Fact]
    public void VolumeDirectoryBrowserAndStructuredError_SupportChinesePathsKeyboardAnd1024x768At100And200PercentScale()
    {
        RunOnSta(() =>
        {
            var volumes = new List<BrowserVolumeItem>
            {
                new("E:", "WD Elements 外置移动硬盘 · 剩余 412 GB（推荐）", IsSelectable: true),
                new("C:", "Windows 系统分区（正在备份，不可选）", IsSelectable: false),
            };

            var foldersByPath = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [@"E:\"] = ["SysBack", "家庭照片备份"],
                [@"E:\SysBack"] = ["20261229-办公系统镜像"],
            };

            foreach (float scaleFactor in new[] { 1.0f, 2.0f })
            {
                using var form = CreateTestHostForm(1024, 768);
                var wizard = new WizardShellControl
                {
                    Dock = DockStyle.Fill,
                    HeaderTitle = "恢复这台电脑 · 选择系统备份位置",
                    StepText = "第 1 步（共 4 步）",
                };

                var browser = new VolumeDirectoryBrowserControl(
                    volumes,
                    path => foldersByPath.GetValueOrDefault(path, []))
                {
                    Dock = DockStyle.Top,
                };

                UserErrorMessage errMsg = ErrorMessageCatalog.Format(
                    new SysBackError
                    {
                        Id = SysBackErrorId.InsufficientSpace,
                        NativeErrorCode = 112,
                        Phase = OperationPhase.Verified,
                    },
                    OperationKind.RestoreModeB,
                    wasWriteStarted: false,
                    spaceBudgetText: "至少需要 64.0 GB，当前可用 40.0 GB，还差 24.0 GB");

                var errorControl = new StructuredErrorControl(errMsg)
                {
                    Dock = DockStyle.Top,
                };

                var backupCard = new BackupSummaryCardControl
                {
                    Dock = DockStyle.Top,
                    BackupTitle = "2026-12-29 17:31 · Windows 11 专业版 (24H2)",
                    BackupMeta = "大小：14.2 GB · 所在硬盘：WD Elements 外置硬盘",
                    VerificationBadge = "[✓ 已通过完整性检查]",
                    UserNote = "装好常用办公软件后的干净系统",
                };

                var progress = new OperationProgressControl
                {
                    Dock = DockStyle.Top,
                };
                progress.UpdateProgress("正在保存 Windows 系统文件", percent: null, remainingEstimateText: null, isDegradedJournal: true);

                wizard.BodyPanel.Controls.Add(progress);
                wizard.BodyPanel.Controls.Add(backupCard);
                wizard.BodyPanel.Controls.Add(errorControl);
                wizard.BodyPanel.Controls.Add(browser);
                form.Controls.Add(wizard);

                if (scaleFactor > 1.0f)
                {
                    form.Font = new Font(form.Font.FontFamily, form.Font.Size * scaleFactor);
                    form.Size = new Size(1024, 768);
                }

                form.Show();
                form.PerformLayout();

                // Verify footer buttons fit completely inside 1024x768 without horizontal overflow or clipping
                Assert.True(wizard.FooterPanel.Width <= form.ClientSize.Width);
                Assert.True(wizard.NextButton.Right <= wizard.FooterPanel.ClientSize.Width);
                Assert.True(wizard.CancelButton.Left >= 0);
                Assert.True(wizard.CancelButton.Height >= wizard.CancelButton.Font.Height);

                // Verify Chinese directory browsing without Shell dialogs
                browser.SelectVolumeByRoot("E:");
                browser.EnterSubdirectory("SysBack");
                browser.EnterSubdirectory("20261229-办公系统镜像");
                Assert.Equal(@"E:\SysBack\20261229-办公系统镜像", browser.CurrentPath);
                browser.NavigateUp();
                Assert.Equal(@"E:\SysBack", browser.CurrentPath);

                // StructuredErrorControl focuses safe cancel/return button and hides technical details initially
                errorControl.FocusSafeDefaultButton(form);
                Assert.Same(errorControl.CancelOrReturnButton, GetLeafActiveControl(form));
                Assert.False(errorControl.IsDetailsExpanded);
                Assert.Contains("仍在进行", progress.StatusDetailText, StringComparison.Ordinal);
            }
        });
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

    private static Form CreateTestHostForm(int width, int height) =>
        new()
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None,
            ClientSize = new Size(width, height),
            AutoScaleMode = AutoScaleMode.Dpi,
        };

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (caught is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(caught).Throw();
        }
    }
}
