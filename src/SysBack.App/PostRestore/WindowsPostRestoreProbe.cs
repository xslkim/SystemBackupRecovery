using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using SysBack.Core.Devices;
using SysBack.Windows.Boot;
using SysBack.Windows.Devices;

namespace SysBack.App.PostRestore;

/// <summary>
/// 恢复后本机只读系统状态探针（依据注册表、<c>ReAgent.xml</c> 与固件接口判断，绝不解析本地化命令行输出）。
/// </summary>
public sealed class WindowsPostRestoreProbe : IPostRestoreProbe
{
    public const string ContextFileName = "post-restore-context.json";

    private static readonly JsonSerializerOptions ContextJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IExternalProcessRunner _processRunner;
    private readonly string _contextSearchDirectory;

    public WindowsPostRestoreProbe(
        IExternalProcessRunner? processRunner = null,
        string? contextSearchDirectory = null)
    {
        _processRunner = processRunner ?? new SystemExternalProcessRunner();
        _contextSearchDirectory = contextSearchDirectory ?? AppContext.BaseDirectory;
    }

    public static bool HasDeployedContextInBaseDirectory(string? directory = null)
    {
        string dir = directory ?? AppContext.BaseDirectory;
        return File.Exists(Path.Combine(dir, ContextFileName));
    }

    public PostRestoreContext? TryLoadDeployedContext()
    {
        string[] candidates =
        [
            Path.Combine(_contextSearchDirectory, ContextFileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"SysBack\PostRestore", ContextFileName)
        ];

        foreach (string path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length is > 0 and <= 65536)
                {
                    return JsonSerializer.Deserialize<PostRestoreContext>(bytes, ContextJsonOptions);
                }
            }
            catch
            {
                // 忽略损坏的辅助上下文文件，退回纯实时探测
            }
        }

        return null;
    }

    public PostRestoreRawObservation ObserveCurrentSystem()
    {
        PostRestoreContext? ctx = TryLoadDeployedContext();

        bool isMiniNt = false;
        try
        {
            using RegistryKey? miniNt = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
            isMiniNt = miniNt is not null;
        }
        catch
        {
            // ignore
        }

        bool? secureBoot = TryReadSecureBootRegistry();
        bool isUefi = secureBoot is not null || ProbeUefiFirmwareVariableApi();

        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        string actualDrive = sysRoot.TrimEnd('\\', '/');
        if (actualDrive.Length == 1)
        {
            actualDrive += ":";
        }

        string recoveryDir = Path.Combine(Environment.SystemDirectory, "Recovery");
        string reAgentXmlPath = Path.Combine(recoveryDir, "ReAgent.xml");
        bool stagedWimExists = false;
        try
        {
            stagedWimExists = File.Exists(Path.Combine(recoveryDir, "Winre.wim"));
        }
        catch
        {
            // 普通权限无权直接列出 System32\Recovery 时退回上下文提示与 ReAgent.xml
        }

        WinReProvisioningState winReState = EvaluateWinReStateFromFiles(
            reAgentXmlPath,
            stagedWimExists,
            ctx?.OfflineWinReState);

        BitLockerState bitLocker = ProbeSystemVolumeBitLockerState(actualDrive);

        return new PostRestoreRawObservation(
            IsNormalWindowsNotWinPe: !isMiniNt,
            IsUefiBoot: isUefi,
            IsSecureBootEnabled: secureBoot,
            ActualWindowsDriveLetter: actualDrive,
            WinReState: winReState,
            WinReRawNote: $"ReAgentXmlExists={File.Exists(reAgentXmlPath)}, StagedWim={stagedWimExists}",
            SystemVolumeBitLockerState: bitLocker);
    }

    public (bool Succeeded, int ExitCode, string Message) TryEnableWinRe()
    {
        string reagentcExe = Path.Combine(Environment.SystemDirectory, "ReAgentc.exe");
        if (!File.Exists(reagentcExe))
        {
            return (false, -1, "未在系统目录找到系统恢复配置程序。");
        }

        try
        {
            (int exitCode, _, _) = _processRunner.Run(reagentcExe, ["/enable"], TimeSpan.FromSeconds(45));
            if (exitCode == 0)
            {
                return (true, 0, "已成功启用 Windows 自带的恢复功能。");
            }

            return (false, exitCode, $"启用命令返回状态码 {exitCode}（请确认已使用管理员权限运行本检查窗口）。");
        }
        catch (Exception ex)
        {
            return (false, -1, $"未能执行启用命令：{ex.Message}");
        }
    }

    public static WinReProvisioningState EvaluateWinReStateFromFiles(
        string reAgentXmlPath,
        bool stagedWinReWimExists,
        WinReProvisioningState? contextHint)
    {
        if (!File.Exists(reAgentXmlPath))
        {
            if (stagedWinReWimExists)
            {
                return WinReProvisioningState.PendingEnable;
            }

            return contextHint ?? WinReProvisioningState.Missing;
        }

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            using FileStream fs = new(reAgentXmlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = XmlReader.Create(fs, settings);
            var doc = XDocument.Load(reader);

            XElement? root = doc.Root;
            if (root is null)
            {
                return WinReProvisioningState.Failed;
            }

            string? installState = root.Element("InstallState")?.Attribute("state")?.Value;
            string? bcdId = root.Element("WinreBCD")?.Attribute("id")?.Value;
            string? imgGuid = root.Element("ImageLocation")?.Attribute("guid")?.Value;
            string? imgPath = root.Element("ImageLocation")?.Attribute("path")?.Value;

            bool hasNonZeroBcd = TryParseNonEmptyGuid(bcdId);
            bool hasNonZeroImageLocation = TryParseNonEmptyGuid(imgGuid) && !string.IsNullOrWhiteSpace(imgPath);

            if (string.Equals(installState, "1", StringComparison.Ordinal) && hasNonZeroBcd)
            {
                return WinReProvisioningState.Configured;
            }

            if (contextHint == WinReProvisioningState.Failed)
            {
                return WinReProvisioningState.Failed;
            }

            if (stagedWinReWimExists || hasNonZeroImageLocation || contextHint == WinReProvisioningState.PendingEnable)
            {
                return WinReProvisioningState.PendingEnable;
            }

            return contextHint ?? WinReProvisioningState.Missing;
        }
        catch (UnauthorizedAccessException)
        {
            return contextHint ?? (stagedWinReWimExists ? WinReProvisioningState.PendingEnable : WinReProvisioningState.Configured);
        }
        catch (XmlException)
        {
            return WinReProvisioningState.Failed;
        }
        catch
        {
            return contextHint ?? WinReProvisioningState.Failed;
        }
    }

    private static bool TryParseNonEmptyGuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return Guid.TryParse(raw.Trim(), out Guid g) && g != Guid.Empty;
    }

    private static bool? TryReadSecureBootRegistry()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            if (key?.GetValue("UEFISecureBootEnabled") is int val)
            {
                return val != 0;
            }
        }
        catch
        {
            // Legacy BIOS or restricted key
        }

        return null;
    }

    private static bool ProbeUefiFirmwareVariableApi()
    {
        _ = GetFirmwareEnvironmentVariableW(string.Empty, "{00000000-0000-0000-0000-000000000000}", IntPtr.Zero, 0);
        int err = Marshal.GetLastWin32Error();
        // ERROR_INVALID_FUNCTION (1) indicates Legacy BIOS; other errors indicate UEFI firmware runtime table exists
        return err != 1;
    }

    private static BitLockerState ProbeSystemVolumeBitLockerState(string systemDrive)
    {
        if (string.IsNullOrWhiteSpace(systemDrive))
        {
            return BitLockerState.Unknown;
        }

        char letter = char.ToUpperInvariant(systemDrive[0]);
        try
        {
            DeviceSnapshot snap = new WindowsDeviceEnumerator().Enumerate();
            VolumeInfo? sysVol = snap.Volumes.FirstOrDefault(v =>
                v.DriveLetter is char dl && char.ToUpperInvariant(dl) == letter);
            return sysVol?.BitLockerState ?? BitLockerState.Unknown;
        }
        catch
        {
            return BitLockerState.Unknown;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFirmwareEnvironmentVariableW(
        string lpName,
        string lpGuid,
        IntPtr pBuffer,
        uint nSize);
}
