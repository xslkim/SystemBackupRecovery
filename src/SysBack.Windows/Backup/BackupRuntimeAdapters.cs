using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SysBack.Core.Manifest;
using SysBack.Windows.Imaging;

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

/// <summary>
/// 在专用后台线程持有 <c>SetThreadExecutionState</c>，阻止备份期间系统自动睡眠（§3.3 第 1 项）；
/// 若当前运行于 WinPE 救援环境（<c>MiniNT</c>），自动将电源计划切换为高性能（<c>SCHEME_MIN</c>），彻底解除默认平衡模式对 CPU 睿频与 USB 总线的限频。
/// </summary>
public sealed class Win32ExecutionStateSleepInhibitor : ISleepInhibitor
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private static readonly Guid HighPerformancePowerSchemeGuid = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public static void TryActivateWinPeHighPerformanceSchemeBestEffort()
    {
        try
        {
            using RegistryKey? miniNt = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
            if (miniNt is null)
            {
                return;
            }

            Guid scheme = HighPerformancePowerSchemeGuid;
            _ = PowerSetActiveScheme(IntPtr.Zero, in scheme);
        }
        catch
        {
            // Ignore if powrprof is unavailable in minimal test environments
        }
    }

    public IDisposable AcquirePreventSleep()
    {
        TryActivateWinPeHighPerformanceSchemeBestEffort();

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

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, in Guid schemeGuid);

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
/// 不打开文件内容、不跨重解析点并行扫描源卷中的 EFS 加密文件（检查 <c>FILE_ATTRIBUTE_ENCRYPTED</c>，§3.3 第 1 项），
/// 并自动跳过已明确列入 <see cref="WimExclusionPolicy"/> 的瞬态缓存与快照目录子树。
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
        string rootNoSlash = normalizedRoot.TrimEnd('\\');
        var encryptedFound = new ConcurrentQueue<string>();
        int foundCount = 0;
        long scannedCount = 0;

        void RecordEncrypted(string fullPath)
        {
            if (Interlocked.Increment(ref foundCount) <= MaxReportedEncryptedEntries)
            {
                encryptedFound.Enqueue(fullPath);
            }
        }

        void BumpScanned(int delta = 1)
        {
            long cur = Interlocked.Add(ref scannedCount, delta);
            if ((cur & 0xFFF) == 0)
            {
                onScannedCountProgress?.Invoke(cur);
            }
        }

        bool IsLimitReached() => Volatile.Read(ref foundCount) >= MaxReportedEncryptedEntries;

        // Seed level-1 and level-2 non-reparse, non-excluded directories so Parallel.ForEach fans out evenly across SSD queues
        var subtreesToScan = new List<string>(256);
        ScanSingleDirectoryShallow(normalizedRoot, rootNoSlash, subtreesToScan, RecordEncrypted, BumpScanned, IsLimitReached, level: 0, maxSeedDepth: 2, cancellationToken);

        if (!IsLimitReached() && subtreesToScan.Count > 0)
        {
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 12),
                CancellationToken = cancellationToken
            };

            Parallel.ForEach(subtreesToScan, parallelOpts, (subtreeDir, loopState) =>
            {
                if (IsLimitReached())
                {
                    loopState.Stop();
                    return;
                }

                ScanSubtreeRecursive(subtreeDir, rootNoSlash, RecordEncrypted, BumpScanned, IsLimitReached, loopState, cancellationToken);
            });
        }

        onScannedCountProgress?.Invoke(Interlocked.Read(ref scannedCount));
        return encryptedFound.Take(MaxReportedEncryptedEntries).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ScanSingleDirectoryShallow(
        string currentDir,
        string rootNoSlash,
        List<string> workSubtrees,
        Action<string> recordEncrypted,
        Action<int> bumpScanned,
        Func<bool> isLimitReached,
        int level,
        int maxSeedDepth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (isLimitReached())
        {
            return;
        }

        var shallowOpts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 65536
        };

        var childDirs = new List<string>();
        var enumerable = new FileSystemEnumerable<(string FullPath, bool IsDir, bool IsEncrypted, bool IsReparse)>(
            currentDir,
            static (ref FileSystemEntry entry) =>
            {
                FileAttributes a = entry.Attributes;
                return (
                    entry.ToFullPath(),
                    entry.IsDirectory,
                    (a & FileAttributes.Encrypted) != 0,
                    (a & FileAttributes.ReparsePoint) != 0);
            },
            shallowOpts)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                string rel = BuildEntryRelativePath(ref entry, rootNoSlash);
                return !WimExclusionPolicy.ShouldExcludeRelativePathSpan(rel.AsSpan());
            }
        };

        foreach (var item in enumerable)
        {
            bumpScanned(1);
            if (item.IsEncrypted)
            {
                recordEncrypted(item.FullPath);
                if (isLimitReached())
                {
                    return;
                }
            }

            if (item.IsDir && !item.IsReparse)
            {
                childDirs.Add(item.FullPath);
            }
        }

        foreach (string childDir in childDirs)
        {
            if (isLimitReached())
            {
                return;
            }

            if (level + 1 >= maxSeedDepth)
            {
                workSubtrees.Add(childDir);
            }
            else
            {
                ScanSingleDirectoryShallow(childDir, rootNoSlash, workSubtrees, recordEncrypted, bumpScanned, isLimitReached, level + 1, maxSeedDepth, cancellationToken);
            }
        }
    }

    private static void ScanSubtreeRecursive(
        string subtreeRoot,
        string rootNoSlash,
        Action<string> recordEncrypted,
        Action<int> bumpScanned,
        Func<bool> isLimitReached,
        ParallelLoopState loopState,
        CancellationToken cancellationToken)
    {
        var recurseOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
            BufferSize = 65536
        };

        int localBatch = 0;
        var enumerable = new FileSystemEnumerable<string>(
            subtreeRoot,
            static (ref FileSystemEntry entry) => entry.ToFullPath(),
            recurseOpts)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                if (++localBatch >= 256)
                {
                    bumpScanned(localBatch);
                    localBatch = 0;
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if ((entry.Attributes & FileAttributes.Encrypted) == 0)
                {
                    return false;
                }

                string rel = BuildEntryRelativePath(ref entry, rootNoSlash);
                return !WimExclusionPolicy.ShouldExcludeRelativePathSpan(rel.AsSpan());
            },
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    isLimitReached())
                {
                    return false;
                }

                string rel = BuildEntryRelativePath(ref entry, rootNoSlash);
                return !WimExclusionPolicy.ShouldExcludeRelativePathSpan(rel.AsSpan());
            }
        };

        foreach (string encPath in enumerable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            recordEncrypted(encPath);
            if (isLimitReached())
            {
                loopState.Stop();
                break;
            }
        }

        if (localBatch > 0)
        {
            bumpScanned(localBatch);
        }
    }

    private static string BuildEntryRelativePath(ref FileSystemEntry entry, string rootNoSlash)
    {
        ReadOnlySpan<char> dir = entry.Directory;
        ReadOnlySpan<char> relDir = dir.StartsWith(rootNoSlash.AsSpan(), StringComparison.OrdinalIgnoreCase)
            ? dir[rootNoSlash.Length..].TrimStart('\\')
            : dir.TrimStart('\\');

        return relDir.IsEmpty
            ? entry.FileName.ToString()
            : string.Concat(relDir, @"\", entry.FileName);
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
