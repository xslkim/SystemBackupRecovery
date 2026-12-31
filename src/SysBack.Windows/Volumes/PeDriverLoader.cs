using System.Diagnostics;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;

namespace SysBack.Windows.Volumes;

public sealed record DriverLoadOutcome(
    bool Succeeded,
    string UserMessage,
    int ExitCode,
    string RedactedTechnicalOutput);

/// <summary>
/// WinPE 按需加载存储控制器驱动并强制重新扫描设备服务（PLAN.md §1.1、§5.5 第 2/4 项；TASKS.md T31）。
/// 使用系统绝对路径与参数数组调用 <c>drvload.exe</c>，成功后立即重扫并递增 <see cref="HardwareEpoch"/> 使既有确认失效。
/// </summary>
public sealed class PeDriverLoader
{
    private readonly IDeviceEnumerator _deviceEnumerator;
    private readonly Func<string, string, (int ExitCode, string Output)> _processRunner;
    private int _hardwareEpoch;

    public PeDriverLoader(
        IDeviceEnumerator deviceEnumerator,
        Func<string, string, (int ExitCode, string Output)>? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(deviceEnumerator);
        _deviceEnumerator = deviceEnumerator;
        _processRunner = processRunner ?? RunDrvloadProcess;
    }

    public int HardwareEpoch => Volatile.Read(ref _hardwareEpoch);

    public DeviceSnapshot? LatestRescannedSnapshot { get; private set; }

    public DriverLoadOutcome LoadDriverAndRescan(string infFilePath)
    {
        if (string.IsNullOrWhiteSpace(infFilePath))
        {
            return new DriverLoadOutcome(false, "请先选择一个驱动描述文件（.inf）。", -1, "Empty INF path.");
        }

        string fullInf = Path.GetFullPath(infFilePath);
        if (!File.Exists(fullInf) || !string.Equals(Path.GetExtension(fullInf), ".inf", StringComparison.OrdinalIgnoreCase))
        {
            return new DriverLoadOutcome(false, "所选驱动文件不存在或不是有效的 .inf 驱动配置文件。", -1, "INF file missing or wrong extension.");
        }

        FileAttributes attrs = File.GetAttributes(fullInf);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            return new DriverLoadOutcome(false, "为保证安全，拒绝加载包含符号链接重定向的驱动文件。", -1, "INF file is a reparse point.");
        }

        string drvloadExe = Path.Combine(Environment.SystemDirectory, "drvload.exe");
        (int exitCode, string rawOutput) = _processRunner(drvloadExe, fullInf);
        string redacted = DiagnosticRedactor.Redact(rawOutput) ?? string.Empty;

        // 无论成功与否，只要尝试变更了驱动环境都递增代次并重新扫描
        Interlocked.Increment(ref _hardwareEpoch);
        DeviceSnapshot refreshed = _deviceEnumerator.Enumerate();
        LatestRescannedSnapshot = refreshed;

        if (exitCode == 0)
        {
            return new DriverLoadOutcome(
                Succeeded: true,
                UserMessage: $"驱动已加载，当前共识别到 {refreshed.Disks.Count} 块物理硬盘与 {refreshed.Volumes.Count} 个分区（此前所有操作确认已自动重置，请重新核对目标硬盘）。",
                ExitCode: 0,
                RedactedTechnicalOutput: redacted);
        }

        return new DriverLoadOutcome(
            Succeeded: false,
            UserMessage: "未能加载所选驱动文件（可能该驱动与当前 64 位救援环境不匹配或缺少数字签名）。请展开详细信息查看返回码。",
            ExitCode: exitCode,
            RedactedTechnicalOutput: $"ExitCode={exitCode}\n{redacted}");
    }

    private static (int ExitCode, string Output) RunDrvloadProcess(string drvloadExePath, string infFullPath)
    {
        if (!File.Exists(drvloadExePath))
        {
            return (-2, "drvload.exe is not present in Environment.SystemDirectory (requires WinPE environment).");
        }

        var psi = new ProcessStartInfo
        {
            FileName = drvloadExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(infFullPath);

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start drvload.exe process.");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(60_000))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore kill failure
            }

            return (-3, "drvload.exe timed out after 60000 ms.");
        }

        proc.WaitForExit();
        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        return (proc.ExitCode, $"{stdout}\n{stderr}".Trim());
    }
}
