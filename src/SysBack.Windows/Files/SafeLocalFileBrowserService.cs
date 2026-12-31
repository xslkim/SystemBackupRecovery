namespace SysBack.Windows.Files;

public sealed record LocalFileBrowserEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long? SizeBytes,
    DateTimeOffset? ModifiedLocal,
    bool IsHiddenOrSystem,
    bool IsReparsePoint);

public sealed record LocalFileBrowserResult(
    bool Succeeded,
    string? ErrorMessage = null,
    string? ResultPath = null);

/// <summary>
/// 面向自绘文件浏览器的安全本地文件系统服务（含目录/文件枚举、隐藏项开关、新建文件夹、重命名与安全删除）。
/// 绝不跟随重解析点/符号链接，拒绝修改或删除磁盘根目录与受保护的 Windows 系统/引导根目录。
/// </summary>
public static class SafeLocalFileBrowserService
{
    private static readonly HashSet<string> ProtectedRootFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "Program Files",
        "Program Files (x86)",
        "ProgramData",
        "Users",
        "EFI",
        "Boot",
        "Recovery",
        "System Volume Information",
        "$Recycle.Bin",
        "PerfLogs",
        "MSOCache",
        "sources"
    };

    public static IReadOnlyList<LocalFileBrowserEntry> ListEntriesSafe(
        string directoryPath,
        bool includeHiddenAndSystem,
        bool hidePartialTempDirs = true)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return [];
        }

        string fullDir;
        try
        {
            fullDir = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(fullDir))
            {
                return [];
            }
        }
        catch
        {
            return [];
        }

        var entries = new List<LocalFileBrowserEntry>();

        try
        {
            foreach (string sub in Directory.EnumerateDirectories(fullDir))
            {
                try
                {
                    var info = new DirectoryInfo(sub);
                    bool isHiddenOrSys = (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                    bool isReparse = (info.Attributes & FileAttributes.ReparsePoint) != 0;
                    if (!includeHiddenAndSystem && (isHiddenOrSys || isReparse))
                    {
                        continue;
                    }

                    if (hidePartialTempDirs && !includeHiddenAndSystem &&
                        info.Name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    entries.Add(new LocalFileBrowserEntry(
                        info.Name,
                        info.FullName,
                        IsDirectory: true,
                        SizeBytes: null,
                        ModifiedLocal: TryGetLastWriteLocal(info),
                        IsHiddenOrSystem: isHiddenOrSys,
                        IsReparsePoint: isReparse));
                }
                catch
                {
                    // 跳过无权限目录
                }
            }
        }
        catch
        {
            // ignore inaccessible directory listing
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(fullDir))
            {
                try
                {
                    var info = new FileInfo(file);
                    bool isHiddenOrSys = (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                    bool isReparse = (info.Attributes & FileAttributes.ReparsePoint) != 0;
                    if (!includeHiddenAndSystem && isHiddenOrSys)
                    {
                        continue;
                    }

                    entries.Add(new LocalFileBrowserEntry(
                        info.Name,
                        info.FullName,
                        IsDirectory: false,
                        SizeBytes: TryGetFileLength(info),
                        ModifiedLocal: TryGetLastWriteLocal(info),
                        IsHiddenOrSystem: isHiddenOrSys,
                        IsReparsePoint: isReparse));
                }
                catch
                {
                    // 跳过无权限文件
                }
            }
        }
        catch
        {
            // ignore inaccessible file listing
        }

        return entries
            .OrderBy(e => e.IsDirectory ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static LocalFileBrowserResult CreateDirectorySafe(string parentDirectory, string newFolderName)
    {
        if (!TryValidateSingleSegmentName(newFolderName, out string cleanName, out string? err))
        {
            return new LocalFileBrowserResult(false, err);
        }

        try
        {
            string fullParent = Path.GetFullPath(parentDirectory);
            if (!Directory.Exists(fullParent))
            {
                return new LocalFileBrowserResult(false, "上级文件夹不存在。");
            }

            if ((new DirectoryInfo(fullParent).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return new LocalFileBrowserResult(false, "为保障安全，不支持在符号链接目录内直接新建文件夹。");
            }

            string target = Path.Combine(fullParent, cleanName);
            if (Directory.Exists(target) || File.Exists(target))
            {
                return new LocalFileBrowserResult(false, $"已存在同名项目“{cleanName}”。");
            }

            Directory.CreateDirectory(target);
            return new LocalFileBrowserResult(true, ResultPath: target);
        }
        catch (UnauthorizedAccessException)
        {
            return new LocalFileBrowserResult(false, "没有权限在此位置新建文件夹。");
        }
        catch (Exception ex)
        {
            return new LocalFileBrowserResult(false, $"新建文件夹失败：{ex.Message}");
        }
    }

    public static LocalFileBrowserResult RenameEntrySafe(string fullPath, string newName)
    {
        if (!TryValidateSingleSegmentName(newName, out string cleanName, out string? err))
        {
            return new LocalFileBrowserResult(false, err);
        }

        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (IsDriveRootOrProtectedSystemEntry(normalized, out string? protectReason))
            {
                return new LocalFileBrowserResult(false, protectReason);
            }

            string? parent = Path.GetDirectoryName(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent))
            {
                return new LocalFileBrowserResult(false, "不能重命名磁盘根目录。");
            }

            string dest = Path.Combine(parent, cleanName);
            if (string.Equals(normalized, dest, StringComparison.OrdinalIgnoreCase))
            {
                return new LocalFileBrowserResult(true, ResultPath: normalized);
            }

            if (Directory.Exists(dest) || File.Exists(dest))
            {
                return new LocalFileBrowserResult(false, $"目标名称“{cleanName}”已存在。");
            }

            if (Directory.Exists(normalized))
            {
                var di = new DirectoryInfo(normalized);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return new LocalFileBrowserResult(false, "为保障安全，不支持重命名符号链接或目录联接。");
                }

                Directory.Move(normalized, dest);
                return new LocalFileBrowserResult(true, ResultPath: dest);
            }

            if (File.Exists(normalized))
            {
                var fi = new FileInfo(normalized);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return new LocalFileBrowserResult(false, "为保障安全，不支持重命名符号链接文件。");
                }

                File.Move(normalized, dest);
                return new LocalFileBrowserResult(true, ResultPath: dest);
            }

            return new LocalFileBrowserResult(false, "要重命名的文件或文件夹已不存在。");
        }
        catch (UnauthorizedAccessException)
        {
            return new LocalFileBrowserResult(false, "没有权限重命名此项目，或项目正在被占用。");
        }
        catch (Exception ex)
        {
            return new LocalFileBrowserResult(false, $"重命名失败：{ex.Message}");
        }
    }

    public static LocalFileBrowserResult DeleteEntrySafe(string fullPath, bool isDirectory)
    {
        try
        {
            string normalized = Path.GetFullPath(fullPath);
            if (IsDriveRootOrProtectedSystemEntry(normalized, out string? protectReason))
            {
                return new LocalFileBrowserResult(false, protectReason);
            }

            if (isDirectory)
            {
                if (!Directory.Exists(normalized))
                {
                    return new LocalFileBrowserResult(false, "该文件夹已不存在。");
                }

                DeleteDirectoryWithoutFollowingReparsePoints(normalized);
                return new LocalFileBrowserResult(true);
            }

            if (!File.Exists(normalized))
            {
                return new LocalFileBrowserResult(false, "该文件已不存在。");
            }

            var fi = new FileInfo(normalized);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return new LocalFileBrowserResult(false, "为保障安全，不支持通过浏览器直接删除符号链接文件。");
            }

            if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
            {
                fi.Attributes &= ~FileAttributes.ReadOnly;
            }

            fi.Delete();
            return new LocalFileBrowserResult(true);
        }
        catch (UnauthorizedAccessException)
        {
            return new LocalFileBrowserResult(false, "没有权限删除此项目，或文件正在被其他程序占用。");
        }
        catch (Exception ex)
        {
            return new LocalFileBrowserResult(false, $"删除失败：{ex.Message}");
        }
    }

    private static void DeleteDirectoryWithoutFollowingReparsePoints(string dirPath)
    {
        var dirInfo = new DirectoryInfo(dirPath);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("检测到符号链接或目录联接，已停止删除以防越界误删。");
        }

        foreach (FileInfo file in dirInfo.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"文件夹内包含符号链接“{file.Name}”，已停止删除以防越界误删。");
            }

            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
            }

            file.Delete();
        }

        foreach (DirectoryInfo sub in dirInfo.EnumerateDirectories())
        {
            DeleteDirectoryWithoutFollowingReparsePoints(sub.FullName);
        }

        if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
        {
            dirInfo.Attributes &= ~FileAttributes.ReadOnly;
        }

        dirInfo.Delete(recursive: false);
    }

    private static bool IsDriveRootOrProtectedSystemEntry(string fullPath, out string? reason)
    {
        string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(root) || string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
        {
            reason = "禁止修改或删除整个磁盘分区根目录。";
            return true;
        }

        string? parent = Path.GetDirectoryName(trimmed)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(trimmed);
        if (string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) && ProtectedRootFolderNames.Contains(leaf))
        {
            reason = $"“{leaf}”为受保护的系统或启动关键目录，禁止通过文件浏览器直接修改或删除。";
            return true;
        }

        reason = null;
        return false;
    }

    private static bool TryValidateSingleSegmentName(string rawName, out string cleanName, out string? error)
    {
        cleanName = (rawName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanName) || cleanName is "." or "..")
        {
            error = "名称不能为空，且不能为“.”或“..”。";
            return false;
        }

        if (cleanName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || cleanName.Contains('\\') || cleanName.Contains('/'))
        {
            error = "名称包含不允许的特殊字符（如 \\ / : * ? \" < > |）。";
            return false;
        }

        error = null;
        return true;
    }

    private static DateTimeOffset? TryGetLastWriteLocal(FileSystemInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTime);
        }
        catch
        {
            return null;
        }
    }

    private static long? TryGetFileLength(FileInfo info)
    {
        try
        {
            return info.Length;
        }
        catch
        {
            return null;
        }
    }
}
