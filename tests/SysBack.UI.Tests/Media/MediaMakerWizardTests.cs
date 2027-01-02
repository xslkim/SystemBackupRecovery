using System.Drawing;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using SysBack.App;
using SysBack.App.Media;
using SysBack.App.Services;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.Backups;
using SysBack.Windows.Media;
using Xunit;

namespace SysBack.UI.Tests.Media;

public sealed class MediaMakerWizardTests
{
    [Fact]
    public void AppAssembly_NeverReferencesShellFileDialogs()
    {
        Assembly appAssembly = typeof(MainForm).Assembly;
        using FileStream stream = File.OpenRead(appAssembly.Location);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();

        string[] forbiddenDialogTypes = ["OpenFileDialog", "SaveFileDialog", "FolderBrowserDialog", "FileDialog"];
        var violations = new List<string>();

        foreach (TypeReferenceHandle handle in reader.TypeReferences)
        {
            TypeReference tr = reader.GetTypeReference(handle);
            string typeName = reader.GetString(tr.Name);
            if (forbiddenDialogTypes.Contains(typeName, StringComparer.Ordinal))
            {
                violations.Add(typeName);
            }
        }

        Assert.Empty(violations);
        Assert.Equal("v1.0.0", MainForm.GetDisplayVersionTag());

        RunOnSta(() =>
        {
            using var fixedForm = new MainForm(new StubAppWorkspaceBackend(), new StubElevationService(isAdmin: false));
            Assert.Equal(FormBorderStyle.FixedSingle, fixedForm.FormBorderStyle);
            Assert.False(fixedForm.MaximizeBox);
        });
    }

    [Fact]
    public void EnsureHydratedRePublishDirectory_ReconstructsSelfContainedReFromDeduplicatedPackage_WithoutVssOrAppFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "SysBackHydrateRe_" + Guid.NewGuid().ToString("N")[..10]);
        string appDir = Path.Combine(tempRoot, "App");
        string reSlimDir = Path.Combine(tempRoot, "RE");
        string cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(Path.Combine(appDir, "zh-Hans"));
        Directory.CreateDirectory(reSlimDir);

        try
        {
            File.WriteAllText(Path.Combine(appDir, "coreclr.dll"), "runtime");
            File.WriteAllText(Path.Combine(appDir, "System.Windows.Forms.dll"), "winforms");
            File.WriteAllText(Path.Combine(appDir, "SysBack.Core.dll"), "core");
            File.WriteAllText(Path.Combine(appDir, "SysBack.App.exe"), "app-exe");
            File.WriteAllText(Path.Combine(appDir, "SysBack.App.dll"), "app-dll");
            File.WriteAllText(Path.Combine(appDir, "SysBack.Vss.Native.dll"), "vss-native");
            File.WriteAllText(Path.Combine(appDir, "zh-Hans", "System.Windows.Forms.resources.dll"), "zh-res");

            File.WriteAllText(Path.Combine(reSlimDir, "SysBack.RE.exe"), "re-exe");
            File.WriteAllText(Path.Combine(reSlimDir, "SysBack.RE.dll"), "re-dll");
            File.WriteAllText(Path.Combine(reSlimDir, "SysBack.RE.deps.json"), "{}");
            File.WriteAllText(Path.Combine(reSlimDir, "SysBack.RE.runtimeconfig.json"), "{}");

            string hydrated = WindowsMediaMakerBackend.EnsureHydratedRePublishDirectory(reSlimDir, appDir, cacheDir);

            Assert.NotEqual(reSlimDir, hydrated);
            Assert.True(File.Exists(Path.Combine(hydrated, "SysBack.RE.exe")));
            Assert.True(File.Exists(Path.Combine(hydrated, "SysBack.RE.dll")));
            Assert.True(File.Exists(Path.Combine(hydrated, "coreclr.dll")));
            Assert.True(File.Exists(Path.Combine(hydrated, "System.Windows.Forms.dll")));
            Assert.True(File.Exists(Path.Combine(hydrated, "SysBack.Core.dll")));
            Assert.True(File.Exists(Path.Combine(hydrated, "zh-Hans", "System.Windows.Forms.resources.dll")));

            Assert.False(File.Exists(Path.Combine(hydrated, "SysBack.Vss.Native.dll")));
            Assert.False(File.Exists(Path.Combine(hydrated, "SysBack.App.exe")));
            Assert.False(File.Exists(Path.Combine(hydrated, "SysBack.App.dll")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void Win32AuthenticodeVerifier_RejectsUnsignedOrTamperedBinary_AndAcceptsGenuineMicrosoftSignedBinary()
    {
        var verifier = new Win32AuthenticodeSignatureVerifier();
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBackT33Sig_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Unsigned synthetic PE-like file must be rejected
            string unsignedExe = Path.Combine(tempDir, "unsigned-installer.exe");
            File.WriteAllBytes(unsignedExe, [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00]);
            AuthenticodeVerificationResult unsignedRes = verifier.VerifyMicrosoftInstallerSignature(unsignedExe);
            Assert.False(unsignedRes.IsTrustedMicrosoftSignature);

            // 2. Locate an embedded Microsoft-signed binary on this machine (e.g. dotnet.exe or ADK dism.exe)
            string? genuineSignedCandidate = FindEmbeddedMicrosoftSignedBinary();
            if (genuineSignedCandidate is not null)
            {
                AuthenticodeVerificationResult genuineRes = verifier.VerifyMicrosoftInstallerSignature(genuineSignedCandidate);
                Assert.True(genuineRes.IsTrustedMicrosoftSignature, genuineRes.FailureReason);
                Assert.Contains("O=Microsoft Corporation", genuineRes.SubjectName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // 3. Copy genuine Microsoft-signed binary and flip 1 byte -> must fail Authenticode check!
                string tamperedExe = Path.Combine(tempDir, "tampered-installer.exe");
                byte[] raw = File.ReadAllBytes(genuineSignedCandidate);
                int flipIdx = raw.Length / 2;
                raw[flipIdx] ^= 0xFF;
                File.WriteAllBytes(tamperedExe, raw);

                AuthenticodeVerificationResult tamperedRes = verifier.VerifyMicrosoftInstallerSignature(tamperedExe);
                Assert.False(tamperedRes.IsTrustedMicrosoftSignature);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AdkProvisioning_RequiresConsent_AndNeverExecutesInstallerWhenDownloadInterruptedOrSignatureInvalid()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBackT33Prov_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);

        try
        {
            int executedInstallerCount = 0;

            // Case 1: Consent not granted -> rejected before download
            var downloader1 = new FakeMediaDownloader(simulateInterrupt: false);
            var sig1 = new FakeSignatureVerifier(alwaysValidMicrosoft: true);
            var service1 = new AdkProvisioningService(
                downloader1,
                sig1,
                (_, _) => { executedInstallerCount++; return Task.FromResult(0); },
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: tempDir);

            SysBackException noConsentEx = await Assert.ThrowsAsync<SysBackException>(() =>
                service1.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: false, cancellationToken: ct));
            Assert.Equal(0, downloader1.DownloadCallCount);
            Assert.Equal(0, executedInstallerCount);
            Assert.NotNull(noConsentEx.Error);

            // Case 2: Interrupted download -> installer NEVER executed
            var downloaderInterrupted = new FakeMediaDownloader(simulateInterrupt: true);
            var service2 = new AdkProvisioningService(
                downloaderInterrupted,
                sig1,
                (_, _) => { executedInstallerCount++; return Task.FromResult(0); },
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: tempDir);

            await Assert.ThrowsAsync<SysBackException>(() =>
                service2.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct));
            Assert.True(downloaderInterrupted.DownloadCallCount >= 1);
            Assert.Equal(0, executedInstallerCount);

            // Case 3: Download completes, but Authenticode signature fails -> installer NEVER executed!
            var downloaderOk = new FakeMediaDownloader(simulateInterrupt: false);
            var badSig = new FakeSignatureVerifier(alwaysValidMicrosoft: false);
            var service3 = new AdkProvisioningService(
                downloaderOk,
                badSig,
                (_, _) => { executedInstallerCount++; return Task.FromResult(0); },
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: tempDir);

            SysBackException badSigEx = await Assert.ThrowsAsync<SysBackException>(() =>
                service3.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct));
            Assert.Equal(SysBackErrorId.BackupInvalid, badSigEx.Error.Id);
            Assert.Equal(0, executedInstallerCount);

            // Case 4: Consent granted + download complete + valid Microsoft signature -> runs ONLY DeploymentTools & WinPE options with /norestart
            var recordedArgs = new List<IReadOnlyList<string>>();
            var service4 = new AdkProvisioningService(
                new FakeMediaDownloader(simulateInterrupt: false),
                new FakeSignatureVerifier(alwaysValidMicrosoft: true),
                (_, args) =>
                {
                    recordedArgs.Add(args);
                    return Task.FromResult(0);
                },
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: tempDir);

            AdkDetectionResult installed = await service4.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct);
            Assert.True(installed.IsReady);
            Assert.Equal(2, recordedArgs.Count);
            Assert.Contains("/norestart", recordedArgs[0]);
            Assert.Contains("OptionId.DeploymentTools", recordedArgs[0]);
            Assert.Contains("/norestart", recordedArgs[1]);
            Assert.Contains("OptionId.WindowsPreinstallationEnvironment", recordedArgs[1]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AdkDetectionAndDownload_HandlesOfficial26100With28000BootMgr_AndReportsExplicitDownloadPercentages()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // 1. If official ADK + WinPE Add-on is installed on this Windows host (where dism.exe=26100 and bootx64.efi=28000),
        // DetectInstalledAdkStatic MUST recognize it as ready instead of falsely rejecting 26100 != 28000!
        const string hostDism = @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\DISM\dism.exe";
        const string hostWim = @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Windows Preinstallation Environment\amd64\en-us\winpe.wim";
        if (File.Exists(hostDism) && File.Exists(hostWim))
        {
            AdkDetectionResult hostDetect = AdkProvisioningService.DetectInstalledAdkStatic();
            Assert.True(hostDetect.IsReady, $"Expected host ADK to be detected as ready, got: {hostDetect.SummaryText}");
        }

        // 2. DownloadVerifyAndInstallAdkAsync MUST report explicit download percentage (%) in StageText & Percent
        var progressReports = new List<MediaPreparationProgress>();
        var syncProgress = new SynchronousProgress<MediaPreparationProgress>(p => progressReports.Add(p));
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBackT33Pct_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);

        try
        {
            var service = new AdkProvisioningService(
                new MultiChunkFakeMediaDownloader(),
                new FakeSignatureVerifier(alwaysValidMicrosoft: true),
                (_, _) => Task.FromResult(0),
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: tempDir);

            await service.DownloadVerifyAndInstallAdkAsync(
                userAcceptedLicenseTerms: true,
                progress: syncProgress,
                cancellationToken: ct);

            Assert.Contains(
                progressReports,
                r => r.Percent is > 0 and < 100 && r.StageText.Contains('%', StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AdkProvisioning_PersistsVerifiedDownloadsInUnifiedTempCache_AndReusesAcrossVersionsWithoutRedownloading()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string sharedMachineCacheRoot = Path.Combine(Path.GetTempPath(), "SysBackT33UnifiedCache_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(sharedMachineCacheRoot);

        try
        {
            // Version N downloads adksetup.exe & adkwinpesetup.exe into the unified cache directory and does NOT delete them afterwards
            var downloaderV1 = new FakeMediaDownloader(simulateInterrupt: false);
            var serviceV1 = new AdkProvisioningService(
                downloaderV1,
                new FakeSignatureVerifier(alwaysValidMicrosoft: true),
                (_, _) => Task.FromResult(0),
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: sharedMachineCacheRoot);

            await serviceV1.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct);
            Assert.Equal(2, downloaderV1.DownloadCallCount);

            string expectedDownloadsDir = Path.Combine(sharedMachineCacheRoot, "Downloads");
            Assert.True(File.Exists(Path.Combine(expectedDownloadsDir, "adksetup.exe")));
            Assert.True(File.Exists(Path.Combine(expectedDownloadsDir, "adkwinpesetup.exe")));

            // Version N+1 (new app version unzipped elsewhere, sharing the machine's unified cache directory):
            // Cached installers pass Microsoft Authenticode verification -> ZERO network re-downloads!
            var downloaderV2 = new FakeMediaDownloader(simulateInterrupt: false);
            var serviceV2 = new AdkProvisioningService(
                downloaderV2,
                new FakeSignatureVerifier(alwaysValidMicrosoft: true),
                (_, _) => Task.FromResult(0),
                () => new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"),
                workingRootDirectory: sharedMachineCacheRoot);

            await serviceV2.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct);
            Assert.Equal(0, downloaderV2.DownloadCallCount);

            // Verify unified default cache root points deterministically to %TEMP%\SysBackCache
            Assert.Equal(Path.Combine(Path.GetTempPath(), "SysBackCache"), AdkProvisioningService.GetUnifiedTempCacheRoot());

            // Verify granular skip: if DeploymentTools is already installed on the machine, only WinPE Add-on installer runs!
            var partialInstallArgs = new List<IReadOnlyList<string>>();
            int detectCalls = 0;
            var servicePartial = new AdkProvisioningService(
                downloaderV2,
                new FakeSignatureVerifier(alwaysValidMicrosoft: true),
                (_, args) =>
                {
                    partialInstallArgs.Add(args);
                    return Task.FromResult(0);
                },
                () =>
                {
                    detectCalls++;
                    return detectCalls == 1
                        ? new AdkDetectionResult(
                            IsReady: false,
                            AdkRootPath: @"C:\FakeAdk",
                            WinPeRootPath: null,
                            AdkVersion: "10.1.26100.9457",
                            WinPeVersion: null,
                            SummaryText: "缺启动环境组件",
                            IsDeploymentToolsInstalled: true,
                            IsWinPeAddonInstalled: false)
                        : new AdkDetectionResult(
                            IsReady: true,
                            AdkRootPath: @"C:\FakeAdk",
                            WinPeRootPath: @"C:\FakePe",
                            AdkVersion: "10.1.26100.9457",
                            WinPeVersion: "10.1.26100.9457",
                            SummaryText: "已就绪",
                            IsDeploymentToolsInstalled: true,
                            IsWinPeAddonInstalled: true);
                },
                workingRootDirectory: sharedMachineCacheRoot);

            await servicePartial.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms: true, cancellationToken: ct);
            Assert.Equal(0, downloaderV2.DownloadCallCount);
            Assert.Single(partialInstallArgs);
            Assert.Contains("OptionId.WindowsPreinstallationEnvironment", partialInstallArgs[0]);
        }
        finally
        {
            if (Directory.Exists(sharedMachineCacheRoot))
            {
                Directory.Delete(sharedMachineCacheRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void PeBuildScript_NeverUsesBrokenPowerShell51CmdExeDoubleQuoting_AndHandlesProgramFilesX86Paths()
    {
        // Locate build/pe/Build-SysBackPeMedia.ps1 and SysBack.PeBuild.psm1
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, @"build\pe\Build-SysBackPeMedia.ps1")))
            {
                repoRoot = dir.FullName;
                break;
            }

            dir = dir.Parent;
        }

        Assert.NotNull(repoRoot);
        string scriptPath = Path.Combine(repoRoot!, @"build\pe\Build-SysBackPeMedia.ps1");
        string modulePath = Path.Combine(repoRoot!, @"build\pe\SysBack.PeBuild.psm1");

        string scriptText = File.ReadAllText(scriptPath);
        Assert.DoesNotContain("& cmd.exe", scriptText, StringComparison.OrdinalIgnoreCase);

        // Execute real Windows PowerShell 5.1 against Invoke-SysBackAdkBatchScript with spaces & (x86) parentheses in both script and target paths
        string sandboxDir = Path.Combine(Path.GetTempPath(), "SysBack (x86) CmdTest " + Guid.NewGuid().ToString("N")[..8]);
        string fakeKitDir = Path.Combine(sandboxDir, "Program Files (x86)", "Windows Kits", "10");
        string targetArgDir = Path.Combine(sandboxDir, "Target Folder (amd64)");
        Directory.CreateDirectory(fakeKitDir);

        try
        {
            string fakeCopype = Path.Combine(fakeKitDir, "copype.cmd");
            File.WriteAllText(
                fakeCopype,
                "@echo off\r\nif not \"%~1\"==\"amd64\" exit /b 2\r\nmkdir \"%~2\\media\\sources\"\r\necho OK>\"%~2\\media\\sources\\boot.wim\"\r\nexit /b 0\r\n",
                Encoding.ASCII);

            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                $"Import-Module '{modulePath.Replace("'", "''")}' -Force; " +
                $"Assert-SysBackBcdTextPortable -BcdEnumOutput 'device ramdisk=[locate]\\sources\\boot.wim`r`nsdipath \\boot\\boot.sdi' -StoreName 'EFI\\Microsoft\\Boot\\BCD'; " +
                $"$res = Invoke-SysBackAdkBatchScript -ScriptPath '{fakeCopype.Replace("'", "''")}' -Arguments @('amd64', '{targetArgDir.Replace("'", "''")}') -EnvironmentOverrides @{{ WinPERoot = '{fakeKitDir.Replace("'", "''")}' }}; " +
                $"if ($res.ExitCode -ne 0) {{ Write-Error $res.StandardError; exit $res.ExitCode }}");

            using var proc = System.Diagnostics.Process.Start(psi)!;
            string stdErr = proc.StandardError.ReadToEnd();
            _ = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(20_000);

            Assert.True(proc.ExitCode == 0, $"PowerShell 5.1 batch invocation failed (exit={proc.ExitCode}): {stdErr}");
            Assert.True(File.Exists(Path.Combine(targetArgDir, @"media\sources\boot.wim")));
        }
        finally
        {
            if (Directory.Exists(sandboxDir))
            {
                Directory.Delete(sandboxDir, recursive: true);
            }
        }
    }

    [Fact]
    public void MediaMakerWizard_NoAdkImportFlow_EnforcesNoDefaultSelection_FourDigitConfirm_DeviceDriftReset_AndTrialBootSafety()
    {
        RunOnSta(() =>
        {
            using var payloadSandbox = SyntheticPayloadSandbox.Create();
            var fakeMediaBackend = new FakeMediaMakerBackend(
                adkReady: false,
                syntheticPayload: payloadSandbox.VerifiedPayload,
                expectedManifestDigest: payloadSandbox.ManifestSha256Hex);

            using var mainForm = new MainForm(
                new StubAppWorkspaceBackend(),
                new StubElevationService(isAdmin: true),
                AppLaunchTask.Media,
                mediaBackend: fakeMediaBackend);

            mainForm.Size = new Size(1024, 768);
            mainForm.Show();
            Application.DoEvents();

            Assert.Equal(AppScreenKind.MediaMaker, mainForm.CurrentScreen);
            MediaMakerWizardView wizard = Assert.IsType<MediaMakerWizardView>(mainForm.ActiveMediaMaker);

            // Step M1: No ADK installed -> Next disabled until consent checked OR valid import configured; default focus on Cancel
            Assert.Equal(MediaMakerWizardStep.PrepareSource, wizard.CurrentStep);
            Assert.Null(mainForm.AcceptButton);
            Assert.Same(wizard.Shell.CancelButton, GetLeafActiveControl(mainForm));
            Assert.False(wizard.Shell.NextButton.Enabled);
            AssertNoForbiddenTermsInVisibleControls(wizard);

            // Switch to Import mode without ADK: wrong digest keeps/rejects, valid directory + 64-hex digest advances to Step M2
            wizard.SelectImportExistingPayloadMode();
            wizard.SetImportPayloadInputs(payloadSandbox.RootDirectory, payloadSandbox.ManifestSha256Hex);
            Assert.True(wizard.Shell.NextButton.Enabled);

            wizard.AdvanceStepSynchronouslyForTest();
            Assert.Equal(MediaMakerWizardStep.SelectUsbDevice, wizard.CurrentStep);
            AssertNoForbiddenTermsInVisibleControls(wizard);

            // Step M2: Default selection MUST be null; protected USB disk (with backup) cannot be selected!
            Assert.Null(wizard.SelectedUsbDiskNumber);
            Assert.False(wizard.Shell.NextButton.Enabled);
            Assert.False(wizard.TrySelectUsbCandidate(diskNumber: 2)); // Disk 2 has backup -> ineligible!
            Assert.Null(wizard.SelectedUsbDiskNumber);

            // Select eligible USB Disk 3 -> Next enabled; Refresh clears selection back to null!
            Assert.True(wizard.TrySelectUsbCandidate(diskNumber: 3));
            Assert.Equal(3, wizard.SelectedUsbDiskNumber);
            Assert.True(wizard.Shell.NextButton.Enabled);

            wizard.RefreshUsbCandidates();
            Assert.Null(wizard.SelectedUsbDiskNumber);
            Assert.False(wizard.Shell.NextButton.Enabled);

            // Re-select eligible USB Disk 3 and advance to Step M3 (Confirmation)
            Assert.True(wizard.TrySelectUsbCandidate(diskNumber: 3));
            wizard.AdvanceStepSynchronouslyForTest();
            Assert.Equal(MediaMakerWizardStep.ConfirmWipe, wizard.CurrentStep);
            AssertNoForbiddenTermsInVisibleControls(wizard);

            // Step M3: Whole-disk wipe disclosure, random 4-digit code, default focus on Cancel, AcceptButton == null
            Assert.Null(mainForm.AcceptButton);
            Assert.Same(wizard.Shell.CancelButton, GetLeafActiveControl(mainForm));
            Assert.False(wizard.Shell.NextButton.Enabled);
            Assert.NotNull(wizard.ActiveFourDigitConfirm);

            string firstCode = wizard.ActiveFourDigitConfirm!.ExpectedCode;
            wizard.ActiveFourDigitConfirm.EnterDigits(firstCode);
            Assert.True(wizard.Shell.NextButton.Enabled);

            // Simulate hot-plug / device rescan while on M3 -> MUST invalidate confirmation immediately and return to M2 unselected!
            fakeMediaBackend.BumpDeviceEnumeration();
            wizard.NotifyDeviceChanged();
            Assert.Equal(MediaMakerWizardStep.SelectUsbDevice, wizard.CurrentStep);
            Assert.Null(wizard.SelectedUsbDiskNumber);
            Assert.False(wizard.Shell.NextButton.Enabled);

            // Select Disk 3 again -> advance to M3 -> enter new 4-digit code -> execute USB write!
            Assert.True(wizard.TrySelectUsbCandidate(diskNumber: 3));
            wizard.AdvanceStepSynchronouslyForTest();
            Assert.Equal(MediaMakerWizardStep.ConfirmWipe, wizard.CurrentStep);
            wizard.ActiveFourDigitConfirm!.EnterDigits(wizard.ActiveFourDigitConfirm.ExpectedCode);
            Assert.True(wizard.Shell.NextButton.Enabled);

            wizard.AdvanceStepSynchronouslyForTest();
            Assert.Equal(MediaMakerWizardStep.Completed, wizard.CurrentStep);
            AssertNoForbiddenTermsInVisibleControls(wizard);

            // Step M5: "现在重启试启动" MUST prompt to save work & BitLocker key first; declining does NOT reboot!
            string? capturedPromptText = null;
            wizard.ConfirmTrialRebootPromptOverride = promptText =>
            {
                capturedPromptText = promptText;
                return false;
            };
            wizard.RequestTrialReboot();
            Assert.NotNull(capturedPromptText);
            Assert.Contains("保存", capturedPromptText!, StringComparison.Ordinal);
            Assert.Contains("BitLocker", capturedPromptText!, StringComparison.Ordinal);
            Assert.Equal(0, fakeMediaBackend.TrialRebootCallCount);

            // Confirming the prompt triggers advanced boot menu reboot
            wizard.ConfirmTrialRebootPromptOverride = _ => true;
            wizard.RequestTrialReboot();
            Assert.Equal(1, fakeMediaBackend.TrialRebootCallCount);

            // 1-page recovery guide text is plain Chinese with zero forbidden jargon
            string guide = wizard.BuildOnePageRecoveryGuideText();
            Assert.Contains("先检查，不改动硬盘", guide, StringComparison.Ordinal);
            Assert.Contains("BitLocker", guide, StringComparison.Ordinal);
            Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(guide));

            // Completed screen explicitly reassures user why visible USB partition only shows daily data partition (boot partition is hidden)
            string completedAllText = CollectVisibleTexts(wizard);
            Assert.Contains("隐藏保护", completedAllText, StringComparison.Ordinal);
            Assert.Contains("日常资料区", completedAllText, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void MediaMakerWizard_WriteOrReadBackFailure_DisplaysModifiedScope_AndNeverShowsCompleted()
    {
        RunOnSta(() =>
        {
            foreach (float scaleFactor in new[] { 1.0f, 2.0f })
            {
                using var payloadSandbox = SyntheticPayloadSandbox.Create();
                var fakeMediaBackend = new FakeMediaMakerBackend(
                    adkReady: true,
                    syntheticPayload: payloadSandbox.VerifiedPayload,
                    expectedManifestDigest: payloadSandbox.ManifestSha256Hex)
                {
                    SimulatedWriteFailure = new UsbMediaWriteException(
                        new SysBackError
                        {
                            Id = SysBackErrorId.BackupInvalid,
                            Phase = OperationPhase.PartitionsReady,
                            Detail = "回读核验失败：启动文件校验不一致。"
                        },
                        completedDestructiveSteps:
                        [
                            "已清空目标 U 盘原有分区表",
                            "已创建并格式化救援启动分区"
                        ])
                };

                using var mainForm = new MainForm(
                    new StubAppWorkspaceBackend(),
                    new StubElevationService(isAdmin: true),
                    AppLaunchTask.Media,
                    mediaBackend: fakeMediaBackend);

                mainForm.Size = new Size(1024, 768);
                if (scaleFactor > 1.0f)
                {
                    mainForm.Font = new Font(mainForm.Font.FontFamily, mainForm.Font.Size * scaleFactor);
                }

                mainForm.Show();
                Application.DoEvents();

                MediaMakerWizardView wizard = Assert.IsType<MediaMakerWizardView>(mainForm.ActiveMediaMaker);
                wizard.AdvanceStepSynchronouslyForTest(); // M1 -> M2
                Assert.True(wizard.TrySelectUsbCandidate(3));
                wizard.AdvanceStepSynchronouslyForTest(); // M2 -> M3
                wizard.ActiveFourDigitConfirm!.EnterDigits(wizard.ActiveFourDigitConfirm.ExpectedCode);
                wizard.AdvanceStepSynchronouslyForTest(); // M3 -> M4 -> Failed!

                Assert.Equal(MediaMakerWizardStep.Failed, wizard.CurrentStep);
                Assert.NotNull(wizard.ActiveErrorControl);
                Assert.Contains("已清空目标 U 盘原有分区表", wizard.ActiveErrorControl!.Message.DiskModificationStatus, StringComparison.Ordinal);
                Assert.Contains("已创建并格式化救援启动分区", wizard.ActiveErrorControl.Message.DiskModificationStatus, StringComparison.Ordinal);
                AssertNoForbiddenTermsInVisibleControls(wizard);
            }
        });
    }

    private static string? FindEmbeddedMicrosoftSignedBinary()
    {
        string[] candidates =
        [
            @"C:\Program Files\dotnet\dotnet.exe",
            @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\DISM\dism.exe",
            @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe"
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void AssertNoForbiddenTermsInVisibleControls(Control root)
    {
        var stack = new Stack<Control>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Control current = stack.Pop();
            if (!current.Visible)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(current.Text))
            {
                IReadOnlyList<string> bad = UiTerminologyCatalog.FindForbiddenMainUiTerms(current.Text);
                Assert.True(
                    bad.Count == 0,
                    $"Control '{current.GetType().Name}' contains forbidden technical term(s) [{string.Join(", ", bad)}] in text: '{current.Text}'");
            }

            foreach (Control child in current.Controls)
            {
                stack.Push(child);
            }
        }
    }

    private static string CollectVisibleTexts(Control root)
    {
        var sb = new StringBuilder();
        var stack = new Stack<Control>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Control current = stack.Pop();
            if (!current.Visible)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(current.Text))
            {
                sb.AppendLine(current.Text);
            }

            foreach (Control child in current.Controls)
            {
                stack.Push(child);
            }
        }

        return sb.ToString();
    }

    private static Control? GetLeafActiveControl(ContainerControl container)
    {
        Control? active = container.ActiveControl;
        while (active is ContainerControl nested && nested.ActiveControl is not null)
        {
            active = nested.ActiveControl;
        }

        return active;
    }

    [Fact]
    public void ExecutingProgressScreen_HidesAndDisablesNextAndBackButtons_WhileBuildingLocalPayloadOrProvisioningAdk()
    {
        RunOnSta(() =>
        {
            using var sandbox = SyntheticPayloadSandbox.Create();
            var adkTcs = new TaskCompletionSource<AdkDetectionResult>();
            var buildTcs = new TaskCompletionSource<VerifiedMediaPayload>();

            var backend = new FakeMediaMakerBackend(
                adkReady: false,
                syntheticPayload: sandbox.VerifiedPayload,
                expectedManifestDigest: sandbox.ManifestSha256Hex)
            {
                PendingProvisionTask = adkTcs.Task,
                PendingBuildPayloadTask = buildTcs.Task
            };

            using var form = new Form { Width = 960, Height = 660 };
            var wizard = new MediaMakerWizardView(backend, () => { });
            form.Controls.Add(wizard);
            form.Show();
            Application.DoEvents();

            // 1. Step 1 -> click Next to start ADK provisioning progress screen
            wizard.SetLicenseConsentChecked(true);
            Assert.True(wizard.Shell.NextButton.Enabled);
            wizard.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.Executing, wizard.CurrentStep);
            Assert.True(wizard.IsBusy);
            Assert.True(wizard.Shell.CancelButton.Visible);
            Assert.True(wizard.Shell.CancelButton.Enabled);
            Assert.False(wizard.Shell.BackButton.Visible);
            Assert.False(wizard.Shell.BackButton.Enabled);
            Assert.False(wizard.Shell.NextButton.Visible);
            Assert.False(wizard.Shell.NextButton.Enabled);

            // Finish ADK provisioning -> transitions to Step 2
            adkTcs.SetResult(new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已就绪"));
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.SelectUsbDevice, wizard.CurrentStep);
            Assert.True(wizard.TrySelectUsbCandidate(3));
            Assert.True(wizard.Shell.NextButton.Visible);
            Assert.True(wizard.Shell.NextButton.Enabled);

            // 2. Step 2 -> click Next to start "正在生成本机救援启动文件" progress screen
            wizard.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.Executing, wizard.CurrentStep);
            Assert.True(wizard.IsBusy);
            Assert.True(wizard.Shell.CancelButton.Visible);
            Assert.True(wizard.Shell.CancelButton.Enabled);
            Assert.False(wizard.Shell.BackButton.Visible);
            Assert.False(wizard.Shell.BackButton.Enabled);
            Assert.False(wizard.Shell.NextButton.Visible);
            Assert.False(wizard.Shell.NextButton.Enabled);

            // Finish payload generation -> transitions to Step 3 confirmation with Next disabled until 4-digit match
            buildTcs.SetResult(sandbox.VerifiedPayload);
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.ConfirmWipe, wizard.CurrentStep);
            Assert.True(wizard.Shell.NextButton.Visible);
            Assert.False(wizard.Shell.NextButton.Enabled);
        });
    }

    [Fact]
    public void UsbWriteExecutingScreen_DisplaysProminentWarningAgainstClickingWindowsFormatPopup_AndMainFormSuppressesQueryCancelAutoPlay()
    {
        RunOnSta(() =>
        {
            using var sandbox = SyntheticPayloadSandbox.Create();
            var writeTcs = new TaskCompletionSource<UsbMediaWriteResult>();
            var backend = new FakeMediaMakerBackend(
                adkReady: true,
                syntheticPayload: sandbox.VerifiedPayload,
                expectedManifestDigest: sandbox.ManifestSha256Hex)
            {
                PendingWriteTask = writeTcs.Task
            };

            using var mainForm = new MainForm(
                new StubAppWorkspaceBackend(),
                new StubElevationService(isAdmin: true),
                AppLaunchTask.Media,
                mediaBackend: backend);

            mainForm.Show();
            Application.DoEvents();

            MediaMakerWizardView wizard = Assert.IsType<MediaMakerWizardView>(mainForm.ActiveMediaMaker);
            wizard.AdvanceStepSynchronouslyForTest(); // Step 1 -> Step 2
            Assert.True(wizard.TrySelectUsbCandidate(3));
            wizard.AdvanceStepSynchronouslyForTest(); // Step 2 -> Step 3
            wizard.ActiveFourDigitConfirm!.EnterDigits(wizard.ActiveFourDigitConfirm.ExpectedCode);

            // Start USB write -> pause while progress bar is active
            wizard.Shell.NextButton.PerformClick();
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.Executing, wizard.CurrentStep);
            string executingText = CollectVisibleTexts(wizard);
            Assert.Contains("需要将其格式化", executingText, StringComparison.Ordinal);
            Assert.Contains("千万不要点", executingText, StringComparison.Ordinal);
            AssertNoForbiddenTermsInVisibleControls(wizard);

            // MainForm must return 1 to QueryCancelAutoPlay throughout MediaMaker session (even right after completion)
            uint msgId = RegisterWindowMessageForTest("QueryCancelAutoPlay");
            Assert.NotEqual(0u, msgId);
            IntPtr duringRes = SendMessageForTest(mainForm.Handle, msgId, IntPtr.Zero, IntPtr.Zero);
            Assert.Equal(new IntPtr(1), duringRes);

            writeTcs.SetResult(new UsbMediaWriteResult
            {
                Succeeded = true,
                FinalPhase = OperationPhase.FilesReadBack,
                CompletedDestructiveSteps = ["已清空目标 U 盘原有分区表", "已写入并回读核对救援启动文件"]
            });
            Application.DoEvents();

            Assert.Equal(MediaMakerWizardStep.Completed, wizard.CurrentStep);
            IntPtr afterRes = SendMessageForTest(mainForm.Handle, msgId, IntPtr.Zero, IntPtr.Zero);
            Assert.Equal(new IntPtr(1), afterRes);
        });
    }

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageForTest(string lpString);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageForTest(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new InvalidOperationException("STA UI test execution failed.", failure);
        }
    }

    private sealed class FakeMediaDownloader(bool simulateInterrupt) : IMediaFileDownloader
    {
        public int DownloadCallCount { get; private set; }

        public Task DownloadHttpsFileAsync(
            Uri httpsUri,
            string destinationFilePath,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            DownloadCallCount++;
            if (simulateInterrupt)
            {
                File.WriteAllBytes(destinationFilePath, [0x4D, 0x5A]);
                throw new IOException("模拟网络下载中途断开。");
            }

            File.WriteAllBytes(destinationFilePath, [0x4D, 0x5A, 0x01, 0x02, 0x03, 0x04]);
            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private sealed class MultiChunkFakeMediaDownloader : IMediaFileDownloader
    {
        public Task DownloadHttpsFileAsync(
            Uri httpsUri,
            string destinationFilePath,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default)
        {
            File.WriteAllBytes(destinationFilePath, new byte[4096]);
            progress?.Report(0.25);
            progress?.Report(0.60);
            progress?.Report(1.0);
            return Task.CompletedTask;
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class FakeSignatureVerifier(bool alwaysValidMicrosoft) : IAuthenticodeSignatureVerifier
    {
        public AuthenticodeVerificationResult VerifyMicrosoftInstallerSignature(string filePath) =>
            alwaysValidMicrosoft
                ? new AuthenticodeVerificationResult(true, 0, "CN=Microsoft Corporation, O=Microsoft Corporation", "CN=Microsoft Root Certificate Authority 2011", string.Empty)
                : new AuthenticodeVerificationResult(false, unchecked((int)0x800B0100), null, null, "安装包缺少有效的微软官方数字签名。");
    }

    private sealed class SyntheticPayloadSandbox : IDisposable
    {
        private SyntheticPayloadSandbox(string rootDir, VerifiedMediaPayload verified, string manifestSha)
        {
            RootDirectory = rootDir;
            VerifiedPayload = verified;
            ManifestSha256Hex = manifestSha;
        }

        public string RootDirectory { get; }

        public VerifiedMediaPayload VerifiedPayload { get; }

        public string ManifestSha256Hex { get; }

        public static SyntheticPayloadSandbox Create()
        {
            string root = Path.Combine(Path.GetTempPath(), "SysBackT33Payload_" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(root);

            var relFiles = new Dictionary<string, byte[]>
            {
                ["sources/boot.wim"] = new byte[4096],
                ["Boot/boot.sdi"] = new byte[1024],
                ["EFI/Boot/bootx64.efi"] = new byte[2048],
                ["EFI/Microsoft/Boot/BCD"] = Encoding.ASCII.GetBytes("PORTABLE_BCD_MOCK"),
                ["SysBack/media-marker.json"] = Encoding.UTF8.GetBytes("{\"mediaId\":\"11111111-2222-3333-4444-555555555555\"}")
            };

            var entries = new List<object>();
            var verifiedList = new List<VerifiedPayloadFileEntry>();
            long totalBytes = 0;

            foreach ((string rel, byte[] content) in relFiles.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, content);
                string sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                entries.Add(new { relativePath = rel, sizeBytes = (long)content.Length, sha256 = sha });
                verifiedList.Add(new VerifiedPayloadFileEntry(rel, content.Length, sha));
                totalBytes += content.Length;
            }

            byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                mediaId = "11111111-2222-3333-4444-555555555555",
                architecture = "amd64",
                winPeVersion = "10.0.26100.1",
                bootSignatureChain = "2011",
                files = entries
            });
            File.WriteAllBytes(Path.Combine(root, "payload.json"), manifestBytes);
            string manifestSha = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();

            var verifier = new PayloadVerifier(new NoOpBcdChecker());
            VerifiedMediaPayload verified = verifier.VerifyPayloadDirectory(root, manifestSha);
            return new SyntheticPayloadSandbox(root, verified, manifestSha);
        }

        public void Dispose()
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }

        private sealed class NoOpBcdChecker : IBcdPortabilityChecker
        {
            public void EnsurePayloadBcdPortable(string bcdStoreFilePath)
            {
            }
        }
    }

    private sealed class FakeMediaMakerBackend : IMediaMakerBackend
    {
        private readonly VerifiedMediaPayload _payload;
        private readonly string _expectedDigest;
        private AdkDetectionResult _adkState;
        private Guid _currentEnumId = Guid.NewGuid();

        public FakeMediaMakerBackend(
            bool adkReady,
            VerifiedMediaPayload syntheticPayload,
            string expectedManifestDigest)
        {
            _payload = syntheticPayload;
            _expectedDigest = expectedManifestDigest;
            _adkState = adkReady
                ? new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已找到配套版本的微软启动工具。")
                : new AdkDetectionResult(false, null, null, null, null, "尚未安装微软启动工具。");
        }

        public UsbMediaWriteException? SimulatedWriteFailure { get; set; }

        public Task<AdkDetectionResult>? PendingProvisionTask { get; set; }

        public Task<VerifiedMediaPayload>? PendingBuildPayloadTask { get; set; }

        public Task<UsbMediaWriteResult>? PendingWriteTask { get; set; }

        public int TrialRebootCallCount { get; private set; }

        public void BumpDeviceEnumeration() => _currentEnumId = Guid.NewGuid();

        public AdkDetectionResult DetectAdk() => _adkState;

        public Task<AdkDetectionResult> ProvisionAdkAsync(
            bool userAcceptedLicenseTerms,
            IProgress<MediaPreparationProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!userAcceptedLicenseTerms)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.Canceled,
                    Phase = OperationPhase.Verified,
                    Detail = "未同意许可条款。"
                });
            }

            if (PendingProvisionTask is not null)
            {
                return CompletePendingProvisionAsync(PendingProvisionTask);
            }

            _adkState = new AdkDetectionResult(true, @"C:\FakeAdk", @"C:\FakePe", "10.1.26100.9457", "10.1.26100.9457", "已安装微软启动工具。");
            return Task.FromResult(_adkState);
        }

        private async Task<AdkDetectionResult> CompletePendingProvisionAsync(Task<AdkDetectionResult> pending)
        {
            _adkState = await pending.ConfigureAwait(false);
            return _adkState;
        }

        public Task<VerifiedMediaPayload> BuildLocalPayloadAsync(
            string? optionalDriversDirectory,
            bool use2023BootSignature,
            IProgress<MediaPreparationProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            PendingBuildPayloadTask ?? Task.FromResult(_payload);

        public Task<VerifiedMediaPayload> ImportAndVerifyPayloadAsync(
            string payloadDirectoryPath,
            string independentManifestSha256,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(independentManifestSha256.Trim(), _expectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = "64 位独立校验码不匹配。"
                });
            }

            return Task.FromResult(_payload);
        }

        public MediaUsbScanSnapshot ScanUsbCandidates(string? activePayloadDirectory)
        {
            const long gib = 1024L * 1024 * 1024;
            var snapshot = new DeviceSnapshot
            {
                EnumerationId = _currentEnumId,
                EnumeratedUtc = DateTimeOffset.UtcNow,
                Disks =
                [
                    new DiskInfo
                    {
                        DiskNumber = 0,
                        UniqueId = "NVME-SYS-0001",
                        Model = "Internal System SSD",
                        BusType = StorageBusType.Nvme,
                        PartitionStyle = PartitionStyle.Gpt,
                        SizeBytes = 512 * gib,
                        LogicalSectorSize = 512,
                        PhysicalSectorSize = 4096,
                        IsDynamic = false,
                        IsStorageSpaces = false,
                        IsVirtual = false,
                        IsReadOnly = false,
                        IsOffline = false,
                        IsSystem = true,
                        IsBoot = true,
                        Partitions = []
                    },
                    new DiskInfo
                    {
                        DiskNumber = 2,
                        UniqueId = "USB-BACKUP-2222",
                        Model = "WD Elements 外置备份硬盘",
                        BusType = StorageBusType.Usb,
                        PartitionStyle = PartitionStyle.Gpt,
                        SizeBytes = 500 * gib,
                        LogicalSectorSize = 512,
                        PhysicalSectorSize = 4096,
                        IsDynamic = false,
                        IsStorageSpaces = false,
                        IsVirtual = false,
                        IsReadOnly = false,
                        IsOffline = false,
                        IsSystem = false,
                        IsBoot = false,
                        Partitions =
                        [
                            new PartitionInfo
                            {
                                PartitionNumber = 1,
                                OffsetBytes = 1048576,
                                LengthBytes = 499 * gib,
                                TypeGuid = LayoutConstants.GptBasicDataTypeGuid,
                                UniqueGuid = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                                IsReadOnly = false
                            }
                        ]
                    },
                    new DiskInfo
                    {
                        DiskNumber = 3,
                        UniqueId = "USB-STICK-CC33",
                        Model = "SanDisk Ultra USB 3.0",
                        BusType = StorageBusType.Usb,
                        PartitionStyle = PartitionStyle.Mbr,
                        SizeBytes = 32 * gib,
                        LogicalSectorSize = 512,
                        PhysicalSectorSize = 512,
                        IsDynamic = false,
                        IsStorageSpaces = false,
                        IsVirtual = false,
                        IsReadOnly = false,
                        IsOffline = false,
                        IsSystem = false,
                        IsBoot = false,
                        Partitions =
                        [
                            new PartitionInfo
                            {
                                PartitionNumber = 1,
                                OffsetBytes = 1048576,
                                LengthBytes = 31 * gib,
                                IsReadOnly = false
                            }
                        ]
                    }
                ],
                Volumes =
                [
                    new VolumeInfo
                    {
                        VolumePath = @"\\?\Volume{22222222-0000-0000-0000-000000000000}\",
                        DriveLetter = 'E',
                        MountPoints = [@"E:\"],
                        Label = "备份盘",
                        FileSystem = "NTFS",
                        SizeBytes = 499 * gib,
                        FreeBytes = 300 * gib,
                        IsReadOnly = false,
                        IsOffline = false,
                        BitLockerState = BitLockerState.NotEncrypted,
                        DiskExtents = [new VolumeDiskExtent { DiskNumber = 2, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 499 * gib }]
                    },
                    new VolumeInfo
                    {
                        VolumePath = @"\\?\Volume{33333333-0000-0000-0000-000000000000}\",
                        DriveLetter = 'F',
                        MountPoints = [@"F:\"],
                        Label = "优盘",
                        FileSystem = "NTFS",
                        SizeBytes = 31 * gib,
                        FreeBytes = 30 * gib,
                        IsReadOnly = false,
                        IsOffline = false,
                        BitLockerState = BitLockerState.NotEncrypted,
                        DiskExtents = [new VolumeDiskExtent { DiskNumber = 3, PartitionNumber = 1, OffsetBytes = 1048576, LengthBytes = 31 * gib }]
                    }
                ]
            };

            var backupLoc = new DetectedBackupLocation
            {
                DiskNumber = 2,
                VolumeRange = new ByteRange(1048576, 499 * gib),
                BackupId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                IsSuspectedResidual = false
            };

            var candidates = new List<MediaUsbCandidateViewModel>
            {
                new(
                    DiskNumber: 2,
                    DisplayTitle: "WD Elements 外置备份硬盘 · 500.0 GB",
                    SerialSummary: "****2222",
                    ExistingPartitionsSummary: "E: 备份盘 (499.0 GB)",
                    IsEligible: false,
                    RejectionReason: "该移动硬盘存有系统备份（E:\\SysBack），为保护备份文件已禁止清空。",
                    ExistingSegments: [new DiskBarSegmentViewModel("E: 备份盘", "499.0 GB", 499 * gib, DiskSegmentImpactKind.Preserved)]),
                new(
                    DiskNumber: 3,
                    DisplayTitle: "SanDisk Ultra USB 3.0 · 32.0 GB",
                    SerialSummary: "****CC33",
                    ExistingPartitionsSummary: "F: 优盘 (31.0 GB) · 未发现系统备份",
                    IsEligible: true,
                    RejectionReason: null,
                    ExistingSegments: [new DiskBarSegmentViewModel("F: 优盘", "31.0 GB", 31 * gib, DiskSegmentImpactKind.Cleared)])
            };

            return new MediaUsbScanSnapshot(
                Snapshot: snapshot,
                Candidates: candidates,
                AllDetectedBackups: [backupLoc],
                RunningProgramDiskNumbers: [0],
                TemporaryWorkingDiskNumbers: [0],
                PayloadSourceDiskNumbers: [0]);
        }

        public Task<UsbMediaWriteResult> ExecuteUsbWriteAsync(
            DeviceSnapshot confirmedSnapshot,
            VerifiedMediaPayload verifiedPayload,
            string? independentExpectedManifestSha256,
            OperationPlan usbPlan,
            Confirmation confirmation,
            IProgress<UsbWriteProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (SimulatedWriteFailure is not null)
            {
                throw SimulatedWriteFailure;
            }

            ConfirmationManager.ValidateForExecution(
                usbPlan,
                confirmation,
                confirmedSnapshot,
                new ConfirmedSourceIdentity.MediaPayload(verifiedPayload.Identity));

            if (PendingWriteTask is not null)
            {
                return PendingWriteTask;
            }

            progress?.Report(new UsbWriteProgress(OperationPhase.FilesReadBack, "救援 U 盘制作并回读核对完成。", 1.0));
            return Task.FromResult(new UsbMediaWriteResult
            {
                Succeeded = true,
                FinalPhase = OperationPhase.FilesReadBack,
                CompletedDestructiveSteps = ["已清空目标 U 盘原有分区表", "已写入并回读核对救援启动文件"]
            });
        }

        public IReadOnlyList<BrowserVolumeItem> GetBrowsableLocalVolumes() =>
            [new BrowserVolumeItem(@"D:\", "D: 本地资料盘", IsSelectable: true)];

        public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath) => [];

        public void RestartToAdvancedBootMenu() => TrialRebootCallCount++;
    }

    private sealed class StubElevationService(bool isAdmin) : IElevationService
    {
        public bool IsRunningAsAdministrator => isAdmin;

        public ElevationLaunchOutcome TryRelaunchElevated(AppLaunchTask task) => ElevationLaunchOutcome.Started;
    }

    private sealed class StubAppWorkspaceBackend : IAppWorkspaceBackend
    {
        public string ActiveWindowsRootPath => @"C:\Windows";

        public DeviceSnapshot EnumerateDevices(CancellationToken cancellationToken = default) =>
            new() { EnumerationId = Guid.NewGuid(), EnumeratedUtc = DateTimeOffset.UtcNow, Disks = [], Volumes = [] };

        public BackupPreflightInspection InspectBackupPreflight(OnlineBackupRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<OnlineBackupResult> ExecuteOnlineBackupAsync(OnlineBackupRequest request, string? userNote, IProgress<OnlineBackupProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IReadOnlyList<DiscoveredBackupItem> DiscoverBackups(string? explicitCatalogDirectory = null) => [];

        public IReadOnlyList<InvalidBackupDirectoryEntry> GetLastInvalidBackupEntries() => [];

        public Task VerifyBackupFullAsync(string backupDirectoryPath, IProgress<BackupVerificationProgress>? progress = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<BackupDeletionPlan> PrepareDeleteBackupAsync(string backupDirectoryPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public BackupDeletionResult ExecuteDeleteBackup(BackupDeletionPlan plan) =>
            throw new NotSupportedException();

        public IReadOnlyList<BrowserVolumeItem> GetBrowsableVolumes(bool forBackupTarget) => [];

        public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath) => [];
    }
}
