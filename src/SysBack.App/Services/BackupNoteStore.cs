using System.Text;

namespace SysBack.App.Services;

/// <summary>
/// 在备份总目录（例如 <c>E:\SysBack\.sysback-notes.txt</c>）维护可选用户备注。
/// 备注文件不放入单个备份子目录内，保证每个备份子目录始终只有一对备份文件与说明文件，删除备份后可干净移除空目录。
/// </summary>
public static class BackupNoteStore
{
    private const string NotesFileName = ".sysback-notes.txt";
    private const int MaxNoteLength = 200;

    public static IReadOnlyDictionary<Guid, string> LoadNotes(string catalogRootDirectory)
    {
        var map = new Dictionary<Guid, string>();
        if (string.IsNullOrWhiteSpace(catalogRootDirectory))
        {
            return map;
        }

        try
        {
            string notesPath = Path.Combine(Path.GetFullPath(catalogRootDirectory), NotesFileName);
            if (!File.Exists(notesPath))
            {
                return map;
            }

            FileAttributes attrs = File.GetAttributes(notesPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return map;
            }

            foreach (string rawLine in File.ReadLines(notesPath, Encoding.UTF8))
            {
                int tab = rawLine.IndexOf('\t');
                if (tab <= 0)
                {
                    continue;
                }

                if (Guid.TryParse(rawLine.AsSpan(0, tab), out Guid id))
                {
                    string note = SanitizeNote(rawLine[(tab + 1)..]);
                    if (note.Length > 0)
                    {
                        map[id] = note;
                    }
                }
            }
        }
        catch
        {
            // 只读介质或权限受限时忽略备注读取失败，不影响备份扫描与完整检查。
        }

        return map;
    }

    public static void SaveNote(string catalogRootDirectory, Guid backupId, string? rawNote)
    {
        string clean = SanitizeNote(rawNote);
        if (string.IsNullOrWhiteSpace(catalogRootDirectory) || clean.Length == 0)
        {
            return;
        }

        try
        {
            string fullRoot = Path.GetFullPath(catalogRootDirectory);
            if (!Directory.Exists(fullRoot))
            {
                return;
            }

            var existing = new Dictionary<Guid, string>(LoadNotes(fullRoot))
            {
                [backupId] = clean
            };
            WriteAllNotes(fullRoot, existing);
        }
        catch
        {
            // 备注仅作界面辅助说明，写入失败不影响已通过校验的备份本身。
        }
    }

    public static void RemoveNote(string catalogRootDirectory, Guid backupId)
    {
        if (string.IsNullOrWhiteSpace(catalogRootDirectory))
        {
            return;
        }

        try
        {
            string fullRoot = Path.GetFullPath(catalogRootDirectory);
            var existing = new Dictionary<Guid, string>(LoadNotes(fullRoot));
            if (existing.Remove(backupId))
            {
                WriteAllNotes(fullRoot, existing);
            }
        }
        catch
        {
            // 忽略清理失败
        }
    }

    public static string SanitizeNote(string? rawNote)
    {
        if (string.IsNullOrWhiteSpace(rawNote))
        {
            return string.Empty;
        }

        string singleLine = rawNote
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        return singleLine.Length <= MaxNoteLength
            ? singleLine
            : singleLine[..MaxNoteLength].Trim();
    }

    private static void WriteAllNotes(string fullRoot, Dictionary<Guid, string> notes)
    {
        string notesPath = Path.Combine(fullRoot, NotesFileName);
        if (notes.Count == 0)
        {
            if (File.Exists(notesPath))
            {
                File.Delete(notesPath);
            }

            return;
        }

        string[] lines = notes
            .OrderBy(kv => kv.Key)
            .Select(kv => $"{kv.Key:D}\t{kv.Value}")
            .ToArray();
        File.WriteAllLines(notesPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
