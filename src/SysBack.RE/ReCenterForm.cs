using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Text;
using SysBack.RE.DryRun;
using SysBack.RE.Recovery;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.RE.Tools;
using SysBack.UI.Controls;
using SysBack.Windows.Restore;

namespace SysBack.RE;

public enum ReCenterScreenKind
{
    InterruptedNotice,
    Home,
    RecoveryWizard,
    DryRunWizard,
    MoreTools,
    OfflineBackupWizard,
    BootRepairWizard
}

/// <summary>
/// <c>SysBack.RE</c> 完整救援环境主窗体（PLAN.md §1.4、§1.5、§5.1、§5.7；docs/ux/re-flows-and-wireframes.md；TASKS.md T44）。
/// 集成启动时上次未完成写盘提示页（<c>R_INT</c>）、救援三入口首页（<c>R0</c>：备份这台电脑 / 恢复这台电脑 / 更多工具）、
/// 离线备份、恢复向导（<c>R1–R6</c>）及“更多工具”（只读演练检测 <c>D1–D4</c>、独立启动修复、文件浏览、解锁、驱动加载与脱敏诊断导出）。
/// </summary>
public sealed class ReCenterForm : Form
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDevnodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;

    private readonly IReShellWorkspace _workspace;
    private readonly IRecoveryWriteBackend _recoveryBackend;
    private readonly IRecoveryReadOnlyBackend _dryRunBackend;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Panel _contentHost;
    private readonly Font _normalFont;
    private readonly Font _enlargedFont;
    private bool _isLargeFontEnabled;

    public ReCenterForm(
        IReShellWorkspace workspace,
        IRecoveryWriteBackend recoveryBackend,
        IRecoveryReadOnlyBackend dryRunBackend,
        IReToolsBackend toolsBackend)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(recoveryBackend);
        ArgumentNullException.ThrowIfNull(dryRunBackend);
        ArgumentNullException.ThrowIfNull(toolsBackend);

        _workspace = workspace;
        _recoveryBackend = recoveryBackend;
        _dryRunBackend = dryRunBackend;
        _toolsBackend = toolsBackend;

        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }

        string rawVer = typeof(ReCenterForm).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion?.Split('+')[0].Trim() ?? "1.0.0";
        Text = $"SysBack 系统救援中心 v{rawVer.TrimStart('v', 'V')}";
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimumSize = new Size(860, 560);
        ClientSize = new Size(940, 620);
        BackColor = UiTheme.CanvasBack;
        StartPosition = FormStartPosition.CenterScreen;
        AcceptButton = null;
        Shown += (_, _) => UiLayoutHelper.ClampFormToWorkingArea(this);

        _normalFont = Font;
        _enlargedFont = new Font(Font.FontFamily, Font.Size * 1.2f, Font.Style);

        Rectangle screenBounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1024, 768);
        if (screenBounds.Height >= 1440 && DeviceDpi <= 96)
        {
            _isLargeFontEnabled = true;
            Font = _enlargedFont;
        }

        _contentHost = new Panel
        {
            Dock = DockStyle.Fill
        };
        Controls.Add(_contentHost);

        HomeView = BuildHomeView();

        InterruptedRestoreRecord? interrupted = _recoveryBackend.InspectLastInterruptedRestore();
        if (interrupted is not null)
        {
            ShowInterruptedRestoreNotice(interrupted);
        }
        else
        {
            NavigateToHome();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ReCenterScreenKind CurrentScreen { get; private set; } = ReCenterScreenKind.Home;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ReHomeView HomeView { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecoveryWizardView? ActiveRecoveryWizard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public DryRunWizardView? ActiveDryRunWizard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ToolsHubView? ActiveToolsHub { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public OfflineBackupWizardView? ActiveOfflineBackupWizard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BootRepairWizardView? ActiveBootRepairWizard { get; private set; }

    public void NavigateToHome()
    {
        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.Home;

        HomeView = BuildHomeView();
        SwapContent(HomeView);
    }

    public void OpenRecoveryWizard()
    {
        if (!_workspace.StartupReport.CanExecuteRecoveryWrites)
        {
            return;
        }

        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.RecoveryWizard;

        var wizard = new RecoveryWizardView(
            _workspace,
            _recoveryBackend,
            onReturnHome: NavigateToHome,
            onNavigateBootRepair: OpenBootRepairWizard);
        ActiveRecoveryWizard = wizard;
        SwapContent(wizard);
    }

    public void OpenDryRunWizard()
    {
        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.DryRunWizard;

        var dryRun = new DryRunWizardView(_workspace, _dryRunBackend, onReturnHome: NavigateToMoreTools);
        ActiveDryRunWizard = dryRun;
        SwapContent(dryRun);
    }

    public void NavigateToMoreTools()
    {
        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.MoreTools;

        var hub = new ToolsHubView(
            _workspace,
            _toolsBackend,
            onReturnHome: NavigateToHome,
            onOpenDryRun: OpenDryRunWizard,
            onOpenBootRepair: OpenBootRepairWizard);
        ActiveToolsHub = hub;
        SwapContent(hub);
    }

    public void OpenOfflineBackupWizard()
    {
        if (!_workspace.StartupReport.CanExecuteRecoveryWrites)
        {
            return;
        }

        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.OfflineBackupWizard;

        var wiz = new OfflineBackupWizardView(_workspace, _toolsBackend, onReturn: NavigateToHome);
        ActiveOfflineBackupWizard = wiz;
        SwapContent(wiz);
    }

    public void OpenBootRepairWizard()
    {
        if (!_workspace.StartupReport.CanExecuteRecoveryWrites)
        {
            return;
        }

        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.BootRepairWizard;

        var wiz = new BootRepairWizardView(_workspace, _toolsBackend, onReturn: NavigateToMoreTools);
        ActiveBootRepairWizard = wiz;
        SwapContent(wiz);
    }

    public void ToggleFontScale()
    {
        _isLargeFontEnabled = !_isLargeFontEnabled;
        Font = _isLargeFontEnabled ? _enlargedFont : _normalFont;

        if (CurrentScreen == ReCenterScreenKind.Home)
        {
            NavigateToHome();
        }
        else if (CurrentScreen == ReCenterScreenKind.MoreTools)
        {
            NavigateToMoreTools();
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == WmDeviceChange)
        {
            int eventCode = m.WParam.ToInt32();
            if (eventCode is DbtDevnodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
            {
                // Ignore self-induced WM_DEVICECHANGE from temporary drive-letter mount/unmount when hardware & volume topology is unchanged
                DeviceSnapshot baseline = _workspace.GetLatestDevices(forceRescan: false);
                DeviceSnapshot liveProbed = _recoveryBackend.ProbeLiveDevicesWithoutMutatingSession();
                if (!string.Equals(
                        RePlanningHelper.ComputeStructuralTopologyDigest(baseline),
                        RePlanningHelper.ComputeStructuralTopologyDigest(liveProbed),
                        StringComparison.Ordinal))
                {
                    _ = _workspace.GetLatestDevices(forceRescan: true);
                    ActiveRecoveryWizard?.NotifyHardwareEnvironmentChanged();
                    ActiveBootRepairWizard?.NotifyHardwareEnvironmentChanged();
                    ActiveOfflineBackupWizard?.NotifyHardwareEnvironmentChanged();
                    ActiveDryRunWizard?.NotifyHardwareEnvironmentChanged();
                    ActiveToolsHub?.NotifyHardwareEnvironmentChanged();

                    if (CurrentScreen == ReCenterScreenKind.Home)
                    {
                        NavigateToHome();
                    }
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _enlargedFont.Dispose();
        }

        base.Dispose(disposing);
    }

    private void ShowInterruptedRestoreNotice(InterruptedRestoreRecord interrupted)
    {
        AcceptButton = null;
        ClearActiveSubViews();
        CurrentScreen = ReCenterScreenKind.InterruptedNotice;

        var shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = "检测到上次恢复操作中途中断",
            StepText = "程序不会自动重试 · 请先查看上次可能已改动的范围"
        };

        shell.BackButton.Visible = false;
        shell.NextButton.Visible = false;
        shell.CancelButton.Text = "返回救援首页(&H)";
        shell.CancelButton.Click += (_, _) => NavigateToHome();

        var col = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        col.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        string modeText = interrupted.TaskKind == Core.Planning.OperationKind.RestoreModeB
            ? UiTerminologyCatalog.ModeBDisplayName
            : UiTerminologyCatalog.ModeADisplayName;
        string scopesText = interrupted.ModifiedScopeDescriptions.Count > 0
            ? string.Join("\n", interrupted.ModifiedScopeDescriptions.Select(s => "  • " + RePlanningHelper.SanitizePlainUiText(s)))
            : "  • 尚未进入破坏性写盘阶段，原有硬盘未受破坏性改动。";

        col.Controls.Add(new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.WarnBannerBack,
            BorderColor = UiTheme.WarnBannerBorder,
            LeftAccentColor = UiTheme.AmberAccent,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10),
            Controls =
            {
                new Label
                {
                    AutoSize = true,
                    Font = new Font(Font, FontStyle.Bold),
                    ForeColor = UiTheme.WarnBannerFore,
                    BackColor = Color.Transparent,
                    Text = $"[!] 上次执行的“{modeText}”中途中断，程序不会自动重试。"
                }
            }
        });

        col.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "上次可能已改动的范围：\n" + scopesText + "\n\n" +
                   "如需继续恢复，请返回首页重新进入“恢复这台电脑”，重新核对硬盘与备份后再开始。",
            Margin = new Padding(0, 0, 0, 10)
        });

        shell.BodyPanel.Controls.Add(col);
        SwapContent(shell);
        RePlanningHelper.ApplySafeFocusToButton(shell.CancelButton, this);
    }

    private ReHomeView BuildHomeView()
    {
        var home = new ReHomeView(_workspace.StartupReport);
        home.FontScaleToggleButton.Text = _isLargeFontEnabled ? "恢复标准字号(&Z)" : "放大字号(&Z)";
        home.BackupEntryButton.Click += (_, _) => OpenOfflineBackupWizard();
        home.RestoreEntryButton.Click += (_, _) => OpenRecoveryWizard();
        home.MoreToolsEntryButton.Click += (_, _) => NavigateToMoreTools();
        home.FontScaleToggleButton.Click += (_, _) => ToggleFontScale();
        home.RebootButton.Click += (_, _) => ConfirmAndPowerAction(reboot: true);
        home.ShutdownButton.Click += (_, _) => ConfirmAndPowerAction(reboot: false);
        return home;
    }

    private void ConfirmAndPowerAction(bool reboot)
    {
        if (!_workspace.StartupReport.IsWinPe)
        {
            Close();
            return;
        }

        string actionName = reboot ? "重启电脑" : "关闭电脑";
        DialogResult confirm = MessageBox.Show(
            this,
            $"确定要现在{actionName}吗？\n\n退出前程序会自动移除本次临时挂载的分区访问路径。",
            $"确认{actionName}",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);

        if (confirm == DialogResult.Yes)
        {
            _workspace.RequestSystemPowerAction(reboot);
            Close();
        }
    }

    private void ClearActiveSubViews()
    {
        ActiveRecoveryWizard = null;
        ActiveDryRunWizard = null;
        ActiveToolsHub = null;
        ActiveOfflineBackupWizard = null;
        ActiveBootRepairWizard = null;
    }

    private void SwapContent(Control next)
    {
        _contentHost.SuspendLayout();
        Control[] oldControls = _contentHost.Controls.Cast<Control>().ToArray();
        _contentHost.Controls.Clear();
        next.Dock = DockStyle.Fill;
        _contentHost.Controls.Add(next);
        _contentHost.ResumeLayout();

        foreach (Control old in oldControls)
        {
            old.Dispose();
        }
    }
}
