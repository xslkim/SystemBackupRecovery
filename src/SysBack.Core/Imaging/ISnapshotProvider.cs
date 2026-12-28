using SysBack.Core.Manifest;

namespace SysBack.Core.Imaging;

/// <summary>快照提供者（§3.3 第 4、6 项）：创建快照并返回设备路径。</summary>
public interface ISnapshotProvider
{
    Task<ISnapshot> CreateSnapshotAsync(
        SnapshotRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 单个卷的 VSS 快照会话。CompleteAsync 报告成功（BackupComplete）并等待异步操作、检查写入器；
/// DisposeAsync 按 VSS 协议收尾（未完成时按阶段中止）并只释放本次创建的快照和句柄。
/// </summary>
public interface ISnapshot : IAsyncDisposable
{
    /// <summary>VSS 返回的快照设备根路径（\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\）。</summary>
    string DevicePath { get; }

    Guid SnapshotId { get; }

    DateTimeOffset CreatedUtc { get; }

    /// <summary>
    /// 报告成功结束（BackupComplete），等待异步操作结束并检查写入器状态；
    /// 写入器失败时抛出 <see cref="SysBack.Core.Diagnostics.SysBackException"/>（VssFailed）。
    /// 返回最终写入器状态，供清单 capture.vssWriters 记录。
    /// </summary>
    Task<IReadOnlyList<VssWriterStatus>> CompleteAsync(CancellationToken cancellationToken = default);
}

public sealed record SnapshotRequest
{
    /// <summary>要创建快照的卷路径（例如 \\?\Volume{guid}\ 或盘符根）。</summary>
    public required string VolumePath { get; init; }
}
