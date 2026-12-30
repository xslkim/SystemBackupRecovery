using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.OfflineBackup;

namespace SysBack.RE.Tools;

/// <summary>
/// 离线系统备份向导（“备份这台电脑上的现有系统”，PLAN.md §3.4；docs/ux/re-flows-and-wireframes.md；TASKS.md T43/T44）。
/// 自动排除救援环境自身，默认不预选源系统与保存位置，支持自绘中文文件夹浏览与同盘风险明确确认。
/// </summary>
public sealed class OfflineBackupWizardView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Action _onReturn;

    private IReadOnlyList<OfflineWindowsInstallationCandidate> _candidates = [];
    private OfflineWindowsInstallationCandidate? _selectedInstallation;
    private string _targetDirectoryPath = string.Empty;
    private bool _includeSeparateRecovery = true;
    private OnlineBackupResult? _backupResult;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;

    public OfflineBackupWizardView(
        IReShellWorkspace workspace,
        IReToolsBackend toolsBackend,
        Action onReturn)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(toolsBackend);
        ArgumentNullException.ThrowIfNull(onReturn);

        _workspace = workspace;
        _toolsBackend = toolsBackend;
        _onReturn = onReturn;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = "备份这台电脑上的现有系统（离线备份）"
        };

        Shell.CancelButton.Click += (_, _) => HandleCancel();
        Shell.BackButton.Click += (_, _) => HandleBack();
        Shell.NextButton.Click += (_, _) => HandleNext();

        Controls.Add(Shell);

        LoadStep1SelectSourceAndTarget();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public OfflineBackupWizardStep CurrentStep { get; private set; } = OfflineBackupWizardStep.SelectSourceAndDestination;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public OfflineWindowsInstallationCandidate? SelectedInstallation => _selectedInstallation;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public CheckBox? ConfirmCheckBox { get; private set; }

    public void SelectInstallationAndTargetForTest(int candidateIndex, string targetDirectoryPath)
    {
        _selectedInstallation = _candidates[candidateIndex];
        _targetDirectoryPath = targetDirectoryPath;
        UpdateStep1NextEnabled();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke(() => RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm()));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _activeCts?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void LoadStep1SelectSourceAndTarget()
    {
        _selectedInstallation = null;
        _targetDirectoryPath = string.Empty;
        ConfirmCheckBox = null;

        CurrentStep = OfflineBackupWizardStep.SelectSourceAndDestination;
        Shell.HeaderTitle = "备份这台电脑上的现有系统（离线备份）";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        _candidates = _toolsBackend.DiscoverOfflineInstallations();
        bool singleAutoSelected = _candidates.Count == 1;
        if (singleAutoSelected)
        {
            _selectedInstallation = _candidates[0];
        }

        Shell.StepText = singleAutoSelected
            ? "第 1 / 2 步：已自动识别本机系统，请选择保存位置"
            : "第 1 / 2 步：选择要备份的 Windows 系统与备份保存文件夹";

        var root = CreateScrollColumn();

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = singleAutoSelected ? UiTheme.SafeBannerFore : UiTheme.TextPrimary,
            Text = _candidates.Count == 0
                ? "暂未发现已解锁且可读的 Windows 系统分区。若系统盘开启了加密，请先点击下方按钮输入恢复密钥解锁："
                : singleAutoSelected
                    ? "1. [✓] 已自动识别并选定本机唯一的 Windows 系统："
                    : "1. 检测到多个系统，请选择需要离线备份的 Windows 系统：",
            Margin = new Padding(0, 0, 0, 6)
        });

        foreach (OfflineWindowsInstallationCandidate item in _candidates)
        {
            string friendlyOs = Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName(
                item.ProductName,
                item.ProductName,
                item.WindowsBuild);
            string osName = RePlanningHelper.SanitizePlainUiText(friendlyOs);
            string diskModel = RePlanningHelper.SanitizePlainUiText(item.DiskDisplayModel);
            bool isInitiallyChecked = ReferenceEquals(_selectedInstallation, item);

            var card = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                CardFillColor = isInitiallyChecked ? UiTheme.CardSelectedBack : UiTheme.CardBack,
                BorderColor = isInitiallyChecked ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
                LeftAccentColor = isInitiallyChecked ? UiTheme.BrandAccent : null,
                Padding = new Padding(14, 10, 14, 10),
                Margin = new Padding(0, 0, 0, 8)
            };

            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = isInitiallyChecked,
                Font = new Font(Font, FontStyle.Bold),
                BackColor = Color.Transparent,
                Text = $"{osName}（版本 {item.WindowsBuild}）· 原系统盘符 {item.OfflineRegistryWindowsDriveLetter} · 硬盘 #{item.DiskNumber}（{diskModel}，{RePlanningHelper.FormatCapacity(item.WindowsPartitionLengthBytes)}）",
                Margin = Padding.Empty
            };
            rb.CheckedChanged += (_, _) =>
            {
                card.CardFillColor = rb.Checked ? UiTheme.CardSelectedBack : UiTheme.CardBack;
                card.BorderColor = rb.Checked ? UiTheme.CardSelectedBorder : UiTheme.CardBorder;
                card.LeftAccentColor = rb.Checked ? UiTheme.BrandAccent : null;
                if (rb.Checked)
                {
                    _selectedInstallation = item;
                    UpdateStep1NextEnabled();
                }
            };
            card.Controls.Add(rb);
            root.Controls.Add(card);
        }

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "2. 选择备份保存位置（建议保存在独立的外置移动硬盘上）：",
            Margin = new Padding(0, 10, 0, 4)
        });

        var targetPathLabel = new Label
        {
            AutoSize = true,
            Text = "当前未选择保存文件夹",
            Margin = new Padding(0, 2, 0, 6)
        };
        root.Controls.Add(targetPathLabel);

        var includeWinReCb = new CheckBox
        {
            AutoSize = true,
            Checked = _includeSeparateRecovery,
            Text = $"同时包含 {UiTerminologyCatalog.PartitionWinReDisplayName}（推荐）(&W)",
            UseMnemonic = true,
            Margin = new Padding(0, 4, 0, 8)
        };
        includeWinReCb.CheckedChanged += (_, _) => _includeSeparateRecovery = includeWinReCb.Checked;
        root.Controls.Add(includeWinReCb);

        var btnBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true
        };

        Button browseTargetBtn = CreateActionButton("选择保存文件夹(&B)...");
        browseTargetBtn.Click += (_, _) =>
        {
            using var dlg = new PeDirectoryAndDriverBrowserDialog(_workspace, "选择用于保存离线系统备份的文件夹", selectInfFileMode: false);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                _targetDirectoryPath = Path.Combine(dlg.SelectedPath, "SysBack");
                targetPathLabel.Text = $"已选定保存目录：{_targetDirectoryPath}";
                UpdateStep1NextEnabled();
            }
        };

        Button unlockBtn = CreateActionButton("解锁加密分区(&U)...");
        unlockBtn.Click += (_, _) =>
        {
            IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
            if (locked.Count > 0)
            {
                using var dlg = new VolumeUnlockDialog(_workspace, locked);
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
                {
                    LoadStep1SelectSourceAndTarget();
                }
            }
        };

        btnBar.Controls.Add(browseTargetBtn);
        btnBar.Controls.Add(unlockBtn);
        root.Controls.Add(btnBar);

        SwapBody(root);
    }

    private void UpdateStep1NextEnabled()
    {
        Shell.NextButton.Enabled = _selectedInstallation is not null && !string.IsNullOrWhiteSpace(_targetDirectoryPath);
    }

    private void RenderStep2Confirm()
    {
        if (_selectedInstallation is null || string.IsNullOrWhiteSpace(_targetDirectoryPath))
        {
            return;
        }

        CurrentStep = OfflineBackupWizardStep.ConfirmBackup;
        Shell.StepText = "第 2 步（共 2 步）：核对离线备份信息并确认（默认焦点在“取消”）";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "开始离线备份(&S)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        bool isSameDisk = IsTargetOnSamePhysicalDisk(_selectedInstallation.DiskNumber, _targetDirectoryPath);

        var root = CreateScrollColumn();
        if (isSameDisk)
        {
            root.Controls.Add(CreateBannerLabel(
                "[!] 风险提醒：您选择的保存位置与待备份系统位于同一块物理硬盘的其他分区。一旦该硬盘硬件损坏，系统和这份备份会同时丢失；建议事后另存一份到独立外置硬盘。"));
        }

        string friendlyConfirmOs = Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName(
            _selectedInstallation.ProductName,
            _selectedInstallation.ProductName,
            _selectedInstallation.WindowsBuild);
        string osName = RePlanningHelper.SanitizePlainUiText(friendlyConfirmOs);
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Text = $"• 待备份系统：{osName}（{_selectedInstallation.WindowsBuild}，原系统盘符 {_selectedInstallation.OfflineRegistryWindowsDriveLetter}）\n" +
                   $"• 备份保存目录：{_targetDirectoryPath}\n" +
                   "• 安全检查：程序将在备份前确认该系统已完全关机（非休眠状态）、无待修复文件系统错误，并在完成后完整读取核对备份校验值。",
            Margin = new Padding(0, 4, 0, 10)
        });

        ConfirmCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = new Font(Font, FontStyle.Bold),
            Text = isSameDisk
                ? "我已知悉同盘保存的单盘故障风险，确认开始离线备份系统(&K)"
                : "我已核对备份来源与保存位置，确认开始离线备份系统(&K)",
            UseMnemonic = true,
            Margin = new Padding(0, 4, 0, 8)
        };
        ConfirmCheckBox.CheckedChanged += (_, _) => Shell.NextButton.Enabled = ConfirmCheckBox.Checked;
        root.Controls.Add(ConfirmCheckBox);

        SwapBody(root);
        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private async Task ExecuteOfflineBackupAsync()
    {
        if (_selectedInstallation is null || string.IsNullOrWhiteSpace(_targetDirectoryPath) || _isBusy)
        {
            return;
        }

        _isBusy = true;
        _activeCts = new CancellationTokenSource();
        CurrentStep = OfflineBackupWizardStep.Executing;
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "取消备份(&C)";

        var prog = new OperationProgressControl { Dock = DockStyle.Top };
        prog.UpdateProgress("正在检查系统关机与分区健康状态…", 2, null, _workspace.Journal.Location is null);
        var col = CreateScrollColumn();
        col.Controls.Add(prog);
        SwapBody(col);

        bool sameDisk = IsTargetOnSamePhysicalDisk(_selectedInstallation.DiskNumber, _targetDirectoryPath);
        try
        {
            _backupResult = await _toolsBackend.ExecuteOfflineBackupAsync(
                new OfflineBackupRequest
                {
                    BootSource = _workspace.StartupReport.BootSource,
                    SourceDiskNumber = _selectedInstallation.DiskNumber,
                    SourceWindowsPartitionGuid = _selectedInstallation.WindowsPartitionGuid,
                    TargetRootDirectory = _targetDirectoryPath,
                    IncludeSeparateWinReImage = _includeSeparateRecovery,
                    AcknowledgeSamePhysicalDiskRisk = sameDisk,
                    JournalFilePath = _workspace.Journal.Location
                },
                new Progress<OnlineBackupProgress>(p =>
                    prog.UpdateDetailedProgress(
                        RePlanningHelper.SanitizePlainUiText(FormatOfflineBackupStageTitle(p.Stage)),
                        p.Percent,
                        transferMetricsText: string.IsNullOrWhiteSpace(p.CurrentItem) ? null : RePlanningHelper.SanitizePlainUiText(p.CurrentItem),
                        bannerMode: ProgressBannerMode.DiskWriteDoNotPowerOff,
                        isDegradedJournal: _workspace.Journal.Location is null)),
                _activeCts.Token);

            RenderCompleted();
        }
        catch (SysBackException sex)
        {
            ShowError(sex.Error);
        }
        catch (OperationCanceledException)
        {
            ShowError(new SysBackError { Id = SysBackErrorId.Canceled, Phase = OperationPhase.WriteStarted });
        }
        catch (Exception ex)
        {
            ShowError(new SysBackError { Id = SysBackErrorId.WimFailed, Phase = OperationPhase.WriteStarted, Detail = ex.Message });
        }
        finally
        {
            _isBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void RenderCompleted()
    {
        CurrentStep = OfflineBackupWizardStep.Completed;
        Shell.HeaderTitle = "离线系统备份已完成并通过完整性校验";
        Shell.StepText = "备份已安全保存，随时可用于系统恢复";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

        var root = CreateScrollColumn();
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            Text = "[✓] 离线系统备份创建完成并通过完整校验",
            Margin = new Padding(0, 0, 0, 8)
        });

        if (_backupResult is not null)
        {
            root.Controls.Add(new Label
            {
                AutoSize = true,
                Text = $"• 保存文件夹：{_backupResult.BackupDirectoryPath}\n" +
                       $"• 备份文件大小：{RePlanningHelper.FormatCapacity(_backupResult.Manifest.Wim.FileSizeBytes)}\n" +
                       $"• 原系统内盘符：{_backupResult.Manifest.Source.WindowsDriveLetter}\n" +
                       "• 完整性状态：已顺序完整读取并核对通过。",
                Margin = new Padding(0, 0, 0, 8)
            });
        }

        SwapBody(root);
    }

    private static string FormatOfflineBackupStageTitle(BackupWorkflowStage stage) => stage switch
    {
        BackupWorkflowStage.Preflight or BackupWorkflowStage.ScanningEfs => "第 1 步：检查离线系统状态与可用空间",
        BackupWorkflowStage.CapturingWindows => "第 2 步：纯净环境极速高压缩打包系统分区",
        BackupWorkflowStage.CapturingEsp or BackupWorkflowStage.CapturingWinRe => "第 3 步：保存启动分区与恢复功能分区",
        BackupWorkflowStage.HashingWim or BackupWorkflowStage.WritingManifest or BackupWorkflowStage.VerifyingPublishedBackup => "第 4 步：完整读取并核对备份文件完整性",
        BackupWorkflowStage.Completed => "离线系统备份已完成",
        _ => "正在执行离线系统备份"
    };

    private void ShowError(SysBackError error)
    {
        CurrentStep = OfflineBackupWizardStep.Error;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

        UserErrorMessage msg = ErrorMessageCatalog.Format(error, OperationKind.BackupOffline, wasWriteStarted: false);
        var errCtrl = new StructuredErrorControl(msg) { Dock = DockStyle.Top };
        errCtrl.CancelOrReturnButton.Click += (_, _) => _onReturn();
        errCtrl.PrimaryActionButton.Click += (_, _) => LoadStep1SelectSourceAndTarget();

        var col = CreateScrollColumn();
        col.Controls.Add(errCtrl);
        SwapBody(col);
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private bool IsTargetOnSamePhysicalDisk(int sourceDiskNumber, string targetPath)
    {
        string? root = Path.GetPathRoot(targetPath);
        if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
        {
            return false;
        }

        char dl = char.ToUpperInvariant(root[0]);
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        VolumeInfo? vol = snap.Volumes.FirstOrDefault(v => v.DriveLetter.HasValue && char.ToUpperInvariant(v.DriveLetter.Value) == dl);
        return vol is not null && vol.DiskExtents.Any(e => e.DiskNumber == sourceDiskNumber);
    }

    private void HandleCancel()
    {
        if (_isBusy && _activeCts is not null)
        {
            _activeCts.Cancel();
            return;
        }

        _onReturn();
    }

    private void HandleBack()
    {
        if (!_isBusy && CurrentStep == OfflineBackupWizardStep.ConfirmBackup)
        {
            LoadStep1SelectSourceAndTarget();
        }
    }

    private void HandleNext()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == OfflineBackupWizardStep.SelectSourceAndDestination)
        {
            RenderStep2Confirm();
        }
        else if (CurrentStep == OfflineBackupWizardStep.ConfirmBackup)
        {
            _ = ExecuteOfflineBackupAsync();
        }
    }

    private static TableLayoutPanel CreateScrollColumn()
    {
        var col = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        col.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return col;
    }

    private Label CreateBannerLabel(string text) => new()
    {
        AutoSize = true,
        BorderStyle = BorderStyle.None,
        BackColor = UiTheme.WarnBannerBack,
        ForeColor = UiTheme.WarnBannerFore,
        Font = new Font(Font, FontStyle.Bold),
        Padding = new Padding(12, 8, 12, 8),
        Margin = new Padding(0, 0, 0, 8),
        Text = text
    };

    private static Button CreateActionButton(string text) =>
        new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(156, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 6),
            Text = text,
        };

    private void SwapBody(Control content)
    {
        Shell.BodyPanel.SuspendLayout();
        Control[] old = Shell.BodyPanel.Controls.Cast<Control>().ToArray();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(content);
        Shell.BodyPanel.ResumeLayout();
        foreach (Control c in old)
        {
            c.Dispose();
        }

        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }
}
