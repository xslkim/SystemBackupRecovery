using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SysBack.Windows.Imaging;

namespace SysBack.Windows.Files;

/// <summary>
/// 离线受保护系统文件安全只读打开与复制辅助器。
/// 自动启用 <c>SeBackupPrivilege</c> 并以 <c>FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT</c>
/// 打开离线系统盘上的受保护文件（如 Windows 10/11 带有保护型空 DACL 的 <c>hiberfil.sys</c>、离线注册表配置单元与 <c>winload.efi</c>），
/// 既绕过无害的只读 DACL 拦截，又严格防止误跟重解析点。
/// </summary>
public static class ProtectedFileAccess
{
    private const uint GenericRead = 0x80000000;
    private const uint FileReadData = 0x00000001;
    private const uint FileReadAttributes = 0x00000080;
    private const uint Synchronize = 0x00100000;

    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;

    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    private static int _backupPrivilegeAttempted;

    /// <summary>尽力启用当前进程的 <c>SeBackupPrivilege</c>；非管理员单元测试环境忽略失败，不阻断普通沙箱文件访问。</summary>
    public static void TryEnsureBackupPrivilegeEnabled()
    {
        if (Interlocked.Exchange(ref _backupPrivilegeAttempted, 1) != 0)
        {
            return;
        }

        try
        {
            new Win32PrivilegeEnabler().EnablePrivileges(["SeBackupPrivilege"]);
        }
        catch
        {
            // Non-elevated test hosts may not possess SeBackupPrivilege; allow retry if elevation changes later
            Interlocked.Exchange(ref _backupPrivilegeAttempted, 0);
        }
    }

    /// <summary>
    /// 尝试以备份语义只读打开文件。若文件或路径不存在返回 <c>false</c>（<paramref name="win32Error"/> 为 2/3）；
    /// 若打开成功返回 <c>true</c> 并原子输出是否重解析点及文件长度；其他错误抛出 <see cref="Win32Exception"/>。
    /// </summary>
    public static bool TryOpenReadBackupSemantics(
        string filePath,
        bool denyConcurrentWriters,
        [NotNullWhen(true)] out FileStream? stream,
        out bool isReparsePoint,
        out long fileLengthBytes,
        out int win32Error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        TryEnsureBackupPrivilegeEnabled();

        uint shareMode = denyConcurrentWriters
            ? FileShareRead
            : (FileShareRead | FileShareWrite | FileShareDelete);
        uint flags = FileFlagBackupSemantics | FileFlagOpenReparsePoint;

        SafeFileHandle handle = CreateFileW(
            filePath,
            GenericRead,
            shareMode,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero);

        int err = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (handle.IsInvalid && err == ErrorAccessDenied)
        {
            handle.Dispose();
            // Fallback to narrower read access mask (without READ_CONTROL/FILE_READ_EA) for maximally locked system files
            handle = CreateFileW(
                filePath,
                FileReadData | FileReadAttributes | Synchronize,
                shareMode,
                IntPtr.Zero,
                OpenExisting,
                flags,
                IntPtr.Zero);
            err = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }

        if (handle.IsInvalid)
        {
            handle.Dispose();
            stream = null;
            isReparsePoint = false;
            fileLengthBytes = 0;
            win32Error = err;

            if (err is ErrorFileNotFound or ErrorPathNotFound)
            {
                return false;
            }

            throw new Win32Exception(err, $"CreateFileW(backup-read) failed for '{Path.GetFileName(filePath)}' with Win32 error {err}.");
        }

        try
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
            {
                int infoErr = Marshal.GetLastWin32Error();
                throw new Win32Exception(infoErr, $"GetFileInformationByHandle failed with Win32 error {infoErr}.");
            }

            isReparsePoint = (info.FileAttributes & FileAttributeReparsePoint) != 0;
            fileLengthBytes = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            win32Error = 0;
            stream = new FileStream(handle, FileAccess.Read);
            return true;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public static FileStream OpenReadBackupSemanticsOrThrow(
        string filePath,
        bool disallowReparsePoint,
        bool denyConcurrentWriters,
        out long fileLengthBytes)
    {
        if (!TryOpenReadBackupSemantics(
                filePath,
                denyConcurrentWriters,
                out FileStream? stream,
                out bool isReparse,
                out fileLengthBytes,
                out int err) || stream is null)
        {
            throw new FileNotFoundException($"File not found (Win32 error {err}): '{filePath}'.", filePath);
        }

        if (disallowReparsePoint && isReparse)
        {
            stream.Dispose();
            throw new IOException($"Refusing to open reparse point '{Path.GetFileName(filePath)}'.");
        }

        return stream;
    }

    public static void CopyFileReadBackupSemantics(string sourcePath, string destinationPath, bool overwrite = true)
    {
        using FileStream src = OpenReadBackupSemanticsOrThrow(
            sourcePath,
            disallowReparsePoint: true,
            denyConcurrentWriters: false,
            out _);

        string? dstDir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(dstDir))
        {
            Directory.CreateDirectory(dstDir);
        }

        using var dst = new FileStream(
            destinationPath,
            overwrite ? FileMode.Create : FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024);

        src.CopyTo(dst, 128 * 1024);
        dst.Flush(flushToDisk: true);
    }

    public static bool FileExistsBackupSemantics(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        try
        {
            if (!TryOpenReadBackupSemantics(
                    filePath,
                    denyConcurrentWriters: false,
                    out FileStream? stream,
                    out bool isReparsePoint,
                    out _,
                    out _))
            {
                return false;
            }

            using (stream)
            {
                return !isReparsePoint;
            }
        }
        catch
        {
            return File.Exists(filePath);
        }
    }

    public static long? TryGetNonZeroFileLengthBackupSemantics(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            if (!TryOpenReadBackupSemantics(
                    filePath,
                    denyConcurrentWriters: false,
                    out FileStream? stream,
                    out bool isReparsePoint,
                    out long lengthBytes,
                    out _))
            {
                return null;
            }

            using (stream)
            {
                return !isReparsePoint && lengthBytes > 0 ? lengthBytes : null;
            }
        }
        catch
        {
            try
            {
                var fi = new FileInfo(filePath);
                return fi.Exists && (fi.Attributes & FileAttributes.ReparsePoint) == 0 && fi.Length > 0 ? fi.Length : null;
            }
            catch
            {
                return null;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);
}
