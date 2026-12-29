using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace S1VssWimProbe;

internal static class NativeInterop
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_READ_EA = 0x00000008;
    public const uint FILE_WRITE_EA = 0x00000010;
    public const uint FILE_READ_ATTRIBUTES = 0x00000080;
    public const uint FILE_WRITE_ATTRIBUTES = 0x00000100;
    public const uint READ_CONTROL = 0x00020000;
    public const uint ACCESS_SYSTEM_SECURITY = 0x01000000;

    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint FILE_SHARE_DELETE = 0x00000004;

    public const uint CREATE_NEW = 1;
    public const uint CREATE_ALWAYS = 2;
    public const uint OPEN_EXISTING = 3;

    public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    public const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    public const uint FILE_ATTRIBUTE_COMPRESSED = 0x00000800;
    public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    public const uint WIM_GENERIC_READ = GENERIC_READ;
    public const uint WIM_GENERIC_WRITE = GENERIC_WRITE;
    public const uint WIM_CREATE_ALWAYS = CREATE_ALWAYS;
    public const uint WIM_OPEN_EXISTING = OPEN_EXISTING;
    public const uint WIM_COMPRESS_LZX = 2;

    public const uint WIM_FLAG_VERIFY = 0x00000002;
    public const uint WIM_FLAG_NO_RP_FIX = 0x00000100;
    public const uint WIM_FLAG_APPLY_COMPACT = 0x00004000;
    public const uint WIM_FLAG_SUPPORT_EA = 0x00008000;

    public const uint WIM_MSG = 0x8000 + 0x1476;
    public const uint WIM_MSG_PROGRESS = WIM_MSG + 2;
    public const uint WIM_MSG_PROCESS = WIM_MSG + 3;
    public const uint WIM_MSG_SETPOS = WIM_MSG + 6;
    public const uint WIM_MSG_ERROR = WIM_MSG + 9;
    public const uint WIM_MSG_WARNING = WIM_MSG + 15;

    public const uint WIM_MSG_SUCCESS = 0;
    public const uint WIM_MSG_ABORT_IMAGE = 0xFFFFFFFF;
    public const uint INVALID_CALLBACK_VALUE = 0xFFFFFFFF;

    public const uint FSCTL_SET_COMPRESSION = 0x0009C040;
    public const uint FSCTL_SET_SPARSE = 0x000900C4;
    public const uint FSCTL_SET_ZERO_DATA = 0x000980C8;
    public const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    public const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
    public const uint FSCTL_DELETE_REPARSE_POINT = 0x000900AC;
    public const uint FSCTL_GET_EXTERNAL_BACKING = 0x00090310;

    public const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    public const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;

    public const ushort COMPRESSION_FORMAT_DEFAULT = 1;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate uint WimMessageCallback(uint messageId, IntPtr wParam, IntPtr lParam, IntPtr userData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct S1VssSnapshotResult
    {
        public int HResult;
        public int FailedStage;
        public Guid SnapshotSetId;
        public Guid SnapshotId;
        public uint TotalWriters;
        public uint FailedWriters;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string DeviceObject;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string StageName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string FirstFailedWriter;
        public int FirstWriterFailureHr;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct S1VssCompleteResult
    {
        public int BackupCompleteHr;
        public int GatherStatusHr;
        public int DeleteSnapshotHr;
        public int DeletedCount;
        public uint TotalWriters;
        public uint FailedWriters;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string FirstFailedWriter;
        public int FirstWriterFailureHr;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WIM_INFO
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string WimPath;
        public Guid Guid;
        public uint ImageCount;
        public uint CompressionType;
        public ushort PartNumber;
        public ushort TotalParts;
        public uint BootIndex;
        public uint WimAttributes;
        public uint WimFlagsAndAttr;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FILE_ZERO_DATA_INFORMATION
    {
        public long FileOffset;
        public long BeyondFinalZero;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BY_HANDLE_FILE_INFORMATION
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

    [StructLayout(LayoutKind.Sequential)]
    public struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_STATUS_BLOCK
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("S1VssHelper.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int S1VssCreateCopySnapshot(
        string volumeRoot,
        out IntPtr outSession,
        out S1VssSnapshotResult outResult);

    [DllImport("S1VssHelper.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int S1VssCompleteAndRelease(
        IntPtr session,
        [MarshalAs(UnmanagedType.Bool)] bool callBackupComplete,
        [MarshalAs(UnmanagedType.Bool)] bool deleteSnapshotExplicitly,
        out S1VssCompleteResult outResult);

    [DllImport("S1VssHelper.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    public static extern int S1VssCountVolumeSnapshots(
        string volumeRoot,
        out uint outCount);

    // Explicitly load system wimgapi.dll via NativeLibrary in Program.Main before calling these P/Invokes.
    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WIMCreateFile(
        string wimPath,
        uint desiredAccess,
        uint creationDisposition,
        uint flagsAndAttributes,
        uint compressionType,
        out uint creationResult);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WIMCloseHandle(IntPtr hObject);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WIMSetTemporaryPath(IntPtr hWim, string tempPath);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WIMCaptureImage(IntPtr hWim, string path, uint captureFlags);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    public static extern IntPtr WIMLoadImage(IntPtr hWim, uint imageIndex);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WIMApplyImage(IntPtr hImage, string path, uint applyFlags);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    public static extern uint WIMGetImageCount(IntPtr hWim);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WIMGetAttributes(IntPtr hWim, out WIM_INFO wimInfo, uint cbWimInfo);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    public static extern uint WIMRegisterMessageCallback(IntPtr hWim, WimMessageCallback callback, IntPtr userData);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WIMUnregisterMessageCallback(IntPtr hWim, WimMessageCallback callback);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateSymbolicLinkW(string lpSymlinkFileName, string lpTargetFileName, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandleEx(
        SafeFileHandle hFile,
        int fileInformationClass,
        out FILE_ID_INFO lpFileInformation,
        uint dwBufferSize);

    [DllImport("ntdll.dll")]
    public static extern int NtSetEaFile(
        SafeFileHandle fileHandle,
        out IO_STATUS_BLOCK ioStatusBlock,
        byte[] buffer,
        uint length);

    [DllImport("ntdll.dll")]
    public static extern int NtQueryEaFile(
        SafeFileHandle fileHandle,
        out IO_STATUS_BLOCK ioStatusBlock,
        byte[] buffer,
        uint length,
        [MarshalAs(UnmanagedType.U1)] bool returnSingleEntry,
        IntPtr eaList,
        uint eaListLength,
        IntPtr eaIndex,
        [MarshalAs(UnmanagedType.U1)] bool restartScan);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        SafeAccessTokenHandle tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor,
        uint requestedStringSDRevision,
        uint securityInformation,
        out IntPtr stringSecurityDescriptor,
        out uint stringSecurityDescriptorLen);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SetNamedSecurityInfoW(
        string pObjectName,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out IntPtr pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out IntPtr pSacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static void EnableRequiredPrivileges(params string[] privilegeNames)
    {
        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        const uint TOKEN_QUERY = 0x0008;
        const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        const int ERROR_NOT_ALL_ASSIGNED = 1300;

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out SafeAccessTokenHandle token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "OpenProcessToken failed.");
        }

        using (token)
        {
            foreach (string name in privilegeNames)
            {
                if (!LookupPrivilegeValueW(null, name, out LUID luid))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"LookupPrivilegeValueW({name}) failed.");
                }

                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SE_PRIVILEGE_ENABLED
                };

                if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"AdjustTokenPrivileges({name}) failed.");
                }

                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_NOT_ALL_ASSIGNED)
                {
                    throw new Win32Exception(err, $"Privilege {name} is not held by current process token.");
                }
            }
        }
    }

    public static string ReadSddl(string path, bool includeSacl)
    {
        const int SE_FILE_OBJECT = 1;
        const uint OWNER_SECURITY_INFORMATION = 0x00000001;
        const uint GROUP_SECURITY_INFORMATION = 0x00000002;
        const uint DACL_SECURITY_INFORMATION = 0x00000004;
        const uint SACL_SECURITY_INFORMATION = 0x00000008;

        uint flags = OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
        if (includeSacl)
        {
            flags |= SACL_SECURITY_INFORMATION;
        }

        uint err = GetNamedSecurityInfoW(
            path,
            SE_FILE_OBJECT,
            flags,
            out _,
            out _,
            out _,
            out _,
            out IntPtr pSd);
        if (err != 0)
        {
            throw new Win32Exception((int)err, $"GetNamedSecurityInfoW failed on {path}.");
        }

        try
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(pSd, 1, flags, out IntPtr pStr, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ConvertSecurityDescriptorToStringSecurityDescriptorW failed.");
            }

            try
            {
                return Marshal.PtrToStringUni(pStr) ?? string.Empty;
            }
            finally
            {
                LocalFree(pStr);
            }
        }
        finally
        {
            LocalFree(pSd);
        }
    }

    public static void ApplySddlDaclAndSacl(string path, string sddl)
    {
        const int SE_FILE_OBJECT = 1;
        const uint DACL_SECURITY_INFORMATION = 0x00000004;
        const uint SACL_SECURITY_INFORMATION = 0x00000008;
        const uint PROTECTED_DACL_SECURITY_INFORMATION = 0x80000000;
        const uint PROTECTED_SACL_SECURITY_INFORMATION = 0x40000000;

        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr pSd, out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ConvertStringSecurityDescriptorToSecurityDescriptorW failed.");
        }

        try
        {
            GetSecurityDescriptorDacl(pSd, out bool hasDacl, out IntPtr pDacl, out _);
            GetSecurityDescriptorSacl(pSd, out bool hasSacl, out IntPtr pSacl, out _);

            uint flags = 0;
            if (hasDacl)
            {
                flags |= DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION;
            }

            if (hasSacl)
            {
                flags |= SACL_SECURITY_INFORMATION | PROTECTED_SACL_SECURITY_INFORMATION;
            }

            uint err = SetNamedSecurityInfoW(path, SE_FILE_OBJECT, flags, IntPtr.Zero, IntPtr.Zero, pDacl, pSacl);
            if (err != 0)
            {
                throw new Win32Exception((int)err, $"SetNamedSecurityInfoW failed on {path}.");
            }
        }
        finally
        {
            LocalFree(pSd);
        }
    }

    public static void CreateNtfsJunction(string junctionDirectory, string substituteName, string printName)
    {
        Directory.CreateDirectory(junctionDirectory);
        byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
        byte[] printBytes = Encoding.Unicode.GetBytes(printName);

        ushort subOffset = 0;
        ushort subLen = (ushort)subBytes.Length;
        ushort printOffset = (ushort)(subLen + 2);
        ushort printLen = (ushort)printBytes.Length;
        int pathBufferLen = subLen + 2 + printLen + 2;
        ushort reparseDataLen = (ushort)(8 + pathBufferLen);

        byte[] buffer = new byte[8 + reparseDataLen];
        BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buffer, 0);
        BitConverter.GetBytes(reparseDataLen).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 6);
        BitConverter.GetBytes(subOffset).CopyTo(buffer, 8);
        BitConverter.GetBytes(subLen).CopyTo(buffer, 10);
        BitConverter.GetBytes(printOffset).CopyTo(buffer, 12);
        BitConverter.GetBytes(printLen).CopyTo(buffer, 14);
        Array.Copy(subBytes, 0, buffer, 16 + subOffset, subLen);
        Array.Copy(printBytes, 0, buffer, 16 + printOffset, printLen);

        using SafeFileHandle handle = CreateFileW(
            junctionDirectory,
            GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Open junction dir failed: {junctionDirectory}");
        }

        if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, buffer.Length, null, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"FSCTL_SET_REPARSE_POINT failed on {junctionDirectory}");
        }
    }

    public static void RemoveNtfsReparsePointOrDirectory(string path)
    {
        uint attrs = GetFileAttributesW(path);
        if (attrs == 0xFFFFFFFF)
        {
            return;
        }

        if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            Directory.Delete(path, recursive: false);
        }
    }

    public static ReparseObservation InspectReparsePointNoFollow(string path)
    {
        uint attrs = GetFileAttributesW(path);
        if (attrs == 0xFFFFFFFF)
        {
            return new ReparseObservation(false, false, 0, string.Empty, string.Empty, 0, Marshal.GetLastWin32Error());
        }

        bool isReparse = (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        if (!isReparse)
        {
            return new ReparseObservation(true, false, 0, string.Empty, string.Empty, 0, 0);
        }

        using SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return new ReparseObservation(true, true, 0, string.Empty, string.Empty, 0, Marshal.GetLastWin32Error());
        }

        byte[] outBuf = new byte[16384];
        if (!DeviceIoControl(handle, FSCTL_GET_REPARSE_POINT, null, 0, outBuf, outBuf.Length, out int returned, IntPtr.Zero))
        {
            return new ReparseObservation(true, true, 0, string.Empty, string.Empty, 0, Marshal.GetLastWin32Error());
        }

        if (returned < 8)
        {
            return new ReparseObservation(true, true, 0, string.Empty, string.Empty, 0, -1);
        }

        uint tag = BitConverter.ToUInt32(outBuf, 0);
        if (tag == IO_REPARSE_TAG_MOUNT_POINT && returned >= 16)
        {
            ushort subOff = BitConverter.ToUInt16(outBuf, 8);
            ushort subLen = BitConverter.ToUInt16(outBuf, 10);
            ushort printOff = BitConverter.ToUInt16(outBuf, 12);
            ushort printLen = BitConverter.ToUInt16(outBuf, 14);
            string sub = Encoding.Unicode.GetString(outBuf, 16 + subOff, subLen);
            string prn = Encoding.Unicode.GetString(outBuf, 16 + printOff, printLen);
            return new ReparseObservation(true, true, tag, sub, prn, 0, 0);
        }

        if (tag == IO_REPARSE_TAG_SYMLINK && returned >= 20)
        {
            ushort subOff = BitConverter.ToUInt16(outBuf, 8);
            ushort subLen = BitConverter.ToUInt16(outBuf, 10);
            ushort printOff = BitConverter.ToUInt16(outBuf, 12);
            ushort printLen = BitConverter.ToUInt16(outBuf, 14);
            uint symFlags = BitConverter.ToUInt32(outBuf, 16);
            string sub = Encoding.Unicode.GetString(outBuf, 20 + subOff, subLen);
            string prn = Encoding.Unicode.GetString(outBuf, 20 + printOff, printLen);
            return new ReparseObservation(true, true, tag, sub, prn, symFlags, 0);
        }

        return new ReparseObservation(true, true, tag, string.Empty, string.Empty, 0, 0);
    }

    public static void SetExtendedAttributes(string path, IReadOnlyList<(string Name, byte[] Value)> attributes)
    {
        int totalLen = 0;
        for (int i = 0; i < attributes.Count; i++)
        {
            int nameLen = Encoding.ASCII.GetByteCount(attributes[i].Name);
            int entryLen = 8 + nameLen + 1 + attributes[i].Value.Length;
            if (i < attributes.Count - 1)
            {
                entryLen = (entryLen + 3) & ~3;
            }

            totalLen += entryLen;
        }

        byte[] buffer = new byte[totalLen];
        int offset = 0;
        for (int i = 0; i < attributes.Count; i++)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes(attributes[i].Name);
            byte[] valBytes = attributes[i].Value;
            int rawLen = 8 + nameBytes.Length + 1 + valBytes.Length;
            int alignedLen = (i < attributes.Count - 1) ? ((rawLen + 3) & ~3) : 0;

            BitConverter.GetBytes((uint)alignedLen).CopyTo(buffer, offset);
            buffer[offset + 4] = 0;
            buffer[offset + 5] = (byte)nameBytes.Length;
            BitConverter.GetBytes((ushort)valBytes.Length).CopyTo(buffer, offset + 6);
            Array.Copy(nameBytes, 0, buffer, offset + 8, nameBytes.Length);
            buffer[offset + 8 + nameBytes.Length] = 0;
            Array.Copy(valBytes, 0, buffer, offset + 8 + nameBytes.Length + 1, valBytes.Length);

            offset += (i < attributes.Count - 1) ? alignedLen : rawLen;
        }

        using SafeFileHandle handle = CreateFileW(
            path,
            FILE_WRITE_EA | FILE_READ_EA,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFileW(FILE_WRITE_EA) failed on {path}");
        }

        int status = NtSetEaFile(handle, out _, buffer, (uint)buffer.Length);
        if (status != 0)
        {
            throw new InvalidOperationException($"NtSetEaFile failed with NTSTATUS 0x{status:X8}.");
        }
    }

    public static Dictionary<string, string> QueryExtendedAttributesHex(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_EA,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFileW(FILE_READ_EA) failed on {path}");
        }

        byte[] buffer = new byte[16384];
        int status = NtQueryEaFile(handle, out IO_STATUS_BLOCK iosb, buffer, (uint)buffer.Length, false, IntPtr.Zero, 0, IntPtr.Zero, true);
        const int STATUS_NO_EAS_ON_FILE = unchecked((int)0xC0000052);
        const int STATUS_NO_MORE_EAS = unchecked((int)0x80000012);
        if (status == STATUS_NO_EAS_ON_FILE || status == STATUS_NO_MORE_EAS || iosb.Information == IntPtr.Zero)
        {
            return result;
        }

        if (status != 0)
        {
            throw new InvalidOperationException($"NtQueryEaFile failed with NTSTATUS 0x{status:X8}.");
        }

        int bytesReturned = (int)iosb.Information;
        int offset = 0;
        while (offset + 8 < bytesReturned)
        {
            uint nextOffset = BitConverter.ToUInt32(buffer, offset);
            byte nameLen = buffer[offset + 5];
            ushort valLen = BitConverter.ToUInt16(buffer, offset + 6);

            string name = Encoding.ASCII.GetString(buffer, offset + 8, nameLen);
            string hexVal = Convert.ToHexString(buffer, offset + 8 + nameLen + 1, valLen);
            result[name] = hexVal;

            if (nextOffset == 0)
            {
                break;
            }

            offset += (int)nextOffset;
        }

        return result;
    }

    public static (uint LinkCount, string FileIdHex) QueryLinkCountAndFileId(string path)
    {
        using SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Open failed on {path}");
        }

        if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION basic))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetFileInformationByHandle failed.");
        }

        const int FileIdInfoClass = 18;
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out FILE_ID_INFO idInfo, (uint)Marshal.SizeOf<FILE_ID_INFO>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetFileInformationByHandleEx(FileIdInfo) failed.");
        }

        return (basic.NumberOfLinks, $"{idInfo.FileIdHigh:X16}{idInfo.FileIdLow:X16}");
    }

    public static long QueryAllocatedSizeOnDisk(string path)
    {
        uint low = GetCompressedFileSizeW(path, out uint high);
        int err = Marshal.GetLastWin32Error();
        if (low == 0xFFFFFFFF && err != 0)
        {
            throw new Win32Exception(err, $"GetCompressedFileSizeW failed on {path}");
        }

        return ((long)high << 32) | low;
    }

    public static (bool IsWofBacked, uint Provider, uint Algorithm) QueryWofExternalBacking(string path)
    {
        using SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return (false, 0, 0);
        }

        byte[] outBuf = new byte[32];
        if (!DeviceIoControl(handle, FSCTL_GET_EXTERNAL_BACKING, null, 0, outBuf, outBuf.Length, out int returned, IntPtr.Zero) ||
            returned < 12)
        {
            return (false, 0, 0);
        }

        uint version = BitConverter.ToUInt32(outBuf, 0);
        uint provider = BitConverter.ToUInt32(outBuf, 4);
        uint alg = returned >= 16 ? BitConverter.ToUInt32(outBuf, 12) : 0;
        _ = version;
        return (true, provider, alg);
    }
}

internal sealed record ReparseObservation(
    bool Exists,
    bool IsReparsePoint,
    uint ReparseTag,
    string SubstituteName,
    string PrintName,
    uint SymlinkFlags,
    int Win32Error);
