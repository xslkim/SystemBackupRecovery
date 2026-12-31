using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Execution;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Windows.Storage;

namespace SysBack.Windows.Media;

/// <summary>
/// 救援介质 payload 目录与独立清单摘要校验器（PLAN.md §4.3、§4.4；TASKS.md T32）。
/// </summary>
public sealed class PayloadVerifier
{
    private static readonly string[] MandatoryBootRelativePaths =
    [
        "sources/boot.wim",
        "Boot/boot.sdi",
        "EFI/Boot/bootx64.efi",
        "EFI/Microsoft/Boot/BCD",
        "SysBack/media-marker.json"
    ];

    private readonly IBcdPortabilityChecker _bcdChecker;

    public PayloadVerifier(IBcdPortabilityChecker? bcdChecker = null)
    {
        _bcdChecker = bcdChecker ?? new Win32BcdPortabilityChecker();
    }

    public VerifiedMediaPayload VerifyPayloadDirectory(
        string payloadDirectoryPath,
        string? independentExpectedManifestSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(payloadDirectoryPath) || !Directory.Exists(payloadDirectoryPath))
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Payload directory does not exist: '{payloadDirectoryPath}'.");
        }

        string rootFull = Path.GetFullPath(payloadDirectoryPath).TrimEnd('\\', '/');
        var rootInfo = new DirectoryInfo(rootFull);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw CreatePayloadError(SysBackErrorId.UnsupportedFile, "Payload root directory must not be a reparse point.");
        }

        // Reject ANY reparse point anywhere in the payload tree before reading files (§4.3, T32)
        foreach (FileSystemInfo fsi in rootInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw CreatePayloadError(SysBackErrorId.UnsupportedFile, $"Reparse point is prohibited inside payload tree: '{fsi.FullName}'.");
            }
        }

        string manifestPath = Path.Combine(rootFull, "payload.json");
        if (!File.Exists(manifestPath))
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, "payload.json is missing from payload directory.");
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        if (manifestBytes.Length == 0 || manifestBytes.Length > 16 * 1024 * 1024)
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, "payload.json is empty or exceeds maximum allowed manifest size.");
        }

        string actualManifestSha = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(independentExpectedManifestSha256))
        {
            string expectedNorm = independentExpectedManifestSha256.Trim().ToLowerInvariant();
            if (!BackupManifestSerializer.IsValidSha256Hex(expectedNorm) ||
                !string.Equals(actualManifestSha, expectedNorm, StringComparison.Ordinal))
            {
                throw CreatePayloadError(
                    SysBackErrorId.BackupInvalid,
                    "payload.json SHA-256 does not match the independently supplied manifest digest.");
            }
        }

        using JsonDocument doc = ParseManifestStrict(manifestBytes);
        JsonElement root = doc.RootElement;

        int schemaVer = TryGetInt(root, "schemaVersion") ?? -1;
        if (schemaVer != 1)
        {
            throw CreatePayloadError(SysBackErrorId.VersionUnsupported, $"Unsupported payload.json schemaVersion '{schemaVer}'.");
        }

        string arch = TryGetString(root, "architecture") ?? string.Empty;
        if (!string.Equals(arch, "amd64", StringComparison.OrdinalIgnoreCase))
        {
            throw CreatePayloadError(SysBackErrorId.VersionUnsupported, $"Unsupported payload architecture '{arch}' (only amd64 is supported).");
        }

        string mediaId = TryGetString(root, "mediaId") ?? "unknown";
        string winPeVersion = TryGetString(root, "winPeVersion") ?? "unknown";
        string sigChain = TryGetString(root, "bootSignatureChain") ?? "2011";

        if (!root.TryGetProperty("files", out JsonElement filesEl) || filesEl.ValueKind != JsonValueKind.Array)
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, "payload.json is missing 'files' array.");
        }

        var declaredEntries = new List<VerifiedPayloadFileEntry>();
        var seenRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0L;

        foreach (JsonElement item in filesEl.EnumerateArray())
        {
            string rawRel = TryGetString(item, "relativePath") ?? string.Empty;
            long? declaredSize = TryGetInt64(item, "sizeBytes");
            string declaredSha = (TryGetString(item, "sha256") ?? string.Empty).Trim().ToLowerInvariant();

            ValidateRelativePayloadPath(rawRel);
            string normalizedForward = rawRel.Replace('\\', '/');

            if (!seenRelativePaths.Add(normalizedForward))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Duplicate file entry in payload.json: '{normalizedForward}'.");
            }

            if (declaredSize is null or < 0)
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Invalid sizeBytes for '{normalizedForward}'.");
            }

            if (declaredSize.Value > LayoutConstants.Fat32MaxSingleFileSizeBytes)
            {
                throw CreatePayloadError(
                    SysBackErrorId.UnsupportedFile,
                    $"Payload file '{normalizedForward}' ({declaredSize.Value} bytes) reaches or exceeds the FAT32 4 GiB single-file limit.");
            }

            if (!BackupManifestSerializer.IsValidSha256Hex(declaredSha))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Invalid SHA-256 format for '{normalizedForward}'.");
            }

            string fullFilePath = Path.GetFullPath(Path.Combine(rootFull, normalizedForward.Replace('/', Path.DirectorySeparatorChar)));
            if (!fullFilePath.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Path traversal escaped payload root: '{rawRel}'.");
            }

            if (!File.Exists(fullFilePath))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Declared payload file is missing: '{normalizedForward}'.");
            }

            var fi = new FileInfo(fullFilePath);
            if (fi.Length > LayoutConstants.Fat32MaxSingleFileSizeBytes)
            {
                throw CreatePayloadError(SysBackErrorId.UnsupportedFile, $"On-disk payload file '{normalizedForward}' exceeds FAT32 4 GiB - 1 B limit.");
            }

            if (fi.Length != declaredSize.Value)
            {
                throw CreatePayloadError(
                    SysBackErrorId.BackupInvalid,
                    $"Payload file '{normalizedForward}' length mismatch (expected={declaredSize.Value}, actual={fi.Length}).");
            }

            string actualSha = ComputeFileSha256(fullFilePath);
            if (!string.Equals(actualSha, declaredSha, StringComparison.Ordinal))
            {
                throw CreatePayloadError(
                    SysBackErrorId.BackupInvalid,
                    $"Payload file '{normalizedForward}' SHA-256 mismatch.");
            }

            totalBytes = checked(totalBytes + fi.Length);
            declaredEntries.Add(new VerifiedPayloadFileEntry(normalizedForward, fi.Length, actualSha));
        }

        if (declaredEntries.Count == 0 || totalBytes <= 0)
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, "payload.json contains zero verified files.");
        }

        foreach (string reqPath in MandatoryBootRelativePaths)
        {
            if (!seenRelativePaths.Contains(reqPath))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Mandatory UEFI rescue boot file is missing from payload: '{reqPath}'.");
            }
        }

        // Reject any extra unlisted file on disk (excluding payload.json and optional standalone payload.sha256)
        foreach (FileInfo diskFile in rootInfo.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(rootFull, diskFile.FullName).Replace('\\', '/');
            if (string.Equals(rel, "payload.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, "payload.sha256", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seenRelativePaths.Contains(rel))
            {
                throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Unlisted file '{rel}' found in payload directory.");
            }
        }

        // Check BCD portability (no build-machine drive letter dependency, portable ramdisk=[boot]\sources\boot.wim & \boot\boot.sdi)
        string efiBcdPath = Path.Combine(rootFull, @"EFI\Microsoft\Boot\BCD");
        _bcdChecker.EnsurePayloadBcdPortable(efiBcdPath);

        List<VerifiedPayloadFileEntry> canonicalSorted = declaredEntries
            .OrderBy(e => e.RelativePathForwardSlash, StringComparer.Ordinal)
            .ToList();

        string treeDigest = ComputeFileTreeDigest(canonicalSorted);

        return new VerifiedMediaPayload
        {
            PayloadRootDirectory = rootFull,
            MediaId = mediaId,
            Architecture = "amd64",
            BootSignatureChain = sigChain,
            WinPeVersion = winPeVersion,
            Identity = new PayloadIdentity
            {
                PayloadManifestSizeBytes = manifestBytes.Length,
                PayloadManifestSha256 = actualManifestSha,
                FileCount = canonicalSorted.Count,
                TotalFileBytes = totalBytes,
                FileTreeDigest = treeDigest
            },
            Files = canonicalSorted
        };
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string ComputeFileTreeDigest(IReadOnlyList<VerifiedPayloadFileEntry> sortedEntries)
    {
        var sb = new StringBuilder();
        foreach (VerifiedPayloadFileEntry e in sortedEntries)
        {
            sb.Append(e.RelativePathForwardSlash)
              .Append('|')
              .Append(e.SizeBytes.ToString(CultureInfo.InvariantCulture))
              .Append('|')
              .Append(e.Sha256Hex)
              .Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static void ValidateRelativePayloadPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, "Payload file entry has an empty relativePath.");
        }

        if (Path.IsPathRooted(rawPath)
            || rawPath.StartsWith('/')
            || rawPath.StartsWith('\\')
            || rawPath.Contains(':'))
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Absolute or drive-qualified path is forbidden in payload.json: '{rawPath}'.");
        }

        string[] segments = rawPath.Split(['/', '\\']);
        if (segments.Any(seg => seg.Length == 0 || seg is "." or ".."))
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Directory traversal or empty segment is forbidden in payload.json: '{rawPath}'.");
        }
    }

    private static JsonDocument ParseManifestStrict(byte[] utf8Bytes)
    {
        try
        {
            return JsonDocument.Parse(utf8Bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException ex)
        {
            throw CreatePayloadError(SysBackErrorId.BackupInvalid, $"Malformed payload.json: {ex.Message}");
        }
    }

    private static string? TryGetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? TryGetInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;

    private static long? TryGetInt64(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : null;

    private static SysBackException CreatePayloadError(SysBackErrorId id, string detail) =>
        new(new SysBackError
        {
            Id = id,
            Phase = OperationPhase.Verified,
            Detail = detail
        });
}

/// <summary>
/// U 盘候选设备全卷（含无盘符卷与自定义子目录）安全扫描器（PLAN.md §4.4 第 1–2 项；TASKS.md T32）。
/// </summary>
public sealed class UsbCandidateInspector
{
    private readonly IUsbVolumeAccessBackend _volumeAccess;

    public UsbCandidateInspector(IUsbVolumeAccessBackend? volumeAccess = null)
    {
        _volumeAccess = volumeAccess ?? new Win32UsbVolumeAccessBackend();
    }

    public UsbCandidateInspectionResult InspectCandidateDisk(
        DeviceSnapshot snapshot,
        int candidateDiskNumber,
        IReadOnlyList<int> runningProgramDiskNumbers,
        IReadOnlyList<int> temporaryWorkingDiskNumbers,
        IReadOnlyList<int> payloadSourceDiskNumbers)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        DiskInfo? disk = snapshot.Disks.FirstOrDefault(d => d.DiskNumber == candidateDiskNumber);
        if (disk is null)
        {
            return Reject(candidateDiskNumber, SysBackErrorId.DeviceIdentityChanged, "未找到指定的候选 U 盘。", []);
        }

        if (disk.IsSystem || disk.IsBoot)
        {
            return Reject(candidateDiskNumber, SysBackErrorId.BootDiskConflict, "该磁盘包含当前正在运行的系统或启动分区，不能制作启动 U 盘。", []);
        }

        if (disk.BusType != StorageBusType.Usb)
        {
            return Reject(candidateDiskNumber, SysBackErrorId.SourceConflict, "所选设备不是 USB 外置存储设备。", []);
        }

        if (disk.IsDynamic || disk.IsStorageSpaces || disk.IsVirtual)
        {
            return Reject(candidateDiskNumber, SysBackErrorId.UnsupportedFile, "不支持动态磁盘、存储空间或虚拟磁盘。", []);
        }

        if (disk.IsReadOnly || disk.IsOffline)
        {
            return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "该 U 盘处于写保护或脱机状态。", []);
        }

        if (!OperationPlanBuilder.HasReliableUniqueIdentity(snapshot, disk))
        {
            return Reject(candidateDiskNumber, SysBackErrorId.DeviceIdentityChanged, "该 USB 设备缺少唯一的硬件标识，为防止写错设备已禁止清盘。", []);
        }

        if (runningProgramDiskNumbers.Contains(candidateDiskNumber) ||
            temporaryWorkingDiskNumbers.Contains(candidateDiskNumber) ||
            payloadSourceDiskNumbers.Contains(candidateDiskNumber))
        {
            return Reject(candidateDiskNumber, SysBackErrorId.SourceConflict, "该 U 盘上存放着当前正在运行的程序、临时工作目录或救援源文件，禁止清空。", []);
        }

        // Check every partition & volume on the candidate USB disk (including unmounted volumes and custom subdirectories!)
        List<VolumeInfo> diskVolumes = snapshot.Volumes
            .Where(v => v.DiskExtents.Any(e => e.DiskNumber == candidateDiskNumber))
            .ToList();

        foreach (PartitionInfo part in disk.Partitions)
        {
            if (part.TypeGuid == LayoutConstants.GptMsrTypeGuid)
            {
                continue;
            }

            VolumeInfo? mapped = diskVolumes.FirstOrDefault(v =>
                v.DiskExtents.Any(e => e.DiskNumber == candidateDiskNumber && e.OffsetBytes == part.OffsetBytes && e.LengthBytes == part.LengthBytes));
            if (mapped is null)
            {
                return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "该设备上存在无法挂载或无法识别文件系统的分区，为保护其中可能存在的数据已拒绝清盘。", []);
            }
        }

        var detectedBackups = new List<DetectedBackupLocation>();

        foreach (VolumeInfo vol in diskVolumes)
        {
            if (vol.BitLockerState == BitLockerState.Locked || vol.IsOffline)
            {
                return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "该设备上存在加密锁定或脱机的分区，为防止误删备份已拒绝清盘。", detectedBackups);
            }

            // Windows 对已清空/无分区的可移动 U 盘（Partitions.Count == 0）会自动合成一个覆盖整盘的未格式化（FileSystem == null）占位卷；
            // 该状态代表空白无分区的 U 盘而非加密未知分区，应直接放行！仅当盘上确实存在分区（Partitions.Count > 0）却无法识别文件系统时才拦截。
            if (string.IsNullOrWhiteSpace(vol.FileSystem))
            {
                if (disk.Partitions.Count == 0 &&
                    vol.DiskExtents.All(e => e.DiskNumber != candidateDiskNumber || e.OffsetBytes == 0))
                {
                    continue;
                }

                return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "该设备上存在加密锁定或无法检查的分区，为防止误删备份已拒绝清盘。", detectedBackups);
            }

            ByteRange volRange = vol.DiskExtents
                .Where(e => e.DiskNumber == candidateDiskNumber)
                .Select(e => new ByteRange(e.OffsetBytes, e.LengthBytes))
                .FirstOrDefault(new ByteRange(0, disk.SizeBytes));

            string? existingRoot = vol.DriveLetter is char dl
                ? $"{char.ToUpperInvariant(dl)}:\\"
                : vol.MountPoints.FirstOrDefault(Directory.Exists);

            IDisposableMountLease? tempLease = null;
            try
            {
                string? scanRoot = existingRoot;
                if (string.IsNullOrWhiteSpace(scanRoot))
                {
                    tempLease = _volumeAccess.TryMountVolumeForInspection(vol);
                    scanRoot = tempLease?.RootDirectoryPath;
                }

                if (string.IsNullOrWhiteSpace(scanRoot) || !Directory.Exists(scanRoot))
                {
                    return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "无法读取候选 U 盘上的无盘符分区内容，已拒绝清盘。", detectedBackups);
                }

                if (!TryScanVolumeForBackupsOrResiduals(scanRoot, candidateDiskNumber, volRange, detectedBackups))
                {
                    return Reject(candidateDiskNumber, SysBackErrorId.VolumeInUse, "检查候选 U 盘目录时遇到无法读取的区域，已拒绝清盘。", detectedBackups);
                }
            }
            finally
            {
                tempLease?.Dispose();
            }
        }

        if (detectedBackups.Count > 0)
        {
            return Reject(
                candidateDiskNumber,
                SysBackErrorId.SourceConflict,
                "检测到该 USB 设备上存有系统备份或未完成的残留备份（不能拿备份移动硬盘制作启动 U 盘），已禁止清盘。",
                detectedBackups);
        }

        return new UsbCandidateInspectionResult(candidateDiskNumber, IsEligible: true, RejectionError: null, DetectedBackups: []);
    }

    private static bool TryScanVolumeForBackupsOrResiduals(
        string rootPath,
        int diskNumber,
        ByteRange volRange,
        List<DetectedBackupLocation> detected)
    {
        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            DirectoryInfo dirInfo;
            try
            {
                dirInfo = new DirectoryInfo(current);
                if (!dirInfo.Exists)
                {
                    continue;
                }
            }
            catch
            {
                return false;
            }

            IEnumerable<FileSystemInfo> children;
            try
            {
                children = dirInfo.EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = false,
                    AttributesToSkip = 0
                });
            }
            catch
            {
                if (string.Equals(current, rootPath, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                continue;
            }

            var wimBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var jsonFiles = new List<FileInfo>();

            foreach (FileSystemInfo child in children)
            {
                string name = child.Name;
                if (string.Equals(current, rootPath, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue; // Never follow reparse points
                }

                if (child is DirectoryInfo subDir)
                {
                    if (name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    {
                        detected.Add(new DetectedBackupLocation
                        {
                            DiskNumber = diskNumber,
                            VolumeRange = volRange,
                            BackupId = Guid.Empty,
                            IsSuspectedResidual = true
                        });
                        return true;
                    }

                    stack.Push(subDir.FullName);
                }
                else if (child is FileInfo fi)
                {
                    if (fi.Extension.Equals(".wim", StringComparison.OrdinalIgnoreCase) &&
                        !fi.Name.Equals("boot.wim", StringComparison.OrdinalIgnoreCase))
                    {
                        wimBases.Add(Path.GetFileNameWithoutExtension(fi.Name));
                    }
                    else if (fi.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonFiles.Add(fi);
                    }
                }
            }

            foreach (FileInfo jf in jsonFiles)
            {
                string baseName = Path.GetFileNameWithoutExtension(jf.Name);
                bool hasMatchingWim = wimBases.Contains(baseName);
                bool looksLikeManifest = LooksLikeSysBackManifestJson(jf.FullName, out Guid parsedBackupId);

                if (hasMatchingWim || looksLikeManifest)
                {
                    detected.Add(new DetectedBackupLocation
                    {
                        DiskNumber = diskNumber,
                        VolumeRange = volRange,
                        BackupId = parsedBackupId,
                        IsSuspectedResidual = !hasMatchingWim || !looksLikeManifest
                    });
                    return true;
                }
            }

            if (wimBases.Count > 0)
            {
                // Standalone non-boot.wim WIM file in user folders -> treat conservatively as suspected residual backup!
                detected.Add(new DetectedBackupLocation
                {
                    DiskNumber = diskNumber,
                    VolumeRange = volRange,
                    BackupId = Guid.Empty,
                    IsSuspectedResidual = true
                });
                return true;
            }
        }

        return true;
    }

    private static bool LooksLikeSysBackManifestJson(string jsonPath, out Guid backupId)
    {
        backupId = Guid.Empty;
        try
        {
            var fi = new FileInfo(jsonPath);
            if (fi.Length is <= 2 or > 2 * 1024 * 1024)
            {
                return false;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(jsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool hasSchemaOrFormatVer = doc.RootElement.TryGetProperty("schemaVersion", out _) ||
                                        doc.RootElement.TryGetProperty("formatVersion", out _);
            bool hasBackupId = doc.RootElement.TryGetProperty("backupId", out JsonElement idEl);
            if (hasBackupId && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out Guid g))
            {
                backupId = g;
            }

            return hasSchemaOrFormatVer && hasBackupId;
        }
        catch
        {
            return false;
        }
    }

    private static UsbCandidateInspectionResult Reject(
        int diskNumber,
        SysBackErrorId id,
        string detail,
        IReadOnlyList<DetectedBackupLocation> detected) =>
        new(
            diskNumber,
            IsEligible: false,
            RejectionError: new SysBackError
            {
                Id = id,
                Phase = OperationPhase.Verified,
                Detail = detail
            },
            DetectedBackups: detected);
}

/// <summary>
/// 自带启动 U 盘写入与刷新重开回读校验器（PLAN.md §4.4；TASKS.md T32）。
/// </summary>
public sealed class UsbMediaWriter
{
    private readonly IStorageExecutor _storageExecutor;
    private readonly PayloadVerifier _payloadVerifier;
    private readonly IUsbVolumeAccessBackend _volumeAccessBackend;
    private readonly IBcdPortabilityChecker _bcdChecker;
    private readonly IOperationJournal _journal;

    public UsbMediaWriter(
        IStorageExecutor storageExecutor,
        PayloadVerifier payloadVerifier,
        IUsbVolumeAccessBackend volumeAccessBackend,
        IBcdPortabilityChecker bcdChecker,
        IOperationJournal journal)
    {
        ArgumentNullException.ThrowIfNull(storageExecutor);
        ArgumentNullException.ThrowIfNull(payloadVerifier);
        ArgumentNullException.ThrowIfNull(volumeAccessBackend);
        ArgumentNullException.ThrowIfNull(bcdChecker);
        ArgumentNullException.ThrowIfNull(journal);

        _storageExecutor = storageExecutor;
        _payloadVerifier = payloadVerifier;
        _volumeAccessBackend = volumeAccessBackend;
        _bcdChecker = bcdChecker;
        _journal = journal;
    }

    public async Task<UsbMediaWriteResult> WriteAndVerifyAsync(
        VerifiedMediaPayload verifiedPayload,
        string? independentExpectedManifestSha256,
        OperationPlan usbPlan,
        Confirmation confirmation,
        IProgress<UsbWriteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifiedPayload);
        ArgumentNullException.ThrowIfNull(usbPlan);
        ArgumentNullException.ThrowIfNull(confirmation);

        if (usbPlan.Kind != OperationKind.UsbMedia)
        {
            throw new ArgumentException("OperationPlan must be of kind UsbMedia.", nameof(usbPlan));
        }

        Guid operationId = Guid.NewGuid();
        var completedDestructiveSteps = new List<string>();

        // 1. Re-verify the entire payload tree BEFORE any destructive disk clear (§4.3, §4.4, T32)!
        progress?.Report(new UsbWriteProgress(OperationPhase.Verified, "正在清盘前完整核验救援介质源文件…", 0.05));
        VerifiedMediaPayload reVerified;
        try
        {
            reVerified = _payloadVerifier.VerifyPayloadDirectory(
                verifiedPayload.PayloadRootDirectory,
                independentExpectedManifestSha256 ?? verifiedPayload.Identity.PayloadManifestSha256);

            if (reVerified.Identity != verifiedPayload.Identity ||
                confirmation.SourceIdentity is not ConfirmedSourceIdentity.MediaPayload mp ||
                mp.Identity != reVerified.Identity)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Confirmed,
                    Detail = "救援介质源文件在确认后发生了变动，已中止清盘。"
                });
            }
        }
        catch (SysBackException sbEx)
        {
            throw new UsbMediaWriteException(sbEx.Error, completedDestructiveSteps, sbEx);
        }

        int usbDiskNumber = usbPlan.Steps[0].Target.DiskNumber;
        PlanStep copyStep = usbPlan.Steps.First(s => s.StepKey == "copy-and-verify-payload");
        ByteRange bootRange = copyStep.WriteRange;

        // 2. Execute destructive storage steps (clear -> MBR -> FAT32 boot + optional data) via IStorageExecutor
        progress?.Report(new UsbWriteProgress(OperationPhase.WriteStarted, "正在清空目标 U 盘并创建启动分区…", 0.20));
        bool storageInvoked = false;
        try
        {
            var storageProg = new SynchronousProgress<StorageExecutionProgress>(sp =>
            {
                if (sp.State == StorageStepState.Completed)
                {
                    string desc = DescribeStorageStep(sp.StepKey);
                    if (!completedDestructiveSteps.Contains(desc))
                    {
                        completedDestructiveSteps.Add(desc);
                    }
                }
            });

            storageInvoked = true;
            await _storageExecutor.ExecuteAsync(usbPlan, confirmation, storageProg, cancellationToken).ConfigureAwait(false);
            if (completedDestructiveSteps.Count == 0)
            {
                completedDestructiveSteps.Add("已清空目标 U 盘原有分区并创建 FAT32 启动分区");
            }
        }
        catch (SysBackException sbEx)
        {
            if (storageInvoked && sbEx.Error.Phase == OperationPhase.WriteStarted && completedDestructiveSteps.Count == 0)
            {
                completedDestructiveSteps.Add("已开始修改目标 U 盘分区表（原有分区结构可能已破坏）");
            }

            throw new UsbMediaWriteException(sbEx.Error, completedDestructiveSteps, sbEx);
        }

        // 3. Copy verified payload files to FAT32 boot volume
        try
        {
            await _journal.WriteIntentAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.UsbMedia,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.StepIntent,
                Phase = OperationPhase.PartitionsReady,
                StepOrder = copyStep.Order,
                StepKey = copyStep.StepKey,
                Message = $"Copying {reVerified.Files.Count} verified rescue media files to USB disk {usbDiskNumber}."
            }, cancellationToken).ConfigureAwait(false);
            await _journal.FlushAsync(cancellationToken).ConfigureAwait(false);

            progress?.Report(new UsbWriteProgress(OperationPhase.PartitionsReady, "正在复制救援系统文件并刷写缓存…", 0.45));
            var copyProg = new SynchronousProgress<double>(f =>
                progress?.Report(new UsbWriteProgress(OperationPhase.PartitionsReady, "正在复制救援系统文件…", 0.45 + (0.30 * f))));

            await _volumeAccessBackend.CopyPayloadToBootVolumeAsync(
                usbDiskNumber,
                bootRange,
                reVerified,
                copyProg,
                cancellationToken).ConfigureAwait(false);

            completedDestructiveSteps.Add("已向启动分区写入救援介质文件");

            // 4. Refresh, reopen, and verify MBR partition layout, every file SHA-256, and BCD portability (§4.4 Item 5, T32)!
            progress?.Report(new UsbWriteProgress(OperationPhase.PartitionsReady, "正在重新打开 U 盘并逐项回读核对文件与引导配置…", 0.80));
            (Win32DiskLayoutObservation reopenedLayout, IDisposableMountLease reopenedMount) =
                _volumeAccessBackend.RefreshAndReopenBootVolume(usbDiskNumber, bootRange);

            using (reopenedMount)
            {
                Win32PartitionObservation? bootPartObs = reopenedLayout.Partitions.FirstOrDefault(p =>
                    p.OffsetBytes == bootRange.StartByte && p.LengthBytes == bootRange.LengthBytes);

                if (reopenedLayout.PartitionStyle != PartitionStyle.Mbr ||
                    bootPartObs is null ||
                    !bootPartObs.MbrBootIndicator)
                {
                    throw new SysBackException(new SysBackError
                    {
                        Id = SysBackErrorId.DeviceIdentityChanged,
                        Phase = OperationPhase.PartitionsReady,
                        Detail = "刷新重开后 U 盘分区表或活动启动分区范围与计划不一致，制作未通过核验。"
                    });
                }

                string usbRoot = reopenedMount.RootDirectoryPath;
                long totalVerifyBytes = Math.Max(1L, reVerified.Identity.TotalFileBytes);
                long verifiedBytesSoFar = 0L;
                byte[] readBackBuffer = new byte[1024 * 1024];

                foreach (VerifiedPayloadFileEntry expectedFile in reVerified.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relNative = expectedFile.RelativePathForwardSlash.Replace('/', Path.DirectorySeparatorChar);
                    string copiedPath = Path.Combine(usbRoot, relNative);
                    if (!File.Exists(copiedPath))
                    {
                        throw new SysBackException(new SysBackError
                        {
                            Id = SysBackErrorId.BackupInvalid,
                            Phase = OperationPhase.PartitionsReady,
                            Detail = $"回读核验失败：U 盘上缺少文件 '{expectedFile.RelativePathForwardSlash}'。"
                        });
                    }

                    long actualLen = new FileInfo(copiedPath).Length;
                    string actualSha = await ComputeFileSha256StreamingAsync(
                        copiedPath,
                        readBackBuffer,
                        chunkBytes =>
                        {
                            verifiedBytesSoFar += chunkBytes;
                            double frac = Math.Clamp(0.80 + (0.19 * ((double)verifiedBytesSoFar / totalVerifyBytes)), 0.80, 0.99);
                            progress?.Report(new UsbWriteProgress(
                                OperationPhase.PartitionsReady,
                                "正在从 U 盘物理闪存回读并逐字节核对完整性…",
                                frac));
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (actualLen != expectedFile.SizeBytes ||
                        !string.Equals(actualSha, expectedFile.Sha256Hex, StringComparison.Ordinal))
                    {
                        throw new SysBackException(new SysBackError
                        {
                            Id = SysBackErrorId.BackupInvalid,
                            Phase = OperationPhase.PartitionsReady,
                            Detail = $"回读核验失败：U 盘上的文件 '{expectedFile.RelativePathForwardSlash}' 长度或校验和与源文件不符。"
                        });
                    }
                }

                // Re-verify copied BCD portability directly off the reopened USB volume!
                string copiedBcd = Path.Combine(usbRoot, @"EFI\Microsoft\Boot\BCD");
                _bcdChecker.EnsurePayloadBcdPortable(copiedBcd);
            }

            await _journal.WriteResultAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.UsbMedia,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.StepResult,
                Phase = OperationPhase.FilesReadBack,
                StepOrder = copyStep.Order,
                StepKey = copyStep.StepKey,
                Message = "All USB partitions, payload file hashes, and BCD paths passed read-back verification."
            }, CancellationToken.None).ConfigureAwait(false);

            await _journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.UsbMedia,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.OperationCompleted,
                Phase = OperationPhase.FilesReadBack,
                Message = "Rescue USB media creation completed and verified."
            }, CancellationToken.None).ConfigureAwait(false);
            await _journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);

            progress?.Report(new UsbWriteProgress(OperationPhase.FilesReadBack, "启动 U 盘制作并回读校验完成。", 1.0));

            return new UsbMediaWriteResult
            {
                Succeeded = true,
                FinalPhase = OperationPhase.FilesReadBack,
                CompletedDestructiveSteps = completedDestructiveSteps
            };
        }
        catch (SysBackException sbEx)
        {
            await LogWriterErrorSafeAsync(operationId, copyStep, sbEx.Error, completedDestructiveSteps).ConfigureAwait(false);
            throw new UsbMediaWriteException(sbEx.Error, completedDestructiveSteps, sbEx);
        }
        catch (OperationCanceledException oce)
        {
            var cancelErr = new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                Phase = OperationPhase.PartitionsReady,
                Detail = "U 盘文件写入或回读过程中已取消（原有分区已被清空）。"
            };
            await LogWriterErrorSafeAsync(operationId, copyStep, cancelErr, completedDestructiveSteps).ConfigureAwait(false);
            throw new UsbMediaWriteException(cancelErr, completedDestructiveSteps, oce);
        }
        catch (Exception ex)
        {
            var ioErr = new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.PartitionsReady,
                Detail = $"U 盘写入或回读校验失败：{ex.Message}"
            };
            await LogWriterErrorSafeAsync(operationId, copyStep, ioErr, completedDestructiveSteps).ConfigureAwait(false);
            throw new UsbMediaWriteException(ioErr, completedDestructiveSteps, ex);
        }
    }

    private async Task LogWriterErrorSafeAsync(
        Guid operationId,
        PlanStep step,
        SysBackError err,
        IReadOnlyList<string> completedSteps)
    {
        try
        {
            await _journal.WriteEventAsync(new OperationJournalEntry
            {
                OperationId = operationId,
                TaskKind = OperationKind.UsbMedia,
                TimestampUtc = DateTimeOffset.UtcNow,
                Kind = JournalEntryKind.Error,
                Phase = err.Phase,
                StepOrder = step.Order,
                StepKey = step.StepKey,
                Message = $"{err.Detail} | CompletedDestructiveSteps=[{string.Join("; ", completedSteps)}]",
                Error = err
            }, CancellationToken.None).ConfigureAwait(false);
            await _journal.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // ignore secondary journal failure
        }
    }

    private static async Task<string> ComputeFileSha256StreamingAsync(
        string filePath,
        byte[] buffer,
        Action<int>? onChunkHashed,
        CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            buffer.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        int read;
        while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            onChunkHashed?.Invoke(read);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static string DescribeStorageStep(string stepKey) =>
        stepKey switch
        {
            "clear-usb-disk" => "已清空目标 U 盘原有分区表",
            "initialize-usb-mbr" => "已初始化 MBR 分区表",
            "create-usb-boot-partition" => "已创建启动分区",
            "format-usb-boot-fat32" => "已格式化 FAT32 启动分区",
            "create-usb-data-partition" => "已创建剩余空间数据分区",
            "format-usb-data-ntfs" or "format-usb-data-exfat" => "已格式化剩余空间数据分区",
            _ => $"已执行存储步骤 {stepKey}"
        };

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
