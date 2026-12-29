using SysBack.Core.Devices;
using SysBack.Core.Planning;

namespace SysBack.Windows.Storage;

/// <summary>单步 WMI 存储操作返回结果（含标准返回码与可选扩展错误描述）。</summary>
public sealed record StorageProviderCallResult(
    uint ReturnValue,
    string? ExtendedStatusDescription = null,
    int? ExtendedErrorCode = null)
{
    public bool IsSuccess => ReturnValue == 0 && string.IsNullOrWhiteSpace(ExtendedStatusDescription) && ExtendedErrorCode is null;

    public static StorageProviderCallResult Ok() => new(0);
}

/// <summary>Win32 独立读取的磁盘分区表快照（不依赖 WMI 缓存，用于每步后交叉核对，§5.6 第 1、4 项）。</summary>
public sealed record Win32DiskLayoutObservation(
    PartitionStyle PartitionStyle,
    Guid? GptDiskGuid,
    uint? MbrSignature,
    IReadOnlyList<Win32PartitionObservation> Partitions);

public sealed record Win32PartitionObservation(
    int PartitionNumber,
    long OffsetBytes,
    long LengthBytes,
    Guid? GptTypeGuid,
    Guid? GptUniqueGuid,
    ulong GptAttributes,
    byte? MbrType,
    bool MbrBootIndicator);

/// <summary>存储执行会话上下文提供者：供执行器复核当前界面确认时的基准快照与来源身份。</summary>
public interface IStorageConfirmationContextProvider
{
    (DeviceSnapshot BaselineSnapshot, ConfirmedSourceIdentity CurrentSourceIdentity) GetActiveContext();
}

/// <summary>基于委托的确认上下文提供者。</summary>
public sealed class DelegateStorageConfirmationContextProvider(
    Func<(DeviceSnapshot BaselineSnapshot, ConfirmedSourceIdentity CurrentSourceIdentity)> provider)
    : IStorageConfirmationContextProvider
{
    public (DeviceSnapshot BaselineSnapshot, ConfirmedSourceIdentity CurrentSourceIdentity) GetActiveContext() =>
        provider();
}

/// <summary>存储执行器完成后的绑定结果摘要（供 T32 / T42 读取新建或格式化后的分区与卷 GUID）。</summary>
public sealed record StorageExecutionSummary
{
    public required Guid OperationId { get; init; }

    public required OperationKind Kind { get; init; }

    public required int TargetDiskNumber { get; init; }

    public Guid? BoundGptDiskGuid { get; init; }

    public uint? BoundMbrSignature { get; init; }

    /// <summary>按计划步骤写入区间起始偏移记录的已绑定分区（偏移字节 -> 分区 GUID / 卷 GUID 路径）。</summary>
    public required IReadOnlyDictionary<long, BoundTargetPartition> BoundPartitionsByOffset { get; init; }
}

public sealed record BoundTargetPartition(
    long OffsetBytes,
    long LengthBytes,
    int PartitionNumber,
    Guid? PartitionGuid,
    Guid? VolumeGuid,
    string? VolumeGuidPath,
    string? FileSystem);

/// <summary>
/// 底层 Storage WMI + Win32 布局复核后端抽象（PLAN.md §5.6、S3 §4.1）。
/// 单元测试使用模拟实现逐项注入故障；生产环境由 <see cref="WmiWin32StorageExecutionBackend"/> 实现。
/// </summary>
public interface IStorageExecutionBackend
{
    Task<DeviceSnapshot> EnumerateLiveDevicesAsync(CancellationToken cancellationToken = default);

    Win32DiskLayoutObservation QueryWin32DiskLayout(int diskNumber);

    /// <summary>
    /// 使用 <c>FSCTL_LOCK_VOLUME</c> 探测目标卷是否可独占打开，探测后立即释放锁句柄，交由 Storage WMI 执行（§5.6 第 3 项）。
    /// </summary>
    bool TryProbeVolumeExclusiveAccess(string volumeGuidPath, out int win32Error);

    /// <summary>独立核对指定卷是否仍处于 BitLocker 加密或锁定状态（包含 WMI <c>Win32_EncryptableVolume</c> 与引导扇区 <c>-FVE-FS-</c> 签名）。</summary>
    bool IsVolumeBitLockerEncryptedOrLocked(string volumeGuidPath);

    StorageProviderCallResult ClearDisk(int diskNumber, string? expectedUniqueId);

    StorageProviderCallResult InitializeDisk(int diskNumber, string? expectedUniqueId, PartitionStyle targetStyle);

    StorageProviderCallResult DeletePartition(int diskNumber, long offsetBytes, long lengthBytes, Guid? expectedPartitionGuid);

    StorageProviderCallResult CreateGptPartition(
        int diskNumber,
        string? expectedUniqueId,
        long offsetBytes,
        long sizeBytes,
        uint alignmentBytes,
        Guid gptTypeGuid);

    StorageProviderCallResult CreateMbrPartition(
        int diskNumber,
        string? expectedUniqueId,
        long offsetBytes,
        long sizeBytes,
        uint alignmentBytes,
        ushort mbrType,
        bool isActive);

    /// <summary>通过 <c>MSFT_PartitionToVolume</c> 关联按刚创建或既有的分区区间格式化卷（<c>Force = false</c>）。</summary>
    StorageProviderCallResult FormatPartitionVolume(
        int diskNumber,
        long partitionOffsetBytes,
        long partitionLengthBytes,
        Guid? expectedPartitionGuid,
        string fileSystem,
        string label);

    /// <summary>通过 Win32 <c>IOCTL_DISK_SET_DRIVE_LAYOUT_EX</c> 设置并回读 GPT 分区属性（例如 WinRE <c>0x8000000000000001</c>，S3 §4.1 第 6 项）。</summary>
    ulong SetAndVerifyGptPartitionAttributes(int diskNumber, Guid partitionUniqueGuid, ulong gptAttributes);
}
