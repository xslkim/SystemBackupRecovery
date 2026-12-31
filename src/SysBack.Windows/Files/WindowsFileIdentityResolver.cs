using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Devices;

namespace SysBack.Windows.Files;

/// <summary>底层句柄解析后端接口，便于单元测试在完全不访问真盘的情况下验证所有边界条件。</summary>
public interface IFileIdentityBackend
{
    SafeFileHandle OpenReadHandle(string path, bool openReparsePoint);

    FileIdentityInfo ResolveFromHandle(SafeFileHandle handle);
}

/// <summary>
/// 文件身份与卷区间解析器（PLAN.md §3.3 第 1 项、§5.1 第 3 项、§5.5 第 1 项；TASKS.md T12）。
/// </summary>
public sealed class WindowsFileIdentityResolver
{
    private readonly IFileIdentityBackend _backend;

    public WindowsFileIdentityResolver()
        : this(new Win32FileIdentityBackend())
    {
    }

    public WindowsFileIdentityResolver(IFileIdentityBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    public FileIdentityInfo ResolveFromHandle(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.IsInvalid || handle.IsClosed)
        {
            throw new ArgumentException("File handle is invalid or closed.", nameof(handle));
        }

        return _backend.ResolveFromHandle(handle);
    }

    /// <summary>
    /// 以只读共享（<c>FILE_SHARE_READ</c>，阻止其他进程修改或删除）打开文件并解析其真实位置与物理盘区间。
    /// 若检测为网络路径、跨盘卷或被禁止的重解析点，则立即关闭句柄并抛出对应 <see cref="SysBackException"/>。
    /// </summary>
    public LockedFileIdentity OpenReadAndResolve(
        string path,
        bool disallowReparsePoint = false,
        bool rejectSpannedOrUnmappedVolume = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("File path cannot be empty.", nameof(path));
        }

        SafeFileHandle handle = _backend.OpenReadHandle(path, openReparsePoint: disallowReparsePoint);
        try
        {
            FileIdentityInfo info = _backend.ResolveFromHandle(handle);

            if (disallowReparsePoint && info.IsReparsePoint)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    Phase = OperationPhase.Verified,
                    Detail = "Target path is a reparse point, symlink, or junction.",
                });
            }

            if (info.IsRemoteOrNetwork)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    Phase = OperationPhase.Verified,
                    Detail = "Network or remote paths are not supported in SysBack v1.",
                });
            }

            if (rejectSpannedOrUnmappedVolume && (info.DiskExtents.Count == 0 || info.IsSpannedAcrossDisks))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.UnsupportedFile,
                    Phase = OperationPhase.Verified,
                    Detail = "Volume has unmapped or cross-disk spanned extents.",
                });
            }

            return new LockedFileIdentity(handle, info);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}

internal sealed class Win32FileIdentityBackend : IFileIdentityBackend
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;

    private const uint VolumeNameDos = 0x0;
    private const uint VolumeNameGuid = 0x1;
    private const int FileIdInfoClass = 18;
    private const uint DriveRemote = 4;

    public SafeFileHandle OpenReadHandle(string path, bool openReparsePoint)
    {
        uint flags = FileFlagBackupSemantics | FileFlagSequentialScan | (openReparsePoint ? FileFlagOpenReparsePoint : 0u);
        SafeFileHandle handle = CreateFileW(path, GenericRead, FileShareRead, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                NativeErrorCode = err,
                Phase = OperationPhase.Verified,
                Detail = $"Unable to open file handle (Win32 error {err}).",
            });
        }

        return handle;
    }

    public FileIdentityInfo ResolveFromHandle(SafeFileHandle handle)
    {
        string finalDosPath = GetFinalPath(handle, VolumeNameDos);
        string finalGuidPath = GetFinalPath(handle, VolumeNameGuid);
        string volumeRoot = ExtractVolumeGuidRoot(finalGuidPath);
        Guid? volumeGuid = Win32StorageProbe.TryParseVolumeGuidFromPath(volumeRoot);

        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation basicInfo))
        {
            int err = Marshal.GetLastWin32Error();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                NativeErrorCode = err,
                Phase = OperationPhase.Verified,
                Detail = $"GetFileInformationByHandle failed (Win32 error {err}).",
            });
        }

        ulong volumeSerial = basicInfo.VolumeSerialNumber;
        ulong fileIdLow = ((ulong)basicInfo.FileIndexHigh << 32) | basicInfo.FileIndexLow;
        ulong fileIdHigh = 0UL;

        byte[] idBuf = new byte[24];
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, idBuf, (uint)idBuf.Length))
        {
            volumeSerial = BitConverter.ToUInt64(idBuf, 0);
            fileIdLow = BitConverter.ToUInt64(idBuf, 8);
            fileIdHigh = BitConverter.ToUInt64(idBuf, 16);
        }

        long sizeBytes = ((long)basicInfo.FileSizeHigh << 32) | basicInfo.FileSizeLow;
        var attributes = (FileAttributes)basicInfo.FileAttributes;

        bool isRemote = finalDosPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(volumeRoot) && GetDriveTypeW(volumeRoot) == DriveRemote);

        IReadOnlyList<VolumeDiskExtent> extents = !isRemote && !string.IsNullOrEmpty(volumeRoot)
            ? Win32StorageProbe.QueryVolumeExtents(volumeRoot)
            : [];

        return new FileIdentityInfo
        {
            FinalDosPath = finalDosPath,
            FinalVolumeGuidPath = finalGuidPath,
            VolumeGuidRootPath = volumeRoot,
            VolumeGuid = volumeGuid,
            VolumeSerialNumber = volumeSerial,
            FileIdLow = fileIdLow,
            FileIdHigh = fileIdHigh,
            FileSizeBytes = sizeBytes,
            Attributes = attributes,
            IsRemoteOrNetwork = isRemote,
            DiskExtents = extents,
        };
    }

    private static string GetFinalPath(SafeFileHandle handle, uint flags)
    {
        var sb = new StringBuilder(512);
        uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, flags);
        if (len >= sb.Capacity)
        {
            sb = new StringBuilder((int)len + 2);
            len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, flags);
        }

        if (len == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                NativeErrorCode = err,
                Phase = OperationPhase.Verified,
                Detail = $"GetFinalPathNameByHandleW failed (Win32 error {err}).",
            });
        }

        return sb.ToString();
    }

    private static string ExtractVolumeGuidRoot(string finalVolumeGuidPath)
    {
        const string Prefix = @"\\?\Volume{";
        if (!finalVolumeGuidPath.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        int closeBrace = finalVolumeGuidPath.IndexOf('}', Prefix.Length);
        if (closeBrace < 0)
        {
            return string.Empty;
        }

        return finalVolumeGuidPath[..(closeBrace + 1)] + @"\";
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        [Out] byte[] lpFileInformation,
        uint dwBufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);
}
