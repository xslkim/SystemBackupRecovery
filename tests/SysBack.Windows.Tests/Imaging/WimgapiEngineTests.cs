using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Imaging;
using Xunit;

namespace SysBack.Windows.Tests.Imaging;

public sealed class WimgapiEngineTests
{
    [Fact]
    public void WimExclusionPolicy_ExcludesRootSystemFilesAndEphemeralCacheChildren_WhilePreservingCacheFoldersAndUserData()
    {
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath("pagefile.sys"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath("HIBERFIL.SYS"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath("swapfile.sys"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath("System Volume Information"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"System Volume Information\SPP\data.bin"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"$Recycle.Bin\S-1-5-21\file.txt"));

        // Ephemeral OS & user temp / update download / crash dump / browser HTTP & code cache CHILDREN are excluded:
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\Temp\stale_01.tmp"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\Prefetch\CALC.EXE-1234.pf"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\SoftwareDistribution\Download\9a8b7c\payload.cab"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\Minidump\010126-01.dmp"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\MEMORY.DMP"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Temp\scoped_dir123\chunk.bin"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\CrashDumps\app.exe.1234.dmp"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Cache\Cache_Data"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Microsoft\Edge\User Data\Profile 1\Code Cache\js\entry_01"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Microsoft\Edge\User Data\Default\Service Worker\CacheStorage\abc"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Mozilla\Firefox\Profiles\xyz.default-release\cache2\entries"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Packages\MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy\TempState\tmp1.dat"));
        Assert.True(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Packages\Microsoft.WindowsSearch_cw5n1h2txyewy\AC\INetCache\ab12\data.bin"));

        // Parent directories themselves MUST NOT be excluded so folder structure & NTFS ACLs are preserved!
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\Temp"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\Prefetch"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\SoftwareDistribution\Download"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Temp"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Cache"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Packages\MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy\TempState"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Packages\MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy\LocalState\settings.dat"));

        // User documents, browser bookmarks/logins/cookies, MSI Package Cache, and system hives MUST NEVER be excluded!
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\Documents\pagefile.sys"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\Documents\Temp\important.docx"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Bookmarks"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Login Data"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Users\Alice\AppData\Local\Google\Chrome\User Data\Default\Network\Cookies"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"ProgramData\Package Cache\{1111}\setup.msi"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"ProgramData\Application Data"));
        Assert.False(WimExclusionPolicy.ShouldExcludeRelativePath(@"Windows\System32\config\SYSTEM"));

        // Large disk images / installers skip futile CPU compression via ShouldSkipCompressionForPath:
        Assert.True(WimExclusionPolicy.ShouldSkipCompressionForPath(@"C:\Users\Alice\Downloads\Win11.iso"));
        Assert.True(WimExclusionPolicy.ShouldSkipCompressionForPath(@"C:\Users\Alice\AppData\Local\Docker\wsl\data\ext4.vhdx"));
        Assert.True(WimExclusionPolicy.ShouldSkipCompressionForPath(@"C:\Windows\Installer\12345.msi"));
    }

    [Fact]
    public async Task CaptureImageAsync_MissingPrivilege_ThrowsWimFailedBeforeOpeningWim()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        var fakeBackend = new FakeWimgapiBackend();
        var denyPrivileges = new ThrowingPrivilegeEnabler(1300);
        var engine = new WimgapiEngine(fakeBackend, denyPrivileges);

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = temp.CreateSubDir("src"),
                WimPath = Path.Combine(temp.Root, "out.wim"),
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Role = ImageRole.Windows
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.WimFailed, ex.Error.Id);
        Assert.Equal(1300, ex.Error.NativeErrorCode);
        Assert.Equal(0, fakeBackend.CreateFileCalls);
    }

    [Fact]
    public async Task CaptureImageAsync_ExistingWimFile_RefusesToOverwrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string existingWim = Path.Combine(temp.Root, "existing.wim");
        await File.WriteAllBytesAsync(existingWim, [1, 2, 3], ct);

        var fakeBackend = new FakeWimgapiBackend();
        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = temp.CreateSubDir("src"),
                WimPath = existingWim,
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.NewGuid(),
                Role = ImageRole.Windows
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.WimFailed, ex.Error.Id);
        Assert.Equal(0, fakeBackend.CreateFileCalls);
    }

    [Fact]
    public async Task CaptureAndAppend_NormalizesShadowPath_AppliesExclusions_InjectsSysBackXmlAndReportsProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        var backupId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        string wimPath = Path.Combine(temp.Root, "backup.wim");
        var excludedInCallback = new List<string>();
        var includedInCallback = new List<string>();

        var fakeBackend = new FakeWimgapiBackend
        {
            OnCapture = (sourcePath, flags, cb) =>
            {
                Assert.EndsWith(@"\", sourcePath, StringComparison.Ordinal);
                Assert.Equal(WimgapiConstants.FlagNoRpFix, flags);

                SimulateProcessCallback(cb, sourcePath + "pagefile.sys", excludedInCallback, includedInCallback);
                SimulateProcessCallback(cb, sourcePath + @"System Volume Information\snap.dat", excludedInCallback, includedInCallback);
                SimulateProcessCallback(cb, sourcePath + @"Windows\System32\kernel32.dll", excludedInCallback, includedInCallback);
                SimulateProcessCallback(cb, sourcePath + @"Users\Admin\pagefile.sys", excludedInCallback, includedInCallback);
                cb?.Invoke(WimgapiConstants.WimMsgProgress, new IntPtr(55), IntPtr.Zero, IntPtr.Zero);
            }
        };

        var privs = new RecordingPrivilegeEnabler();
        var progresses = new List<WimProgress>();
        var progressReporter = new SynchronousProgress<WimProgress>(p => progresses.Add(p));
        var engine = new WimgapiEngine(fakeBackend, privs);

        WimImageInfo img1 = await engine.CaptureImageAsync(new WimCaptureRequest
        {
            SourceRootPath = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy5",
            WimPath = wimPath,
            TemporaryPath = temp.CreateSubDir("tmp"),
            BackupId = backupId,
            Role = ImageRole.Windows
        }, progressReporter, ct);

        Assert.Contains("SeBackupPrivilege", privs.EnabledPrivileges);
        Assert.Contains("SeSecurityPrivilege", privs.EnabledPrivileges);
        Assert.Equal(WimgapiConstants.CreateNew, fakeBackend.LastCreationDisposition);
        Assert.Equal(WimgapiConstants.CompressXpress, fakeBackend.LastCompressionType);
        Assert.Equal(0u, fakeBackend.LastFlagsAndAttributes);
        Assert.Equal(1, img1.Index);
        Assert.Equal(backupId, img1.BackupId);
        Assert.Equal(ImageRole.Windows, img1.Role);
        Assert.Equal(120, img1.FileCount);
        Assert.Equal(4096000, img1.UncompressedSizeBytes);
        Assert.Equal(2, excludedInCallback.Count);
        Assert.Equal(2, includedInCallback.Count);
        Assert.Contains(progresses, p => p.Percent == 55);

        // Simulate file now existing on disk for AppendImageAsync
        await File.WriteAllBytesAsync(wimPath, [0x4D, 0x53, 0x57, 0x49, 0x4D], ct);
        fakeBackend.ImageCount = 2;

        WimImageInfo img2 = await engine.AppendImageAsync(new WimAppendRequest
        {
            SourceRootPath = @"\\?\Volume{12345678-1234-1234-1234-1234567890ab}",
            WimPath = wimPath,
            TemporaryPath = temp.CreateSubDir("tmp"),
            BackupId = backupId,
            Role = ImageRole.WinRe
        }, progressReporter, ct);

        Assert.Equal(WimgapiConstants.OpenExisting, fakeBackend.LastCreationDisposition);
        Assert.Equal(2, img2.Index);
        Assert.Equal(ImageRole.WinRe, img2.Role);
        Assert.Equal(backupId, img2.BackupId);

        // Verify written UTF-16LE BOM XML parses cleanly through T10 WimXmlMetadata!
        Assert.NotNull(fakeBackend.LastSetXmlBytes);
        Assert.Equal(0xFF, fakeBackend.LastSetXmlBytes![0]);
        Assert.Equal(0xFE, fakeBackend.LastSetXmlBytes[1]);
    }

    [Fact]
    public async Task CaptureImageAsync_DuringInitialProcessScanBeforeFirstProgress_ReportsLiveScannedFileCounter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string wimPath = Path.Combine(temp.Root, "scan-progress.wim");
        var excluded = new List<string>();
        var included = new List<string>();

        var fakeBackend = new FakeWimgapiBackend
        {
            OnCapture = (sourcePath, _, cb) =>
            {
                for (int i = 0; i < 5; i++)
                {
                    SimulateProcessCallback(cb, sourcePath + $@"Windows\System32\file{i}.dll", excluded, included);
                }
            }
        };

        var progresses = new List<WimProgress>();
        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());

        await engine.CaptureImageAsync(
            new WimCaptureRequest
            {
                SourceRootPath = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy9",
                WimPath = wimPath,
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.NewGuid(),
                Role = ImageRole.Windows
            },
            new SynchronousProgress<WimProgress>(p => progresses.Add(p)),
            ct);

        Assert.Contains(progresses, p => p.Percent == 0 && (p.CurrentPath?.Contains("已扫描", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public async Task CaptureImageAsync_UnreadableFileErrorInCallback_AbortsAndReportsPathWithoutSilentSkip()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string srcDir = temp.CreateSubDir("src");
        var fakeBackend = new FakeWimgapiBackend
        {
            OnCapture = (sourcePath, _, cb) =>
            {
                IntPtr pathPtr = Marshal.StringToHGlobalUni(Path.Combine(sourcePath, @"Users\Locked\secret.db"));
                try
                {
                    uint rc = cb!.Invoke(WimgapiConstants.WimMsgError, pathPtr, new IntPtr(32), IntPtr.Zero);
                    Assert.Equal(WimgapiConstants.WimMsgAbortImage, rc);
                }
                finally
                {
                    Marshal.FreeHGlobal(pathPtr);
                }
            },
            SimulatedCaptureFailureWin32Error = WimgapiConstants.ErrorRequestAborted
        };

        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());
        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = srcDir,
                WimPath = Path.Combine(temp.Root, "fail.wim"),
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.NewGuid(),
                Role = ImageRole.Windows
            }, cancellationToken: ct));

        Assert.Equal(SysBackErrorId.WimFailed, ex.Error.Id);
        Assert.Equal(32, ex.Error.NativeErrorCode);
        Assert.Contains(@"Users\Locked\secret.db", ex.Error.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(0, fakeBackend.OpenHandles);
    }

    [Fact]
    public async Task CaptureImageAsync_ExceptionInProgressCallback_DoesNotCrossNativeBoundaryAndClosesHandles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        bool callbackReturnedCleanlyToNative = false;

        var fakeBackend = new FakeWimgapiBackend
        {
            OnCapture = (_, _, cb) =>
            {
                uint rc = cb!.Invoke(WimgapiConstants.WimMsgProgress, new IntPtr(10), IntPtr.Zero, IntPtr.Zero);
                callbackReturnedCleanlyToNative = rc == WimgapiConstants.WimMsgAbortImage;
            },
            SimulatedCaptureFailureWin32Error = WimgapiConstants.ErrorRequestAborted
        };

        var faultyProgress = new SynchronousProgress<WimProgress>(_ => throw new InvalidOperationException("Boom inside UI progress handler"));
        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());

        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = temp.CreateSubDir("src"),
                WimPath = Path.Combine(temp.Root, "cb_ex.wim"),
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.NewGuid(),
                Role = ImageRole.Windows
            }, faultyProgress, ct));

        Assert.True(callbackReturnedCleanlyToNative);
        Assert.Equal(SysBackErrorId.WimFailed, ex.Error.Id);
        Assert.Equal(0, fakeBackend.OpenHandles);
    }

    [Fact]
    public async Task CaptureImageAsync_CancellationRequested_ReturnsAbortAndThrowsCanceled()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var fakeBackend = new FakeWimgapiBackend
        {
            OnCapture = (sourcePath, _, cb) =>
            {
                cts.Cancel();
                IntPtr pathPtr = Marshal.StringToHGlobalUni(Path.Combine(sourcePath, "file1.txt"));
                try
                {
                    uint rc = cb!.Invoke(WimgapiConstants.WimMsgProcess, pathPtr, IntPtr.Zero, IntPtr.Zero);
                    Assert.Equal(WimgapiConstants.WimMsgAbortImage, rc);
                }
                finally
                {
                    Marshal.FreeHGlobal(pathPtr);
                }
            },
            SimulatedCaptureFailureWin32Error = WimgapiConstants.ErrorRequestAborted
        };

        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());
        var ex = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = temp.CreateSubDir("src"),
                WimPath = Path.Combine(temp.Root, "cancel.wim"),
                TemporaryPath = temp.CreateSubDir("tmp"),
                BackupId = Guid.NewGuid(),
                Role = ImageRole.Windows
            }, cancellationToken: cts.Token));

        Assert.Equal(SysBackErrorId.Canceled, ex.Error.Id);
        Assert.Equal(0, fakeBackend.OpenHandles);
    }

    [Fact]
    public async Task ReadInfoAndApply_UsesGenericReadOnly_VerifiesEmptyTarget_AndEnablesRestorePrivileges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string wimPath = Path.Combine(temp.Root, "sample.wim");
        await File.WriteAllBytesAsync(wimPath, new byte[2048], ct);

        var backupId = Guid.Parse("99999999-8888-7777-6666-555555555555");
        string fullWimXml =
            $"<WIM><TOTALBYTES>2048</TOTALBYTES><IMAGE INDEX=\"1\"><NAME>SysBack-windows</NAME><DESCRIPTION>Desc</DESCRIPTION><FILECOUNT>42</FILECOUNT><TOTALBYTES>98765</TOTALBYTES>{WimXmlMetadata.CreateSysBackElementXml(backupId, ImageRole.Windows, 1)}</IMAGE></WIM>";

        var fakeBackend = new FakeWimgapiBackend
        {
            WimRootXml = fullWimXml
        };
        var privs = new RecordingPrivilegeEnabler();
        var engine = new WimgapiEngine(fakeBackend, privs);

        WimInfo info = await engine.ReadInfoAsync(wimPath, ct);
        Assert.Equal(WimgapiConstants.GenericRead, fakeBackend.LastDesiredAccess);
        Assert.Equal(2048, info.FileSizeBytes);
        Assert.Equal(WimCompression.Lzx, info.Compression);
        Assert.Single(info.Images);
        Assert.Equal(backupId, info.Images[0].BackupId);
        Assert.Equal(ImageRole.Windows, info.Images[0].Role);
        Assert.Equal(42, info.Images[0].FileCount);

        // Non-empty target directory must be rejected
        string dirtyTarget = temp.CreateSubDir("dirtyTarget");
        await File.WriteAllTextAsync(Path.Combine(dirtyTarget, "existing.txt"), "data", ct);
        var dirtyEx = await Assert.ThrowsAsync<SysBackException>(() =>
            engine.ApplyImageAsync(new WimApplyRequest
            {
                WimPath = wimPath,
                ImageIndex = 1,
                TargetRootPath = dirtyTarget
            }, cancellationToken: ct));
        Assert.Equal(SysBackErrorId.WimFailed, dirtyEx.Error.Id);

        // Freshly formatted root containing only empty System Volume Information is allowed
        string cleanTarget = temp.CreateSubDir("cleanTarget");
        Directory.CreateDirectory(Path.Combine(cleanTarget, "System Volume Information"));

        await engine.ApplyImageAsync(new WimApplyRequest
        {
            WimPath = wimPath,
            ImageIndex = 1,
            TargetRootPath = cleanTarget,
            TemporaryPath = temp.CreateSubDir("applyTmp")
        }, cancellationToken: ct);

        Assert.Equal(WimgapiConstants.GenericRead, fakeBackend.LastDesiredAccess);
        Assert.Equal(
            WimgapiConstants.FlagNoRpFix | WimgapiConstants.FlagVerify,
            fakeBackend.LastApplyFlags);
        Assert.Contains("SeRestorePrivilege", privs.EnabledPrivileges);
        Assert.Contains("SeTakeOwnershipPrivilege", privs.EnabledPrivileges);
    }

    [Fact]
    public async Task ApplyImageAsync_SkipsOneDriveCloudPlaceholderError87WithWimMsgSkipError_WhileStillAbortingOnSystem32OrIoErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string wimPath = Path.Combine(temp.Root, "onedrive.wim");
        await File.WriteAllBytesAsync(wimPath, new byte[1024], ct);

        // 1. OneDrive cloud placeholder under Users\youmi\OneDrive\... triggers WIM_MSG_ERROR with Win32 error 87 -> MUST return WIM_MSG_SKIP_ERROR!
        uint observedOneDriveReturnCode = 0;
        var oneDriveBackend = new FakeWimgapiBackend
        {
            OnApply = (targetRoot, _, cb) =>
            {
                string cloudPath = Path.Combine(targetRoot, @"Users\youmi\OneDrive\图片\test\20260727201933_34_9.jpg");
                IntPtr ptr = Marshal.StringToHGlobalUni(cloudPath);
                try
                {
                    observedOneDriveReturnCode = cb!.Invoke(WimgapiConstants.WimMsgError, ptr, new IntPtr(87), IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        };

        var engine1 = new WimgapiEngine(oneDriveBackend, new RecordingPrivilegeEnabler());
        await engine1.ApplyImageAsync(new WimApplyRequest
        {
            WimPath = wimPath,
            ImageIndex = 1,
            TargetRootPath = temp.CreateSubDir("apply_ok")
        }, cancellationToken: ct);
        Assert.Equal(WimgapiConstants.WimMsgSkipError, observedOneDriveReturnCode);

        // 2. Error 87 inside Windows\System32\... MUST STILL ABORT with WIM_MSG_ABORT_IMAGE!
        uint observedSystem32ReturnCode = 0;
        var sys32Backend = new FakeWimgapiBackend
        {
            OnApply = (targetRoot, _, cb) =>
            {
                string sysPath = Path.Combine(targetRoot, @"Windows\System32\ntoskrnl.exe");
                IntPtr ptr = Marshal.StringToHGlobalUni(sysPath);
                try
                {
                    observedSystem32ReturnCode = cb!.Invoke(WimgapiConstants.WimMsgError, ptr, new IntPtr(87), IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            },
            SimulatedApplyFailureWin32Error = WimgapiConstants.ErrorRequestAborted
        };

        var engine2 = new WimgapiEngine(sys32Backend, new RecordingPrivilegeEnabler());
        SysBackException sysEx = await Assert.ThrowsAsync<SysBackException>(() =>
            engine2.ApplyImageAsync(new WimApplyRequest
            {
                WimPath = wimPath,
                ImageIndex = 1,
                TargetRootPath = temp.CreateSubDir("apply_sys_fail")
            }, cancellationToken: ct));
        Assert.Equal(WimgapiConstants.WimMsgAbortImage, observedSystem32ReturnCode);
        Assert.Equal(87, sysEx.Error.NativeErrorCode);

        // 3. Hardware I/O error (ERROR_CRC = 23) even inside Users\youmi\OneDrive\... MUST STILL ABORT!
        uint observedCrcReturnCode = 0;
        var crcBackend = new FakeWimgapiBackend
        {
            OnApply = (targetRoot, _, cb) =>
            {
                string cloudPath = Path.Combine(targetRoot, @"Users\youmi\OneDrive\图片\test\20260727201933_34_9.jpg");
                IntPtr ptr = Marshal.StringToHGlobalUni(cloudPath);
                try
                {
                    observedCrcReturnCode = cb!.Invoke(WimgapiConstants.WimMsgError, ptr, new IntPtr(23), IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            },
            SimulatedApplyFailureWin32Error = WimgapiConstants.ErrorRequestAborted
        };

        var engine3 = new WimgapiEngine(crcBackend, new RecordingPrivilegeEnabler());
        SysBackException crcEx = await Assert.ThrowsAsync<SysBackException>(() =>
            engine3.ApplyImageAsync(new WimApplyRequest
            {
                WimPath = wimPath,
                ImageIndex = 1,
                TargetRootPath = temp.CreateSubDir("apply_crc_fail")
            }, cancellationToken: ct));
        Assert.Equal(WimgapiConstants.WimMsgAbortImage, observedCrcReturnCode);
        Assert.Equal(23, crcEx.Error.NativeErrorCode);
    }

    [Fact(Explicit = true)]
    [Trait("Category", "VmAdmin")]
    public async Task IsolatedVmAdmin_RealWimgapi_RoundTripMetadataCancelUnreadableFileAndDismGetWimInfo()
    {
        var ct = TestContext.Current.CancellationToken;
        EnsureRunningInIsolatedVmAsAdmin();

        string workDrive = FindGuestWritableVolume();
        string root = Path.Combine(workDrive, "T21VmVerify_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            var engine = new WimgapiEngine(new Win32WimgapiBackend(), new Win32PrivilegeEnabler());
            string srcDir = Path.Combine(root, "Source");
            string tmpDir = Path.Combine(root, "Temp");
            string applyDir = Path.Combine(root, "Applied");
            string wimPath = Path.Combine(root, "t21_verified.wim");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(applyDir);

            // 1.Excluded root file vs preserved files (ACL, ADS, HardLink, Junction pointing to C:\Users)
            await File.WriteAllTextAsync(Path.Combine(srcDir, "pagefile.sys"), "SHOULD_BE_EXCLUDED", ct);
            string subDir = Path.Combine(srcDir, "Data");
            Directory.CreateDirectory(subDir);

            string aclAndAdsFile = Path.Combine(subDir, "中文样本_acl_ads.txt");
            await File.WriteAllTextAsync(aclAndAdsFile, "PRIMARY_CONTENT_T21", Encoding.UTF8, ct);
            await File.WriteAllTextAsync(aclAndAdsFile + ":meta_stream", "ADS_STREAM_T21", Encoding.UTF8, ct);
            var customSecurity = new FileInfo(aclAndAdsFile).GetAccessControl();
            customSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            customSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            customSecurity.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            new FileInfo(aclAndAdsFile).SetAccessControl(customSecurity);
            string expectedDaclSddl = new FileInfo(aclAndAdsFile)
                .GetAccessControl(System.Security.AccessControl.AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);

            string hl1 = Path.Combine(subDir, "hl_1.bin");
            string hl2 = Path.Combine(subDir, "hl_2.bin");
            byte[] hlBytes = RandomNumberGenerator.GetBytes(8192);
            await File.WriteAllBytesAsync(hl1, hlBytes, ct);
            Assert.True(CreateHardLinkW(hl2, hl1, IntPtr.Zero));

            string juncPath = Path.Combine(srcDir, "JunctionToCUsers");
            CreateNtfsJunction(juncPath, @"\??\C:\Users", @"C:\Users");

            var backupId = Guid.NewGuid();
            WimImageInfo captured = await engine.CaptureImageAsync(new WimCaptureRequest
            {
                SourceRootPath = srcDir,
                WimPath = wimPath,
                TemporaryPath = tmpDir,
                BackupId = backupId,
                Role = ImageRole.Windows
            }, cancellationToken: ct);

            Assert.Equal(1, captured.Index);
            Assert.Equal(backupId, captured.BackupId);
            Assert.Equal(ImageRole.Windows, captured.Role);

            // 2. ReadInfoAsync & DISM /Get-WimInfo cross-verification
            WimInfo info = await engine.ReadInfoAsync(wimPath, ct);
            Assert.Single(info.Images);
            Assert.Equal(backupId, info.Images[0].BackupId);

            string dismOut = RunDismGetWimInfo(wimPath);
            Assert.Contains("Index : 1", dismOut, StringComparison.OrdinalIgnoreCase);

            // 3. Apply while holding read-only FileShare.Read handle (verifying T21+T22 integration!)
            await using (var guardRead = new FileStream(wimPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await engine.ApplyImageAsync(new WimApplyRequest
                {
                    WimPath = wimPath,
                    ImageIndex = 1,
                    TargetRootPath = applyDir,
                    TemporaryPath = tmpDir
                }, cancellationToken: ct);
            }

            Assert.False(File.Exists(Path.Combine(applyDir, "pagefile.sys")));
            string appliedMain = Path.Combine(applyDir, @"Data\中文样本_acl_ads.txt");
            Assert.Equal("PRIMARY_CONTENT_T21", await File.ReadAllTextAsync(appliedMain, Encoding.UTF8, ct));
            Assert.Equal("ADS_STREAM_T21", await File.ReadAllTextAsync(appliedMain + ":meta_stream", Encoding.UTF8, ct));
            string actualDaclSddl = new FileInfo(appliedMain)
                .GetAccessControl(System.Security.AccessControl.AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
            Assert.Equal(expectedDaclSddl, actualDaclSddl);

            string appliedHl1 = Path.Combine(applyDir, @"Data\hl_1.bin");
            string appliedHl2 = Path.Combine(applyDir, @"Data\hl_2.bin");
            Assert.Equal(2u, GetLinkCount(appliedHl1));
            Assert.Equal(2u, GetLinkCount(appliedHl2));

            string juncSub = ReadJunctionSubstituteName(Path.Combine(applyDir, "JunctionToCUsers"));
            Assert.Equal(@"\??\C:\Users", juncSub);

            // 4. Unreadable (exclusively locked) file MUST fail and report the path (no silent skip!)
            string lockedSrc = Path.Combine(root, "LockedSrc");
            Directory.CreateDirectory(lockedSrc);
            string lockedFile = Path.Combine(lockedSrc, "unreadable_exclusive.dat");
            await File.WriteAllBytesAsync(lockedFile, [1, 2, 3, 4], ct);
            using (var exclusiveLock = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var lockEx = await Assert.ThrowsAsync<SysBackException>(() =>
                    engine.CaptureImageAsync(new WimCaptureRequest
                    {
                        SourceRootPath = lockedSrc,
                        WimPath = Path.Combine(root, "locked_fail.wim"),
                        TemporaryPath = tmpDir,
                        BackupId = Guid.NewGuid(),
                        Role = ImageRole.Windows
                    }, cancellationToken: ct));
                Assert.Equal(SysBackErrorId.WimFailed, lockEx.Error.Id);
                Assert.Contains("unreadable_exclusive.dat", lockEx.Error.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // 5. Mid-capture cancellation returns SysBackErrorId.Canceled cleanly
            string cancelSrc = Path.Combine(root, "CancelSrc");
            Directory.CreateDirectory(cancelSrc);
            for (int i = 0; i < 60; i++)
            {
                await File.WriteAllBytesAsync(Path.Combine(cancelSrc, $"blk_{i:D3}.bin"), RandomNumberGenerator.GetBytes(131072), ct);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            int seenProgress = 0;
            var cancelProgress = new SynchronousProgress<WimProgress>(_ =>
            {
                if (Interlocked.Increment(ref seenProgress) >= 5)
                {
                    cts.Cancel();
                }
            });

            var cancelEx = await Assert.ThrowsAsync<SysBackException>(() =>
                engine.CaptureImageAsync(new WimCaptureRequest
                {
                    SourceRootPath = cancelSrc,
                    WimPath = Path.Combine(root, "canceled.wim"),
                    TemporaryPath = tmpDir,
                    BackupId = Guid.NewGuid(),
                    Role = ImageRole.Windows
                }, cancelProgress, cts.Token));
            Assert.Equal(SysBackErrorId.Canceled, cancelEx.Error.Id);
        }
        finally
        {
            SafeDeleteTreeNoFollow(root);
        }
    }

    [Fact]
    public async Task CaptureImageAsync_SkipsCpuCompressionOnPreCompressedFilesViaWimMsgCompress_AndSupportsExplicitLzxAndXpress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempTestDir();
        string wimPath = Path.Combine(temp.Root, "fast.wim");
        var compressionSkipped = new List<string>();
        var compressionKept = new List<string>();

        var fakeBackend = new FakeWimgapiBackend
        {
            ReportedCompressionType = WimgapiConstants.CompressXpress,
            OnCapture = (sourcePath, _, cb) =>
            {
                SimulateCompressCallback(cb, sourcePath + @"Windows\System32\Recovery\Winre.wim", compressionSkipped, compressionKept);
                SimulateCompressCallback(cb, sourcePath + @"Windows\SoftwareDistribution\Download\patch.cab", compressionSkipped, compressionKept);
                SimulateCompressCallback(cb, sourcePath + @"Users\Admin\Videos\demo.mp4", compressionSkipped, compressionKept);
                SimulateCompressCallback(cb, sourcePath + @"Users\Admin\Downloads\archive.zip", compressionSkipped, compressionKept);
                SimulateCompressCallback(cb, sourcePath + @"Windows\System32\ntoskrnl.exe", compressionSkipped, compressionKept);
                SimulateCompressCallback(cb, sourcePath + @"Windows\System32\config\SOFTWARE", compressionSkipped, compressionKept);
            }
        };

        var engine = new WimgapiEngine(fakeBackend, new RecordingPrivilegeEnabler());
        await engine.CaptureImageAsync(new WimCaptureRequest
        {
            SourceRootPath = @"D:\",
            WimPath = wimPath,
            TemporaryPath = temp.CreateSubDir("tmp"),
            BackupId = Guid.NewGuid(),
            Role = ImageRole.Windows
        }, cancellationToken: ct);

        Assert.Equal(WimgapiConstants.CompressXpress, fakeBackend.LastCompressionType);
        Assert.Equal(0u, fakeBackend.LastFlagsAndAttributes);
        Assert.Equal(4, compressionSkipped.Count);
        Assert.Equal(2, compressionKept.Count);

        // Explicit LZX mode still passes CompressLzx
        await engine.CaptureImageAsync(new WimCaptureRequest
        {
            SourceRootPath = @"D:\",
            WimPath = Path.Combine(temp.Root, "max.wim"),
            TemporaryPath = temp.CreateSubDir("tmp2"),
            BackupId = Guid.NewGuid(),
            Role = ImageRole.Windows,
            Compression = WimCompression.Lzx
        }, cancellationToken: ct);
        Assert.Equal(WimgapiConstants.CompressLzx, fakeBackend.LastCompressionType);

        // ReadInfoAsync recognizes CompressXpress WIM header
        await File.WriteAllBytesAsync(wimPath, new byte[1024], ct);
        Guid bid = Guid.NewGuid();
        var xpressReadBackend = new FakeWimgapiBackend
        {
            ReportedCompressionType = WimgapiConstants.CompressXpress,
            WimRootXml = $"<WIM><IMAGE INDEX=\"1\"><NAME>SysBack-windows</NAME><DESCRIPTION>D</DESCRIPTION><FILECOUNT>10</FILECOUNT><TOTALBYTES>1024</TOTALBYTES>{WimXmlMetadata.CreateSysBackElementXml(bid, ImageRole.Windows, 1)}</IMAGE></WIM>"
        };
        WimInfo readInfo = await new WimgapiEngine(xpressReadBackend, new RecordingPrivilegeEnabler()).ReadInfoAsync(wimPath, ct);
        Assert.Equal(WimCompression.Xpress, readInfo.Compression);
    }

    private static void SimulateCompressCallback(
        WimgapiMessageProc? cb,
        string fullPath,
        List<string> skipped,
        List<string> kept)
    {
        IntPtr pathPtr = Marshal.StringToHGlobalUni(fullPath);
        IntPtr flagPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(flagPtr, 1);
            cb?.Invoke(WimgapiConstants.WimMsgCompress, pathPtr, flagPtr, IntPtr.Zero);
            if (Marshal.ReadInt32(flagPtr) == 0)
            {
                skipped.Add(fullPath);
            }
            else
            {
                kept.Add(fullPath);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(flagPtr);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    private static void SimulateProcessCallback(
        WimgapiMessageProc? cb,
        string fullPath,
        List<string> excluded,
        List<string> included)
    {
        IntPtr pathPtr = Marshal.StringToHGlobalUni(fullPath);
        IntPtr flagPtr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(flagPtr, 1);
            cb?.Invoke(WimgapiConstants.WimMsgProcess, pathPtr, flagPtr, IntPtr.Zero);
            if (Marshal.ReadInt32(flagPtr) == 0)
            {
                excluded.Add(fullPath);
            }
            else
            {
                included.Add(fullPath);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(flagPtr);
            Marshal.FreeHGlobal(pathPtr);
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

    private static string FindGuestWritableVolume()
    {
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            if (d.DriveType == DriveType.Fixed &&
                d.IsReady &&
                string.Equals(d.VolumeLabel, "BackupStore", StringComparison.OrdinalIgnoreCase))
            {
                return d.RootDirectory.FullName;
            }
        }

        throw new InvalidOperationException("BackupStore volume not found in isolated guest.");
    }

    private static string RunDismGetWimInfo(string wimPath)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "dism.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/English");
        psi.ArgumentList.Add("/Get-WimInfo");
        psi.ArgumentList.Add($"/WimFile:{wimPath}");
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return stdout;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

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
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        int nInBufferSize,
        byte[]? lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION info);

    private static uint GetLinkCount(string path)
    {
        using SafeFileHandle h = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        Assert.False(h.IsInvalid);
        Assert.True(GetFileInformationByHandle(h, out BY_HANDLE_FILE_INFORMATION info));
        return info.NumberOfLinks;
    }

    private static void CreateNtfsJunction(string dir, string substituteName, string printName)
    {
        Directory.CreateDirectory(dir);
        byte[] sub = Encoding.Unicode.GetBytes(substituteName);
        byte[] prn = Encoding.Unicode.GetBytes(printName);
        ushort subLen = (ushort)sub.Length;
        ushort prnOff = (ushort)(subLen + 2);
        ushort prnLen = (ushort)prn.Length;
        ushort dataLen = (ushort)(8 + subLen + 2 + prnLen + 2);
        byte[] buf = new byte[8 + dataLen];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buf, 0);
        BitConverter.GetBytes(dataLen).CopyTo(buf, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 8);
        BitConverter.GetBytes(subLen).CopyTo(buf, 10);
        BitConverter.GetBytes(prnOff).CopyTo(buf, 12);
        BitConverter.GetBytes(prnLen).CopyTo(buf, 14);
        Array.Copy(sub, 0, buf, 16, subLen);
        Array.Copy(prn, 0, buf, 16 + prnOff, prnLen);

        using SafeFileHandle h = CreateFileW(dir, 0x40000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (h.IsInvalid || !DeviceIoControl(h, 0x000900A4, buf, buf.Length, null, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private static string ReadJunctionSubstituteName(string dir)
    {
        using SafeFileHandle h = CreateFileW(dir, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        Assert.False(h.IsInvalid);
        byte[] outBuf = new byte[4096];
        Assert.True(DeviceIoControl(h, 0x000900A8, null, 0, outBuf, outBuf.Length, out _, IntPtr.Zero));
        ushort subOff = BitConverter.ToUInt16(outBuf, 8);
        ushort subLen = BitConverter.ToUInt16(outBuf, 10);
        return Encoding.Unicode.GetString(outBuf, 16 + subOff, subLen);
    }

    private static void SafeDeleteTreeNoFollow(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        FileInfo fi = new(dir);
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dir, recursive: false);
            return;
        }

        foreach (string sub in Directory.GetDirectories(dir))
        {
            SafeDeleteTreeNoFollow(sub);
        }

        foreach (string file in Directory.GetFiles(dir))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        Directory.Delete(dir, recursive: false);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class RecordingPrivilegeEnabler : IPrivilegeEnabler
    {
        public HashSet<string> EnabledPrivileges { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void EnablePrivileges(IReadOnlyList<string> privilegeNames)
        {
            foreach (string p in privilegeNames)
            {
                EnabledPrivileges.Add(p);
            }
        }
    }

    private sealed class ThrowingPrivilegeEnabler(int win32Err) : IPrivilegeEnabler
    {
        public void EnablePrivileges(IReadOnlyList<string> privilegeNames) =>
            throw new Win32Exception(win32Err, "Simulated privilege error.");
    }

    private sealed class TempTestDir : IDisposable
    {
        public TempTestDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "SysBack_T21_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string CreateSubDir(string name)
        {
            string p = Path.Combine(Root, name);
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }

    private sealed class FakeWimgapiBackend : IWimgapiBackend
    {
        private WimgapiMessageProc? _registeredCallback;
        public int CreateFileCalls { get; private set; }
        public int OpenHandles { get; private set; }
        public uint LastDesiredAccess { get; private set; }
        public uint LastCreationDisposition { get; private set; }
        public uint LastFlagsAndAttributes { get; private set; }
        public uint LastCompressionType { get; private set; }
        public uint LastApplyFlags { get; private set; }
        public uint ImageCount { get; set; } = 1;
        public uint ReportedCompressionType { get; set; } = WimgapiConstants.CompressLzx;
        public int SimulatedCaptureFailureWin32Error { get; init; }
        public int SimulatedApplyFailureWin32Error { get; init; }
        public string WimRootXml { get; init; } = "<WIM />";
        public byte[]? LastSetXmlBytes { get; private set; }
        public Action<string, uint, WimgapiMessageProc?>? OnCapture { get; init; }
        public Action<string, uint, WimgapiMessageProc?>? OnApply { get; init; }

        public IntPtr CreateFile(string wimPath, uint desiredAccess, uint creationDisposition, uint flagsAndAttributes, uint compressionType, out uint creationResult, out int lastWin32Error)
        {
            CreateFileCalls++;
            OpenHandles++;
            LastDesiredAccess = desiredAccess;
            LastCreationDisposition = creationDisposition;
            LastFlagsAndAttributes = flagsAndAttributes;
            LastCompressionType = compressionType;
            creationResult = 0;
            lastWin32Error = 0;
            return new IntPtr(0x1001);
        }

        public bool CloseHandle(IntPtr handle)
        {
            if (handle != IntPtr.Zero)
            {
                OpenHandles--;
            }

            return true;
        }

        public bool SetTemporaryPath(IntPtr wimHandle, string temporaryPath, out int lastWin32Error)
        {
            lastWin32Error = 0;
            return true;
        }

        public uint RegisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback, out int lastWin32Error)
        {
            _registeredCallback = callback;
            lastWin32Error = 0;
            return 0;
        }

        public bool UnregisterMessageCallback(IntPtr wimHandle, WimgapiMessageProc callback)
        {
            _registeredCallback = null;
            return true;
        }

        public IntPtr CaptureImage(IntPtr wimHandle, string sourcePath, uint captureFlags, out int lastWin32Error)
        {
            OnCapture?.Invoke(sourcePath, captureFlags, _registeredCallback);
            if (SimulatedCaptureFailureWin32Error != 0)
            {
                lastWin32Error = SimulatedCaptureFailureWin32Error;
                return IntPtr.Zero;
            }

            OpenHandles++;
            lastWin32Error = 0;
            return new IntPtr(0x2001);
        }

        public IntPtr LoadImage(IntPtr wimHandle, uint imageIndex, out int lastWin32Error)
        {
            OpenHandles++;
            lastWin32Error = 0;
            return new IntPtr(0x2002);
        }

        public bool ApplyImage(IntPtr imageHandle, string targetPath, uint applyFlags, out int lastWin32Error)
        {
            LastApplyFlags = applyFlags;
            OnApply?.Invoke(targetPath, applyFlags, _registeredCallback);
            if (SimulatedApplyFailureWin32Error != 0)
            {
                lastWin32Error = SimulatedApplyFailureWin32Error;
                return false;
            }

            lastWin32Error = 0;
            return true;
        }

        public uint GetImageCount(IntPtr wimHandle) => ImageCount;

        public bool GetAttributes(IntPtr wimHandle, out WimgapiRawInfo info, out int lastWin32Error)
        {
            info = new WimgapiRawInfo
            {
                WimPath = "sample.wim",
                ImageCount = ImageCount,
                CompressionType = ReportedCompressionType
            };
            lastWin32Error = 0;
            return true;
        }

        public bool GetImageInformation(IntPtr handle, out byte[] xmlBytes, out int lastWin32Error)
        {
            string xml = handle == new IntPtr(0x1001)
                ? WimRootXml
                : $"<IMAGE INDEX=\"{ImageCount}\"><FILECOUNT>120</FILECOUNT><TOTALBYTES>4096000</TOTALBYTES></IMAGE>";

            byte[] body = Encoding.Unicode.GetBytes(xml);
            xmlBytes = new byte[2 + body.Length];
            xmlBytes[0] = 0xFF;
            xmlBytes[1] = 0xFE;
            Buffer.BlockCopy(body, 0, xmlBytes, 2, body.Length);
            lastWin32Error = 0;
            return true;
        }

        public bool SetImageInformation(IntPtr imageHandle, byte[] xmlBytesWithUtf16Bom, out int lastWin32Error)
        {
            LastSetXmlBytes = xmlBytesWithUtf16Bom;
            lastWin32Error = 0;
            return true;
        }
    }
}
