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
    private bool _useMaxCompression;
    private BackupEngineKind _selectedEngine = BackupEngineKind.Block;
    private bool _sourceIsBitLockerEncrypted;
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
    public BackupEngineKind SelectedEngine
    {
        get => _selectedEngine;
        set => _selectedEngine = value;
    }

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

            _sourceIsBitLockerEncrypted = winVol?.BitLockerState is BitLockerState.Unlocked or BitLockerState.Locked;
            if (_sourceIsBitLockerEncrypted)
            {
                _selectedEngine = BackupEngineKind.Wim;
            }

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
            var noticePill = new StatusPillControl(_step1InlineNotice, StatusPillTone.Warning)
            {
                Margin = new Padding(0, 0, 0, 10)
            };
            body.Controls.Add(noticePill);
        }

        // 优先推荐离线备份引导卡片（简洁图标 + 标题 + 一键去制作救援 U 盘 / 已有 U 盘重启离线备份，详细说明放悬停）
        var offlineRecCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.BrandSoftBack,
            BorderColor = UiTheme.CardHoverBorder,
            LeftAccentColor = UiTheme.BrandAccent,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10),
            ColumnCount = 3,
            RowCount = 1
        };
        offlineRecCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        offlineRecCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        offlineRecCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        offlineRecCard.Controls.Add(new FeatureIconBadge(FeatureIconKind.OfflineBackup, size: 34)
        {
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 10, 0)
        }, 0, 0);

        var offlineRecLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccentPressed,
            BackColor = Color.Transparent,
            Text = "★ 优先推荐：用救援 U 盘启动执行纯净离线备份",
            Margin = new Padding(0, 2, 8, 2)
        };
        HoverHelp.Bind(
            offlineRecCard,
            "在救援 U 盘离线环境下 Windows 未运行，无后台程序、浏览器缓存或杀毒软件实时占用，备份更干净彻底；下方为不关机的在线热备份。",
            includeChildren: false);
        HoverHelp.Bind(
            offlineRecLabel,
            "在救援 U 盘离线环境下 Windows 未运行，无后台程序、浏览器缓存或杀毒软件实时占用，备份更干净彻底；下方为不关机的在线热备份。");
        offlineRecCard.Controls.Add(offlineRecLabel, 1, 0);

        var offlineActions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty
        };

        var goMakeUsbBtn = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(134, 32),
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 0, 6, 0),
            Text = "去制作救援 U 盘(&M)"
        };
        HoverHelp.Bind(goMakeUsbBtn, "立即前往制作可启动救援 U 盘，做好后从 U 盘启动即可在主界面直接离线备份这台电脑。", includeChildren: false);
        goMakeUsbBtn.Click += (_, _) => _onNavigateMediaMaker();

        var rebootOfflineBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(136, 32),
            Padding = new Padding(10, 3, 10, 3),
            Margin = Padding.Empty,
            Text = "已有 U 盘 · 重启备份(&U)"
        };
        HoverHelp.Bind(rebootOfflineBtn, "已插好救援 U 盘时，点击彻底关闭混合休眠并重启进入蓝色启动菜单，从 U 盘执行纯净离线备份。", includeChildren: false);
        rebootOfflineBtn.Click += (_, _) => PromptCleanRebootForOfflineBackup();

        offlineActions.Controls.Add(goMakeUsbBtn);
        offlineActions.Controls.Add(rebootOfflineBtn);
        offlineRecCard.Controls.Add(offlineActions, 2, 0);
        body.Controls.Add(offlineRecCard);

        foreach (BackupTargetCandidate candidate in _candidates)
        {
            body.Controls.Add(CreateCandidateCard(candidate));
        }

        if (_candidates.Count == 0 || !_candidates.Any(c => c.IsSelectable))
        {
            body.Controls.Add(new StatusPillControl(
                "[!] 未检测到可用备份盘",
                StatusPillTone.Warning,
                "支持保存到外置移动硬盘、本机其他硬盘或当前硬盘的其他 NTFS/exFAT 分区；请确认空间充足后点击“扫描”刷新。")
            {
                Margin = new Padding(0, 4, 0, 8)
            });
        }

        var folderBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 6)
        };

        _targetFolderValueLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = string.IsNullOrWhiteSpace(_selectedTargetDirectory)
                ? "未选位置"
                : _selectedTargetDirectory,
            Margin = new Padding(0, 8, 10, 6)
        };
        HoverHelp.Bind(_targetFolderValueLabel, "当前备份保存目录；点击“浏览”可打开完整文件浏览器更改或新建文件夹。");

        var browseBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(88, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 6, 0),
            Text = "浏览(&R)",
        };
        HoverHelp.Bind(browseBtn, "打开完整文件浏览器，查看或选择其他备份文件夹。", includeChildren: false);
        browseBtn.Click += (_, _) => OpenCustomFolderPicker();

        var rescanBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(84, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 6, 0),
            Text = "扫描(&F)",
        };
        HoverHelp.Bind(rescanBtn, "重新枚举当前连接的硬盘与分区。", includeChildren: false);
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
                Padding = new Padding(14, 8, 14, 8),
                Margin = new Padding(0, 4, 0, 8)
            };

            _sameDiskRiskCheckBox = new CheckBox
            {
                AutoSize = true,
                Checked = _acknowledgeSameDiskRisk,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.WarnBannerFore,
                BackColor = Color.Transparent,
                Text = "已知悉同盘风险，事后另存外置盘(&K)",
                UseMnemonic = true
            };
            HoverHelp.Bind(_sameDiskRiskCheckBox, "该分区与当前 Windows 在同一块物理硬盘上；整盘损坏时备份也会同时丢失，建议另存到移动硬盘。");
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
            ForeColor = UiTheme.DangerBannerFore,
            Margin = new Padding(0, 2, 0, 8)
        };
        body.Controls.Add(_step1InlineConflictLabel);

        body.Controls.Add(BuildEngineSelectorCard());

        var noteRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 2, 0, 8)
        };
        noteRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        noteRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        noteRow.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "备注：",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 8, 4)
        }, 0, 0);

        _noteTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            MaxLength = 200,
            Text = _userNote,
            PlaceholderText = "备注（可选）"
        };
        HoverHelp.Bind(_noteTextBox, "为这份系统备份添加简短标记（如“装好办公软件后的干净系统”），方便以后识别。");
        _noteTextBox.TextChanged += (_, _) => _userNote = _noteTextBox.Text;
        noteRow.Controls.Add(_noteTextBox, 1, 0);
        body.Controls.Add(noteRow);

        body.Controls.Add(BuildAdvancedOptionsPanel());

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
            ColumnCount = 2,
            RowCount = 1
        };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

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
            card.Click += (_, _) =>
            {
                if (!selected)
                {
                    ApplySelectedCandidate(candidate, candidate.DefaultCatalogDirectory, resetRiskAck: true);
                    RenderStep1Body();
                }
            };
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

        string badgeText = !candidate.IsSelectable
            ? "🔒 不可选"
            : candidate.IsRecommended && candidate.IsExternalDrive
                ? "✓ 推荐外置盘"
                : candidate.IsRecommended
                    ? "✓ 独立内置盘"
                    : candidate.IsSamePhysicalDiskAsSource
                        ? "! 同盘其他分区"
                        : "可用";
        StatusPillTone badgeTone = !candidate.IsSelectable
            ? StatusPillTone.Neutral
            : candidate.IsRecommended
                ? StatusPillTone.Brand
                : candidate.IsSamePhysicalDiskAsSource
                    ? StatusPillTone.Warning
                    : StatusPillTone.Safe;

        inner.Controls.Add(new StatusPillControl(badgeText, badgeTone)
        {
            Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 0, 0)
        }, 1, 0);

        HoverHelp.Bind(card, candidate.ReasonAndNextStepText, includeChildren: true);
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
            RowCount = 4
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

        var maxCompChk = new CheckBox
        {
            AutoSize = true,
            Checked = _useMaxCompression,
            Visible = _selectedEngine == BackupEngineKind.Wim,
            Text = "文件级模式下使用极限高压缩（体积约再小 10%，但耗时会增加数倍；默认使用极速压缩）",
            Margin = new Padding(0, 4, 0, 0)
        };
        maxCompChk.CheckedChanged += (_, _) => _useMaxCompression = maxCompChk.Checked;

        inner.Controls.Add(winReChk, 0, 0);
        inner.Controls.Add(winReWarnLabel, 0, 1);
        inner.Controls.Add(espChk, 0, 2);
        inner.Controls.Add(maxCompChk, 0, 3);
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
            _backend.CreateFileBrowserCallbacks(allowManagement: true),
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

        string excludedDataText = inspection.OtherLocalDataVolumeDescriptions.Count > 0
            ? $"其他分区（{string.Join("、", inspection.OtherLocalDataVolumeDescriptions)}）里的个人文件不会进入系统备份，请另行保管。"
            : "系统盘以外的其他分区或硬盘文件不会进入系统备份，请另行保管。";

        // 3 张横向极简图标摘要卡（对照设计稿 03-app-backup-step2.jpg），详细说明放悬停浮层
        var summaryGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 12)
        };
        summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));

        summaryGrid.Controls.Add(CreateCompactScopeCard(
            FeatureIconKind.CheckCircle,
            "包含内容",
            $"{winLetter} ({usedText})",
            StatusPillTone.Safe,
            string.Join(Environment.NewLine, includedLines),
            new Padding(0, 0, 8, 0)), 0, 0);

        summaryGrid.Controls.Add(CreateCompactScopeCard(
            FeatureIconKind.ArchiveBox,
            "不包含",
            inspection.OtherLocalDataVolumeDescriptions.Count > 0 ? $"{inspection.OtherLocalDataVolumeDescriptions.Count} 个资料分区" : "其他资料分区",
            StatusPillTone.Neutral,
            excludedDataText,
            new Padding(4, 0, 4, 0)), 1, 0);

        string encTitle = report.SourceEncryption == SourceEncryptionState.UnlockedCaptured ? "加密提醒" : (report.IsSamePhysicalDiskAsSource ? "同盘提醒" : "存储安全");
        string encBadge = report.SourceEncryption == SourceEncryptionState.UnlockedCaptured
            ? "BitLocker 已解锁"
            : (report.IsSamePhysicalDiskAsSource ? "! 同盘存放" : "✓ 外置独立盘");
        StatusPillTone encTone = (report.SourceEncryption == SourceEncryptionState.UnlockedCaptured || report.IsSamePhysicalDiskAsSource)
            ? StatusPillTone.Warning
            : StatusPillTone.Safe;
        string encTip = report.SourceEncryption == SourceEncryptionState.UnlockedCaptured
            ? $"当前 {winLetter} 开启了 BitLocker 加密，本次备份将以未加密形式保存；请保管好移动硬盘并留存 48 位恢复密钥（https://aka.ms/myrecoverykey）。"
            : (report.IsSamePhysicalDiskAsSource
                ? "备份与当前系统在同一块硬盘上；完成后建议另存一份到移动硬盘。"
                : "保存到独立外置硬盘，且备份期间自动防睡眠。");

        summaryGrid.Controls.Add(CreateCompactScopeCard(
            FeatureIconKind.UnlockKey,
            encTitle,
            encBadge,
            encTone,
            encTip,
            new Padding(8, 0, 0, 0)), 2, 0);

        body.Controls.Add(summaryGrid);

        var destBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 2, 0, 8)
        };
        destBar.Controls.Add(new StatusPillControl(
            $"📁 {_selectedTargetDirectory}",
            StatusPillTone.Brand,
            $"备份保存目录：{_selectedTargetDirectory}" + (string.IsNullOrWhiteSpace(_userNote) ? string.Empty : $"\n备注：{BackupNoteStore.SanitizeNote(_userNote)}"))
        {
            Margin = new Padding(0, 0, 8, 4)
        });
        destBar.Controls.Add(new StatusPillControl(
            $"预计 {BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.TotalRequiredBytes)}",
            StatusPillTone.Neutral,
            $"目标盘当前可用：{BackupLocationRecommender.FormatGigabytes(report.SpaceEstimate.TargetAvailableFreeBytes)}")
        {
            Margin = new Padding(0, 0, 8, 4)
        });
        destBar.Controls.Add(new StatusPillControl(
            "? 备份说明",
            StatusPillTone.Neutral,
            "• 休眠与虚拟内存临时文件会自动跳过。\n• 旧版 WSL 1 特殊扩展属性不保留（WSL 2 不受影响）。\n• 备份期间自动阻止电脑睡眠，请勿断电或拔盘。")
        {
            Margin = new Padding(0, 0, 0, 4)
        });
        body.Controls.Add(destBar);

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

        string sizeText = BackupLocationRecommender.FormatGigabytes(result.Manifest.PrimaryPayloadSizeBytes);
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

        var heroCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 12,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.SafeBannerBorder,
            LeftAccentColor = UiTheme.EmeraldAccent,
            Padding = new Padding(18, 16, 18, 16),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 2,
            RowCount = 2
        };
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var okIcon = new FeatureIconBadge(FeatureIconKind.CheckCircle, size: 52)
        {
            Margin = new Padding(0, 2, 14, 0),
            Anchor = AnchorStyles.Left
        };
        heroCard.Controls.Add(okIcon, 0, 0);
        heroCard.SetRowSpan(okIcon, 2);

        heroCard.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.25f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = "备份完成并已校验",
            Margin = new Padding(0, 0, 0, 8)
        }, 1, 0);

        var pillsRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = Padding.Empty
        };
        pillsRow.Controls.Add(new StatusPillControl($"🕒 {snapshotLocalTime}", StatusPillTone.Brand, "快照时间点：恢复系统时将精确回到这一时刻。") { Margin = new Padding(0, 0, 6, 4) });
        pillsRow.Controls.Add(new StatusPillControl($"✓ {sizeText} · 已通过", StatusPillTone.Safe, $"保存位置：{result.BackupDirectoryPath}\n未包含：{excludedSummary}") { Margin = new Padding(0, 0, 6, 4) });
        if (result.CapturedPlaintextFromUnlockedBitLocker)
        {
            pillsRow.Controls.Add(new StatusPillControl("! 明文加密提醒", StatusPillTone.Warning, "源系统开启了 BitLocker，备份以明文保存，请妥善保管移动硬盘与 48 位恢复密钥。") { Margin = new Padding(0, 0, 6, 4) });
        }

        if (result.IsSamePhysicalDiskAsSource)
        {
            pillsRow.Controls.Add(new StatusPillControl("! 同盘存放", StatusPillTone.Warning, "该备份与系统在同一块硬盘上，建议另存一份到外置移动硬盘。") { Margin = new Padding(0, 0, 6, 4) });
        }

        heroCard.Controls.Add(pillsRow, 1, 1);
        HoverHelp.Bind(heroCard, string.Join(Environment.NewLine, summaryLines), includeChildren: false);
        body.Controls.Add(heroCard);

        // 独立展示“救援 U 盘尚未验证”精简条（悬停展示详细指引）
        var mediaStrip = new StatusPillControl(
            "[!] 救援 U 盘尚未验证（悬停查看原因 · 点击右下角立即制作）",
            StatusPillTone.Warning,
            "光有系统备份还不够——当电脑系统损坏无法进入 Windows 时，必须依靠救援 U 盘启动电脑才能把系统恢复回来。")
        {
            Margin = new Padding(0, 0, 0, 10)
        };
        body.Controls.Add(mediaStrip);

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
                $"Engine={result.Manifest.Engine}",
                $"CapturedUtc={result.Manifest.Capture.CapturedUtc:O}",
                $"ImageCount={result.Manifest.Images.Count}",
                $"FileSizeBytes={result.Manifest.PrimaryPayloadSizeBytes}",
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

    private Control BuildEngineSelectorCard()
    {
        var card = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(14, 9, 14, 9),
            Margin = new Padding(0, 0, 0, 8)
        };

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = Padding.Empty
        };

        flow.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "备份引擎：",
            Margin = new Padding(0, 4, 8, 2)
        });

        var rbBlock = new RadioButton
        {
            AutoSize = true,
            Checked = !_sourceIsBitLockerEncrypted && _selectedEngine == BackupEngineKind.Block,
            Enabled = !_sourceIsBitLockerEncrypted,
            Font = new Font(Font, FontStyle.Bold),
            Text = "⚡ 极速整分区备份（推荐 · 只打包已用数据并压缩，不占全盘空间）",
            Margin = new Padding(0, 2, 14, 2)
        };
        HoverHelp.Bind(
            rbBlock,
            _sourceIsBitLockerEncrypted
                ? "当前系统盘开启了磁盘加密，为确保恢复后重新加密稳妥一致，已自动选用文件级兼容备份。"
                : "自动跳过空闲未使用空间及虚拟内存、休眠文件，只并行压缩实际已用有效数据块（如 256 GB 系统盘实际占用 100 GB，备份文件仅约 40～60 GB，无需 256 GB 空间；仅要求将来恢复的目标分区容量不小于当前系统分区）。");

        var rbWim = new RadioButton
        {
            AutoSize = true,
            Checked = _sourceIsBitLockerEncrypted || _selectedEngine == BackupEngineKind.Wim,
            Text = "📦 文件级兼容备份（支持迁移到更小硬盘或加密盘）",
            Margin = new Padding(0, 2, 4, 2)
        };
        HoverHelp.Bind(
            rbWim,
            "逐个文件打包压缩，耗时较长，但支持将来恢复到总容量更小的新硬盘，且适配开启了磁盘加密的系统分区。");

        rbBlock.CheckedChanged += (_, _) =>
        {
            if (rbBlock.Checked && _selectedEngine != BackupEngineKind.Block)
            {
                _selectedEngine = BackupEngineKind.Block;
                RenderStep1Body();
            }
        };
        rbWim.CheckedChanged += (_, _) =>
        {
            if (rbWim.Checked && _selectedEngine != BackupEngineKind.Wim)
            {
                _selectedEngine = BackupEngineKind.Wim;
                RenderStep1Body();
            }
        };

        flow.Controls.Add(rbBlock);
        flow.Controls.Add(rbWim);
        card.Controls.Add(flow);
        return card;
    }

    private OnlineBackupRequest BuildCurrentRequest() => new()
    {
        TargetRootDirectory = _selectedTargetDirectory,
        IncludeEspImage = _includeEspArchive,
        IncludeSeparateWinReImage = _includeWinRe,
        AcknowledgeSamePhysicalDiskRisk = _acknowledgeSameDiskRisk,
        Engine = _sourceIsBitLockerEncrypted ? BackupEngineKind.Wim : _selectedEngine,
        Compression = _useMaxCompression ? WimCompression.Lzx : WimCompression.Xpress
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

    private void PromptCleanRebootForOfflineBackup()
    {
        const string prompt =
            "即将以“完全彻底关闭系统（非混合休眠）”的方式重启并进入蓝色高级启动菜单，方便您从救援 U 盘启动执行极速离线备份。\n\n" +
            "操作步骤：\n" +
            "1. 请先插好已经制作完成的【救援 U 盘】与【外置备份移动硬盘】，并保存所有正在编辑的文档；\n" +
            "2. 电脑重启进入蓝色菜单后，选择“使用设备”并点选您的救援 U 盘；\n" +
            "3. 进入救援中心后，直接点击主界面的“备份这台电脑”即可全速离线打包（启动后也可拔出 U 盘再插移动硬盘）。\n\n" +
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

    private static Control CreateCompactScopeCard(
        FeatureIconKind iconKind,
        string title,
        string badgeText,
        StatusPillTone tone,
        string hoverTooltip,
        Padding margin)
    {
        var card = new ModernCardTable
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(160, 108),
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(12, 12, 12, 12),
            Margin = margin,
            ColumnCount = 1,
            RowCount = 3,
            Cursor = Cursors.Help
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        card.Controls.Add(new FeatureIconBadge(iconKind, size: 34)
        {
            Margin = new Padding(0, 0, 0, 6)
        }, 0, 0);
        card.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Control.DefaultFont, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = title,
            Margin = new Padding(0, 0, 0, 6)
        }, 0, 1);
        card.Controls.Add(new StatusPillControl(badgeText, tone)
        {
            Margin = Padding.Empty
        }, 0, 2);

        HoverHelp.Bind(card, hoverTooltip, includeChildren: true);
        return card;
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
