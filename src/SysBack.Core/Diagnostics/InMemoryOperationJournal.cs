using SysBack.Core.Planning;

namespace SysBack.Core.Diagnostics;

/// <summary>
/// 内存操作记录器（§5.7、§6.3），用于在无可用落盘位置或只读演练时保存结构化步骤意图与结果。
/// 严格执行“步骤意图必须先于步骤结果”不变量。
/// </summary>
public sealed class InMemoryOperationJournal : IOperationJournal
{
    private readonly Lock _sync = new();
    private readonly List<OperationJournalEntry> _entries = [];
    private readonly HashSet<(Guid OperationId, int StepOrder, string StepKey)> _recordedIntents = [];
    private readonly RedactionContext? _redactionContext;

    public InMemoryOperationJournal(RedactionContext? redactionContext = null)
    {
        _redactionContext = redactionContext;
    }

    public string? Location => null;

    public Task WriteIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIntentEntry(entry);

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            _recordedIntents.Add((sanitized.OperationId, sanitized.StepOrder!.Value, sanitized.StepKey!));
            _entries.Add(sanitized);
        }

        return Task.CompletedTask;
    }

    public Task WriteResultAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateResultEntry(entry);

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            var key = (sanitized.OperationId, sanitized.StepOrder!.Value, sanitized.StepKey!);
            if (!_recordedIntents.Contains(key))
            {
                throw new InvalidOperationException(
                    $"Cannot record StepResult for step {sanitized.StepOrder} ('{sanitized.StepKey}') before its StepIntent has been recorded.");
            }

            _entries.Add(sanitized);
        }

        return Task.CompletedTask;
    }

    public Task WriteEventAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind is JournalEntryKind.StepIntent or JournalEntryKind.StepResult)
        {
            throw new ArgumentException("StepIntent and StepResult must use WriteIntentAsync and WriteResultAsync.", nameof(entry));
        }

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            _entries.Add(sanitized);
        }

        return Task.CompletedTask;
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public IReadOnlyList<OperationJournalEntry> GetEntriesSnapshot()
    {
        lock (_sync)
        {
            return _entries.ToArray();
        }
    }

    internal static void ValidateIntentEntry(OperationJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != JournalEntryKind.StepIntent)
        {
            throw new ArgumentException("WriteIntentAsync requires JournalEntryKind.StepIntent.", nameof(entry));
        }

        if (entry.StepOrder is null or <= 0 || string.IsNullOrWhiteSpace(entry.StepKey))
        {
            throw new ArgumentException("StepIntent requires a positive StepOrder and non-empty StepKey.", nameof(entry));
        }
    }

    internal static void ValidateResultEntry(OperationJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != JournalEntryKind.StepResult)
        {
            throw new ArgumentException("WriteResultAsync requires JournalEntryKind.StepResult.", nameof(entry));
        }

        if (entry.StepOrder is null or <= 0 || string.IsNullOrWhiteSpace(entry.StepKey))
        {
            throw new ArgumentException("StepResult requires a positive StepOrder and non-empty StepKey.", nameof(entry));
        }
    }
}

public sealed record InterruptedOperationSummary
{
    public required Guid OperationId { get; init; }

    public required OperationKind TaskKind { get; init; }

    public required OperationPhase LastPhase { get; init; }

    public required bool WasInterruptedMidStep { get; init; }

    public int? InFlightStepOrder { get; init; }

    public string? InFlightStepKey { get; init; }

    public required int CompletedStepCount { get; init; }

    public SysBackError? LastError { get; init; }
}

/// <summary>分析崩溃或断电后残留的操作记录，定位未完成步骤及可能已被改写的阶段（§5.7）。</summary>
public static class OperationJournalRecoveryAnalyzer
{
    public static InterruptedOperationSummary? AnalyzeInterrupted(IReadOnlyList<OperationJournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return null;
        }

        OperationJournalEntry last = entries[^1];
        Guid targetOpId = last.OperationId;
        List<OperationJournalEntry> opEntries = entries.Where(e => e.OperationId == targetOpId).ToList();

        bool cleanlyFinished = opEntries.Any(e =>
            e.Kind == JournalEntryKind.OperationCompleted
            && e.Phase is OperationPhase.Completed or OperationPhase.AwaitingFirstBoot or OperationPhase.FilesReadBack);
        if (cleanlyFinished)
        {
            return null;
        }

        bool anyWriteIntent = opEntries.Any(e => e.Kind == JournalEntryKind.StepIntent || e.Phase == OperationPhase.WriteStarted);
        bool preWriteCanceled = !anyWriteIntent && opEntries.Any(e => e.Phase == OperationPhase.Canceled);
        if (preWriteCanceled)
        {
            return null;
        }

        var openSteps = new Dictionary<(int Order, string Key), OperationJournalEntry>();
        int completedCount = 0;
        SysBackError? lastError = null;

        foreach (OperationJournalEntry entry in opEntries)
        {
            if (entry.Error is not null)
            {
                lastError = entry.Error;
            }

            if (entry.Kind == JournalEntryKind.StepIntent && entry.StepOrder is int order && entry.StepKey is string key)
            {
                openSteps[(order, key)] = entry;
            }
            else if (entry.Kind == JournalEntryKind.StepResult && entry.StepOrder is int resOrder && entry.StepKey is string resKey)
            {
                if (openSteps.Remove((resOrder, resKey)))
                {
                    completedCount++;
                }
            }
        }

        OperationJournalEntry? inFlight = openSteps.Values
            .OrderByDescending(e => e.StepOrder)
            .FirstOrDefault();

        OperationJournalEntry latestOpEntry = opEntries[^1];
        return new InterruptedOperationSummary
        {
            OperationId = targetOpId,
            TaskKind = latestOpEntry.TaskKind,
            LastPhase = latestOpEntry.Phase,
            WasInterruptedMidStep = inFlight is not null,
            InFlightStepOrder = inFlight?.StepOrder,
            InFlightStepKey = inFlight?.StepKey,
            CompletedStepCount = completedCount,
            LastError = lastError,
        };
    }
}
