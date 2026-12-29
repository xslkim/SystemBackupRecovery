using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Snapshots;
using Xunit;

namespace SysBack.Windows.Tests.Snapshots;

public sealed class VssSnapshotProviderTests
{
    private const int S_OK = 0;
    private const int HrCancelled = unchecked((int)0x800704C7);
    private const int HrTimeout = unchecked((int)0x800705B4);
    private const int VssWriterNonRetryableError = unchecked((int)0x800423F4);

    [Fact]
    public async Task CreateCompleteAndDispose_SuccessPath_NormalizesTrailingBackslashAndReturnsWriters()
    {
        var ct = TestContext.Current.CancellationToken;
        var snapId = Guid.Parse("a1111111-2222-3333-4444-555555555555");
        var setId = Guid.Parse("b1111111-2222-3333-4444-555555555555");
        var handle = new IntPtr(0x5001);

        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (vol, timeout, onAlloc) =>
            {
                Assert.Equal(@"C:\", vol);
                Assert.True(timeout > 0);
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    S_OK,
                    VssNativeStage.None,
                    handle,
                    setId,
                    snapId,
                    @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7",
                    [
                        new VssNativeWriterInfo("System Writer", 1, "Stable", S_OK),
                        new VssNativeWriterInfo("Registry Writer", 1, "Stable", S_OK)
                    ]);
            },
            CompleteHandler = (h, _) =>
            {
                Assert.Equal(handle, h);
                return new VssNativeCompleteOutcome(
                    S_OK,
                    VssNativeStage.None,
                    [
                        new VssNativeWriterInfo("System Writer", 1, "Stable", S_OK),
                        new VssNativeWriterInfo("Registry Writer", 1, "Stable", S_OK)
                    ]);
            }
        };

        var provider = new VssSnapshotProvider(fake);
        IReadOnlyList<VssWriterStatus> writers;
        await using (ISnapshot snapshot = await provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct))
        {
            Assert.Equal(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\", snapshot.DevicePath);
            Assert.Equal(snapId, snapshot.SnapshotId);
            writers = await snapshot.CompleteAsync(ct);
        }

        Assert.Equal(2, writers.Count);
        Assert.Equal("System Writer", writers[0].WriterName);
        Assert.Equal("Stable", writers[0].State);
        Assert.Equal(1, fake.CloseCalls);
        Assert.True(fake.LastClosedCompletedSuccessfully);
    }

    [Fact]
    public async Task CreateSnapshotAsync_DevicePathAlreadyEndsWithSlash_DoesNotDuplicateSlash()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5002);
        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    S_OK,
                    VssNativeStage.None,
                    handle,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy9\",
                    []);
            }
        };

        var provider = new VssSnapshotProvider(fake);
        await using ISnapshot snapshot = await provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct);
        Assert.Equal(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy9\", snapshot.DevicePath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CreateSnapshotAsync_BlankVolumePath_ThrowsArgumentException(string invalidVolume)
    {
        var ct = TestContext.Current.CancellationToken;
        var fake = new FakeVssNativeBackend();
        var provider = new VssSnapshotProvider(fake);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = invalidVolume }, ct));
        Assert.Equal(0, fake.CreateCalls);
    }

    [Fact]
    public async Task CreateSnapshotAsync_WriterFailureAtPrepare_ThrowsVssFailedAndClosesSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5003);
        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    VssWriterNonRetryableError,
                    VssNativeStage.CheckWritersAfterPrepare,
                    handle,
                    Guid.NewGuid(),
                    Guid.Empty,
                    string.Empty,
                    [
                        new VssNativeWriterInfo("SqlServerWriter", 8, "FailedAtPrepareBackup", VssWriterNonRetryableError)
                    ]);
            }
        };

        var provider = new VssSnapshotProvider(fake);
        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct));

        Assert.Equal(SysBackErrorId.VssFailed, ex.Error.Id);
        Assert.Equal(VssWriterNonRetryableError, ex.Error.NativeErrorCode);
        Assert.Contains("SqlServerWriter", ex.Error.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, fake.CloseCalls);
        Assert.False(fake.LastClosedCompletedSuccessfully);
    }

    [Fact]
    public async Task CreateSnapshotAsync_Timeout_ThrowsVssFailedWithTimeoutCodeAndCleansUp()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5004);
        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    HrTimeout,
                    VssNativeStage.DoSnapshotSet,
                    handle,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    string.Empty,
                    []);
            }
        };

        var provider = new VssSnapshotProvider(fake, new VssSnapshotOptions { StageTimeout = TimeSpan.FromSeconds(5) });
        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct));

        Assert.Equal(SysBackErrorId.VssFailed, ex.Error.Id);
        Assert.Equal(HrTimeout, ex.Error.NativeErrorCode);
        Assert.Contains(nameof(VssNativeStage.DoSnapshotSet), ex.Error.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, fake.CloseCalls);
    }

    [Fact]
    public async Task CreateSnapshotAsync_MidFlightCancellation_InvokesNativeCancelAndThrowsCanceled()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5005);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var enteredCreate = new ManualResetEventSlim(false);
        using var cancelReceived = new ManualResetEventSlim(false);

        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                enteredCreate.Set();
                Assert.True(cancelReceived.Wait(TimeSpan.FromSeconds(5), ct));
                return new VssNativeCreateOutcome(
                    HrCancelled,
                    VssNativeStage.DoSnapshotSet,
                    handle,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    string.Empty,
                    []);
            },
            CancelHandler = h =>
            {
                Assert.Equal(handle, h);
                cancelReceived.Set();
            }
        };

        var provider = new VssSnapshotProvider(fake);
        Task<ISnapshot> createTask = provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, cts.Token);

        Assert.True(enteredCreate.Wait(TimeSpan.FromSeconds(5), ct));
        await cts.CancelAsync();

        var ex = await Assert.ThrowsAsync<SysBackException>(() => createTask);
        Assert.Equal(SysBackErrorId.Canceled, ex.Error.Id);
        Assert.Equal(1, fake.CancelCalls);
        Assert.Equal(1, fake.CloseCalls);
        Assert.False(fake.LastClosedCompletedSuccessfully);
    }

    [Fact]
    public async Task CompleteAsync_WriterFailedAtBackupComplete_ThrowsVssFailedAndDisposeStillCleansUp()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5006);
        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    S_OK,
                    VssNativeStage.None,
                    handle,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3",
                    []);
            },
            CompleteHandler = (_, _) => new VssNativeCompleteOutcome(
                VssWriterNonRetryableError,
                VssNativeStage.CheckWritersAfterComplete,
                [
                    new VssNativeWriterInfo("WmiWriter", 12, "FailedAtBackupComplete", VssWriterNonRetryableError)
                ])
        };

        var provider = new VssSnapshotProvider(fake);
        await using (ISnapshot snapshot = await provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct))
        {
            var ex = await Assert.ThrowsAsync<SysBackException>(() => snapshot.CompleteAsync(ct));
            Assert.Equal(SysBackErrorId.VssFailed, ex.Error.Id);
            Assert.Contains("WmiWriter", ex.Error.Detail ?? string.Empty, StringComparison.Ordinal);
        }

        Assert.Equal(1, fake.CloseCalls);
        Assert.False(fake.LastClosedCompletedSuccessfully);
    }

    [Fact]
    public async Task DisposeAsync_WithoutComplete_AbortsOnceAndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new IntPtr(0x5007);
        var fake = new FakeVssNativeBackend
        {
            CreateHandler = (_, _, onAlloc) =>
            {
                onAlloc?.Invoke(handle);
                return new VssNativeCreateOutcome(
                    S_OK,
                    VssNativeStage.None,
                    handle,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy4",
                    []);
            }
        };

        var provider = new VssSnapshotProvider(fake);
        ISnapshot snapshot = await provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct);

        await snapshot.DisposeAsync();
        await snapshot.DisposeAsync();

        Assert.Equal(1, fake.CloseCalls);
        Assert.False(fake.LastClosedCompletedSuccessfully);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => snapshot.CompleteAsync(ct));
    }

    [Fact(Explicit = true)]
    [Trait("Category", "VmAdmin")]
    public async Task IsolatedVmAdmin_RealVssNative_CreateCompleteTimeoutCancelAndPreservePreExistingSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        EnsureRunningInIsolatedVmAsAdmin();

        string nativeDllPath = ResolveNativeDllForTest();
        var backend = new Win32VssNativeBackend(nativeDllPath);
        int baselineCount = backend.CountVolumeSnapshots(@"C:\");

        // Create an independent pre-existing shadow copy via WMI Win32_ShadowCopy
        string preExistingShadowId = CreateIndependentPersistentShadowCopy();
        try
        {
            int withPreExisting = backend.CountVolumeSnapshots(@"C:\");
            Assert.Equal(baselineCount + 1, withPreExisting);

            // 1. Success path: Create -> verify locked registry hive readable -> CompleteAsync -> DisposeAsync
            var provider = new VssSnapshotProvider(backend);
            await using (ISnapshot snapshot = await provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct))
            {
                Assert.EndsWith(@"\", snapshot.DevicePath, StringComparison.Ordinal);
                Assert.NotEqual(Guid.Empty, snapshot.SnapshotId);
                Assert.Equal(withPreExisting + 1, backend.CountVolumeSnapshots(@"C:\"));

                string systemHiveInSnap = snapshot.DevicePath + @"Windows\System32\config\SYSTEM";
                Assert.True(File.Exists(systemHiveInSnap));

                IReadOnlyList<VssWriterStatus> writers = await snapshot.CompleteAsync(ct);
                Assert.NotEmpty(writers);
                Assert.All(writers, w => Assert.DoesNotContain("Failed", w.State, StringComparison.OrdinalIgnoreCase));
            }

            // Our snapshot disappeared; pre-existing snapshot survived
            Assert.Equal(withPreExisting, backend.CountVolumeSnapshots(@"C:\"));

            // 2. Timeout abort path (1 ms stage timeout)
            var ultraShortProvider = new VssSnapshotProvider(backend, new VssSnapshotOptions { StageTimeout = TimeSpan.FromMilliseconds(1) });
            var timeoutEx = await Assert.ThrowsAsync<SysBackException>(() =>
                ultraShortProvider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, ct));
            Assert.Equal(SysBackErrorId.VssFailed, timeoutEx.Error.Id);
            Assert.Equal(HrTimeout, timeoutEx.Error.NativeErrorCode);
            Assert.Equal(withPreExisting, backend.CountVolumeSnapshots(@"C:\"));

            // 3. Cancellation abort path
            using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cancelCts.CancelAfter(TimeSpan.FromMilliseconds(25));
            var cancelEx = await Assert.ThrowsAsync<SysBackException>(() =>
                provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"C:\" }, cancelCts.Token));
            Assert.Equal(SysBackErrorId.Canceled, cancelEx.Error.Id);
            Assert.Equal(withPreExisting, backend.CountVolumeSnapshots(@"C:\"));

            // 4. Invalid volume abort path
            var invalidVolEx = await Assert.ThrowsAsync<SysBackException>(() =>
                provider.CreateSnapshotAsync(new SnapshotRequest { VolumePath = @"Z:\" }, ct));
            Assert.Equal(SysBackErrorId.VssFailed, invalidVolEx.Error.Id);
            Assert.Equal(withPreExisting, backend.CountVolumeSnapshots(@"C:\"));
        }
        finally
        {
            DeleteShadowCopyById(preExistingShadowId);
        }
    }

    private static void EnsureRunningInIsolatedVmAsAdmin()
    {
        using WindowsIdentity id = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new InvalidOperationException("VmAdmin test requires Administrator privileges.");
        }

        using RegistryKey? bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string vendor = (bios?.GetValue("SystemManufacturer") as string) ?? string.Empty;
        string product = (bios?.GetValue("SystemProductName") as string) ?? string.Empty;
        if (!vendor.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
            !product.Contains("VMware", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Safety gate blocked VmAdmin test outside VMware guest.");
        }
    }

    private static string ResolveNativeDllForTest()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "SysBack.Vss.Native.dll");
        if (File.Exists(local))
        {
            return local;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SysBack.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir is not null)
        {
            string built = Path.Combine(dir.FullName, "src", "SysBack.Vss.Native", "bin", "x64", "Release", "SysBack.Vss.Native.dll");
            if (File.Exists(built))
            {
                return built;
            }
        }

        throw new FileNotFoundException("SysBack.Vss.Native.dll not found.");
    }

    private static string CreateIndependentPersistentShadowCopy()
    {
        var psi = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("$r = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{ Volume = 'C:\\'; Context = 'ClientAccessible' }; if ($r.ReturnValue -ne 0) { throw \"ShadowCopy create failed: $($r.ReturnValue)\" }; $r.ShadowID");
        using var proc = System.Diagnostics.Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
        return stdout.Trim();
    }

    private static void DeleteShadowCopyById(string shadowId)
    {
        if (string.IsNullOrWhiteSpace(shadowId))
        {
            return;
        }

        var psi = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add($"Get-CimInstance -ClassName Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{shadowId}' }} | Remove-CimInstance");
        using var proc = System.Diagnostics.Process.Start(psi);
        proc?.WaitForExit();
    }

    private sealed class FakeVssNativeBackend : IVssNativeBackend
    {
        public int CreateCalls { get; private set; }
        public int CompleteCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public bool LastClosedCompletedSuccessfully { get; private set; }

        public Func<string, uint, Action<IntPtr>?, VssNativeCreateOutcome>? CreateHandler { get; init; }
        public Func<IntPtr, uint, VssNativeCompleteOutcome>? CompleteHandler { get; init; }
        public Action<IntPtr>? CancelHandler { get; init; }

        public VssNativeCreateOutcome CreateCopySnapshot(string volumePath, uint timeoutMilliseconds, Action<IntPtr>? onSessionAllocated = null)
        {
            CreateCalls++;
            return CreateHandler != null
                ? CreateHandler(volumePath, timeoutMilliseconds, onSessionAllocated)
                : throw new InvalidOperationException("Unexpected CreateCopySnapshot call.");
        }

        public VssNativeCompleteOutcome CompleteBackup(IntPtr sessionHandle, uint timeoutMilliseconds)
        {
            CompleteCalls++;
            return CompleteHandler != null
                ? CompleteHandler(sessionHandle, timeoutMilliseconds)
                : throw new InvalidOperationException("Unexpected CompleteBackup call.");
        }

        public void RequestCancel(IntPtr sessionHandle)
        {
            CancelCalls++;
            CancelHandler?.Invoke(sessionHandle);
        }

        public VssNativeCloseOutcome CloseSession(IntPtr sessionHandle, bool completedSuccessfully)
        {
            CloseCalls++;
            LastClosedCompletedSuccessfully = completedSuccessfully;
            return new VssNativeCloseOutcome(S_OK, S_OK, 1);
        }
    }
}
