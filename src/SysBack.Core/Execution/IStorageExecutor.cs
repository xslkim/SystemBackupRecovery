using SysBack.Core.Planning;

namespace SysBack.Core.Execution;

/// <summary>
/// 存储执行器（§5.6）：只接收已确认的计划，逐步复核前置条件并执行。
/// 计划与确认不匹配、前置条件不满足或执行失败时抛出 <see cref="SysBack.Core.Diagnostics.SysBackException"/>。
/// </summary>
public interface IStorageExecutor
{
    Task ExecuteAsync(
        OperationPlan plan,
        Confirmation confirmation,
        IProgress<StorageExecutionProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public enum StorageStepState
{
    Starting,
    Revalidating,
    Executing,
    Completed,
    Failed
}

public sealed record StorageExecutionProgress
{
    public required int StepOrder { get; init; }

    public required string StepKey { get; init; }

    public required StorageStepState State { get; init; }

    /// <summary>当前步骤进度，取值 0..1；无法估算时为 null。</summary>
    public double? Fraction { get; init; }
}
