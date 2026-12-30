using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SysBack.Core.Manifest;

namespace SysBack.Windows.Backup;

/// <summary>进程间单实例互斥锁（防止同时运行两个备份或写盘任务，§3.3、§6.1）。</summary>
public sealed class MutexSingleInstanceGuard : ISingleInstanceGuard
{
    private readonly string _mutexName;

    public MutexSingleInstanceGuard(string mutexName = @"Local\SysBack_SingleInstance_Operation_v1")
    {
        _mutexName = mutexName;
    }

    public IDisposable? TryAcquire()
    {
        var acquiredSignal = new ManualResetEventSlim(false);
        var releaseSignal = new ManualResetEventSlim(false);
        bool acquired = false;

        var ownerThread = new Thread(() =>
        {
            Mutex? mutex = null;
            bool hasHandle = false;
            try
            {
                mutex = new Mutex(initiallyOwned: false, _mutexName);
                try
                {
                    hasHandle = mutex.WaitOne(0, exitContext: false);
                }
                catch (AbandonedMutexException)
                {
                    hasHandle = true;
                }

                acquired = hasHandle;
                acquiredSignal.Set();

                if (hasHandle)
                {
                    releaseSignal.Wait();
                }
            }
            finally
            {
                if (hasHandle && mutex is not null)
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch
                    {
                        // Ignore release error on shutdown
                    }
                }

                mutex?.Dispose();
                if (!acquiredSignal.IsSet)
                {
                    acquiredSignal.Set();
                }
            }
        })
        {
            IsBackground = true,
            Name = "SysBack.SingleInstanceMutexOwner"
        };

        ownerThread.Start();
        acquiredSignal.Wait();

        if (!acquired)
        {
            releaseSignal.Set();
            ownerThread.Join();
            acquiredSignal.Dispose();
            releaseSignal.Dispose();
            return null;
        }

        return new MutexLease(ownerThread, acquiredSignal, releaseSignal);
    }

    private sealed class MutexLease(
        Thread ownerThread,
        ManualResetEventSlim acquiredSignal,
        ManualResetEventSlim releaseSignal) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            releaseSignal.Set();
            ownerThread.Join();
            acquiredSignal.Dispose();
            releaseSignal.Dispose();
        }
    }
}

/// <summary>在专用后台线程持有 <c>SetThreadExecutionState</c>，阻止备份期间系统自动睡眠（§3.3 第 1 项）。</summary>
public sealed class Win32ExecutionStateSleepInhibitor : ISleepInhibitor
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    public IDisposable AcquirePreventSleep()
    {
        var started = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            SetThreadExecutionState(EsContinuous | EsSystemRequired);
            started.Set();
            try
            {
                release.Wait();
            }
            finally
            {
                SetThreadExecutionState(EsContinuous);
            }
        })
        {
            IsBackground = true,
            Name = "SysBack.SleepInhibitor"
        };

        thread.Start();
        started.Wait();
        return new SleepLease(thread, started, release);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private sealed class SleepLease(
        Thread thread,
        ManualResetEventSlim started,
        ManualResetEventSlim release) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            release.Set();
            thread.Join();
            started.Dispose();
            release.Dispose();
        }
    }
}

/// <summary>
/// 不打开文件内容、不跨重解析点扫描源卷中的 EFS 加密文件（检查 <c>FILE_ATTRIBUTE_ENCRYPTED</c>，§3.3 第 1 项）。
/// </summary>
public sealed class FileSystemEfsScanner : IEfsScanner
{
    private const int MaxReportedEncryptedEntries = 50;

    public IReadOnlyList<string> ScanForEncryptedFiles(string rootPath, CancellationToken cancellationToken = default) =>
        ScanForEncryptedFiles(rootPath, onScannedCountProgress: null, cancellationToken);

    public IReadOnlyList<string> ScanForEncryptedFiles(
        string rootPath,
        Action<long>? onScannedCountProgress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();
        string normalizedRoot = Path.GetFullPath(rootPath).TrimEnd('\\') + @"\";
        var results = new List<string>();
        long scannedCount = 0;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 65536
        };

        var enumerable = new FileSystemEnumerable<string>(
            normalizedRoot,
            static (ref FileSystemEntry entry) => entry.ToFullPath(),
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                long current = ++scannedCount;
                if ((current & 0xFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    onScannedCountProgress?.Invoke(current);
                }

                if (IsRootSystemSkippedDirectory(ref entry))
                {
                    return false;
                }

                return (entry.Attributes & FileAttributes.Encrypted) != 0;
            },
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                return !IsRootSystemSkippedDirectory(ref entry);
            }
        };

        foreach (string encryptedPath in enumerable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(encryptedPath);
            if (results.Count >= MaxReportedEncryptedEntries)
            {
                break;
            }
        }

        onScannedCountProgress?.Invoke(scannedCount);
        return results;
    }

    private static bool IsRootSystemSkippedDirectory(ref FileSystemEntry entry)
    {
        ReadOnlySpan<char> dir = entry.Directory.TrimEnd('\\');
        ReadOnlySpan<char> root = entry.RootDirectory.TrimEnd('\\');
        if (!dir.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return entry.FileName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
               || entry.FileName.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>探测当前运行系统或快照内的 Windows 版本、盘符和 WinRE 映像大小。</summary>
public sealed class WindowsSourceSystemInspector : ISourceSystemInspector
{
    public string ActiveWindowsRootPath =>
        Path.GetPathRoot(Environment.SystemDirectory)
        ?? throw new InvalidOperationException("Cannot determine active Windows volume root.");

    public SourceOsMetadata InspectSourceOs(string readableWindowsRootPath, string? readableSeparateWinReRootPath)
    {
        using RegistryKey? cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        string productName = (cv?.GetValue("ProductName") as string) ?? "Windows";
        string currentBuild = (cv?.GetValue("CurrentBuild") as string) ?? Environment.OSVersion.Version.Build.ToString();
        object? ubrObj = cv?.GetValue("UBR");
        string fullBuild = ubrObj is int ubr ? $"{currentBuild}.{ubr}" : currentBuild;
        string edition = (cv?.GetValue("EditionID") as string) ?? "Standard";
        string systemRoot = (cv?.GetValue("SystemRoot") as string) ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        if (int.TryParse(currentBuild, out int buildNum) && buildNum >= 22000 &&
            productName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
        {
            productName = productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
        }

        string driveLetter = systemRoot.Length >= 2 && char.IsAsciiLetter(systemRoot[0]) && systemRoot[1] == ':'
            ? $"{char.ToUpperInvariant(systemRoot[0])}:"
            : ActiveWindowsRootPath.TrimEnd('\\');

        string rootWithSlash = readableWindowsRootPath.EndsWith('\\') ? readableWindowsRootPath : readableWindowsRootPath + @"\";
        string inWinRePath = rootWithSlash + @"Windows\System32\Recovery\Winre.wim";
        long? inWinReSize = TryGetFileLength(inWinRePath);

        long? sepWinReSize = null;
        if (!string.IsNullOrWhiteSpace(readableSeparateWinReRootPath))
        {
            string sepWithSlash = readableSeparateWinReRootPath.EndsWith('\\')
                ? readableSeparateWinReRootPath
                : readableSeparateWinReRootPath + @"\";
            sepWinReSize = TryGetFileLength(sepWithSlash + @"Recovery\WindowsRE\winre.wim");
        }

        return new SourceOsMetadata(
            WindowsVersion: productName,
            WindowsBuild: fullBuild,
            Edition: edition,
            Architecture: RuntimeInformation.OSArchitecture == Architecture.X64 ? "x64" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            FirmwareMode: FirmwareMode.Uefi,
            WindowsDriveLetter: driveLetter,
            InWindowsWinReWimSizeBytes: inWinReSize,
            SeparatePartitionWinReWimSizeBytes: sepWinReSize);
    }

    public bool IsSnapshotPathReadable(string snapshotRootPath)
    {
        if (string.IsNullOrWhiteSpace(snapshotRootPath))
        {
            return false;
        }

        string rootWithSlash = snapshotRootPath.EndsWith('\\') ? snapshotRootPath : snapshotRootPath + @"\";
        return Directory.Exists(rootWithSlash + "Windows");
    }

    private static long? TryGetFileLength(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 0 ? fi.Length : null;
        }
        catch
        {
            return null;
        }
    }
}
