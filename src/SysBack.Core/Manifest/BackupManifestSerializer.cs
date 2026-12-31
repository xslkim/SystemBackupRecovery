using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SysBack.Core.Diagnostics;

namespace SysBack.Core.Manifest;

/// <summary>
/// 备份清单（schema <c>sysback/1</c>，PLAN.md §3.2）的严格序列化、读取与跨字段校验器。
/// </summary>
public static class BackupManifestSerializer
{
    public const int CurrentSchemaVersion = 1;
    public const int CurrentReaderVersion = 1;
    public const int MaxManifestBytes = 512 * 1024;
    public const int MaxJsonNestingDepth = 16;
    public const int MaxArrayLength = 256;
    public const int MaxPartitionsCount = 128;
    public const int MaxTokenStringLength = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> AllowedRootProperties = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "minReaderVersion",
        "backupId",
        "createdUtc",
        "producerVersion",
        "engine",
        "source",
        "capture",
        "images",
        "winre",
        "wim",
        "blockImage",
    };

    private static readonly HashSet<string> AllowedSourceProperties = new(StringComparer.Ordinal)
    {
        "windowsVersion",
        "windowsBuild",
        "architecture",
        "edition",
        "firmwareMode",
        "sourceDiskSizeBytes",
        "logicalSectorSize",
        "physicalSectorSize",
        "partitions",
        "windowsDriveLetter",
        "deviceDisplayName",
    };

    private static readonly HashSet<string> AllowedPartitionProperties = new(StringComparer.Ordinal)
    {
        "typeGuid",
        "uniqueGuid",
        "offsetBytes",
        "lengthBytes",
        "role",
    };

    private static readonly HashSet<string> AllowedCaptureProperties = new(StringComparer.Ordinal)
    {
        "method",
        "capturedUtc",
        "vssWriters",
        "exclusionPolicyVersion",
        "imageSources",
        "sourceEncryption",
    };

    private static readonly HashSet<string> AllowedWriterProperties = new(StringComparer.Ordinal)
    {
        "writerName",
        "state",
    };

    private static readonly HashSet<string> AllowedImageSourceProperties = new(StringComparer.Ordinal)
    {
        "index",
        "source",
        "capturedUtc",
    };

    private static readonly HashSet<string> AllowedImageProperties = new(StringComparer.Ordinal)
    {
        "index",
        "role",
        "fileCount",
        "expandedSizeUpperBoundBytes",
        "sourceUsedBytes",
        "sourcePartitionGuid",
    };

    private static readonly HashSet<string> AllowedWinReProperties = new(StringComparer.Ordinal)
    {
        "kind",
        "imageIndex",
        "archivePath",
        "wimSizeBytes",
    };

    private static readonly HashSet<string> AllowedWimProperties = new(StringComparer.Ordinal)
    {
        "fileSizeBytes",
        "compression",
        "sha256",
    };

    private static readonly HashSet<string> AllowedBlockImageProperties = new(StringComparer.Ordinal)
    {
        "fileSizeBytes",
        "compression",
        "sha256",
        "sourcePartitionLengthBytes",
        "logicalSectorSize",
        "bytesPerCluster",
        "allocatedPayloadBytes",
        "zeroedExcludeBytes",
        "chunkSizeBytes",
        "chunkCount",
    };

    /// <summary>校验并序列化备份清单为规范 UTF-8 JSON 字符串（无 BOM）。</summary>
    public static string Serialize(BackupManifest manifest, bool indented = true)
    {
        byte[] utf8 = SerializeToUtf8Bytes(manifest, indented);
        return StrictUtf8.GetString(utf8);
    }

    /// <summary>校验并序列化备份清单为规范 UTF-8 字节数组（无 BOM）。</summary>
    public static byte[] SerializeToUtf8Bytes(BackupManifest manifest, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Validate(manifest);

        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented, NewLine = "\n" }))
        {
            WriteManifest(writer, manifest);
            writer.Flush();
        }

        if (buffer.WrittenCount > MaxManifestBytes)
        {
            throw CreateInvalid("Serialized manifest exceeds maximum allowed byte size.");
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>严格解析并校验 JSON 字符串。</summary>
    public static BackupManifest Deserialize(string json)
    {
        if (string.IsNullOrEmpty(json))
        {
            throw CreateInvalid("Manifest JSON cannot be null or empty.");
        }

        byte[] utf8;
        try
        {
            utf8 = StrictUtf8.GetBytes(json);
        }
        catch (EncoderFallbackException ex)
        {
            throw CreateInvalid("Manifest JSON contains invalid Unicode scalar values.", ex);
        }

        return Deserialize(utf8);
    }

    /// <summary>严格解析并校验 UTF-8 字节流。</summary>
    public static BackupManifest Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
        {
            throw CreateInvalid("Manifest payload is empty.");
        }

        if (utf8Json.Length > MaxManifestBytes)
        {
            throw CreateInvalid($"Manifest payload exceeds {MaxManifestBytes} bytes.");
        }

        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json[3..];
            if (utf8Json.IsEmpty)
            {
                throw CreateInvalid("Manifest payload contains only a UTF-8 BOM.");
            }
        }

        try
        {
            _ = StrictUtf8.GetCharCount(utf8Json);
        }
        catch (DecoderFallbackException ex)
        {
            throw CreateInvalid("Manifest payload contains invalid UTF-8 byte sequences.", ex);
        }

        VerifyStrictJsonTokens(utf8Json);

        using JsonDocument doc = ParseDocument(utf8Json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalid("Manifest root must be a JSON object.");
        }

        int schemaVersion = ReadRequiredInt32(root, "schemaVersion");
        int minReaderVersion = ReadRequiredInt32(root, "minReaderVersion");
        ValidateVersions(schemaVersion, minReaderVersion);

        EnsureAllowedProperties(root, AllowedRootProperties, "root");

        Guid backupId = ReadRequiredGuid(root, "backupId");
        DateTimeOffset createdUtc = ReadRequiredUtcTimestamp(root, "createdUtc");
        string producerVersion = ReadRequiredString(root, "producerVersion", maxLength: 64);
        BackupEngineKind engine = root.TryGetProperty("engine", out JsonElement engProp) && engProp.ValueKind != JsonValueKind.Null
            ? ParseEngineKind(ReadRequiredString(root, "engine", maxLength: 16))
            : BackupEngineKind.Wim;
        BackupSource source = ParseSource(ReadRequiredObject(root, "source"));
        BackupCapture capture = ParseCapture(ReadRequiredObject(root, "capture"));
        IReadOnlyList<ManifestImage> images = ParseImages(ReadRequiredArray(root, "images", maxItems: 3));
        WinReManifest winRe = ParseWinRe(ReadRequiredObject(root, "winre"));

        WimManifest? wim = root.TryGetProperty("wim", out JsonElement wimProp) && wimProp.ValueKind != JsonValueKind.Null
            ? ParseWim(ReadRequiredObject(root, "wim"))
            : null;

        BlockImageManifest? blockImage = root.TryGetProperty("blockImage", out JsonElement blkProp) && blkProp.ValueKind != JsonValueKind.Null
            ? ParseBlockImage(ReadRequiredObject(root, "blockImage"))
            : null;

        var manifest = new BackupManifest
        {
            SchemaVersion = schemaVersion,
            MinReaderVersion = minReaderVersion,
            BackupId = backupId,
            CreatedUtc = createdUtc,
            ProducerVersion = producerVersion,
            Engine = engine,
            Source = source,
            Capture = capture,
            Images = images,
            WinRe = winRe,
            Wim = wim,
            BlockImage = blockImage,
        };

        Validate(manifest);
        return manifest;
    }

    /// <summary>执行完整的字段与跨字段一致性校验（§3.2）。</summary>
    public static void Validate(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        ValidateVersions(manifest.SchemaVersion, manifest.MinReaderVersion);

        if (manifest.BackupId == Guid.Empty)
        {
            throw CreateInvalid("backupId must not be an empty GUID.");
        }

        EnsureUtcOffset(manifest.CreatedUtc, "createdUtc");
        ValidateNonEmptySafeString(manifest.ProducerVersion, "producerVersion", maxLength: 64);

        if (manifest.Source is null)
        {
            throw CreateInvalid("source is required.");
        }

        if (manifest.Capture is null)
        {
            throw CreateInvalid("capture is required.");
        }

        if (manifest.Images is null)
        {
            throw CreateInvalid("images is required.");
        }

        if (manifest.WinRe is null)
        {
            throw CreateInvalid("winre is required.");
        }

        if (!Enum.IsDefined(manifest.Engine))
        {
            throw CreateInvalid("engine must be 'wim' or 'block'.");
        }

        ValidateSource(manifest.Source);
        ValidateImages(manifest.Images, manifest.Source);
        ValidateCapture(manifest.Capture, manifest.Images);
        ValidateWinRe(manifest.WinRe, manifest.Images);

        if (manifest.Engine == BackupEngineKind.Wim)
        {
            if (manifest.Wim is null)
            {
                throw CreateInvalid("wim is required when engine is 'wim'.");
            }

            if (manifest.BlockImage is not null)
            {
                throw CreateInvalid("blockImage must be omitted or null when engine is 'wim'.");
            }

            ValidateWim(manifest.Wim);
        }
        else
        {
            if (manifest.BlockImage is null)
            {
                throw CreateInvalid("blockImage is required when engine is 'block'.");
            }

            if (manifest.Wim is not null)
            {
                throw CreateInvalid("wim must be omitted or null when engine is 'block'.");
            }

            if (manifest.Capture.SourceEncryption != SourceEncryptionState.NotEncrypted)
            {
                throw CreateInvalid("Block-level partition backups require an unencrypted NTFS source volume (sourceEncryption = 'not-encrypted').");
            }

            ValidateBlockImage(manifest.BlockImage, manifest.Source);
        }
    }

    private static void ValidateVersions(int schemaVersion, int minReaderVersion)
    {
        if (schemaVersion <= 0 || minReaderVersion <= 0)
        {
            throw CreateInvalid("schemaVersion and minReaderVersion must be positive integers.");
        }

        if (minReaderVersion > CurrentReaderVersion)
        {
            throw CreateVersionUnsupported(
                $"Manifest requires minReaderVersion {minReaderVersion}, current reader supports {CurrentReaderVersion}.");
        }

        if (schemaVersion != CurrentSchemaVersion)
        {
            throw CreateVersionUnsupported(
                $"Manifest schemaVersion {schemaVersion} is not supported by reader v{CurrentReaderVersion}.");
        }

        if (minReaderVersion > schemaVersion)
        {
            throw CreateInvalid("minReaderVersion cannot exceed schemaVersion.");
        }
    }

    private static void ValidateSource(BackupSource source)
    {
        ValidateNonEmptySafeString(source.WindowsVersion, "source.windowsVersion", maxLength: 128);
        ValidateNonEmptySafeString(source.WindowsBuild, "source.windowsBuild", maxLength: 64);
        ValidateNonEmptySafeString(source.Architecture, "source.architecture", maxLength: 16);
        if (!string.Equals(source.Architecture, "x64", StringComparison.Ordinal))
        {
            throw CreateVersionUnsupported($"Unsupported source architecture '{source.Architecture}'; only x64 is supported.");
        }

        ValidateNonEmptySafeString(source.Edition, "source.edition", maxLength: 128);

        if (!Enum.IsDefined(source.FirmwareMode) || source.FirmwareMode != FirmwareMode.Uefi)
        {
            throw CreateVersionUnsupported("Only UEFI firmware mode is supported.");
        }

        if (source.SourceDiskSizeBytes <= 0)
        {
            throw CreateInvalid("source.sourceDiskSizeBytes must be positive.");
        }

        if (source.LogicalSectorSize is not (512 or 4096))
        {
            throw CreateInvalid("source.logicalSectorSize must be 512 or 4096.");
        }

        if (source.PhysicalSectorSize < source.LogicalSectorSize
            || source.PhysicalSectorSize > 65536
            || !BitOperations.IsPow2(source.PhysicalSectorSize))
        {
            throw CreateInvalid("source.physicalSectorSize must be a power of two >= logicalSectorSize.");
        }

        if (string.IsNullOrEmpty(source.WindowsDriveLetter)
            || source.WindowsDriveLetter.Length != 2
            || !char.IsAsciiLetter(source.WindowsDriveLetter[0])
            || source.WindowsDriveLetter[1] != ':')
        {
            throw CreateInvalid("source.windowsDriveLetter must have the format '<Letter>:' (e.g. 'C:').");
        }

        if (source.DeviceDisplayName is not null)
        {
            ValidateNonEmptySafeString(source.DeviceDisplayName, "source.deviceDisplayName", maxLength: 256);
        }

        if (source.Partitions is null || source.Partitions.Count == 0 || source.Partitions.Count > MaxPartitionsCount)
        {
            throw CreateInvalid($"source.partitions must contain between 1 and {MaxPartitionsCount} partitions.");
        }

        var uniqueGuids = new HashSet<Guid>();
        var intervals = new List<(long Start, long End)>(source.Partitions.Count);
        bool hasWindowsPartition = false;

        foreach (SourcePartition partition in source.Partitions)
        {
            if (partition is null)
            {
                throw CreateInvalid("source.partitions cannot contain null entries.");
            }

            if (partition.TypeGuid == Guid.Empty)
            {
                throw CreateInvalid("source.partitions[].typeGuid cannot be empty.");
            }

            if (partition.UniqueGuid == Guid.Empty)
            {
                throw CreateInvalid("source.partitions[].uniqueGuid cannot be empty.");
            }

            if (!uniqueGuids.Add(partition.UniqueGuid))
            {
                throw CreateInvalid("Duplicate uniqueGuid in source.partitions.");
            }

            if (partition.OffsetBytes < 0 || partition.LengthBytes <= 0)
            {
                throw CreateInvalid("source.partitions[] offsetBytes must be >= 0 and lengthBytes > 0.");
            }

            long endExclusive;
            try
            {
                endExclusive = checked(partition.OffsetBytes + partition.LengthBytes);
            }
            catch (OverflowException ex)
            {
                throw CreateInvalid("Partition offset + length overflows Int64.", ex);
            }

            if (endExclusive > source.SourceDiskSizeBytes)
            {
                throw CreateInvalid("Partition range exceeds source.sourceDiskSizeBytes.");
            }

            if (!Enum.IsDefined(partition.Role))
            {
                throw CreateInvalid("Invalid partition role in source.partitions.");
            }

            if (partition.Role == SourcePartitionRole.Windows)
            {
                hasWindowsPartition = true;
            }

            intervals.Add((partition.OffsetBytes, endExclusive));
        }

        if (!hasWindowsPartition)
        {
            throw CreateInvalid("source.partitions must contain at least one windows partition.");
        }

        intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < intervals.Count; i++)
        {
            if (intervals[i].Start < intervals[i - 1].End)
            {
                throw CreateInvalid("source.partitions contains overlapping byte ranges.");
            }
        }
    }

    private static void ValidateImages(IReadOnlyList<ManifestImage> images, BackupSource source)
    {
        if (images.Count is < 1 or > 3)
        {
            throw CreateInvalid("images must contain between 1 and 3 image entries.");
        }

        var seenIndices = new HashSet<int>();
        var seenRoles = new HashSet<ImageRole>();
        Dictionary<Guid, SourcePartition> partitionsByGuid = source.Partitions.ToDictionary(p => p.UniqueGuid);

        for (int i = 0; i < images.Count; i++)
        {
            ManifestImage image = images[i] ?? throw CreateInvalid("images cannot contain null entries.");

            if (!Enum.IsDefined(image.Role))
            {
                throw CreateInvalid("Invalid image role.");
            }

            if (!seenIndices.Add(image.Index))
            {
                throw CreateInvalid($"Duplicate image index {image.Index}.");
            }

            if (!seenRoles.Add(image.Role))
            {
                throw CreateInvalid($"Duplicate image role '{image.Role}'.");
            }

            int expectedIndex = i + 1;
            if (image.Index != expectedIndex)
            {
                throw CreateInvalid($"Image indices must be 1-based and contiguous in order; expected {expectedIndex}, got {image.Index}.");
            }

            if (i == 0 && image.Role != ImageRole.Windows)
            {
                throw CreateInvalid("Image 1 must have role 'windows'.");
            }

            if (image.FileCount < 0)
            {
                throw CreateInvalid("images[].fileCount must be >= 0.");
            }

            if (image.SourceUsedBytes < 0 || image.ExpandedSizeUpperBoundBytes < 0)
            {
                throw CreateInvalid("images[] byte sizes must be >= 0.");
            }

            if (image.ExpandedSizeUpperBoundBytes < image.SourceUsedBytes)
            {
                throw CreateInvalid("images[].expandedSizeUpperBoundBytes must be >= sourceUsedBytes.");
            }

            if (image.SourcePartitionGuid == Guid.Empty)
            {
                throw CreateInvalid("images[].sourcePartitionGuid cannot be empty.");
            }

            if (!partitionsByGuid.TryGetValue(image.SourcePartitionGuid, out SourcePartition? matchedPartition))
            {
                throw CreateInvalid($"images[{i}].sourcePartitionGuid does not match any partition in source.partitions.");
            }

            bool roleCompatible = image.Role switch
            {
                ImageRole.Windows => matchedPartition.Role == SourcePartitionRole.Windows,
                ImageRole.Esp => matchedPartition.Role == SourcePartitionRole.Esp,
                ImageRole.WinRe => matchedPartition.Role is SourcePartitionRole.WinRe or SourcePartitionRole.Recovery,
                _ => false,
            };

            if (!roleCompatible)
            {
                throw CreateInvalid($"images[{i}] role '{image.Role}' conflicts with source partition role '{matchedPartition.Role}'.");
            }
        }
    }

    private static void ValidateCapture(BackupCapture capture, IReadOnlyList<ManifestImage> images)
    {
        if (!Enum.IsDefined(capture.Method))
        {
            throw CreateInvalid("Invalid capture.method.");
        }

        EnsureUtcOffset(capture.CapturedUtc, "capture.capturedUtc");

        if (capture.ExclusionPolicyVersion < 1)
        {
            throw CreateInvalid("capture.exclusionPolicyVersion must be >= 1.");
        }

        if (!Enum.IsDefined(capture.SourceEncryption))
        {
            throw CreateInvalid("Invalid capture.sourceEncryption.");
        }

        if (capture.Method == CaptureMethod.Offline)
        {
            if (capture.VssWriters is not null)
            {
                throw CreateInvalid("Offline capture must not include vssWriters.");
            }
        }
        else
        {
            if (capture.VssWriters is null || capture.VssWriters.Count == 0 || capture.VssWriters.Count > MaxArrayLength)
            {
                throw CreateInvalid("VSS capture must record non-empty vssWriters.");
            }

            foreach (VssWriterStatus writer in capture.VssWriters)
            {
                if (writer is null)
                {
                    throw CreateInvalid("capture.vssWriters cannot contain null entries.");
                }

                ValidateNonEmptySafeString(writer.WriterName, "capture.vssWriters[].writerName", maxLength: 128);
                ValidateNonEmptySafeString(writer.State, "capture.vssWriters[].state", maxLength: 64);
            }
        }

        if (capture.ImageSources is null || capture.ImageSources.Count != images.Count)
        {
            throw CreateInvalid("capture.imageSources count must match images count.");
        }

        var seenIndices = new HashSet<int>();
        foreach (ImageCaptureSource src in capture.ImageSources)
        {
            if (src is null)
            {
                throw CreateInvalid("capture.imageSources cannot contain null entries.");
            }

            if (src.Index < 1 || src.Index > images.Count || !seenIndices.Add(src.Index))
            {
                throw CreateInvalid("capture.imageSources must cover each image index 1..N exactly once.");
            }

            ValidateNonEmptySafeString(src.Source, "capture.imageSources[].source", maxLength: 256);
            EnsureUtcOffset(src.CapturedUtc, "capture.imageSources[].capturedUtc");
        }
    }

    private static void ValidateWinRe(WinReManifest winRe, IReadOnlyList<ManifestImage> images)
    {
        if (!Enum.IsDefined(winRe.Kind))
        {
            throw CreateInvalid("Invalid winre.kind.");
        }

        ManifestImage? separateWinReImage = images.FirstOrDefault(img => img.Role == ImageRole.WinRe);

        switch (winRe.Kind)
        {
            case WinReKind.Absent:
                if (winRe.ImageIndex is not null || winRe.ArchivePath is not null || winRe.WimSizeBytes is not null)
                {
                    throw CreateInvalid("winre fields imageIndex, archivePath, and wimSizeBytes must be null when kind is 'absent'.");
                }

                if (separateWinReImage is not null)
                {
                    throw CreateInvalid("winre.kind cannot be 'absent' when images contains a 'winre' image.");
                }

                break;

            case WinReKind.WindowsImage:
                if (separateWinReImage is not null)
                {
                    throw CreateInvalid("winre.kind cannot be 'windowsImage' when images contains a separate 'winre' image.");
                }

                if (winRe.ImageIndex != 1)
                {
                    throw CreateInvalid("winre.imageIndex must be 1 when kind is 'windowsImage'.");
                }

                ValidateSafeArchiveRelativePath(winRe.ArchivePath, "winre.archivePath");
                if (winRe.WimSizeBytes is null or <= 0 || winRe.WimSizeBytes > images[0].ExpandedSizeUpperBoundBytes)
                {
                    throw CreateInvalid("winre.wimSizeBytes must be > 0 and within image 1 expanded size.");
                }

                break;

            case WinReKind.SeparateImage:
                if (separateWinReImage is null)
                {
                    throw CreateInvalid("winre.kind 'separateImage' requires an image with role 'winre'.");
                }

                if (winRe.ImageIndex != separateWinReImage.Index)
                {
                    throw CreateInvalid("winre.imageIndex must match the index of the 'winre' image.");
                }

                ValidateSafeArchiveRelativePath(winRe.ArchivePath, "winre.archivePath");
                if (winRe.WimSizeBytes is null or <= 0 || winRe.WimSizeBytes > separateWinReImage.ExpandedSizeUpperBoundBytes)
                {
                    throw CreateInvalid("winre.wimSizeBytes must be > 0 and within the winre image expanded size.");
                }

                break;
        }
    }

    private static void ValidateWim(WimManifest wim)
    {
        if (wim.FileSizeBytes <= 0)
        {
            throw CreateInvalid("wim.fileSizeBytes must be > 0.");
        }

        if (!Enum.IsDefined(wim.Compression))
        {
            throw CreateInvalid("wim.compression must be 'xpress' or 'lzx'.");
        }

        if (!IsValidSha256Hex(wim.Sha256))
        {
            throw CreateInvalid("wim.sha256 must be exactly 64 hexadecimal characters.");
        }
    }

    private static void ValidateBlockImage(BlockImageManifest block, BackupSource source)
    {
        if (block.FileSizeBytes <= 0)
        {
            throw CreateInvalid("blockImage.fileSizeBytes must be > 0.");
        }

        if (!Enum.IsDefined(block.Compression))
        {
            throw CreateInvalid("blockImage.compression must be 'zstd' or 'none'.");
        }

        if (!IsValidSha256Hex(block.Sha256))
        {
            throw CreateInvalid("blockImage.sha256 must be exactly 64 hexadecimal characters.");
        }

        if (block.LogicalSectorSize != source.LogicalSectorSize)
        {
            throw CreateInvalid("blockImage.logicalSectorSize must match source.logicalSectorSize.");
        }

        if (block.BytesPerCluster < block.LogicalSectorSize ||
            block.BytesPerCluster > 2 * 1024 * 1024 ||
            !BitOperations.IsPow2(block.BytesPerCluster))
        {
            throw CreateInvalid("blockImage.bytesPerCluster must be a power of two within [logicalSectorSize, 2 MiB].");
        }

        SourcePartition winPart = source.Partitions.FirstOrDefault(p => p.Role == SourcePartitionRole.Windows)
            ?? throw CreateInvalid("source.partitions is missing Windows partition.");

        if (block.SourcePartitionLengthBytes != winPart.LengthBytes)
        {
            throw CreateInvalid("blockImage.sourcePartitionLengthBytes must equal the source Windows partition lengthBytes.");
        }

        if (block.AllocatedPayloadBytes <= 0 || block.AllocatedPayloadBytes > block.SourcePartitionLengthBytes)
        {
            throw CreateInvalid("blockImage.allocatedPayloadBytes must be in (0, sourcePartitionLengthBytes].");
        }

        if (block.ZeroedExcludeBytes < 0 || block.ZeroedExcludeBytes > block.SourcePartitionLengthBytes)
        {
            throw CreateInvalid("blockImage.zeroedExcludeBytes is out of range.");
        }

        if (block.ChunkSizeBytes < 64 * 1024 ||
            block.ChunkSizeBytes > 64 * 1024 * 1024 ||
            block.ChunkSizeBytes % block.BytesPerCluster != 0)
        {
            throw CreateInvalid("blockImage.chunkSizeBytes must be a multiple of bytesPerCluster within [64 KiB, 64 MiB].");
        }

        if (block.ChunkCount <= 0)
        {
            throw CreateInvalid("blockImage.chunkCount must be > 0.");
        }
    }

    public static bool IsValidSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static void VerifyStrictJsonTokens(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = MaxJsonNestingDepth,
        });

        var containerStack = new Stack<HashSet<string>?>();
        var countStack = new Stack<int>();
        bool sawRoot = false;

        try
        {
            while (reader.Read())
            {
                if (sawRoot && containerStack.Count == 0)
                {
                    throw CreateInvalid("Manifest JSON contains trailing tokens after root value.");
                }

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        if (!sawRoot && containerStack.Count == 0)
                        {
                            sawRoot = true;
                        }
                        else if (countStack.Count > 0 && containerStack.Peek() is null)
                        {
                            IncrementArrayCount(countStack);
                        }

                        containerStack.Push(new HashSet<string>(StringComparer.Ordinal));
                        countStack.Push(0);
                        break;

                    case JsonTokenType.EndObject:
                        containerStack.Pop();
                        countStack.Pop();
                        break;

                    case JsonTokenType.StartArray:
                        if (!sawRoot && containerStack.Count == 0)
                        {
                            throw CreateInvalid("Manifest root must be a JSON object.");
                        }

                        if (countStack.Count > 0 && containerStack.Peek() is null)
                        {
                            IncrementArrayCount(countStack);
                        }

                        containerStack.Push(null);
                        countStack.Push(0);
                        break;

                    case JsonTokenType.EndArray:
                        containerStack.Pop();
                        countStack.Pop();
                        break;

                    case JsonTokenType.PropertyName:
                        string propName = reader.GetString() ?? throw CreateInvalid("Null property name.");
                        if (propName.Length is 0 or > 64)
                        {
                            throw CreateInvalid("Invalid JSON property name length.");
                        }

                        HashSet<string> objectProps = containerStack.Peek()
                            ?? throw CreateInvalid("Unexpected property name outside object.");
                        if (!objectProps.Add(propName))
                        {
                            throw CreateInvalid($"Duplicate JSON key '{propName}'.");
                        }

                        if (objectProps.Count > MaxArrayLength)
                        {
                            throw CreateInvalid("Too many properties in JSON object.");
                        }

                        break;

                    case JsonTokenType.String:
                        if (countStack.Count > 0 && containerStack.Peek() is null)
                        {
                            IncrementArrayCount(countStack);
                        }

                        string? strVal = reader.GetString();
                        if (strVal is not null && strVal.Length > MaxTokenStringLength)
                        {
                            throw CreateInvalid($"String token exceeds maximum length of {MaxTokenStringLength}.");
                        }

                        break;

                    case JsonTokenType.Number:
                    case JsonTokenType.True:
                    case JsonTokenType.False:
                    case JsonTokenType.Null:
                        if (!sawRoot && containerStack.Count == 0)
                        {
                            throw CreateInvalid("Manifest root must be a JSON object.");
                        }

                        if (countStack.Count > 0 && containerStack.Peek() is null)
                        {
                            IncrementArrayCount(countStack);
                        }

                        break;
                }
            }
        }
        catch (JsonException ex)
        {
            throw CreateInvalid($"Invalid JSON syntax or excessive nesting depth: {ex.Message}", ex);
        }

        if (!sawRoot)
        {
            throw CreateInvalid("Manifest JSON contains no root object.");
        }
    }

    private static void IncrementArrayCount(Stack<int> countStack)
    {
        int next = countStack.Pop() + 1;
        if (next > MaxArrayLength)
        {
            throw CreateInvalid($"JSON array exceeds maximum allowed length ({MaxArrayLength}).");
        }

        countStack.Push(next);
    }

    private static JsonDocument ParseDocument(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            return JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaxJsonNestingDepth,
            });
        }
        catch (JsonException ex)
        {
            throw CreateInvalid($"Malformed manifest JSON: {ex.Message}", ex);
        }
    }

    private static BackupSource ParseSource(JsonElement obj)
    {
        EnsureAllowedProperties(obj, AllowedSourceProperties, "source");

        JsonElement partitionsArr = ReadRequiredArray(obj, "partitions", MaxPartitionsCount);
        var partitions = new List<SourcePartition>(partitionsArr.GetArrayLength());
        foreach (JsonElement item in partitionsArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalid("source.partitions[] elements must be objects.");
            }

            EnsureAllowedProperties(item, AllowedPartitionProperties, "source.partitions[]");
            partitions.Add(new SourcePartition
            {
                TypeGuid = ReadRequiredGuid(item, "typeGuid"),
                UniqueGuid = ReadRequiredGuid(item, "uniqueGuid"),
                OffsetBytes = ReadRequiredInt64(item, "offsetBytes"),
                LengthBytes = ReadRequiredInt64(item, "lengthBytes"),
                Role = ParsePartitionRole(ReadRequiredString(item, "role", maxLength: 32)),
            });
        }

        return new BackupSource
        {
            WindowsVersion = ReadRequiredString(obj, "windowsVersion", maxLength: 128),
            WindowsBuild = ReadRequiredString(obj, "windowsBuild", maxLength: 64),
            Architecture = ReadRequiredString(obj, "architecture", maxLength: 16),
            Edition = ReadRequiredString(obj, "edition", maxLength: 128),
            FirmwareMode = ParseFirmwareMode(ReadRequiredString(obj, "firmwareMode", maxLength: 16)),
            SourceDiskSizeBytes = ReadRequiredInt64(obj, "sourceDiskSizeBytes"),
            LogicalSectorSize = ReadRequiredInt32(obj, "logicalSectorSize"),
            PhysicalSectorSize = ReadRequiredInt32(obj, "physicalSectorSize"),
            Partitions = partitions,
            WindowsDriveLetter = ReadRequiredString(obj, "windowsDriveLetter", maxLength: 4),
            DeviceDisplayName = ReadOptionalNullableString(obj, "deviceDisplayName", maxLength: 256),
        };
    }

    private static BackupCapture ParseCapture(JsonElement obj)
    {
        EnsureAllowedProperties(obj, AllowedCaptureProperties, "capture");

        CaptureMethod method = ParseCaptureMethod(ReadRequiredString(obj, "method", maxLength: 16));
        IReadOnlyList<VssWriterStatus>? writers = null;
        if (obj.TryGetProperty("vssWriters", out JsonElement writersElem) && writersElem.ValueKind != JsonValueKind.Null)
        {
            if (writersElem.ValueKind != JsonValueKind.Array || writersElem.GetArrayLength() > MaxArrayLength)
            {
                throw CreateInvalid("capture.vssWriters must be an array or null.");
            }

            var list = new List<VssWriterStatus>(writersElem.GetArrayLength());
            foreach (JsonElement w in writersElem.EnumerateArray())
            {
                if (w.ValueKind != JsonValueKind.Object)
                {
                    throw CreateInvalid("capture.vssWriters[] elements must be objects.");
                }

                EnsureAllowedProperties(w, AllowedWriterProperties, "capture.vssWriters[]");
                list.Add(new VssWriterStatus
                {
                    WriterName = ReadRequiredString(w, "writerName", maxLength: 128),
                    State = ReadRequiredString(w, "state", maxLength: 64),
                });
            }

            writers = list;
        }

        JsonElement sourcesArr = ReadRequiredArray(obj, "imageSources", maxItems: 3);
        var sources = new List<ImageCaptureSource>(sourcesArr.GetArrayLength());
        foreach (JsonElement s in sourcesArr.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalid("capture.imageSources[] elements must be objects.");
            }

            EnsureAllowedProperties(s, AllowedImageSourceProperties, "capture.imageSources[]");
            sources.Add(new ImageCaptureSource
            {
                Index = ReadRequiredInt32(s, "index"),
                Source = ReadRequiredString(s, "source", maxLength: 256),
                CapturedUtc = ReadRequiredUtcTimestamp(s, "capturedUtc"),
            });
        }

        return new BackupCapture
        {
            Method = method,
            CapturedUtc = ReadRequiredUtcTimestamp(obj, "capturedUtc"),
            VssWriters = writers,
            ExclusionPolicyVersion = ReadRequiredInt32(obj, "exclusionPolicyVersion"),
            ImageSources = sources,
            SourceEncryption = ParseSourceEncryption(ReadRequiredString(obj, "sourceEncryption", maxLength: 32)),
        };
    }

    private static IReadOnlyList<ManifestImage> ParseImages(JsonElement arr)
    {
        var images = new List<ManifestImage>(arr.GetArrayLength());
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalid("images[] elements must be objects.");
            }

            EnsureAllowedProperties(item, AllowedImageProperties, "images[]");
            images.Add(new ManifestImage
            {
                Index = ReadRequiredInt32(item, "index"),
                Role = ParseImageRole(ReadRequiredString(item, "role", maxLength: 16)),
                FileCount = ReadRequiredInt32(item, "fileCount"),
                ExpandedSizeUpperBoundBytes = ReadRequiredInt64(item, "expandedSizeUpperBoundBytes"),
                SourceUsedBytes = ReadRequiredInt64(item, "sourceUsedBytes"),
                SourcePartitionGuid = ReadRequiredGuid(item, "sourcePartitionGuid"),
            });
        }

        return images;
    }

    private static WinReManifest ParseWinRe(JsonElement obj)
    {
        EnsureAllowedProperties(obj, AllowedWinReProperties, "winre");
        return new WinReManifest
        {
            Kind = ParseWinReKind(ReadRequiredString(obj, "kind", maxLength: 32)),
            ImageIndex = ReadOptionalNullableInt32(obj, "imageIndex"),
            ArchivePath = ReadOptionalNullableString(obj, "archivePath", maxLength: 512),
            WimSizeBytes = ReadOptionalNullableInt64(obj, "wimSizeBytes"),
        };
    }

    private static WimManifest ParseWim(JsonElement obj)
    {
        EnsureAllowedProperties(obj, AllowedWimProperties, "wim");
        return new WimManifest
        {
            FileSizeBytes = ReadRequiredInt64(obj, "fileSizeBytes"),
            Compression = ParseWimCompression(ReadRequiredString(obj, "compression", maxLength: 16)),
            Sha256 = ReadRequiredString(obj, "sha256", maxLength: 64),
        };
    }

    private static BlockImageManifest ParseBlockImage(JsonElement obj)
    {
        EnsureAllowedProperties(obj, AllowedBlockImageProperties, "blockImage");
        return new BlockImageManifest
        {
            FileSizeBytes = ReadRequiredInt64(obj, "fileSizeBytes"),
            Compression = ParseBlockCompression(ReadRequiredString(obj, "compression", maxLength: 16)),
            Sha256 = ReadRequiredString(obj, "sha256", maxLength: 64),
            SourcePartitionLengthBytes = ReadRequiredInt64(obj, "sourcePartitionLengthBytes"),
            LogicalSectorSize = ReadRequiredInt32(obj, "logicalSectorSize"),
            BytesPerCluster = ReadRequiredInt32(obj, "bytesPerCluster"),
            AllocatedPayloadBytes = ReadRequiredInt64(obj, "allocatedPayloadBytes"),
            ZeroedExcludeBytes = ReadRequiredInt64(obj, "zeroedExcludeBytes"),
            ChunkSizeBytes = ReadRequiredInt32(obj, "chunkSizeBytes"),
            ChunkCount = ReadRequiredInt32(obj, "chunkCount"),
        };
    }

    private static void WriteManifest(Utf8JsonWriter writer, BackupManifest manifest)
    {
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", manifest.SchemaVersion);
        writer.WriteNumber("minReaderVersion", manifest.MinReaderVersion);
        writer.WriteString("backupId", manifest.BackupId.ToString("D"));
        writer.WriteString("createdUtc", FormatUtc(manifest.CreatedUtc));
        writer.WriteString("producerVersion", manifest.ProducerVersion);
        if (manifest.Engine != BackupEngineKind.Wim)
        {
            writer.WriteString("engine", FormatEngineKind(manifest.Engine));
        }

        writer.WritePropertyName("source");
        writer.WriteStartObject();
        writer.WriteString("windowsVersion", manifest.Source.WindowsVersion);
        writer.WriteString("windowsBuild", manifest.Source.WindowsBuild);
        writer.WriteString("architecture", manifest.Source.Architecture);
        writer.WriteString("edition", manifest.Source.Edition);
        writer.WriteString("firmwareMode", FormatFirmwareMode(manifest.Source.FirmwareMode));
        writer.WriteNumber("sourceDiskSizeBytes", manifest.Source.SourceDiskSizeBytes);
        writer.WriteNumber("logicalSectorSize", manifest.Source.LogicalSectorSize);
        writer.WriteNumber("physicalSectorSize", manifest.Source.PhysicalSectorSize);

        writer.WritePropertyName("partitions");
        writer.WriteStartArray();
        foreach (SourcePartition p in manifest.Source.Partitions)
        {
            writer.WriteStartObject();
            writer.WriteString("typeGuid", p.TypeGuid.ToString("D"));
            writer.WriteString("uniqueGuid", p.UniqueGuid.ToString("D"));
            writer.WriteNumber("offsetBytes", p.OffsetBytes);
            writer.WriteNumber("lengthBytes", p.LengthBytes);
            writer.WriteString("role", FormatPartitionRole(p.Role));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteString("windowsDriveLetter", manifest.Source.WindowsDriveLetter);
        if (manifest.Source.DeviceDisplayName is not null)
        {
            writer.WriteString("deviceDisplayName", manifest.Source.DeviceDisplayName);
        }

        writer.WriteEndObject();

        writer.WritePropertyName("capture");
        writer.WriteStartObject();
        writer.WriteString("method", FormatCaptureMethod(manifest.Capture.Method));
        writer.WriteString("capturedUtc", FormatUtc(manifest.Capture.CapturedUtc));
        if (manifest.Capture.VssWriters is null)
        {
            writer.WriteNull("vssWriters");
        }
        else
        {
            writer.WritePropertyName("vssWriters");
            writer.WriteStartArray();
            foreach (VssWriterStatus w in manifest.Capture.VssWriters)
            {
                writer.WriteStartObject();
                writer.WriteString("writerName", w.WriterName);
                writer.WriteString("state", w.State);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteNumber("exclusionPolicyVersion", manifest.Capture.ExclusionPolicyVersion);
        writer.WritePropertyName("imageSources");
        writer.WriteStartArray();
        foreach (ImageCaptureSource s in manifest.Capture.ImageSources)
        {
            writer.WriteStartObject();
            writer.WriteNumber("index", s.Index);
            writer.WriteString("source", s.Source);
            writer.WriteString("capturedUtc", FormatUtc(s.CapturedUtc));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteString("sourceEncryption", FormatSourceEncryption(manifest.Capture.SourceEncryption));
        writer.WriteEndObject();

        writer.WritePropertyName("images");
        writer.WriteStartArray();
        foreach (ManifestImage img in manifest.Images)
        {
            writer.WriteStartObject();
            writer.WriteNumber("index", img.Index);
            writer.WriteString("role", FormatImageRole(img.Role));
            writer.WriteNumber("fileCount", img.FileCount);
            writer.WriteNumber("expandedSizeUpperBoundBytes", img.ExpandedSizeUpperBoundBytes);
            writer.WriteNumber("sourceUsedBytes", img.SourceUsedBytes);
            writer.WriteString("sourcePartitionGuid", img.SourcePartitionGuid.ToString("D"));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WritePropertyName("winre");
        writer.WriteStartObject();
        writer.WriteString("kind", FormatWinReKind(manifest.WinRe.Kind));
        if (manifest.WinRe.ImageIndex is int idx)
        {
            writer.WriteNumber("imageIndex", idx);
        }
        else
        {
            writer.WriteNull("imageIndex");
        }

        if (manifest.WinRe.ArchivePath is string archivePath)
        {
            writer.WriteString("archivePath", archivePath);
        }
        else
        {
            writer.WriteNull("archivePath");
        }

        if (manifest.WinRe.WimSizeBytes is long wimSize)
        {
            writer.WriteNumber("wimSizeBytes", wimSize);
        }
        else
        {
            writer.WriteNull("wimSizeBytes");
        }

        writer.WriteEndObject();

        if (manifest.Engine == BackupEngineKind.Wim && manifest.Wim is not null)
        {
            writer.WritePropertyName("wim");
            writer.WriteStartObject();
            writer.WriteNumber("fileSizeBytes", manifest.Wim.FileSizeBytes);
            writer.WriteString("compression", FormatWimCompression(manifest.Wim.Compression));
            writer.WriteString("sha256", manifest.Wim.Sha256.ToLowerInvariant());
            writer.WriteEndObject();
        }
        else if (manifest.Engine == BackupEngineKind.Block && manifest.BlockImage is not null)
        {
            writer.WritePropertyName("blockImage");
            writer.WriteStartObject();
            writer.WriteNumber("fileSizeBytes", manifest.BlockImage.FileSizeBytes);
            writer.WriteString("compression", FormatBlockCompression(manifest.BlockImage.Compression));
            writer.WriteString("sha256", manifest.BlockImage.Sha256.ToLowerInvariant());
            writer.WriteNumber("sourcePartitionLengthBytes", manifest.BlockImage.SourcePartitionLengthBytes);
            writer.WriteNumber("logicalSectorSize", manifest.BlockImage.LogicalSectorSize);
            writer.WriteNumber("bytesPerCluster", manifest.BlockImage.BytesPerCluster);
            writer.WriteNumber("allocatedPayloadBytes", manifest.BlockImage.AllocatedPayloadBytes);
            writer.WriteNumber("zeroedExcludeBytes", manifest.BlockImage.ZeroedExcludeBytes);
            writer.WriteNumber("chunkSizeBytes", manifest.BlockImage.ChunkSizeBytes);
            writer.WriteNumber("chunkCount", manifest.BlockImage.ChunkCount);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static void EnsureAllowedProperties(JsonElement obj, HashSet<string> allowed, string context)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (!allowed.Contains(prop.Name))
            {
                throw CreateInvalid($"Unexpected property '{prop.Name}' in {context}.");
            }
        }
    }

    private static JsonElement ReadRequiredObject(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalid($"Required object property '{name}' is missing or invalid.");
        }

        return prop;
    }

    private static JsonElement ReadRequiredArray(JsonElement parent, string name, int maxItems)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
        {
            throw CreateInvalid($"Required array property '{name}' is missing or invalid.");
        }

        int len = prop.GetArrayLength();
        if (len == 0 || len > maxItems)
        {
            throw CreateInvalid($"Array property '{name}' length {len} is outside [1, {maxItems}].");
        }

        return prop;
    }

    private static int ReadRequiredInt32(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            throw CreateInvalid($"Required integer property '{name}' is missing or not a JSON number.");
        }

        if (!prop.TryGetInt32(out int value))
        {
            throw CreateInvalid($"Integer property '{name}' overflows Int32 or is not an exact integer.");
        }

        return value;
    }

    private static int? ReadOptionalNullableInt32(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int value))
        {
            throw CreateInvalid($"Property '{name}' must be a valid Int32 or null.");
        }

        return value;
    }

    private static long ReadRequiredInt64(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
        {
            throw CreateInvalid($"Required integer property '{name}' is missing or not a JSON number.");
        }

        if (!prop.TryGetInt64(out long value))
        {
            throw CreateInvalid($"Integer property '{name}' overflows Int64 or is not an exact integer.");
        }

        return value;
    }

    private static long? ReadOptionalNullableInt64(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long value))
        {
            throw CreateInvalid($"Property '{name}' must be a valid Int64 or null.");
        }

        return value;
    }

    private static string ReadRequiredString(JsonElement parent, string name, int maxLength)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalid($"Required string property '{name}' is missing or not a JSON string.");
        }

        string value = prop.GetString() ?? throw CreateInvalid($"Property '{name}' cannot be null.");
        ValidateNonEmptySafeString(value, name, maxLength);
        return value;
    }

    private static string? ReadOptionalNullableString(JsonElement parent, string name, int maxLength)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalid($"Property '{name}' must be a JSON string or null.");
        }

        string value = prop.GetString() ?? throw CreateInvalid($"Property '{name}' cannot be null.");
        ValidateNonEmptySafeString(value, name, maxLength);
        return value;
    }

    private static Guid ReadRequiredGuid(JsonElement parent, string name)
    {
        string raw = ReadRequiredString(parent, name, maxLength: 36);
        if (!Guid.TryParseExact(raw, "D", out Guid guid) || guid == Guid.Empty)
        {
            throw CreateInvalid($"Property '{name}' must be a non-empty canonical UUID (8-4-4-4-12).");
        }

        return guid;
    }

    private static DateTimeOffset ReadRequiredUtcTimestamp(JsonElement parent, string name)
    {
        string raw = ReadRequiredString(parent, name, maxLength: 40);
        bool endsWithUtc = raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
            || raw.EndsWith("+00:00", StringComparison.Ordinal)
            || raw.EndsWith("-00:00", StringComparison.Ordinal);

        if (!endsWithUtc
            || !raw.Contains('T', StringComparison.OrdinalIgnoreCase)
            || !DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed)
            || parsed.Offset != TimeSpan.Zero)
        {
            throw CreateInvalid($"Property '{name}' must be a valid UTC RFC 3339 timestamp.");
        }

        return parsed;
    }

    private static void EnsureUtcOffset(DateTimeOffset timestamp, string fieldName)
    {
        if (timestamp.Offset != TimeSpan.Zero)
        {
            throw CreateInvalid($"Field '{fieldName}' must have UTC offset (00:00).");
        }
    }

    private static void ValidateNonEmptySafeString(string? value, string fieldName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw CreateInvalid($"Field '{fieldName}' cannot be empty or whitespace.");
        }

        if (value.Length > maxLength)
        {
            throw CreateInvalid($"Field '{fieldName}' exceeds maximum length {maxLength}.");
        }

        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                throw CreateInvalid($"Field '{fieldName}' contains disallowed control characters.");
            }
        }
    }

    private static void ValidateSafeArchiveRelativePath(string? path, string fieldName)
    {
        ValidateNonEmptySafeString(path, fieldName, maxLength: 512);
        string p = path!;

        if (p.StartsWith('\\') || p.StartsWith('/') || p.Contains(':'))
        {
            throw CreateInvalid($"Field '{fieldName}' must be a relative archive path without drive root.");
        }

        string[] segments = p.Split(['\\', '/']);
        if (segments.Any(seg => seg.Length == 0 || seg is "." or ".."))
        {
            throw CreateInvalid($"Field '{fieldName}' contains invalid or traversal path segments.");
        }
    }

    private static string FormatUtc(DateTimeOffset utc)
    {
        DateTime utcDateTime = utc.UtcDateTime;
        return utcDateTime.Ticks % TimeSpan.TicksPerSecond == 0
            ? utcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : utcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }

    internal static ImageRole ParseImageRole(string raw) => raw switch
    {
        "windows" => ImageRole.Windows,
        "esp" => ImageRole.Esp,
        "winre" => ImageRole.WinRe,
        _ => throw CreateInvalid($"Unknown image role '{raw}'."),
    };

    internal static string FormatImageRole(ImageRole role) => role switch
    {
        ImageRole.Windows => "windows",
        ImageRole.Esp => "esp",
        ImageRole.WinRe => "winre",
        _ => throw CreateInvalid($"Unknown image role '{role}'."),
    };

    private static FirmwareMode ParseFirmwareMode(string raw) => raw switch
    {
        "uefi" => FirmwareMode.Uefi,
        _ => throw CreateVersionUnsupported($"Unsupported firmwareMode '{raw}'."),
    };

    private static string FormatFirmwareMode(FirmwareMode mode) => mode switch
    {
        FirmwareMode.Uefi => "uefi",
        _ => throw CreateVersionUnsupported($"Unsupported firmwareMode '{mode}'."),
    };

    private static SourcePartitionRole ParsePartitionRole(string raw) => raw switch
    {
        "windows" => SourcePartitionRole.Windows,
        "esp" => SourcePartitionRole.Esp,
        "winre" => SourcePartitionRole.WinRe,
        "recovery" => SourcePartitionRole.Recovery,
        "msr" => SourcePartitionRole.Msr,
        "data" => SourcePartitionRole.Data,
        "other" => SourcePartitionRole.Other,
        _ => throw CreateInvalid($"Unknown source partition role '{raw}'."),
    };

    private static string FormatPartitionRole(SourcePartitionRole role) => role switch
    {
        SourcePartitionRole.Windows => "windows",
        SourcePartitionRole.Esp => "esp",
        SourcePartitionRole.WinRe => "winre",
        SourcePartitionRole.Recovery => "recovery",
        SourcePartitionRole.Msr => "msr",
        SourcePartitionRole.Data => "data",
        SourcePartitionRole.Other => "other",
        _ => throw CreateInvalid($"Unknown source partition role '{role}'."),
    };

    private static CaptureMethod ParseCaptureMethod(string raw) => raw switch
    {
        "vss" => CaptureMethod.Vss,
        "offline" => CaptureMethod.Offline,
        _ => throw CreateInvalid($"Unknown capture method '{raw}'."),
    };

    private static string FormatCaptureMethod(CaptureMethod method) => method switch
    {
        CaptureMethod.Vss => "vss",
        CaptureMethod.Offline => "offline",
        _ => throw CreateInvalid($"Unknown capture method '{method}'."),
    };

    private static SourceEncryptionState ParseSourceEncryption(string raw) => raw switch
    {
        "not-encrypted" => SourceEncryptionState.NotEncrypted,
        "unlocked-captured" => SourceEncryptionState.UnlockedCaptured,
        _ => throw CreateInvalid($"Unknown sourceEncryption '{raw}'."),
    };

    private static string FormatSourceEncryption(SourceEncryptionState state) => state switch
    {
        SourceEncryptionState.NotEncrypted => "not-encrypted",
        SourceEncryptionState.UnlockedCaptured => "unlocked-captured",
        _ => throw CreateInvalid($"Unknown sourceEncryption '{state}'."),
    };

    private static WinReKind ParseWinReKind(string raw) => raw switch
    {
        "separateImage" => WinReKind.SeparateImage,
        "windowsImage" => WinReKind.WindowsImage,
        "absent" => WinReKind.Absent,
        _ => throw CreateInvalid($"Unknown winre.kind '{raw}'."),
    };

    private static string FormatWinReKind(WinReKind kind) => kind switch
    {
        WinReKind.SeparateImage => "separateImage",
        WinReKind.WindowsImage => "windowsImage",
        WinReKind.Absent => "absent",
        _ => throw CreateInvalid($"Unknown winre.kind '{kind}'."),
    };

    private static WimCompression ParseWimCompression(string raw) => raw switch
    {
        "lzx" => WimCompression.Lzx,
        "xpress" => WimCompression.Xpress,
        _ => throw CreateInvalid($"Unsupported WIM compression '{raw}'."),
    };

    private static string FormatWimCompression(WimCompression compression) => compression switch
    {
        WimCompression.Lzx => "lzx",
        WimCompression.Xpress => "xpress",
        _ => throw CreateInvalid($"Unsupported WIM compression '{compression}'."),
    };

    private static BackupEngineKind ParseEngineKind(string raw) => raw switch
    {
        "wim" => BackupEngineKind.Wim,
        "block" => BackupEngineKind.Block,
        _ => throw CreateInvalid($"Unsupported backup engine '{raw}'."),
    };

    private static string FormatEngineKind(BackupEngineKind engine) => engine switch
    {
        BackupEngineKind.Wim => "wim",
        BackupEngineKind.Block => "block",
        _ => throw CreateInvalid($"Unsupported backup engine '{engine}'."),
    };

    private static BlockCompressionKind ParseBlockCompression(string raw) => raw switch
    {
        "zstd" => BlockCompressionKind.Zstd,
        "none" => BlockCompressionKind.None,
        _ => throw CreateInvalid($"Unsupported block compression '{raw}'."),
    };

    private static string FormatBlockCompression(BlockCompressionKind compression) => compression switch
    {
        BlockCompressionKind.Zstd => "zstd",
        BlockCompressionKind.None => "none",
        _ => throw CreateInvalid($"Unsupported block compression '{compression}'."),
    };

    internal static SysBackException CreateInvalid(string detail, Exception? inner = null) =>
        new(
            new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = detail,
            },
            inner);

    private static SysBackException CreateVersionUnsupported(string detail) =>
        new(
            new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.Verified,
                Detail = detail,
            });
}
