using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// T0 WinPE “更多工具”与诊断面板（包含按需挂载中文目录浏览、BitLocker 解锁、加载硬盘控制器驱动重扫及操作记录/诊断查看）。
/// </summary>
public sealed class MoreToolsView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly Action _onReturnHome;
    private readonly Label _deviceSummaryLabel;
    private readonly Label _journalStatusLabel;
    private readonly Label _actionResultLabel;
    private readonly TextBox _technicalDiagnosticsBox;
    private readonly Button _toggleTechButton;

    public MoreToolsView(IReShellWorkspace workspace, Action onReturnHome)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(onReturnHome);

        _workspace = workspace;
        _onReturnHome = onReturnHome;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryMoreTools,
            StepText = "浏览硬盘目录、解锁加密分区、加载硬盘控制器驱动与查看诊断记录"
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
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 6)
        };

        _journalStatusLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 10)
        };

        _actionResultLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 10)
        };

        BrowseVolumesButton = CreateToolButton("浏览硬盘与中文文件夹(&B)...", tabIndex: 0);
        BrowseVolumesButton.Click += (_, _) => OpenBrowseVolumesDialog();

        UnlockBitLockerButton = CreateToolButton("解锁 BitLocker 加密分区(&U)...", tabIndex: 1);
        UnlockBitLockerButton.Click += (_, _) => OpenUnlockDialog();

        LoadDriverButton = CreateToolButton("加载硬盘控制器驱动(&D)...", tabIndex: 2);
        LoadDriverButton.Click += (_, _) => OpenLoadDriverDialog();

        RescanDevicesButton = CreateToolButton("重新扫描硬盘与分区(&R)", tabIndex: 3);
        RescanDevicesButton.Click += (_, _) =>
        {
            _ = _workspace.GetLatestDevices(forceRescan: true);
            RefreshDiagnosticsDisplay("已完成硬盘与分区重新扫描。");
        };

        var toolsBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };
        toolsBar.Controls.Add(BrowseVolumesButton);
        toolsBar.Controls.Add(UnlockBitLockerButton);
        toolsBar.Controls.Add(LoadDriverButton);
        toolsBar.Controls.Add(RescanDevicesButton);

        // T43 离线备份与 T44 引导修复将在后续任务挂载到对应处理器
        var upcomingCard = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10)
        };
        upcomingCard.Controls.Add(new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            Text = "离线备份与独立启动修复入口将在恢复执行模块就绪后在此菜单开放；当前可随时使用上方工具测试分区按需挂载、中文目录读取、加密盘解锁与硬盘驱动加载。"
        });

        _toggleTechButton = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(160, 32),
            Padding = new Padding(8, 3, 8, 3),
            Text = "显示详细诊断信息(&I)",
            Margin = new Padding(0, 4, 0, 6)
        };

        _technicalDiagnosticsBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            Height = 150,
            Visible = false,
            ScrollBars = ScrollBars.Vertical,
            AccessibleName = "技术诊断详细信息"
        };

        _toggleTechButton.Click += (_, _) =>
        {
            _technicalDiagnosticsBox.Visible = !_technicalDiagnosticsBox.Visible;
            _toggleTechButton.Text = _technicalDiagnosticsBox.Visible
                ? "收起详细诊断信息(&I)"
                : "显示详细诊断信息(&I)";
        };

        body.Controls.Add(_deviceSummaryLabel);
        body.Controls.Add(_journalStatusLabel);
        body.Controls.Add(_actionResultLabel);
        body.Controls.Add(toolsBar);
        body.Controls.Add(upcomingCard);
        body.Controls.Add(_toggleTechButton);
        body.Controls.Add(_technicalDiagnosticsBox);

        Shell.BodyPanel.Controls.Add(body);
        Controls.Add(Shell);

        RefreshDiagnosticsDisplay(null);
    }

    public WizardShellControl Shell { get; }

    public Button BrowseVolumesButton { get; }

    public Button UnlockBitLockerButton { get; }

    public Button LoadDriverButton { get; }

    public Button RescanDevicesButton { get; }

    private void OpenBrowseVolumesDialog()
    {
        using var dlg = new PeDirectoryAndDriverBrowserDialog(
            _workspace,
            "浏览硬盘分区与中文目录（按需自动分配临时访问路径）",
            selectInfFileMode: false);

        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            RefreshDiagnosticsDisplay($"已选定并确认可正常访问目录：{dlg.SelectedPath}");
        }
        else
        {
            RefreshDiagnosticsDisplay(null);
        }
    }

    private void OpenUnlockDialog()
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        if (locked.Count == 0)
        {
            RefreshDiagnosticsDisplay("当前所有已识别分区均未处于加密锁定状态。");
            return;
        }

        using var dlg = new VolumeUnlockDialog(_workspace, locked);
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
        {
            RefreshDiagnosticsDisplay("[✓] 加密分区已成功解锁并重新扫描。");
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
            RefreshDiagnosticsDisplay(outcome.UserMessage, extraTechnicalNote: outcome.RedactedTechnicalOutput);
        }
    }

    private void RefreshDiagnosticsDisplay(string? actionMessage, string? extraTechnicalNote = null)
    {
        IReadOnlyList<VolumeInfo> lockedVols = _workspace.GetLockedBitLockerVolumes();
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        int lockedCount = lockedVols.Count;

        _deviceSummaryLabel.Text =
            $"当前已识别：{snap.Disks.Count} 块物理硬盘、{snap.Volumes.Count} 个分区卷（其中 {lockedCount} 个处于加密锁定状态） · 硬件扫描代次 #{_workspace.HardwareEpoch}";

        _journalStatusLabel.Text = string.IsNullOrWhiteSpace(_workspace.Journal.Location)
            ? $"[!] {UiTerminologyCatalog.JournalDegradedBanner}"
            : $"当前操作记录保存位置（位于写盘范围外）：{_workspace.Journal.Location}";

        if (!string.IsNullOrWhiteSpace(actionMessage))
        {
            _actionResultLabel.Text = actionMessage;
            _actionResultLabel.Visible = true;
        }
        else
        {
            _actionResultLabel.Visible = false;
        }

        var techLines = new List<string>
        {
            _workspace.StartupReport.TechnicalEnvironmentSummary,
            $"HardwareEpoch={_workspace.HardwareEpoch}",
            $"JournalLocation={_workspace.Journal.Location ?? "in-memory-degraded"}",
            $"Disks={snap.Disks.Count}, Volumes={snap.Volumes.Count}"
        };

        foreach (DiskInfo d in snap.Disks)
        {
            string sizeGiB = string.Create(CultureInfo.InvariantCulture, $"{d.SizeBytes / (1024.0 * 1024.0 * 1024.0):F1}GiB");
            techLines.Add($"  Disk#{d.DiskNumber}: Bus={d.BusType}, Style={d.PartitionStyle}, Size={sizeGiB}, Sector={d.LogicalSectorSize}/{d.PhysicalSectorSize}");
        }

        if (!string.IsNullOrWhiteSpace(extraTechnicalNote))
        {
            techLines.Add("--- Driver Loader Output ---");
            techLines.Add(extraTechnicalNote);
        }

        _technicalDiagnosticsBox.Text = string.Join(Environment.NewLine, techLines);
    }

    private static Button CreateToolButton(string text, int tabIndex) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(176, 36),
        Padding = new Padding(10, 5, 10, 5),
        Margin = new Padding(0, 0, 8, 8),
        Text = text,
        TabIndex = tabIndex,
        UseMnemonic = true,
        UseVisualStyleBackColor = true
    };
}
