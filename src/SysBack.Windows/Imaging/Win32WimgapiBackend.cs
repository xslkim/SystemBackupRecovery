using System.Runtime.InteropServices;

namespace SysBack.Windows.Imaging;

/// <summary>
/// 按系统目录绝对路径加载 <c>wimgapi.dll</c> 的原生封装（PLAN.md §3.6）。
/// 防止相对路径搜索导致 DLL 劫持。
/// </summary>
public sealed class Win32WimgapiBackend : IWimgapiBackend
{
    private static readonly Lazy<IntPtr> SystemWimgapiModule = new(LoadSystemWimgapi, LazyThreadSafetyMode.ExecutionAndPublication);

    public Win32WimgapiBackend()
    {
        _ = SystemWimgapiModule.Value;
    }

    private static IntPtr LoadSystemWimgapi()
    {
        string sysDir = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(sysDir) || !Path.IsPathFullyQualified(sysDir))
        {
            throw new InvalidOperationException("Cannot resolve fully qualified system directory for wimgapi.dll.");
        }

        string fullPath = Path.Combine(sysDir, "wimgapi.dll");
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("System wimgapi.dll was not found.", fullPath);
        }

        return NativeLibrary.Load(fullPath);
    }

    public IntPtr CreateFile(
        string wimPath,
        uint desiredAccess,
        uint creationDisposition,
        uint flagsAndAttributes,
        uint compressionType,
        out uint creationResult,
        out int lastWin32Error)
    {
        IntPtr handle = WIMCreateFile(
            wimPath,
            desiredAccess,
            creationDisposition,
            flagsAndAttributes,
            compressionType,
            out creationResult);
        lastWin32Error = handle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        return handle;
    }

    public bool CloseHandle(IntPtr handle) =>
        handle == IntPtr.Zero || WIMCloseHandle(handle);

    public bool SetTemporaryPath(IntPtr wimHandle, string temporaryPath, out int lastWin32Error)
    {
        bool ok = WIMSetTemporaryPath(wimHandle, temporaryPath);
        lastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public uint RegisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback, out int lastWin32Error)
    {
        uint idx = WIMRegisterMessageCallback(wimHandle, callback, IntPtr.Zero);
        lastWin32Error = idx == WimgapiConstants.InvalidCallbackValue ? Marshal.GetLastWin32Error() : 0;
        return idx;
    }

    public bool UnregisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback) =>
        WIMUnregisterMessageCallback(wimHandle, callback);

    public IntPtr CaptureImage(IntPtr wimHandle, string sourcePath, uint captureFlags, out int lastWin32Error)
    {
        IntPtr hImage = WIMCaptureImage(wimHandle, sourcePath, captureFlags);
        lastWin32Error = hImage == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        return hImage;
    }

    public IntPtr LoadImage(IntPtr wimHandle, uint imageIndex, out int lastWin32Error)
    {
        IntPtr hImage = WIMLoadImage(wimHandle, imageIndex);
        lastWin32Error = hImage == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        return hImage;
    }

    public bool ApplyImage(IntPtr imageHandle, string targetPath, uint applyFlags, out int lastWin32Error)
    {
        bool ok = WIMApplyImage(imageHandle, targetPath, applyFlags);
        lastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public uint GetImageCount(IntPtr wimHandle) => WIMGetImageCount(wimHandle);

    public bool GetAttributes(IntPtr wimHandle, out WimgapiRawInfo info, out int lastWin32Error)
    {
        bool ok = WIMGetAttributes(wimHandle, out info, (uint)Marshal.SizeOf<WimgapiRawInfo>());
        lastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public bool GetImageInformation(IntPtr handle, out byte[] xmlBytes, out int lastWin32Error)
    {
        if (!WIMGetImageInformation(handle, out IntPtr pvXml, out uint cbXml))
        {
            xmlBytes = [];
            lastWin32Error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            xmlBytes = new byte[cbXml];
            if (cbXml > 0 && pvXml != IntPtr.Zero)
            {
                Marshal.Copy(pvXml, xmlBytes, 0, checked((int)cbXml));
            }

            lastWin32Error = 0;
            return true;
        }
        finally
        {
            if (pvXml != IntPtr.Zero)
            {
                LocalFree(pvXml);
            }
        }
    }

    public bool SetImageInformation(IntPtr imageHandle, byte[] xmlBytesWithUtf16Bom, out int lastWin32Error)
    {
        bool ok = WIMSetImageInformation(imageHandle, xmlBytesWithUtf16Bom, (uint)xmlBytesWithUtf16Bom.Length);
        lastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WIMCreateFile(
        string pszWimPath,
        uint dwDesiredAccess,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        uint dwCompressionType,
        out uint pdwCreationResult);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMCloseHandle(IntPtr hObject);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSetTemporaryPath(IntPtr hWim, string pszPath);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern uint WIMRegisterMessageCallback(IntPtr hWim, WimgapiMessageProc fpMessageProc, IntPtr pvUserData);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMUnregisterMessageCallback(IntPtr hWim, WimgapiMessageProc fpMessageProc);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WIMCaptureImage(IntPtr hWim, string pszPath, uint dwCaptureFlags);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern IntPtr WIMLoadImage(IntPtr hWim, uint dwImageIndex);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMApplyImage(IntPtr hImage, string pszPath, uint dwApplyFlags);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern uint WIMGetImageCount(IntPtr hWim);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMGetAttributes(IntPtr hWim, out WimgapiRawInfo pWimInfo, uint cbWimInfo);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMGetImageInformation(IntPtr hImage, out IntPtr ppvImageInfo, out uint pcbImageInfo);

    [DllImport("wimgapi.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSetImageInformation(IntPtr hImage, byte[] pvImageInfo, uint cbImageInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
