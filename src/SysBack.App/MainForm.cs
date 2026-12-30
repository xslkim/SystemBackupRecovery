using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SysBack.App.Media;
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
    private const uint MsgFltAllow = 1;
    private static readonly uint QueryCancelAutoPlayMessageId = RegisterWindowMessageW("QueryCancelAutoPlay");

    private readonly IAppWorkspaceBackend _backend;
    private readonly IElevationService _elevation;
    private readonly IMediaMakerBackend _mediaBackend;
    private readonly AppLaunchTask _initialLaunchTask;
    private readonly Func<AppLaunchTask, bool>? _confirmElevationPrompt;
    private readonly Panel _contentHost;
    private HomeView? _homeView;
    private bool _initialRouteApplied;

    public MainForm(
        IAppWorkspaceBackend backend,
        IElevationService elevation,
        AppLaunchTask initialLaunchTask = AppLaunchTask.Home,
        Func<AppLaunchTask, bool>? confirmElevationPrompt = null,
        IMediaMakerBackend? mediaBackend = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(elevation);

        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        }

        _backend = backend;
        _elevation = elevation;
        _mediaBackend = mediaBackend ?? new WindowsMediaMakerBackend();
        _initialLaunchTask = initialLaunchTask;
        _confirmElevationPrompt = confirmElevationPrompt;

        string displayVer = GetDisplayVersionTag();
        Text = _elevation.IsRunningAsAdministrator
            ? $"SysBack 系统备份与恢复 {displayVer}（管理员）"
            : $"SysBack 系统备份与恢复 {displayVer}";

        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimumSize = new Size(860, 560);
        ClientSize = new Size(940, 620);
        BackColor = UiTheme.CanvasBack;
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

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public MediaMakerWizardView? ActiveMediaMaker { get; private set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (QueryCancelAutoPlayMessageId != 0)
        {
            // Required when running elevated (Administrator / High IL): allow Medium-IL explorer.exe
            // to deliver QueryCancelAutoPlay across UIPI so we can suppress transient RAW-volume format prompts.
            _ = ChangeWindowMessageFilterEx(Handle, QueryCancelAutoPlayMessageId, MsgFltAllow, IntPtr.Zero);
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (QueryCancelAutoPlayMessageId != 0
            && (uint)m.Msg == QueryCancelAutoPlayMessageId
            && (CurrentScreen == AppScreenKind.MediaMaker || ActiveBackupWizard is { IsBusy: true }))
        {
            // Suppress Windows Explorer AutoPlay / transient RAW-partition format popups throughout USB Media Maker
            m.Result = new IntPtr(1);
            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        UiLayoutHelper.ClampFormToWorkingArea(this);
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
        ActiveMediaMaker = null;
        CurrentScreen = AppScreenKind.Home;

        var home = new HomeView(GetDisplayVersionTag());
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
        ActiveMediaMaker = null;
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
        ActiveMediaMaker = null;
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

        var mediaWizard = new MediaMakerWizardView(
            _mediaBackend,
            onReturnHome: () => NavigateToHome());

        ActiveMediaMaker = mediaWizard;
        SwapContent(mediaWizard);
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
            $"执行“{actionTitle}”需要 Windows 管理员权限。\n\n点击“确定”后将打开管理员窗口并重新扫描硬盘，由您确认后才开始。",
            "需要管理员权限",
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

    public static string GetDisplayVersionTag()
    {
        string raw = typeof(MainForm).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? "1.0.0";
        string clean = raw.Split('+')[0].Trim();
        return clean.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? clean : $"v{clean}";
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(
        IntPtr hwnd,
        uint message,
        uint action,
        IntPtr pChangeFilterStruct);
}
