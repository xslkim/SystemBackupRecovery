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

            // Once execution/disk write begins, both Back and Next buttons disappear and disable immediately
            wizard.NextButton.Visible = true;
            wizard.NextButton.Enabled = true;
            Assert.True(wizard.BackButton.Visible);
            wizard.LockNavigationDuringWrite();
            Assert.False(wizard.BackButton.Visible);
            Assert.False(wizard.BackButton.Enabled);
            Assert.False(wizard.NextButton.Visible);
            Assert.False(wizard.NextButton.Enabled);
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
                Assert.True(
                    wizard.FooterPanel.Width <= form.ClientSize.Width,
                    $"FooterPanel.Width ({wizard.FooterPanel.Width}) > form.ClientSize.Width ({form.ClientSize.Width}) at scale={scaleFactor}");
                Assert.True(
                    wizard.NextButton.Right <= wizard.FooterPanel.ClientSize.Width,
                    $"NextButton.Right ({wizard.NextButton.Right}) > FooterPanel.ClientSize.Width ({wizard.FooterPanel.ClientSize.Width}), form.Size={form.Size}, form.ClientSize={form.ClientSize}, scale={scaleFactor}, dpi={form.DeviceDpi}");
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

    [Fact]
    public void StructuredErrorControl_LongWrappedChineseText_NeverClipsActionButtonsAt100And200PercentScale()
    {
        RunOnSta(() =>
        {
            foreach ((int w, int h, float scale) in new[] { (860, 520, 1.0f), (1024, 768, 1.0f), (1024, 768, 2.0f) })
            {
                using var form = CreateTestHostForm(w, h);
                var wizard = new WizardShellControl
                {
                    Dock = DockStyle.Fill,
                    HeaderTitle = "制作救援 U 盘",
                    StepText = "操作未能完成",
                };

                var longMsg = new UserErrorMessage
                {
                    ErrorId = SysBackErrorId.VersionUnsupported,
                    Title = "本机启动工具未就绪，或当前设备格式暂不支持制作救援 U 盘",
                    WhatHappened = "这份说明故意模拟多行自动换行场景：本机尚未安装完整配套的微软启动工具组件，或者网络下载过程中部分组件未能完成配置，导致暂时无法在本机直接生成救援启动环境文件。",
                    DiskModificationStatus = "[✓ 未改动] 未对任何 U 盘或电脑硬盘执行清空或写入，盘内原有分区和全部文件均保持原样。",
                    WhatToDoNext = "请点击下方按钮返回第 1 步重新自动下载安装配套的微软启动工具；若当前电脑无法连接互联网，也可以导入另一台电脑已生成的救援文件目录。",
                    PrimaryActionText = "返回重新准备(&R)",
                    CancelOrReturnActionText = "返回首页(&H)",
                    TechnicalSummary = "ErrorId=VersionUnsupported | Task=UsbMedia | Phase=Verified | NativeCode=none\nDetail=Synthetic multi-line wrapping regression test",
                };

                var errorControl = new StructuredErrorControl(longMsg)
                {
                    Dock = DockStyle.Top,
                };

                wizard.BodyPanel.Controls.Add(errorControl);
                form.Controls.Add(wizard);

                if (scale > 1.0f)
                {
                    form.Font = new Font(form.Font.FontFamily, form.Font.Size * scale);
                    form.ClientSize = new Size(w, h);
                }

                form.Show();
                form.PerformLayout();
                Application.DoEvents();

                // Action buttons inside StructuredErrorControl must NEVER be clipped by the card's bottom border!
                Point cancelBottomInError = errorControl.PointToClient(
                    errorControl.CancelOrReturnButton.Parent!.PointToScreen(
                        new Point(errorControl.CancelOrReturnButton.Left, errorControl.CancelOrReturnButton.Bottom)));
                Point primaryBottomInError = errorControl.PointToClient(
                    errorControl.PrimaryActionButton.Parent!.PointToScreen(
                        new Point(errorControl.PrimaryActionButton.Left, errorControl.PrimaryActionButton.Bottom)));

                Assert.True(
                    cancelBottomInError.Y <= errorControl.ClientSize.Height,
                    $"CancelOrReturnButton bottom ({cancelBottomInError.Y}) exceeded StructuredErrorControl client height ({errorControl.ClientSize.Height}) at {w}x{h} scale={scale}.");
                Assert.True(
                    primaryBottomInError.Y <= errorControl.ClientSize.Height,
                    $"PrimaryActionButton bottom ({primaryBottomInError.Y}) exceeded StructuredErrorControl client height ({errorControl.ClientSize.Height}) at {w}x{h} scale={scale}.");

                var dlProgress = new OperationProgressControl { Dock = DockStyle.Top };
                wizard.BodyPanel.Controls.Add(dlProgress);
                dlProgress.UpdateDetailedProgress(
                    "正在下载并安装救援启动环境文件（48%）…",
                    percent: 48,
                    transferMetricsText: "已下载并写入 780 MB / 约 1,650 MB · 11.4 MB/s",
                    timeEstimateOrElapsed: "已用时 01:12",
                    stages:
                    [
                        new ProgressStageBadge("1. 核验官方引导程序", IsCompleted: true, IsActive: false),
                        new ProgressStageBadge("2. 下载并安装启动环境", IsCompleted: false, IsActive: true),
                        new ProgressStageBadge("3. 核对工具完整性", IsCompleted: false, IsActive: false),
                    ],
                    bannerMode: ProgressBannerMode.NetworkDownload);
                form.PerformLayout();

                Assert.Equal("48%", dlProgress.BigPercentText);
                Assert.Contains("780 MB", dlProgress.StatusDetailText, StringComparison.Ordinal);
                Assert.Contains("01:12", dlProgress.StatusDetailText, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public void VolumeDirectoryBrowser_FullMode_ListsFilesAndFolders_FiltersHidden_SupportsSingleClickSelect_AndManagementCallbacks()
    {
        RunOnSta(() =>
        {
            var volumes = new List<BrowserVolumeItem>
            {
                new("E:", "E: 备份盘（剩余 412 GB）", IsSelectable: true),
                new("C:", "C: 系统盘（不可选）", IsSelectable: false),
            };

            var dirEntries = new Dictionary<string, List<BrowserFileSystemEntry>>(StringComparer.OrdinalIgnoreCase)
            {
                [@"E:\"] =
                [
                    new BrowserFileSystemEntry("SysBack", @"E:\SysBack", BrowserEntryKind.Directory, null, DateTimeOffset.Now),
                    new BrowserFileSystemEntry("隐藏文件夹", @"E:\隐藏文件夹", BrowserEntryKind.Directory, null, DateTimeOffset.Now, IsHiddenOrSystem: true),
                    new BrowserFileSystemEntry("nvme.inf", @"E:\nvme.inf", BrowserEntryKind.File, 4096, DateTimeOffset.Now),
                    new BrowserFileSystemEntry("readme.txt", @"E:\readme.txt", BrowserEntryKind.File, 1024, DateTimeOffset.Now),
                ],
                [@"E:\SysBack"] =
                [
                    new BrowserFileSystemEntry("backup.wim", @"E:\SysBack\backup.wim", BrowserEntryKind.File, 1024L * 1024 * 512, DateTimeOffset.Now),
                ],
            };

            var callbacks = new BrowserFileSystemCallbacks(
                ListEntries: (dir, includeHidden) =>
                {
                    if (!dirEntries.TryGetValue(dir, out List<BrowserFileSystemEntry>? list))
                    {
                        return [];
                    }

                    return list.Where(e => includeHidden || !e.IsHiddenOrSystem).ToArray();
                },
                CreateDirectory: (parent, name) =>
                {
                    string full = parent.EndsWith('\\') ? parent + name : parent + @"\" + name;
                    dirEntries[parent].Add(new BrowserFileSystemEntry(name, full, BrowserEntryKind.Directory, null, DateTimeOffset.Now));
                    dirEntries[full] = [];
                    return new BrowserOperationResult(true, ResultPath: full);
                },
                RenameEntry: (fullPath, newName) =>
                {
                    string parent = Path.GetDirectoryName(fullPath) ?? @"E:\";
                    if (parent.Length == 2 && parent[1] == ':')
                    {
                        parent += @"\";
                    }

                    List<BrowserFileSystemEntry> list = dirEntries[parent];
                    int idx = list.FindIndex(e => string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0)
                    {
                        return new BrowserOperationResult(false, "Not found");
                    }

                    string nextPath = parent.EndsWith('\\') ? parent + newName : parent + @"\" + newName;
                    list[idx] = list[idx] with { Name = newName, FullPath = nextPath };
                    return new BrowserOperationResult(true, ResultPath: nextPath);
                },
                DeleteEntry: (fullPath, _) =>
                {
                    string parent = Path.GetDirectoryName(fullPath) ?? @"E:\";
                    if (parent.Length == 2 && parent[1] == ':')
                    {
                        parent += @"\";
                    }

                    dirEntries[parent].RemoveAll(e => string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
                    return new BrowserOperationResult(true);
                });

            using var form = CreateTestHostForm(900, 560);
            var browser = new VolumeDirectoryBrowserControl(volumes, callbacks) { Dock = DockStyle.Fill };
            form.Controls.Add(browser);
            form.Show();

            Assert.True(browser.SelectVolumeByRoot("E:"));
            Assert.Equal(@"E:\", browser.CurrentPath);

            // Default hides hidden items -> 3 visible (SysBack, nvme.inf, readme.txt)
            Assert.Equal(3, browser.VisibleEntries.Count);

            // Toggle show hidden -> 4 visible
            browser.IncludeHiddenAndSystem = true;
            Assert.Equal(4, browser.VisibleEntries.Count);

            // Search filter narrows down cleanly
            browser.SearchFilterText = "inf";
            Assert.Single(browser.VisibleEntries);
            Assert.Equal("nvme.inf", browser.VisibleEntries[0].Name);
            browser.SearchFilterText = string.Empty;

            // Single-click folder updates EffectiveSelectedDirectoryPath without entering it
            Assert.True(browser.SelectEntryByName("SysBack"));
            Assert.Equal(@"E:\", browser.CurrentPath);
            Assert.Equal(@"E:\SysBack", browser.EffectiveSelectedDirectoryPath);

            // Single-click file updates SelectedFilePath
            Assert.True(browser.SelectEntryByName("nvme.inf"));
            Assert.Equal(@"E:\nvme.inf", browser.SelectedFilePath);

            // Create -> Rename -> Delete round-trip
            Assert.True(browser.TryCreateNewFolder("新文件夹").Succeeded);
            Assert.Equal("新文件夹", browser.SelectedEntry?.Name);
            Assert.True(browser.TryRenameSelected("备份专柜").Succeeded);
            Assert.Equal("备份专柜", browser.SelectedEntry?.Name);
            Assert.True(browser.TryDeleteSelected().Succeeded);
            Assert.DoesNotContain(browser.VisibleEntries, e => e.Name == "备份专柜");

            // NavigateToDirectoryIfWithinVolume walks existing folders cleanly and stops at deepest existing parent
            Assert.True(browser.NavigateToDirectoryIfWithinVolume(@"E:\SysBack\NotYetCreatedSub"));
            Assert.Equal(@"E:\SysBack", browser.CurrentPath);

            // Hover tooltips on browser contain zero forbidden technical terms
            foreach (string tip in HoverHelp.CollectAllBoundHoverTexts(browser))
            {
                Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(tip));
            }
        });
    }

    [Fact]
    public void HoverHelpAndIconActionTile_BindAndExposeCleanChineseTooltipsWithoutForbiddenTerms()
    {
        RunOnSta(() =>
        {
            using var form = CreateTestHostForm(900, 600);
            var tile = new IconActionTileButton(
                FeatureIconKind.UsbDrive,
                "制作救援盘(&2)",
                "制作可启动的救援 U 盘，电脑无法开机或换新硬盘时用于离线恢复。");
            var pill = new StatusPillControl("✓ 已保护", StatusPillTone.Safe, "当前启动盘已锁定保护，不会被误选为恢复目标。");

            form.Controls.Add(tile);
            form.Controls.Add(pill);
            form.Show();

            IReadOnlyList<string> bound = HoverHelp.CollectAllBoundHoverTexts(form);
            Assert.Equal(2, bound.Count);
            Assert.All(bound, tip => Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(tip)));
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
