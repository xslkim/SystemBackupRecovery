using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using Xunit;

namespace SysBack.Core.Tests.Planning.Layout;

public sealed class PartitionLayoutCalculatorTests
{
    private const long KiB = 1024L;
    private const long MiB = 1024L * KiB;
    private const long GiB = 1024L * MiB;

    [Theory]
    [InlineData(512, 512, 200 * MiB)]
    [InlineData(512, 4096, 200 * MiB)]
    [InlineData(4096, 4096, 300 * MiB)]
    public void ModeB_NewEspSize_Follows512n512eAnd4KnBaseline(int logicalSector, int physicalSector, long expectedEspBytes)
    {
        var request = new ModeBLayoutRequest
        {
            DiskSizeBytes = 128 * GiB,
            LogicalSectorSize = logicalSector,
            PhysicalSectorSize = physicalSector,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 30 * GiB,
                SourceUsedBytes = 28 * GiB,
            },
            WinReContentSizeBytes = 600 * MiB,
        };

        LayoutResult<ModeBLayoutPlan> result = PartitionLayoutCalculator.CalculateModeBLayout(request);

        Assert.True(result.IsSuccess);
        ModeBLayoutPlan plan = result.Value!;
        Assert.Equal(4, plan.Partitions.Count);

        PlannedPartition esp = plan.Partitions[0];
        PlannedPartition msr = plan.Partitions[1];
        PlannedPartition windows = plan.Partitions[2];
        PlannedPartition winre = plan.Partitions[3];

        Assert.Equal(PlannedPartitionRole.Esp, esp.Role);
        Assert.Equal(1 * MiB, esp.OffsetBytes);
        Assert.Equal(expectedEspBytes, esp.LengthBytes);
        Assert.Equal(LayoutConstants.GptEspTypeGuid, esp.TypeGuid);

        Assert.Equal(PlannedPartitionRole.Msr, msr.Role);
        Assert.Equal(esp.OffsetBytes + esp.LengthBytes, msr.OffsetBytes);
        Assert.Equal(16 * MiB, msr.LengthBytes);
        Assert.Equal(LayoutConstants.GptMsrTypeGuid, msr.TypeGuid);

        Assert.Equal(PlannedPartitionRole.Windows, windows.Role);
        Assert.Equal(msr.OffsetBytes + msr.LengthBytes, windows.OffsetBytes);
        Assert.Equal(LayoutConstants.GptBasicDataTypeGuid, windows.TypeGuid);

        Assert.Equal(PlannedPartitionRole.WinRe, winre.Role);
        Assert.Equal(windows.OffsetBytes + windows.LengthBytes, winre.OffsetBytes);
        Assert.Equal(LayoutConstants.GptWinReTypeGuid, winre.TypeGuid);
        Assert.Equal(LayoutConstants.WinReGptAttributes, winre.GptAttributes);
        Assert.True(winre.LengthBytes >= 600 * MiB + 250 * MiB);

        AssertAllAlignedNonOverlappingWithinBounds(plan.Partitions, plan.UsableBounds);
    }

    [Fact]
    public void ModeB_WithoutWinRe_DoesNotCreateEmptyRecoveryPartition()
    {
        var request = new ModeBLayoutRequest
        {
            DiskSizeBytes = 100 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 25 * GiB,
                SourceUsedBytes = 24 * GiB,
            },
            WinReContentSizeBytes = null,
        };

        LayoutResult<ModeBLayoutPlan> result = PartitionLayoutCalculator.CalculateModeBLayout(request);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, result.Value!.Partitions.Count);
        Assert.DoesNotContain(result.Value.Partitions, p => p.Role == PlannedPartitionRole.WinRe);
        AssertAllAlignedNonOverlappingWithinBounds(result.Value.Partitions, result.Value.UsableBounds);
    }

    [Fact]
    public void ModeB_ExactFitVsShortByOneAlignmentUnit_AcceptsExactAndRejectsShort()
    {
        var budget = new WindowsSpaceBudgetRequest
        {
            ExpandedSizeUpperBoundBytes = 20 * GiB,
            SourceUsedBytes = 18 * GiB,
            MinimumOsPartitionBytes = 20 * GiB,
        };

        long requiredWindows = PartitionLayoutCalculator.CalculateWindowsRequiredBytes(budget).Value;
        long espSize = 200 * MiB;
        long msrSize = 16 * MiB;
        long primaryAlignedStart = 1 * MiB;
        long backupGptReserved512 = 33 * 512L; // 16,896 bytes

        // Exact disk size so AlignDown(diskSize - 16896, 1 MiB) == 1 MiB + esp + msr + requiredWindows
        long exactAlignedEnd = primaryAlignedStart + espSize + msrSize + requiredWindows;
        long exactDiskBytes = exactAlignedEnd + backupGptReserved512;

        LayoutResult<ModeBLayoutPlan> exactResult = PartitionLayoutCalculator.CalculateModeBLayout(new ModeBLayoutRequest
        {
            DiskSizeBytes = exactDiskBytes,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            WindowsBudget = budget,
            WinReContentSizeBytes = null,
        });

        Assert.True(exactResult.IsSuccess);
        Assert.Equal(requiredWindows, exactResult.Value!.Partitions[2].LengthBytes);
        AssertAllAlignedNonOverlappingWithinBounds(exactResult.Value.Partitions, exactResult.Value.UsableBounds);

        // 1 byte less drops LastAlignedEndExclusiveBytes by 1 full MiB alignment unit!
        LayoutResult<ModeBLayoutPlan> shortByOneByte = PartitionLayoutCalculator.CalculateModeBLayout(new ModeBLayoutRequest
        {
            DiskSizeBytes = exactDiskBytes - 1,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            WindowsBudget = budget,
            WinReContentSizeBytes = null,
        });

        Assert.False(shortByOneByte.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, shortByOneByte.Error!.Id);

        // 1 MiB alignment unit less also fails with InsufficientSpace
        LayoutResult<ModeBLayoutPlan> shortByOneMiB = PartitionLayoutCalculator.CalculateModeBLayout(new ModeBLayoutRequest
        {
            DiskSizeBytes = exactDiskBytes - MiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            WindowsBudget = budget,
            WinReContentSizeBytes = null,
        });

        Assert.False(shortByOneMiB.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, shortByOneMiB.Error!.Id);
    }

    [Fact]
    public void ReusedEsp_100MiBEsp_SufficientAndInsufficientFreeSpace_IgnoresTotalCapacityAndOverwrittenFiles()
    {
        // Simulates a legacy 100 MiB ESP with 1 KiB clusters: even though total capacity < 200 MiB,
        // reuse succeeds when free space >= cluster-aligned incoming boot files + BCD/log + 8 MiB margin.
        long[] bootFiles = [1_650_000L, 1_200_100L, 45_000L, 3_000L];
        int clusterSize = 1024;
        long bcdReserve = 4 * MiB;

        // Cluster-aligned sum:
        // 1,650,688 + 1,200,128 + 45,056 + 3,072 = 2,898,944 bytes
        // + 4 MiB (4,194,304) + 8 MiB (8,388,608) = 15,481,856 bytes
        long exactRequiredFree = 1_650_688L + 1_200_128L + 45_056L + 3_072L + bcdReserve + (8 * MiB);

        LayoutResult<ReusedEspEvaluation> okResult = PartitionLayoutCalculator.EvaluateReusedEsp(new ReusedEspRequest
        {
            LogicalSectorSize = 512,
            ClusterSizeBytes = clusterSize,
            AvailableFreeBytes = exactRequiredFree,
            IsFileSystemHealthy = true,
            IncomingBootFileSizes = bootFiles,
            BcdAndLogReserveBytes = bcdReserve,
        });

        Assert.True(okResult.IsSuccess);
        Assert.Equal(exactRequiredFree, okResult.Value!.RequiredFreeBytes);

        LayoutResult<ReusedEspEvaluation> shortResult = PartitionLayoutCalculator.EvaluateReusedEsp(new ReusedEspRequest
        {
            LogicalSectorSize = 512,
            ClusterSizeBytes = clusterSize,
            AvailableFreeBytes = exactRequiredFree - clusterSize,
            IsFileSystemHealthy = true,
            IncomingBootFileSizes = bootFiles,
            BcdAndLogReserveBytes = bcdReserve,
        });

        Assert.False(shortResult.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, shortResult.Error!.Id);
    }

    [Fact]
    public void ModeA_SelectedPartitions_ValidatesReuseEspAndCreateNewEspInUnallocatedRange()
    {
        var budget = new WindowsSpaceBudgetRequest
        {
            ExpandedSizeUpperBoundBytes = 25 * GiB,
            SourceUsedBytes = 22 * GiB,
        };

        var existingEsp = new ByteRange(1 * MiB, 100 * MiB);
        var existingMsr = new ByteRange(101 * MiB, 16 * MiB);
        var existingWin = new ByteRange(117 * MiB, 60 * GiB);
        var existingData = new ByteRange((60 * GiB) + (117 * MiB), 40 * GiB);

        LayoutResult<ModeALayoutPlan> reuseResult = PartitionLayoutCalculator.EvaluateModeALayout(new ModeALayoutRequest
        {
            DiskSizeBytes = 128 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            ExistingPartitionRanges = [existingEsp, existingMsr, existingWin, existingData],
            TargetWindowsRange = existingWin,
            WindowsBudget = budget,
            EspOption = ModeAEspOption.ReuseExisting(
                existingEsp,
                new ReusedEspRequest
                {
                    LogicalSectorSize = 512,
                    ClusterSizeBytes = 4096,
                    AvailableFreeBytes = 30 * MiB,
                    IsFileSystemHealthy = true,
                    IncomingBootFileSizes = [2 * MiB, 1 * MiB],
                }),
        });

        Assert.True(reuseResult.IsSuccess);
        Assert.False(reuseResult.Value!.CreatesNewEsp);
        Assert.Equal(existingEsp, reuseResult.Value.EspRange);

        // Missing ESP scenario: confirmed unallocated gap of 250 MiB at start of disk
        var unallocatedGap = new ByteRange(1 * MiB, 250 * MiB);
        var shiftedWin = new ByteRange(251 * MiB, 60 * GiB);
        LayoutResult<ModeALayoutPlan> createEspResult = PartitionLayoutCalculator.EvaluateModeALayout(new ModeALayoutRequest
        {
            DiskSizeBytes = 128 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            ExistingPartitionRanges = [shiftedWin],
            TargetWindowsRange = shiftedWin,
            WindowsBudget = budget,
            EspOption = ModeAEspOption.CreateInUnallocated(unallocatedGap),
        });

        Assert.True(createEspResult.IsSuccess);
        Assert.True(createEspResult.Value!.CreatesNewEsp);
        Assert.Equal(new ByteRange(1 * MiB, 200 * MiB), createEspResult.Value.EspRange);
    }

    [Fact]
    public void OverflowInputs_AreCaughtWithoutUnhandledOverflowException()
    {
        LayoutResult<long> winOverflow = PartitionLayoutCalculator.CalculateWindowsRequiredBytes(new WindowsSpaceBudgetRequest
        {
            ExpandedSizeUpperBoundBytes = long.MaxValue - 10,
            SourceUsedBytes = 10 * GiB,
        });

        Assert.False(winOverflow.IsSuccess);
        Assert.Equal(SysBackErrorId.BackupInvalid, winOverflow.Error!.Id);

        LayoutResult<ReusedEspEvaluation> espOverflow = PartitionLayoutCalculator.EvaluateReusedEsp(new ReusedEspRequest
        {
            LogicalSectorSize = 512,
            ClusterSizeBytes = 4096,
            AvailableFreeBytes = 100 * MiB,
            IsFileSystemHealthy = true,
            IncomingBootFileSizes = [1_000_000],
            SafetyMarginBytes = long.MaxValue - 100,
        });

        Assert.False(espOverflow.IsSuccess);
        Assert.Equal(SysBackErrorId.BackupInvalid, espOverflow.Error!.Id);
    }

    [Fact]
    public void UsbLayout_PayloadExceeding1GiB_ExpandsFat32PartitionAndCreatesOptionalDataPartition()
    {
        // Payload total ~1.6 GiB (> 1 GiB minimum), all individual files < 4 GiB
        long[] payloadFiles = [900 * MiB, 700 * MiB, 20 * MiB, 512 * KiB];

        LayoutResult<UsbMediaLayoutPlan> result = PartitionLayoutCalculator.CalculateUsbLayout(new UsbMediaLayoutRequest
        {
            DiskSizeBytes = 32 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            Fat32ClusterSizeBytes = 8192,
            PayloadFileSizes = payloadFiles,
            DataPartitionFileSystem = UsbDataFileSystem.Ntfs,
        });

        Assert.True(result.IsSuccess);
        UsbMediaLayoutPlan plan = result.Value!;
        Assert.True(plan.BootPartition.LengthBytes > 1 * GiB);
        Assert.Equal(1 * MiB, plan.BootPartition.OffsetBytes);
        Assert.Equal(0, plan.BootPartition.LengthBytes % MiB);
        Assert.NotNull(plan.DataPartition);
        Assert.Equal(plan.BootPartition.EndByteExclusive, plan.DataPartition!.Value.OffsetBytes);
        Assert.True(plan.DataPartition.Value.EndByteExclusive <= 32 * GiB);
    }

    [Fact]
    public void UsbLayout_SingleFileReaching4GiB_IsRejected()
    {
        long fourGiB = 4L * GiB; // 4,294,967,296 bytes (1 byte over FAT32 max 4 GiB - 1 B)

        LayoutResult<UsbMediaLayoutPlan> rejected = PartitionLayoutCalculator.CalculateUsbLayout(new UsbMediaLayoutRequest
        {
            DiskSizeBytes = 32 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            Fat32ClusterSizeBytes = 16384,
            PayloadFileSizes = [fourGiB, 10 * MiB],
            DataPartitionFileSystem = UsbDataFileSystem.None,
        });

        Assert.False(rejected.IsSuccess);
        Assert.Equal(SysBackErrorId.UnsupportedFile, rejected.Error!.Id);

        // Max legal single file (4 GiB - 1 B) is accepted when USB disk has enough space
        LayoutResult<UsbMediaLayoutPlan> maxLegal = PartitionLayoutCalculator.CalculateUsbLayout(new UsbMediaLayoutRequest
        {
            DiskSizeBytes = 16 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            Fat32ClusterSizeBytes = 16384,
            PayloadFileSizes = [fourGiB - 1, 10 * MiB],
            DataPartitionFileSystem = UsbDataFileSystem.None,
        });

        Assert.True(maxLegal.IsSuccess);
    }

    [Fact]
    public void Determinism_SameInputsAlwaysProduceIdenticalLayouts()
    {
        var request = new ModeBLayoutRequest
        {
            DiskSizeBytes = 256 * GiB,
            LogicalSectorSize = 4096,
            PhysicalSectorSize = 4096,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 45 * GiB,
                SourceUsedBytes = 40 * GiB,
            },
            WinReContentSizeBytes = 650 * MiB,
            SizingPolicy = WindowsPartitionSizingPolicy.MatchSourceSize,
            SourceWindowsPartitionLengthBytes = 80 * GiB,
        };

        LayoutResult<ModeBLayoutPlan> first = PartitionLayoutCalculator.CalculateModeBLayout(request);
        LayoutResult<ModeBLayoutPlan> second = PartitionLayoutCalculator.CalculateModeBLayout(request);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Value!.UsableBounds, second.Value!.UsableBounds);
        Assert.Equal(first.Value.Partitions, second.Value.Partitions);
        Assert.True(first.Value.TrailingUnallocatedBytes > 100 * GiB);
    }

    [Fact]
    public void ModeA_OverlappingUnallocatedEspOrInsufficientWindowsPartition_IsRejected()
    {
        var existingWin = new ByteRange(100 * MiB, 30 * GiB);
        var overlappingGap = new ByteRange(1 * MiB, 150 * MiB);

        LayoutResult<ModeALayoutPlan> overlapRejected = PartitionLayoutCalculator.EvaluateModeALayout(new ModeALayoutRequest
        {
            DiskSizeBytes = 64 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            ExistingPartitionRanges = [existingWin],
            TargetWindowsRange = existingWin,
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 10 * GiB,
                SourceUsedBytes = 9 * GiB,
            },
            EspOption = ModeAEspOption.CreateInUnallocated(overlappingGap),
        });

        Assert.False(overlapRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.RepartitionRequired, overlapRejected.Error!.Id);

        LayoutResult<ModeALayoutPlan> tooSmallWinRejected = PartitionLayoutCalculator.EvaluateModeALayout(new ModeALayoutRequest
        {
            DiskSizeBytes = 64 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            ExistingPartitionRanges = [new ByteRange(300 * MiB, 25 * GiB)],
            TargetWindowsRange = new ByteRange(300 * MiB, 25 * GiB),
            WindowsBudget = new WindowsSpaceBudgetRequest
            {
                ExpandedSizeUpperBoundBytes = 20 * GiB,
                SourceUsedBytes = 18 * GiB,
            },
            EspOption = ModeAEspOption.CreateInUnallocated(new ByteRange(1 * MiB, 250 * MiB)),
        });

        Assert.False(tooSmallWinRejected.IsSuccess);
        Assert.Equal(SysBackErrorId.InsufficientSpace, tooSmallWinRejected.Error!.Id);
    }

    [Fact]
    public void UsbLayout_ExceedingMbr2TiBOrFat32Formatter32GiBCap_IsRejected()
    {
        LayoutResult<UsbMediaLayoutPlan> over2TiB = PartitionLayoutCalculator.CalculateUsbLayout(new UsbMediaLayoutRequest
        {
            DiskSizeBytes = 3L * 1024 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 4096,
            Fat32ClusterSizeBytes = 8192,
            PayloadFileSizes = [500 * MiB],
        });

        Assert.False(over2TiB.IsSuccess);
        Assert.Equal(SysBackErrorId.VersionUnsupported, over2TiB.Error!.Id);

        // 12 files of 3 GiB = 36 GiB > 32 GiB Windows FAT32 formatter limit
        long[] hugePayload = Enumerable.Repeat(3L * GiB, 12).ToArray();
        LayoutResult<UsbMediaLayoutPlan> over32GiBFat32 = PartitionLayoutCalculator.CalculateUsbLayout(new UsbMediaLayoutRequest
        {
            DiskSizeBytes = 64 * GiB,
            LogicalSectorSize = 512,
            PhysicalSectorSize = 512,
            Fat32ClusterSizeBytes = 16384,
            PayloadFileSizes = hugePayload,
        });

        Assert.False(over32GiBFat32.IsSuccess);
        Assert.Equal(SysBackErrorId.VersionUnsupported, over32GiBFat32.Error!.Id);
    }

    private static void AssertAllAlignedNonOverlappingWithinBounds(
        IReadOnlyList<PlannedPartition> partitions,
        GptUsableBounds bounds)
    {
        for (int i = 0; i < partitions.Count; i++)
        {
            PlannedPartition p = partitions[i];
            Assert.Equal(0, p.OffsetBytes % MiB);
            Assert.Equal(0, p.LengthBytes % MiB);
            Assert.True(p.OffsetBytes >= bounds.FirstUsableByte);
            Assert.True(p.Range.EndByteExclusive <= bounds.LastUsableByteExclusive);

            if (i > 0)
            {
                Assert.True(p.OffsetBytes >= partitions[i - 1].Range.EndByteExclusive);
            }
        }
    }
}
