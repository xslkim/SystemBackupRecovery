using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.App.Services;
using SysBack.App.Views;
using SysBack.Core.Text;
using SysBack.UI.Controls;

namespace SysBack.App;

public enum AppScreenKind
{
    Home,
    BackupWizard,
    MediaMaker,
    ManageBackups
}

/// <summary>
/// <c>SysBack.App</c> Windows 端主窗体（PLAN.md §1.4、§1.5、§2.1；TASKS.md T24）。
/// 普通权限启动时不弹出 UAC，可直接浏览和完整检查备份；
/// 进入在线备份或制作救援 U 盘时，按需以 <c>--task</c> 重启提升实例，并在提升实例内重新枚举、选择与确认。
/// </summary>
public sealed class MainForm : Form
{
    private readonly IAppWorkspaceBackend _backend;
    private readonly IElevationService _elevation;
    private readonly AppLaunchTask _initialLaunchTask;
    private readonly Func<AppLaunchTask, bool>? _confirmElevationPrompt;
    private readonly Panel _contentHost;
    private HomeView? _homeView;
    private bool _initialRouteApplied;

    public MainForm(
        IAppWorkspaceBackend backend,
        IElevationService elevation,
        AppLaunchTask initialLaunchTask = AppLaunchTask.Home,
        Func<AppLaunchTask, bool>? confirmElevationPrompt = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(elevation);

        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }

        _backend = backend;
        _elevation = elevation;
        _initialLaunchTask = initialLaunchTask;
        _confirmElevationPrompt = confirmElevationPrompt;

        Text = _elevation.IsRunningAsAdministrator
            ? "SysBack 系统备份与恢复（管理员）"
            : "SysBack 系统备份与恢复";

        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(920, 680);
        Size = new Size(980, 720);
        StartPosition = FormStartPosition.CenterScreen;

        _contentHost = new Panel
        {
            Dock = DockStyle.Fill
        };
        Controls.Add(_contentHost);

        NavigateToHome();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public AppScreenKind CurrentScreen { get; private set; } = AppScreenKind.Home;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BackupWizardView? ActiveBackupWizard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BackupManagerView? ActiveBackupManager { get; private set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_initialRouteApplied)
        {
            return;
        }

        _initialRouteApplied = true;
        ApplyLaunchRoute(_initialLaunchTask);
    }

    public void NavigateToHome(string? inlineNotice = null)
    {
        AcceptButton = null;
        ActiveBackupWizard = null;
        ActiveBackupManager = null;
        CurrentScreen = AppScreenKind.Home;

        var home = new HomeView();
        home.BackupEntryButton.Click += (_, _) => RequestOpenBackupWizard();
        home.MediaEntryButton.Click += (_, _) => RequestOpenMediaMaker();
        home.ManageEntryButton.Click += (_, _) => NavigateToManageBackups();
        home.ExitButton.Click += (_, _) => Close();
        home.ShowInlineNotice(inlineNotice);

        _homeView = home;
        SwapContent(home);
        _ = RefreshHomeReadinessAsync(home);
    }

    public void NavigateToManageBackups()
    {
        AcceptButton = null;
        ActiveBackupWizard = null;
        CurrentScreen = AppScreenKind.ManageBackups;

        var manager = new BackupManagerView(
            _backend,
            _elevation,
            onReturnHome: () => NavigateToHome(),
            onRequestElevation: task => TryElevateAndExitIfStarted(task));

        ActiveBackupManager = manager;
        SwapContent(manager);
    }

    public void RequestOpenBackupWizard()
    {
        if (!_elevation.IsRunningAsAdministrator)
        {
            TryElevateAndExitIfStarted(AppLaunchTask.Backup);
            return;
        }

        AcceptButton = null;
        ActiveBackupManager = null;
        CurrentScreen = AppScreenKind.BackupWizard;

        var wizard = new BackupWizardView(
            _backend,
            onReturnHome: () => NavigateToHome(),
            onNavigateMediaMaker: RequestOpenMediaMaker);

        ActiveBackupWizard = wizard;
        SwapContent(wizard);
    }

    public void RequestOpenMediaMaker()
    {
        if (!_elevation.IsRunningAsAdministrator)
        {
            TryElevateAndExitIfStarted(AppLaunchTask.Media);
            return;
        }

        AcceptButton = null;
        ActiveBackupWizard = null;
        ActiveBackupManager = null;
        CurrentScreen = AppScreenKind.MediaMaker;

        // T33 在 src/SysBack.App/Media/ 实现完整救援 U 盘向导并挂载到此入口
        var shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia,
            StepText = "准备救援 U 盘制作工具"
        };
        shell.BackButton.Visible = false;
        shell.NextButton.Visible = false;
        shell.CancelButton.Text = "返回首页(&H)";
        shell.CancelButton.Click += (_, _) => NavigateToHome();

        shell.BodyPanel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "救援 U 盘制作向导将在介质模块就绪后在此页面打开。您可以先返回首页完成系统备份或查看现有备份。"
        });

        SwapContent(shell);
        shell.ApplyConfirmationPageSafety(this);
    }

    private void ApplyLaunchRoute(AppLaunchTask task)
    {
        switch (task)
        {
            case AppLaunchTask.Home:
                break;
            case AppLaunchTask.Manage:
                NavigateToManageBackups();
                break;
            case AppLaunchTask.Backup:
                if (_elevation.IsRunningAsAdministrator)
                {
                    RequestOpenBackupWizard();
                }
                else
                {
                    // 若外部以普通权限直接传入 --task backup，绝不无权限进入向导，而是请求管理员提升或停留在首页
                    TryElevateAndExitIfStarted(AppLaunchTask.Backup);
                }

                break;
            case AppLaunchTask.Media:
                if (_elevation.IsRunningAsAdministrator)
                {
                    RequestOpenMediaMaker();
                }
                else
                {
                    TryElevateAndExitIfStarted(AppLaunchTask.Media);
                }

                break;
        }
    }

    private void TryElevateAndExitIfStarted(AppLaunchTask task)
    {
        string actionTitle = task switch
        {
            AppLaunchTask.Backup => UiTerminologyCatalog.AppHomeEntryBackup,
            AppLaunchTask.Media => UiTerminologyCatalog.AppHomeEntryMedia,
            AppLaunchTask.Manage => "删除系统备份",
            _ => "执行系统级磁盘操作"
        };

        bool proceed = _confirmElevationPrompt is not null
            ? _confirmElevationPrompt(task)
            : ShowElevationExplanationDialog(actionTitle);

        if (!proceed)
        {
            return;
        }

        ElevationLaunchOutcome outcome = _elevation.TryRelaunchElevated(task);
        switch (outcome)
        {
            case ElevationLaunchOutcome.Started:
                Close();
                break;
            case ElevationLaunchOutcome.CanceledByUser:
                _homeView?.ShowInlineNotice($"您已取消管理员权限授权，“{actionTitle}”未启动。您仍可在当前窗口浏览和检查已有备份。");
                break;
            case ElevationLaunchOutcome.Failed:
                _homeView?.ShowInlineNotice($"未能启动管理员权限窗口，请右键程序图标选择“以管理员身份运行”后再执行“{actionTitle}”。");
                break;
        }
    }

    private bool ShowElevationExplanationDialog(string actionTitle)
    {
        DialogResult result = MessageBox.Show(
            this,
            $"接下来执行“{actionTitle}”需要获取 Windows 管理员权限。\n\n点击“确定”后将弹出系统授权提示，并在新的管理员窗口第 1 步重新扫描电脑硬盘，由您确认后再开始操作。",
            "需要 Windows 管理员权限",
            MessageBoxButtons.OKCancel,
            MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button2);

        return result == DialogResult.OK;
    }

    private async Task RefreshHomeReadinessAsync(HomeView targetHome)
    {
        try
        {
            IReadOnlyList<DiscoveredBackupItem> backups = await Task.Run(() => _backend.DiscoverBackups(null));
            if (!IsDisposed && _homeView == targetHome)
            {
                targetHome.UpdateReadinessState(backups.Count);
                targetHome.FocusRecommendedEntry();
            }
        }
        catch
        {
            // 首页快速扫描异常不阻断主界面使用
        }
    }

    private void SwapContent(Control nextView)
    {
        _contentHost.SuspendLayout();
        Control[] previous = _contentHost.Controls.Cast<Control>().ToArray();
        _contentHost.Controls.Clear();
        nextView.Dock = DockStyle.Fill;
        _contentHost.Controls.Add(nextView);
        _contentHost.ResumeLayout();

        foreach (Control old in previous)
        {
            old.Dispose();
        }
    }
}
