using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using SysBack.Core.Diagnostics;

namespace SysBack.App.Media;

/// <summary>
/// 基于 Win32 <c>WinVerifyTrust</c> 的安装包嵌入式 Authenticode 数字签名校验器（PLAN.md §4.1、TASKS.md T33）。
/// 不仅要求 Windows 信任链校验成功（hr == 0），而且强制核对签名者叶证书与根证书均归属 Microsoft Corporation，
/// 杜绝下载中断、文件篡改或非微软第三方证书冒充安装程序。
/// </summary>
public sealed class Win32AuthenticodeSignatureVerifier : IAuthenticodeSignatureVerifier
{
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private static readonly HashSet<string> TrustedMicrosoftRootThumbprints = new(StringComparer.OrdinalIgnoreCase)
    {
        "8F43288AD272F3103B6FB1428485EA3014C0BCFE", // Microsoft Root Certificate Authority 2011
        "3B1EFD3A66EA28B16697394703A72CA340A05BD5", // Microsoft Root Certificate Authority 2010
        "CDD4EEAE6000AC7F40C3802C171E30148030C072", // Microsoft Root Certificate Authority
        "A43489159A520F0D93D032CCAF37E7FE20A8B419"  // Microsoft Root Authority
    };

    public AuthenticodeVerificationResult VerifyMicrosoftInstallerSignature(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(
                false,
                unchecked((int)0x80092003),
                null,
                null,
                "待核验的安装程序文件不存在。");
        }

        var fi = new FileInfo(filePath);
        if (fi.Length < 64)
        {
            return new AuthenticodeVerificationResult(
                false,
                unchecked((int)0x800B0100),
                null,
                null,
                "待核验的安装程序文件不完整或已损坏。");
        }

        IntPtr filePathPtr = Marshal.StringToCoTaskMemUni(Path.GetFullPath(filePath));
        IntPtr fileInfoPtr = IntPtr.Zero;

        var wvtData = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = WTD_CHOICE_FILE,
            dwStateAction = WTD_STATEACTION_VERIFY,
            dwProvFlags = WTD_SAFER_FLAG | WTD_CACHE_ONLY_URL_RETRIEVAL
        };

        Guid actionId = WinTrustActionGenericVerifyV2;
        bool stateOpened = false;

        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);
            wvtData.pFile = fileInfoPtr;

            int hr = WinVerifyTrust(new IntPtr(-1), ref actionId, ref wvtData);
            stateOpened = wvtData.hWVTStateData != IntPtr.Zero;

            if (hr != 0)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    hr,
                    null,
                    null,
                    $"安装程序未能通过微软官方数字签名校验（错误码 0x{hr:X8}）。");
            }

            IntPtr provData = WTHelperProvDataFromStateData(wvtData.hWVTStateData);
            if (provData == IntPtr.Zero)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    unchecked((int)0x800B0100),
                    null,
                    null,
                    "无法读取安装程序的数字签名证书链。");
            }

            IntPtr provSigner = WTHelperGetProvSignerFromChain(provData, 0, fCounterSigner: false, dwCounterSigner: 0);
            if (provSigner == IntPtr.Zero)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    unchecked((int)0x800B0100),
                    null,
                    null,
                    "安装程序缺少主签名者证书信息。");
            }

            CRYPT_PROVIDER_SGNR signerStruct = Marshal.PtrToStructure<CRYPT_PROVIDER_SGNR>(provSigner);
            if (signerStruct.csCertChain < 2)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    unchecked((int)0x800B010A),
                    null,
                    null,
                    "安装程序数字签名证书链不完整。");
            }

            IntPtr leafProvCertPtr = WTHelperGetProvCertFromChain(provSigner, 0);
            IntPtr rootProvCertPtr = WTHelperGetProvCertFromChain(provSigner, signerStruct.csCertChain - 1);
            if (leafProvCertPtr == IntPtr.Zero || rootProvCertPtr == IntPtr.Zero)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    unchecked((int)0x800B010A),
                    null,
                    null,
                    "无法提取签名者叶证书或根证书。");
            }

            CRYPT_PROVIDER_CERT leafProvCert = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(leafProvCertPtr);
            CRYPT_PROVIDER_CERT rootProvCert = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(rootProvCertPtr);

            using var leafCert = new X509Certificate2(leafProvCert.pCert);
            using var rootCert = new X509Certificate2(rootProvCert.pCert);

            string leafSubject = leafCert.Subject ?? string.Empty;
            string rootSubject = rootCert.Subject ?? string.Empty;
            string rootThumb = rootCert.Thumbprint ?? string.Empty;

            bool isMicrosoftLeaf = HasExactOrganizationRdn(leafCert.SubjectName, "Microsoft Corporation") &&
                                   HasExactOrganizationRdn(leafCert.IssuerName, "Microsoft Corporation");

            bool isMicrosoftRoot = TrustedMicrosoftRootThumbprints.Contains(rootThumb) ||
                                   (HasExactOrganizationRdn(rootCert.SubjectName, "Microsoft Corporation") &&
                                    rootSubject.Contains("Microsoft Root", StringComparison.OrdinalIgnoreCase));

            if (!isMicrosoftLeaf || !isMicrosoftRoot)
            {
                return new AuthenticodeVerificationResult(
                    false,
                    unchecked((int)0x800B0109),
                    leafSubject,
                    rootSubject,
                    "该安装程序不是由微软公司（Microsoft Corporation）官方签发的，已拒绝运行。");
            }

            return new AuthenticodeVerificationResult(
                true,
                0,
                leafSubject,
                rootSubject,
                string.Empty);
        }
        finally
        {
            if (stateOpened)
            {
                wvtData.dwStateAction = WTD_STATEACTION_CLOSE;
                _ = WinVerifyTrust(new IntPtr(-1), ref actionId, ref wvtData);
            }

            if (fileInfoPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(fileInfoPtr);
            }

            if (filePathPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(filePathPtr);
            }
        }
    }

    private const uint WTD_UI_NONE = 2;

    private static bool HasExactOrganizationRdn(X500DistinguishedName dn, string expectedOrg)
    {
        foreach (X500RelativeDistinguishedName rdn in dn.EnumerateRelativeDistinguishedNames())
        {
            if (rdn.HasMultipleElements)
            {
                continue;
            }

            string? oid = rdn.GetSingleElementType().Value;
            if (string.Equals(oid, "2.5.4.10", StringComparison.Ordinal))
            {
                string? val = rdn.GetSingleElementValue();
                if (string.Equals(val?.Trim(), expectedOrg, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_SAFER_FLAG = 0x00000100;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME_RAW
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_SGNR
    {
        public uint cbStruct;
        public FILETIME_RAW sftVerifyAsOf;
        public uint csCertChain;
        public IntPtr pasCertChain;
        public uint dwSignerType;
        public IntPtr psSigner;
        public uint dwError;
        public uint csCounterSigners;
        public IntPtr pasCounterSigners;
        public IntPtr pChainContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
        public int fCommercial;
        public int fTrustedRoot;
        public int fSelfSigned;
        public int fTestCert;
        public uint dwRevokedReason;
        public uint dwConfidence;
        public uint dwError;
        public IntPtr pTrustListContext;
        public int fTrustListSignerCert;
        public IntPtr pCtlContext;
        public uint dwCtlError;
        public int fIsCyclic;
        public IntPtr pChainElement;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        [In] ref Guid pgActionID,
        [In, Out] ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner,
        uint dwCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(
        IntPtr pSgnr,
        uint idxCert);
}

/// <summary>
/// 严格仅允许 HTTPS 的流式文件下载器（写入 <c>.part</c> 临时文件，核对长度后再原子落盘）。
/// </summary>
public sealed class HttpsMediaFileDownloader : IMediaFileDownloader
{
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(30)
    };

    public async Task DownloadHttpsFileAsync(
        Uri httpsUri,
        string destinationFilePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpsUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        if (!string.Equals(httpsUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = "出于安全要求，仅允许从 HTTPS 官方加密地址下载安装程序。"
            });
        }

        string fullDest = Path.GetFullPath(destinationFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
        string partPath = fullDest + ".part";

        if (File.Exists(partPath))
        {
            File.Delete(partPath);
        }

        try
        {
            using HttpResponseMessage response = await SharedHttpClient
                .GetAsync(httpsUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();
            long? expectedLen = response.Content.Headers.ContentLength;

            long totalRead = 0;
            byte[] buffer = new byte[131072];

            await using (Stream netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;

                    if (expectedLen is long len && len > 0)
                    {
                        progress?.Report(Math.Clamp((double)totalRead / len, 0.0, 1.0));
                    }
                }

                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (totalRead <= 0 || (expectedLen is long exp && totalRead != exp))
            {
                throw new IOException($"下载文件长度不完整（已接收 {totalRead} 字节，预期 {expectedLen?.ToString() ?? "未知"} 字节）。");
            }

            if (File.Exists(fullDest))
            {
                File.Delete(fullDest);
            }

            File.Move(partPath, fullDest);
        }
        catch
        {
            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch
            {
                // ignore temp cleanup failure
            }

            throw;
        }
    }
}

/// <summary>
/// 微软启动工具（Windows ADK + WinPE 附加组件）本机检测、用户授权下载、微软签名校验与按需静默安装服务（PLAN.md §4.1、TASKS.md T33）。
/// </summary>
public sealed class AdkProvisioningService
{
    public static readonly Uri OfficialAdkSetupUri = new("https://go.microsoft.com/fwlink/?linkid=2289980");
    public static readonly Uri OfficialWinPeAddonSetupUri = new("https://go.microsoft.com/fwlink/?linkid=2289981");
    public const string OfficialManualGuideUrl = "https://learn.microsoft.com/zh-cn/windows-hardware/get-started/adk-install";

    private static readonly string[] RequiredOcCabs =
    [
        "WinPE-WMI.cab",
        "WinPE-NetFX.cab",
        "WinPE-Scripting.cab",
        "WinPE-PowerShell.cab",
        "WinPE-StorageWMI.cab",
        "WinPE-SecureStartup.cab"
    ];

    private readonly IMediaFileDownloader _downloader;
    private readonly IAuthenticodeSignatureVerifier _signatureVerifier;
    private readonly Func<string, IReadOnlyList<string>, Task<int>> _installerRunner;
    private readonly Func<AdkDetectionResult> _adkDetector;
    private readonly Uri _adkSetupUri;
    private readonly Uri _winPeSetupUri;
    private readonly string? _workingRootDirectory;

    public AdkProvisioningService(
        IMediaFileDownloader? downloader = null,
        IAuthenticodeSignatureVerifier? signatureVerifier = null,
        Func<string, IReadOnlyList<string>, Task<int>>? installerRunner = null,
        Func<AdkDetectionResult>? adkDetector = null,
        Uri? adkSetupUri = null,
        Uri? winPeSetupUri = null,
        string? workingRootDirectory = null)
    {
        _downloader = downloader ?? new HttpsMediaFileDownloader();
        _signatureVerifier = signatureVerifier ?? new Win32AuthenticodeSignatureVerifier();
        _installerRunner = installerRunner ?? RunProcessWithArgListAsync;
        _adkDetector = adkDetector ?? DetectInstalledAdkStatic;
        _adkSetupUri = adkSetupUri ?? OfficialAdkSetupUri;
        _winPeSetupUri = winPeSetupUri ?? OfficialWinPeAddonSetupUri;
        _workingRootDirectory = workingRootDirectory;
    }

    public AdkDetectionResult DetectInstalledAdk() => _adkDetector();

    public async Task<AdkDetectionResult> DownloadVerifyAndInstallAdkAsync(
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
                Advice = "请先阅读并勾选同意微软启动工具的许可条款，或改用另一台电脑生成的启动文件目录。",
                Detail = "User has not accepted the Microsoft deployment tools license terms."
            });
        }

        string tempWorkDir = !string.IsNullOrWhiteSpace(_workingRootDirectory)
            ? Path.Combine(Path.GetFullPath(_workingRootDirectory), "AdkSetup_" + Guid.NewGuid().ToString("N")[..8])
            : Path.Combine(Path.GetTempPath(), "SysBackAdkSetup_" + Guid.NewGuid().ToString("N")[..10]);

        Directory.CreateDirectory(tempWorkDir);
        string adkExePath = Path.Combine(tempWorkDir, "adksetup.exe");
        string winPeExePath = Path.Combine(tempWorkDir, "adkwinpesetup.exe");

        try
        {
            // 1. Download adksetup.exe
            progress?.Report(new MediaPreparationProgress("正在从微软官方地址下载部署工具引导程序…", 10));
            try
            {
                var p1 = new Progress<double>(f =>
                    progress?.Report(new MediaPreparationProgress("正在下载部署工具引导程序…", 10 + (int)(f * 15))));
                await _downloader.DownloadHttpsFileAsync(_adkSetupUri, adkExePath, p1, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Advice = $"网络下载未完成，未运行任何安装程序。请检查网络连接后重试，或参考 {OfficialManualGuideUrl} 手动准备。",
                    Detail = $"Failed to download adksetup.exe: {ex.Message}"
                }, ex);
            }

            // 2. Verify Microsoft Authenticode signature on adksetup.exe BEFORE running it!
            progress?.Report(new MediaPreparationProgress("正在核对部署工具引导程序的微软官方数字签名…", 28));
            AuthenticodeVerificationResult adkSig = _signatureVerifier.VerifyMicrosoftInstallerSignature(adkExePath);
            if (!adkSig.IsTrustedMicrosoftSignature)
            {
                SafeDeleteFile(adkExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = adkSig.WinVerifyTrustHr,
                    Phase = OperationPhase.Verified,
                    Advice = "下载的安装程序未能通过微软官方数字签名校验，程序已拒绝执行安装。请检查网络环境是否存在劫持，或从微软官方网站手动下载核对。",
                    Detail = adkSig.FailureReason
                });
            }

            // 3. Download adkwinpesetup.exe
            progress?.Report(new MediaPreparationProgress("正在从微软官方地址下载救援环境附加组件引导程序…", 35));
            try
            {
                var p2 = new Progress<double>(f =>
                    progress?.Report(new MediaPreparationProgress("正在下载救援环境附加组件引导程序…", 35 + (int)(f * 15))));
                await _downloader.DownloadHttpsFileAsync(_winPeSetupUri, winPeExePath, p2, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Advice = $"附加组件引导程序下载中断，未运行任何安装程序。请检查网络连接后重试，或参考 {OfficialManualGuideUrl} 手动准备。",
                    Detail = $"Failed to download adkwinpesetup.exe: {ex.Message}"
                }, ex);
            }

            // 4. Verify Microsoft Authenticode signature on adkwinpesetup.exe BEFORE running it!
            progress?.Report(new MediaPreparationProgress("正在核对救援环境附加组件引导程序的微软官方数字签名…", 53));
            AuthenticodeVerificationResult peSig = _signatureVerifier.VerifyMicrosoftInstallerSignature(winPeExePath);
            if (!peSig.IsTrustedMicrosoftSignature)
            {
                SafeDeleteFile(adkExePath);
                SafeDeleteFile(winPeExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = peSig.WinVerifyTrustHr,
                    Phase = OperationPhase.Verified,
                    Advice = "下载的附加组件安装程序未能通过微软官方数字签名校验，程序已拒绝执行安装。",
                    Detail = peSig.FailureReason
                });
            }

            // 5. Install ONLY OptionId.DeploymentTools without restarting
            progress?.Report(new MediaPreparationProgress("正在安装微软部署工具组件（不自动重启电脑，请耐心等待）…", 60));
            int adkExit = await _installerRunner(
                adkExePath,
                ["/quiet", "/norestart", "/features", "OptionId.DeploymentTools"]).ConfigureAwait(false);

            if (adkExit is not (0 or 3010))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = adkExit,
                    Phase = OperationPhase.Verified,
                    Advice = "部署工具组件安装未成功完成，请确认系统盘剩余空间大于 5 GB 后重试。",
                    Detail = $"adksetup.exe exited with code {adkExit}."
                });
            }

            // 6. Install ONLY OptionId.WindowsPreinstallationEnvironment without restarting
            progress?.Report(new MediaPreparationProgress("正在安装微软救援启动环境附加组件（不自动重启电脑）…", 80));
            int peExit = await _installerRunner(
                winPeExePath,
                ["/quiet", "/norestart", "/features", "OptionId.WindowsPreinstallationEnvironment"]).ConfigureAwait(false);

            if (peExit is not (0 or 3010))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = peExit,
                    Phase = OperationPhase.Verified,
                    Advice = "救援启动环境附加组件安装未成功完成，请确认系统盘剩余空间充足且版本配套。",
                    Detail = $"adkwinpesetup.exe exited with code {peExit}."
                });
            }

            progress?.Report(new MediaPreparationProgress("正在核对已安装的微软启动工具完整性…", 96));
            AdkDetectionResult postCheck = _adkDetector();
            if (!postCheck.IsReady)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.VersionUnsupported,
                    Phase = OperationPhase.Verified,
                    Advice = "组件安装结束，但未检测到完整配套的微软启动工具文件，请参考官方手动步骤核查。",
                    Detail = postCheck.SummaryText
                });
            }

            progress?.Report(new MediaPreparationProgress("微软启动工具准备完成。", 100));
            return postCheck;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempWorkDir))
                {
                    Directory.Delete(tempWorkDir, recursive: true);
                }
            }
            catch
            {
                // ignore temp dir cleanup failure
            }
        }
    }

    public static AdkDetectionResult DetectInstalledAdkStatic()
    {
        string? kitsRoot = TryReadKitsRootFromRegistry()
            ?? @"C:\Program Files (x86)\Windows Kits\10\";

        string adkRoot = Path.Combine(kitsRoot, "Assessment and Deployment Kit");
        string deployRoot = Path.Combine(adkRoot, "Deployment Tools");
        string winPeRoot = Path.Combine(adkRoot, "Windows Preinstallation Environment");

        string dismExe = Path.Combine(deployRoot, @"amd64\DISM\dism.exe");
        string oscdimgExe = Path.Combine(deployRoot, @"amd64\Oscdimg\oscdimg.exe");
        string copypeCmd = Path.Combine(winPeRoot, "copype.cmd");
        string baseWim = Path.Combine(winPeRoot, @"amd64\en-us\winpe.wim");
        string ocsDir = Path.Combine(winPeRoot, @"amd64\WinPE_OCs");

        if (!File.Exists(dismExe) || !File.Exists(oscdimgExe))
        {
            return new AdkDetectionResult(
                false,
                null,
                null,
                null,
                null,
                "本机尚未安装微软启动工具（部署组件）。");
        }

        if (!File.Exists(copypeCmd) || !File.Exists(baseWim) || !Directory.Exists(ocsDir))
        {
            return new AdkDetectionResult(
                false,
                adkRoot,
                null,
                TryGetProductBuildVersion(dismExe),
                null,
                "已检测到部分部署工具，但尚未安装配套的救援启动环境附加组件。");
        }

        foreach (string cab in RequiredOcCabs)
        {
            if (!File.Exists(Path.Combine(ocsDir, cab)))
            {
                return new AdkDetectionResult(
                    false,
                    adkRoot,
                    winPeRoot,
                    null,
                    null,
                    "本机微软启动工具缺少必需的存储或加密支撑组件包。");
            }
        }

        if (!File.Exists(Path.Combine(ocsDir, @"zh-cn\lp.cab")))
        {
            return new AdkDetectionResult(
                false,
                adkRoot,
                winPeRoot,
                null,
                null,
                "本机微软启动工具缺少简体中文界面语言支撑包。");
        }

        string? dismVer = TryGetFileBuildNumber(dismExe, out int dismBuild);
        string? peSetenv = Path.Combine(deployRoot, "DandISetEnv.bat");
        int peBuild = TryDetectWinPeBuildNumber(winPeRoot) ?? dismBuild;
        string peVerText = $"{10}.{1}.{peBuild}";

        if (dismBuild > 0 && peBuild > 0 && dismBuild != peBuild)
        {
            return new AdkDetectionResult(
                false,
                adkRoot,
                winPeRoot,
                dismVer,
                peVerText,
                $"本机部署工具（版本 {dismBuild}）与启动环境附加组件（版本 {peBuild}）版本不配套，需要安装相同版本。");
        }

        _ = peSetenv;
        return new AdkDetectionResult(
            true,
            adkRoot,
            winPeRoot,
            dismVer ?? "10.1.26100",
            peVerText,
            "已在本机找到配套版本的微软启动工具，可直接生成救援启动文件。");
    }

    private static string? TryReadKitsRootFromRegistry()
    {
        string[] subKeys =
        [
            @"SOFTWARE\WOW6432Node\Microsoft\Windows Kits\Installed Roots",
            @"SOFTWARE\Microsoft\Windows Kits\Installed Roots"
        ];

        foreach (string keyPath in subKeys)
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key?.GetValue("KitsRoot10") is string val && !string.IsNullOrWhiteSpace(val) && Directory.Exists(val))
                {
                    return val;
                }
            }
            catch
            {
                // ignore registry access errors
            }
        }

        return null;
    }

    private static string? TryGetProductBuildVersion(string filePath) =>
        TryGetFileBuildNumber(filePath, out _);

    private static string? TryGetFileBuildNumber(string filePath, out int buildNumber)
    {
        buildNumber = 0;
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(filePath);
            buildNumber = info.FileBuildPart;
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }
        catch
        {
            return null;
        }
    }

    private static int? TryDetectWinPeBuildNumber(string winPeRoot)
    {
        try
        {
            string mediaBootMgr = Path.Combine(winPeRoot, @"amd64\Media\EFI\Boot\bootx64.efi");
            if (File.Exists(mediaBootMgr))
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(mediaBootMgr);
                if (info.FileBuildPart > 0)
                {
                    return info.FileBuildPart;
                }
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static async Task<int> RunProcessWithArgListAsync(string exeFullPath, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(exeFullPath),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exeFullPath)) ?? Environment.SystemDirectory
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"未能启动安装程序进程：{exeFullPath}");
        await proc.WaitForExitAsync().ConfigureAwait(false);
        return proc.ExitCode;
    }

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore
        }
    }
}
