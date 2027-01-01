using System.Runtime.InteropServices;

namespace SysBack.Windows.Imaging;

[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public delegate uint WimgapiMessageProc(uint messageId, IntPtr wParam, IntPtr lParam, IntPtr userData);

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct WimgapiRawInfo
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

public interface IPrivilegeEnabler
{
    void EnablePrivileges(IReadOnlyList<string> privilegeNames);
}

public interface IWimgapiBackend
{
    IntPtr CreateFile(
        string wimPath,
        uint desiredAccess,
        uint creationDisposition,
        uint flagsAndAttributes,
        uint compressionType,
        out uint creationResult,
        out int lastWin32Error);

    bool CloseHandle(IntPtr handle);

    bool SetTemporaryPath(IntPtr wimHandle, string temporaryPath, out int lastWin32Error);

    uint RegisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback, out int lastWin32Error);

    bool UnregisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback);

    IntPtr CaptureImage(IntPtr wimHandle, string sourcePath, uint captureFlags, out int lastWin32Error);

    IntPtr LoadImage(IntPtr wimHandle, uint imageIndex, out int lastWin32Error);

    bool ApplyImage(IntPtr imageHandle, string targetPath, uint applyFlags, out int lastWin32Error);

    uint GetImageCount(IntPtr wimHandle);

    bool GetAttributes(IntPtr wimHandle, out WimgapiRawInfo info, out int lastWin32Error);

    bool GetImageInformation(IntPtr handle, out byte[] xmlBytes, out int lastWin32Error);

    bool SetImageInformation(IntPtr imageHandle, byte[] xmlBytesWithUtf16Bom, out int lastWin32Error);
}

public static class WimgapiConstants
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;

    public const uint CreateNew = 1;
    public const uint OpenExisting = 3;

    public const uint CompressNone = 0;
    public const uint CompressXpress = 1;
    public const uint CompressLzx = 2;

    public const uint FlagVerify = 0x00000002;
    public const uint FlagNoRpFix = 0x00000100;
    public const uint FlagSupportEa = 0x00008000;

    public const uint WimMsg = 0x8000 + 0x1476;
    public const uint WimMsgProgress = WimMsg + 2;
    public const uint WimMsgProcess = WimMsg + 3;
    public const uint WimMsgScanning = WimMsg + 4;
    public const uint WimMsgSetRange = WimMsg + 5;
    public const uint WimMsgSetPos = WimMsg + 6;
    public const uint WimMsgCompress = WimMsg + 8;
    public const uint WimMsgError = WimMsg + 9;
    public const uint WimMsgRetry = WimMsg + 11;
    public const uint WimMsgWarning = WimMsg + 15;
    public const uint WimMsgQueryAbort = WimMsg + 24;

    public const uint WimMsgSuccess = 0;
    public const uint WimMsgDone = 0xFFFFFFF0;
    public const uint WimMsgSkipError = 0xFFFFFFFE;
    public const uint WimMsgAbortImage = 0xFFFFFFFF;
    public const uint InvalidCallbackValue = 0xFFFFFFFF;

    public const int ErrorRequestAborted = 1235;
}
