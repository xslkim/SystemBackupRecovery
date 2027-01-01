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
    UnknownOrAmbiguous,
    /// <summary>已在 64 位 UEFI WinPE 启动阶段唯一校验过救援启动介质，后续用户已将其安全拔出（WinPE 在内存 X: 中独立运行）。</summary>
    DetachedAfterRamdiskBoot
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
        bool isUefiBoot,
        string? bootDiskUniqueId = null,
        string? bootDiskDeviceInstanceId = null,
        string? bootMediaId = null,
        IReadOnlyList<int>? additionalProtectedRescueDiskNumbers = null)
    {
        Kind = kind;
        BootDiskNumber = bootDiskNumber;
        OpticalVolumeGuid = opticalVolumeGuid;
        DiagnosticReason = diagnosticReason;
        IsWinPeX64 = isWinPeX64;
        IsUefiBoot = isUefiBoot;
        BootDiskUniqueId = string.IsNullOrWhiteSpace(bootDiskUniqueId) ? null : bootDiskUniqueId.Trim();
        BootDiskDeviceInstanceId = string.IsNullOrWhiteSpace(bootDiskDeviceInstanceId) ? null : bootDiskDeviceInstanceId.Trim();
        BootMediaId = string.IsNullOrWhiteSpace(bootMediaId) ? null : bootMediaId.Trim();
        AdditionalProtectedRescueDiskNumbers = additionalProtectedRescueDiskNumbers is { Count: > 0 }
            ? additionalProtectedRescueDiskNumbers.Distinct().OrderBy(n => n).ToArray()
            : [];
    }

    public BootSourceKind Kind { get; }

    public int? BootDiskNumber { get; }

    public Guid? OpticalVolumeGuid { get; }

    public string? DiagnosticReason { get; }

    public bool IsWinPeX64 { get; init; } = true;

    public bool IsUefiBoot { get; init; } = true;

    /// <summary>启动时已校验救援物理盘的硬件唯一标识（用于拔插 U 盘后防盘号复用误判）。</summary>
    public string? BootDiskUniqueId { get; }

    /// <summary>启动时已校验救援物理盘的设备实例路径（用于拔插 U 盘后动态跟踪）。</summary>
    public string? BootDiskDeviceInstanceId { get; }

    /// <summary>救援介质 <c>SysBack\media-marker.json</c> 中的唯一介质 ID。</summary>
    public string? BootMediaId { get; }

    /// <summary>当前在位且携带有效救援介质标记的其他物理盘号列表（一律受整盘保护）。</summary>
    public IReadOnlyList<int> AdditionalProtectedRescueDiskNumbers { get; }

    public bool IsDiskProtectedBootMedia(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);

        if (AdditionalProtectedRescueDiskNumbers.Contains(disk.DiskNumber))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(BootDiskUniqueId) &&
            !string.IsNullOrWhiteSpace(disk.UniqueId) &&
            string.Equals(disk.UniqueId.Trim(), BootDiskUniqueId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(BootDiskDeviceInstanceId) &&
            !string.IsNullOrWhiteSpace(disk.DeviceInstanceId) &&
            string.Equals(disk.DeviceInstanceId.Trim(), BootDiskDeviceInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Kind == BootSourceKind.PhysicalDisk && BootDiskNumber == disk.DiskNumber)
        {
            return true;
        }

        return false;
    }

    public bool IsDiskNumberProtectedBootMedia(int diskNumber) =>
        (Kind == BootSourceKind.PhysicalDisk && BootDiskNumber == diskNumber) ||
        AdditionalProtectedRescueDiskNumbers.Contains(diskNumber);

    public static BootSourceResolution UniquePhysicalDisk(
        int bootDiskNumber,
        bool isWinPeX64 = true,
        bool isUefiBoot = true,
        string? bootDiskUniqueId = null,
        string? bootDiskDeviceInstanceId = null,
        string? bootMediaId = null,
        IReadOnlyList<int>? additionalProtectedRescueDiskNumbers = null) =>
        new(
            BootSourceKind.PhysicalDisk,
            bootDiskNumber,
            null,
            null,
            isWinPeX64,
            isUefiBoot,
            bootDiskUniqueId,
            bootDiskDeviceInstanceId,
            bootMediaId,
            additionalProtectedRescueDiskNumbers);

    public static BootSourceResolution UniqueOpticalDrive(
        Guid opticalVolumeGuid,
        bool isWinPeX64 = true,
        bool isUefiBoot = true,
        string? bootMediaId = null,
        IReadOnlyList<int>? additionalProtectedRescueDiskNumbers = null) =>
        new(
            BootSourceKind.OpticalDrive,
            null,
            opticalVolumeGuid,
            null,
            isWinPeX64,
            isUefiBoot,
            bootMediaId: bootMediaId,
            additionalProtectedRescueDiskNumbers: additionalProtectedRescueDiskNumbers);

    public static BootSourceResolution DetachedAfterRamdiskBoot(
        string? bootDiskUniqueId = null,
        string? bootDiskDeviceInstanceId = null,
        string? bootMediaId = null,
        IReadOnlyList<int>? additionalProtectedRescueDiskNumbers = null,
        bool isWinPeX64 = true,
        bool isUefiBoot = true) =>
        new(
            BootSourceKind.DetachedAfterRamdiskBoot,
            null,
            null,
            "Startup-verified rescue media was safely unplugged after WinPE loaded into RAM.",
            isWinPeX64,
            isUefiBoot,
            bootDiskUniqueId,
            bootDiskDeviceInstanceId,
            bootMediaId,
            additionalProtectedRescueDiskNumbers);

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

    public BackupEngineKind BackupEngine { get; init; } = BackupEngineKind.Wim;

    public int? RequiredLogicalSectorSize { get; init; }

    public long? RequiredMinimumWindowsPartitionBytes { get; init; }

    /// <summary>
    /// 目标 Windows 分区的 GPT 唯一 GUID、偏移和长度是否与备份清单记录的原系统分区完全一致（PLAN.md §5.2）。
    /// 一致且未处于 BitLocker 锁定时，即便原分区文件系统已损坏变为 RAW，也允许按模式 A 重新格式化并恢复 Windows，无需清空整盘。
    /// </summary>
    public bool TargetMatchesSourceWindowsPartitionIdentity { get; init; }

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

    public BackupEngineKind BackupEngine { get; init; } = BackupEngineKind.Wim;

    public int? RequiredLogicalSectorSize { get; init; }

    public long? RequiredMinimumWindowsPartitionBytes { get; init; }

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
