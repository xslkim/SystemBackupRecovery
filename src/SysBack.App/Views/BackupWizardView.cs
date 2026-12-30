using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SysBack.App.Services;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;

namespace SysBack.App.Views;

public enum BackupWizardStep
{
    SelectLocation,
    ConfirmPreflight,
    Executing,
    Completed,
    FailedOrCanceled
}

/// <summary>
/// A1–A4 Windows 端在线系统备份向导（PLAN.md §1.4、§1.5、§3.3；docs/ux/app-flows-and-wireframes.md；TASKS.md T24）。
/// </summary>
public sealed class BackupWizardView : UserControl
{
    private readonly IAppWorkspaceBackend _backend;
    private readonly Action _onReturnHome;
    private readonly Action _onNavigateMediaMaker;

    private IReadOnlyList<BackupTargetCandidate> _candidates = [];
    private BackupTargetCandidate? _selectedCandidate;
    private string _selectedTargetDirectory = string.Empty;
    private bool _acknowledgeSameDiskRisk;
    private bool _includeWinRe = true;
    private bool _includeEspArchive;
    private string _userNote = string.Empty;

    private BackupPreflightInspection? _latestPreflight;
    private OnlineBackupResult? _completedResult;
    private CancellationTokenSource? _preflightCts;
    private CancellationTokenSource? _backupCts;
    private DateTimeOffset? _observedSnapshotLocalTime;
    private DateTimeOffset _executionStartUtc;
    private string? _step1InlineNotice;

    private CheckBox? _sameDiskRiskCheckBox;
    private TextBox? _noteTextBox;
    private Label? _targetFolderValueLabel;
    private Label? _step1InlineConflictLabel;

    public BackupWizardView(
        IAppWorkspaceBackend backend,
        Action onReturnHome,
        Action onNavigateMediaMaker)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(onReturnHome);
        ArgumentNullException.ThrowIfNull(onNavigateMediaMaker);

        _backend = backend;
        _onReturnHome = onReturnHome;
        _onNavigateMediaMaker = onNavigateMediaMaker;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup
        };

        Shell.CancelButton.Click += (_, _) => HandleCancelClicked();
        Shell.BackButton.Click += (_, _) => HandleBackClicked();
        Shell.NextButton.Click += (_, _) => HandleNextClicked();

        Controls.Add(Shell);
        ReloadStep1DevicesAndRender();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BackupWizardStep CurrentStep { get; private set; } = BackupWizardStep.SelectLocation;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsBusy { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string UserNoteText
    {
        get => _noteTextBox?.Text ?? _userNote;
        set
        {
            _userNote = value ?? string.Empty;
            if (_noteTextBox is not null)
            {
                _noteTextBox.Text = _userNote;
            }
        }
    }

    public bool CanProceedFromStep1 =>
        !IsBusy &&
        !string.IsNullOrWhiteSpace(_selectedTargetDirectory) &&
        (_selectedCandidate is null || !_selectedCandidate.IsSamePhysicalDiskAsSource || _acknowledgeSameDiskRisk);

    public bool SelectCandidateByRoot(string rootPath)
    {
        string normalized = rootPath.EndsWith('\\') ? rootPath : rootPath + "\\";
        BackupTargetCandidate? target = _candidates.FirstOrDefault(c =>
            c.IsSelectable && string.Equals(c.RootPath, normalized, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return false;
        }

        ApplySelectedCandidate(target, target.DefaultCatalogDirectory, resetRiskAck: true);
        RenderStep1Body();
        return true;
    }

    public void SetSameDiskRiskAcknowledged(bool acknowledged)
    {
        _acknowledgeSameDiskRisk = acknowledged;
        if (_sameDiskRiskCheckBox is not null && _sameDiskRiskCheckBox.Checked != acknowledged)
        {
            _sameDiskRiskCheckBox.Checked = acknowledged;
        }

        UpdateStep1NextButtonState();
    }

    public void AdvanceToPreflightConfirmation()
    {
        if (CurrentStep == BackupWizardStep.SelectLocation && CanProceedFromStep1)
        {
            _ = RunPreflightAndShowStep2Async();
        }
    }

    public void StartBackupExecution()
    {
        if (CurrentStep == BackupWizardStep.ConfirmPreflight && Shell.NextButton.Enabled && !IsBusy)
        {
            _ = ExecuteBackupAsync();
        }
    }

    private void ReloadStep1DevicesAndRender()
    {
        CurrentStep = BackupWizardStep.SelectLocation;
        try
        {
            DeviceSnapshot snapshot = _backend.EnumerateDevices();
            VolumeInfo? winVol = snapshot.Volumes.FirstOrDefault(v =>
                v.DriveLetter is char dl &&
                string.Equals($"{char.ToUpperInvariant(dl)}:\\", NormalizeRoot(_backend.ActiveWindowsRootPath), StringComparison.OrdinalIgnoreCase));

            long winUsed = winVol is { SizeBytes: long sz, FreeBytes: long fr } && sz > fr
                ? sz - fr
                : 20L * 1024 * 1024 * 1024;
            long estimatedNeed = winUsed + Math.Max(1024L * 1024 * 1024, winUsed / 10);

            _candidates = BackupLocationRecommender.BuildCandidates(
                snapshot,
                _backend.ActiveWindowsRootPath,
                estimatedNeed);

            BackupTargetCandidate? defaultPick = _candidates.FirstOrDefault(c => c.IsSelectable && c.IsRecommended)
                ?? _candidates.FirstOrDefault(c => c.IsSelectable);

            if (defaultPick is not null)
            {
                ApplySelectedCandidate(defaultPick, defaultPick.DefaultCatalogDirectory, resetRiskAck: true);
            }
            else
            {
                _selectedCandidate = null;
                _selectedTargetDirectory = string.Empty;
                _acknowledgeSameDiskRisk = false;
            }

            RenderStep1Body();
        }
        catch (SysBackException ex)
        {
            RenderErrorScreen(ex.Error, wasWriteStarted: false);
        }
        catch (Exception ex)
        {
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            }, wasWriteStarted: false);
        }
    }

    private void ApplySelectedCandidate(BackupTargetCandidate candidate, string targetDirectory, bool resetRiskAck)
    {
        _selectedCandidate = candidate;
        _selectedTargetDirectory = targetDirectory;
        if (resetRiskAck)
        {
            _acknowledgeSameDiskRisk = false;
        }
    }

    private static readonly string[] BackupWizardSteps = ["选择保存位置", "确认备份范围", "执行备份校验"];

    private void RenderStep1Body()
    {
        CurrentStep = BackupWizardStep.SelectLocation;
        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup;
        Shell.StepText = "第 1 / 3 步：选择备份保存位置";
        Shell.SetStepDefinitions(BackupWizardSteps, activeStepOneBased: 1);
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消(&C)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.BackButton.Text = "返回首页(&B)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        if (!string.IsNullOrWhiteSpace(_step1InlineNotice))
        {
            var noticeCard = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 8,
                CardFillColor = UiTheme.WarnBannerBack,
                BorderColor = UiTheme.WarnBannerBorder,
                LeftAccentColor = UiTheme.AmberAccent,
                Padding = new Padding(14, 8, 14, 8),
                Margin = new Padding(0, 0, 0, 10)
            };
            noticeCard.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.WarnBannerFore,
                BackColor = Color.Transparent,
                Text = _step1InlineNotice
            });
            body.Controls.Add(noticeCard);
        }

        body.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "建议保存到外置移动硬盘（电脑硬盘损坏时，备份依然安全）：",
            Margin = new Padding(0, 0, 0, 8)
        });

        foreach (BackupTargetCandidate candidate in _candidates)
        {
            body.Controls.Add(CreateCandidateCard(candidate));
        }

        if (_candidates.Count == 0 || !_candidates.Any(c => c.IsSelectable))
        {
            body.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.WarnBannerFore,
                BackColor = UiTheme.WarnBannerBack,
                Padding = new Padding(12, 8, 12, 8),
                Text = "[!] 未检测到可用的移动硬盘或分区。请插上移动硬盘后点击“重新扫描”。",
                Margin = new Padding(0, 4, 0, 8)
            });
        }

        var folderBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 6)
        };

        _targetFolderValueLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = string.IsNullOrWhiteSpace(_selectedTargetDirectory)
                ? "保存到：（尚未选择位置）"
                : $"保存到：{_selectedTargetDirectory}",
            Margin = new Padding(0, 8, 12, 6)
        };

        var browseBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "浏览文件夹(&R)...",
        };
        browseBtn.Click += (_, _) => OpenCustomFolderPicker();

        var rescanBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(108, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "重新扫描(&F)",
        };
        rescanBtn.Click += (_, _) => ReloadStep1DevicesAndRender();

        folderBar.Controls.Add(_targetFolderValueLabel);
        folderBar.Controls.Add(browseBtn);
        folderBar.Controls.Add(rescanBtn);
        body.Controls.Add(folderBar);

        if (_selectedCandidate is { IsSamePhysicalDiskAsSource: true })
        {
            var riskPanel = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 8,
                CardFillColor = UiTheme.WarnBannerBack,
                BorderColor = UiTheme.WarnBannerBorder,
                LeftAccentColor = UiTheme.AmberAccent,
                Padding = new Padding(14, 10, 14, 10),
                Margin = new Padding(0, 4, 0, 8)
            };

            _sameDiskRiskCheckBox = new CheckBox
            {
                AutoSize = true,
                Checked = _acknowledgeSameDiskRisk,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.WarnBannerFore,
                BackColor = Color.Transparent,
                Text = "我知道备份与系统在同一块硬盘上（硬盘坏了会同时丢失），事后会另存到移动硬盘(&K)",
                UseMnemonic = true
            };
            _sameDiskRiskCheckBox.CheckedChanged += (_, _) =>
            {
                _acknowledgeSameDiskRisk = _sameDiskRiskCheckBox.Checked;
                UpdateStep1NextButtonState();
            };

            riskPanel.Controls.Add(_sameDiskRiskCheckBox);
            body.Controls.Add(riskPanel);
        }
        else
        {
            _sameDiskRiskCheckBox = null;
        }

        _step1InlineConflictLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 2, 0, 8)
        };
        body.Controls.Add(_step1InlineConflictLabel);

        var noteRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 4, 0, 8)
        };
        noteRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        noteRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        noteRow.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "备注（可选）：",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 8, 4)
        }, 0, 0);

        _noteTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            MaxLength = 200,
            Text = _userNote,
            PlaceholderText = "例如：装好常用办公软件后的干净系统"
        };
        _noteTextBox.TextChanged += (_, _) => _userNote = _noteTextBox.Text;
        noteRow.Controls.Add(_noteTextBox, 1, 0);
        body.Controls.Add(noteRow);

        body.Controls.Add(BuildAdvancedOptionsPanel());
        body.Controls.Add(BuildOfflineFastBackupTipCard());

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        UpdateStep1NextButtonState();
    }

    private Control CreateCandidateCard(BackupTargetCandidate candidate)
    {
        bool selected = _selectedCandidate is not null &&
                        string.Equals(_selectedCandidate.RootPath, candidate.RootPath, StringComparison.OrdinalIgnoreCase);

        var card = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = !candidate.IsSelectable
                ? UiTheme.CardDisabledBack
                : selected
                    ? UiTheme.CardSelectedBack
                    : UiTheme.CardBack,
            BorderColor = selected ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
            LeftAccentColor = selected ? UiTheme.BrandAccent : null,
            BorderWidth = selected ? 1.6f : 1f,
            Padding = new Padding(18, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10),
            Cursor = candidate.IsSelectable ? Cursors.Hand : Cursors.Default
        };

        var inner = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 2
        };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        if (candidate.IsSelectable)
        {
            var radio = new RadioButton
            {
                AutoSize = true,
                Checked = selected,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.TextPrimary,
                BackColor = Color.Transparent,
                Text = candidate.TitleText,
                Cursor = Cursors.Hand
            };
            radio.Click += (_, _) =>
            {
                if (!selected)
                {
                    ApplySelectedCandidate(candidate, candidate.DefaultCatalogDirectory, resetRiskAck: true);
                    RenderStep1Body();
                }
            };
            inner.Controls.Add(radio, 0, 0);
        }
        else
        {
            inner.Controls.Add(new Label
            {
                AutoSize = true,
                ForeColor = UiTheme.TextSecondary,
                BackColor = Color.Transparent,
                Font = new Font(Font, FontStyle.Bold),
                Text = candidate.TitleText
            }, 0, 0);
        }

        var subLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = candidate.ReasonAndNextStepText,
            Margin = new Padding(22, 4, 4, 2)
        };
        if (candidate.IsSelectable)
        {
            subLabel.Cursor = Cursors.Hand;
            subLabel.Click += (_, _) =>
            {
                if (!selected)
                {
                    ApplySelectedCandidate(candidate, candidate.DefaultCatalogDirectory, resetRiskAck: true);
                    RenderStep1Body();
                }
            };
            card.Click += (_, _) =>
            {
                if (!selected)
                {
                    ApplySelectedCandidate(candidate, candidate.DefaultCatalogDirectory, resetRiskAck: true);
                    RenderStep1Body();
                }
            };
        }

        inner.Controls.Add(subLabel, 0, 1);

        card.Controls.Add(inner);
        return card;
    }

    private Control BuildAdvancedOptionsPanel()
    {
        var container = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 4, 0, 0)
        };
        container.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var toggleBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(126, 32),
            Padding = new Padding(10, 3, 10, 3),
            Text = "▶ 高级选项(&A)",
        };

        var detailPanel = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(14, 10, 14, 10),
            Visible = false,
            Margin = new Padding(0, 6, 0, 0)
        };

        var inner = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3
        };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var winReWarnLabel = new Label
        {
            AutoSize = true,
            Visible = !_includeWinRe,
            Font = new Font(Font, FontStyle.Bold),
            Text = $"[!] 注意：取消勾选后，若将来更换新空白硬盘恢复，恢复后的电脑将缺少“{UiTerminologyCatalog.PartitionWinReDisplayName}”。",
            Margin = new Padding(22, 2, 0, 6)
        };

        var winReChk = new CheckBox
        {
            AutoSize = true,
            Checked = _includeWinRe,
            Text = $"同时保存“{UiTerminologyCatalog.PartitionWinReDisplayName}”（推荐，换新硬盘恢复时也能保留系统修复菜单）"
        };
        winReChk.CheckedChanged += (_, _) =>
        {
            _includeWinRe = winReChk.Checked;
            winReWarnLabel.Visible = !_includeWinRe;
        };

        var espChk = new CheckBox
        {
            AutoSize = true,
            Checked = _includeEspArchive,
            Text = $"同时额外留档当前“{UiTerminologyCatalog.PartitionBootDisplayName}”内的原始启动文件（可选，恢复时程序也会自动重建启动文件）",
            Margin = new Padding(0, 4, 0, 0)
        };
        espChk.CheckedChanged += (_, _) => _includeEspArchive = espChk.Checked;

        inner.Controls.Add(winReChk, 0, 0);
        inner.Controls.Add(winReWarnLabel, 0, 1);
        inner.Controls.Add(espChk, 0, 2);
        detailPanel.Controls.Add(inner);

        toggleBtn.Click += (_, _) =>
        {
            detailPanel.Visible = !detailPanel.Visible;
            toggleBtn.Text = detailPanel.Visible
                ? "▼ 收起高级选项(&A)"
                : "▶ 高级选项(&A)";
        };

        container.Controls.Add(toggleBtn, 0, 0);
        container.Controls.Add(detailPanel, 0, 1);
        return container;
    }

    private void OpenCustomFolderPicker()
    {
        IReadOnlyList<BrowserVolumeItem> volumes = _backend.GetBrowsableVolumes(forBackupTarget: true);
        using var dlg = new DirectoryPickerDialog(
            "选择保存系统备份的文件夹",
            volumes,
            _backend.ListSubdirectoriesSafe,
            _selectedTargetDirectory,
            allowAppendSubfolderName: true);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedDirectoryPath))
        {
            string picked = dlg.SelectedDirectoryPath;
            string? pickedRoot = Path.GetPathRoot(picked);
            BackupTargetCandidate? matching = _candidates.FirstOrDefault(c =>
                string.Equals(c.RootPath, NormalizeRoot(pickedRoot ?? string.Empty), StringComparison.OrdinalIgnoreCase));

            if (matching is { IsSelectable: false })
            {
                ShowStep1Conflict(matching.ReasonAndNextStepText);
                return;
            }

            if (matching is not null)
            {
                bool rootChanged = _selectedCandidate is null ||
                                   !string.Equals(_selectedCandidate.RootPath, matching.RootPath, StringComparison.OrdinalIgnoreCase);
                ApplySelectedCandidate(matching, picked, resetRiskAck: rootChanged);
            }
            else
            {
                _selectedTargetDirectory = picked;
            }

            RenderStep1Body();
        }
    }

    private void ShowStep1Conflict(string conflictMessage)
    {
        if (_step1InlineConflictLabel is not null)
        {
            _step1InlineConflictLabel.Text = $"[!] {conflictMessage}";
            _step1InlineConflictLabel.Visible = true;
        }
    }

    private void UpdateStep1NextButtonState()
    {
        Shell.NextButton.Enabled = CanProceedFromStep1;
    }

    private async Task RunPreflightAndShowStep2Async()
    {
        if (string.IsNullOrWhiteSpace(_selectedTargetDirectory) || IsBusy)
        {
            return;
        }

        IsBusy = true;
        _step1InlineNotice = null;
        _preflightCts?.Dispose();
        var cts = new CancellationTokenSource();
        _preflightCts = cts;

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup;
        Shell.SetStepDefinitions(null, 0);
        Shell.StepText = "正在做备份前环境与安全检查…";
        Shell.LockNavigationDuringWrite();
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消检查(&C)";

        var progressCtrl = new OperationProgressControl
        {
            Dock = DockStyle.Top
        };
        progressCtrl.UpdateDetailedProgress(
            "正在检查系统分区与启动环境…",
            percent: null,
            transferMetricsText: "正在读取磁盘、分区与备份空间信息",
            stages:
            [
                new ProgressStageBadge("1. 检查系统与分区", IsCompleted: false, IsActive: true),
                new ProgressStageBadge("2. 核算目标盘空间", IsCompleted: false, IsActive: false),
                new ProgressStageBadge("3. 检查单文件加密状态", IsCompleted: false, IsActive: false)
            ],
            bannerMode: ProgressBannerMode.ReadOnlySystemCheck);

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(progressCtrl);
        Shell.BodyPanel.ResumeLayout();
        Shell.ApplyConfirmationPageSafety(FindForm());

        var uiProgress = new Progress<BackupPreflightProgress>(p => RunOnUi(() =>
        {
            if (IsDisposed || progressCtrl.IsDisposed || cts.IsCancellationRequested)
            {
                return;
            }

            progressCtrl.UpdateDetailedProgress(
                p.StageTitle,
                p.Percent,
                transferMetricsText: p.DetailText,
                stages: p.Stages,
                bannerMode: ProgressBannerMode.ReadOnlySystemCheck);
        }));

        OnlineBackupRequest req = BuildCurrentRequest();

        try
        {
            BackupPreflightInspection inspection = await Task.Run(
                () => _backend.InspectBackupPreflight(req, uiProgress, cts.Token),
                cts.Token);

            RunOnUi(() =>
            {
                _latestPreflight = inspection;
                IsBusy = false;
                RenderStep2Confirmation(inspection);
            });
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                _step1InlineNotice = "[!] 已取消备份前检查，您可以重新确认保存位置后再次点击“下一步”。";
                RenderStep1Body();
            });
        }
        catch (SysBackException ex)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                RenderErrorScreen(ex.Error, wasWriteStarted: false, spaceBudgetText: null);
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                RenderErrorScreen(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    Phase = OperationPhase.Verified,
                    Detail = ex.Message
                }, wasWriteStarted: false);
            });
        }
        finally
        {
            if (ReferenceEquals(_preflightCts, cts))
            {
                _preflightCts = null;
            }

            cts.Dispose();
        }
    }

    private void RenderStep2Confirmation(BackupPreflightInspection inspection)
    {
        BackupPreflightReport report = inspection.Report;

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup;
        Shell.StepText = "第 2 / 3 步：确认备份范围";
        Shell.SetStepDefinitions(BackupWizardSteps, activeStepOneBased: 2);
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消(&C)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.BackButton.Text = "上一步(&B)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "开始备份(&S)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        bool blockedByEfs = inspection.EncryptedFilePaths.Count > 0;
        bool blockedByBattery = inspection.IsRunningOnLowBatteryWithoutAc;
        bool blockedBySpace = !report.SpaceEstimate.IsSufficient;

        if (blockedByBattery)
        {
            body.Controls.Add(CreateHighlightBox(
                "[!] 请先接通笔记本电源",
                "当前电量较低，中途断电会中断备份。请接好充电器后点击“重新检查”。"));
        }

        if (blockedBySpace)
        {
            body.Controls.Add(CreateHighlightBox(
                "[!] 保存位置剩余空间不够",
                $"当前可用 {BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.TargetAvailableFreeBytes)}，至少需要 {BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.TotalRequiredBytes)}。请点“上一步”换更大移动硬盘。"));
        }

        if (blockedByEfs)
        {
            string samplePaths = string.Join(Environment.NewLine, inspection.EncryptedFilePaths.Take(10).Select(p => "  • " + p));
            if (inspection.EncryptedFilePaths.Count > 10)
            {
                samplePaths += $"{Environment.NewLine}  • …等共 {inspection.EncryptedFilePaths.Count} 个加密文件";
            }

            body.Controls.Add(CreateHighlightBox(
                $"[!] 发现 {inspection.EncryptedFilePaths.Count} 个“Windows 单文件加密”文件，已暂停",
                "请在这些文件的“右键 → 属性 → 高级”中取消“加密内容以便保护数据”（或移出系统盘），再点击“重新检查”：" +
                Environment.NewLine + samplePaths));
        }

        string winLetter = report.SourceWindowsVolume.DriveLetter is char dl ? $"{char.ToUpperInvariant(dl)}:" : "当前系统分区";
        string usedText = BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.SelectedSourceUsedBytes);
        var includedLines = new List<string>
        {
            $"• {winLetter} {UiTerminologyCatalog.PartitionWindowsDisplayName}（已用约 {usedText}）"
        };
        if (_includeWinRe)
        {
            includedLines.Add($"• {UiTerminologyCatalog.PartitionWinReDisplayName}");
        }

        if (_includeEspArchive && report.SourceEspPartition is not null)
        {
            includedLines.Add($"• {UiTerminologyCatalog.PartitionBootDisplayName}原始文件留档");
        }

        body.Controls.Add(CreateSectionCard(
            "[✓] 本次会备份：",
            string.Join(Environment.NewLine, includedLines)));

        string excludedDataText = inspection.OtherLocalDataVolumeDescriptions.Count > 0
            ? $"• 其他分区（{string.Join("、", inspection.OtherLocalDataVolumeDescriptions)}）里的个人文件不会进入系统备份，请另行保管。"
            : "• 系统盘以外的其他分区或硬盘文件不会进入系统备份，请另行保管。";

        body.Controls.Add(CreateSectionCard(
            "[!] 不会备份（重要资料请另存）：",
            excludedDataText));

        if (report.SourceEncryption == SourceEncryptionState.UnlockedCaptured)
        {
            body.Controls.Add(CreateHighlightBox(
                "[!] 硬盘加密提醒",
                $"当前 {winLetter} 开启了 BitLocker 加密，本次备份将以未加密形式保存。请保管好移动硬盘，并提前存好 48 位恢复密钥（可在 https://aka.ms/myrecoverykey 查询）。"));
        }

        if (report.IsSamePhysicalDiskAsSource)
        {
            body.Controls.Add(CreateHighlightBox(
                "[!] 同盘存放提醒",
                "备份与当前系统在同一块硬盘上；备份完成后建议再复制一份到外置移动硬盘。"));
        }

        string summaryLine =
            $"保存到：{_selectedTargetDirectory}　｜　预计约需：{BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.TotalRequiredBytes)}" +
            (string.IsNullOrWhiteSpace(_userNote) ? string.Empty : $"　｜　备注：{BackupNoteStore.SanitizeNote(_userNote)}");
        body.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = summaryLine,
            Margin = new Padding(0, 4, 0, 8)
        });

        var moreNotesBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(160, 32),
            Padding = new Padding(10, 3, 10, 3),
            Text = "▶ 查看更多备份说明(&I)",
            Margin = new Padding(0, 0, 0, 6)
        };
        var moreNotesPanel = CreateSectionCard(
            "补充说明：",
            "• 休眠与虚拟内存临时文件会自动跳过以节省空间。\n" +
            "• 旧版 WSL 1 子系统的特殊扩展属性不保留（主流 WSL 2 不受影响）。\n" +
            "• 备份期间会自动阻止电脑睡眠，请勿关机或拔下硬盘。");
        moreNotesPanel.Visible = false;
        moreNotesBtn.Click += (_, _) =>
        {
            moreNotesPanel.Visible = !moreNotesPanel.Visible;
            moreNotesBtn.Text = moreNotesPanel.Visible ? "▼ 收起备份说明(&I)" : "▶ 查看更多备份说明(&I)";
        };
        body.Controls.Add(moreNotesBtn);
        body.Controls.Add(moreNotesPanel);

        if (blockedByEfs || blockedByBattery || blockedBySpace)
        {
            var recheckBtn = new ModernButton(ModernButtonKind.Primary)
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(136, 36),
                Padding = new Padding(12, 4, 12, 4),
                Text = "重新检查(&R)",
            };
            recheckBtn.Click += (_, _) => _ = RunPreflightAndShowStep2Async();
            body.Controls.Add(recheckBtn);
        }

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();

        Shell.NextButton.Enabled = !(blockedByEfs || blockedByBattery || blockedBySpace);
        CurrentStep = BackupWizardStep.ConfirmPreflight;

        // PLAN.md §1.5 / T15：确认页清空默认回车按钮，键盘焦点落在“取消”
        Shell.ApplyConfirmationPageSafety(FindForm());
    }

    private async Task ExecuteBackupAsync()
    {
        CurrentStep = BackupWizardStep.Executing;
        IsBusy = true;
        _observedSnapshotLocalTime = null;
        _executionStartUtc = DateTimeOffset.UtcNow;
        _backupCts?.Dispose();
        _backupCts = new CancellationTokenSource();

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup;
        Shell.StepText = "第 3 步（共 3 步）：正在创建系统备份并核对完整性";
        Shell.SetStepDefinitions(BackupWizardSteps, activeStepOneBased: 3);
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Visible = false;
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消备份(&C)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var progressCtrl = new OperationProgressControl
        {
            Dock = DockStyle.Top
        };
        progressCtrl.UpdateProgress("第 1 步：检查磁盘空间与系统环境", null, null);

        var stageChecklistLabel = new Label
        {
            AutoSize = true,
            Margin = new Padding(12, 8, 12, 8),
            Text = BuildStageChecklistText(BackupWorkflowStage.Preflight, null)
        };

        var pitHintLabel = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(12, 0, 12, 4),
            Text = "提示：系统运行中快照建立之后，您在电脑上的后续文件改动不会进入本次备份。"
        };

        body.Controls.Add(progressCtrl);
        body.Controls.Add(stageChecklistLabel);
        body.Controls.Add(pitHintLabel);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        Shell.ApplyConfirmationPageSafety(FindForm());

        string lastStageTitle = "第 1 步：检查磁盘空间与系统环境";
        int? lastPercent = null;
        string? lastDetailItem = null;

        void RefreshExecutionProgressUi()
        {
            if (IsDisposed || progressCtrl.IsDisposed)
            {
                return;
            }

            string elapsedText = FormatElapsedDuration(DateTimeOffset.UtcNow - _executionStartUtc);
            string? eta = EstimateRemainingTime(lastPercent);
            string timeSummary = !string.IsNullOrWhiteSpace(eta)
                ? $"{elapsedText} · 预计还需：{eta}"
                : lastPercent == 15
                    ? $"{elapsedText} · 正在建立文件去重索引，索引完成后百分比将持续递增"
                    : elapsedText;

            progressCtrl.UpdateDetailedProgress(
                lastStageTitle,
                lastPercent,
                transferMetricsText: SanitizeProgressItem(lastDetailItem),
                timeEstimateOrElapsed: timeSummary,
                bannerMode: ProgressBannerMode.DiskWriteDoNotPowerOff);
        }

        using var elapsedTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        elapsedTimer.Tick += (_, _) => RefreshExecutionProgressUi();
        elapsedTimer.Start();

        var uiProgress = new Progress<OnlineBackupProgress>(p => RunOnUi(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            if (p.Stage >= BackupWorkflowStage.CapturingWindows && _observedSnapshotLocalTime is null)
            {
                _observedSnapshotLocalTime = DateTimeOffset.Now;
            }

            stageChecklistLabel.Text = BuildStageChecklistText(p.Stage, _observedSnapshotLocalTime);
            lastStageTitle = FormatStageHeadline(p.Stage);
            lastPercent = p.Percent;
            lastDetailItem = p.CurrentItem;
            RefreshExecutionProgressUi();
        }));

        OnlineBackupRequest req = BuildCurrentRequest();

        try
        {
            OnlineBackupResult result = await Task.Run(
                () => _backend.ExecuteOnlineBackupAsync(
                    req,
                    _userNote,
                    uiProgress,
                    _backupCts.Token),
                _backupCts.Token);

            elapsedTimer.Stop();

            RunOnUi(() =>
            {
                _completedResult = result;
                IsBusy = false;
                RenderStep4Completed(result);
            });
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                RenderErrorScreen(new SysBackError
                {
                    Id = SysBackErrorId.Canceled,
                    Phase = OperationPhase.Canceled,
                    Detail = "User canceled online backup."
                }, wasWriteStarted: false);
            });
        }
        catch (SysBackException ex)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                string? spaceText = _latestPreflight is not null && ex.Error.Id == SysBackErrorId.InsufficientSpace
                    ? $"需要至少 {BackupLocationRecommender.FormatGigabytes(_latestPreflight.Report.SpaceEstimate.TotalRequiredBytes)}，当前可用 {BackupLocationRecommender.FormatGigabytes(_latestPreflight.Report.SpaceEstimate.TargetAvailableFreeBytes)}"
                    : null;
                RenderErrorScreen(ex.Error, wasWriteStarted: false, spaceText);
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                RenderErrorScreen(new SysBackError
                {
                    Id = SysBackErrorId.WimFailed,
                    Phase = OperationPhase.Failed,
                    Detail = ex.Message
                }, wasWriteStarted: false);
            });
        }
    }

    private void RenderStep4Completed(OnlineBackupResult result)
    {
        Shell.SetStepDefinitions(null, 0);
        Shell.HeaderTitle = "[✓] 系统备份已完成并通过完整性检查";
        Shell.StepText = "备份文件已安全保存并完成整文件读回核对";
        Shell.FooterPanel.Visible = true;
        Shell.BackButton.Visible = false;
        Shell.BackButton.Enabled = false;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "返回首页(&H)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Enabled = true;
        Shell.NextButton.Text = "现在制作救援 U 盘(&M)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        string snapshotLocalTime = result.Manifest.Capture.CapturedUtc
            .ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        string sizeText = BackupLocationRecommender.FormatGigabytes(result.Manifest.Wim.FileSizeBytes);
        string excludedSummary = _latestPreflight is { OtherLocalDataVolumeDescriptions.Count: > 0 }
            ? $"{string.Join("、", _latestPreflight.OtherLocalDataVolumeDescriptions)} 等独立数据分区未包含在内，请另行备份重要个人文件"
            : "系统分区以外的其他独立数据分区未包含在内，请另行备份重要个人文件";

        var summaryLines = new List<string>
        {
            $"快照时间点：{snapshotLocalTime}（恢复系统时将精确回到这一时刻）",
            $"保存位置：  {result.BackupDirectoryPath}",
            $"备份大小：  {sizeText}（文件完整性检查：已通过）",
            $"未包含内容：{excludedSummary}"
        };

        if (result.CapturedPlaintextFromUnlockedBitLocker)
        {
            summaryLines.Add("加密提醒：  源系统开启了 BitLocker，该备份以明文形式保存，请妥善保管备份硬盘并保存好 48 位恢复密钥。");
        }

        if (result.IsSamePhysicalDiskAsSource)
        {
            summaryLines.Add("同盘提醒：  该备份存放在本机同一块物理硬盘上，强烈建议再复制整个备份文件夹到外置移动硬盘。");
        }

        body.Controls.Add(CreateSectionCard("本次系统备份摘要：", string.Join(Environment.NewLine, summaryLines)));

        // 独立展示“救援 U 盘尚未验证”卡片（PLAN.md §1.4 第 2 项、TASKS.md T24）
        body.Controls.Add(CreateHighlightBox(
            "[!] 救援 U 盘尚未验证",
            "光有系统备份文件还不够——当电脑系统损坏无法进入 Windows 时，必须依靠救援 U 盘启动电脑才能把系统恢复回来。建议现在插入一个空闲 U 盘制作救援盘，并重启试用一次“先检查，不改动硬盘”。"));

        var toggleDetailsBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(128, 34),
            Text = "显示详细信息(&D)",
            Margin = new Padding(0, 6, 0, 4)
        };

        var techBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            Height = 78,
            Visible = false,
            ScrollBars = ScrollBars.Vertical,
            AccessibleName = "技术诊断详细信息",
            Text = string.Join(Environment.NewLine,
            [
                $"BackupId={result.BackupId:D}",
                $"CapturedUtc={result.Manifest.Capture.CapturedUtc:O}",
                $"ImageCount={result.Manifest.Images.Count}",
                $"FileSizeBytes={result.Manifest.Wim.FileSizeBytes}",
                $"Journal={result.JournalLocation ?? "in-memory"}"
            ])
        };

        toggleDetailsBtn.Click += (_, _) =>
        {
            techBox.Visible = !techBox.Visible;
            toggleDetailsBtn.Text = techBox.Visible ? "收起详细信息(&D)" : "显示详细信息(&D)";
        };

        body.Controls.Add(toggleDetailsBtn);
        body.Controls.Add(techBox);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        CurrentStep = BackupWizardStep.Completed;

        // A4 默认焦点放在“返回首页(&H)”
        Shell.ApplyConfirmationPageSafety(FindForm());
    }

    private void RenderErrorScreen(SysBackError error, bool wasWriteStarted, string? spaceBudgetText = null)
    {
        Shell.SetStepDefinitions(null, 0);
        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryBackup;
        Shell.StepText = error.Id == SysBackErrorId.Canceled ? "本次备份已安全取消" : "备份未能完成，请查看原因与下一步操作";
        Shell.FooterPanel.Visible = false;

        UserErrorMessage formatted = ErrorMessageCatalog.Format(
            error,
            OperationKind.BackupOnline,
            wasWriteStarted: wasWriteStarted,
            targetDeviceDisplayName: _selectedTargetDirectory,
            spaceBudgetText: spaceBudgetText);

        var errControl = new StructuredErrorControl(formatted)
        {
            Dock = DockStyle.Top
        };

        errControl.CancelOrReturnButton.Click += (_, _) => _onReturnHome();
        errControl.PrimaryActionButton.Click += (_, _) =>
        {
            if (error.Id == SysBackErrorId.VssFailed)
            {
                _onNavigateMediaMaker();
            }
            else if (error.Id == SysBackErrorId.Canceled)
            {
                _onReturnHome();
            }
            else
            {
                ReloadStep1DevicesAndRender();
            }
        };

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(errControl);
        Shell.BodyPanel.ResumeLayout();
        CurrentStep = BackupWizardStep.FailedOrCanceled;

        errControl.FocusSafeDefaultButton(FindForm());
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

    private void HandleCancelClicked()
    {
        if (IsBusy && _preflightCts is not null && CurrentStep != BackupWizardStep.Executing)
        {
            Shell.CancelButton.Enabled = false;
            Shell.CancelButton.Text = "正在取消检查…";
            _preflightCts.Cancel();
            return;
        }

        if (CurrentStep == BackupWizardStep.Executing)
        {
            DialogResult choice = MessageBox.Show(
                FindForm(),
                "正在创建系统备份。确定要中止本次备份吗？\n\n中止后，系统盘不会受任何影响，程序会自动清理本次未完成的临时文件夹。",
                "确认取消备份",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (choice == DialogResult.Yes)
            {
                Shell.CancelButton.Enabled = false;
                Shell.CancelButton.Text = "正在安全停止并清理临时文件…";
                _backupCts?.Cancel();
            }

            return;
        }

        _onReturnHome();
    }

    private void HandleBackClicked()
    {
        if (IsBusy)
        {
            return;
        }

        if (CurrentStep == BackupWizardStep.SelectLocation)
        {
            _onReturnHome();
        }
        else if (CurrentStep == BackupWizardStep.ConfirmPreflight)
        {
            RenderStep1Body();
        }
    }

    private void HandleNextClicked()
    {
        if (IsBusy)
        {
            return;
        }

        switch (CurrentStep)
        {
            case BackupWizardStep.SelectLocation:
                AdvanceToPreflightConfirmation();
                break;
            case BackupWizardStep.ConfirmPreflight:
                StartBackupExecution();
                break;
            case BackupWizardStep.Completed:
                _onNavigateMediaMaker();
                break;
        }
    }

    private OnlineBackupRequest BuildCurrentRequest() => new()
    {
        TargetRootDirectory = _selectedTargetDirectory,
        IncludeEspImage = _includeEspArchive,
        IncludeSeparateWinReImage = _includeWinRe,
        AcknowledgeSamePhysicalDiskRisk = _acknowledgeSameDiskRisk
    };

    private string? EstimateRemainingTime(int? percent)
    {
        if (percent is not int p || p <= 15 || p >= 100)
        {
            return null;
        }

        TimeSpan elapsed = DateTimeOffset.UtcNow - _executionStartUtc;
        if (elapsed.TotalSeconds < 6)
        {
            return null;
        }

        double totalEstimatedSec = elapsed.TotalSeconds * (100.0 / p);
        double remainSec = Math.Max(1, totalEstimatedSec - elapsed.TotalSeconds);
        if (remainSec < 60)
        {
            return $"约 {(int)Math.Ceiling(remainSec)} 秒";
        }

        return $"约 {(int)Math.Ceiling(remainSec / 60.0)} 分钟";
    }

    private static string FormatElapsedDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 1)
        {
            return "已耗时 0 秒";
        }

        if (elapsed.TotalHours >= 1)
        {
            return $"已耗时 {(int)elapsed.TotalHours} 小时 {elapsed.Minutes:D2} 分 {elapsed.Seconds:D2} 秒";
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return $"已耗时 {(int)elapsed.TotalMinutes:D2} 分 {elapsed.Seconds:D2} 秒";
        }

        return $"已耗时 {Math.Max(1, (int)elapsed.TotalSeconds)} 秒";
    }

    private static string? SanitizeProgressItem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string text = raw;
        foreach (string term in UiTerminologyCatalog.ForbiddenMainUiTerms)
        {
            text = text.Replace(term, "备份数据", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private Control BuildOfflineFastBackupTipCard()
    {
        var card = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.BrandSoftBack,
            BorderColor = UiTheme.CardBorder,
            LeftAccentColor = UiTheme.BrandAccent,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 8, 0, 0),
            ColumnCount = 2,
            RowCount = 1
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var tipLbl = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 2, 12, 2),
            Text = "💡 追求更快速度？做好救援 U 盘后，可插上 U 盘重启进入纯净环境做“离线极速备份”（完全避开系统后台与杀毒实时拦截，速度更快、系统更干净）。"
        };

        var rebootToUsbBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(176, 32),
            Padding = new Padding(10, 3, 10, 3),
            Anchor = AnchorStyles.Right,
            Text = "重启进 U 盘极速备份(&U)"
        };
        rebootToUsbBtn.Click += (_, _) => PromptCleanRebootForOfflineBackup();

        card.Controls.Add(tipLbl, 0, 0);
        card.Controls.Add(rebootToUsbBtn, 1, 0);
        return card;
    }

    private void PromptCleanRebootForOfflineBackup()
    {
        const string prompt =
            "即将以“完全彻底关闭系统（非混合休眠）”的方式重启并进入蓝色高级启动菜单，方便您从救援 U 盘启动执行极速离线备份。\n\n" +
            "操作步骤：\n" +
            "1. 请先插好已经制作完成的【救援 U 盘】与【外置备份移动硬盘】，并保存所有正在编辑的文档；\n" +
            "2. 电脑重启进入蓝色菜单后，选择“使用设备”并点选您的救援 U 盘；\n" +
            "3. 进入救援中心后，点击“更多工具 → 备份这台电脑上的现有系统”即可全速打包。\n\n" +
            "是否确认已保存工作并立即重启？";

        if (MessageBox.Show(
                FindForm(),
                prompt,
                "重启进入救援 U 盘执行极速离线备份",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            return;
        }

        try
        {
            _backend.RestartToAdvancedBootMenu();
        }
        catch (SysBackException sbEx)
        {
            RenderErrorScreen(sbEx.Error, wasWriteStarted: false);
        }
        catch (Exception ex)
        {
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.BootRepairRequired,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            }, wasWriteStarted: false);
        }
    }

    private static string FormatStageHeadline(BackupWorkflowStage stage) => stage switch
    {
        BackupWorkflowStage.Preflight or BackupWorkflowStage.ScanningEfs => "第 1 步：检查磁盘空间与系统环境",
        BackupWorkflowStage.CreatingSnapshot => "第 2 步：创建系统运行中快照",
        BackupWorkflowStage.CapturingWindows => "第 3 步：打包并保存 Windows 系统分区文件",
        BackupWorkflowStage.CompletingSnapshot => "第 3 步：完成系统运行中快照一致性核对",
        BackupWorkflowStage.CapturingEsp or BackupWorkflowStage.CapturingWinRe =>
            $"第 4 步：保存{UiTerminologyCatalog.PartitionBootDisplayName}与{UiTerminologyCatalog.PartitionWinReDisplayName}",
        BackupWorkflowStage.HashingWim or BackupWorkflowStage.WritingManifest or BackupWorkflowStage.VerifyingPublishedBackup =>
            "第 5 步：完整读取并核对备份文件完整性",
        BackupWorkflowStage.Completed => "系统备份已完成并通过完整性检查",
        _ => "正在执行系统备份"
    };

    private static string BuildStageChecklistText(BackupWorkflowStage currentStage, DateTimeOffset? snapshotLocalTime)
    {
        string step1Mark = currentStage > BackupWorkflowStage.ScanningEfs ? "[✓]" : "[●]";
        string step2Mark = currentStage > BackupWorkflowStage.CreatingSnapshot
            ? "[✓]"
            : currentStage == BackupWorkflowStage.CreatingSnapshot
                ? "[●]"
                : "[ ]";
        string snapSuffix = snapshotLocalTime is DateTimeOffset ts
            ? $"（快照时间点：{ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}）"
            : string.Empty;

        string step3Mark = currentStage > BackupWorkflowStage.CompletingSnapshot
            ? "[✓]"
            : currentStage is BackupWorkflowStage.CapturingWindows or BackupWorkflowStage.CompletingSnapshot
                ? "[●]"
                : "[ ]";

        string step4Mark = currentStage > BackupWorkflowStage.CapturingWinRe
            ? "[✓]"
            : currentStage is BackupWorkflowStage.CapturingEsp or BackupWorkflowStage.CapturingWinRe
                ? "[●]"
                : "[ ]";

        string step5Mark = currentStage == BackupWorkflowStage.Completed
            ? "[✓]"
            : currentStage is BackupWorkflowStage.HashingWim or BackupWorkflowStage.WritingManifest or BackupWorkflowStage.VerifyingPublishedBackup
                ? "[●]"
                : "[ ]";

        return string.Join(Environment.NewLine,
        [
            $"{step1Mark} 1. 检查磁盘空间与系统环境",
            $"{step2Mark} 2. 创建系统运行中快照{snapSuffix}",
            $"{step3Mark} 3. 保存 Windows 系统分区文件",
            $"{step4Mark} 4. 保存{UiTerminologyCatalog.PartitionBootDisplayName}与{UiTerminologyCatalog.PartitionWinReDisplayName}",
            $"{step5Mark} 5. 完整读取并核对备份文件完整性"
        ]);
    }

    private static ModernCardPanel CreateSectionCard(string heading, string bodyText)
    {
        var panel = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 2
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Font = new Font(Control.DefaultFont, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = heading,
            Margin = new Padding(0, 0, 0, 4)
        }, 0, 0);
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = bodyText
        }, 0, 1);

        panel.Controls.Add(layout);
        return panel;
    }

    private static ModernCardPanel CreateHighlightBox(string heading, string bodyText)
    {
        ModernCardPanel panel = CreateSectionCard(heading, bodyText);
        panel.CardFillColor = UiTheme.WarnBannerBack;
        panel.BorderColor = UiTheme.WarnBannerBorder;
        panel.LeftAccentColor = UiTheme.AmberAccent;
        return panel;
    }

    private static string NormalizeRoot(string path)
    {
        string trimmed = path.Trim();
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        return trimmed.EndsWith('\\') ? trimmed : trimmed + "\\";
    }
}
