using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;

namespace SysBack.Windows.Imaging;

/// <summary>
/// 基于系统 <c>wimgapi.dll</c> 的 WIM 捕获、追加、元数据读取与应用引擎（PLAN.md §3.6 与 S1 结论）。
/// </summary>
public sealed class WimgapiEngine : IWimEngine
{
    private static readonly string[] CapturePrivileges =
    [
        "SeBackupPrivilege",
        "SeSecurityPrivilege"
    ];

    private static readonly string[] ApplyPrivileges =
    [
        "SeBackupPrivilege",
        "SeSecurityPrivilege",
        "SeRestorePrivilege",
        "SeTakeOwnershipPrivilege"
    ];

    private readonly IWimgapiBackend _backend;
    private readonly IPrivilegeEnabler _privilegeEnabler;

    public WimgapiEngine(IWimgapiBackend backend, IPrivilegeEnabler privilegeEnabler)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(privilegeEnabler);
        _backend = backend;
        _privilegeEnabler = privilegeEnabler;
    }

    public static WimgapiEngine CreateDefault() =>
        new(new Win32WimgapiBackend(), new Win32PrivilegeEnabler());

    public Task<WimImageInfo> CaptureImageAsync(
        WimCaptureRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateNonEmptyPath(request.SourceRootPath, nameof(request.SourceRootPath));
        ValidateNonEmptyPath(request.WimPath, nameof(request.WimPath));
        ValidateNonEmptyPath(request.TemporaryPath, nameof(request.TemporaryPath));

        if (request.BackupId == Guid.Empty)
        {
            throw new ArgumentException("BackupId must not be empty.", nameof(request));
        }

        return ExecuteCaptureOrAppendAsync(
            WimOperation.Capture,
            request.SourceRootPath,
            request.WimPath,
            request.TemporaryPath,
            request.BackupId,
            request.Role,
            request.Compression,
            createNewWim: true,
            progress,
            cancellationToken);
    }

    public Task<WimImageInfo> AppendImageAsync(
        WimAppendRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateNonEmptyPath(request.SourceRootPath, nameof(request.SourceRootPath));
        ValidateNonEmptyPath(request.WimPath, nameof(request.WimPath));
        ValidateNonEmptyPath(request.TemporaryPath, nameof(request.TemporaryPath));

        if (request.BackupId == Guid.Empty)
        {
            throw new ArgumentException("BackupId must not be empty.", nameof(request));
        }

        return ExecuteCaptureOrAppendAsync(
            WimOperation.Append,
            request.SourceRootPath,
            request.WimPath,
            request.TemporaryPath,
            request.BackupId,
            request.Role,
            WimCompression.Xpress,
            createNewWim: false,
            progress,
            cancellationToken);
    }

    public async Task<WimInfo> ReadInfoAsync(
        string wimPath,
        CancellationToken cancellationToken = default)
    {
        ValidateNonEmptyPath(wimPath, nameof(wimPath));
        ThrowIfCanceled(cancellationToken, "WIM metadata read canceled before starting.");

        return await Task.Run(() =>
        {
            string fullPath = Path.GetFullPath(wimPath);
            if (!File.Exists(fullPath))
            {
                throw CreateWimFailed(2, $"WIM file does not exist: '{Path.GetFileName(fullPath)}'.");
            }

            long fileSize = new FileInfo(fullPath).Length;

            // Open strictly with GENERIC_READ so VerifiedBackup holding FileShare.Read never conflicts (S1 #4).
            IntPtr hWim = _backend.CreateFile(
                fullPath,
                WimgapiConstants.GenericRead,
                WimgapiConstants.OpenExisting,
                0,
                0,
                out _,
                out int openErr);
            if (hWim == IntPtr.Zero)
            {
                throw CreateWimFailed(openErr, $"WIMCreateFile(read) failed with Win32 error {openErr}.");
            }

            try
            {
                if (!_backend.GetAttributes(hWim, out WimgapiRawInfo rawInfo, out int attrErr))
                {
                    throw CreateWimFailed(attrErr, $"WIMGetAttributes failed with Win32 error {attrErr}.");
                }

                WimCompression parsedCompression = rawInfo.CompressionType switch
                {
                    WimgapiConstants.CompressXpress => WimCompression.Xpress,
                    WimgapiConstants.CompressLzx => WimCompression.Lzx,
                    _ => throw CreateBackupInvalid(
                        $"Unsupported WIM compression type {rawInfo.CompressionType}; only XPRESS and LZX are supported.")
                };

                if (!_backend.GetImageInformation(hWim, out byte[] xmlBytes, out int xmlErr))
                {
                    throw CreateWimFailed(xmlErr, $"WIMGetImageInformation failed with Win32 error {xmlErr}.");
                }

                WimXmlDocument parsed = WimXmlMetadata.Parse(xmlBytes);
                if (rawInfo.ImageCount != parsed.Images.Count)
                {
                    throw CreateBackupInvalid(
                        $"WIM header image count ({rawInfo.ImageCount}) conflicts with XML image count ({parsed.Images.Count}).");
                }

                var images = parsed.Images
                    .Select(img => new WimImageInfo
                    {
                        Index = img.Index,
                        BackupId = img.BackupId,
                        Role = img.Role,
                        Name = img.Name,
                        Description = img.Description,
                        FileCount = img.FileCount,
                        UncompressedSizeBytes = img.TotalBytes
                    })
                    .ToArray();

                return new WimInfo
                {
                    WimPath = fullPath,
                    FileSizeBytes = fileSize,
                    Compression = parsedCompression,
                    Images = images
                };
            }
            finally
            {
                _backend.CloseHandle(hWim);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task ApplyImageAsync(
        WimApplyRequest request,
        IProgress<WimProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateNonEmptyPath(request.WimPath, nameof(request.WimPath));
        ValidateNonEmptyPath(request.TargetRootPath, nameof(request.TargetRootPath));
        if (request.ImageIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "ImageIndex must be >= 1.");
        }

        ThrowIfCanceled(cancellationToken, "WIM apply canceled before starting.");

        await Task.Run(() =>
        {
            EnsurePrivilegesOrThrow(ApplyPrivileges);

            string fullWimPath = Path.GetFullPath(request.WimPath);
            if (!File.Exists(fullWimPath))
            {
                throw CreateWimFailed(2, "Target WIM file for apply was not found.");
            }

            EnsureTargetDirectoryExistsAndEmpty(request.TargetRootPath);

            // Open strictly with GENERIC_READ + FLAG_VERIFY (compatible with VerifiedBackup FileShare.Read).
            IntPtr hWim = _backend.CreateFile(
                fullWimPath,
                WimgapiConstants.GenericRead,
                WimgapiConstants.OpenExisting,
                WimgapiConstants.FlagVerify,
                0,
                out _,
                out int openErr);
            if (hWim == IntPtr.Zero)
            {
                throw CreateWimFailed(openErr, $"WIMCreateFile(apply read) failed with Win32 error {openErr}.");
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(request.TemporaryPath))
                {
                    Directory.CreateDirectory(request.TemporaryPath);
                    if (!_backend.SetTemporaryPath(hWim, request.TemporaryPath, out int tmpErr))
                    {
                        throw CreateWimFailed(tmpErr, $"WIMSetTemporaryPath failed with Win32 error {tmpErr}.");
                    }
                }

                var cbState = new CallbackState(
                    WimOperation.Apply,
                    request.TargetRootPath.TrimEnd('\\'),
                    enableCaptureExclusions: false,
                    isFastCompression: true,
                    ramdiskSingleFileCompressCapBytes: 0,
                    progress,
                    cancellationToken);
                WimgapiMessageProc callbackDelegate = cbState.HandleMessage;

                uint reg = _backend.RegisterMessageCallback(hWim, callbackDelegate, out int regErr);
                if (reg == WimgapiConstants.InvalidCallbackValue)
                {
                    throw CreateWimFailed(regErr, $"WIMRegisterMessageCallback failed with Win32 error {regErr}.");
                }

                try
                {
                    IntPtr hImage = _backend.LoadImage(hWim, (uint)request.ImageIndex, out int loadErr);
                    if (hImage == IntPtr.Zero)
                    {
                        throw CreateWimFailed(loadErr, $"WIMLoadImage({request.ImageIndex}) failed with Win32 error {loadErr}.");
                    }

                    try
                    {
                        // Omit WIM_FLAG_SUPPORT_EA on Apply in WinPE (matching WIMCaptureImage & DISM /Apply-Image default):
                        // WinPE lacks desktop cloud filter drivers (cldflt.sys), so forcing kernel EA / cloud reparse tags
                        // on OneDrive "Files On-Demand" placeholders triggers ERROR_INVALID_PARAMETER (87).
                        const uint applyFlags = WimgapiConstants.FlagNoRpFix |
                            WimgapiConstants.FlagVerify;

                        bool applied = _backend.ApplyImage(hImage, request.TargetRootPath, applyFlags, out int applyErr);
                        if (!applied)
                        {
                            ThrowClassifiedCallbackOrNativeFailure("WIMApplyImage", applyErr, cbState);
                        }
                    }
                    finally
                    {
                        _backend.CloseHandle(hImage);
                    }
                }
                finally
                {
                    _backend.UnregisterMessageCallback(hWim, callbackDelegate);
                    GC.KeepAlive(callbackDelegate);
                }
            }
            finally
            {
                _backend.CloseHandle(hWim);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<WimImageInfo> ExecuteCaptureOrAppendAsync(
        WimOperation operation,
        string sourceRootPath,
        string wimPath,
        string temporaryPath,
        Guid backupId,
        ImageRole role,
        WimCompression compression,
        bool createNewWim,
        IProgress<WimProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfCanceled(cancellationToken, $"WIM {operation} canceled before starting.");

        return await Task.Run(() =>
        {
            EnsurePrivilegesOrThrow(CapturePrivileges);

            string fullWimPath = Path.GetFullPath(wimPath);
            if (createNewWim)
            {
                if (File.Exists(fullWimPath))
                {
                    throw CreateWimFailed(80, "WIM target file already exists; overwriting is prohibited.");
                }

                string? parent = Path.GetDirectoryName(fullWimPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
            }
            else if (!File.Exists(fullWimPath))
            {
                throw CreateWimFailed(2, "Cannot append to a WIM file that does not exist.");
            }

            Directory.CreateDirectory(temporaryPath);
            string captureSource = NormalizeCaptureSourceRoot(sourceRootPath);
            string sourceNoSlash = captureSource.TrimEnd('\\');

            uint rawCompression = compression switch
            {
                WimCompression.Xpress => WimgapiConstants.CompressXpress,
                WimCompression.Lzx => WimgapiConstants.CompressLzx,
                _ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported WIM compression.")
            };

            // Omit WIM_FLAG_VERIFY on WIMCreateFile during Capture/Append (matching Microsoft DISM default & winpe.wim):
            // avoids synchronous per-chunk integrity-table overhead and full-WIM re-read on Append, while WIM still
            // embeds 20-byte SHA-1 hashes for every file (verified by WIMApplyImage + WIM_FLAG_VERIFY) and SysBack
            // computes full end-to-end SHA-256 over the closed WIM archive.
            IntPtr hWim = _backend.CreateFile(
                fullWimPath,
                WimgapiConstants.GenericRead | WimgapiConstants.GenericWrite,
                createNewWim ? WimgapiConstants.CreateNew : WimgapiConstants.OpenExisting,
                0,
                createNewWim ? rawCompression : 0,
                out _,
                out int openErr);
            if (hWim == IntPtr.Zero)
            {
                throw CreateWimFailed(openErr, $"WIMCreateFile({operation}) failed with Win32 error {openErr}.");
            }

            try
            {
                if (!_backend.SetTemporaryPath(hWim, temporaryPath, out int tmpErr))
                {
                    throw CreateWimFailed(tmpErr, $"WIMSetTemporaryPath failed with Win32 error {tmpErr}.");
                }

                // 当临时压缩目录位于 WinPE X:\ 内存盘（512 MiB ScratchSpace）时，超过 48 MiB 的极大单文件自动走免压缩直存，
                // 既让 99.99% 的系统零碎小文件在 DDR 内存中零寻道高速压缩，又彻底杜绝单个超大未压缩文件撑满 X:\ 内存盘！
                bool isRamdiskScratch = Path.GetFullPath(temporaryPath).StartsWith("X:\\", StringComparison.OrdinalIgnoreCase);
                long ramdiskFileCap = isRamdiskScratch ? 48L * 1024 * 1024 : 0L;

                var cbState = new CallbackState(
                    operation,
                    sourceNoSlash,
                    enableCaptureExclusions: true,
                    isFastCompression: compression == WimCompression.Xpress,
                    ramdiskSingleFileCompressCapBytes: ramdiskFileCap,
                    progress,
                    cancellationToken);
                WimgapiMessageProc callbackDelegate = cbState.HandleMessage;

                uint reg = _backend.RegisterMessageCallback(hWim, callbackDelegate, out int regErr);
                if (reg == WimgapiConstants.InvalidCallbackValue)
                {
                    throw CreateWimFailed(regErr, $"WIMRegisterMessageCallback failed with Win32 error {regErr}.");
                }

                try
                {
                    // Omit WIM_FLAG_SUPPORT_EA on Capture/Append (matching default DISM /Capture-Image & PLAN.md §3.6):
                    // avoids hundreds of thousands of extra synchronous NtQueryEaFile syscalls across all files on C:.
                    const uint captureFlags = WimgapiConstants.FlagNoRpFix;
                    IntPtr hImage = _backend.CaptureImage(hWim, captureSource, captureFlags, out int capErr);
                    if (hImage == IntPtr.Zero)
                    {
                        ThrowClassifiedCallbackOrNativeFailure("WIMCaptureImage", capErr, cbState);
                    }

                    try
                    {
                        int imageIndex = checked((int)_backend.GetImageCount(hWim));
                        if (imageIndex < 1)
                        {
                            imageIndex = 1;
                        }

                        if (!_backend.GetImageInformation(hImage, out byte[] existingXmlBytes, out int getInfoErr))
                        {
                            throw CreateWimFailed(getInfoErr, $"WIMGetImageInformation(image) failed with Win32 error {getInfoErr}.");
                        }

                        var (updatedXmlWithBom, name, desc, fileCount, totalBytes) =
                            BuildUpdatedImageXmlWithSysBackMetadata(existingXmlBytes, backupId, role, imageIndex);

                        if (!_backend.SetImageInformation(hImage, updatedXmlWithBom, out int setInfoErr))
                        {
                            throw CreateWimFailed(setInfoErr, $"WIMSetImageInformation failed with Win32 error {setInfoErr}.");
                        }

                        return new WimImageInfo
                        {
                            Index = imageIndex,
                            BackupId = backupId,
                            Role = role,
                            Name = name,
                            Description = desc,
                            FileCount = fileCount,
                            UncompressedSizeBytes = totalBytes
                        };
                    }
                    finally
                    {
                        _backend.CloseHandle(hImage);
                    }
                }
                finally
                {
                    _backend.UnregisterMessageCallback(hWim, callbackDelegate);
                    GC.KeepAlive(callbackDelegate);
                }
            }
            finally
            {
                _backend.CloseHandle(hWim);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private void EnsurePrivilegesOrThrow(IReadOnlyList<string> privileges)
    {
        try
        {
            _privilegeEnabler.EnablePrivileges(privileges);
        }
        catch (Win32Exception ex)
        {
            throw CreateWimFailed(ex.NativeErrorCode, $"Failed to enable required WIM privileges: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw CreateWimFailed(null, $"Failed to enable required WIM privileges: {ex.Message}", ex);
        }
    }

    private static string NormalizeCaptureSourceRoot(string sourceRootPath)
    {
        string trimmed = sourceRootPath.Trim();
        if ((trimmed.StartsWith(@"\\?\GLOBALROOT\Device\", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) &&
            !trimmed.EndsWith('\\'))
        {
            return trimmed + @"\";
        }

        return trimmed;
    }

    private static void EnsureTargetDirectoryExistsAndEmpty(string targetRootPath)
    {
        if (!Directory.Exists(targetRootPath))
        {
            throw CreateWimFailed(3, "Apply target root directory does not exist.");
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(targetRootPath))
        {
            string name = Path.GetFileName(entry);
            if (name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            throw CreateWimFailed(145, $"Apply target root directory is not empty (found '{name}').");
        }
    }

    private static (byte[] Utf16WithBom, string Name, string Description, long? FileCount, long? TotalBytes)
        BuildUpdatedImageXmlWithSysBackMetadata(
            byte[] existingXmlBytes,
            Guid backupId,
            ImageRole role,
            int index)
    {
        string xmlText = DecodeWimUtf16OrUtf8(existingXmlBytes).TrimEnd('\0').Trim();
        XElement imageElement = string.IsNullOrEmpty(xmlText)
            ? new XElement("IMAGE", new XAttribute("INDEX", index.ToString(CultureInfo.InvariantCulture)))
            : XElement.Parse(xmlText, LoadOptions.None);

        imageElement.SetAttributeValue("INDEX", index.ToString(CultureInfo.InvariantCulture));

        string roleText = FormatImageRole(role);
        string imageName = $"SysBack-{roleText}";
        string imageDesc = $"SysBack {roleText} image #{index}";

        SetOrAddChildElement(imageElement, "NAME", imageName);
        SetOrAddChildElement(imageElement, "DESCRIPTION", imageDesc);

        XElement? oldSysBack = imageElement.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "SYSBACK", StringComparison.OrdinalIgnoreCase));
        oldSysBack?.Remove();

        XElement sysBackElem = XElement.Parse(WimXmlMetadata.CreateSysBackElementXml(backupId, role, index));
        imageElement.Add(sysBackElem);

        long? fileCount = TryParseChildInt64(imageElement, "FILECOUNT");
        long? totalBytes = TryParseChildInt64(imageElement, "TOTALBYTES");

        string serialized = imageElement.ToString(SaveOptions.DisableFormatting);
        byte[] bodyBytes = Encoding.Unicode.GetBytes(serialized);
        byte[] withBom = new byte[2 + bodyBytes.Length];
        withBom[0] = 0xFF;
        withBom[1] = 0xFE;
        Buffer.BlockCopy(bodyBytes, 0, withBom, 2, bodyBytes.Length);

        return (withBom, imageName, imageDesc, fileCount, totalBytes);
    }

    private static string DecodeWimUtf16OrUtf8(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty)
        {
            return string.Empty;
        }

        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(raw[2..]);
        }

        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(raw[3..]);
        }

        return Encoding.Unicode.GetString(raw);
    }

    private static void SetOrAddChildElement(XElement parent, string name, string value)
    {
        XElement? existing = parent.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Value = value;
        }
        else
        {
            parent.Add(new XElement(name, value));
        }
    }

    private static long? TryParseChildInt64(XElement parent, string name)
    {
        XElement? elem = parent.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        return elem is not null && long.TryParse(elem.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long val)
            ? val
            : null;
    }

    private static void ThrowClassifiedCallbackOrNativeFailure(string apiName, int win32Error, CallbackState cbState)
    {
        if (cbState.CallbackManagedException is not null)
        {
            throw CreateWimFailed(
                win32Error,
                $"Managed callback exception during {apiName}: {cbState.CallbackManagedException.Message}",
                cbState.CallbackManagedException);
        }

        if (cbState.FirstFileReadErrorCode is int fileErr)
        {
            string failedRel = string.IsNullOrEmpty(cbState.FirstFileReadErrorPath)
                ? "<unknown>"
                : cbState.FirstFileReadErrorPath;
            throw CreateWimFailed(
                fileErr,
                $"{apiName} aborted on unreadable path '{failedRel}' (Win32 error {fileErr}).");
        }

        if (cbState.CanceledByToken ||
            (cbState.CancellationToken.IsCancellationRequested && win32Error == WimgapiConstants.ErrorRequestAborted))
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                NativeErrorCode = WimgapiConstants.ErrorRequestAborted,
                Phase = OperationPhase.Canceled,
                Advice = "映像操作已按请求取消。",
                Detail = $"{apiName} canceled via callback."
            });
        }

        throw CreateWimFailed(win32Error, $"{apiName} failed with Win32 error {win32Error}.");
    }

    private static void ValidateNonEmptyPath(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Path must not be empty.", paramName);
        }
    }

    private static void ThrowIfCanceled(CancellationToken token, string detail)
    {
        if (token.IsCancellationRequested)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                NativeErrorCode = WimgapiConstants.ErrorRequestAborted,
                Phase = OperationPhase.Canceled,
                Advice = "映像操作已按请求取消。",
                Detail = detail
            });
        }
    }

    private static string FormatImageRole(ImageRole role) =>
        role switch
        {
            ImageRole.Windows => "windows",
            ImageRole.Esp => "esp",
            ImageRole.WinRe => "winre",
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported ImageRole.")
        };

    private static SysBackException CreateBackupInvalid(string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.BackupInvalid,
            Phase = OperationPhase.Failed,
            Advice = "备份映像结构或元数据校验未通过，无法使用该备份。",
            Detail = detail
        });

    private static SysBackException CreateWimFailed(int? nativeErrorCode, string detail, Exception? inner = null) =>
        new(
            new SysBackError
            {
                Id = SysBackErrorId.WimFailed,
                NativeErrorCode = nativeErrorCode,
                Phase = OperationPhase.Failed,
                Advice = "系统映像读写失败。请检查目标磁盘剩余空间、文件占用情况或使用救援启动盘重试。",
                Detail = detail
            },
            inner);

    private sealed class CallbackState
    {
        private readonly WimOperation _operation;
        private readonly string _sourceRootNoSlash;
        private readonly bool _enableCaptureExclusions;
        private readonly string _packVerb;
        private readonly long _ramdiskSingleFileCompressCapBytes;
        private readonly IProgress<WimProgress>? _progress;
        private readonly char[] _pathScratch = new char[4096];
        private string? _currentRelativePath;
        private long _processedEntryCount;
        private int _lastPercent;
        private bool _hasReportedProgressPercent;
        private long _lastProgressReportTick;

        public CallbackState(
            WimOperation operation,
            string sourceRootNoSlash,
            bool enableCaptureExclusions,
            bool isFastCompression,
            long ramdiskSingleFileCompressCapBytes,
            IProgress<WimProgress>? progress,
            CancellationToken cancellationToken)
        {
            _operation = operation;
            _sourceRootNoSlash = sourceRootNoSlash;
            _enableCaptureExclusions = enableCaptureExclusions;
            _packVerb = isFastCompression ? "正在极速打包" : "正在高压缩打包";
            _ramdiskSingleFileCompressCapBytes = ramdiskSingleFileCompressCapBytes;
            _progress = progress;
            CancellationToken = cancellationToken;
        }

        public CancellationToken CancellationToken { get; }
        public bool CanceledByToken { get; private set; }
        public int? FirstFileReadErrorCode { get; private set; }
        public string? FirstFileReadErrorPath { get; private set; }
        public Exception? CallbackManagedException { get; private set; }
        public long SkippedNonFatalApplyEntryCount { get; private set; }

        public uint HandleMessage(uint messageId, IntPtr wParam, IntPtr lParam, IntPtr userData)
        {
            _ = userData;
            try
            {
                if (CancellationToken.IsCancellationRequested)
                {
                    CanceledByToken = true;
                    return WimgapiConstants.WimMsgAbortImage;
                }

                switch (messageId)
                {
                    case WimgapiConstants.WimMsgProcess:
                    {
                        if (wParam != IntPtr.Zero)
                        {
                            ReadOnlySpan<char> fullSpan = ReadUtf16Span(wParam, out string? fallbackFullString);
                            ReadOnlySpan<char> relSpan = WimExclusionPolicy.ExtractRelativePathSpan(fullSpan, _sourceRootNoSlash.AsSpan());

                            if (_enableCaptureExclusions &&
                                lParam != IntPtr.Zero &&
                                WimExclusionPolicy.ShouldExcludeRelativePathSpan(relSpan))
                            {
                                Marshal.WriteInt32(lParam, 0);
                                return WimgapiConstants.WimMsgSuccess;
                            }

                            long count = ++_processedEntryCount;
                            if (_progress is not null)
                            {
                                long now = Environment.TickCount64;
                                if (count == 1 || now - _lastProgressReportTick >= 250)
                                {
                                    _lastProgressReportTick = now;
                                    _currentRelativePath = fallbackFullString is not null
                                        ? WimExclusionPolicy.ExtractRelativePath(fallbackFullString, _sourceRootNoSlash)
                                        : relSpan.ToString();

                                    string status = _lastPercent == 0
                                        ? $"正在建立全盘文件与去重索引（已扫描 {count:N0} 个文件）"
                                        : $"{_packVerb}（已处理 {count:N0} 个文件）";

                                    _progress.Report(new WimProgress
                                    {
                                        Operation = _operation,
                                        Percent = _lastPercent,
                                        CurrentPath = status
                                    });
                                }
                            }
                        }

                        return WimgapiConstants.WimMsgSuccess;
                    }

                    case WimgapiConstants.WimMsgCompress:
                    {
                        if (_enableCaptureExclusions && wParam != IntPtr.Zero && lParam != IntPtr.Zero)
                        {
                            ReadOnlySpan<char> fullSpan = ReadUtf16Span(wParam, out _);
                            if (WimExclusionPolicy.ShouldSkipCompressionForPathSpan(fullSpan) ||
                                (_ramdiskSingleFileCompressCapBytes > 0 && ExceedsSingleFileSizeThreshold(wParam, _ramdiskSingleFileCompressCapBytes)))
                            {
                                Marshal.WriteInt32(lParam, 0);
                            }
                        }

                        return WimgapiConstants.WimMsgSuccess;
                    }

                    case WimgapiConstants.WimMsgScanning:
                    {
                        if (_progress is not null)
                        {
                            long now = Environment.TickCount64;
                            if (now - _lastProgressReportTick >= 250)
                            {
                                _lastProgressReportTick = now;
                                long count = Math.Max(_processedEntryCount, lParam.ToInt64());
                                _progress.Report(new WimProgress
                                {
                                    Operation = _operation,
                                    Percent = _lastPercent,
                                    CurrentPath = count > 0
                                        ? $"正在建立全盘文件与去重索引（已扫描 {count:N0} 个文件）"
                                        : "正在扫描系统目录索引…"
                                });
                            }
                        }

                        return WimgapiConstants.WimMsgSuccess;
                    }

                    case WimgapiConstants.WimMsgProgress:
                    {
                        if (_progress is not null)
                        {
                            int pct = (int)Math.Clamp(wParam.ToInt64(), 0, 100);
                            long now = Environment.TickCount64;
                            if (!_hasReportedProgressPercent ||
                                pct != _lastPercent ||
                                pct == 100 ||
                                now - _lastProgressReportTick >= 400)
                            {
                                _hasReportedProgressPercent = true;
                                _lastPercent = pct;
                                _lastProgressReportTick = now;
                                string? summary = _processedEntryCount > 0
                                    ? $"{_packVerb}（已处理 {_processedEntryCount:N0} 个文件）"
                                    : _currentRelativePath;
                                _progress.Report(new WimProgress
                                {
                                    Operation = _operation,
                                    Percent = pct,
                                    CurrentPath = summary
                                });
                            }
                        }

                        return WimgapiConstants.WimMsgSuccess;
                    }

                    case WimgapiConstants.WimMsgError:
                    {
                        int errCode = (int)lParam.ToInt64();
                        if (_operation == WimOperation.Apply && ShouldSkipNonFatalApplyCloudOrReparseError(wParam, errCode))
                        {
                            SkippedNonFatalApplyEntryCount++;
                            return WimgapiConstants.WimMsgSkipError;
                        }

                        RecordUnreadableFileError(wParam, lParam);
                        return WimgapiConstants.WimMsgAbortImage;
                    }

                    case WimgapiConstants.WimMsgWarning:
                    {
                        int warnErr = (int)lParam.ToInt64();
                        if (_operation == WimOperation.Apply && ShouldSkipNonFatalApplyCloudOrReparseError(wParam, warnErr))
                        {
                            SkippedNonFatalApplyEntryCount++;
                            return WimgapiConstants.WimMsgSuccess;
                        }

                        if (IsUnacceptableFileReadWarning(warnErr))
                        {
                            RecordUnreadableFileError(wParam, lParam);
                            return WimgapiConstants.WimMsgAbortImage;
                        }

                        return WimgapiConstants.WimMsgSuccess;
                    }

                    default:
                        return WimgapiConstants.WimMsgSuccess;
                }
            }
            catch (Exception ex)
            {
                CallbackManagedException = ex;
                return WimgapiConstants.WimMsgAbortImage;
            }
        }

        private ReadOnlySpan<char> ReadUtf16Span(IntPtr ptr, out string? fallbackAllocated)
        {
            nuint rawLen = wcslen(ptr);
            if (rawLen == 0)
            {
                fallbackAllocated = null;
                return ReadOnlySpan<char>.Empty;
            }

            if (rawLen <= (nuint)_pathScratch.Length)
            {
                int len = (int)rawLen;
                Marshal.Copy(ptr, _pathScratch, 0, len);
                fallbackAllocated = null;
                return _pathScratch.AsSpan(0, len);
            }

            fallbackAllocated = Marshal.PtrToStringUni(ptr) ?? string.Empty;
            return fallbackAllocated.AsSpan();
        }

        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern nuint wcslen(IntPtr str);

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32FileAttributeData
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint FileSizeHigh;
            public uint FileSizeLow;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = false)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileAttributesExW(
            IntPtr lpFileName,
            int fInfoLevelId,
            out Win32FileAttributeData lpFileInformation);

        private static bool ExceedsSingleFileSizeThreshold(IntPtr utf16PathPtr, long maxBytes)
        {
            if (!GetFileAttributesExW(utf16PathPtr, 0, out Win32FileAttributeData attr))
            {
                return false;
            }

            long size = ((long)attr.FileSizeHigh << 32) | attr.FileSizeLow;
            return size > maxBytes;
        }

        private void RecordUnreadableFileError(IntPtr wParamPath, IntPtr lParamWin32Err)
        {
            if (FirstFileReadErrorCode is not null)
            {
                return;
            }

            string rawPath = wParamPath != IntPtr.Zero ? (Marshal.PtrToStringUni(wParamPath) ?? string.Empty) : string.Empty;
            FirstFileReadErrorPath = WimExclusionPolicy.ExtractRelativePath(rawPath, _sourceRootNoSlash);
            int code = (int)lParamWin32Err.ToInt64();
            FirstFileReadErrorCode = code != 0 ? code : 5;
        }

        private bool ShouldSkipNonFatalApplyCloudOrReparseError(IntPtr wParamPath, int win32Err)
        {
            // 仅限 WinPE 下云同步过滤驱动（如 OneDrive cldflt.sys IO_REPARSE_TAG_CLOUD）未加载导致的重解析标签/扩展属性参数不被内核接受错误；
            // 绝不跳过磁盘满（112/39）、物理坏道/掉盘（21/23/27/433/1117/1167）或校验损坏错误！
            bool isCloudReparseOrEaParamError = win32Err is
                1 or     // ERROR_INVALID_FUNCTION
                50 or    // ERROR_NOT_SUPPORTED
                87 or    // ERROR_INVALID_PARAMETER (e.g. OneDrive cloud placeholder reparse point in WinPE)
                282 or   // ERROR_EAS_NOT_SUPPORTED
                4390 or  // ERROR_NOT_A_REPARSE_POINT
                4392 or  // ERROR_INVALID_REPARSE_DATA
                4393 or  // ERROR_REPARSE_TAG_INVALID
                4394;    // ERROR_REPARSE_TAG_MISMATCH

            if (!isCloudReparseOrEaParamError || wParamPath == IntPtr.Zero)
            {
                return false;
            }

            ReadOnlySpan<char> fullSpan = ReadUtf16Span(wParamPath, out _);
            ReadOnlySpan<char> relSpan = WimExclusionPolicy.ExtractRelativePathSpan(fullSpan, _sourceRootNoSlash.AsSpan());
            while (!relSpan.IsEmpty && (relSpan[0] == '\\' || relSpan[0] == '/'))
            {
                relSpan = relSpan[1..];
            }

            if (relSpan.IsEmpty)
            {
                return false;
            }

            // 核心操作系统与引导目录严格禁止跳过任何错误，确保恢复出的系统 100% 完整可启动！
            if (StartsWithSegment(relSpan, "Windows") ||
                StartsWithSegment(relSpan, "EFI") ||
                StartsWithSegment(relSpan, "Boot") ||
                StartsWithSegment(relSpan, "Recovery") ||
                relSpan.Equals("bootmgr", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        private static bool StartsWithSegment(ReadOnlySpan<char> path, string segment)
        {
            if (path.Length < segment.Length ||
                !path[..segment.Length].Equals(segment.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return path.Length == segment.Length || path[segment.Length] is '\\' or '/';
        }

        private static bool IsUnacceptableFileReadWarning(int win32Err) =>
            win32Err is
                5 or     // ERROR_ACCESS_DENIED
                21 or    // ERROR_NOT_READY
                23 or    // ERROR_CRC
                32 or    // ERROR_SHARING_VIOLATION
                33 or    // ERROR_LOCK_VIOLATION
                1117 or  // ERROR_IO_DEVICE
                1920 or  // ERROR_CANT_ACCESS_FILE
                4392;    // ERROR_INVALID_REPARSE_DATA
    }
}
