using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;

namespace SysBack.Windows.Snapshots;

/// <summary>
/// 基于 <c>SysBack.Vss.Native.dll</c> 的单卷复制快照提供者（PLAN.md §3.3 第 4、6 项与 S1 结论）。
/// </summary>
public sealed class VssSnapshotProvider : ISnapshotProvider
{
    private const int HrCancelled = unchecked((int)0x800704C7);
    private const string OfflineBackupAdvice =
        "系统卷影复制服务未能完成快照，硬盘数据未被改动。请关闭占用磁盘的大型程序后重试，或使用救援启动盘进行离线备份。";

    private readonly IVssNativeBackend _backend;
    private readonly VssSnapshotOptions _options;
    private readonly TimeProvider _timeProvider;

    public VssSnapshotProvider(
        IVssNativeBackend backend,
        VssSnapshotOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
        _options = options ?? new VssSnapshotOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ISnapshot> CreateSnapshotAsync(
        SnapshotRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.VolumePath))
        {
            throw new ArgumentException("VolumePath must not be empty.", nameof(request));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw CreateCanceledException(OperationPhase.Failed, "Snapshot creation canceled before starting.");
        }

        uint timeoutMs = ToTimeoutMilliseconds(_options.StageTimeout);
        string normalizedVolume = NormalizeVolumeMountPoint(request.VolumePath);

        return await Task.Run<ISnapshot>(() =>
        {
            IntPtr allocatedHandle = IntPtr.Zero;
            using CancellationTokenRegistration reg = cancellationToken.Register(() =>
            {
                IntPtr h = Volatile.Read(ref allocatedHandle);
                if (h != IntPtr.Zero)
                {
                    _backend.RequestCancel(h);
                }
            });

            VssNativeCreateOutcome outcome = _backend.CreateCopySnapshot(
                normalizedVolume,
                timeoutMs,
                h => Volatile.Write(ref allocatedHandle, h));

            if (outcome.HResult < 0 || string.IsNullOrWhiteSpace(outcome.DeviceObject))
            {
                if (outcome.SessionHandle != IntPtr.Zero)
                {
                    _backend.CloseSession(outcome.SessionHandle, completedSuccessfully: false);
                }

                if (outcome.HResult == HrCancelled || cancellationToken.IsCancellationRequested)
                {
                    throw CreateCanceledException(
                        OperationPhase.Canceled,
                        $"VSS snapshot canceled at stage {outcome.Stage}.");
                }

                string detail = BuildFailureDetail("VSS snapshot creation failed", outcome.Stage, outcome.HResult, outcome.Writers);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.VssFailed,
                    NativeErrorCode = outcome.HResult,
                    Phase = OperationPhase.Failed,
                    Advice = OfflineBackupAdvice,
                    Detail = detail
                });
            }

            string normalizedDevicePath = NormalizeShadowDeviceRootPath(outcome.DeviceObject);
            DateTimeOffset createdUtc = _timeProvider.GetUtcNow();
            return new VssSnapshotSession(
                _backend,
                outcome.SessionHandle,
                outcome.SnapshotId,
                normalizedDevicePath,
                createdUtc,
                timeoutMs);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private static string NormalizeVolumeMountPoint(string volumePath)
    {
        string trimmed = volumePath.Trim();
        return trimmed.EndsWith('\\') ? trimmed : trimmed + @"\";
    }

    private static string NormalizeShadowDeviceRootPath(string rawDeviceObject)
    {
        string trimmed = rawDeviceObject.Trim();
        return trimmed.EndsWith('\\') ? trimmed : trimmed + @"\";
    }

    private static uint ToTimeoutMilliseconds(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return 1;
        }

        double ms = timeout.TotalMilliseconds;
        return ms >= uint.MaxValue ? uint.MaxValue : (uint)Math.Ceiling(ms);
    }

    internal static SysBackException CreateCanceledException(OperationPhase phase, string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.Canceled,
            NativeErrorCode = HrCancelled,
            Phase = phase,
            Advice = "操作已按您的请求取消，硬盘上的系统数据未被改动。",
            Detail = detail
        });

    internal static string BuildFailureDetail(
        string prefix,
        VssNativeStage stage,
        int hresult,
        IReadOnlyList<VssNativeWriterInfo> writers)
    {
        VssNativeWriterInfo? failedWriter = writers.FirstOrDefault(w =>
            w.FailureHResult < 0 ||
            w.StateName.StartsWith("Failed", StringComparison.OrdinalIgnoreCase));

        return failedWriter is not null
            ? $"{prefix} at stage {stage} (HRESULT=0x{hresult:X8}, writer='{failedWriter.WriterName}', state={failedWriter.StateName}, writerHr=0x{failedWriter.FailureHResult:X8})."
            : $"{prefix} at stage {stage} (HRESULT=0x{hresult:X8}).";
    }

    private sealed class VssSnapshotSession : ISnapshot
    {
        private readonly IVssNativeBackend _backend;
        private readonly uint _timeoutMs;
        private IntPtr _sessionHandle;
        private int _disposed;
        private bool _completedSuccessfully;

        public VssSnapshotSession(
            IVssNativeBackend backend,
            IntPtr sessionHandle,
            Guid snapshotId,
            string devicePath,
            DateTimeOffset createdUtc,
            uint timeoutMs)
        {
            _backend = backend;
            _sessionHandle = sessionHandle;
            SnapshotId = snapshotId;
            DevicePath = devicePath;
            CreatedUtc = createdUtc;
            _timeoutMs = timeoutMs;
        }

        public string DevicePath { get; }

        public Guid SnapshotId { get; }

        public DateTimeOffset CreatedUtc { get; }

        public async Task<IReadOnlyList<VssWriterStatus>> CompleteAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            IntPtr handle = Volatile.Read(ref _sessionHandle);
            if (handle == IntPtr.Zero)
            {
                throw new ObjectDisposedException(nameof(VssSnapshotSession));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw CreateCanceledException(OperationPhase.Canceled, "BackupComplete canceled before starting.");
            }

            return await Task.Run<IReadOnlyList<VssWriterStatus>>(() =>
            {
                using CancellationTokenRegistration reg = cancellationToken.Register(() =>
                {
                    IntPtr h = Volatile.Read(ref _sessionHandle);
                    if (h != IntPtr.Zero)
                    {
                        _backend.RequestCancel(h);
                    }
                });

                VssNativeCompleteOutcome outcome = _backend.CompleteBackup(handle, _timeoutMs);
                if (outcome.HResult < 0)
                {
                    if (outcome.HResult == HrCancelled || cancellationToken.IsCancellationRequested)
                    {
                        throw CreateCanceledException(
                            OperationPhase.Canceled,
                            $"VSS BackupComplete canceled at stage {outcome.Stage}.");
                    }

                    string detail = BuildFailureDetail("VSS BackupComplete failed", outcome.Stage, outcome.HResult, outcome.Writers);
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.VssFailed,
                        NativeErrorCode = outcome.HResult,
                        Phase = OperationPhase.Failed,
                        Advice = OfflineBackupAdvice,
                        Detail = detail
                    });
                }

                _completedSuccessfully = true;
                return outcome.Writers
                    .Select(w => new VssWriterStatus
                    {
                        WriterName = w.WriterName,
                        State = w.StateName
                    })
                    .ToArray();
            }, CancellationToken.None).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IntPtr handle = Interlocked.Exchange(ref _sessionHandle, IntPtr.Zero);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            bool completed = _completedSuccessfully;
            await Task.Run(() => _backend.CloseSession(handle, completed)).ConfigureAwait(false);
        }
    }
}
