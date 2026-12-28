using SysBack.Core.Planning;

namespace SysBack.Core.Diagnostics;

public enum JournalEntryKind
{
    OperationStarted,
    StepIntent,
    StepResult,
    PhaseChanged,
    OperationCompleted,
    Error
}

public sealed record OperationJournalEntry
{
    public required Guid OperationId { get; init; }

    public required OperationKind TaskKind { get; init; }

    public required DateTimeOffset TimestampUtc { get; init; }

    public required JournalEntryKind Kind { get; init; }

    public required OperationPhase Phase { get; init; }

    public int? StepOrder { get; init; }

    public string? StepKey { get; init; }

    public string? Message { get; init; }

    public SysBackError? Error { get; init; }
}

/// <summary>
/// 操作记录（§5.7）：每步先记意图再记结果，写入位置必须在计划写入范围之外；
/// 日志位置不可写时由实现降级为内存与屏幕（§6.3）。
/// </summary>
public interface IOperationJournal
{
    /// <summary>日志写入位置；内存降级时为 null。写入位置必须在计划写入范围之外。</summary>
    string? Location { get; }

    /// <summary>写入步骤意图；必须在执行该步骤之前调用并落盘。</summary>
    Task WriteIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default);

    /// <summary>写入步骤结果。</summary>
    Task WriteResultAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default);

    /// <summary>写入操作级事件（开始、阶段变化、完成、错误）。</summary>
    Task WriteEventAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default);

    Task FlushAsync(CancellationToken cancellationToken = default);
}
