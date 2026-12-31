using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SysBack.Windows.Files;
using SysBack.Windows.Imaging;

namespace SysBack.Windows.Boot;

/// <summary>
/// 生产环境外部系统程序执行器：强制要求系统绝对路径并使用 <see cref="ProcessStartInfo.ArgumentList"/> 参数数组（T41）。
/// </summary>
public sealed class SystemExternalProcessRunner : IExternalProcessRunner
{
    public (int ExitCode, string StandardOutput, string StandardError) Run(
        string absoluteExecutablePath,
        IReadOnlyList<string> argumentList,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(absoluteExecutablePath) || !Path.IsPathRooted(absoluteExecutablePath))
        {
            throw new ArgumentException("External tool path must be a rooted absolute path.", nameof(absoluteExecutablePath));
        }

        if (!File.Exists(absoluteExecutablePath))
        {
            throw new FileNotFoundException($"External system executable not found: '{absoluteExecutablePath}'.", absoluteExecutablePath);
        }

        var psi = new ProcessStartInfo
        {
            FileName = absoluteExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (string arg in argumentList)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{absoluteExecutablePath}'.");

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> errTask = proc.StandardError.ReadToEndAsync();

        int waitMs = (int)(timeout ?? TimeSpan.FromMinutes(2)).TotalMilliseconds;
        if (!proc.WaitForExit(waitMs))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // ignore kill error
            }

            throw new TimeoutException($"Process '{absoluteExecutablePath}' timed out after {waitMs} ms.");
        }

        proc.WaitForExit();
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }
}

/// <summary>
/// 基于 Win32 <c>RegLoadKeyW</c> / <c>RegUnLoadKeyW</c> 的离线配置单元（<c>SYSTEM</c> 与 <c>BCD</c>）访问后端。
/// </summary>
public sealed class Win32OfflineRegistryHiveBackend : IOfflineRegistryHiveBackend
{
    private static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));

    public IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable)
    {
        if (string.IsNullOrWhiteSpace(hiveFilePath) || !File.Exists(hiveFilePath))
        {
            throw new FileNotFoundException($"Offline registry hive not found: '{hiveFilePath}'.", hiveFilePath);
        }

        new Win32PrivilegeEnabler().EnablePrivileges(["SeBackupPrivilege", "SeRestorePrivilege"]);

        string? scratchDirectory = null;
        string effectiveHivePath = hiveFilePath;

        if (!writable)
        {
            // RegLoadKeyW always opens hive files read-write, mutates the regf header sequence number,
            // and writes .LOG1/.LOG2/.BLF side-files in the same directory. Copy read-only hives AND any
            // companion .LOG/.LOG1/.LOG2 transaction logs (keeping the exact base filename so Windows
            // Configuration Manager replays dirty VSS-captured SYSTEM logs without ERROR_BADDB 1009!)
            // into an isolated temporary scratch folder so the source directory remains byte-identical!
            scratchDirectory = Path.Combine(Path.GetTempPath(), $"SysBackRoHive_{Guid.NewGuid():N}");
            Directory.CreateDirectory(scratchDirectory);
            string baseFileName = Path.GetFileName(hiveFilePath);
            effectiveHivePath = Path.Combine(scratchDirectory, baseFileName);
            ProtectedFileAccess.CopyFileReadBackupSemantics(hiveFilePath, effectiveHivePath, overwrite: true);
            File.SetAttributes(effectiveHivePath, FileAttributes.Normal);

            string? srcDir = Path.GetDirectoryName(Path.GetFullPath(hiveFilePath));
            if (!string.IsNullOrWhiteSpace(srcDir) && Directory.Exists(srcDir))
            {
                foreach (string suffix in new[] { ".LOG", ".LOG1", ".LOG2" })
                {
                    string companionSrc = Path.Combine(srcDir, baseFileName + suffix);
                    if (File.Exists(companionSrc))
                    {
                        string companionDst = Path.Combine(scratchDirectory, baseFileName + suffix);
                        ProtectedFileAccess.CopyFileReadBackupSemantics(companionSrc, companionDst, overwrite: true);
                        File.SetAttributes(companionDst, FileAttributes.Normal);
                    }
                }
            }
        }

        string mountKeyName = $"SysBackHive_{Guid.NewGuid():N}";
        int rc = RegLoadKeyW(HkeyLocalMachine, mountKeyName, effectiveHivePath);
        if (rc != 0)
        {
            TryDeleteScratchDirectory(scratchDirectory);
            throw new Win32Exception(rc, $"RegLoadKeyW failed with error {rc} for '{hiveFilePath}'.");
        }

        return new Win32HiveSession(mountKeyName, writable, scratchDirectory);
    }

    private static void TryDeleteScratchDirectory(string? scratchDirectory)
    {
        if (string.IsNullOrWhiteSpace(scratchDirectory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(scratchDirectory))
            {
                Directory.Delete(scratchDirectory, recursive: true);
            }
        }
        catch
        {
            // ignore temp cleanup failure
        }
    }

    private sealed class Win32HiveSession(string mountKeyName, bool writable, string? scratchDirectory) : IOfflineRegistryHiveSession
    {
        private bool _unloaded;

        public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath)
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(CombinePath(relativeSubKeyPath), writable: false);
            return key?.GetValueNames() ?? [];
        }

        public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName)
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(CombinePath(relativeSubKeyPath), writable: false);
            return key?.GetValue(valueName) as byte[];
        }

        public string? GetStringValue(string relativeSubKeyPath, string valueName)
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(CombinePath(relativeSubKeyPath), writable: false);
            return key?.GetValue(valueName)?.ToString();
        }

        public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data)
        {
            EnsureWritable();
            using RegistryKey key = Registry.LocalMachine.CreateSubKey(CombinePath(relativeSubKeyPath), writable: true);
            key.SetValue(valueName, data, RegistryValueKind.Binary);
            key.Flush();
        }

        public void DeleteValue(string relativeSubKeyPath, string valueName)
        {
            EnsureWritable();
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(CombinePath(relativeSubKeyPath), writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
            key?.Flush();
        }

        public void Flush()
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(mountKeyName, writable);
            root?.Flush();
        }

        public void Unload()
        {
            if (_unloaded)
            {
                return;
            }

            // Force release any managed SafeRegistryHandle finalizers before RegUnLoadKeyW
            GC.Collect();
            GC.WaitForPendingFinalizers();

            int rc = RegUnLoadKeyW(HkeyLocalMachine, mountKeyName);
            if (rc != 0)
            {
                // Retry once after short delay in case kernel handle teardown is finishing
                Thread.Sleep(80);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                rc = RegUnLoadKeyW(HkeyLocalMachine, mountKeyName);
            }

            if (rc != 0)
            {
                throw new Win32Exception(rc, $"RegUnLoadKeyW failed with error {rc} for '{mountKeyName}'.");
            }

            _unloaded = true;
            TryDeleteScratchDirectory(scratchDirectory);
        }

        public void Dispose()
        {
            if (!_unloaded)
            {
                Unload();
            }
        }

        private string CombinePath(string relative) =>
            string.IsNullOrWhiteSpace(relative)
                ? mountKeyName
                : $@"{mountKeyName}\{relative.TrimStart('\\')}";

        private void EnsureWritable()
        {
            if (!writable)
            {
                throw new InvalidOperationException("Offline registry hive session was opened read-only.");
            }
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKeyW(IntPtr hKey, string lpSubKey, string lpFile);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKeyW(IntPtr hKey, string lpSubKey);
}
