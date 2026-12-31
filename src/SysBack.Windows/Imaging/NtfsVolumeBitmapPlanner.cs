namespace SysBack.Windows.Imaging;

public readonly record struct PlannedDataReadChunk(long PartitionByteOffset, int ByteLength);

public readonly record struct PlannedZeroFillRange(long PartitionByteOffset, long ByteLength);

public sealed record NtfsBitmapCapturePlan
{
    public required IReadOnlyList<PlannedDataReadChunk> DataChunks { get; init; }

    public required IReadOnlyList<PlannedZeroFillRange> ZeroRanges { get; init; }

    public required long TotalDataReadBytes { get; init; }

    public required long TotalZeroedExcludeBytes { get; init; }
}

/// <summary>
/// NTFS 卷位图（<c>$Bitmap</c>）到固定上限连续读取块与稀疏零区（<c>pagefile.sys</c> / <c>hiberfil.sys</c> / <c>swapfile.sys</c>）的确定性规划器：
/// 1. 强制钉住起始 <c>$Boot</c>（前 16 个扇区所在的全部簇）及 <c>TotalClusters</c> 之外直到分区物理末尾的尾随扇区（包含 NTFS 备份引导扇区）；
/// 2. 在绝不修改 <c>$MFT</c> 与 <c>$Bitmap</c> 元数据的前提下，从待读取位图中扣除根分页/休眠文件的非驻留物理簇，转为 <see cref="PlannedZeroFillRange"/>；
/// 3. 自动桥接极小未分配间隙（<c>&lt;= 64 KiB</c>）并切分为 <c>ChunkSizeBytes</c>（默认 4 MiB）连续大块，彻底消除碎片化寻道开销。
/// </summary>
public static class NtfsVolumeBitmapPlanner
{
    private const int DefaultMaxBridgeGapBytes = 64 * 1024;

    public static NtfsBitmapCapturePlan BuildCapturePlan(
        NtfsVolumeGeometry geometry,
        long sourcePartitionLengthBytes,
        ReadOnlySpan<byte> rawClusterBitmap,
        IReadOnlyList<NtfsClusterInterval> pageableExcludeClusters,
        int maxChunkSizeBytes,
        int maxBridgeGapBytes = DefaultMaxBridgeGapBytes)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(pageableExcludeClusters);

        int clusterBytes = geometry.BytesPerCluster;
        long totalClusters = geometry.TotalClusters;

        if (maxChunkSizeBytes < clusterBytes || maxChunkSizeBytes % clusterBytes != 0)
        {
            throw new ArgumentException("maxChunkSizeBytes must be a positive multiple of BytesPerCluster.", nameof(maxChunkSizeBytes));
        }

        long expectedBitmapBytes = (totalClusters + 7L) / 8L;
        if (rawClusterBitmap.Length < expectedBitmapBytes)
        {
            throw new ArgumentException("Cluster bitmap buffer is shorter than TotalClusters.", nameof(rawClusterBitmap));
        }

        byte[] workBitmap = rawClusterBitmap[..(int)expectedBitmapBytes].ToArray();

        // Clear trailing unused high bits in the final bitmap byte past totalClusters
        int validBitsInLastByte = (int)(totalClusters & 7L);
        if (validBitsInLastByte != 0)
        {
            byte mask = (byte)((1 << validBitsInLastByte) - 1);
            workBitmap[^1] &= mask;
        }

        // 1. Always pin $Boot clusters (first 16 logical sectors, minimum 8 KiB / cluster 0)
        long minBootBytes = Math.Max(8192L, 16L * geometry.BytesPerSector);
        long pinnedBootClusters = Math.Min(totalClusters, (minBootBytes + clusterBytes - 1L) / clusterBytes);
        for (long c = 0; c < pinnedBootClusters; c++)
        {
            SetBit(workBitmap, c);
        }

        // Also pin primary & mirror $MFT starting clusters if within volume bounds
        if (geometry.MftStartLcn >= 0 && geometry.MftStartLcn < totalClusters)
        {
            SetBit(workBitmap, geometry.MftStartLcn);
        }

        if (geometry.Mft2StartLcn >= 0 && geometry.Mft2StartLcn < totalClusters)
        {
            SetBit(workBitmap, geometry.Mft2StartLcn);
        }

        // 2. Normalize and subtract pageable/hibernation file extents (strictly excluding pinned $Boot / MFT start clusters)
        long protectedLowClusterLimit = Math.Max(pinnedBootClusters, 1L);
        List<NtfsClusterInterval> mergedExcludes = NormalizeAndMergeIntervals(pageableExcludeClusters, protectedLowClusterLimit, totalClusters);
        var zeroRanges = new List<PlannedZeroFillRange>(mergedExcludes.Count);
        long zeroedBytes = 0L;

        foreach (NtfsClusterInterval ex in mergedExcludes)
        {
            long actualZeroStart = -1;
            long actualZeroLen = 0;

            for (long c = ex.StartCluster; c < ex.EndClusterExclusive; c++)
            {
                if (c == geometry.MftStartLcn || c == geometry.Mft2StartLcn)
                {
                    if (actualZeroLen > 0)
                    {
                        long zBytes = checked(actualZeroLen * clusterBytes);
                        zeroRanges.Add(new PlannedZeroFillRange(checked(actualZeroStart * clusterBytes), zBytes));
                        zeroedBytes = checked(zeroedBytes + zBytes);
                        actualZeroLen = 0;
                    }

                    continue;
                }

                if (GetBit(workBitmap, c))
                {
                    ClearBit(workBitmap, c);
                    if (actualZeroLen == 0)
                    {
                        actualZeroStart = c;
                    }

                    actualZeroLen++;
                }
                else if (actualZeroLen > 0)
                {
                    long zBytes = checked(actualZeroLen * clusterBytes);
                    zeroRanges.Add(new PlannedZeroFillRange(checked(actualZeroStart * clusterBytes), zBytes));
                    zeroedBytes = checked(zeroedBytes + zBytes);
                    actualZeroLen = 0;
                }
            }

            if (actualZeroLen > 0)
            {
                long zBytes = checked(actualZeroLen * clusterBytes);
                zeroRanges.Add(new PlannedZeroFillRange(checked(actualZeroStart * clusterBytes), zBytes));
                zeroedBytes = checked(zeroedBytes + zBytes);
            }
        }

        // 3. Extract contiguous allocated cluster runs from workBitmap
        var rawRuns = new List<NtfsClusterInterval>();
        long idx = 0;
        while (idx < totalClusters)
        {
            // Fast skip 8-cluster zero bytes
            if ((idx & 7L) == 0 && idx + 8 <= totalClusters && workBitmap[(int)(idx >> 3)] == 0)
            {
                idx += 8;
                continue;
            }

            if (!GetBit(workBitmap, idx))
            {
                idx++;
                continue;
            }

            long runStart = idx;
            idx++;
            while (idx < totalClusters)
            {
                if ((idx & 7L) == 0 && idx + 8 <= totalClusters && workBitmap[(int)(idx >> 3)] == 0xFF)
                {
                    idx += 8;
                    continue;
                }

                if (!GetBit(workBitmap, idx))
                {
                    break;
                }

                idx++;
            }

            rawRuns.Add(new NtfsClusterInterval(runStart, idx - runStart));
        }

        // 4. Bridge tiny free gaps (<= maxBridgeGapBytes) UNLESS bridging would overwrite a ZeroFillRange!
        int maxGapClusters = Math.Max(0, maxBridgeGapBytes / clusterBytes);
        var bridgedRuns = new List<NtfsClusterInterval>(rawRuns.Count);
        foreach (NtfsClusterInterval run in rawRuns)
        {
            if (bridgedRuns.Count == 0)
            {
                bridgedRuns.Add(run);
                continue;
            }

            NtfsClusterInterval prev = bridgedRuns[^1];
            long gapClusters = run.StartCluster - prev.EndClusterExclusive;
            if (gapClusters > 0 &&
                gapClusters <= maxGapClusters &&
                !OverlapsAnyZeroRange(checked(prev.EndClusterExclusive * clusterBytes), checked(gapClusters * clusterBytes), zeroRanges))
            {
                bridgedRuns[^1] = new NtfsClusterInterval(prev.StartCluster, run.EndClusterExclusive - prev.StartCluster);
            }
            else
            {
                bridgedRuns.Add(run);
            }
        }

        // 5. Slice bridged runs into maxChunkSizeBytes data chunks
        int maxClustersPerChunk = maxChunkSizeBytes / clusterBytes;
        var chunks = new List<PlannedDataReadChunk>();
        long totalReadBytes = 0L;

        foreach (NtfsClusterInterval run in bridgedRuns)
        {
            long cur = run.StartCluster;
            long rem = run.ClusterCount;
            while (rem > 0)
            {
                long take = Math.Min(rem, maxClustersPerChunk);
                int byteLen = checked((int)(take * clusterBytes));
                chunks.Add(new PlannedDataReadChunk(checked(cur * clusterBytes), byteLen));
                totalReadBytes = checked(totalReadBytes + byteLen);
                cur += take;
                rem -= take;
            }
        }

        // 6. Pitfall #1: Always include any trailing sectors between TotalClusters * BytesPerCluster and SourcePartitionLengthBytes
        // (this captures the NTFS Backup Boot Sector located at the very last logical sector of the partition!)
        long clusterCoveredBytes = checked(totalClusters * clusterBytes);
        if (sourcePartitionLengthBytes > clusterCoveredBytes)
        {
            long tailBytes = sourcePartitionLengthBytes - clusterCoveredBytes;
            long tailOffset = clusterCoveredBytes;
            while (tailBytes > 0)
            {
                int takeBytes = (int)Math.Min(tailBytes, maxChunkSizeBytes);
                chunks.Add(new PlannedDataReadChunk(tailOffset, takeBytes));
                totalReadBytes = checked(totalReadBytes + takeBytes);
                tailOffset += takeBytes;
                tailBytes -= takeBytes;
            }
        }

        return new NtfsBitmapCapturePlan
        {
            DataChunks = chunks,
            ZeroRanges = zeroRanges,
            TotalDataReadBytes = totalReadBytes,
            TotalZeroedExcludeBytes = zeroedBytes
        };
    }

    private static List<NtfsClusterInterval> NormalizeAndMergeIntervals(
        IReadOnlyList<NtfsClusterInterval> raw,
        long minStartCluster,
        long maxClusterExclusive)
    {
        if (raw.Count == 0)
        {
            return [];
        }

        var clamped = new List<NtfsClusterInterval>(raw.Count);
        foreach (NtfsClusterInterval it in raw)
        {
            if (it.ClusterCount <= 0)
            {
                continue;
            }

            long s = Math.Max(minStartCluster, it.StartCluster);
            long e = Math.Min(maxClusterExclusive, it.EndClusterExclusive);
            if (e > s)
            {
                clamped.Add(new NtfsClusterInterval(s, e - s));
            }
        }

        if (clamped.Count <= 1)
        {
            return clamped;
        }

        clamped.Sort((a, b) => a.StartCluster.CompareTo(b.StartCluster));
        var merged = new List<NtfsClusterInterval>(clamped.Count) { clamped[0] };
        for (int i = 1; i < clamped.Count; i++)
        {
            NtfsClusterInterval prev = merged[^1];
            NtfsClusterInterval cur = clamped[i];
            if (cur.StartCluster <= prev.EndClusterExclusive)
            {
                long newEnd = Math.Max(prev.EndClusterExclusive, cur.EndClusterExclusive);
                merged[^1] = new NtfsClusterInterval(prev.StartCluster, newEnd - prev.StartCluster);
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    private static bool OverlapsAnyZeroRange(long startByte, long lengthBytes, List<PlannedZeroFillRange> zeroRanges)
    {
        long endByte = startByte + lengthBytes;
        foreach (PlannedZeroFillRange zr in zeroRanges)
        {
            if (startByte < zr.PartitionByteOffset + zr.ByteLength && zr.PartitionByteOffset < endByte)
            {
                return true;
            }
        }

        return false;
    }

    private static bool GetBit(byte[] bitmap, long cluster) =>
        (bitmap[(int)(cluster >> 3)] & (1 << (int)(cluster & 7L))) != 0;

    private static void SetBit(byte[] bitmap, long cluster) =>
        bitmap[(int)(cluster >> 3)] |= (byte)(1 << (int)(cluster & 7L));

    private static void ClearBit(byte[] bitmap, long cluster) =>
        bitmap[(int)(cluster >> 3)] &= (byte)~(1 << (int)(cluster & 7L));
}
