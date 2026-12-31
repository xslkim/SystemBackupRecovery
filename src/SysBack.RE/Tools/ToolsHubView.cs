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
/// T0 极简图标网格“更多工具”中心面板（对照设计稿 19-re-tools-hub.jpg 重构；PLAN.md §1.5、§9.3；TASKS.md T44）。
/// 7 枚大图标磁贴统一收纳演练检测（不改硬盘）、启动修复、完整文件管理、加密解锁、驱动加载、重扫与脱敏诊断；详细说明均在悬停浮层展示。
/// </summary>
public sealed class ToolsHubView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Action _onReturnHome;
    private readonly Action _onOpenDryRun;
    private readonly Action _onOpenBootRepair;
    private readonly StatusPillControl _deviceSummaryPill;
    private readonly StatusPillControl _journalStatusPill;
    private readonly StatusPillControl _actionResultPill;
    private readonly Panel _diagnosticsPreviewPanel;
    private readonly TextBox _diagnosticsPreviewBox;

    public ToolsHubView(
        IReShellWorkspace workspace,
        IReToolsBackend toolsBackend,
        Action onReturnHome,
        Action onOpenDryRun,
        Action onOpenBootRepair)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(toolsBackend);
        ArgumentNullException.ThrowIfNull(onReturnHome);
        ArgumentNullException.ThrowIfNull(onOpenDryRun);
        ArgumentNullException.ThrowIfNull(onOpenBootRepair);

        _workspace = workspace;
        _toolsBackend = toolsBackend;
        _onReturnHome = onReturnHome;
        _onOpenDryRun = onOpenDryRun;
        _onOpenBootRepair = onOpenBootRepair;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryMoreTools,
            StepText = "悬停任意图标查看说明"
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

        // Compact status pills strip
        var statusStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };

        _deviceSummaryPill = new StatusPillControl("扫描中…", StatusPillTone.Brand)
        {
            Margin = new Padding(0, 0, 8, 4)
        };
        _journalStatusPill = new StatusPillControl("操作记录", StatusPillTone.Safe)
        {
            Margin = new Padding(0, 0, 8, 4)
        };
        _actionResultPill = new StatusPillControl(string.Empty, StatusPillTone.Safe)
        {
            Visible = false,
            Margin = new Padding(0, 0, 0, 4)
        };

        statusStrip.Controls.Add(_deviceSummaryPill);
        statusStrip.Controls.Add(_journalStatusPill);
        statusStrip.Controls.Add(_actionResultPill);
        body.Controls.Add(statusStrip);

        // 4-column Icon Tile Grid (7 Tools, Design 19-re-tools-hub.jpg)
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 2,
            Margin = new Padding(0, 2, 0, 10)
        };
        for (int c = 0; c < 4; c++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25f));
        }

        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        bool canWrite = _workspace.StartupReport.CanExecuteRecoveryWrites;

        var dryRunTile = new IconActionTileButton(
            FeatureIconKind.SafeInspect,
            "演练检测(&C)",
            "先检查，不改动硬盘：测试硬盘驱动、解锁加密盘、完整校验备份并预览写入范围，全程绝不改写任何硬盘。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(0, 0, 8, 8),
            IsRecommended = !canWrite,
            BadgeText = "不改硬盘",
            BadgeTone = StatusPillTone.Safe,
            Enabled = true,
            TabIndex = 0
        };
        dryRunTile.Click += (_, _) => _onOpenDryRun();

        var bootTile = new IconActionTileButton(
            FeatureIconKind.BootRepair,
            "启动修复(&F)",
            "不重装系统，先备份原启动分区文件，再修正 C 盘盘符并重建电脑启动配置。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(4, 0, 8, 8),
            Enabled = canWrite,
            TabIndex = 1
        };
        bootTile.Click += (_, _) => _onOpenBootRepair();

        var browseTile = new IconActionTileButton(
            FeatureIconKind.FolderBrowse,
            "文件浏览(&B)",
            "完整浏览硬盘文件夹与文件（支持搜索、显示隐藏项、新建文件夹、重命名与安全删除）。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(4, 0, 8, 8),
            TabIndex = 2
        };
        browseTile.Click += (_, _) => OpenBrowseVolumesDialog();

        var unlockTile = new IconActionTileButton(
            FeatureIconKind.UnlockKey,
            "解锁加密(&U)",
            "使用 48 位 BitLocker 恢复密钥或移动硬盘密码解锁加密分区（密钥仅留内存绝不落盘）。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(4, 0, 0, 8),
            TabIndex = 3
        };
        unlockTile.Click += (_, _) => OpenUnlockDialog();

        var driverTile = new IconActionTileButton(
            FeatureIconKind.DriverChip,
            "加载驱动(&D)",
            "从 U 盘或本地目录选择硬件厂商 .inf 驱动文件现场加载，加载后自动重扫硬盘。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(0, 4, 8, 4),
            TabIndex = 4
        };
        driverTile.Click += (_, _) => OpenLoadDriverDialog();

        var rescanTile = new IconActionTileButton(
            FeatureIconKind.RescanRefresh,
            "重扫硬盘(&R)",
            "重新枚举当前所有物理硬盘、分区与加密状态。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(4, 4, 8, 4),
            TabIndex = 5
        };
        rescanTile.Click += (_, _) =>
        {
            _ = _workspace.GetLatestDevices(forceRescan: true);
            RefreshSummary("已完成硬盘与分区重新扫描");
        };

        var diagTile = new IconActionTileButton(
            FeatureIconKind.DiagnosticsDoc,
            "脱敏诊断(&E)",
            "预览已自动去除密钥、路径、用户名、主机名与序列号的诊断信息，确认无误后再导出。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(140, 128),
            Margin = new Padding(4, 4, 8, 4),
            TabIndex = 6
        };
        diagTile.Click += (_, _) => ToggleDiagnosticsPreview();

        DryRunButton = dryRunTile;
        BootRepairButton = bootTile;
        BrowseVolumesButton = browseTile;
        UnlockBitLockerButton = unlockTile;
        LoadDriverButton = driverTile;
        RescanDevicesButton = rescanTile;
        PreviewDiagnosticsButton = diagTile;

        grid.Controls.Add(dryRunTile, 0, 0);
        grid.Controls.Add(bootTile, 1, 0);
        grid.Controls.Add(browseTile, 2, 0);
        grid.Controls.Add(unlockTile, 3, 0);
        grid.Controls.Add(driverTile, 0, 1);
        grid.Controls.Add(rescanTile, 1, 1);
        grid.Controls.Add(diagTile, 2, 1);
        body.Controls.Add(grid);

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

        _diagnosticsPreviewBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            Height = 140,
            ScrollBars = ScrollBars.Vertical,
            AccessibleName = "技术诊断详细信息"
        };
        diagLayout.Controls.Add(_diagnosticsPreviewBox);

        var exportBtn = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(140, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 8, 0, 0),
            Text = "导出脱敏诊断(&S)",
            TabIndex = 7
        };
        HoverHelp.Bind(exportBtn, "选择文件夹保存已脱敏的诊断信息（不含密钥、密码、路径或硬件序列号）。", includeChildren: false);
        exportBtn.Click += async (_, _) => await ExportDiagnosticsAsync();
        diagLayout.Controls.Add(exportBtn);

        _diagnosticsPreviewPanel.Controls.Add(diagLayout);
        body.Controls.Add(_diagnosticsPreviewPanel);

        Shell.BodyPanel.Controls.Add(body);
        Controls.Add(Shell);

        RefreshSummary(null);
    }

    public WizardShellControl Shell { get; }

    public Button DryRunButton { get; }

    public Button BootRepairButton { get; }

    public Button BrowseVolumesButton { get; }

    public Button UnlockBitLockerButton { get; }

    public Button LoadDriverButton { get; }

    public Button RescanDevicesButton { get; }

    public Button PreviewDiagnosticsButton { get; }

    public void NotifyHardwareEnvironmentChanged()
    {
        RefreshSummary(null);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke(() => RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm()));
    }

    private void OpenBrowseVolumesDialog()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "文件与文件夹浏览器",
            selectInfFileMode: false,
            allowFileManagement: true,
            standaloneBrowseOnlyMode: true);

        _ = dlg.ShowDialog(FindForm());
        RefreshSummary(null);
    }

    private void OpenUnlockDialog()
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        if (locked.Count == 0)
        {
            RefreshSummary("当前无加密锁定分区");
            return;
        }

        using var dlg = new VolumeUnlockDialog(_workspace, locked);
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
        {
            RefreshSummary("加密分区已解锁并重扫");
        }
    }

    private void OpenLoadDriverDialog()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "选择硬盘控制器驱动文件（.inf）",
            selectInfFileMode: true,
            allowFileManagement: false);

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
            "选择脱敏诊断保存文件夹",
            selectInfFileMode: false,
            allowFileManagement: true);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            try
            {
                string savedPath = await _toolsBackend.ExportRedactedDiagnosticsAsync(dlg.SelectedPath);
                RefreshSummary($"已导出诊断：{savedPath}");
            }
            catch (Exception ex)
            {
                RefreshSummary($"导出失败：{RePlanningHelper.SanitizePlainUiText(ex.Message)}", isWarning: true);
            }
        }
    }

    private void RefreshSummary(string? message, bool isWarning = false)
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);

        _deviceSummaryPill.UpdatePill(
            $"{snap.Disks.Count} 硬盘 · {snap.Volumes.Count} 分区 · {locked.Count} 已加密",
            StatusPillTone.Brand,
            $"当前已识别 {snap.Disks.Count} 块物理硬盘、{snap.Volumes.Count} 个卷，其中 {locked.Count} 个处于 BitLocker 加密锁定状态。");

        if (string.IsNullOrWhiteSpace(_workspace.Journal.Location))
        {
            _journalStatusPill.UpdatePill("内存日志", StatusPillTone.Warning, UiTerminologyCatalog.JournalDegradedBanner);
        }
        else
        {
            _journalStatusPill.UpdatePill("✓ 范围外日志", StatusPillTone.Safe, $"操作记录保存位置（位于写盘范围外）：{_workspace.Journal.Location}");
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            _actionResultPill.UpdatePill(isWarning ? $"[!] {message}" : $"[✓] {message}", isWarning ? StatusPillTone.Warning : StatusPillTone.Safe, message);
            _actionResultPill.Visible = true;
        }
        else
        {
            _actionResultPill.Visible = false;
        }
    }
}
