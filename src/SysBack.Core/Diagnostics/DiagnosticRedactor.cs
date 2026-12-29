using System.Text.RegularExpressions;
using SysBack.Core.Devices;

namespace SysBack.Core.Diagnostics;

/// <summary>已知需要在诊断文本中额外抹除的上下文敏感词集合（序列号、卷标、用户名、主机名）。</summary>
public sealed record RedactionContext
{
    public IReadOnlyList<string> SensitiveTokens { get; init; } = [];

    public static RedactionContext FromDeviceSnapshot(
        DeviceSnapshot? snapshot,
        string? userName = null,
        string? hostName = null,
        IEnumerable<string>? extraSecrets = null)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddToken(string? candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                string trimmed = candidate.Trim();
                if (trimmed.Length >= 2)
                {
                    tokens.Add(trimmed);
                }
            }
        }

        AddToken(userName);
        AddToken(hostName);

        if (snapshot is not null)
        {
            foreach (DiskInfo disk in snapshot.Disks)
            {
                AddToken(disk.UniqueId);
                AddToken(disk.DeviceInstanceId);
                AddToken(disk.Model);

                foreach (PartitionInfo part in disk.Partitions)
                {
                    AddToken(part.Name);
                }
            }

            foreach (VolumeInfo vol in snapshot.Volumes)
            {
                AddToken(vol.Label);
                foreach (string mp in vol.MountPoints)
                {
                    if (mp.Length > 3)
                    {
                        AddToken(mp);
                    }
                }
            }
        }

        if (extraSecrets is not null)
        {
            foreach (string secret in extraSecrets)
            {
                AddToken(secret);
            }
        }

        // Replace longer tokens first to avoid partial substring residue
        List<string> ordered = tokens.OrderByDescending(t => t.Length).ToList();
        return new RedactionContext { SensitiveTokens = ordered };
    }
}

/// <summary>
/// 诊断与日志文本脱敏器（PLAN.md §6.5、§9.3；TASKS.md T14）。
/// 去除 BitLocker 恢复密钥、密码凭据、GUID、本地/网络路径、用户名、主机名、卷标与硬件序列号。
/// </summary>
public static partial class DiagnosticRedactor
{
    [GeneratedRegex(@"\b(?:\d{6}[-\s]){7}\d{6}\b|\b\d{48}\b", RegexOptions.CultureInvariant)]
    private static partial Regex BitLockerRecoveryKeyRegex();

    [GeneratedRegex(@"(?i)\b(password|passphrase|pwd|secret|recovery[_-]?key|pin|token|key)\s*([=:])\s*([^\s,;""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"\{?[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}?", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"(?:\\\\\?\\[^\s""'<>|]+|\\\\\.\\[^\s""'<>|]+|\\\\[A-Za-z0-9._-]+\\[^\s""'<>|]+|\\(?:Device|DosDevices|GLOBALROOT)\\[^\s""'<>|]+|[A-Za-z]:\\[^\s""'<>|]*)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();

    public static string? Redact(string? input, RedactionContext? context = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        string text = input;
        text = BitLockerRecoveryKeyRegex().Replace(text, "<redacted-recovery-key>");
        text = SecretKeyValueRegex().Replace(text, "$1$2<redacted-secret>");
        text = WindowsPathRegex().Replace(text, "<redacted-path>");
        text = GuidRegex().Replace(text, "<redacted-guid>");

        if (context is not null)
        {
            foreach (string token in context.SensitiveTokens)
            {
                text = ReplaceIgnoreCase(text, token, "<redacted>");
            }
        }

        return text;
    }

    public static OperationJournalEntry SanitizeEntry(OperationJournalEntry entry, RedactionContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        SysBackError? sanitizedError = entry.Error is null
            ? null
            : entry.Error with
            {
                Detail = Redact(entry.Error.Detail, context),
                Advice = Redact(entry.Error.Advice, context),
            };

        return entry with
        {
            Message = Redact(entry.Message, context),
            Error = sanitizedError,
        };
    }

    private static string ReplaceIgnoreCase(string source, string oldValue, string newValue)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(oldValue))
        {
            return source;
        }

        int index = source.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return source;
        }

        return Regex.Replace(
            source,
            Regex.Escape(oldValue),
            newValue,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
