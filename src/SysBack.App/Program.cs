using System.Windows.Forms;
using SysBack.App.PostRestore;
using SysBack.App.Services;

namespace SysBack.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (!AppStartupArguments.TryParse(args, out AppLaunchTask launchTask, out string? errorMessage))
        {
            MessageBox.Show(
                errorMessage,
                "SysBack 启动参数不受支持",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 2;
        }

        var elevation = new WindowsElevationService();
        if (launchTask == AppLaunchTask.PostRestore ||
            (args.Length == 0 && WindowsPostRestoreProbe.HasDeployedContextInBaseDirectory()))
        {
            using var postRestoreForm = new PostRestoreCheckForm(new PostRestoreInspector(), elevation);
            Application.Run(postRestoreForm);
            return 0;
        }

        var backend = new WindowsAppWorkspaceBackend();
        using var mainForm = new MainForm(backend, elevation, launchTask);
        Application.Run(mainForm);
        return 0;
    }
}
