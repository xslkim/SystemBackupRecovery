using System.Windows.Forms;
using SysBack.RE.Services;
using SysBack.RE.Shell;

namespace SysBack.RE;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();

        // 产品代码严禁接受任何跳过确认或测试参数（TASKS.md §2）
        if (args.Length > 0)
        {
            MessageBox.Show(
                "救援程序不支持传入命令行参数。请在图形界面中逐步选择、核对并确认。",
                "参数不受支持",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 2;
        }

        // using 确保退出时释放 WindowsReShellWorkspace，严格只移除本次会话创建的临时盘符挂载
        using var workspace = new WindowsReShellWorkspace();
        var backend = new WindowsReBackend(workspace);
        using var mainForm = new ReCenterForm(workspace, backend, backend, backend);
        Application.Run(mainForm);
        return 0;
    }
}
