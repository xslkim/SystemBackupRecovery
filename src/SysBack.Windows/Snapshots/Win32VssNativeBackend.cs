using System.Runtime.InteropServices;

namespace SysBack.Windows.Snapshots;

/// <summary>
/// 动态加载 <c>SysBack.Vss.Native.dll</c> 并通过 C ABI 调用原生 VSS 组件。
/// 采用显式绝对路径 <see cref="NativeLibrary.Load(string)"/>，不向 <c>SysBack.RE</c> 暴露任何静态导入。
/// </summary>
public sealed class Win32VssNativeBackend : IVssNativeBackend
{
    private const uint ExpectedAbiVersion = 1;

    private readonly AbiVersionDelegate _abiVersion;
    private readonly AllocateSessionDelegate _allocateSession;
    private readonly ExecuteCreateDelegate _executeCreate;
    private readonly ExecuteCompleteDelegate _executeComplete;
    private readonly GetWriterCountDelegate _getWriterCount;
    private readonly GetWriterEntryDelegate _getWriterEntry;
    private readonly RequestCancelDelegate _requestCancel;
    private readonly CloseSessionDelegate _closeSession;
    private readonly CountVolumeSnapshotsDelegate _countVolumeSnapshots;

    public Win32VssNativeBackend(string? nativeDllPath = null)
    {
        string resolvedPath = string.IsNullOrWhiteSpace(nativeDllPath)
            ? Path.Combine(AppContext.BaseDirectory, "SysBack.Vss.Native.dll")
            : Path.GetFullPath(nativeDllPath);

        if (!Path.IsPathFullyQualified(resolvedPath) || !File.Exists(resolvedPath))
        {
            throw new FileNotFoundException("SysBack.Vss.Native.dll not found at resolved path.", resolvedPath);
        }

        IntPtr module = NativeLibrary.Load(resolvedPath);
        _abiVersion = BindExport<AbiVersionDelegate>(module, "SysBackVssNativeAbiVersion");
        uint actualAbi = _abiVersion();
        if (actualAbi != ExpectedAbiVersion)
        {
            throw new InvalidOperationException(
                $"SysBack.Vss.Native ABI mismatch: expected {ExpectedAbiVersion}, actual {actualAbi}.");
        }

        _allocateSession = BindExport<AllocateSessionDelegate>(module, "SysBackVssAllocateSession");
        _executeCreate = BindExport<ExecuteCreateDelegate>(module, "SysBackVssExecuteCreateCopySnapshot");
        _executeComplete = BindExport<ExecuteCompleteDelegate>(module, "SysBackVssExecuteCompleteBackup");
        _getWriterCount = BindExport<GetWriterCountDelegate>(module, "SysBackVssGetWriterCount");
        _getWriterEntry = BindExport<GetWriterEntryDelegate>(module, "SysBackVssGetWriterEntry");
        _requestCancel = BindExport<RequestCancelDelegate>(module, "SysBackVssRequestCancel");
        _closeSession = BindExport<CloseSessionDelegate>(module, "SysBackVssCloseSession");
        _countVolumeSnapshots = BindExport<CountVolumeSnapshotsDelegate>(module, "SysBackVssCountVolumeSnapshots");
    }

    public VssNativeCreateOutcome CreateCopySnapshot(
        string volumePath,
        uint timeoutMilliseconds,
        Action<IntPtr>? onSessionAllocated = null)
    {
        int allocHr = _allocateSession(out IntPtr handle);
        if (allocHr < 0 || handle == IntPtr.Zero)
        {
            return new VssNativeCreateOutcome(
                allocHr < 0 ? allocHr : unchecked((int)0x80004005),
                VssNativeStage.CreateComponents,
                IntPtr.Zero,
                Guid.Empty,
                Guid.Empty,
                string.Empty,
                []);
        }

        onSessionAllocated?.Invoke(handle);

        int createHr = _executeCreate(handle, volumePath, timeoutMilliseconds, out NativeSnapshotInfo info);
        IReadOnlyList<VssNativeWriterInfo> writers = ReadWriters(handle);

        return new VssNativeCreateOutcome(
            createHr,
            (VssNativeStage)info.FailedStage,
            handle,
            info.SnapshotSetId,
            info.SnapshotId,
            info.DeviceObject ?? string.Empty,
            writers);
    }

    public VssNativeCompleteOutcome CompleteBackup(IntPtr sessionHandle, uint timeoutMilliseconds)
    {
        int completeHr = _executeComplete(sessionHandle, timeoutMilliseconds, out int failedStage);
        IReadOnlyList<VssNativeWriterInfo> writers = ReadWriters(sessionHandle);
        return new VssNativeCompleteOutcome(completeHr, (VssNativeStage)failedStage, writers);
    }

    public void RequestCancel(IntPtr sessionHandle)
    {
        if (sessionHandle != IntPtr.Zero)
        {
            _requestCancel(sessionHandle);
        }
    }

    public VssNativeCloseOutcome CloseSession(IntPtr sessionHandle, bool completedSuccessfully)
    {
        if (sessionHandle == IntPtr.Zero)
        {
            return new VssNativeCloseOutcome(0, 0, 0);
        }

        _closeSession(sessionHandle, completedSuccessfully ? 1 : 0, out NativeCloseInfo info);
        return new VssNativeCloseOutcome(info.AbortHResult, info.DeleteHResult, info.DeletedCount);
    }

    public int CountVolumeSnapshots(string volumePath)
    {
        int hr = _countVolumeSnapshots(volumePath, out uint count);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        return checked((int)count);
    }

    private IReadOnlyList<VssNativeWriterInfo> ReadWriters(IntPtr sessionHandle)
    {
        if (sessionHandle == IntPtr.Zero || _getWriterCount(sessionHandle, out uint count) < 0 || count == 0)
        {
            return [];
        }

        var list = new List<VssNativeWriterInfo>((int)count);
        for (uint i = 0; i < count; i++)
        {
            if (_getWriterEntry(sessionHandle, i, out NativeWriterEntry entry) >= 0)
            {
                list.Add(new VssNativeWriterInfo(
                    entry.WriterName ?? string.Empty,
                    entry.StateCode,
                    entry.StateName ?? string.Empty,
                    entry.FailureHResult));
            }
        }

        return list;
    }

    private static TDelegate BindExport<TDelegate>(IntPtr module, string exportName)
        where TDelegate : Delegate
    {
        IntPtr proc = NativeLibrary.GetExport(module, exportName);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(proc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeSnapshotInfo
    {
        public int FailedStage;
        public Guid SnapshotSetId;
        public Guid SnapshotId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string DeviceObject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeWriterEntry
    {
        public int StateCode;
        public int FailureHResult;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string WriterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string StateName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCloseInfo
    {
        public int AbortHResult;
        public int DeleteHResult;
        public int DeletedCount;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint AbiVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AllocateSessionDelegate(out IntPtr outHandle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int ExecuteCreateDelegate(
        IntPtr handle,
        string volumePath,
        uint stageTimeoutMs,
        out NativeSnapshotInfo outInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ExecuteCompleteDelegate(
        IntPtr handle,
        uint stageTimeoutMs,
        out int outFailedStage);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetWriterCountDelegate(IntPtr handle, out uint outCount);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int GetWriterEntryDelegate(IntPtr handle, uint index, out NativeWriterEntry outEntry);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RequestCancelDelegate(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseSessionDelegate(IntPtr handle, int completedSuccessfully, out NativeCloseInfo outCloseInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int CountVolumeSnapshotsDelegate(string volumePath, out uint outCount);
}
