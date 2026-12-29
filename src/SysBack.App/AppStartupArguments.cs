namespace SysBack.App;

public enum AppLaunchTask
{
    Home,
    Backup,
    Media,
    Manage,
    PostRestore
}

/// <summary>
/// 严格解析 Windows 端启动参数（PLAN.md §2.1、TASKS.md §2、T24）。
/// UAC 提升重启仅允许传递任务类型（<c>--task backup|media|manage</c>），
/// 严禁接受任何预选设备、目标路径或跳过确认的参数。
/// </summary>
public static class AppStartupArguments
{
    private const string InvalidArgsMessage =
        "不支持传入的命令行参数。为保护硬盘数据安全，程序仅支持从图形界面逐步扫描、选择并确认，不接受自动执行或跳过确认的参数。";

    public static bool TryParse(string[]? args, out AppLaunchTask task, out string? errorMessage)
    {
        task = AppLaunchTask.Home;
        errorMessage = null;

        if (args is null || args.Length == 0)
        {
            return true;
        }

        string? rawTask = null;
        if (args.Length == 2 && string.Equals(args[0], "--task", StringComparison.OrdinalIgnoreCase))
        {
            rawTask = args[1];
        }
        else if (args.Length == 1 && args[0].StartsWith("--task=", StringComparison.OrdinalIgnoreCase))
        {
            rawTask = args[0]["--task=".Length..];
        }
        else
        {
            errorMessage = InvalidArgsMessage;
            return false;
        }

        if (TryMapTaskName(rawTask, out AppLaunchTask parsed))
        {
            task = parsed;
            return true;
        }

        errorMessage = InvalidArgsMessage;
        return false;
    }

    public static string BuildElevationArguments(AppLaunchTask task) => task switch
    {
        AppLaunchTask.Backup => "--task backup",
        AppLaunchTask.Media => "--task media",
        AppLaunchTask.Manage => "--task manage",
        AppLaunchTask.PostRestore => "--task post-restore",
        _ => throw new ArgumentOutOfRangeException(nameof(task), task, "Home task does not require --task argument.")
    };

    private static bool TryMapTaskName(string? value, out AppLaunchTask task)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "backup":
                task = AppLaunchTask.Backup;
                return true;
            case "media":
                task = AppLaunchTask.Media;
                return true;
            case "manage":
                task = AppLaunchTask.Manage;
                return true;
            case "post-restore":
                task = AppLaunchTask.PostRestore;
                return true;
            default:
                task = AppLaunchTask.Home;
                return false;
        }
    }
}
