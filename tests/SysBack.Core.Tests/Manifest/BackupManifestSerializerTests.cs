using System.Text;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using Xunit;

namespace SysBack.Core.Tests.Manifest;

public sealed class BackupManifestSerializerTests
{
    private const string ValidSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly Guid SampleBackupId = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid EspPartitionGuid = Guid.Parse("aaaaaaaa-0001-4000-8000-000000000001");
    private static readonly Guid MsrPartitionGuid = Guid.Parse("aaaaaaaa-0002-4000-8000-000000000002");
    private static readonly Guid WindowsPartitionGuid = Guid.Parse("aaaaaaaa-0003-4000-8000-000000000003");
    private static readonly Guid WinRePartitionGuid = Guid.Parse("aaaaaaaa-0004-4000-8000-000000000004");

    private static readonly Guid EspTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid MsrTypeGuid = Guid.Parse("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    private static readonly Guid BasicDataTypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    private static readonly Guid WinReTypeGuid = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    public static BackupManifest CreateValidOnlineManifest() => new()
    {
        SchemaVersion = 1,
        MinReaderVersion = 1,
        BackupId = SampleBackupId,
        CreatedUtc = new DateTimeOffset(2026, 12, 29, 8, 30, 0, TimeSpan.Zero),
        ProducerVersion = "0.1.0",
        Source = new BackupSource
        {
            WindowsVersion = "Windows 11 24H2",
            WindowsBuild = "26100.2605",
            Architecture = "x64",
            Edition = "Professional",
            FirmwareMode = FirmwareMode.Uefi,
            SourceDiskSizeBytes = 137_438_953_472L,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            WindowsDriveLetter = "C:",
            DeviceDisplayName = "Synthetic System Disk",
            Partitions =
            [
                new SourcePartition
                {
                    TypeGuid = EspTypeGuid,
                    UniqueGuid = EspPartitionGuid,
                    OffsetBytes = 1_048_576L,
                    LengthBytes = 209_715_200L,
                    Role = SourcePartitionRole.Esp,
                },
                new SourcePartition
                {
                    TypeGuid = MsrTypeGuid,
                    UniqueGuid = MsrPartitionGuid,
                    OffsetBytes = 210_763_776L,
                    LengthBytes = 16_777_216L,
                    Role = SourcePartitionRole.Msr,
                },
                new SourcePartition
                {
                    TypeGuid = BasicDataTypeGuid,
                    UniqueGuid = WindowsPartitionGuid,
                    OffsetBytes = 227_540_992L,
                    LengthBytes = 107_374_182_400L,
                    Role = SourcePartitionRole.Windows,
                },
                new SourcePartition
                {
                    TypeGuid = WinReTypeGuid,
                    UniqueGuid = WinRePartitionGuid,
                    OffsetBytes = 107_601_723_392L,
                    LengthBytes = 1_073_741_824L,
                    Role = SourcePartitionRole.WinRe,
                },
            ],
        },
        Capture = new BackupCapture
        {
            Method = CaptureMethod.Vss,
            CapturedUtc = new DateTimeOffset(2026, 12, 29, 8, 15, 0, TimeSpan.Zero),
            VssWriters =
            [
                new VssWriterStatus
                {
                    WriterName = "System Writer",
                    State = "Stable",
                },
            ],
            ExclusionPolicyVersion = 1,
            ImageSources =
            [
                new ImageCaptureSource
                {
                    Index = 1,
                    Source = "vss-snapshot",
                    CapturedUtc = new DateTimeOffset(2026, 12, 29, 8, 15, 0, TimeSpan.Zero),
                },
                new ImageCaptureSource
                {
                    Index = 2,
                    Source = "live-esp-volume",
                    CapturedUtc = new DateTimeOffset(2026, 12, 29, 8, 25, 0, TimeSpan.Zero),
                },
                new ImageCaptureSource
                {
                    Index = 3,
                    Source = "live-winre-volume",
                    CapturedUtc = new DateTimeOffset(2026, 12, 29, 8, 26, 0, TimeSpan.Zero),
                },
            ],
            SourceEncryption = SourceEncryptionState.UnlockedCaptured,
        },
        Images =
        [
            new ManifestImage
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = 142_500,
                ExpandedSizeUpperBoundBytes = 34_359_738_368L,
                SourceUsedBytes = 32_212_254_720L,
                SourcePartitionGuid = WindowsPartitionGuid,
            },
            new ManifestImage
            {
                Index = 2,
                Role = ImageRole.Esp,
                FileCount = 95,
                ExpandedSizeUpperBoundBytes = 41_943_040L,
                SourceUsedBytes = 38_797_312L,
                SourcePartitionGuid = EspPartitionGuid,
            },
            new ManifestImage
            {
                Index = 3,
                Role = ImageRole.WinRe,
                FileCount = 12,
                ExpandedSizeUpperBoundBytes = 629_145_600L,
                SourceUsedBytes = 618_659_840L,
                SourcePartitionGuid = WinRePartitionGuid,
            },
        ],
        WinRe = new WinReManifest
        {
            Kind = WinReKind.SeparateImage,
            ImageIndex = 3,
            ArchivePath = @"Recovery\WindowsRE\winre.wim",
            WimSizeBytes = 587_202_560L,
        },
        Wim = new WimManifest
        {
            FileSizeBytes = 15_032_385_536L,
            Compression = WimCompression.Lzx,
            Sha256 = ValidSha256,
        },
    };

    [Fact]
    public void RoundTrip_ValidOnlineManifest_PreservesAllFields()
    {
        var original = CreateValidOnlineManifest();

        string json = BackupManifestSerializer.Serialize(original);
        BackupManifest parsed = BackupManifestSerializer.Deserialize(json);

        Assert.Equal(original.SchemaVersion, parsed.SchemaVersion);
        Assert.Equal(original.MinReaderVersion, parsed.MinReaderVersion);
        Assert.Equal(original.BackupId, parsed.BackupId);
        Assert.Equal(original.CreatedUtc, parsed.CreatedUtc);
        Assert.Equal(original.ProducerVersion, parsed.ProducerVersion);
        Assert.Equal(original.Source.WindowsVersion, parsed.Source.WindowsVersion);
        Assert.Equal(original.Source.WindowsBuild, parsed.Source.WindowsBuild);
        Assert.Equal(original.Source.Architecture, parsed.Source.Architecture);
        Assert.Equal(original.Source.Edition, parsed.Source.Edition);
        Assert.Equal(original.Source.FirmwareMode, parsed.Source.FirmwareMode);
        Assert.Equal(original.Source.SourceDiskSizeBytes, parsed.Source.SourceDiskSizeBytes);
        Assert.Equal(original.Source.LogicalSectorSize, parsed.Source.LogicalSectorSize);
        Assert.Equal(original.Source.PhysicalSectorSize, parsed.Source.PhysicalSectorSize);
        Assert.Equal(original.Source.WindowsDriveLetter, parsed.Source.WindowsDriveLetter);
        Assert.Equal(original.Source.DeviceDisplayName, parsed.Source.DeviceDisplayName);
        Assert.Equal(original.Source.Partitions.Count, parsed.Source.Partitions.Count);
        Assert.Equal(original.Capture.Method, parsed.Capture.Method);
        Assert.Equal(original.Capture.SourceEncryption, parsed.Capture.SourceEncryption);
        Assert.NotNull(parsed.Capture.VssWriters);
        Assert.Single(parsed.Capture.VssWriters!);
        Assert.Equal(3, parsed.Images.Count);
        Assert.Equal(original.WinRe, parsed.WinRe);
        Assert.Equal(original.Wim, parsed.Wim);
        Assert.Contains("\"unlocked-captured\"", json, StringComparison.Ordinal);
        Assert.Contains("\"separateImage\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RoundTrip_ValidOfflineManifestWithoutEsp_RecordsWinReAsImage2()
    {
        var manifest = CreateValidOnlineManifest() with
        {
            Capture = new BackupCapture
            {
                Method = CaptureMethod.Offline,
                CapturedUtc = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero),
                VssWriters = null,
                ExclusionPolicyVersion = 1,
                ImageSources =
                [
                    new ImageCaptureSource
                    {
                        Index = 1,
                        Source = "offline-windows-volume",
                        CapturedUtc = new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero),
                    },
                    new ImageCaptureSource
                    {
                        Index = 2,
                        Source = "offline-winre-volume",
                        CapturedUtc = new DateTimeOffset(2026, 12, 29, 9, 5, 0, TimeSpan.Zero),
                    },
                ],
                SourceEncryption = SourceEncryptionState.NotEncrypted,
            },
            Images =
            [
                new ManifestImage
                {
                    Index = 1,
                    Role = ImageRole.Windows,
                    FileCount = 120_000,
                    ExpandedSizeUpperBoundBytes = 30_000_000_000L,
                    SourceUsedBytes = 28_000_000_000L,
                    SourcePartitionGuid = WindowsPartitionGuid,
                },
                new ManifestImage
                {
                    Index = 2,
                    Role = ImageRole.WinRe,
                    FileCount = 10,
                    ExpandedSizeUpperBoundBytes = 600_000_000L,
                    SourceUsedBytes = 580_000_000L,
                    SourcePartitionGuid = WinRePartitionGuid,
                },
            ],
            WinRe = new WinReManifest
            {
                Kind = WinReKind.SeparateImage,
                ImageIndex = 2,
                ArchivePath = @"Recovery\WindowsRE\winre.wim",
                WimSizeBytes = 560_000_000L,
            },
        };

        string json = BackupManifestSerializer.Serialize(manifest);
        BackupManifest parsed = BackupManifestSerializer.Deserialize(json);

        Assert.Equal(CaptureMethod.Offline, parsed.Capture.Method);
        Assert.Null(parsed.Capture.VssWriters);
        Assert.Equal(2, parsed.Images.Count);
        Assert.Equal(ImageRole.WinRe, parsed.Images[1].Role);
        Assert.Equal(2, parsed.WinRe.ImageIndex);
    }

    [Fact]
    public void Deserialize_DuplicateTopLevelJsonKey_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"schemaVersion\": 1,",
            "\"schemaVersion\": 1, \"schemaVersion\": 1,",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_DuplicateNestedJsonKey_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"compression\": \"lzx\",",
            "\"compression\": \"lzx\", \"compression\": \"lzx\",",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_UnknownProperty_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"schemaVersion\": 1,",
            "\"schemaVersion\": 1, \"hostName\": \"SECRET-PC\",",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_DuplicateImageRole_ThrowsBackupInvalid()
    {
        var invalid = CreateValidOnlineManifest() with
        {
            Images =
            [
                new ManifestImage
                {
                    Index = 1,
                    Role = ImageRole.Windows,
                    FileCount = 100,
                    ExpandedSizeUpperBoundBytes = 1000,
                    SourceUsedBytes = 900,
                    SourcePartitionGuid = WindowsPartitionGuid,
                },
                new ManifestImage
                {
                    Index = 2,
                    Role = ImageRole.Esp,
                    FileCount = 10,
                    ExpandedSizeUpperBoundBytes = 500,
                    SourceUsedBytes = 400,
                    SourcePartitionGuid = EspPartitionGuid,
                },
                new ManifestImage
                {
                    Index = 3,
                    Role = ImageRole.Esp,
                    FileCount = 10,
                    ExpandedSizeUpperBoundBytes = 500,
                    SourceUsedBytes = 400,
                    SourcePartitionGuid = EspPartitionGuid,
                },
            ],
            WinRe = new WinReManifest
            {
                Kind = WinReKind.Absent,
                ImageIndex = null,
                ArchivePath = null,
                WimSizeBytes = null,
            },
        };

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(invalid));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_DuplicateImageIndex_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"index\": 2,\n      \"role\": \"esp\"",
            "\"index\": 1,\n      \"role\": \"esp\"",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_Image1NotWindows_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"index\": 1,\n      \"role\": \"windows\"",
            "\"index\": 1,\n      \"role\": \"esp\"",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_NumericOverflow_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "15032385536",
            "99999999999999999999999999999999",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_OverlongField_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string huge = new('A', 2048);
        string mutated = validJson.Replace("Windows 11 24H2", huge, StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_ExcessiveNestingDepth_ThrowsBackupInvalid()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 24; i++)
        {
            sb.Append("{\"a\":");
        }

        sb.Append('1');
        for (int i = 0; i < 24; i++)
        {
            sb.Append('}');
        }

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(sb.ToString()));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_OversizedManifestPayload_ThrowsBackupInvalid()
    {
        byte[] huge = Encoding.UTF8.GetBytes("{" + new string(' ', 600 * 1024) + "}");

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(huge));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(99, 2)]
    public void Deserialize_UnknownMajorSchemaVersion_ThrowsVersionUnsupported(int schemaVersion, int minReaderVersion)
    {
        string json = $$"""
        {
          "schemaVersion": {{schemaVersion}},
          "minReaderVersion": {{minReaderVersion}},
          "futureFieldFromV2": { "enabled": true }
        }
        """;

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(json));
        Assert.Equal(SysBackErrorId.VersionUnsupported, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_MinReaderVersionTooHigh_ThrowsVersionUnsupported()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(
            "\"minReaderVersion\": 1,",
            "\"minReaderVersion\": 2,",
            StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.VersionUnsupported, ex.Error.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef00")]
    public void Deserialize_InvalidSha256Format_ThrowsBackupInvalid(string badHash)
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace(ValidSha256, badHash, StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_OfflineManifestWithFakeVssWriters_ThrowsBackupInvalid()
    {
        var invalid = CreateValidOnlineManifest() with
        {
            Capture = CreateValidOnlineManifest().Capture with
            {
                Method = CaptureMethod.Offline,
            },
        };

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(invalid));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Deserialize_NonUtcTimestamp_ThrowsBackupInvalid()
    {
        string validJson = BackupManifestSerializer.Serialize(CreateValidOnlineManifest());
        string mutated = validJson.Replace("2026-12-29T08:30:00Z", "2026-12-29T16:30:00+08:00", StringComparison.Ordinal);

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(mutated));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Validate_UnsupportedArchitecture_ThrowsVersionUnsupported()
    {
        var invalid = CreateValidOnlineManifest() with
        {
            Source = CreateValidOnlineManifest().Source with
            {
                Architecture = "x86",
            },
        };

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(invalid));
        Assert.Equal(SysBackErrorId.VersionUnsupported, ex.Error.Id);
    }

    [Theory]
    [InlineData(@"..\Windows\System32\Recovery\Winre.wim")]
    [InlineData(@"C:\Windows\System32\Recovery\Winre.wim")]
    [InlineData(@"\Recovery\WindowsRE\winre.wim")]
    public void Validate_WinReArchivePathTraversalOrRooted_ThrowsBackupInvalid(string badArchivePath)
    {
        var invalid = CreateValidOnlineManifest() with
        {
            WinRe = CreateValidOnlineManifest().WinRe with
            {
                ArchivePath = badArchivePath,
            },
        };

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(invalid));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void Validate_OverlappingSourcePartitions_ThrowsBackupInvalid()
    {
        var baseManifest = CreateValidOnlineManifest();
        var parts = baseManifest.Source.Partitions.ToList();
        parts[1] = parts[1] with { OffsetBytes = parts[0].OffsetBytes + 4096 };
        var invalid = baseManifest with
        {
            Source = baseManifest.Source with { Partitions = parts },
        };

        var ex = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(invalid));
        Assert.Equal(SysBackErrorId.BackupInvalid, ex.Error.Id);
    }

    [Fact]
    public void RoundTrip_XpressAndLzxCompression_BothSupported_AndUnknownCompressionRejected()
    {
        BackupManifest xpressManifest = CreateValidOnlineManifest() with
        {
            Wim = CreateValidOnlineManifest().Wim! with { Compression = WimCompression.Xpress }
        };

        string xpressJson = BackupManifestSerializer.Serialize(xpressManifest);
        Assert.Contains("\"compression\": \"xpress\"", xpressJson, StringComparison.Ordinal);

        BackupManifest parsedXpress = BackupManifestSerializer.Deserialize(xpressJson);
        Assert.Equal(WimCompression.Xpress, parsedXpress.Wim!.Compression);

        string unknownJson = xpressJson.Replace("\"compression\": \"xpress\"", "\"compression\": \"lzms\"", StringComparison.Ordinal);
        var badEx = Assert.Throws<SysBackException>(() => BackupManifestSerializer.Deserialize(unknownJson));
        Assert.Equal(SysBackErrorId.BackupInvalid, badEx.Error.Id);
    }

    [Fact]
    public void RoundTrip_BlockEngineManifest_SerializesAndValidates_AndOmitsEngineForLegacyWim()
    {
        BackupManifest wimManifest = CreateValidOnlineManifest();
        string wimJson = BackupManifestSerializer.Serialize(wimManifest);
        Assert.DoesNotContain("\"engine\":", wimJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"blockImage\":", wimJson, StringComparison.Ordinal);
        Assert.Equal(BackupEngineKind.Wim, BackupManifestSerializer.Deserialize(wimJson).Engine);

        SourcePartition winPart = wimManifest.Source.Partitions.Single(p => p.Role == SourcePartitionRole.Windows);
        const string sampleBlockSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        BackupManifest blockManifest = wimManifest with
        {
            Engine = BackupEngineKind.Block,
            Capture = wimManifest.Capture with { SourceEncryption = SourceEncryptionState.NotEncrypted },
            Wim = null,
            BlockImage = new BlockImageManifest
            {
                FileSizeBytes = 12_345_678_901L,
                Compression = BlockCompressionKind.Zstd,
                Sha256 = sampleBlockSha,
                SourcePartitionLengthBytes = winPart.LengthBytes,
                LogicalSectorSize = wimManifest.Source.LogicalSectorSize,
                BytesPerCluster = 4096,
                AllocatedPayloadBytes = 25_000_000_000L,
                ZeroedExcludeBytes = 17_179_869_184L,
                ChunkSizeBytes = 4 * 1024 * 1024,
                ChunkCount = 5961
            }
        };

        string blockJson = BackupManifestSerializer.Serialize(blockManifest);
        Assert.Contains("\"engine\": \"block\"", blockJson, StringComparison.Ordinal);
        Assert.Contains("\"blockImage\":", blockJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"wim\":", blockJson, StringComparison.Ordinal);

        BackupManifest parsedBlock = BackupManifestSerializer.Deserialize(blockJson);
        Assert.Equal(BackupEngineKind.Block, parsedBlock.Engine);
        Assert.Null(parsedBlock.Wim);
        Assert.NotNull(parsedBlock.BlockImage);
        Assert.Equal(12_345_678_901L, parsedBlock.PrimaryPayloadSizeBytes);
        Assert.Equal(sampleBlockSha, parsedBlock.PrimaryPayloadSha256);
        Assert.Equal(BlockCompressionKind.Zstd, parsedBlock.BlockImage!.Compression);
        Assert.Equal(17_179_869_184L, parsedBlock.BlockImage.ZeroedExcludeBytes);
    }

    [Fact]
    public void Validate_BlockEngineInvariants_RejectsBitLockerOrWimPresenceOrMismatchedGeometry()
    {
        BackupManifest wimBase = CreateValidOnlineManifest();
        SourcePartition winPart = wimBase.Source.Partitions.Single(p => p.Role == SourcePartitionRole.Windows);
        var validBlockInfo = new BlockImageManifest
        {
            FileSizeBytes = 8_000_000_000L,
            Compression = BlockCompressionKind.Zstd,
            Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            SourcePartitionLengthBytes = winPart.LengthBytes,
            LogicalSectorSize = wimBase.Source.LogicalSectorSize,
            BytesPerCluster = 4096,
            AllocatedPayloadBytes = 16_000_000_000L,
            ZeroedExcludeBytes = 8_000_000_000L,
            ChunkSizeBytes = 4 * 1024 * 1024,
            ChunkCount = 3815
        };

        BackupManifest validBlock = wimBase with
        {
            Engine = BackupEngineKind.Block,
            Capture = wimBase.Capture with { SourceEncryption = SourceEncryptionState.NotEncrypted },
            Wim = null,
            BlockImage = validBlockInfo
        };
        BackupManifestSerializer.Validate(validBlock);

        // 1. Engine = Block with non-null Wim -> BackupInvalid
        var withBoth = validBlock with { Wim = wimBase.Wim };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(withBoth)).Error.Id);

        // 2. Engine = Block with null BlockImage -> BackupInvalid
        var withoutBlock = validBlock with { BlockImage = null };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(withoutBlock)).Error.Id);

        // 3. Engine = Block with BitLocker UnlockedCaptured -> BackupInvalid
        var withBitLocker = validBlock with
        {
            Capture = validBlock.Capture with { SourceEncryption = SourceEncryptionState.UnlockedCaptured }
        };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(withBitLocker)).Error.Id);

        // 4. Engine = Block with mismatched SourcePartitionLengthBytes -> BackupInvalid
        var badPartLen = validBlock with
        {
            BlockImage = validBlockInfo with { SourcePartitionLengthBytes = winPart.LengthBytes + 4096 }
        };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(badPartLen)).Error.Id);

        // 5. Engine = Block with mismatched LogicalSectorSize or non-power-of-two BytesPerCluster -> BackupInvalid
        var badSector = validBlock with
        {
            BlockImage = validBlockInfo with { LogicalSectorSize = 4096 }
        };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(badSector)).Error.Id);

        var badCluster = validBlock with
        {
            BlockImage = validBlockInfo with { BytesPerCluster = 6144 }
        };
        Assert.Equal(SysBackErrorId.BackupInvalid, Assert.Throws<SysBackException>(() => BackupManifestSerializer.Validate(badCluster)).Error.Id);
    }

    [Fact]
    public void FormatSamples_ExistAndPassStrictDeserialization()
    {
        string repoRoot = FindRepositoryRoot();
        string schemaPath = Path.Combine(repoRoot, "docs", "format", "backup-manifest.schema.json");
        string onlineSamplePath = Path.Combine(repoRoot, "docs", "format", "samples", "valid-online-full.json");
        string offlineSamplePath = Path.Combine(repoRoot, "docs", "format", "samples", "valid-offline-no-esp.json");

        Assert.True(File.Exists(schemaPath), $"Missing JSON schema: {schemaPath}");
        Assert.True(File.Exists(onlineSamplePath), $"Missing sample: {onlineSamplePath}");
        Assert.True(File.Exists(offlineSamplePath), $"Missing sample: {offlineSamplePath}");

        BackupManifest online = BackupManifestSerializer.Deserialize(File.ReadAllBytes(onlineSamplePath));
        BackupManifest offline = BackupManifestSerializer.Deserialize(File.ReadAllBytes(offlineSamplePath));

        Assert.Equal(CaptureMethod.Vss, online.Capture.Method);
        Assert.Equal(3, online.Images.Count);
        Assert.Equal(CaptureMethod.Offline, offline.Capture.Method);
        Assert.Equal(2, offline.Images.Count);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SysBack.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("SysBack.slnx not found.");
    }
}
