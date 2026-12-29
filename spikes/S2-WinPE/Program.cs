using Microsoft.Win32;

namespace S2WinPeProbe;

internal static class Program
{
    public static int ExitCode { get; set; } = 1;

    [STAThread]
    public static int Main(string[] args)
    {
        bool autoRun = args.Contains("--auto-run-in-winpe", StringComparer.Ordinal);
        if (!autoRun)
        {
            Console.Error.WriteLine("Refusing unattended execution without --auto-run-in-winpe.");
            return 2;
        }

        // Safety gate: verify we are inside WinPE (MiniNT registry key) and inside VMware isolated guest
        using RegistryKey? miniNt = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
        using RegistryKey? biosKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string vendor = (biosKey?.GetValue("SystemManufacturer") as string) ?? string.Empty;
        string product = (biosKey?.GetValue("SystemProductName") as string) ?? string.Empty;

        if (miniNt == null ||
            (!vendor.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
             !product.Contains("VMware", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("Safety gate blocked S2WinPeProbe: requires isolated VMware WinPE (MiniNT) environment.");
            return 3;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var form = new ProbeForm(autoRunInWinPe: true);
        Application.Run(form);
        return ExitCode;
    }
}
