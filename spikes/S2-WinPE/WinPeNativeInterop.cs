using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace S2WinPeProbe;

internal static class WinPeNativeInterop
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x00000001;
    public const uint FILE_SHARE_WRITE = 0x00000002;
    public const uint CREATE_ALWAYS = 2;
    public const uint OPEN_EXISTING = 3;

    public const uint WIM_COMPRESS_LZX = 2;
    public const uint WIM_FLAG_VERIFY = 0x00000002;
    public const uint WIM_FLAG_NO_RP_FIX = 0x00000100;

    public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetFirmwareEnvironmentVariableW(
        string lpName,
        string lpGuid,
        byte[] pBuffer,
        uint nSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolumeW(StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolumeW(IntPtr hFindVolume, StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName,
        char[] lpszVolumePathNames,
        uint cchBufferLength,
        out uint lpcchReturnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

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

    public static bool TryEnablePrivilege(string privilegeName)
    {
        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        const uint TOKEN_QUERY = 0x0008;
        const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        const int ERROR_NOT_ALL_ASSIGNED = 1300;

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out SafeAccessTokenHandle token))
        {
            return false;
        }

        using (token)
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid))
            {
                return false;
            }

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };

            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
            {
                return false;
            }

            return Marshal.GetLastWin32Error() != ERROR_NOT_ALL_ASSIGNED;
        }
    }

    public static List<VolumeRawEntry> EnumerateAllVolumesWin32()
    {
        var list = new List<VolumeRawEntry>();
        var sb = new StringBuilder(512);
        IntPtr findHandle = FindFirstVolumeW(sb, (uint)sb.Capacity);
        if (findHandle == new IntPtr(-1) || findHandle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "FindFirstVolumeW failed.");
        }

        try
        {
            do
            {
                string volumeGuidPath = sb.ToString(); // ends with '\'
                uint driveType = GetDriveTypeW(volumeGuidPath);
                string[] mountPoints = GetMountPoints(volumeGuidPath);
                uint[] diskNumbers = QueryVolumeDiskNumbers(volumeGuidPath);
                list.Add(new VolumeRawEntry(volumeGuidPath, driveType, mountPoints, diskNumbers));
                sb.Clear();
            }
            while (FindNextVolumeW(findHandle, sb, (uint)sb.Capacity));
        }
        finally
        {
            FindVolumeClose(findHandle);
        }

        return list;
    }

    private static string[] GetMountPoints(string volumeGuidPath)
    {
        char[] buf = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(volumeGuidPath, buf, (uint)buf.Length, out uint retLen) || retLen == 0)
        {
            return [];
        }

        var results = new List<string>();
        int start = 0;
        for (int i = 0; i < retLen; i++)
        {
            if (buf[i] == '\0')
            {
                if (i > start)
                {
                    results.Add(new string(buf, start, i - start));
                }

                start = i + 1;
            }
        }

        return results.ToArray();
    }

    private static uint[] QueryVolumeDiskNumbers(string volumeGuidPathWithSlash)
    {
        string devicePath = volumeGuidPathWithSlash.TrimEnd('\\');
        using SafeFileHandle handle = CreateFileW(
            devicePath,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return [];
        }

        byte[] outBuf = new byte[256];
        if (!DeviceIoControl(handle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, outBuf, outBuf.Length, out int returned, IntPtr.Zero) ||
            returned < 8)
        {
            return [];
        }

        uint count = BitConverter.ToUInt32(outBuf, 0);
        var disks = new List<uint>();
        int offset = 8;
        for (int i = 0; i < count && offset + 24 <= returned; i++)
        {
            disks.Add(BitConverter.ToUInt32(outBuf, offset));
            offset += 24;
        }

        return disks.ToArray();
    }
}

internal sealed record VolumeRawEntry(
    string VolumeGuidPath,
    uint DriveType,
    string[] MountPoints,
    uint[] DiskNumbers);
