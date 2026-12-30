using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Text;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Tools;

/// <summary>
/// T0 “更多工具”中心面板（PLAN.md §1.5、§9.3；docs/ux/re-flows-and-wireframes.md；TASKS.md T44）。
/// 统一汇集离线系统备份、独立启动配置修复、中文目录浏览、BitLocker 解锁、加载硬盘控制器驱动以及脱敏诊断包预览与导出。
/// </summary>
public sealed class ToolsHubView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Action _onReturnHome;
    private readonly Action _onOpenOfflineBackup;
    private readonly Action _onOpenBootRepair;
    private readonly Label _deviceSummaryLabel;
    private readonly Label _journalStatusLabel;
    private readonly Label _actionResultLabel;
    private readonly Panel _diagnosticsPreviewPanel;
    private readonly TextBox _diagnosticsPreviewBox;

    public ToolsHubView(
        IReShellWorkspace workspace,
        IReToolsBackend toolsBackend,
        Action onReturnHome,
        Action onOpenOfflineBackup,
        Action onOpenBootRepair)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(toolsBackend);
        ArgumentNullException.ThrowIfNull(onReturnHome);
        ArgumentNullException.ThrowIfNull(onOpenOfflineBackup);
        ArgumentNullException.ThrowIfNull(onOpenBootRepair);

        _workspace = workspace;
        _toolsBackend = toolsBackend;
        _onReturnHome = onReturnHome;
        _onOpenOfflineBackup = onOpenOfflineBackup;
        _onOpenBootRepair = onOpenBootRepair;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryMoreTools,
            StepText = "系统离线备份、开机启动修复、加密盘解锁、驱动加载与脱敏诊断"
        };

        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回救援首页(&H)";
        Shell.CancelButton.Click += (_, _) => _onReturnHome();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _deviceSummaryLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6)
        };

        _journalStatusLabel = new Label
        {
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        _actionResultLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 8)
        };

        OfflineBackupButton = new ModernButton(_workspace.StartupReport.CanExecuteRecoveryWrites ? ModernButtonKind.Primary : ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(260, 38),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(0, 0, 8, 6),
            Text = "极速备份这台电脑上的现有系统(&O)...",
            TabIndex = 0,
            Enabled = _workspace.StartupReport.CanExecuteRecoveryWrites
        };
        OfflineBackupButton.Click += (_, _) => _onOpenOfflineBackup();

        BootRepairButton = CreateToolButton("修复无法启动的 Windows(&F)...", tabIndex: 1);
        BootRepairButton.Enabled = _workspace.StartupReport.CanExecuteRecoveryWrites;
        BootRepairButton.Click += (_, _) => _onOpenBootRepair();

        BrowseVolumesButton = CreateToolButton("浏览硬盘与中文文件夹(&B)...", tabIndex: 2);
        BrowseVolumesButton.Click += (_, _) => OpenBrowseVolumesDialog();

        UnlockBitLockerButton = CreateToolButton("解锁加密分区(&U)...", tabIndex: 3);
        UnlockBitLockerButton.Click += (_, _) => OpenUnlockDialog();

        LoadDriverButton = CreateToolButton("加载硬盘控制器驱动(&D)...", tabIndex: 4);
        LoadDriverButton.Click += (_, _) => OpenLoadDriverDialog();

        RescanDevicesButton = CreateToolButton("重新扫描硬盘与分区(&R)", tabIndex: 5);
        RescanDevicesButton.Click += (_, _) =>
        {
            _ = _workspace.GetLatestDevices(forceRescan: true);
            RefreshSummary("已完成硬盘与分区重新扫描。");
        };

        PreviewDiagnosticsButton = CreateToolButton("查看与导出脱敏诊断信息(&E)...", tabIndex: 6);
        PreviewDiagnosticsButton.Click += (_, _) => ToggleDiagnosticsPreview();

        var primaryRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        primaryRow.Controls.Add(OfflineBackupButton);
        primaryRow.Controls.Add(BootRepairButton);

        var utilityRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        utilityRow.Controls.Add(BrowseVolumesButton);
        utilityRow.Controls.Add(UnlockBitLockerButton);
        utilityRow.Controls.Add(LoadDriverButton);
        utilityRow.Controls.Add(RescanDevicesButton);
        utilityRow.Controls.Add(PreviewDiagnosticsButton);

        _diagnosticsPreviewPanel = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(14, 12, 14, 12),
            Visible = false
        };

        var diagLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        diagLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        diagLayout.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "脱敏诊断包内容预览（已自动去除密钥、密码、用户名、路径、主机名、卷标与硬件序列号，确认无误后可另存导出）：",
            Margin = new Padding(0, 0, 0, 6)
        });

        _diagnosticsPreviewBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            Height = 160,
            ScrollBars = ScrollBars.Vertical,
            AccessibleName = "技术诊断详细信息"
        };
        diagLayout.Controls.Add(_diagnosticsPreviewBox);

        Button exportBtn = CreateToolButton("将上方脱敏诊断信息导出到文件夹(&S)...", tabIndex: 7);
        exportBtn.Margin = new Padding(0, 6, 0, 0);
        exportBtn.Click += async (_, _) => await ExportDiagnosticsAsync();
        diagLayout.Controls.Add(exportBtn);

        _diagnosticsPreviewPanel.Controls.Add(diagLayout);

        body.Controls.Add(_deviceSummaryLabel);
        body.Controls.Add(_journalStatusLabel);
        body.Controls.Add(_actionResultLabel);
        body.Controls.Add(primaryRow);
        body.Controls.Add(utilityRow);
        body.Controls.Add(_diagnosticsPreviewPanel);

        Shell.BodyPanel.Controls.Add(body);
        Controls.Add(Shell);

        RefreshSummary(null);
    }

    public WizardShellControl Shell { get; }

    public Button OfflineBackupButton { get; }

    public Button BootRepairButton { get; }

    public Button BrowseVolumesButton { get; }

    public Button UnlockBitLockerButton { get; }

    public Button LoadDriverButton { get; }

    public Button RescanDevicesButton { get; }

    public Button PreviewDiagnosticsButton { get; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke(() => RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm()));
    }

    private void OpenBrowseVolumesDialog()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "浏览硬盘分区与中文目录（按需自动分配临时访问路径）",
            selectInfFileMode: false);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            RefreshSummary($"[✓] 已选定并确认可正常读取文件夹：{dlg.SelectedPath}");
        }
        else
        {
            RefreshSummary(null);
        }
    }

    private void OpenUnlockDialog()
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        if (locked.Count == 0)
        {
            RefreshSummary("当前所有已识别分区均未处于加密锁定状态。");
            return;
        }

        using var dlg = new VolumeUnlockDialog(_workspace, locked);
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
        {
            RefreshSummary("[✓] 加密分区已成功解锁并重新扫描。");
        }
    }

    private void OpenLoadDriverDialog()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "选择要加载的硬盘控制器驱动文件（.inf）",
            selectInfFileMode: true);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            DriverLoadOutcome outcome = _workspace.LoadDriverAndRescan(dlg.SelectedPath);
            RefreshSummary(RePlanningHelper.SanitizePlainUiText(outcome.UserMessage));
        }
    }

    private void ToggleDiagnosticsPreview()
    {
        _diagnosticsPreviewPanel.Visible = !_diagnosticsPreviewPanel.Visible;
        if (_diagnosticsPreviewPanel.Visible)
        {
            _diagnosticsPreviewBox.Text = _toolsBackend.BuildRedactedDiagnosticsPreviewJson()
                .Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "选择用于保存脱敏诊断信息文件的文件夹",
            selectInfFileMode: false);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            try
            {
                string savedPath = await _toolsBackend.ExportRedactedDiagnosticsAsync(dlg.SelectedPath);
                RefreshSummary($"[✓] 已导出脱敏诊断文件：{savedPath}");
            }
            catch (Exception ex)
            {
                RefreshSummary($"[!] 无法导出到此位置：{RePlanningHelper.SanitizePlainUiText(ex.Message)}");
            }
        }
    }

    private void RefreshSummary(string? message)
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);

        _deviceSummaryLabel.Text =
            $"当前已识别：{snap.Disks.Count} 块硬盘、{snap.Volumes.Count} 个分区（其中 {locked.Count} 个已加密锁定）";

        _journalStatusLabel.Text = string.IsNullOrWhiteSpace(_workspace.Journal.Location)
            ? $"[!] {UiTerminologyCatalog.JournalDegradedBanner}"
            : $"当前操作记录保存位置（位于写盘范围外）：{_workspace.Journal.Location}";

        if (!string.IsNullOrWhiteSpace(message))
        {
            _actionResultLabel.Text = message;
            _actionResultLabel.Visible = true;
        }
        else
        {
            _actionResultLabel.Visible = false;
        }
    }

    private static Button CreateToolButton(string text, int tabIndex) =>
        new ModernButton(tabIndex is 0 or 1 ? ModernButtonKind.Primary : ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(180, 36),
            Padding = new Padding(12, 5, 12, 5),
            Margin = new Padding(0, 0, 8, 6),
            Text = text,
            TabIndex = tabIndex,
        };
}
