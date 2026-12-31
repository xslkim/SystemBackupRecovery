using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Files;

namespace SysBack.Windows.Backups;

/// <summary>
/// 备份目录快速扫描、完整防替换校验与安全删除服务（PLAN.md §3.1、§5.5 第 1 项、§6.5；TASKS.md T22）。
/// </summary>
public sealed class BackupRepository
{
    private const string PartialDirectorySuffix = ".partial";
    private const int HashChunkSizeBytes = 16 * 1024 * 1024;
    private static ReadOnlySpan<byte> WimMagicSignature => "MSWIM\0\0\0"u8;

    private readonly IWimEngine _wimEngine;
    private readonly WindowsFileIdentityResolver _identityResolver;

    public BackupRepository(IWimEngine wimEngine, WindowsFileIdentityResolver? identityResolver = null)
    {
        ArgumentNullException.ThrowIfNull(wimEngine);
        _wimEngine = wimEngine;
        _identityResolver = identityResolver ?? new WindowsFileIdentityResolver();
    }

    public BackupCatalogScanResult ScanDirectory(string catalogRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(catalogRootDirectory))
        {
            throw new ArgumentException("Catalog root directory must not be empty.", nameof(catalogRootDirectory));
        }

        string fullRoot = Path.GetFullPath(catalogRootDirectory);
        if (!Directory.Exists(fullRoot))
        {
            return new BackupCatalogScanResult([], [], []);
        }

        var valid = new List<BackupListEntry>();
        var invalid = new List<InvalidBackupDirectoryEntry>();
        var ignoredPartials = new List<string>();

        foreach (string subDir in Directory.EnumerateDirectories(fullRoot))
        {
            string folderName = Path.GetFileName(subDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (folderName.EndsWith(PartialDirectorySuffix, StringComparison.OrdinalIgnoreCase))
            {
                ignoredPartials.Add(subDir);
                continue;
            }

            try
            {
                valid.Add(InspectQuick(subDir));
            }
            catch (SysBackException ex)
            {
                invalid.Add(new InvalidBackupDirectoryEntry(subDir, ex.Error.Detail ?? ex.Error.Id.ToString()));
            }
            catch (Exception ex)
            {
                invalid.Add(new InvalidBackupDirectoryEntry(subDir, ex.Message));
            }
        }

        valid.Sort((a, b) => b.Manifest.CreatedUtc.CompareTo(a.Manifest.CreatedUtc));
        return new BackupCatalogScanResult(valid, invalid, ignoredPartials);
    }

    public BackupListEntry InspectQuick(string backupDirectoryOrFilePath)
    {
        var (dirPath, wimPath, jsonPath) = ResolveAndValidateBackupPairPaths(backupDirectoryOrFilePath);

        EnsureDirectoryNotReparsePoint(dirPath);
        EnsureFileNotReparsePoint(wimPath);
        EnsureFileNotReparsePoint(jsonPath);

        FileInfo jsonInfo = new(jsonPath);
        if (jsonInfo.Length <= 0 || jsonInfo.Length > BackupManifestSerializer.MaxManifestBytes)
        {
            throw CreateBackupInvalid("Manifest JSON file size is invalid or exceeds limits.");
        }

        byte[] jsonBytes = File.ReadAllBytes(jsonPath);
        BackupManifest manifest = BackupManifestSerializer.Deserialize(jsonBytes);

        FileInfo wimInfo = new(wimPath);
        if (wimInfo.Length != manifest.Wim.FileSizeBytes)
        {
            throw CreateBackupInvalid(
                $"WIM actual byte length ({wimInfo.Length}) does not match manifest wim.fileSizeBytes ({manifest.Wim.FileSizeBytes}).");
        }

        return new BackupListEntry
        {
            DirectoryPath = dirPath,
            WimPath = wimPath,
            ManifestPath = jsonPath,
            Manifest = manifest
        };
    }

    public async Task<VerifiedBackup> VerifyFullAsync(
        string backupDirectoryOrFilePath,
        IProgress<BackupVerificationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCanceled(cancellationToken);
        var (dirPath, wimPath, jsonPath) = ResolveAndValidateBackupPairPaths(backupDirectoryOrFilePath);

        SafeFileHandle? dirGuard = null;
        LockedFileIdentity? wimLock = null;
        LockedFileIdentity? jsonLock = null;

        try
        {
            dirGuard = OpenDirectoryGuardHandleNoFollow(dirPath);
            jsonLock = _identityResolver.OpenReadAndResolve(jsonPath, disallowReparsePoint: true);
            wimLock = _identityResolver.OpenReadAndResolve(wimPath, disallowReparsePoint: true);

            // PLAN.md §5.1 item 3: WIM and JSON must reside in the same directory and on the same volume.
            if (jsonLock.Identity.VolumeGuid != wimLock.Identity.VolumeGuid ||
                jsonLock.Identity.VolumeSerialNumber != wimLock.Identity.VolumeSerialNumber)
            {
                throw CreateBackupInvalid("Backup WIM and JSON files do not reside on the same underlying volume.");
            }

            long jsonLen = jsonLock.Identity.FileSizeBytes;
            if (jsonLen <= 0 || jsonLen > BackupManifestSerializer.MaxManifestBytes)
            {
                throw CreateBackupInvalid("Manifest JSON file size is invalid or exceeds maximum allowed size.");
            }

            byte[] jsonBytes = ReadAllBytesFromHandle(jsonLock.Handle, checked((int)jsonLen));
            string manifestSha256 = Convert.ToHexString(SHA256.HashData(jsonBytes)).ToLowerInvariant();
            BackupManifest manifest = BackupManifestSerializer.Deserialize(jsonBytes);

            long wimLen = wimLock.Identity.FileSizeBytes;
            if (wimLen != manifest.Wim.FileSizeBytes)
            {
                throw CreateBackupInvalid(
                    $"WIM file size ({wimLen}) conflicts with manifest wim.fileSizeBytes ({manifest.Wim.FileSizeBytes}).");
            }

            VerifyWimHeaderMagic(wimLock.Handle, wimLen);

            // Cross-check WIM header and XML descriptions via IWimEngine (opens GENERIC_READ, compatible with wimLock).
            WimInfo wimInfo = await _wimEngine.ReadInfoAsync(wimPath, cancellationToken).ConfigureAwait(false);
            if (wimInfo.FileSizeBytes != manifest.Wim.FileSizeBytes || wimInfo.Compression != manifest.Wim.Compression)
            {
                throw CreateBackupInvalid("WIM header compression or byte size conflicts with manifest.");
            }

            WimXmlDocument xmlDoc = MapWimInfoToXmlDocument(wimInfo);
            WimXmlMetadata.ValidateAgainstManifest(manifest, xmlDoc);

            // Stream the entire WIM file sequentially from the locked SafeFileHandle to verify SHA-256.
            string actualWimSha256 = await ComputeSha256FromLockedHandleAsync(
                wimLock.Handle,
                wimLen,
                progress,
                cancellationToken).ConfigureAwait(false);

            if (!string.Equals(actualWimSha256, manifest.Wim.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateBackupInvalid(
                    $"WIM SHA-256 digest mismatch (expected {manifest.Wim.Sha256}, actual {actualWimSha256}).");
            }

            var backupIdentity = new BackupFileIdentity
            {
                BackupId = manifest.BackupId,
                WimFileSizeBytes = wimLen,
                WimSha256 = actualWimSha256,
                ManifestFileSizeBytes = jsonLen,
                ManifestSha256 = manifestSha256
            };

            var verified = new VerifiedBackup(
                dirPath,
                wimPath,
                jsonPath,
                manifest,
                backupIdentity,
                dirGuard,
                wimLock,
                jsonLock,
                _identityResolver);

            // Ownership transferred to VerifiedBackup
            dirGuard = null;
            wimLock = null;
            jsonLock = null;
            return verified;
        }
        finally
        {
            wimLock?.Dispose();
            jsonLock?.Dispose();
            dirGuard?.Dispose();
        }
    }

    /// <summary>
    /// 备份刚刚在同一卷完成全量 SHA-256 顺序读取并执行原子目录改名（<c>.partial</c> → 正式目录）后的快速发布复核。
    /// 打开防替换只读句柄核对同一卷、清单完整性、WIM 头与 XML 跨文件一致性；若底层 128 位文件 ID、卷标识与长度完全未变，
    /// 则直接复用刚测得的 SHA-256，避免在外置移动硬盘上重复读取数十 GB 的 WIM 文件第二次。
    /// </summary>
    public async Task<BackupFileIdentity> VerifyPublishedAfterHashingAsync(
        string backupDirectoryOrFilePath,
        FileIdentityInfo preMoveHashedWimIdentity,
        string preMoveWimSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preMoveHashedWimIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(preMoveWimSha256);
        ThrowIfCanceled(cancellationToken);

        var (dirPath, wimPath, jsonPath) = ResolveAndValidateBackupPairPaths(backupDirectoryOrFilePath);

        using SafeFileHandle dirGuard = OpenDirectoryGuardHandleNoFollow(dirPath);
        using LockedFileIdentity jsonLock = _identityResolver.OpenReadAndResolve(jsonPath, disallowReparsePoint: true);
        using LockedFileIdentity wimLock = _identityResolver.OpenReadAndResolve(wimPath, disallowReparsePoint: true);

        if (jsonLock.Identity.VolumeGuid != wimLock.Identity.VolumeGuid ||
            jsonLock.Identity.VolumeSerialNumber != wimLock.Identity.VolumeSerialNumber)
        {
            throw CreateBackupInvalid("Backup WIM and JSON files do not reside on the same underlying volume.");
        }

        long jsonLen = jsonLock.Identity.FileSizeBytes;
        if (jsonLen <= 0 || jsonLen > BackupManifestSerializer.MaxManifestBytes)
        {
            throw CreateBackupInvalid("Manifest JSON file size is invalid or exceeds maximum allowed size.");
        }

        byte[] jsonBytes = ReadAllBytesFromHandle(jsonLock.Handle, checked((int)jsonLen));
        string manifestSha256 = Convert.ToHexString(SHA256.HashData(jsonBytes)).ToLowerInvariant();
        BackupManifest manifest = BackupManifestSerializer.Deserialize(jsonBytes);

        long wimLen = wimLock.Identity.FileSizeBytes;
        if (wimLen != manifest.Wim.FileSizeBytes)
        {
            throw CreateBackupInvalid(
                $"WIM file size ({wimLen}) conflicts with manifest wim.fileSizeBytes ({manifest.Wim.FileSizeBytes}).");
        }

        VerifyWimHeaderMagic(wimLock.Handle, wimLen);

        WimInfo wimInfo = await _wimEngine.ReadInfoAsync(wimPath, cancellationToken).ConfigureAwait(false);
        if (wimInfo.FileSizeBytes != manifest.Wim.FileSizeBytes || wimInfo.Compression != manifest.Wim.Compression)
        {
            throw CreateBackupInvalid("WIM header compression or byte size conflicts with manifest.");
        }

        WimXmlDocument xmlDoc = MapWimInfoToXmlDocument(wimInfo);
        WimXmlMetadata.ValidateAgainstManifest(manifest, xmlDoc);

        string actualWimSha256;
        if (wimLock.Identity.HasSameFileIdentity(preMoveHashedWimIdentity) &&
            wimLock.Identity.FileSizeBytes == preMoveHashedWimIdentity.FileSizeBytes)
        {
            actualWimSha256 = preMoveWimSha256.ToLowerInvariant();
        }
        else
        {
            actualWimSha256 = await ComputeSha256FromLockedHandleAsync(
                wimLock.Handle,
                wimLen,
                progress: null,
                cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(actualWimSha256, manifest.Wim.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw CreateBackupInvalid(
                $"WIM SHA-256 digest mismatch (expected {manifest.Wim.Sha256}, actual {actualWimSha256}).");
        }

        return new BackupFileIdentity
        {
            BackupId = manifest.BackupId,
            WimFileSizeBytes = wimLen,
            WimSha256 = actualWimSha256,
            ManifestFileSizeBytes = jsonLen,
            ManifestSha256 = manifestSha256
        };
    }

    public async Task<BackupDeletionPlan> PrepareDeleteAsync(
        string backupDirectoryPath,
        CancellationToken cancellationToken = default)
    {
        ThrowIfCanceled(cancellationToken);
        if (string.IsNullOrWhiteSpace(backupDirectoryPath))
        {
            throw new ArgumentException("Backup directory path must not be empty.", nameof(backupDirectoryPath));
        }

        string fullDir = Path.GetFullPath(backupDirectoryPath);
        if (!Directory.Exists(fullDir))
        {
            throw CreateBackupInvalid("Backup directory to delete does not exist.");
        }

        EnsureDirectoryNotReparsePoint(fullDir);
        var (dirPath, wimPath, jsonPath) = ResolveAndValidateBackupPairPaths(fullDir);

        using LockedFileIdentity jsonLock = _identityResolver.OpenReadAndResolve(jsonPath, disallowReparsePoint: true);
        using LockedFileIdentity wimLock = _identityResolver.OpenReadAndResolve(wimPath, disallowReparsePoint: true);

        if (jsonLock.Identity.VolumeGuid != wimLock.Identity.VolumeGuid ||
            jsonLock.Identity.VolumeSerialNumber != wimLock.Identity.VolumeSerialNumber)
        {
            throw CreateBackupInvalid("WIM and JSON reside on different volumes; refusing delete.");
        }

        long jsonLen = jsonLock.Identity.FileSizeBytes;
        if (jsonLen <= 0 || jsonLen > BackupManifestSerializer.MaxManifestBytes)
        {
            throw CreateBackupInvalid("Manifest JSON size is out of bounds; refusing delete.");
        }

        byte[] jsonBytes = ReadAllBytesFromHandle(jsonLock.Handle, checked((int)jsonLen));
        BackupManifest manifest = BackupManifestSerializer.Deserialize(jsonBytes);
        VerifyWimHeaderMagic(wimLock.Handle, wimLock.Identity.FileSizeBytes);

        // Verify WIM XML carries the same backupId so we never delete an unrelated .wim file.
        WimInfo wimInfo = await _wimEngine.ReadInfoAsync(wimPath, cancellationToken).ConfigureAwait(false);
        if (wimInfo.Images.Count == 0 || wimInfo.Images.Any(img => img.BackupId != manifest.BackupId))
        {
            throw CreateBackupInvalid("WIM backupId does not match manifest backupId; refusing delete.");
        }

        var filesToDelete = new[] { wimPath, jsonPath };
        var preservedUnrelated = Directory.EnumerateFileSystemEntries(dirPath)
            .Where(entry =>
                !string.Equals(Path.GetFullPath(entry), wimPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(Path.GetFullPath(entry), jsonPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new BackupDeletionPlan
        {
            DirectoryPath = dirPath,
            BackupId = manifest.BackupId,
            WimPath = wimPath,
            ManifestPath = jsonPath,
            WimIdentity = wimLock.Identity,
            ManifestIdentity = jsonLock.Identity,
            FilesToDelete = filesToDelete,
            PreservedUnrelatedEntries = preservedUnrelated
        };
    }

    public BackupDeletionResult ExecuteDelete(BackupDeletionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        EnsureDirectoryNotReparsePoint(plan.DirectoryPath);

        // Re-verify 128-bit file identity and non-reparse status right before deleting each file.
        using (LockedFileIdentity currentWim = _identityResolver.OpenReadAndResolve(plan.WimPath, disallowReparsePoint: true))
        {
            if (!plan.WimIdentity.HasSameFileIdentity(currentWim.Identity) ||
                currentWim.Identity.FileSizeBytes != plan.WimIdentity.FileSizeBytes)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Advice = "待删除的备份映像文件身份发生变化，已中止删除。",
                    Detail = "WIM file identity changed between PrepareDelete and ExecuteDelete."
                });
            }
        }

        using (LockedFileIdentity currentJson = _identityResolver.OpenReadAndResolve(plan.ManifestPath, disallowReparsePoint: true))
        {
            if (!plan.ManifestIdentity.HasSameFileIdentity(currentJson.Identity) ||
                currentJson.Identity.FileSizeBytes != plan.ManifestIdentity.FileSizeBytes)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.DeviceIdentityChanged,
                    Phase = OperationPhase.Verified,
                    Advice = "待删除的备份清单文件身份发生变化，已中止删除。",
                    Detail = "Manifest file identity changed between PrepareDelete and ExecuteDelete."
                });
            }
        }

        EnsureFileNotReparsePoint(plan.WimPath);
        EnsureFileNotReparsePoint(plan.ManifestPath);

        File.Delete(plan.WimPath);
        File.Delete(plan.ManifestPath);

        string[] remainingEntries = Directory.EnumerateFileSystemEntries(plan.DirectoryPath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool directoryRemoved = false;
        if (remainingEntries.Length == 0)
        {
            EnsureDirectoryNotReparsePoint(plan.DirectoryPath);
            // recursive: false strictly prevents traversing any newly created subdir or junction!
            Directory.Delete(plan.DirectoryPath, recursive: false);
            directoryRemoved = true;
        }

        return new BackupDeletionResult(
            DeletedFiles: [plan.WimPath, plan.ManifestPath],
            DirectoryRemoved: directoryRemoved,
            PreservedEntries: remainingEntries);
    }

    private static (string DirectoryPath, string WimPath, string ManifestPath) ResolveAndValidateBackupPairPaths(
        string backupDirectoryOrFilePath)
    {
        if (string.IsNullOrWhiteSpace(backupDirectoryOrFilePath))
        {
            throw new ArgumentException("Backup path must not be empty.", nameof(backupDirectoryOrFilePath));
        }

        string fullInput = Path.GetFullPath(backupDirectoryOrFilePath);
        string dirPath;

        if (Directory.Exists(fullInput))
        {
            dirPath = fullInput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else if (File.Exists(fullInput))
        {
            string ext = Path.GetExtension(fullInput);
            if (!ext.Equals(".wim", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                throw CreateBackupInvalid("Selected file is neither a .wim nor a .json backup file.");
            }

            dirPath = Path.GetDirectoryName(fullInput)
                ?? throw CreateBackupInvalid("Cannot resolve parent directory for backup file.");
        }
        else
        {
            throw CreateBackupInvalid("Backup directory or file pair does not exist.");
        }

        if (IsInsidePartialDirectory(dirPath))
        {
            throw CreateBackupInvalid("Incomplete '.partial' temporary backup directories cannot be opened or restored.");
        }

        string[] wimFiles = Directory.GetFiles(dirPath, "*.wim", SearchOption.TopDirectoryOnly);
        string[] jsonFiles = Directory.GetFiles(dirPath, "*.json", SearchOption.TopDirectoryOnly);

        if (wimFiles.Length == 0)
        {
            throw CreateBackupInvalid("Backup directory does not contain a .wim file.");
        }

        if (jsonFiles.Length == 0)
        {
            throw CreateBackupInvalid("Backup directory is missing its companion .json manifest file.");
        }

        if (wimFiles.Length > 1 || jsonFiles.Length > 1)
        {
            throw CreateBackupInvalid(
                $"Backup directory contains conflicting file pairs ({wimFiles.Length} .wim, {jsonFiles.Length} .json).");
        }

        string wimPath = Path.GetFullPath(wimFiles[0]);
        string jsonPath = Path.GetFullPath(jsonFiles[0]);
        string wimStem = Path.GetFileNameWithoutExtension(wimPath);
        string jsonStem = Path.GetFileNameWithoutExtension(jsonPath);

        if (!string.Equals(wimStem, jsonStem, StringComparison.OrdinalIgnoreCase))
        {
            throw CreateBackupInvalid(
                $"Backup WIM and JSON base names do not match ('{wimStem}.wim' vs '{jsonStem}.json').");
        }

        return (dirPath, wimPath, jsonPath);
    }

    private static bool IsInsidePartialDirectory(string directoryPath)
    {
        DirectoryInfo? current = new(directoryPath);
        while (current is not null)
        {
            if (current.Name.EndsWith(PartialDirectorySuffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static void EnsureDirectoryNotReparsePoint(string directoryPath)
    {
        FileAttributes attrs = File.GetAttributes(directoryPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.UnsupportedFile,
                Phase = OperationPhase.Verified,
                Advice = "备份目录不能是符号链接或目录联接。",
                Detail = "Backup directory is a reparse point."
            });
        }
    }

    private static void EnsureFileNotReparsePoint(string filePath)
    {
        FileAttributes attrs = File.GetAttributes(filePath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.UnsupportedFile,
                Phase = OperationPhase.Verified,
                Advice = "备份文件不能是符号链接或重解析点。",
                Detail = "Backup file is a reparse point."
            });
        }
    }

    private static SafeFileHandle OpenDirectoryGuardHandleNoFollow(string directoryPath)
    {
        const uint FileListDirectory = 0x0001;
        const uint FileShareReadWriteNoDelete = 0x00000001 | 0x00000002;
        const uint OpenExisting = 3;
        const uint BackupAndOpenReparse = 0x02000000 | 0x00200000;

        SafeFileHandle handle = CreateFileW(
            directoryPath,
            FileListDirectory,
            FileShareReadWriteNoDelete,
            IntPtr.Zero,
            OpenExisting,
            BackupAndOpenReparse,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw CreateBackupInvalid($"Failed to lock backup parent directory (Win32 error {err}).");
        }

        EnsureDirectoryNotReparsePoint(directoryPath);
        return handle;
    }

    private static byte[] ReadAllBytesFromHandle(SafeFileHandle handle, int length)
    {
        byte[] buffer = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = RandomAccess.Read(handle, buffer.AsSpan(offset), offset);
            if (read <= 0)
            {
                throw CreateBackupInvalid("Unexpected end of file while reading manifest handle.");
            }

            offset += read;
        }

        return buffer;
    }

    private static void VerifyWimHeaderMagic(SafeFileHandle wimHandle, long wimLength)
    {
        if (wimLength < 8)
        {
            throw CreateBackupInvalid("WIM file is smaller than the 8-byte MSWIM header signature.");
        }

        Span<byte> magic = stackalloc byte[8];
        int read = RandomAccess.Read(wimHandle, magic, 0);
        if (read != 8 || !magic.SequenceEqual(WimMagicSignature))
        {
            throw CreateBackupInvalid("WIM file does not start with a valid MSWIM signature.");
        }
    }

    private static WimXmlDocument MapWimInfoToXmlDocument(WimInfo wimInfo)
    {
        if (wimInfo.Images.Count == 0)
        {
            throw CreateBackupInvalid("WIM contains zero images.");
        }

        var entries = new List<WimXmlImageEntry>(wimInfo.Images.Count);
        foreach (WimImageInfo img in wimInfo.Images)
        {
            if (img.BackupId is null || img.BackupId == Guid.Empty)
            {
                throw CreateBackupInvalid($"WIM image {img.Index} is missing <SYSBACK><BACKUPID>.");
            }

            if (img.Role is null)
            {
                throw CreateBackupInvalid($"WIM image {img.Index} is missing <SYSBACK><ROLE>.");
            }

            entries.Add(new WimXmlImageEntry
            {
                Index = img.Index,
                BackupId = img.BackupId.Value,
                Role = img.Role.Value,
                Name = img.Name,
                Description = img.Description,
                FileCount = img.FileCount,
                TotalBytes = img.UncompressedSizeBytes
            });
        }

        return new WimXmlDocument
        {
            TotalBytes = wimInfo.FileSizeBytes,
            Images = entries
        };
    }

    private static Task<string> ComputeSha256FromLockedHandleAsync(
        SafeFileHandle wimHandle,
        long totalBytes,
        IProgress<BackupVerificationProgress>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (totalBytes <= 0)
            {
                return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }

            byte[] activeBuf = new byte[HashChunkSizeBytes];
            byte[] nextBuf = new byte[HashChunkSizeBytes];
            long offset = 0;

            ThrowIfCanceled(cancellationToken);
            int initialToRead = (int)Math.Min(activeBuf.Length, totalBytes);
            int activeLen = RandomAccess.Read(wimHandle, activeBuf.AsSpan(0, initialToRead), 0);
            if (activeLen <= 0)
            {
                throw CreateBackupInvalid($"Unexpected EOF while hashing WIM at offset 0 of {totalBytes}.");
            }

            while (activeLen > 0)
            {
                ThrowIfCanceled(cancellationToken);

                byte[] bufToHash = activeBuf;
                int lenToHash = activeLen;
                long nextOffset = offset + lenToHash;
                byte[] bufForNextRead = nextBuf;

                Task<int>? nextReadTask = null;
                if (nextOffset < totalBytes)
                {
                    int nextToRead = (int)Math.Min(bufForNextRead.Length, totalBytes - nextOffset);
                    nextReadTask = Task.Run(() => RandomAccess.Read(wimHandle, bufForNextRead.AsSpan(0, nextToRead), nextOffset));
                }

                sha.AppendData(bufToHash, 0, lenToHash);
                offset = nextOffset;

                if (progress is not null)
                {
                    int pct = (int)((offset * 100L) / totalBytes);
                    progress.Report(new BackupVerificationProgress(offset, totalBytes, Math.Clamp(pct, 0, 100)));
                }

                if (nextReadTask is not null)
                {
                    activeLen = nextReadTask.GetAwaiter().GetResult();
                    if (activeLen <= 0)
                    {
                        throw CreateBackupInvalid(
                            $"Unexpected EOF while hashing WIM at offset {offset} of {totalBytes}.");
                    }
                }
                else
                {
                    activeLen = 0;
                }

                (activeBuf, nextBuf) = (nextBuf, activeBuf);
            }

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }, CancellationToken.None);
    }

    private static void ThrowIfCanceled(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                Phase = OperationPhase.Canceled,
                Advice = "备份校验操作已按请求取消。",
                Detail = "Backup verification canceled."
            });
        }
    }

    private static SysBackException CreateBackupInvalid(string detail) =>
        new(new SysBackError
        {
            Id = SysBackErrorId.BackupInvalid,
            Phase = OperationPhase.Verified,
            Advice = "所选备份文件缺失、损坏或校验不一致，硬盘尚未被改动。请更换其他完整备份后再试。",
            Detail = detail
        });

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);
}
