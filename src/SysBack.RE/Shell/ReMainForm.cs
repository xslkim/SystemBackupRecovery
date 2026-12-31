using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;

namespace SysBack.RE.Shell;

public enum ReScreenKind
{
    Home,
    BackupPlaceholder,
    RestorePlaceholder,
    DryRunPlaceholder,
    MoreTools
}

/// <summary>
/// <c>SysBack.RE</c> 救援环境主窗体（PLAN.md §1.5、§4.2、§5.1；docs/decisions/S2.md §2.1；TASKS.md T31）。
/// 支持 1024×768 基础显示分辨率、纯键盘操作、高分屏无显卡驱动时的字号放大档位，以及写盘环境安全门禁。
/// </summary>
public sealed class ReMainForm : Form
{
    private readonly IReShellWorkspace _workspace;
    private readonly Panel _contentHost;
    private readonly Font _normalFont;
    private readonly Font _enlargedFont;
    private bool _isLargeFontEnabled;

    public ReMainForm(IReShellWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;

        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }

        Text = "SysBack 系统救援中心";
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(920, 680);
        Size = new Size(980, 720);
        StartPosition = FormStartPosition.CenterScreen;
        AcceptButton = null;

        _normalFont = Font;
        _enlargedFont = new Font(Font.FontFamily, Font.Size * 1.2f, Font.Style);

        // S2 §2.1 第 5 项：当 UEFI GOP 无显卡驱动在高分辨率屏幕上报告 96 DPI 时，自动启用清晰大字号档位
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
        NavigateToHome();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ReScreenKind CurrentScreen { get; private set; } = ReScreenKind.Home;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ReHomeView HomeView { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public MoreToolsView? ActiveMoreToolsView { get; private set; }

    public void NavigateToHome()
    {
        AcceptButton = null;
        ActiveMoreToolsView = null;
        CurrentScreen = ReScreenKind.Home;

        HomeView = BuildHomeView();
        SwapContent(HomeView);
    }

    public void NavigateToMoreTools()
    {
        AcceptButton = null;
        CurrentScreen = ReScreenKind.MoreTools;

        var tools = new MoreToolsView(_workspace, onReturnHome: NavigateToHome);
        ActiveMoreToolsView = tools;
        SwapContent(tools);
        tools.Shell.ApplyConfirmationPageSafety(this);
    }

    public void OpenBackupEntry()
    {
        if (!_workspace.StartupReport.CanExecuteRecoveryWrites)
        {
            return;
        }

        CurrentScreen = ReScreenKind.BackupPlaceholder;
        ShowUpcomingModuleScreen(
            UiTerminologyCatalog.ReHomeEntryBackup,
            "纯净离线系统备份模块已集成至完整救援中心主界面入口。");
    }

    public void OpenRestoreEntry()
    {
        if (!_workspace.StartupReport.CanExecuteRecoveryWrites)
        {
            return;
        }

        CurrentScreen = ReScreenKind.RestorePlaceholder;
        ShowUpcomingModuleScreen(
            UiTerminologyCatalog.ReHomeEntryRestore,
            "恢复向导（选备份 → 选目标硬盘与模式 → 完整检查与范围预览 → 确认执行）将在 T44 恢复向导模块完成后接入此入口。");
    }

    public void OpenDryRunEntry()
    {
        CurrentScreen = ReScreenKind.DryRunPlaceholder;
        ShowUpcomingModuleScreen(
            UiTerminologyCatalog.ReHomeEntryDryRun,
            "只读恢复演练向导将在 T44 完成后接入此入口；您现在可进入“更多工具”测试硬盘扫描、中文文件夹浏览、加密盘解锁和加载硬盘驱动。");
    }

    public void ToggleFontScale()
    {
        _isLargeFontEnabled = !_isLargeFontEnabled;
        Font = _isLargeFontEnabled ? _enlargedFont : _normalFont;
        if (CurrentScreen == ReScreenKind.Home)
        {
            NavigateToHome();
        }
        else if (CurrentScreen == ReScreenKind.MoreTools)
        {
            NavigateToMoreTools();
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

    private ReHomeView BuildHomeView()
    {
        var home = new ReHomeView(_workspace.StartupReport);
        home.FontScaleToggleButton.Text = _isLargeFontEnabled ? "恢复标准字号(&Z)" : "放大字号(&Z)";
        home.BackupEntryButton.Click += (_, _) => OpenBackupEntry();
        home.RestoreEntryButton.Click += (_, _) => OpenRestoreEntry();
        home.MoreToolsEntryButton.Click += (_, _) => NavigateToMoreTools();
        home.FontScaleToggleButton.Click += (_, _) => ToggleFontScale();
        home.RebootButton.Click += (_, _) => ConfirmAndPowerAction(reboot: true);
        home.ShutdownButton.Click += (_, _) => ConfirmAndPowerAction(reboot: false);
        return home;
    }

    private void ShowUpcomingModuleScreen(string title, string message)
    {
        var shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = title,
            StepText = "救援环境功能模块"
        };
        shell.BackButton.Visible = false;
        shell.NextButton.Visible = false;
        shell.CancelButton.Text = "返回救援首页(&H)";
        shell.CancelButton.Click += (_, _) => NavigateToHome();

        shell.BodyPanel.Controls.Add(new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            Text = message
        });

        SwapContent(shell);
        shell.ApplyConfirmationPageSafety(this);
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
