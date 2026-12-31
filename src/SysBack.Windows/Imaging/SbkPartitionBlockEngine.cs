using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Diagnostics;
using SysBack.Core.Imaging;
using SysBack.Core.Manifest;
using SysBack.Windows.Backup;
using ZstdSharp;

namespace SysBack.Windows.Imaging;

/// <summary>
/// <c>.sbk</c>（<c>SYSBLK01</c>）整分区有效块并行镜像引擎。
/// <list type="bullet">
///   <item><description>全程纯前向顺序写入（128 字节固定头 → 并行 Zstd/Raw 数据块 → 可选 ESP/WinRE 辅助文件流 → 块与辅助目录索引表 → 64 字节固定尾），单遍流式计算整包 SHA-256，无需在慢速移动硬盘上回跳改写头部；</description></item>
///   <item><description>每个 4 MiB 数据块具备独立的未压缩内容 SHA-256 摘要，恢复解压时逐块校验，1 比特静默损坏即刻精确定位阻断；</description></item>
///   <item><description>还原时自动修正 NTFS VBR <c>HiddenSectors</c>、同容量写回末尾备份 VBR、大盘恢复自动解锁重挂载并调用 <c>FSCTL_EXTEND_VOLUME</c> 无损铺满新分区。</description></item>
/// </list>
/// </summary>
public sealed class SbkPartitionBlockEngine : IPartitionBlockEngine
{
    public static ReadOnlySpan<byte> HeaderMagic => "SYSBLK01"u8;
    public static ReadOnlySpan<byte> FooterMagic => "SYSBLK1E"u8;
    private static ReadOnlySpan<byte> NtfsOemSignature => "NTFS    "u8;
    private static ReadOnlySpan<byte> BitLockerFveSignature => "-FVE-FS-"u8;

    private const int FormatVersion = 1;
    private const int HeaderSizeBytes = 128;
    private const int FooterSizeBytes = 64;
    private const int StreamBufferBytes = 16 * 1024 * 1024;
    private const int DefaultZstdLevel = 1;

    private const byte EntryKindZstd = 1;
    private const byte EntryKindRaw = 2;
    private const byte EntryKindZeroFill = 3;

    private static readonly string[] PageableRootFileNames =
    [
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys"
    ];

    private readonly INtfsBlockDeviceBackend _deviceBackend;

    public SbkPartitionBlockEngine(INtfsBlockDeviceBackend? deviceBackend = null)
    {
        _deviceBackend = deviceBackend ?? new Win32NtfsBlockDeviceBackend();
    }

    public static SbkPartitionBlockEngine CreateDefault() => new(new Win32NtfsBlockDeviceBackend());

    public async Task<BlockCaptureResult> CaptureAsync(
        BlockCaptureRequest request,
        IProgress<BlockProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SourceVolumeDevicePath) ||
            string.IsNullOrWhiteSpace(request.SourceMountedRootPath) ||
            string.IsNullOrWhiteSpace(request.SbkPath))
        {
            throw new ArgumentException("BlockCaptureRequest paths must not be empty.", nameof(request));
        }

        if (request.BackupId == Guid.Empty || request.SourceWindowsPartitionGuid == Guid.Empty)
        {
            throw new ArgumentException("BackupId and SourceWindowsPartitionGuid must not be empty.", nameof(request));
        }

        if (request.LogicalSectorSize is not (512 or 4096) || request.SourcePartitionLengthBytes <= 0)
        {
            throw new ArgumentException("Invalid source partition geometry in BlockCaptureRequest.", nameof(request));
        }

        return await Task.Run(() => ExecuteCaptureSync(request, progress, cancellationToken), CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async Task<BlockArchiveInfo> ReadInfoAsync(
        string sbkPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sbkPath))
        {
            throw new ArgumentException("sbkPath must not be empty.", nameof(sbkPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run(() =>
        {
            string fullPath = Path.GetFullPath(sbkPath);
            if (!File.Exists(fullPath))
            {
                throw CreateBlockError(SysBackErrorId.WimFailed, $"Block archive does not exist: '{Path.GetFileName(fullPath)}'.");
            }

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            ParsedSbkArchive parsed = ReadAndValidateArchiveMetadata(fs, verifySampleDataChunks: false);
            return ToArchiveInfo(fullPath, fs.Length, parsed);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task VerifyPostWriteFastAsync(
        string sbkPath,
        Guid expectedBackupId,
        long expectedFileSizeBytes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sbkPath))
        {
            throw new ArgumentException("sbkPath must not be empty.", nameof(sbkPath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await Task.Run(() =>
        {
            string fullPath = Path.GetFullPath(sbkPath);
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, FileOptions.RandomAccess);
            if (fs.Length != expectedFileSizeBytes)
            {
                throw CreateBlockError(
                    SysBackErrorId.BackupInvalid,
                    $"落盘后的整分区镜像长度（{fs.Length}）与写入统计长度（{expectedFileSizeBytes}）不一致。");
            }

            ParsedSbkArchive parsed = ReadAndValidateArchiveMetadata(fs, verifySampleDataChunks: true);
            if (parsed.Header.BackupId != expectedBackupId)
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, "落盘回读的整分区镜像 BackupId 不匹配。");
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task ApplyWindowsPartitionAsync(
        BlockApplyRequest request,
        IProgress<BlockProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SbkPath) ||
            string.IsNullOrWhiteSpace(request.TargetVolumeDevicePath) ||
            string.IsNullOrWhiteSpace(request.TargetMountedRootPath))
        {
            throw new ArgumentException("BlockApplyRequest paths must not be empty.", nameof(request));
        }

        await Task.Run(() => ExecuteApplyWindowsSync(request, progress, cancellationToken), CancellationToken.None)
            .ConfigureAwait(false);
    }

    public async Task ExtractAuxiliarySectionAsync(
        BlockAuxiliaryExtractRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SbkPath) || string.IsNullOrWhiteSpace(request.TargetRootPath))
        {
            throw new ArgumentException("BlockAuxiliaryExtractRequest paths must not be empty.", nameof(request));
        }

        await Task.Run(() => ExecuteExtractAuxiliarySync(request, cancellationToken), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private BlockCaptureResult ExecuteCaptureSync(
        BlockCaptureRequest request,
        IProgress<BlockProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfCanceled(cancellationToken);

        string fullSbkPath = Path.GetFullPath(request.SbkPath);
        if (File.Exists(fullSbkPath))
        {
            throw CreateBlockError(SysBackErrorId.WimFailed, "目标整分区镜像文件已存在，禁止覆盖。");
        }

        string? parentDir = Path.GetDirectoryName(fullSbkPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        bool isVssShadowSource = request.SourceVolumeDevicePath.Contains("HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase);
        using INtfsReadVolumeSession readSession = _deviceBackend.OpenSourceVolumeRead(request.SourceVolumeDevicePath);

        if (!isVssShadowSource && readSession.IsVolumeDirty())
        {
            throw CreateBlockError(
                SysBackErrorId.VolumeInUse,
                "检测到源系统分区存在未修复的文件系统脏标记，已停止整分区备份。");
        }

        NtfsVolumeGeometry geom = readSession.QueryNtfsGeometry();
        if (geom.BytesPerSector != request.LogicalSectorSize)
        {
            throw CreateBlockError(
                SysBackErrorId.UnsupportedFile,
                $"源系统分区 NTFS 扇区大小（{geom.BytesPerSector} B）与物理磁盘逻辑扇区（{request.LogicalSectorSize} B）不一致。");
        }

        // 严格核验 Sector 0 为明文 "NTFS    " VBR（拒绝未解锁或跳过解密层的 "-FVE-FS-" BitLocker 密文卷）
        Span<byte> vbrProbe = stackalloc byte[512];
        readSession.ReadExactBytesAtOffset(0, vbrProbe, geom.BytesPerCluster);
        if (vbrProbe.Slice(3, 8).SequenceEqual(BitLockerFveSignature))
        {
            throw CreateBlockError(
                SysBackErrorId.VolumeInUse,
                "源系统分区呈现加密卷头（-FVE-FS-），极速整分区引擎不直接复制密文扇区，请解锁或使用文件级兼容备份。");
        }

        if (!vbrProbe.Slice(3, 8).SequenceEqual(NtfsOemSignature) || vbrProbe[510] != 0x55 || vbrProbe[511] != 0xAA)
        {
            throw CreateBlockError(
                SysBackErrorId.UnsupportedFile,
                "源系统分区引导扇区不是有效的标准 NTFS 卷引导记录。");
        }

        progress?.Report(new BlockProgress
        {
            PhaseText = "正在读取系统分区有效空间位图…",
            Percent = 2,
            ProcessedBytes = 0,
            TotalBytes = request.SourcePartitionLengthBytes
        });

        // 必须在尝试获取建议性 FSCTL_LOCK_VOLUME 之前查询 pagefile.sys/hiberfil.sys/swapfile.sys 区间，
        // 否则一旦卷被锁定，内核会拒绝同一卷上的 CreateFileW 文件句柄（ERROR_ACCESS_DENIED）。
        var pageableExtents = new List<NtfsClusterInterval>();
        foreach (string sysPageableName in PageableRootFileNames)
        {
            IReadOnlyList<NtfsClusterInterval> ext = readSession.QuerySafePageableFileExtents(
                request.SourceMountedRootPath,
                sysPageableName);
            if (ext.Count > 0)
            {
                pageableExtents.AddRange(ext);
            }
        }

        if (!isVssShadowSource)
        {
            _ = readSession.TryAcquireAdvisoryVolumeLock();
        }

        byte[] rawBitmap = readSession.QueryFullClusterBitmap(geom.TotalClusters);

        int chunkSizeBytes = Math.Max(geom.BytesPerCluster, (request.ChunkSizeBytes / geom.BytesPerCluster) * geom.BytesPerCluster);
        NtfsBitmapCapturePlan plan = NtfsVolumeBitmapPlanner.BuildCapturePlan(
            geom,
            request.SourcePartitionLengthBytes,
            rawBitmap,
            pageableExtents,
            chunkSizeBytes);

        if (plan.DataChunks.Count == 0 || plan.TotalDataReadBytes <= 0)
        {
            throw CreateBlockError(SysBackErrorId.WimFailed, "源系统分区位图未包含任何有效占用数据簇。");
        }

        var header = new SbkHeader(
            FormatVersion: FormatVersion,
            Compression: request.Compression,
            BackupId: request.BackupId,
            SourceWindowsPartitionGuid: request.SourceWindowsPartitionGuid,
            SourcePartitionLengthBytes: request.SourcePartitionLengthBytes,
            SourceNtfsTotalSectors: geom.NumberSectors,
            LogicalSectorSize: geom.BytesPerSector,
            BytesPerCluster: geom.BytesPerCluster,
            ChunkSizeBytes: chunkSizeBytes,
            AllocatedPayloadBytes: plan.TotalDataReadBytes,
            ZeroedExcludeBytes: plan.TotalZeroedExcludeBytes);

        var windowsDirectoryEntries = new List<SbkBlockDirectoryEntry>(plan.DataChunks.Count + plan.ZeroRanges.Count);
        var auxDirectorySections = new List<SbkAuxSectionDirectory>(request.AuxiliarySections.Count);
        var sectionSummaries = new List<BlockCaptureSectionSummary>(1 + request.AuxiliarySections.Count)
        {
            new()
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = 0,
                SourceUsedBytes = plan.TotalDataReadBytes,
                ExpandedSizeUpperBoundBytes = Math.Max(plan.TotalDataReadBytes, plan.TotalDataReadBytes + plan.TotalZeroedExcludeBytes),
                SourcePartitionGuid = request.SourceWindowsPartitionGuid
            }
        };

        long totalFileBytes;
        string fullFileSha256;

        using (var rawFileStream = new FileStream(
                   fullSbkPath,
                   FileMode.CreateNew,
                   FileAccess.Write,
                   FileShare.None,
                   StreamBufferBytes,
                   FileOptions.SequentialScan))
        using (var hashingWriter = new SequentialHashingWriteStream(rawFileStream))
        {
            // 1. Write 128-byte fixed Header
            byte[] headerBytes = SerializeHeader(header);
            hashingWriter.Write(headerBytes);

            // 2. 3-stage overlapped pipeline (Read[b+1] || Multi-Core Zstd+SHA256[b] || Sequential Target Write[b-1])
            // Keeps RAM strictly bounded (<= 3 * 32 MiB = 96 MiB) while saturating Source Disk, CPU, and Target USB Disk simultaneously!
            int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
            int batchSize = workerCount;
            int numBatches = (plan.DataChunks.Count + batchSize - 1) / batchSize;
            long processedSourceBytes = 0L;
            long lastReportTick = 0L;

            (PlannedDataReadChunk Spec, byte[] RawBytes)[] ReadRawBatch(int batchIndex)
            {
                ThrowIfCanceled(cancellationToken);
                int start = batchIndex * batchSize;
                int count = Math.Min(batchSize, plan.DataChunks.Count - start);
                var rawInputs = new (PlannedDataReadChunk Spec, byte[] RawBytes)[count];
                for (int i = 0; i < count; i++)
                {
                    ThrowIfCanceled(cancellationToken);
                    PlannedDataReadChunk spec = plan.DataChunks[start + i];
                    byte[] buf = new byte[spec.ByteLength];
                    readSession.ReadExactBytesAtOffset(spec.PartitionByteOffset, buf, geom.BytesPerCluster);
                    rawInputs[i] = (spec, buf);
                }

                return rawInputs;
            }

            CompressedChunkPayload[] CompressRawBatch((PlannedDataReadChunk Spec, byte[] RawBytes)[] rawInputs)
            {
                ThrowIfCanceled(cancellationToken);
                var compressedBatch = new CompressedChunkPayload[rawInputs.Length];
                Parallel.For(0, rawInputs.Length, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workerCount,
                    CancellationToken = cancellationToken
                }, i =>
                {
                    (PlannedDataReadChunk spec, byte[] rawBuf) = rawInputs[i];
                    compressedBatch[i] = CompressSingleChunk(rawBuf, spec.PartitionByteOffset, request.Compression);
                });
                return compressedBatch;
            }

            void WriteCompressedBatch(CompressedChunkPayload[] compressedBatch, bool isFinalBatch)
            {
                ThrowIfCanceled(cancellationToken);
                for (int i = 0; i < compressedBatch.Length; i++)
                {
                    CompressedChunkPayload item = compressedBatch[i];
                    long archiveOffset = hashingWriter.Position;
                    hashingWriter.Write(item.PayloadBytes.AsSpan(0, item.PayloadLength));

                    windowsDirectoryEntries.Add(new SbkBlockDirectoryEntry(
                        EntryKind: item.EntryKind,
                        PartitionByteOffset: item.PartitionByteOffset,
                        UncompressedLength: item.UncompressedLength,
                        ArchiveFileOffset: archiveOffset,
                        StoredByteLength: item.PayloadLength,
                        UncompressedSha256: item.UncompressedSha256));

                    processedSourceBytes += item.UncompressedLength;
                }

                long now = Environment.TickCount64;
                if (progress is not null && (isFinalBatch || now - lastReportTick >= 250))
                {
                    lastReportTick = now;
                    int pct = (int)Math.Clamp((processedSourceBytes * 100L) / plan.TotalDataReadBytes, 1, 99);
                    double writtenGiB = hashingWriter.Position / (1024.0 * 1024.0 * 1024.0);
                    double readGiB = processedSourceBytes / (1024.0 * 1024.0 * 1024.0);
                    double totalGiB = plan.TotalDataReadBytes / (1024.0 * 1024.0 * 1024.0);
                    progress.Report(new BlockProgress
                    {
                        PhaseText = $"正在极速整分区打包（已读有效数据 {readGiB:F2} / {totalGiB:F2} GB · 已写入 {writtenGiB:F2} GB）",
                        Percent = pct,
                        ProcessedBytes = processedSourceBytes,
                        TotalBytes = plan.TotalDataReadBytes
                    });
                }
            }

            if (numBatches > 0)
            {
                (PlannedDataReadChunk Spec, byte[] RawBytes)[]? currentRaw = ReadRawBatch(0);
                CompressedChunkPayload[]? prevCompressed = null;

                for (int b = 0; b < numBatches; b++)
                {
                    (PlannedDataReadChunk Spec, byte[] RawBytes)[] batchToCompress = currentRaw!;
                    CompressedChunkPayload[]? batchToWrite = prevCompressed;
                    int nextBatchIdx = b + 1;
                    bool hasNextToRead = nextBatchIdx < numBatches;
                    int writeBatchIdx = b - 1;

                    Task<(PlannedDataReadChunk Spec, byte[] RawBytes)[]?> readNextTask = hasNextToRead
                        ? Task.Run<(PlannedDataReadChunk Spec, byte[] RawBytes)[]?>(() => ReadRawBatch(nextBatchIdx))
                        : Task.FromResult<(PlannedDataReadChunk Spec, byte[] RawBytes)[]?>(null);
                    Task<CompressedChunkPayload[]> compressTask = Task.Run(() => CompressRawBatch(batchToCompress));
                    Task writePrevTask = batchToWrite is not null
                        ? Task.Run(() => WriteCompressedBatch(batchToWrite, isFinalBatch: writeBatchIdx == numBatches - 1))
                        : Task.CompletedTask;

                    WaitAllAndUnwrapException(readNextTask, compressTask, writePrevTask);

                    prevCompressed = compressTask.Result;
                    currentRaw = readNextTask.Result;
                }

                if (prevCompressed is not null)
                {
                    WriteCompressedBatch(prevCompressed, isFinalBatch: true);
                }
            }

            // Verify offline volume stayed clean throughout read
            if (!isVssShadowSource && readSession.IsVolumeDirty())
            {
                throw CreateBlockError(
                    SysBackErrorId.VolumeInUse,
                    "整分区读取期间检测到源系统分区发生异常写入或脏标记，已中止并丢弃半成品。");
            }

            // Append ZeroFillRange entries for pagefile.sys / hiberfil.sys / swapfile.sys
            foreach (PlannedZeroFillRange zr in plan.ZeroRanges)
            {
                windowsDirectoryEntries.Add(new SbkBlockDirectoryEntry(
                    EntryKind: EntryKindZeroFill,
                    PartitionByteOffset: zr.PartitionByteOffset,
                    UncompressedLength: zr.ByteLength,
                    ArchiveFileOffset: 0,
                    StoredByteLength: 0,
                    UncompressedSha256: new byte[32]));
            }

            windowsDirectoryEntries.Sort((a, b) => a.PartitionByteOffset.CompareTo(b.PartitionByteOffset));

            // 3. Optional auxiliary file sections (ESP / Separate WinRE) inside the same .sbk stream
            int nextSectionIndex = 2;
            foreach (BlockAuxiliarySectionRequest auxReq in request.AuxiliarySections)
            {
                ThrowIfCanceled(cancellationToken);
                if (auxReq.Role is not (ImageRole.Esp or ImageRole.WinRe))
                {
                    throw CreateBlockError(SysBackErrorId.BackupInvalid, $"Unsupported auxiliary section role '{auxReq.Role}'.");
                }

                (SbkAuxSectionDirectory auxDir, long totalAuxBytes, int fileCount) = CaptureAuxiliaryFileTree(
                    auxReq,
                    nextSectionIndex,
                    request.Compression,
                    chunkSizeBytes,
                    hashingWriter,
                    cancellationToken);

                auxDirectorySections.Add(auxDir);
                long usedBytes = Math.Max(auxReq.SourceUsedBytes, totalAuxBytes);
                sectionSummaries.Add(new BlockCaptureSectionSummary
                {
                    Index = nextSectionIndex,
                    Role = auxReq.Role,
                    FileCount = fileCount,
                    SourceUsedBytes = auxReq.SourceUsedBytes,
                    ExpandedSizeUpperBoundBytes = usedBytes,
                    SourcePartitionGuid = auxReq.SourcePartitionGuid
                });
                nextSectionIndex++;
            }

            // 4. Write Directory Table + 64-byte Footer
            long directoryOffset = hashingWriter.Position;
            byte[] directoryBytes = SerializeDirectory(windowsDirectoryEntries, auxDirectorySections);
            byte[] directorySha256 = SHA256.HashData(directoryBytes);
            hashingWriter.Write(directoryBytes);

            byte[] footerBytes = SerializeFooter(
                directoryOffset,
                directoryBytes.LongLength,
                windowsDirectoryEntries.Count,
                auxDirectorySections.Count,
                directorySha256);
            hashingWriter.Write(footerBytes);

            (totalFileBytes, fullFileSha256) = hashingWriter.FlushAndCompleteHash();
        }

        return new BlockCaptureResult
        {
            FileSizeBytes = totalFileBytes,
            Sha256Hex = fullFileSha256,
            Compression = request.Compression,
            SourcePartitionLengthBytes = request.SourcePartitionLengthBytes,
            LogicalSectorSize = geom.BytesPerSector,
            BytesPerCluster = geom.BytesPerCluster,
            AllocatedPayloadBytes = plan.TotalDataReadBytes,
            ZeroedExcludeBytes = plan.TotalZeroedExcludeBytes,
            ChunkSizeBytes = chunkSizeBytes,
            ChunkCount = plan.DataChunks.Count,
            Sections = sectionSummaries
        };
    }

    private void ExecuteApplyWindowsSync(
        BlockApplyRequest request,
        IProgress<BlockProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfCanceled(cancellationToken);

        string fullSbkPath = Path.GetFullPath(request.SbkPath);
        using var sbkStream = new FileStream(fullSbkPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferBytes, FileOptions.SequentialScan);
        ParsedSbkArchive archive = ReadAndValidateArchiveMetadata(sbkStream, verifySampleDataChunks: true);

        if (request.TargetLogicalSectorSize != archive.Header.LogicalSectorSize)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.PartitionsReady,
                Advice = "目标硬盘的底层扇区规格与这份整分区备份不一致，无法直接执行整分区块级写入（此类异构硬盘迁移请使用文件级兼容备份）。",
                Detail = $"Target logical sector size ({request.TargetLogicalSectorSize}) != archive logical sector size ({archive.Header.LogicalSectorSize})."
            });
        }

        if (request.TargetPartitionLengthBytes < archive.Header.SourcePartitionLengthBytes)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.InsufficientSpace,
                Phase = OperationPhase.PartitionsReady,
                Advice = "目标 Windows 分区容量小于备份源系统分区容量，无法直接写入整分区镜像（迁移到更小硬盘请使用文件级兼容备份）。",
                Detail = $"Target partition length ({request.TargetPartitionLengthBytes}) < source partition length ({archive.Header.SourcePartitionLengthBytes})."
            });
        }

        List<SbkBlockDirectoryEntry> dataEntries = archive.WindowsEntries
            .Where(e => e.EntryKind is EntryKindZstd or EntryKindRaw)
            .OrderBy(e => e.PartitionByteOffset)
            .ToList();

        List<SbkBlockDirectoryEntry> zeroEntries = archive.WindowsEntries
            .Where(e => e.EntryKind == EntryKindZeroFill)
            .OrderBy(e => e.PartitionByteOffset)
            .ToList();

        uint hiddenSectorsValue = request.TargetPartitionOffsetBytes > 0
            ? (uint)Math.Min(uint.MaxValue, request.TargetPartitionOffsetBytes / archive.Header.LogicalSectorSize)
            : 0u;

        byte[]? patchedPrimaryBootSector = null;

        using (INtfsRawWriteVolumeSession rawTarget = _deviceBackend.OpenTargetVolumeLockedRawWrite(request.TargetVolumeDevicePath))
        {
            // 1. Explicitly zero header & tail of every excluded pageable/hibernation range (guarantees clean hiberfil.sys cold boot even on non-TRIM HDDs)
            byte[] zeroBuf = new byte[Math.Min(1024 * 1024, Math.Max(65536, archive.Header.BytesPerCluster * 16))];
            foreach (SbkBlockDirectoryEntry zr in zeroEntries)
            {
                ThrowIfCanceled(cancellationToken);
                int headLen = (int)Math.Min(zeroBuf.Length, zr.UncompressedLength);
                if (headLen > 0)
                {
                    rawTarget.WriteExactBytesAtOffset(zr.PartitionByteOffset, zeroBuf.AsSpan(0, headLen));
                }

                if (zr.UncompressedLength > headLen)
                {
                    int tailLen = (int)Math.Min(archive.Header.BytesPerCluster, zr.UncompressedLength - headLen);
                    long tailOffset = zr.PartitionByteOffset + zr.UncompressedLength - tailLen;
                    rawTarget.WriteExactBytesAtOffset(tailOffset, zeroBuf.AsSpan(0, tailLen));
                }
            }

            // 2. Parallel decompress + per-chunk SHA-256 verify + sequential raw partition write
            int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 12);
            int batchSize = workerCount * 2;
            long writtenPayloadBytes = 0L;
            long totalPayloadBytes = Math.Max(1L, archive.Header.AllocatedPayloadBytes);
            long lastReportTick = 0L;

            for (int batchStart = 0; batchStart < dataEntries.Count; batchStart += batchSize)
            {
                ThrowIfCanceled(cancellationToken);
                int count = Math.Min(batchSize, dataEntries.Count - batchStart);
                var compressedInputs = new (SbkBlockDirectoryEntry Entry, byte[] StoredBytes)[count];

                for (int i = 0; i < count; i++)
                {
                    SbkBlockDirectoryEntry entry = dataEntries[batchStart + i];
                    byte[] stored = new byte[entry.StoredByteLength];
                    sbkStream.Position = entry.ArchiveFileOffset;
                    sbkStream.ReadExactly(stored);
                    compressedInputs[i] = (entry, stored);
                }

                var decompressedBatch = new byte[count][];
                Parallel.For(0, count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workerCount,
                    CancellationToken = cancellationToken
                }, i =>
                {
                    (SbkBlockDirectoryEntry entry, byte[] stored) = compressedInputs[i];
                    decompressedBatch[i] = DecompressAndVerifyChunk(entry, stored);
                });

                for (int i = 0; i < count; i++)
                {
                    SbkBlockDirectoryEntry entry = compressedInputs[i].Entry;
                    byte[] plain = decompressedBatch[i];

                    if (entry.PartitionByteOffset == 0 && plain.Length >= archive.Header.LogicalSectorSize)
                    {
                        // Pitfall #5: Patch VBR BPB HiddenSectors (offset 0x1C) to match target GPT partition start LBA
                        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(0x1C, 4), hiddenSectorsValue);
                        patchedPrimaryBootSector = plain[..archive.Header.LogicalSectorSize];
                    }

                    rawTarget.WriteExactBytesAtOffset(entry.PartitionByteOffset, plain);
                    writtenPayloadBytes += plain.Length;
                }

                long now = Environment.TickCount64;
                if (progress is not null && (batchStart + count >= dataEntries.Count || now - lastReportTick >= 250))
                {
                    lastReportTick = now;
                    int pct = (int)Math.Clamp((writtenPayloadBytes * 100L) / totalPayloadBytes, 1, 98);
                    double doneGiB = writtenPayloadBytes / (1024.0 * 1024.0 * 1024.0);
                    double totGiB = totalPayloadBytes / (1024.0 * 1024.0 * 1024.0);
                    progress.Report(new BlockProgress
                    {
                        PhaseText = $"正在极速还原系统分区数据块（{doneGiB:F2} / {totGiB:F2} GB）",
                        Percent = pct,
                        ProcessedBytes = writtenPayloadBytes,
                        TotalBytes = totalPayloadBytes
                    });
                }
            }

            // Pitfall #1: On exact same-size partition restore, ensure the very last logical sector holds the patched Backup VBR
            if (request.TargetPartitionLengthBytes == archive.Header.SourcePartitionLengthBytes &&
                patchedPrimaryBootSector is not null)
            {
                long backupVbrOffset = request.TargetPartitionLengthBytes - archive.Header.LogicalSectorSize;
                rawTarget.WriteExactBytesAtOffset(backupVbrOffset, patchedPrimaryBootSector);
            }

            rawTarget.FlushAndUnlock();
        }

        // 无论同容量恢复（模式 A）还是扩容恢复（模式 B），解锁关闭裸写句柄后都必须先确认目标 NTFS 文件系统已由内核重新挂载就绪
        _deviceBackend.EnsureRestoredVolumeRemounted(request.TargetVolumeDevicePath, request.TargetMountedRootPath);

        // Pitfall #4: After unlocking, closing raw handle, and remounting NTFS, extend volume if target partition is larger!
        if (request.TargetPartitionLengthBytes > archive.Header.SourcePartitionLengthBytes)
        {
            progress?.Report(new BlockProgress
            {
                PhaseText = "正在无损扩展系统分区容量以填满新硬盘空间…",
                Percent = 99,
                ProcessedBytes = archive.Header.AllocatedPayloadBytes,
                TotalBytes = archive.Header.AllocatedPayloadBytes
            });

            long totalTargetSectors = request.TargetPartitionLengthBytes / archive.Header.LogicalSectorSize;
            _deviceBackend.ExtendMountedNtfsVolumeToPartitionSectors(
                request.TargetVolumeDevicePath,
                request.TargetMountedRootPath,
                totalTargetSectors,
                archive.Header.LogicalSectorSize);
        }
    }

    private static void ExecuteExtractAuxiliarySync(
        BlockAuxiliaryExtractRequest request,
        CancellationToken cancellationToken)
    {
        ThrowIfCanceled(cancellationToken);

        string fullSbkPath = Path.GetFullPath(request.SbkPath);
        string fullTargetRoot = Path.GetFullPath(request.TargetRootPath);
        Directory.CreateDirectory(fullTargetRoot);
        string rootWithSep = fullTargetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var sbkStream = new FileStream(fullSbkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        ParsedSbkArchive archive = ReadAndValidateArchiveMetadata(sbkStream, verifySampleDataChunks: false);

        SbkAuxSectionDirectory section = archive.AuxSections.FirstOrDefault(s => s.Role == request.Role)
            ?? throw CreateBlockError(SysBackErrorId.BackupInvalid, $"整分区镜像中未找到角色为 '{request.Role}' 的辅助分区内容。");

        foreach (SbkAuxFileEntry entry in section.Entries)
        {
            ThrowIfCanceled(cancellationToken);
            ValidateSafeRelativePath(entry.RelativePath);

            string destPath = Path.GetFullPath(Path.Combine(fullTargetRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!destPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, $"辅助分区文件相对路径越界：'{entry.RelativePath}'。");
            }

            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destPath);
                TryApplySecurityAndTimestampsBestEffort(destPath, isDirectory: true, entry);
                continue;
            }

            string? parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using (var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, FileOptions.SequentialScan))
            {
                long written = 0L;
                foreach (SbkBlockDirectoryEntry chunk in entry.Chunks)
                {
                    ThrowIfCanceled(cancellationToken);
                    byte[] stored = new byte[chunk.StoredByteLength];
                    sbkStream.Position = chunk.ArchiveFileOffset;
                    sbkStream.ReadExactly(stored);

                    byte[] plain = DecompressAndVerifyChunk(chunk, stored);
                    outFs.Write(plain);
                    written += plain.Length;
                }

                if (written != entry.UncompressedLength)
                {
                    throw CreateBlockError(SysBackErrorId.BackupInvalid, $"还原辅助分区文件 '{entry.RelativePath}' 长度不一致。");
                }

                outFs.Flush(flushToDisk: true);
            }

            TryApplySecurityAndTimestampsBestEffort(destPath, isDirectory: false, entry);
        }
    }

    private static string NormalizeVolumeOrDirectoryRootWithTrailingSlash(string rawRoot)
    {
        if (string.IsNullOrWhiteSpace(rawRoot))
        {
            throw new ArgumentException("Root path cannot be empty.", nameof(rawRoot));
        }

        string trimmed = rawRoot.Trim();
        // 保留 \\?\Volume{GUID}\ 与 \\?\GLOBALROOT\...\ 的设备根尾部反斜杠（无尾部反斜杠在 Win32 下代表裸块设备而非文件系统根目录！）
        if (trimmed.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.TrimEnd('/', '\\') + "\\";
        }

        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        string full = Path.GetFullPath(trimmed);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static IReadOnlyList<string> EnumerateAuxiliaryTreeSafe(string rootWithSep, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(rootWithSep);

        var topOpts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0
        };

        while (pendingDirs.Count > 0)
        {
            ThrowIfCanceled(cancellationToken);
            string currentDir = pendingDirs.Pop();

            string[] children;
            try
            {
                children = Directory.GetFileSystemEntries(currentDir, "*", topOpts);
            }
            catch
            {
                continue;
            }

            Array.Sort(children, StringComparer.OrdinalIgnoreCase);
            var subDirsToPush = new List<string>();

            foreach (string child in children)
            {
                string rel = child.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
                    ? child[rootWithSep.Length..].Replace('\\', '/')
                    : Path.GetFileName(child);

                if (string.IsNullOrWhiteSpace(rel) ||
                    rel.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("System Volume Information/", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("$Recycle.Bin/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(child);
                }
                catch
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                results.Add(child);
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    subDirsToPush.Add(child);
                }
            }

            for (int i = subDirsToPush.Count - 1; i >= 0; i--)
            {
                pendingDirs.Push(subDirsToPush[i]);
            }
        }

        return results;
    }

    private static (SbkAuxSectionDirectory Directory, long TotalBytes, int FileCount) CaptureAuxiliaryFileTree(
        BlockAuxiliarySectionRequest auxReq,
        int sectionIndex,
        BlockCompressionKind compression,
        int chunkSizeBytes,
        SequentialHashingWriteStream writer,
        CancellationToken cancellationToken)
    {
        string rootWithSep = NormalizeVolumeOrDirectoryRootWithTrailingSlash(auxReq.SourceRootPath);
        if (!Directory.Exists(rootWithSep))
        {
            throw CreateBlockError(SysBackErrorId.WimFailed, $"辅助分区源路径不存在：'{rootWithSep}'。");
        }

        var entries = new List<SbkAuxFileEntry>();
        long totalBytes = 0L;
        int fileCount = 0;

        foreach (string fsiPath in EnumerateAuxiliaryTreeSafe(rootWithSep, cancellationToken))
        {
            ThrowIfCanceled(cancellationToken);
            string rel = fsiPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
                ? fsiPath[rootWithSep.Length..].Replace('\\', '/')
                : Path.GetFileName(fsiPath);

            FileAttributes attrs = File.GetAttributes(fsiPath);

            bool isDir = (attrs & FileAttributes.Directory) != 0;
            if (isDir)
            {
                var di = new DirectoryInfo(fsiPath);
                entries.Add(new SbkAuxFileEntry(
                    IsDirectory: true,
                    RelativePath: rel,
                    Attributes: (int)attrs,
                    CreationUtcTicks: di.CreationTimeUtc.Ticks,
                    LastWriteUtcTicks: di.LastWriteTimeUtc.Ticks,
                    DaclSddl: TryReadDaclSddlBestEffort(fsiPath, isDirectory: true),
                    UncompressedLength: 0,
                    Chunks: []));
                continue;
            }

            var fi = new FileInfo(fsiPath);
            bool skipCompress = compression == BlockCompressionKind.None || WimExclusionPolicy.ShouldSkipCompressionForPath(fsiPath);
            BlockCompressionKind effectiveComp = skipCompress ? BlockCompressionKind.None : compression;

            var chunks = new List<SbkBlockDirectoryEntry>();
            long fileOffset = 0L;
            using (var inFs = new FileStream(fsiPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 262144, FileOptions.SequentialScan))
            {
                byte[] buf = new byte[Math.Min(chunkSizeBytes, (int)Math.Max(1L, Math.Min(chunkSizeBytes, inFs.Length)))];
                while (fileOffset < inFs.Length)
                {
                    ThrowIfCanceled(cancellationToken);
                    int toRead = (int)Math.Min(buf.Length, inFs.Length - fileOffset);
                    int read = inFs.Read(buf, 0, toRead);
                    if (read <= 0)
                    {
                        break;
                    }

                    byte[] slice = read == buf.Length ? buf : buf[..read];
                    CompressedChunkPayload compressed = CompressSingleChunk(slice, fileOffset, effectiveComp);
                    long archPos = writer.Position;
                    writer.Write(compressed.PayloadBytes.AsSpan(0, compressed.PayloadLength));

                    chunks.Add(new SbkBlockDirectoryEntry(
                        EntryKind: compressed.EntryKind,
                        PartitionByteOffset: fileOffset,
                        UncompressedLength: read,
                        ArchiveFileOffset: archPos,
                        StoredByteLength: compressed.PayloadLength,
                        UncompressedSha256: compressed.UncompressedSha256));

                    fileOffset += read;
                }
            }

            entries.Add(new SbkAuxFileEntry(
                IsDirectory: false,
                RelativePath: rel,
                Attributes: (int)attrs,
                CreationUtcTicks: fi.CreationTimeUtc.Ticks,
                LastWriteUtcTicks: fi.LastWriteTimeUtc.Ticks,
                DaclSddl: TryReadDaclSddlBestEffort(fsiPath, isDirectory: false),
                UncompressedLength: fileOffset,
                Chunks: chunks));

            totalBytes += fileOffset;
            fileCount++;
        }

        return (
            new SbkAuxSectionDirectory(sectionIndex, auxReq.Role, auxReq.SourcePartitionGuid, auxReq.SourceUsedBytes, fileCount, entries),
            totalBytes,
            fileCount);
    }

    private static CompressedChunkPayload CompressSingleChunk(
        byte[] rawBuf,
        long partitionByteOffset,
        BlockCompressionKind compression)
    {
        byte[] sha256 = SHA256.HashData(rawBuf);

        if (compression == BlockCompressionKind.Zstd && rawBuf.Length >= 64)
        {
            using var compressor = new Compressor(DefaultZstdLevel);
            int maxBound = Compressor.GetCompressBound(rawBuf.Length);
            byte[] compBuf = new byte[maxBound];
            int compLen = compressor.Wrap(rawBuf, compBuf);

            // 若块高熵近乎不可压缩（节省不足 1.5%），直接原样直存以省去恢复解压 CPU 开销
            if (compLen > 0 && compLen < rawBuf.Length - (rawBuf.Length >> 6))
            {
                return new CompressedChunkPayload(
                    EntryKindZstd,
                    partitionByteOffset,
                    rawBuf.Length,
                    compBuf,
                    compLen,
                    sha256);
            }
        }

        return new CompressedChunkPayload(
            EntryKindRaw,
            partitionByteOffset,
            rawBuf.Length,
            rawBuf,
            rawBuf.Length,
            sha256);
    }

    private static byte[] DecompressAndVerifyChunk(SbkBlockDirectoryEntry entry, byte[] storedBytes)
    {
        if (entry.UncompressedLength <= 0 || entry.UncompressedLength > 64 * 1024 * 1024)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, $"Invalid chunk uncompressed length {entry.UncompressedLength}.");
        }

        int targetLen = (int)entry.UncompressedLength;
        byte[] plain;

        if (entry.EntryKind == EntryKindRaw)
        {
            if (storedBytes.Length != targetLen)
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, "Raw block chunk stored length mismatch.");
            }

            plain = storedBytes;
        }
        else if (entry.EntryKind == EntryKindZstd)
        {
            plain = new byte[targetLen];
            try
            {
                using var decompressor = new Decompressor();
                int decoded = decompressor.Unwrap(storedBytes, plain);
                if (decoded != targetLen)
                {
                    throw CreateBlockError(
                        SysBackErrorId.BackupInvalid,
                        $"Zstd block decompression length mismatch at offset {entry.PartitionByteOffset} (expected {targetLen}, got {decoded}).");
                }
            }
            catch (SysBackException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw CreateBlockError(
                    SysBackErrorId.BackupInvalid,
                    $"整分区镜像在偏移 {entry.PartitionByteOffset} 处解压失败，备份文件可能已损坏：{ex.Message}",
                    ex);
            }
        }
        else
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, $"Unexpected data chunk EntryKind {entry.EntryKind}.");
        }

        Span<byte> actualSha = stackalloc byte[32];
        SHA256.HashData(plain, actualSha);
        if (!actualSha.SequenceEqual(entry.UncompressedSha256))
        {
            throw CreateBlockError(
                SysBackErrorId.BackupInvalid,
                $"整分区镜像在偏移 {entry.PartitionByteOffset} 处数据块校验值不匹配（检测到文件损坏）。");
        }

        return plain;
    }

    private static ParsedSbkArchive ReadAndValidateArchiveMetadata(FileStream fs, bool verifySampleDataChunks)
    {
        long fileLen = fs.Length;
        if (fileLen < HeaderSizeBytes + FooterSizeBytes)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像文件过小，缺少有效的文件头或尾部索引。");
        }

        Span<byte> headerBuf = stackalloc byte[HeaderSizeBytes];
        fs.Position = 0;
        fs.ReadExactly(headerBuf);
        SbkHeader header = DeserializeAndVerifyHeader(headerBuf);

        Span<byte> footerBuf = stackalloc byte[FooterSizeBytes];
        fs.Position = fileLen - FooterSizeBytes;
        fs.ReadExactly(footerBuf);
        SbkFooter footer = DeserializeFooter(footerBuf);

        if (footer.DirectoryOffset < HeaderSizeBytes ||
            footer.DirectoryByteLength <= 0 ||
            footer.DirectoryByteLength > 256L * 1024L * 1024L ||
            footer.DirectoryOffset + footer.DirectoryByteLength != fileLen - FooterSizeBytes)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像尾部块索引表偏移或长度无效。");
        }

        byte[] dirBytes = new byte[checked((int)footer.DirectoryByteLength)];
        fs.Position = footer.DirectoryOffset;
        fs.ReadExactly(dirBytes);

        Span<byte> actualDirSha = stackalloc byte[32];
        SHA256.HashData(dirBytes, actualDirSha);
        if (!actualDirSha.SequenceEqual(footer.DirectorySha256))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像块索引表校验值不匹配，文件已损坏或不完整。");
        }

        (List<SbkBlockDirectoryEntry> winEntries, List<SbkAuxSectionDirectory> auxSections) =
            DeserializeDirectory(dirBytes, footer.WindowsEntryCount, footer.AuxiliarySectionCount, footer.DirectoryOffset);

        List<SbkBlockDirectoryEntry> dataChunks = winEntries
            .Where(e => e.EntryKind is EntryKindZstd or EntryKindRaw)
            .OrderBy(e => e.PartitionByteOffset)
            .ToList();

        if (dataChunks.Count == 0 || dataChunks[0].PartitionByteOffset != 0)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像缺少起始扇区 0（NTFS 引导扇区）数据块。");
        }

        if (verifySampleDataChunks)
        {
            VerifySingleSampleChunkOnDisk(fs, dataChunks[0], expectNtfsBootSectorAtZero: true);
            if (dataChunks.Count > 1)
            {
                VerifySingleSampleChunkOnDisk(fs, dataChunks[^1], expectNtfsBootSectorAtZero: false);
            }
        }

        return new ParsedSbkArchive(header, footer, winEntries, auxSections, dataChunks.Count);
    }

    private static void VerifySingleSampleChunkOnDisk(FileStream fs, SbkBlockDirectoryEntry chunk, bool expectNtfsBootSectorAtZero)
    {
        byte[] stored = new byte[chunk.StoredByteLength];
        fs.Position = chunk.ArchiveFileOffset;
        fs.ReadExactly(stored);
        byte[] plain = DecompressAndVerifyChunk(chunk, stored);

        if (expectNtfsBootSectorAtZero)
        {
            if (plain.Length < 512 || !plain.AsSpan(3, 8).SequenceEqual(NtfsOemSignature))
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像首块解压后不是有效的 NTFS 引导扇区。");
            }
        }
    }

    private static BlockArchiveInfo ToArchiveInfo(string fullPath, long fileSize, ParsedSbkArchive parsed)
    {
        var sections = new List<BlockCaptureSectionSummary>(1 + parsed.AuxSections.Count)
        {
            new()
            {
                Index = 1,
                Role = ImageRole.Windows,
                FileCount = 0,
                SourceUsedBytes = parsed.Header.AllocatedPayloadBytes,
                ExpandedSizeUpperBoundBytes = parsed.Header.AllocatedPayloadBytes + parsed.Header.ZeroedExcludeBytes,
                SourcePartitionGuid = parsed.Header.SourceWindowsPartitionGuid
            }
        };

        foreach (SbkAuxSectionDirectory aux in parsed.AuxSections)
        {
            long totalUncomp = aux.Entries.Sum(e => e.UncompressedLength);
            sections.Add(new BlockCaptureSectionSummary
            {
                Index = aux.Index,
                Role = aux.Role,
                FileCount = aux.FileCount,
                SourceUsedBytes = aux.SourceUsedBytes,
                ExpandedSizeUpperBoundBytes = Math.Max(aux.SourceUsedBytes, totalUncomp),
                SourcePartitionGuid = aux.SourcePartitionGuid
            });
        }

        return new BlockArchiveInfo
        {
            SbkPath = fullPath,
            FileSizeBytes = fileSize,
            BackupId = parsed.Header.BackupId,
            SourceWindowsPartitionGuid = parsed.Header.SourceWindowsPartitionGuid,
            Compression = parsed.Header.Compression,
            SourcePartitionLengthBytes = parsed.Header.SourcePartitionLengthBytes,
            LogicalSectorSize = parsed.Header.LogicalSectorSize,
            BytesPerCluster = parsed.Header.BytesPerCluster,
            AllocatedPayloadBytes = parsed.Header.AllocatedPayloadBytes,
            ZeroedExcludeBytes = parsed.Header.ZeroedExcludeBytes,
            ChunkSizeBytes = parsed.Header.ChunkSizeBytes,
            ChunkCount = parsed.DataChunkCount,
            Sections = sections
        };
    }

    private static byte[] SerializeHeader(SbkHeader h)
    {
        byte[] buf = new byte[HeaderSizeBytes];
        HeaderMagic.CopyTo(buf.AsSpan(0, 8));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), h.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), (int)h.Compression);
        h.BackupId.TryWriteBytes(buf.AsSpan(16, 16));
        h.SourceWindowsPartitionGuid.TryWriteBytes(buf.AsSpan(32, 16));
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(48, 8), h.SourcePartitionLengthBytes);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(56, 8), h.SourceNtfsTotalSectors);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(64, 4), h.LogicalSectorSize);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(68, 4), h.BytesPerCluster);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(72, 4), h.ChunkSizeBytes);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(76, 4), 0); // reserved
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(80, 8), h.AllocatedPayloadBytes);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(88, 8), h.ZeroedExcludeBytes);

        // [96..127] = SHA-256 of bytes [0..95]
        SHA256.HashData(buf.AsSpan(0, 96), buf.AsSpan(96, 32));
        return buf;
    }

    private static SbkHeader DeserializeAndVerifyHeader(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < HeaderSizeBytes || !buf[..8].SequenceEqual(HeaderMagic))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像文件头签名无效（非 SYSBLK01 格式）。");
        }

        Span<byte> expectedSha = stackalloc byte[32];
        SHA256.HashData(buf[..96], expectedSha);
        if (!expectedSha.SequenceEqual(buf.Slice(96, 32)))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像文件头校验码已损坏。");
        }

        int ver = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(8, 4));
        if (ver != FormatVersion)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.Verified,
                Detail = $"Unsupported SBK format version {ver}."
            });
        }

        int rawComp = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(12, 4));
        if (!Enum.IsDefined(typeof(BlockCompressionKind), rawComp))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, $"Unsupported SBK compression code {rawComp}.");
        }

        Guid backupId = new(buf.Slice(16, 16));
        Guid winPartGuid = new(buf.Slice(32, 16));
        long partLen = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(48, 8));
        long totalSectors = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(56, 8));
        int sectorSize = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(64, 4));
        int clusterSize = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(68, 4));
        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(72, 4));
        long allocBytes = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(80, 8));
        long zeroBytes = BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(88, 8));

        if (backupId == Guid.Empty || winPartGuid == Guid.Empty || partLen <= 0 || sectorSize is not (512 or 4096) || clusterSize < sectorSize)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像头部几何字段无效。");
        }

        return new SbkHeader(
            ver,
            (BlockCompressionKind)rawComp,
            backupId,
            winPartGuid,
            partLen,
            totalSectors,
            sectorSize,
            clusterSize,
            chunkSize,
            allocBytes,
            zeroBytes);
    }

    private static byte[] SerializeFooter(
        long directoryOffset,
        long directoryByteLength,
        int windowsEntryCount,
        int auxSectionCount,
        ReadOnlySpan<byte> directorySha256)
    {
        byte[] buf = new byte[FooterSizeBytes];
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), directoryOffset);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), directoryByteLength);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), windowsEntryCount);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), auxSectionCount);
        directorySha256[..32].CopyTo(buf.AsSpan(24, 32));
        FooterMagic.CopyTo(buf.AsSpan(56, 8));
        return buf;
    }

    private static SbkFooter DeserializeFooter(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < FooterSizeBytes || !buf.Slice(56, 8).SequenceEqual(FooterMagic))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像缺少有效的尾部结束标记（写入未完成或文件被截断）。");
        }

        return new SbkFooter(
            DirectoryOffset: BinaryPrimitives.ReadInt64LittleEndian(buf[..8]),
            DirectoryByteLength: BinaryPrimitives.ReadInt64LittleEndian(buf.Slice(8, 8)),
            WindowsEntryCount: BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(16, 4)),
            AuxiliarySectionCount: BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(20, 4)),
            DirectorySha256: buf.Slice(24, 32).ToArray());
    }

    private static byte[] SerializeDirectory(
        List<SbkBlockDirectoryEntry> winEntries,
        List<SbkAuxSectionDirectory> auxSections)
    {
        using var ms = new MemoryStream(Math.Max(4096, winEntries.Count * 61));
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(winEntries.Count);
        foreach (SbkBlockDirectoryEntry e in winEntries)
        {
            WriteChunkEntry(bw, e);
        }

        bw.Write(auxSections.Count);
        foreach (SbkAuxSectionDirectory sec in auxSections)
        {
            bw.Write(sec.Index);
            bw.Write((int)sec.Role);
            bw.Write(sec.SourcePartitionGuid.ToByteArray());
            bw.Write(sec.SourceUsedBytes);
            bw.Write(sec.FileCount);
            bw.Write(sec.Entries.Count);
            foreach (SbkAuxFileEntry fe in sec.Entries)
            {
                bw.Write(fe.IsDirectory);
                bw.Write(fe.RelativePath);
                bw.Write(fe.Attributes);
                bw.Write(fe.CreationUtcTicks);
                bw.Write(fe.LastWriteUtcTicks);
                bw.Write(fe.DaclSddl ?? string.Empty);
                bw.Write(fe.UncompressedLength);
                bw.Write(fe.Chunks.Count);
                foreach (SbkBlockDirectoryEntry c in fe.Chunks)
                {
                    WriteChunkEntry(bw, c);
                }
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static (List<SbkBlockDirectoryEntry> WinEntries, List<SbkAuxSectionDirectory> AuxSections) DeserializeDirectory(
        byte[] dirBytes,
        int expectedWinEntries,
        int expectedAuxSections,
        long maxPayloadEndExclusive)
    {
        using var ms = new MemoryStream(dirBytes, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        int winCount = br.ReadInt32();
        if (winCount != expectedWinEntries || winCount <= 0 || winCount > 8_000_000)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像块目录条目数量异常。");
        }

        var winEntries = new List<SbkBlockDirectoryEntry>(winCount);
        for (int i = 0; i < winCount; i++)
        {
            winEntries.Add(ReadChunkEntry(br, maxPayloadEndExclusive));
        }

        int auxCount = br.ReadInt32();
        if (auxCount != expectedAuxSections || auxCount is < 0 or > 2)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像辅助分区数量异常。");
        }

        var auxSections = new List<SbkAuxSectionDirectory>(auxCount);
        for (int s = 0; s < auxCount; s++)
        {
            int idx = br.ReadInt32();
            int rawRole = br.ReadInt32();
            if (!Enum.IsDefined(typeof(ImageRole), rawRole))
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, $"Invalid auxiliary role {rawRole}.");
            }

            Guid partGuid = new(br.ReadBytes(16));
            long usedBytes = br.ReadInt64();
            int fileCount = br.ReadInt32();
            int entryCount = br.ReadInt32();
            if (entryCount is < 0 or > 500_000)
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, "辅助分区文件条目数超出安全范围。");
            }

            var entries = new List<SbkAuxFileEntry>(entryCount);
            for (int e = 0; e < entryCount; e++)
            {
                bool isDir = br.ReadBoolean();
                string relPath = br.ReadString();
                ValidateSafeRelativePath(relPath);
                int attrs = br.ReadInt32();
                long createTicks = br.ReadInt64();
                long writeTicks = br.ReadInt64();
                string sddl = br.ReadString();
                long uncompLen = br.ReadInt64();
                int chunkCount = br.ReadInt32();
                if (chunkCount is < 0 or > 200_000)
                {
                    throw CreateBlockError(SysBackErrorId.BackupInvalid, "辅助文件分块数超出安全范围。");
                }

                var chunks = new List<SbkBlockDirectoryEntry>(chunkCount);
                for (int c = 0; c < chunkCount; c++)
                {
                    chunks.Add(ReadChunkEntry(br, maxPayloadEndExclusive));
                }

                entries.Add(new SbkAuxFileEntry(
                    isDir,
                    relPath,
                    attrs,
                    createTicks,
                    writeTicks,
                    string.IsNullOrEmpty(sddl) ? null : sddl,
                    uncompLen,
                    chunks));
            }

            auxSections.Add(new SbkAuxSectionDirectory(idx, (ImageRole)rawRole, partGuid, usedBytes, fileCount, entries));
        }

        return (winEntries, auxSections);
    }

    private static void WriteChunkEntry(BinaryWriter bw, SbkBlockDirectoryEntry e)
    {
        bw.Write(e.EntryKind);
        bw.Write(e.PartitionByteOffset);
        bw.Write(e.UncompressedLength);
        bw.Write(e.ArchiveFileOffset);
        bw.Write(e.StoredByteLength);
        bw.Write(e.UncompressedSha256);
    }

    private static SbkBlockDirectoryEntry ReadChunkEntry(BinaryReader br, long maxPayloadEndExclusive)
    {
        byte kind = br.ReadByte();
        long partOffset = br.ReadInt64();
        long uncompLen = br.ReadInt64();
        long archOffset = br.ReadInt64();
        int storedLen = br.ReadInt32();
        byte[] sha = br.ReadBytes(32);

        if (sha.Length != 32 || partOffset < 0 || uncompLen <= 0)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像块目录项偏移或摘要无效。");
        }

        if (kind is EntryKindZstd or EntryKindRaw)
        {
            if (archOffset < HeaderSizeBytes || storedLen <= 0 || archOffset + storedLen > maxPayloadEndExclusive)
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, "整分区镜像块偏移越界。");
            }
        }
        else if (kind != EntryKindZeroFill)
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, $"未知的整分区数据块类型 {kind}。");
        }

        return new SbkBlockDirectoryEntry(kind, partOffset, uncompLen, archOffset, storedLen, sha);
    }

    private static void ValidateSafeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Length > 1024 ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            relativePath.Contains(':'))
        {
            throw CreateBlockError(SysBackErrorId.BackupInvalid, $"非法辅助文件相对路径：'{relativePath}'。");
        }

        foreach (string seg in relativePath.Split(['/', '\\']))
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                throw CreateBlockError(SysBackErrorId.BackupInvalid, $"辅助文件路径包含目录穿越段：'{relativePath}'。");
            }
        }
    }

    private static string? TryReadDaclSddlBestEffort(string fullPath, bool isDirectory)
    {
        try
        {
            if (isDirectory)
            {
                return new DirectoryInfo(fullPath)
                    .GetAccessControl(AccessControlSections.Access)
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            }

            return new FileInfo(fullPath)
                .GetAccessControl(AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        }
        catch
        {
            return null;
        }
    }

    private static void TryApplySecurityAndTimestampsBestEffort(string fullPath, bool isDirectory, SbkAuxFileEntry entry)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(entry.DaclSddl))
            {
                if (isDirectory)
                {
                    var sec = new DirectorySecurity();
                    sec.SetSecurityDescriptorSddlForm(entry.DaclSddl, AccessControlSections.Access);
                    new DirectoryInfo(fullPath).SetAccessControl(sec);
                }
                else
                {
                    var sec = new FileSecurity();
                    sec.SetSecurityDescriptorSddlForm(entry.DaclSddl, AccessControlSections.Access);
                    new FileInfo(fullPath).SetAccessControl(sec);
                }
            }

            if (!isDirectory)
            {
                FileAttributes cleanAttrs = (FileAttributes)entry.Attributes & ~(FileAttributes.Directory | FileAttributes.ReparsePoint);
                if (cleanAttrs != 0)
                {
                    File.SetAttributes(fullPath, cleanAttrs);
                }

                if (entry.CreationUtcTicks > 0)
                {
                    File.SetCreationTimeUtc(fullPath, new DateTime(entry.CreationUtcTicks, DateTimeKind.Utc));
                }

                if (entry.LastWriteUtcTicks > 0)
                {
                    File.SetLastWriteTimeUtc(fullPath, new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc));
                }
            }
        }
        catch
        {
            // Non-fatal metadata apply on FAT32 ESP or special system attributes
        }
    }

    private static void WaitAllAndUnwrapException(params Task[] tasks)
    {
        try
        {
            Task.WaitAll(tasks);
        }
        catch (AggregateException aex)
        {
            AggregateException flat = aex.Flatten();
            SysBackException? sbEx = flat.InnerExceptions.OfType<SysBackException>().FirstOrDefault();
            if (sbEx is not null)
            {
                throw sbEx;
            }

            OperationCanceledException? oce = flat.InnerExceptions.OfType<OperationCanceledException>().FirstOrDefault();
            if (oce is not null)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.Canceled,
                    Phase = OperationPhase.Canceled,
                    Advice = "整分区映像操作已按请求取消。",
                    Detail = "Partition block engine operation canceled."
                }, oce);
            }

            throw flat.InnerExceptions[0];
        }
    }

    private static void ThrowIfCanceled(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.Canceled,
                Phase = OperationPhase.Canceled,
                Advice = "整分区映像操作已按请求取消。",
                Detail = "Partition block engine operation canceled."
            });
        }
    }

    private static SysBackException CreateBlockError(SysBackErrorId id, string detail, Exception? inner = null) =>
        new(
            new SysBackError
            {
                Id = id,
                Phase = OperationPhase.Failed,
                Advice = detail,
                Detail = detail
            },
            inner);

    private sealed class SequentialHashingWriteStream(FileStream inner) : IDisposable
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long Position { get; private set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            inner.Write(data);
            _sha.AppendData(data);
            Position += data.Length;
        }

        public (long TotalBytes, string Sha256Hex) FlushAndCompleteHash()
        {
            inner.Flush(flushToDisk: true);
            string hex = Convert.ToHexString(_sha.GetHashAndReset()).ToLowerInvariant();
            return (Position, hex);
        }

        public void Dispose() => _sha.Dispose();
    }

    private sealed record SbkHeader(
        int FormatVersion,
        BlockCompressionKind Compression,
        Guid BackupId,
        Guid SourceWindowsPartitionGuid,
        long SourcePartitionLengthBytes,
        long SourceNtfsTotalSectors,
        int LogicalSectorSize,
        int BytesPerCluster,
        int ChunkSizeBytes,
        long AllocatedPayloadBytes,
        long ZeroedExcludeBytes);

    private sealed record SbkFooter(
        long DirectoryOffset,
        long DirectoryByteLength,
        int WindowsEntryCount,
        int AuxiliarySectionCount,
        byte[] DirectorySha256);

    private sealed record SbkBlockDirectoryEntry(
        byte EntryKind,
        long PartitionByteOffset,
        long UncompressedLength,
        long ArchiveFileOffset,
        int StoredByteLength,
        byte[] UncompressedSha256);

    private sealed record SbkAuxFileEntry(
        bool IsDirectory,
        string RelativePath,
        int Attributes,
        long CreationUtcTicks,
        long LastWriteUtcTicks,
        string? DaclSddl,
        long UncompressedLength,
        IReadOnlyList<SbkBlockDirectoryEntry> Chunks);

    private sealed record SbkAuxSectionDirectory(
        int Index,
        ImageRole Role,
        Guid SourcePartitionGuid,
        long SourceUsedBytes,
        int FileCount,
        IReadOnlyList<SbkAuxFileEntry> Entries);

    private sealed record ParsedSbkArchive(
        SbkHeader Header,
        SbkFooter Footer,
        List<SbkBlockDirectoryEntry> WindowsEntries,
        List<SbkAuxSectionDirectory> AuxSections,
        int DataChunkCount);

    private readonly record struct CompressedChunkPayload(
        byte EntryKind,
        long PartitionByteOffset,
        int UncompressedLength,
        byte[] PayloadBytes,
        int PayloadLength,
        byte[] UncompressedSha256);
}
