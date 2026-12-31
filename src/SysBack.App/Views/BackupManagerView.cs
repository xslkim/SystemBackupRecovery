using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SysBack.App.Services;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Backups;

namespace SysBack.App.Views;

/// <summary>
/// B1–B3 查看我的备份、完整检查完整性与安全删除界面（普通权限即可浏览与完整校验；docs/ux/app-flows-and-wireframes.md、TASKS.md T24）。
/// </summary>
public sealed class BackupManagerView : UserControl
{
    private readonly IAppWorkspaceBackend _backend;
    private readonly IElevationService _elevation;
    private readonly Action _onReturnHome;
    private readonly Action<AppLaunchTask> _onRequestElevation;

    private readonly HashSet<Guid> _verifiedInSessionIds = [];
    private readonly List<BackupSummaryCardControl> _cards = [];
    private IReadOnlyList<DiscoveredBackupItem> _backups = [];
    private IReadOnlyList<InvalidBackupDirectoryEntry> _invalidEntries = [];
    private int _selectedIndex = -1;
    private string? _explicitCatalogDir;
    private CancellationTokenSource? _verifyCts;

    public BackupManagerView(
        IAppWorkspaceBackend backend,
        IElevationService elevation,
        Action onReturnHome,
        Action<AppLaunchTask> onRequestElevation)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(elevation);
        ArgumentNullException.ThrowIfNull(onReturnHome);
        ArgumentNullException.ThrowIfNull(onRequestElevation);

        _backend = backend;
        _elevation = elevation;
        _onReturnHome = onReturnHome;
        _onRequestElevation = onRequestElevation;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.AppHomeEntryManage,
            StepText = "查看已保存的系统备份、检查文件是否完好，或删除旧备份"
        };

        Shell.CancelButton.Text = "返回首页(&H)";
        Shell.CancelButton.Click += (_, _) => HandleReturnOrCancel();
        Shell.BackButton.Text = "完整检查(&V)";
        Shell.BackButton.Click += (_, _) => StartFullVerificationSelected();
        Shell.NextButton.Text = "删除所选备份(&D)";
        Shell.NextButton.Click += (_, _) => DeleteSelectedBackup();

        Controls.Add(Shell);
        _ = RefreshBackupListAsync(null);
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsBusy { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsShowingVerificationError { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IReadOnlyList<DiscoveredBackupItem> DisplayedBackups => _backups;

    /// <summary>可选删除确认弹窗覆盖（未设置时展示标准 B3 文件清单确认窗口，默认聚焦“取消”）。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<BackupDeletionPlan, bool>? ConfirmDeletionDialogHandler { get; set; }

    public void SelectBackupIndex(int index)
    {
        if (index < 0 || index >= _cards.Count)
        {
            return;
        }

        _selectedIndex = index;
        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].IsSelected = i == index;
        }

        UpdateActionButtons();
    }

    public void StartFullVerificationSelected()
    {
        if (IsBusy || _selectedIndex < 0 || _selectedIndex >= _backups.Count)
        {
            return;
        }

        _ = RunFullVerifyAsync(_backups[_selectedIndex]);
    }

    public void DeleteSelectedBackup()
    {
        if (IsBusy || _selectedIndex < 0 || _selectedIndex >= _backups.Count)
        {
            return;
        }

        _ = RunTwoPhaseDeleteAsync(_backups[_selectedIndex]);
    }

    public void DismissErrorBackToList()
    {
        IsShowingVerificationError = false;
        RenderBackupListScreen(statusBanner: null);
    }

    private async Task RefreshBackupListAsync(string? catalogDirectory, string? statusBanner = null)
    {
        IsBusy = true;
        IsShowingVerificationError = false;
        _explicitCatalogDir = catalogDirectory;
        Shell.BackButton.Enabled = false;
        Shell.NextButton.Enabled = false;

        try
        {
            IReadOnlyList<DiscoveredBackupItem> found = await Task.Run(() => _backend.DiscoverBackups(catalogDirectory));
            RunOnUi(() =>
            {
                _backups = found;
                _invalidEntries = _backend.GetLastInvalidBackupEntries();
                _selectedIndex = _backups.Count > 0 ? 0 : -1;
                RenderBackupListScreen(statusBanner);
                IsBusy = false;
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                RenderStructuredError(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = ex.Message
                });
                IsBusy = false;
            });
        }
    }

    private void RenderBackupListScreen(string? statusBanner)
    {
        IsShowingVerificationError = false;
        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryManage;
        Shell.StepText = string.IsNullOrWhiteSpace(_explicitCatalogDir)
            ? "悬停卡片查看完整路径与备注"
            : _explicitCatalogDir;

        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "返回首页(&H)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Text = "完整检查(&V)";
        HoverHelp.Bind(Shell.BackButton, "顺序读取整份备份文件并核对完整性校验值（只读，不改动硬盘）。", includeChildren: false);
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "删除所选备份(&D)";
        HoverHelp.Bind(Shell.NextButton, "核对身份后弹出精确文件清单确认删除，绝不删除无关文件。", includeChildren: false);

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();
        _cards.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };

        var browseBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(116, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "浏览目录(&O)",
        };
        HoverHelp.Bind(browseBtn, "打开完整文件浏览器，浏览或管理任意本地硬盘目录以查找备份。", includeChildren: false);
        browseBtn.Click += (_, _) => BrowseOtherBackupFolder();

        var rescanAllBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "全部扫描(&R)",
        };
        HoverHelp.Bind(rescanAllBtn, "重新扫描所有已连接硬盘上的 SysBack 备份目录。", includeChildren: false);
        rescanAllBtn.Click += (_, _) => _ = RefreshBackupListAsync(null);

        toolbar.Controls.Add(browseBtn);
        toolbar.Controls.Add(rescanAllBtn);
        body.Controls.Add(toolbar);

        if (!string.IsNullOrWhiteSpace(statusBanner))
        {
            bool isOk = statusBanner.Contains('✓');
            var bannerPanel = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 8,
                CardFillColor = isOk ? UiTheme.SafeBannerBack : UiTheme.WarnBannerBack,
                BorderColor = isOk ? UiTheme.SafeBannerBorder : UiTheme.WarnBannerBorder,
                LeftAccentColor = isOk ? UiTheme.EmeraldAccent : UiTheme.AmberAccent,
                Padding = new Padding(14, 8, 14, 8),
                Margin = new Padding(0, 0, 0, 10)
            };
            bannerPanel.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = isOk ? UiTheme.SafeBannerFore : UiTheme.WarnBannerFore,
                BackColor = Color.Transparent,
                Text = statusBanner
            });
            body.Controls.Add(bannerPanel);
        }

        if (_backups.Count == 0)
        {
            var emptyPill = new StatusPillControl(
                "[!] 未找到可用系统备份",
                StatusPillTone.Warning,
                "请插上存有备份的移动硬盘后点击“全部扫描”，或点击“浏览目录”指定自定义位置。")
            {
                Margin = new Padding(0, 8, 0, 10)
            };
            body.Controls.Add(emptyPill);
        }
        else
        {
            for (int i = 0; i < _backups.Count; i++)
            {
                int indexCapture = i;
                DiscoveredBackupItem item = _backups[i];
                BackupManifest m = item.Entry.Manifest;
                string snapLocal = m.Capture.CapturedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                string edition = SanitizeDisplay(string.IsNullOrWhiteSpace(m.Source.Edition) ? "Windows 系统" : m.Source.Edition);
                string sizeStr = BackupLocationRecommender.FormatGigabytes(m.PrimaryPayloadSizeBytes);
                string engineTag = m.Engine == BackupEngineKind.Block ? "⚡ 极速整分区" : "📦 文件级兼容";
                bool verifiedNow = _verifiedInSessionIds.Contains(m.BackupId);

                var card = new BackupSummaryCardControl
                {
                    Dock = DockStyle.Top,
                    BackupTitle = $"{snapLocal} · {edition}",
                    VerificationBadge = verifiedNow ? "[✓ 已校验]" : "[待检查]",
                    BackupMeta = $"{sizeStr} · {engineTag} · {item.DriveDisplayName}",
                    UserNote = item.UserNote,
                    IsSelected = i == _selectedIndex
                };
                string notePart = string.IsNullOrWhiteSpace(item.UserNote) ? string.Empty : $"\n备注：{item.UserNote}";
                card.HoverTooltipText = $"完整路径：{item.Entry.DirectoryPath}\n所在硬盘：{item.DriveDisplayName} · 大小：{sizeStr}{notePart}";

                card.SelectedChanged += (_, _) =>
                {
                    if (card.IsSelected)
                    {
                        _selectedIndex = indexCapture;
                        for (int j = 0; j < _cards.Count; j++)
                        {
                            if (j != indexCapture)
                            {
                                _cards[j].IsSelected = false;
                            }
                        }

                        UpdateActionButtons();
                    }
                };

                _cards.Add(card);
                body.Controls.Add(card);
            }
        }

        if (_invalidEntries.Count > 0)
        {
            string badLines = string.Join(Environment.NewLine, _invalidEntries.Take(8).Select(e =>
                $"• {e.DirectoryPath}（{SanitizeDisplay(e.Reason)}）"));
            var badPill = new StatusPillControl(
                $"[!] 已排除 {_invalidEntries.Count} 个损坏或不完整目录（悬停查看）",
                StatusPillTone.Warning,
                badLines)
            {
                Margin = new Padding(0, 6, 0, 6)
            };
            body.Controls.Add(badPill);
        }

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        UpdateActionButtons();

        // B1 默认焦点在“返回首页(&H)”
        Shell.ApplyConfirmationPageSafety(FindForm());
    }

    private async Task RunFullVerifyAsync(DiscoveredBackupItem item)
    {
        IsBusy = true;
        _verifyCts?.Dispose();
        _verifyCts = new CancellationTokenSource();

        Shell.StepText = $"正在完整读取并检查备份文件：{item.Entry.DirectoryPath}";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "取消检查(&C)";

        var progressCtrl = new OperationProgressControl
        {
            Dock = DockStyle.Top
        };
        progressCtrl.UpdateProgress("正在按字节完整读取备份文件并核对完整性…", 0, null);

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(progressCtrl);
        Shell.BodyPanel.ResumeLayout();

        var uiProgress = new Progress<BackupVerificationProgress>(p =>
        {
            if (!IsDisposed)
            {
                progressCtrl.UpdateDetailedProgress(
                    "正在完整读取并核对备份文件…",
                    p.Percent,
                    transferMetricsText: $"已核对 {BackupLocationRecommender.FormatGigabytes(p.HashedBytes)} / {BackupLocationRecommender.FormatGigabytes(p.TotalBytes)}",
                    bannerMode: ProgressBannerMode.ReadOnlyVerification);
            }
        });

        try
        {
            await _backend.VerifyBackupFullAsync(item.Entry.DirectoryPath, uiProgress, _verifyCts.Token);
            RunOnUi(() =>
            {
                _verifiedInSessionIds.Add(item.Entry.Manifest.BackupId);
                RenderBackupListScreen($"[✓] 完整检查通过：{item.Entry.DirectoryPath} 文件完好无损，可安全用于系统恢复。");
                IsBusy = false;
            });
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                RenderBackupListScreen("已取消本次备份完整性检查。");
                IsBusy = false;
            });
        }
        catch (SysBackException ex)
        {
            RunOnUi(() =>
            {
                _verifiedInSessionIds.Remove(item.Entry.Manifest.BackupId);
                RenderStructuredError(ex.Error);
                IsBusy = false;
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                _verifiedInSessionIds.Remove(item.Entry.Manifest.BackupId);
                RenderStructuredError(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = ex.Message
                });
                IsBusy = false;
            });
        }
    }

    private async Task RunTwoPhaseDeleteAsync(DiscoveredBackupItem item)
    {
        IsBusy = true;
        UpdateActionButtons();

        try
        {
            BackupDeletionPlan plan = await _backend.PrepareDeleteBackupAsync(item.Entry.DirectoryPath);
            IsBusy = false;
            UpdateActionButtons();

            bool confirmed = ConfirmDeletionDialogHandler is not null
                ? ConfirmDeletionDialogHandler(plan)
                : ShowDeleteConfirmationDialog(plan);

            if (!confirmed)
            {
                return;
            }

            BackupDeletionResult result = _backend.ExecuteDeleteBackup(plan);
            _verifiedInSessionIds.Remove(plan.BackupId);
            string preservedTip = result.PreservedEntries.Count > 0
                ? $"（同目录内 {result.PreservedEntries.Count} 个非本备份文件已安全保留，未删除）"
                : string.Empty;
            await RefreshBackupListAsync(_explicitCatalogDir, $"[✓] 已安全删除所选备份文件{preservedTip}。");
        }
        catch (UnauthorizedAccessException) when (!_elevation.IsRunningAsAdministrator)
        {
            IsBusy = false;
            UpdateActionButtons();
            DialogResult elevate = MessageBox.Show(
                FindForm(),
                "删除该备份文件需要 Windows 管理员权限。\n\n是否现在获取管理员权限并重新打开“查看我的备份”页面？（重新打开后请再次选择并确认删除）",
                "需要管理员权限",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2);
            if (elevate == DialogResult.Yes)
            {
                _onRequestElevation(AppLaunchTask.Manage);
            }
        }
        catch (SysBackException ex)
        {
            IsBusy = false;
            RenderStructuredError(ex.Error);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            RenderStructuredError(new SysBackError
            {
                Id = SysBackErrorId.VolumeInUse,
                Phase = OperationPhase.Failed,
                Detail = ex.Message
            });
        }
    }

    private bool ShowDeleteConfirmationDialog(BackupDeletionPlan plan)
    {
        using var dlg = new Form
        {
            Text = "确认删除系统备份",
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi,
            MinimumSize = new Size(620, 360),
            Size = new Size(650, 390),
            MaximizeBox = false,
            MinimizeBox = false,
            AcceptButton = null
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(16)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "[!] 删除后该系统备份将无法找回。程序已核对文件身份，仅会删除以下列出的备份文件：",
            Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);

        string wimSize = BackupLocationRecommender.FormatGigabytes(plan.WimIdentity.FileSizeBytes);
        string jsonSize = $"{Math.Max(1, plan.ManifestIdentity.FileSizeBytes / 1024)} KB";
        var filesBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = string.Join(Environment.NewLine,
            [
                $"1. {plan.WimPath}（{wimSize}）",
                $"2. {plan.ManifestPath}（{jsonSize}）",
                plan.PreservedUnrelatedEntries.Count == 0
                    ? $"（删除上述两个文件后，空文件夹 {plan.DirectoryPath} 将一并移除）"
                    : $"（注意：目录内另有 {plan.PreservedUnrelatedEntries.Count} 个无关文件将被完整保留，不会删除）"
            ])
        };
        layout.Controls.Add(filesBox, 0, 1);

        layout.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = "安全保证：程序不会跟随任何目录链接，也不会删除任何非本工具生成的其他文件。",
            Margin = new Padding(0, 8, 0, 8)
        }, 0, 2);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        var cancelBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            TabIndex = 0,
            DialogResult = DialogResult.Cancel
        };

        var deleteBtn = new ModernButton(ModernButtonKind.Danger)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(126, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "确认删除备份(&D)",
            TabIndex = 1,
            DialogResult = DialogResult.Yes
        };

        footer.Controls.Add(deleteBtn);
        footer.Controls.Add(cancelBtn);
        layout.Controls.Add(footer, 0, 3);

        dlg.Controls.Add(layout);
        dlg.CancelButton = cancelBtn;
        dlg.Shown += (_, _) =>
        {
            dlg.AcceptButton = null;
            cancelBtn.Select();
        };

        return dlg.ShowDialog(FindForm()) == DialogResult.Yes;
    }

    private void RenderStructuredError(SysBackError error)
    {
        IsShowingVerificationError = true;
        Shell.StepText = "备份文件检查或操作未通过";
        Shell.FooterPanel.Visible = false;

        UserErrorMessage msg = ErrorMessageCatalog.Format(
            error,
            OperationKind.BackupOnline,
            wasWriteStarted: false);

        var errCtrl = new StructuredErrorControl(msg)
        {
            Dock = DockStyle.Top
        };

        errCtrl.CancelOrReturnButton.Click += (_, _) => DismissErrorBackToList();
        errCtrl.PrimaryActionButton.Click += (_, _) => _ = RefreshBackupListAsync(_explicitCatalogDir);

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(errCtrl);
        Shell.BodyPanel.ResumeLayout();

        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private void BrowseOtherBackupFolder()
    {
        IReadOnlyList<BrowserVolumeItem> volumes = _backend.GetBrowsableVolumes(forBackupTarget: false);
        using var dlg = new DirectoryPickerDialog(
            "浏览并选择系统备份目录",
            volumes,
            _backend.CreateFileBrowserCallbacks(allowManagement: true),
            _explicitCatalogDir,
            allowAppendSubfolderName: false);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedDirectoryPath))
        {
            _ = RefreshBackupListAsync(dlg.SelectedDirectoryPath);
        }
    }

    private void HandleReturnOrCancel()
    {
        if (IsBusy && _verifyCts is not null)
        {
            _verifyCts.Cancel();
            return;
        }

        _onReturnHome();
    }

    private void UpdateActionButtons()
    {
        bool hasSelection = !IsBusy && _selectedIndex >= 0 && _selectedIndex < _backups.Count;
        Shell.BackButton.Enabled = hasSelection;
        Shell.NextButton.Enabled = hasSelection;
    }

    private void RunOnUi(Action action)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(action);
            return;
        }

        action();
    }

    private static string SanitizeDisplay(string raw)
    {
        string clean = raw.Trim();
        foreach (string bad in UiTerminologyCatalog.FindForbiddenMainUiTerms(clean))
        {
            clean = clean.Replace(bad, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return string.IsNullOrWhiteSpace(clean) ? "内容异常" : clean;
    }
}
