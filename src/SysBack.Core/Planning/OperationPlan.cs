namespace SysBack.Core.Planning;

/// <summary>操作任务类型（§5.7）。</summary>
public enum OperationKind
{
    BackupOnline,
    BackupOffline,
    RestoreModeA,
    RestoreModeB,
    UsbMedia,
    BootRepair
}

public enum PlanTargetKind
{
    Disk,
    Partition,
    Volume
}

/// <summary>以目标磁盘起点为基准的字节区间，半开区间 [StartByte, StartByte + LengthBytes)。</summary>
public readonly record struct ByteRange(long StartByte, long LengthBytes)
{
    public long EndByteExclusive => checked(StartByte + LengthBytes);
}

/// <summary>写入步骤的目标标识；不能仅靠盘号认定对象。</summary>
public sealed record PlanTarget
{
    public required PlanTargetKind Kind { get; init; }

    /// <summary>运行时盘号，仅作定位提示，不能单独作为身份。</summary>
    public required int DiskNumber { get; init; }

    public string? DiskUniqueId { get; init; }

    public Guid? DiskGuid { get; init; }

    public Guid? PartitionGuid { get; init; }

    public int? PartitionNumber { get; init; }

    public Guid? VolumeGuid { get; init; }

    /// <summary>计划中新建、执行开始时尚不存在的对象。</summary>
    public bool IsNew { get; init; }
}

/// <summary>执行某一步前必须重新读取并比对的前置条件。</summary>
public sealed record StepPrecondition
{
    /// <summary>稳定的英文前置条件键（例如 disk-identity、volume-not-in-use）。</summary>
    public required string Key { get; init; }

    /// <summary>规范化的期望值，由计划生成者与执行器共同约定。</summary>
    public required string ExpectedValue { get; init; }
}

/// <summary>有序写入步骤（§7）。</summary>
public sealed record PlanStep
{
    /// <summary>从 1 开始的有序步骤号。</summary>
    public required int Order { get; init; }

    /// <summary>稳定的英文步骤标识（例如 clear-disk、create-partition、format-volume、apply-image）。</summary>
    public required string StepKey { get; init; }

    public required PlanTarget Target { get; init; }

    /// <summary>本步可能写入的字节区间，以目标磁盘起点为基准。</summary>
    public required ByteRange WriteRange { get; init; }

    public required IReadOnlyList<StepPrecondition> Preconditions { get; init; }
}

/// <summary>计划写入范围之外必须保持不变的区间（备份卷、启动介质、日志、临时文件等）。</summary>
public sealed record ProtectedRange
{
    /// <summary>稳定的英文原因标识（例如 backup-volume、boot-media、journal、temporary）。</summary>
    public required string Reason { get; init; }

    public required int DiskNumber { get; init; }

    public required ByteRange Range { get; init; }
}

/// <summary>
/// 操作计划（§7）：由纯函数生成，包含有序写入步骤、受保护范围与布局/计划摘要。
/// 相同设备输入必须得到相同的计划。
/// </summary>
public sealed record OperationPlan
{
    public required Guid PlanId { get; init; }

    public required OperationKind Kind { get; init; }

    /// <summary>有序写入步骤，Order 从 1 递增。</summary>
    public required IReadOnlyList<PlanStep> Steps { get; init; }

    public required IReadOnlyList<ProtectedRange> ProtectedRanges { get; init; }

    /// <summary>目标初始布局摘要（SHA-256 十六进制），由纯函数计算。</summary>
    public required string InitialLayoutDigest { get; init; }

    /// <summary>计划摘要（SHA-256 十六进制），由纯函数计算。</summary>
    public required string PlanDigest { get; init; }
}
