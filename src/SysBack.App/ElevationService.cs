using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace SysBack.App;

public enum ElevationLaunchOutcome
{
    Started,
    CanceledByUser,
    Failed
}

public interface IElevationService
{
    bool IsRunningAsAdministrator { get; }

    ElevationLaunchOutcome TryRelaunchElevated(AppLaunchTask task);
}

/// <summary>
/// Windows UAC 按需提升启动器（PLAN.md §2.1、TASKS.md T24）。
/// 普通权限启动程序时不强制弹出 UAC；进入备份、制作救援 U 盘或需要管理员权限删除时，
/// 仅传递 <c>--task</c> 任务类型启动新实例，由提升实例重新枚举并让用户重新选择和确认。
/// </summary>
public sealed class WindowsElevationService : IElevationService
{
    private const int ErrorCanceled = 1223;
    private readonly string _executablePath;

    public WindowsElevationService(string? executablePath = null)
    {
        _executablePath = string.IsNullOrWhiteSpace(executablePath)
            ? Environment.ProcessPath ?? Application.ExecutablePath
            : executablePath;
    }

    public bool IsRunningAsAdministrator
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public ElevationLaunchOutcome TryRelaunchElevated(AppLaunchTask task)
    {
        string arguments = AppStartupArguments.BuildElevationArguments(task);
        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory
        };

        try
        {
            using Process? started = Process.Start(startInfo);
            return started is not null ? ElevationLaunchOutcome.Started : ElevationLaunchOutcome.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCanceled)
        {
            return ElevationLaunchOutcome.CanceledByUser;
        }
        catch
        {
            return ElevationLaunchOutcome.Failed;
        }
    }
}
