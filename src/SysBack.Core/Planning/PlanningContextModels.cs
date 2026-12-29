using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning.Layout;

namespace SysBack.Core.Planning;

public sealed record PlanningEvaluationResult<T>
{
    private PlanningEvaluationResult(bool isSuccess, T? value, SysBackError? error)
    {
        IsSuccess = isSuccess;
        Value = value;
        Error = error;
    }

    public bool IsSuccess { get; }

    public T? Value { get; }

    public SysBackError? Error { get; }

    public static PlanningEvaluationResult<T> Success(T value) => new(true, value, null);

    public static PlanningEvaluationResult<T> Failure(SysBackErrorId id, string detail) =>
        new(
            false,
            default,
            new SysBackError
            {
                Id = id,
                Phase = OperationPhase.Verified,
                Detail = detail,
            });
}

public enum BootSourceKind
{
    PhysicalDisk,
    OpticalDrive,
    UnknownOrAmbiguous
}

/// <summary>当前 WinPE 会话的启动源核实结果（PLAN.md §5.1 第 1 项）。</summary>
public sealed record BootSourceResolution
{
    private BootSourceResolution(
        BootSourceKind kind,
        int? bootDiskNumber,
        Guid? opticalVolumeGuid,
        string? diagnosticReason,
        bool isWinPeX64,
        bool isUefiBoot)
    {
        Kind = kind;
        BootDiskNumber = bootDiskNumber;
        OpticalVolumeGuid = opticalVolumeGuid;
        DiagnosticReason = diagnosticReason;
        IsWinPeX64 = isWinPeX64;
        IsUefiBoot = isUefiBoot;
    }

    public BootSourceKind Kind { get; }

    public int? BootDiskNumber { get; }

    public Guid? OpticalVolumeGuid { get; }

    public string? DiagnosticReason { get; }

    public bool IsWinPeX64 { get; init; } = true;

    public bool IsUefiBoot { get; init; } = true;

    public static BootSourceResolution UniquePhysicalDisk(int bootDiskNumber, bool isWinPeX64 = true, bool isUefiBoot = true) =>
        new(BootSourceKind.PhysicalDisk, bootDiskNumber, null, null, isWinPeX64, isUefiBoot);

    public static BootSourceResolution UniqueOpticalDrive(Guid opticalVolumeGuid, bool isWinPeX64 = true, bool isUefiBoot = true) =>
        new(BootSourceKind.OpticalDrive, null, opticalVolumeGuid, null, isWinPeX64, isUefiBoot);

    public static BootSourceResolution UnknownOrAmbiguous(string reason, bool isWinPeX64 = true, bool isUefiBoot = true) =>
        new(BootSourceKind.UnknownOrAmbiguous, null, null, reason, isWinPeX64, isUefiBoot);
}

/// <summary>全盘扫描到的已识别备份或疑似残留备份位置（§4.4、§5.1）。</summary>
public sealed record DetectedBackupLocation
{
    public required int DiskNumber { get; init; }

    public required ByteRange VolumeRange { get; init; }

    public Guid BackupId { get; init; }

    public bool IsSuspectedResidual { get; init; }
}

public sealed record RestoreModeAPlanRequest
{
    public required DeviceSnapshot Snapshot { get; init; }

    public required BootSourceResolution BootSource { get; init; }

    public required DetectedBackupLocation ActiveBackupLocation { get; init; }

    public required IReadOnlyList<DetectedBackupLocation> AllDetectedBackups { get; init; }

    public required int TargetDiskNumber { get; init; }

    public required Guid TargetWindowsPartitionGuid { get; init; }

    /// <summary>复用现有 ESP 时显式指定其唯一 GUID；当磁盘仅有一个 ESP 且未新建时也可传入。</summary>
    public Guid? TargetEspPartitionGuid { get; init; }

    /// <summary>当磁盘缺少 ESP 时，显式指定已确认的连续未分配区间新建 ESP（§5.2）。</summary>
    public ByteRange? ConfirmedUnallocatedEspRange { get; init; }

    public ReusedEspRequest? ReusedEspRequest { get; init; }

    public required WindowsSpaceBudgetRequest WindowsBudget { get; init; }

    /// <summary>模式 A 写入前用于独立留档现有 ESP 内容的外部可写目标盘与区间（§5.2、§5.7）。</summary>
    public required int EspArchiveDestinationDiskNumber { get; init; }

    public required ByteRange EspArchiveDestinationRange { get; init; }

    public int? JournalDestinationDiskNumber { get; init; }

    public ByteRange? JournalDestinationRange { get; init; }

    public int? TemporaryWorkingDiskNumber { get; init; }

    public ByteRange? TemporaryWorkingRange { get; init; }

    public Guid? DeterministicPlanId { get; init; }
}

public sealed record RestoreModeBPlanRequest
{
    public required DeviceSnapshot Snapshot { get; init; }

    public required BootSourceResolution BootSource { get; init; }

    public required DetectedBackupLocation ActiveBackupLocation { get; init; }

    public required IReadOnlyList<DetectedBackupLocation> AllDetectedBackups { get; init; }

    public required int TargetDiskNumber { get; init; }

    public required WindowsSpaceBudgetRequest WindowsBudget { get; init; }

    public long? WinReContentSizeBytes { get; init; }

    public WindowsPartitionSizingPolicy SizingPolicy { get; init; } = WindowsPartitionSizingPolicy.UseRemainingSpace;

    public long? SourceWindowsPartitionLengthBytes { get; init; }

    /// <summary>模式 B 中用户已逐项勾选确认永久删除的无法解锁/无法识别分区区间列表（§5.1、§10）。</summary>
    public IReadOnlyList<ByteRange> AcknowledgedUninspectedPartitionRanges { get; init; } = [];

    public int? JournalDestinationDiskNumber { get; init; }

    public ByteRange? JournalDestinationRange { get; init; }

    public int? TemporaryWorkingDiskNumber { get; init; }

    public ByteRange? TemporaryWorkingRange { get; init; }

    public Guid? DeterministicPlanId { get; init; }
}

public sealed record UsbMediaPlanRequest
{
    public required DeviceSnapshot Snapshot { get; init; }

    public required int CandidateUsbDiskNumber { get; init; }

    public required IReadOnlyList<int> RunningProgramDiskNumbers { get; init; }

    public required IReadOnlyList<int> TemporaryWorkingDiskNumbers { get; init; }

    public required IReadOnlyList<int> PayloadSourceDiskNumbers { get; init; }

    public required IReadOnlyList<DetectedBackupLocation> AllDetectedBackups { get; init; }

    public required UsbMediaLayoutRequest LayoutRequest { get; init; }

    public Guid? DeterministicPlanId { get; init; }
}

public sealed record BootRepairPlanRequest
{
    public required DeviceSnapshot Snapshot { get; init; }

    public required BootSourceResolution BootSource { get; init; }

    public required int TargetDiskNumber { get; init; }

    public required Guid TargetWindowsPartitionGuid { get; init; }

    public required Guid TargetEspPartitionGuid { get; init; }

    public required ReusedEspRequest ReusedEspRequest { get; init; }

    public required int EspArchiveDestinationDiskNumber { get; init; }

    public required ByteRange EspArchiveDestinationRange { get; init; }

    public IReadOnlyList<DetectedBackupLocation> AllDetectedBackups { get; init; } = [];

    public Guid? DeterministicPlanId { get; init; }
}

public sealed record RecommendedModeAMatch
{
    public required int TargetDiskNumber { get; init; }

    public required Guid WindowsPartitionGuid { get; init; }

    public required Guid EspPartitionGuid { get; init; }
}
