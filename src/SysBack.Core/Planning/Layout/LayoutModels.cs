using SysBack.Core.Diagnostics;

namespace SysBack.Core.Planning.Layout;

public static class LayoutConstants
{
    public const long OneKiB = 1024L;
    public const long OneMiB = 1024L * OneKiB;
    public const long OneGiB = 1024L * OneMiB;

    public const long GptPartitionEntryArrayBytes = 128L * 128L; // 16,384 bytes
    public const long NewEspMinSize512Bytes = 200L * OneMiB;
    public const long NewEspMinSize4KnBytes = 300L * OneMiB;
    public const long ReusedEspMinFreeMarginBytes = 8L * OneMiB;
    public const long DefaultBcdAndLogReserveBytes = 4L * OneMiB;
    public const long NewMsrSizeBytes = 16L * OneMiB;

    public const long WindowsMinRuntimeMarginBytes = 16L * OneGiB;
    public const long WindowsMinNtfsOverheadBytes = 256L * OneMiB;
    public const long DefaultMinimumOsPartitionBytes = 20L * OneGiB;

    public const long WinReMinFreeMarginBytes = 250L * OneMiB;
    public const long WinReNtfsOverheadBytes = 64L * OneMiB;

    public const long UsbBootMinSizeBytes = 1L * OneGiB;
    public const long UsbBootMaxFat32FormatterBytes = 32L * OneGiB;
    public const long UsbBootMinSafetyMarginBytes = 128L * OneMiB;
    public const long UsbBootMinFat32OverheadBytes = 32L * OneMiB;
    public const long UsbDataMinPartitionBytes = 64L * OneMiB;
    public const long Fat32MaxSingleFileSizeBytes = (4L * OneGiB) - 1L;

    public static readonly Guid GptEspTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid GptMsrTypeGuid = Guid.Parse("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    public static readonly Guid GptBasicDataTypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    public static readonly Guid GptWinReTypeGuid = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    public const long WinReGptAttributes = unchecked((long)0x8000000000000001UL);
}

public sealed record LayoutResult<T>
{
    private LayoutResult(bool isSuccess, T? value, SysBackError? error)
    {
        IsSuccess = isSuccess;
        Value = value;
        Error = error;
    }

    public bool IsSuccess { get; }

    public T? Value { get; }

    public SysBackError? Error { get; }

    public static LayoutResult<T> Success(T value) => new(true, value, null);

    public static LayoutResult<T> Failure(SysBackErrorId id, string detail, long? requiredBytes = null, long? availableBytes = null) =>
        new(
            false,
            default,
            new SysBackError
            {
                Id = id,
                Phase = OperationPhase.Verified,
                Detail = requiredBytes is not null && availableBytes is not null
                    ? $"{detail} (required={requiredBytes.Value}, available={availableBytes.Value})"
                    : detail,
            });
}

public readonly record struct GptUsableBounds(
    long DiskSizeBytes,
    int LogicalSectorSize,
    int PhysicalSectorSize,
    long FirstUsableByte,
    long LastUsableByteExclusive,
    long FirstAlignedOffsetBytes,
    long LastAlignedEndExclusiveBytes);

public enum PlannedPartitionRole
{
    Esp,
    Msr,
    Windows,
    WinRe,
    UsbBootFat32,
    UsbData
}

public sealed record PlannedPartition
{
    public required PlannedPartitionRole Role { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }

    public Guid? TypeGuid { get; init; }

    public required string FileSystem { get; init; }

    public long? GptAttributes { get; init; }

    public ByteRange Range => new(OffsetBytes, LengthBytes);
}

public sealed record WindowsSpaceBudgetRequest
{
    public required long ExpandedSizeUpperBoundBytes { get; init; }

    public required long SourceUsedBytes { get; init; }

    public long ExtraExpansionAllowanceBytes { get; init; }

    public long RequestedRuntimeMarginBytes { get; init; } = LayoutConstants.WindowsMinRuntimeMarginBytes;

    public long MinimumOsPartitionBytes { get; init; } = LayoutConstants.DefaultMinimumOsPartitionBytes;
}

public sealed record ReusedEspRequest
{
    public required int LogicalSectorSize { get; init; }

    public required int ClusterSizeBytes { get; init; }

    public required long AvailableFreeBytes { get; init; }

    public required bool IsFileSystemHealthy { get; init; }

    public required IReadOnlyList<long> IncomingBootFileSizes { get; init; }

    public long BcdAndLogReserveBytes { get; init; } = LayoutConstants.DefaultBcdAndLogReserveBytes;

    public long SafetyMarginBytes { get; init; } = LayoutConstants.ReusedEspMinFreeMarginBytes;
}

public sealed record ReusedEspEvaluation
{
    public required long BootFilesClusterBytes { get; init; }

    public required long BcdAndLogClusterBytes { get; init; }

    public required long SafetyMarginBytes { get; init; }

    public required long RequiredFreeBytes { get; init; }

    public required long AvailableFreeBytes { get; init; }
}

public enum ModeAEspAction
{
    ReuseExisting,
    CreateInUnallocated
}

public sealed record ModeAEspOption
{
    private ModeAEspOption(
        ModeAEspAction action,
        ByteRange candidateRange,
        ReusedEspRequest? reuseRequest)
    {
        Action = action;
        CandidateRange = candidateRange;
        ReuseRequest = reuseRequest;
    }

    public ModeAEspAction Action { get; }

    public ByteRange CandidateRange { get; }

    public ReusedEspRequest? ReuseRequest { get; }

    public static ModeAEspOption ReuseExisting(ByteRange existingEspRange, ReusedEspRequest reuseRequest)
    {
        ArgumentNullException.ThrowIfNull(reuseRequest);
        return new ModeAEspOption(ModeAEspAction.ReuseExisting, existingEspRange, reuseRequest);
    }

    public static ModeAEspOption CreateInUnallocated(ByteRange confirmedUnallocatedRange) =>
        new(ModeAEspAction.CreateInUnallocated, confirmedUnallocatedRange, null);
}

public sealed record ModeALayoutRequest
{
    public required long DiskSizeBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int PhysicalSectorSize { get; init; }

    public required IReadOnlyList<ByteRange> ExistingPartitionRanges { get; init; }

    public required ByteRange TargetWindowsRange { get; init; }

    public required WindowsSpaceBudgetRequest WindowsBudget { get; init; }

    public required ModeAEspOption EspOption { get; init; }
}

public sealed record ModeALayoutPlan
{
    public required GptUsableBounds UsableBounds { get; init; }

    public required ByteRange WindowsRange { get; init; }

    public required long RequiredWindowsBytes { get; init; }

    public required ByteRange EspRange { get; init; }

    public required bool CreatesNewEsp { get; init; }

    public ReusedEspEvaluation? ReusedEspEvaluation { get; init; }
}

public enum WindowsPartitionSizingPolicy
{
    UseRemainingSpace,
    MatchSourceSize
}

public sealed record ModeBLayoutRequest
{
    public required long DiskSizeBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int PhysicalSectorSize { get; init; }

    public required WindowsSpaceBudgetRequest WindowsBudget { get; init; }

    /// <summary>待恢复的 WinRE 内容大小（字节）；为 null 或 0 时不创建恢复分区（§5.4）。</summary>
    public long? WinReContentSizeBytes { get; init; }

    public long WinReFreeMarginBytes { get; init; } = LayoutConstants.WinReMinFreeMarginBytes;

    public WindowsPartitionSizingPolicy SizingPolicy { get; init; } = WindowsPartitionSizingPolicy.UseRemainingSpace;

    public long? SourceWindowsPartitionLengthBytes { get; init; }
}

public sealed record ModeBLayoutPlan
{
    public required GptUsableBounds UsableBounds { get; init; }

    public required long RequiredWindowsBytes { get; init; }

    public required IReadOnlyList<PlannedPartition> Partitions { get; init; }

    public required long TrailingUnallocatedBytes { get; init; }
}

public enum UsbDataFileSystem
{
    None,
    Ntfs,
    ExFat
}

public sealed record UsbMediaLayoutRequest
{
    public required long DiskSizeBytes { get; init; }

    public required int LogicalSectorSize { get; init; }

    public required int PhysicalSectorSize { get; init; }

    public required int Fat32ClusterSizeBytes { get; init; }

    public required IReadOnlyList<long> PayloadFileSizes { get; init; }

    public long BootSafetyMarginBytes { get; init; } = LayoutConstants.UsbBootMinSafetyMarginBytes;

    public UsbDataFileSystem DataPartitionFileSystem { get; init; } = UsbDataFileSystem.None;
}

public readonly record struct UsbPlannedPartition(
    PlannedPartitionRole Role,
    long OffsetBytes,
    long LengthBytes,
    string FileSystem)
{
    public long EndByteExclusive => checked(OffsetBytes + LengthBytes);
}

public sealed record UsbMediaLayoutPlan
{
    public required UsbPlannedPartition BootPartition { get; init; }

    public UsbPlannedPartition? DataPartition { get; init; }

    public required long PayloadClusterOccupiedBytes { get; init; }
}
