using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using SysBack.Core.Diagnostics;
using SysBack.UI.Controls;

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

        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, httpsUri);
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        using HttpResponseMessage response = await SharedHttpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            SafeDeletePartFile(partPath);
            existingBytes = 0;
            using var retryReq = new HttpRequestMessage(HttpMethod.Get, httpsUri);
            using HttpResponseMessage retryResp = await SharedHttpClient
                .SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            await WriteResponseStreamToPartAndCommitAsync(retryResp, partPath, fullDest, existingBytes: 0, progress, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await WriteResponseStreamToPartAndCommitAsync(response, partPath, fullDest, existingBytes, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WriteResponseStreamToPartAndCommitAsync(
        HttpResponseMessage response,
        string partPath,
        string fullDest,
        long existingBytes,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();

        bool isPartialResume = response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
        long? contentLen = response.Content.Headers.ContentLength;
        long? totalExpectedBytes = isPartialResume
            ? (contentLen is long cl ? existingBytes + cl : null)
            : contentLen;

        long totalRead = isPartialResume ? existingBytes : 0;
        FileMode fileMode = isPartialResume ? FileMode.Append : FileMode.Create;
        byte[] buffer = new byte[131072];

        await using (Stream netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var fs = new FileStream(partPath, fileMode, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough))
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

                if (totalExpectedBytes is long len && len > 0)
                {
                    progress?.Report(Math.Clamp((double)totalRead / len, 0.0, 1.0));
                }
            }

            await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (totalRead <= 0 || (totalExpectedBytes is long exp && totalRead != exp))
        {
            if (totalExpectedBytes is long expected && totalRead > expected)
            {
                SafeDeletePartFile(partPath);
            }

            throw new IOException($"下载文件长度不完整（已接收 {totalRead} 字节，预期 {totalExpectedBytes?.ToString() ?? "未知"} 字节）。");
        }

        if (File.Exists(fullDest))
        {
            File.Delete(fullDest);
        }

        File.Move(partPath, fullDest);
    }

    private static void SafeDeletePartFile(string partPath)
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
            // ignore cleanup failure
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

    public static string GetUnifiedTempCacheRoot() =>
        Path.Combine(Path.GetTempPath(), "SysBackCache");

    public string ResolveDownloadsCacheDirectory() =>
        !string.IsNullOrWhiteSpace(_workingRootDirectory)
            ? Path.Combine(Path.GetFullPath(_workingRootDirectory), "Downloads")
            : Path.Combine(GetUnifiedTempCacheRoot(), "Downloads");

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

        string downloadsCacheDir = ResolveDownloadsCacheDirectory();
        Directory.CreateDirectory(downloadsCacheDir);
        if (string.IsNullOrWhiteSpace(_workingRootDirectory))
        {
            TryCleanupLegacyRandomAdkTempFolders();
        }

        string adkExePath = Path.Combine(downloadsCacheDir, "adksetup.exe");
        string winPeExePath = Path.Combine(downloadsCacheDir, "adkwinpesetup.exe");
        DateTimeOffset overallStartUtc = DateTimeOffset.UtcNow;

        static IReadOnlyList<ProgressStageBadge> BuildStages(int activeStep) =>
        [
            new("1. 下载并核验官方引导程序", activeStep > 1, activeStep == 1),
            new("2. 下载并安装启动环境文件", activeStep > 2, activeStep == 2),
            new("3. 核对工具完整性", activeStep > 3, activeStep == 3),
        ];

        // 1 & 2. Reuse cached adksetup.exe if already present and passes Microsoft Authenticode verification; otherwise download & verify
        bool reusedCachedAdkExe = File.Exists(adkExePath) &&
                                  _signatureVerifier.VerifyMicrosoftInstallerSignature(adkExePath).IsTrustedMicrosoftSignature;
        if (reusedCachedAdkExe)
        {
            progress?.Report(new MediaPreparationProgress(
                "已复用本机临时缓存的部署工具引导程序（10%）…",
                10,
                TransferMetricsText: "[✓] 已命中本机临时缓存并通过微软官方数字签名核对",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: false));
        }
        else
        {
            SafeDeleteFile(adkExePath);
            progress?.Report(new MediaPreparationProgress(
                "正在连接微软官方地址下载启动工具引导程序（2%）…",
                2,
                TransferMetricsText: "正在建立加密连接…",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: true));
            try
            {
                var p1 = new SynchronousForwardingProgress<double>(f =>
                {
                    int subPct = Math.Clamp((int)Math.Round(f * 100.0), 0, 100);
                    int totalPct = 2 + (int)Math.Round(f * 7.0);
                    progress?.Report(new MediaPreparationProgress(
                        $"正在下载部署工具引导程序（{subPct}%）…",
                        totalPct,
                        TransferMetricsText: $"引导程序下载进度 {subPct}%（缓存在本机临时目录）",
                        ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                        Stages: BuildStages(1),
                        IsNetworkDownload: true));
                });
                await _downloader.DownloadHttpsFileAsync(_adkSetupUri, adkExePath, p1, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SafeDeleteFile(adkExePath);
                throw;
            }
            catch (Exception ex)
            {
                SafeDeleteFile(adkExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Advice = "网络下载未完成，未运行任何安装程序（已下载片段保留在本机临时缓存中，重试时可续传）。",
                    Detail = $"Failed to download adksetup.exe: {ex.Message}"
                }, ex);
            }

            progress?.Report(new MediaPreparationProgress(
                "正在核对部署工具引导程序的微软官方数字签名（10%）…",
                10,
                TransferMetricsText: "[✓] 引导程序已下载，正在核验数字签名",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: true));
            AuthenticodeVerificationResult adkSig = _signatureVerifier.VerifyMicrosoftInstallerSignature(adkExePath);
            if (!adkSig.IsTrustedMicrosoftSignature)
            {
                SafeDeleteFile(adkExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = adkSig.WinVerifyTrustHr,
                    Phase = OperationPhase.Verified,
                    Advice = "下载的安装程序未能通过微软官方数字签名核对，程序已清理异常文件并拒绝安装。",
                    Detail = adkSig.FailureReason
                });
            }
        }

        // 3 & 4. Reuse cached adkwinpesetup.exe if already present and passes Microsoft Authenticode verification; otherwise download & verify
        bool reusedCachedPeExe = File.Exists(winPeExePath) &&
                                 _signatureVerifier.VerifyMicrosoftInstallerSignature(winPeExePath).IsTrustedMicrosoftSignature;
        if (reusedCachedPeExe)
        {
            progress?.Report(new MediaPreparationProgress(
                "已复用本机临时缓存的救援环境引导程序（19%）…",
                19,
                TransferMetricsText: "[✓] 已命中本机临时缓存并通过微软官方数字签名核对",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: false));
        }
        else
        {
            SafeDeleteFile(winPeExePath);
            progress?.Report(new MediaPreparationProgress(
                "正在下载救援环境附加组件引导程序（11%）…",
                11,
                TransferMetricsText: "[✓] 部署引导程序签名有效",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: true));
            try
            {
                var p2 = new SynchronousForwardingProgress<double>(f =>
                {
                    int subPct = Math.Clamp((int)Math.Round(f * 100.0), 0, 100);
                    int totalPct = 11 + (int)Math.Round(f * 7.0);
                    progress?.Report(new MediaPreparationProgress(
                        $"正在下载救援环境引导程序（{subPct}%）…",
                        totalPct,
                        TransferMetricsText: $"附加引导程序下载进度 {subPct}%（缓存在本机临时目录）",
                        ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                        Stages: BuildStages(1),
                        IsNetworkDownload: true));
                });
                await _downloader.DownloadHttpsFileAsync(_winPeSetupUri, winPeExePath, p2, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SafeDeleteFile(winPeExePath);
                throw;
            }
            catch (Exception ex)
            {
                SafeDeleteFile(winPeExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Advice = "附加组件引导程序下载中断，未运行任何安装程序（已下载片段保留在本机临时缓存中，重试时可续传）。",
                    Detail = $"Failed to download adkwinpesetup.exe: {ex.Message}"
                }, ex);
            }

            progress?.Report(new MediaPreparationProgress(
                "正在核对救援环境引导程序的微软官方数字签名（19%）…",
                19,
                TransferMetricsText: "[✓] 引导程序已全部下载，正在核验数字签名",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(1),
                IsNetworkDownload: true));
            AuthenticodeVerificationResult peSig = _signatureVerifier.VerifyMicrosoftInstallerSignature(winPeExePath);
            if (!peSig.IsTrustedMicrosoftSignature)
            {
                SafeDeleteFile(winPeExePath);
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = peSig.WinVerifyTrustHr,
                    Phase = OperationPhase.Verified,
                    Advice = "下载的附加组件安装程序未能通过微软官方数字签名核对，程序已清理异常文件并拒绝安装。",
                    Detail = peSig.FailureReason
                });
            }
        }

        AdkDetectionResult preInstallCheck = _adkDetector();

        // 5. Download & install ONLY OptionId.DeploymentTools (~260 MB, mapped to 20% -> 35%), skipping if already installed on this PC
        if (!preInstallCheck.IsDeploymentToolsInstalled)
        {
            int adkExit = await RunInstallerWithLiveByteProgressAsync(
                installerTaskFactory: () => _installerRunner(
                    adkExePath,
                    ["/quiet", "/norestart", "/features", "OptionId.DeploymentTools"]),
                phaseLabel: "部署工具组件",
                expectedTotalBytes: 260L * 1024 * 1024,
                percentStart: 20,
                percentEnd: 35,
                overallStartUtc: overallStartUtc,
                stages: BuildStages(2),
                progress: progress,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (adkExit is not (0 or 3010))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = adkExit,
                    Phase = OperationPhase.Verified,
                    Advice = "部署工具组件下载或安装未完成，请确认网络连接稳定且系统盘剩余空间大于 5 GB 后重试。",
                    Detail = $"adksetup.exe exited with code {adkExit}."
                });
            }
        }
        else
        {
            progress?.Report(new MediaPreparationProgress(
                "本机部署工具组件已安装，跳过重复下载（35%）…",
                35,
                TransferMetricsText: "[✓] 已直接复用本机已安装的部署工具组件",
                ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                Stages: BuildStages(2),
                IsNetworkDownload: false));
        }

        // 6. Download & install ONLY OptionId.WindowsPreinstallationEnvironment (~3,100 MB, mapped to 36% -> 95%), skipping if already installed
        if (!preInstallCheck.IsWinPeAddonInstalled)
        {
            int peExit = await RunInstallerWithLiveByteProgressAsync(
                installerTaskFactory: () => _installerRunner(
                    winPeExePath,
                    ["/quiet", "/norestart", "/features", "OptionId.WindowsPreinstallationEnvironment"]),
                phaseLabel: "救援启动环境文件",
                expectedTotalBytes: 3100L * 1024 * 1024,
                percentStart: 36,
                percentEnd: 95,
                overallStartUtc: overallStartUtc,
                stages: BuildStages(2),
                progress: progress,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (peExit is not (0 or 3010))
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    NativeErrorCode = peExit,
                    Phase = OperationPhase.Verified,
                    Advice = "救援启动环境组件下载或安装未完成，请确认网络畅通且系统盘剩余空间充足后重试。",
                    Detail = $"adkwinpesetup.exe exited with code {peExit}."
                });
            }
        }

        progress?.Report(new MediaPreparationProgress(
            "正在核对已安装的微软启动工具完整性（97%）…",
            97,
            TransferMetricsText: "[✓] 组件准备完成，正在核对文件",
            ElapsedOrEtaText: FormatElapsed(overallStartUtc),
            Stages: BuildStages(3),
            IsNetworkDownload: false));
        AdkDetectionResult postCheck = _adkDetector();
        if (!postCheck.IsReady)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.Verified,
                Advice = "启动工具安装已完成，但未检测到完整配套的组件文件，请检查系统盘空间后重新准备。",
                Detail = postCheck.SummaryText
            });
        }

        progress?.Report(new MediaPreparationProgress(
            "微软启动工具准备完成（100%）。",
            100,
            TransferMetricsText: "[✓] 全部启动组件已就绪（安装包已保留在本机临时缓存目录）",
            ElapsedOrEtaText: FormatElapsed(overallStartUtc),
            Stages: BuildStages(4),
            IsNetworkDownload: false));
        return postCheck;
    }

    private static void TryCleanupLegacyRandomAdkTempFolders()
    {
        try
        {
            foreach (string legacyDir in Directory.EnumerateDirectories(Path.GetTempPath(), "SysBackAdkSetup_*"))
            {
                try
                {
                    Directory.Delete(legacyDir, recursive: true);
                }
                catch
                {
                    // ignore locked legacy temp dir
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    public static AdkDetectionResult DetectInstalledAdkStatic()
    {
        string kitsRoot = TryReadKitsRootFromRegistry()
            ?? @"C:\Program Files (x86)\Windows Kits\10\";
        return DetectInstalledAdkFromKitsRoot(kitsRoot, allowRegistryVersionFallback: true);
    }

    public static AdkDetectionResult DetectInstalledAdkFromKitsRoot(string kitsRoot, bool allowRegistryVersionFallback = false)
    {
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
                "本机尚未安装微软启动工具。");
        }

        if (!File.Exists(copypeCmd) || !File.Exists(baseWim) || !Directory.Exists(ocsDir))
        {
            return new AdkDetectionResult(
                false,
                adkRoot,
                null,
                TryGetProductBuildVersion(dismExe),
                null,
                "已找到部署组件，但尚未安装配套的救援启动环境组件。",
                IsDeploymentToolsInstalled: true,
                IsWinPeAddonInstalled: false);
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
                    "本机微软启动工具缺少必需的存储或加密组件包。",
                    IsDeploymentToolsInstalled: true,
                    IsWinPeAddonInstalled: false);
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
                "本机微软启动工具缺少简体中文语言包。",
                IsDeploymentToolsInstalled: true,
                IsWinPeAddonInstalled: false);
        }

        string? dismVer = TryGetFileBuildNumber(dismExe, out int dismBuild);

        // Read the authoritative WinPE OS build directly from winpe.wim's WIM XML header (<VERSION><BUILD>26100</BUILD>)
        // (matching SysBack.PeBuild.psm1; NEVER use bootx64.efi FileBuildPart because Microsoft ships serviced 28000 bootx64.efi inside 26100 ADK!)
        int? wimBuild = TryDetectWinPeWimBuildNumber(baseWim);
        if (wimBuild is null && allowRegistryVersionFallback)
        {
            wimBuild = TryReadInstalledWinPeKitBuildFromRegistry();
        }

        int peBuild = wimBuild ?? dismBuild;
        string peVerText = $"10.1.{peBuild}";

        if (dismBuild > 0 && peBuild > 0 && dismBuild != peBuild)
        {
            return new AdkDetectionResult(
                false,
                adkRoot,
                winPeRoot,
                dismVer,
                peVerText,
                $"本机部署工具（版本 {dismBuild}）与启动环境附加组件（版本 {peBuild}）版本不一致，请安装配套版本。",
                IsDeploymentToolsInstalled: false,
                IsWinPeAddonInstalled: false);
        }

        return new AdkDetectionResult(
            true,
            adkRoot,
            winPeRoot,
            dismVer ?? "10.1.26100",
            peVerText,
            "本机微软启动工具已就绪，可直接生成救援启动文件。",
            IsDeploymentToolsInstalled: true,
            IsWinPeAddonInstalled: true);
    }

    private static int? TryDetectWinPeWimBuildNumber(string winPeWimPath)
    {
        try
        {
            using FileStream fs = File.OpenRead(winPeWimPath);
            if (fs.Length < 208)
            {
                return null;
            }

            Span<byte> header = stackalloc byte[208];
            fs.ReadExactly(header);

            // Verify "MSWIM\0\0\0" magic
            if (header[0] != (byte)'M' || header[1] != (byte)'S' || header[2] != (byte)'W' ||
                header[3] != (byte)'I' || header[4] != (byte)'M')
            {
                return null;
            }

            // RESHDR_DISK_SHORT for XML metadata sits at offset 72 in WIMHEADER_V1_PACKED:
            // bytes 72..79: 7-byte size + 1-byte flags; bytes 80..87: 8-byte file offset.
            long xmlByteLength = BitConverter.ToInt64(header[72..80]) & 0x00FFFFFFFFFFFFFFL;
            long xmlOffset = BitConverter.ToInt64(header[80..88]);

            if (xmlByteLength <= 0 || xmlByteLength > 4 * 1024 * 1024 || xmlOffset <= 0 || xmlOffset + xmlByteLength > fs.Length)
            {
                return null;
            }

            byte[] xmlBytes = new byte[xmlByteLength];
            fs.Position = xmlOffset;
            fs.ReadExactly(xmlBytes);

            string xmlText = Encoding.Unicode.GetString(xmlBytes).TrimStart('\uFEFF').TrimEnd('\0');
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 262_144,
                MaxCharactersFromEntities = 1024,
            };

            using var stringReader = new StringReader(xmlText);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var doc = XDocument.Load(xmlReader, LoadOptions.None);
            string? buildStr = doc.Root?
                .Element("IMAGE")?
                .Element("WINDOWS")?
                .Element("VERSION")?
                .Element("BUILD")?
                .Value;

            return int.TryParse(buildStr?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int build) && build > 0
                ? build
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static int? TryReadInstalledWinPeKitBuildFromRegistry()
    {
        try
        {
            using RegistryKey? uninstRoot = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstRoot is null)
            {
                return null;
            }

            foreach (string subName in uninstRoot.GetSubKeyNames())
            {
                using RegistryKey? sub = uninstRoot.OpenSubKey(subName);
                string? displayName = sub?.GetValue("DisplayName") as string;
                if (string.Equals(displayName, "Windows PE wims (DesktopEditions)", StringComparison.OrdinalIgnoreCase) &&
                    sub?.GetValue("DisplayVersion") is string verStr &&
                    Version.TryParse(verStr.Trim(), out Version? parsedVer) &&
                    parsedVer.Build > 0)
                {
                    return parsedVer.Build;
                }
            }
        }
        catch
        {
            // ignore registry errors
        }

        return null;
    }

    private static async Task<int> RunInstallerWithLiveByteProgressAsync(
        Func<Task<int>> installerTaskFactory,
        string phaseLabel,
        long expectedTotalBytes,
        int percentStart,
        int percentEnd,
        DateTimeOffset overallStartUtc,
        IReadOnlyList<ProgressStageBadge> stages,
        IProgress<MediaPreparationProgress>? progress,
        CancellationToken cancellationToken)
    {
        string kitsDir = Path.Combine(
            TryReadKitsRootFromRegistry() ?? @"C:\Program Files (x86)\Windows Kits\10\",
            "Assessment and Deployment Kit");
        string packageCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Package Cache");

        long baselineBytes = SafeSumDirectoryBytes(kitsDir) + SafeSumDirectoryBytes(packageCacheDir);
        long highWaterDeltaBytes = 0;
        long previousSampleDelta = 0;
        DateTimeOffset previousSampleUtc = DateTimeOffset.UtcNow;

        progress?.Report(new MediaPreparationProgress(
            $"正在下载并安装{phaseLabel}（{percentStart}%）…",
            percentStart,
            TransferMetricsText: $"准备下载（预计约 {FormatMegabytes(expectedTotalBytes)}）",
            ElapsedOrEtaText: FormatElapsed(overallStartUtc),
            Stages: stages,
            IsNetworkDownload: true));

        Task<int> installTask = installerTaskFactory();
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        Task monitorTask = Task.Run(async () =>
        {
            int tick = 0;
            while (!installTask.IsCompleted && !monitorCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, monitorCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (installTask.IsCompleted)
                {
                    break;
                }

                tick++;
                DateTimeOffset now = DateTimeOffset.UtcNow;
                long currentTotal = SafeSumDirectoryBytes(kitsDir) + SafeSumDirectoryBytes(packageCacheDir);
                long rawDelta = Math.Max(0, currentTotal - baselineBytes);
                if (rawDelta > highWaterDeltaBytes)
                {
                    highWaterDeltaBytes = rawDelta;
                }

                double sec = Math.Max(0.2, (now - previousSampleUtc).TotalSeconds);
                double speedBytesPerSec = Math.Max(0, highWaterDeltaBytes - previousSampleDelta) / sec;
                previousSampleDelta = highWaterDeltaBytes;
                previousSampleUtc = now;

                double byteFraction = expectedTotalBytes > 0
                    ? Math.Clamp((double)highWaterDeltaBytes / expectedTotalBytes, 0.0, 0.97)
                    : 0.0;

                // Even while waiting on MSI registration / initial connection, gently advance up to 15% of the span so users see live progress
                double timeFloorFraction = Math.Min(0.15, tick * 0.008);
                double effectiveFraction = Math.Max(byteFraction, timeFloorFraction);

                int mappedPct = percentStart + (int)Math.Round(effectiveFraction * (percentEnd - percentStart));
                mappedPct = Math.Clamp(mappedPct, percentStart, percentEnd);

                string transferInfo = highWaterDeltaBytes > 512 * 1024
                    ? (speedBytesPerSec > 100 * 1024
                        ? $"已下载并写入 {FormatMegabytes(highWaterDeltaBytes)} / 约 {FormatMegabytes(expectedTotalBytes)} · {FormatMegabytes((long)speedBytesPerSec)}/s"
                        : $"已下载并写入 {FormatMegabytes(highWaterDeltaBytes)} / 约 {FormatMegabytes(expectedTotalBytes)}")
                    : $"正在从微软服务器获取安装包（预计约 {FormatMegabytes(expectedTotalBytes)}）";

                progress?.Report(new MediaPreparationProgress(
                    $"正在下载并安装{phaseLabel}（{mappedPct}%）…",
                    mappedPct,
                    TransferMetricsText: transferInfo,
                    ElapsedOrEtaText: FormatElapsed(overallStartUtc),
                    Stages: stages,
                    IsNetworkDownload: true));
            }
        }, CancellationToken.None);

        try
        {
            return await installTask.ConfigureAwait(false);
        }
        finally
        {
            await monitorCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await monitorTask.ConfigureAwait(false);
            }
            catch
            {
                // ignore monitor shutdown
            }
        }
    }

    private static long SafeSumDirectoryBytes(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return 0;
            }

            long total = 0;
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (string file in Directory.EnumerateFiles(directoryPath, "*", opts))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    // file in transient state
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatMegabytes(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb >= 100
            ? string.Create(CultureInfo.InvariantCulture, $"{mb:N0} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
    }

    private static string FormatElapsed(DateTimeOffset startUtc)
    {
        TimeSpan elapsed = DateTimeOffset.UtcNow - startUtc;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return string.Create(CultureInfo.InvariantCulture, $"已用时 {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}");
    }

    private sealed class SynchronousForwardingProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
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
