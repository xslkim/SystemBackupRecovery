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

    public static bool ShouldExcludeRelativePath(string relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) && ShouldExcludeRelativePathSpan(relativePath.AsSpan());

    public static bool ShouldExcludeRelativePathSpan(ReadOnlySpan<char> relativePath)
    {
        ReadOnlySpan<char> trimmed = relativePath.Trim().Trim('\\').Trim('/');
        if (trimmed.IsEmpty)
        {
            return false;
        }

        // Fast zero-allocation check for root-level files (no directory separator inside trimmed)
        int slashIdx = trimmed.IndexOfAny('\\', '/');
        if (slashIdx < 0)
        {
            return trimmed.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("DumpStack.log", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
        }

        ReadOnlySpan<char> firstSegment = trimmed[..slashIdx];
        return firstSegment.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
    }

    public static string ExtractRelativePath(string fullCallbackPath, string normalizedSourceRootNoTrailingSlash) =>
        ExtractRelativePathSpan(fullCallbackPath.AsSpan(), normalizedSourceRootNoTrailingSlash.AsSpan()).ToString();

    public static ReadOnlySpan<char> ExtractRelativePathSpan(
        ReadOnlySpan<char> fullCallbackPath,
        ReadOnlySpan<char> normalizedSourceRootNoTrailingSlash)
    {
        if (fullCallbackPath.IsEmpty)
        {
            return ReadOnlySpan<char>.Empty;
        }

        if (!normalizedSourceRootNoTrailingSlash.IsEmpty &&
            fullCallbackPath.StartsWith(normalizedSourceRootNoTrailingSlash, StringComparison.OrdinalIgnoreCase))
        {
            return fullCallbackPath[normalizedSourceRootNoTrailingSlash.Length..].TrimStart('\\');
        }

        const string dosExtendedPrefix = @"\\?\";
        if (!normalizedSourceRootNoTrailingSlash.IsEmpty &&
            fullCallbackPath.StartsWith(dosExtendedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> withoutPrefix = fullCallbackPath[dosExtendedPrefix.Length..];
            if (withoutPrefix.StartsWith(normalizedSourceRootNoTrailingSlash, StringComparison.OrdinalIgnoreCase))
            {
                return withoutPrefix[normalizedSourceRootNoTrailingSlash.Length..].TrimStart('\\');
            }
        }

        const string globalRootPrefix = @"\\?\GLOBALROOT";
        if (normalizedSourceRootNoTrailingSlash.StartsWith(globalRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> ntDevicePrefix = normalizedSourceRootNoTrailingSlash[globalRootPrefix.Length..];
            if (!ntDevicePrefix.IsEmpty && fullCallbackPath.StartsWith(ntDevicePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return fullCallbackPath[ntDevicePrefix.Length..].TrimStart('\\');
            }
        }

        return fullCallbackPath.TrimStart('\\');
    }
}
