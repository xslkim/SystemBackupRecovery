namespace SysBack.Windows.Imaging;

/// <summary>
/// 卷根相对路径捕获排除策略（PLAN.md §3.5）。
/// 只排除明确列入策略的卷根临时文件与系统快照存储目录，不静默跳过其他路径。
/// </summary>
public static class WimExclusionPolicy
{
    public const int CurrentVersion = 1;

    private static readonly HashSet<string> RootExcludedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "DumpStack.log",
        "DumpStack.log.tmp"
    };

    private static readonly string[] RootExcludedDirectoryPrefixes =
    [
        "System Volume Information",
        "$Recycle.Bin"
    ];

    public static bool ShouldExcludeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        string normalized = relativePath.Replace('/', '\\').Trim('\\');
        if (normalized.Length == 0)
        {
            return false;
        }

        if (RootExcludedFiles.Contains(normalized))
        {
            return true;
        }

        foreach (string dir in RootExcludedDirectoryPrefixes)
        {
            if (normalized.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(dir + @"\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string ExtractRelativePath(string fullCallbackPath, string normalizedSourceRootNoTrailingSlash)
    {
        if (string.IsNullOrEmpty(fullCallbackPath))
        {
            return string.Empty;
        }

        if (fullCallbackPath.StartsWith(normalizedSourceRootNoTrailingSlash, StringComparison.OrdinalIgnoreCase))
        {
            return fullCallbackPath[normalizedSourceRootNoTrailingSlash.Length..].TrimStart('\\');
        }

        string extendedPrefixed = @"\\?\" + normalizedSourceRootNoTrailingSlash;
        if (fullCallbackPath.StartsWith(extendedPrefixed, StringComparison.OrdinalIgnoreCase))
        {
            return fullCallbackPath[extendedPrefixed.Length..].TrimStart('\\');
        }

        const string globalRootPrefix = @"\\?\GLOBALROOT";
        if (normalizedSourceRootNoTrailingSlash.StartsWith(globalRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string ntDevicePrefix = normalizedSourceRootNoTrailingSlash[globalRootPrefix.Length..];
            if (fullCallbackPath.StartsWith(ntDevicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return fullCallbackPath[ntDevicePrefix.Length..].TrimStart('\\');
            }
        }

        return fullCallbackPath.TrimStart('\\');
    }
}
