using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;

namespace SysBack.Windows.Diagnostics;

/// <summary>
/// 文件持久化与内存降级双模操作记录器（PLAN.md §5.7、§6.3、§6.5；TASKS.md T14）。
/// 1. 写入前强制核对日志卷不在计划写入范围内；
/// 2. 每步意图（StepIntent）必须先于步骤结果，且在返回前执行 OS 级刷盘（Flush(flushToDisk: true)）；
/// 3. 目标目录不可写或运行期介质掉线时，自动降级为内存与屏幕提示缓冲。
/// </summary>
public sealed class FileBackedOperationJournal : IOperationJournal, IDisposable
{
    private const string DefaultDegradedNotice = "当前无法写入日志文件，操作记录已自动转为内存并在屏幕保留；退出前请先查看或另存诊断信息。";

    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _sync = new();
    private readonly List<OperationJournalEntry> _bufferedEntries = [];
    private readonly HashSet<(Guid OperationId, int StepOrder, string StepKey)> _recordedIntents = [];
    private readonly RedactionContext? _redactionContext;

    private FileStream? _stream;
    private string? _location;
    private bool _isDegraded;
    private string? _degradationNotice;
    private bool _disposed;

    private FileBackedOperationJournal(
        FileStream? stream,
        string? location,
        bool isDegraded,
        string? degradationNotice,
        RedactionContext? redactionContext)
    {
        _stream = stream;
        _location = location;
        _isDegraded = isDegraded;
        _degradationNotice = degradationNotice;
        _redactionContext = redactionContext;
    }

    public string? Location
    {
        get
        {
            lock (_sync)
            {
                return _isDegraded ? null : _location;
            }
        }
    }

    public bool IsDegradedToMemory
    {
        get
        {
            lock (_sync)
            {
                return _isDegraded;
            }
        }
    }

    public string? DegradationScreenNotice
    {
        get
        {
            lock (_sync)
            {
                return _degradationNotice;
            }
        }
    }

    /// <summary>严格创建文件操作日志；若日志卷与计划写入范围冲突则直接抛出 <see cref="SysBackException"/>（SourceConflict）。</summary>
    public static FileBackedOperationJournal Create(
        string journalFilePath,
        OperationPlan? plan,
        IReadOnlyList<VolumeDiskExtent> logVolumeExtents,
        bool isLogVolumeReadOnly,
        RedactionContext? redactionContext = null)
    {
        if (string.IsNullOrWhiteSpace(journalFilePath))
        {
            throw new ArgumentException("Journal file path cannot be empty.", nameof(journalFilePath));
        }

        if (!JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
                plan,
                logVolumeExtents,
                isLogVolumeReadOnly,
                out string? reason))
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.SourceConflict,
                Phase = OperationPhase.Verified,
                Detail = $"Journal path is not safely outside planned write scope ({reason}).",
            });
        }

        string fullPath = Path.GetFullPath(journalFilePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 4096);
        return new FileBackedOperationJournal(
            stream,
            fullPath,
            isDegraded: false,
            degradationNotice: null,
            redactionContext: redactionContext);
    }

    /// <summary>
    /// 尝试在计划范围之外建立文件日志；当卷只读、无可写介质或发生 I/O 权限异常时，
    /// 不触碰目标写入范围并自动降级为内存与屏幕提示（§6.3）。
    /// </summary>
    public static FileBackedOperationJournal CreateWithMemoryFallback(
        string? journalFilePath,
        OperationPlan? plan,
        IReadOnlyList<VolumeDiskExtent>? logVolumeExtents,
        bool isLogVolumeReadOnly,
        RedactionContext? redactionContext = null)
    {
        if (string.IsNullOrWhiteSpace(journalFilePath)
            || logVolumeExtents is null
            || !JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
                plan,
                logVolumeExtents,
                isLogVolumeReadOnly,
                out _))
        {
            return new FileBackedOperationJournal(
                stream: null,
                location: null,
                isDegraded: true,
                degradationNotice: DefaultDegradedNotice,
                redactionContext: redactionContext);
        }

        try
        {
            string fullPath = Path.GetFullPath(journalFilePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 4096);
            return new FileBackedOperationJournal(
                stream,
                fullPath,
                isDegraded: false,
                degradationNotice: null,
                redactionContext: redactionContext);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileBackedOperationJournal(
                stream: null,
                location: null,
                isDegraded: true,
                degradationNotice: DefaultDegradedNotice,
                redactionContext: redactionContext);
        }
    }

    public Task WriteIntentAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIntent(entry);

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _recordedIntents.Add((sanitized.OperationId, sanitized.StepOrder!.Value, sanitized.StepKey!));
            _bufferedEntries.Add(sanitized);
            TryPersistLineAndFlushUnderLock(sanitized, flushToDisk: true);
        }

        return Task.CompletedTask;
    }

    public Task WriteResultAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateResult(entry);

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (sanitized.OperationId, sanitized.StepOrder!.Value, sanitized.StepKey!);
            if (!_recordedIntents.Contains(key))
            {
                throw new InvalidOperationException(
                    $"StepResult for step {sanitized.StepOrder} ('{sanitized.StepKey}') cannot be written before StepIntent.");
            }

            _bufferedEntries.Add(sanitized);
            TryPersistLineAndFlushUnderLock(sanitized, flushToDisk: true);
        }

        return Task.CompletedTask;
    }

    public Task WriteEventAsync(OperationJournalEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind is JournalEntryKind.StepIntent or JournalEntryKind.StepResult)
        {
            throw new ArgumentException("Use WriteIntentAsync or WriteResultAsync for step entries.", nameof(entry));
        }

        OperationJournalEntry sanitized = DiagnosticRedactor.SanitizeEntry(entry, _redactionContext);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _bufferedEntries.Add(sanitized);
            TryPersistLineAndFlushUnderLock(sanitized, flushToDisk: true);
        }

        return Task.CompletedTask;
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_isDegraded && _stream is not null)
            {
                try
                {
                    _stream.Flush(flushToDisk: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    DegradeUnderLock();
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 热插拔场景（例如拔出承载会话日志的救援 U 盘）下主动检查日志载体是否仍在位；
    /// 若已掉线则立即安全释放旧句柄并降级为内存缓冲，避免界面继续展示已失效的日志路径。
    /// </summary>
    public bool CheckBackingMediumOrDegrade()
    {
        lock (_sync)
        {
            if (_disposed || _isDegraded || _stream is null || string.IsNullOrWhiteSpace(_location))
            {
                return false;
            }

            try
            {
                string? root = Path.GetPathRoot(_location);
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    DegradeUnderLock();
                    return true;
                }

                _stream.Flush(flushToDisk: true);
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                DegradeUnderLock();
                return true;
            }
        }
    }

    public IReadOnlyList<OperationJournalEntry> GetBufferedEntries()
    {
        lock (_sync)
        {
            return _bufferedEntries.ToArray();
        }
    }

    /// <summary>读取崩溃或断电后落盘的 JSONL 操作记录，自动跳过末尾可能因断电截断的不完整半行。</summary>
    public static IReadOnlyList<OperationJournalEntry> ReadPersistedEntries(string journalFilePath)
    {
        if (string.IsNullOrWhiteSpace(journalFilePath) || !File.Exists(journalFilePath))
        {
            return [];
        }

        var entries = new List<OperationJournalEntry>();
        using var fs = new FileStream(journalFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Utf8NoBom, detectEncodingFromByteOrderMarks: true);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                OperationJournalEntry? parsed = JsonSerializer.Deserialize<OperationJournalEntry>(line, LineJsonOptions);
                if (parsed is not null)
                {
                    entries.Add(parsed);
                }
            }
            catch (JsonException)
            {
                // If the final line was torn by sudden power loss, ignore trailing partial line only
                if (reader.EndOfStream)
                {
                    break;
                }

                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = "Persisted operation journal contains corrupted JSON record mid-file.",
                });
            }
        }

        return entries;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _stream?.Flush(flushToDisk: true);
            }
            catch
            {
                // Best effort flush on dispose
            }
            finally
            {
                _stream?.Dispose();
                _stream = null;
            }
        }
    }

    private void TryPersistLineAndFlushUnderLock(OperationJournalEntry sanitizedEntry, bool flushToDisk)
    {
        if (_isDegraded || _stream is null)
        {
            return;
        }

        try
        {
            string line = JsonSerializer.Serialize(sanitizedEntry, LineJsonOptions) + "\n";
            byte[] bytes = Utf8NoBom.GetBytes(line);
            _stream.Write(bytes, 0, bytes.Length);
            if (flushToDisk)
            {
                _stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DegradeUnderLock();
        }
    }

    private void DegradeUnderLock()
    {
        _isDegraded = true;
        _location = null;
        _degradationNotice = DefaultDegradedNotice;
        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // Ignore close failure when medium has vanished
        }
        finally
        {
            _stream = null;
        }
    }

    private static void ValidateIntent(OperationJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != JournalEntryKind.StepIntent
            || entry.StepOrder is null or <= 0
            || string.IsNullOrWhiteSpace(entry.StepKey))
        {
            throw new ArgumentException("WriteIntentAsync requires StepIntent with positive StepOrder and non-empty StepKey.", nameof(entry));
        }
    }

    private static void ValidateResult(OperationJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != JournalEntryKind.StepResult
            || entry.StepOrder is null or <= 0
            || string.IsNullOrWhiteSpace(entry.StepKey))
        {
            throw new ArgumentException("WriteResultAsync requires StepResult with positive StepOrder and non-empty StepKey.", nameof(entry));
        }
    }
}
