namespace SysBack.Windows.Imaging;

/// <summary>
/// 卷根相对路径捕获排除与免二次压缩策略（PLAN.md §3.5）。
/// 1. 排除明确列入策略的卷根临时文件、系统快照目录，以及瞬态临时/更新下载/崩溃转储/浏览器网络缓存目录的【内部子项】
///    （严格保留缓存父目录本身及其 NTFS 权限，绝不排除任何用户文档、浏览器书签/密码/Cookie/扩展或 MSI Package Cache）。
/// 2. 在 <c>WIM_MSG_COMPRESS</c> 中对高熵已压缩或大体积镜像格式跳过无收益的二次 CPU 压缩，无损原样直通写入 WIM。
/// </summary>
public static class WimExclusionPolicy
{
    public const int CurrentVersion = 2;

    public static bool ShouldExcludeRelativePath(string relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) && ShouldExcludeRelativePathSpan(relativePath.AsSpan());

    public static bool ShouldExcludeRelativePathSpan(ReadOnlySpan<char> relativePath)
    {
        ReadOnlySpan<char> trimmed = relativePath.Trim().Trim('\\').Trim('/');
        if (trimmed.IsEmpty)
        {
            return false;
        }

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

        ReadOnlySpan<char> rem = trimmed;
        if (!TryPopSegment(ref rem, out ReadOnlySpan<char> firstSeg))
        {
            return false;
        }

        if (firstSeg.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
            firstSeg.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (firstSeg.Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return ShouldExcludeUnderWindows(rem);
        }

        if (firstSeg.Equals("ProgramData", StringComparison.OrdinalIgnoreCase))
        {
            return ShouldExcludeUnderProgramData(rem);
        }

        if (firstSeg.Equals("Users", StringComparison.OrdinalIgnoreCase))
        {
            return ShouldExcludeUnderUsers(rem);
        }

        return false;
    }

    private static bool ShouldExcludeUnderWindows(ReadOnlySpan<char> rem)
    {
        if (!TryPopSegment(ref rem, out ReadOnlySpan<char> seg1))
        {
            return false;
        }

        // Kernel full memory dump file (Windows\MEMORY.DMP)
        if (rem.IsEmpty && seg1.Equals("MEMORY.DMP", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Children strictly inside Windows\Temp\*, Prefetch\*, Minidump\*, LiveKernelReports\* (keep directory itself!)
        if (!rem.IsEmpty &&
            (seg1.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
             seg1.Equals("Prefetch", StringComparison.OrdinalIgnoreCase) ||
             seg1.Equals("Minidump", StringComparison.OrdinalIgnoreCase) ||
             seg1.Equals("LiveKernelReports", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Windows\SoftwareDistribution\Download\*
        if (seg1.Equals("SoftwareDistribution", StringComparison.OrdinalIgnoreCase))
        {
            return TryPopSegment(ref rem, out ReadOnlySpan<char> sdSub) &&
                   sdSub.Equals("Download", StringComparison.OrdinalIgnoreCase) &&
                   !rem.IsEmpty;
        }

        // Windows\ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache\*
        if (seg1.Equals("ServiceProfiles", StringComparison.OrdinalIgnoreCase))
        {
            return MatchSegmentsWithNonEmptyTail(
                rem,
                "NetworkService",
                "AppData",
                "Local",
                "Microsoft",
                "Windows",
                "DeliveryOptimization",
                "Cache");
        }

        return false;
    }

    private static bool ShouldExcludeUnderProgramData(ReadOnlySpan<char> rem)
    {
        // ProgramData\Microsoft\Windows\WER\(ReportArchive|ReportQueue|Temp)\*
        if (!TryPopSegment(ref rem, out ReadOnlySpan<char> s1) || !s1.Equals("Microsoft", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out ReadOnlySpan<char> s2) || !s2.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out ReadOnlySpan<char> s3) || !s3.Equals("WER", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out ReadOnlySpan<char> s4))
        {
            return false;
        }

        return !rem.IsEmpty &&
               (s4.Equals("ReportArchive", StringComparison.OrdinalIgnoreCase) ||
                s4.Equals("ReportQueue", StringComparison.OrdinalIgnoreCase) ||
                s4.Equals("Temp", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldExcludeUnderUsers(ReadOnlySpan<char> rem)
    {
        // Users\<user>\AppData\Local\...
        if (!TryPopSegment(ref rem, out _) || // <username>
            !TryPopSegment(ref rem, out ReadOnlySpan<char> appData) || !appData.Equals("AppData", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out ReadOnlySpan<char> local) || !local.Equals("Local", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out ReadOnlySpan<char> vendorOrDir))
        {
            return false;
        }

        // Users\<user>\AppData\Local\(Temp|CrashDumps|D3DSCache)\*
        if (!rem.IsEmpty &&
            (vendorOrDir.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
             vendorOrDir.Equals("CrashDumps", StringComparison.OrdinalIgnoreCase) ||
             vendorOrDir.Equals("D3DSCache", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Users\<user>\AppData\Local\(NVIDIA|AMD)\(DXCache|GLCache)\*
        if (vendorOrDir.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            vendorOrDir.Equals("AMD", StringComparison.OrdinalIgnoreCase))
        {
            return TryPopSegment(ref rem, out ReadOnlySpan<char> gpuCacheDir) &&
                   !rem.IsEmpty &&
                   (gpuCacheDir.Equals("DXCache", StringComparison.OrdinalIgnoreCase) ||
                    gpuCacheDir.Equals("GLCache", StringComparison.OrdinalIgnoreCase));
        }

        // Chromium-family browser transient caches (Google\Chrome, Microsoft\Edge, Microsoft\EdgeWebView, BraveSoftware\Brave-Browser)
        if (vendorOrDir.Equals("Google", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPopSegment(ref rem, out ReadOnlySpan<char> prod) && prod.Equals("Chrome", StringComparison.OrdinalIgnoreCase))
            {
                return ShouldExcludeUnderChromiumUserData(rem);
            }

            return false;
        }

        if (vendorOrDir.Equals("BraveSoftware", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPopSegment(ref rem, out ReadOnlySpan<char> prod) && prod.Equals("Brave-Browser", StringComparison.OrdinalIgnoreCase))
            {
                return ShouldExcludeUnderChromiumUserData(rem);
            }

            return false;
        }

        if (vendorOrDir.Equals("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryPopSegment(ref rem, out ReadOnlySpan<char> msProd))
            {
                return false;
            }

            if (msProd.Equals("Edge", StringComparison.OrdinalIgnoreCase) ||
                msProd.Equals("EdgeWebView", StringComparison.OrdinalIgnoreCase))
            {
                return ShouldExcludeUnderChromiumUserData(rem);
            }

            // Users\<user>\AppData\Local\Microsoft\Windows\INetCache\IE\*
            if (msProd.Equals("Windows", StringComparison.OrdinalIgnoreCase))
            {
                return MatchSegmentsWithNonEmptyTail(rem, "INetCache", "IE");
            }

            return false;
        }

        // Firefox transient network cache: Users\<user>\AppData\Local\Mozilla\Firefox\Profiles\<profile>\cache2\*
        if (vendorOrDir.Equals("Mozilla", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPopSegment(ref rem, out ReadOnlySpan<char> ff) && ff.Equals("Firefox", StringComparison.OrdinalIgnoreCase) &&
                TryPopSegment(ref rem, out ReadOnlySpan<char> profs) && profs.Equals("Profiles", StringComparison.OrdinalIgnoreCase) &&
                TryPopSegment(ref rem, out _) && // <profile>
                TryPopSegment(ref rem, out ReadOnlySpan<char> cache2) && cache2.Equals("cache2", StringComparison.OrdinalIgnoreCase))
            {
                return !rem.IsEmpty;
            }
        }

        // UWP / AppContainer transient caches: Users\<user>\AppData\Local\Packages\<package>\(TempState|AC\Temp|AC\INetCache)\*
        if (vendorOrDir.Equals("Packages", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPopSegment(ref rem, out _) && // <packageFamilyName>
                TryPopSegment(ref rem, out ReadOnlySpan<char> pkgSub))
            {
                if (pkgSub.Equals("TempState", StringComparison.OrdinalIgnoreCase))
                {
                    return !rem.IsEmpty;
                }

                if (pkgSub.Equals("AC", StringComparison.OrdinalIgnoreCase) &&
                    TryPopSegment(ref rem, out ReadOnlySpan<char> acSub))
                {
                    return !rem.IsEmpty &&
                           (acSub.Equals("Temp", StringComparison.OrdinalIgnoreCase) ||
                            acSub.Equals("INetCache", StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        return false;
    }

    private static bool ShouldExcludeUnderChromiumUserData(ReadOnlySpan<char> rem)
    {
        // User Data\<profile>\(Cache|Code Cache|GPUCache|DawnCache|DawnWebGPUCache|GrShaderCache|ShaderCache)\*
        // or User Data\<profile>\Service Worker\CacheStorage\*
        if (!TryPopSegment(ref rem, out ReadOnlySpan<char> userData) || !userData.Equals("User Data", StringComparison.OrdinalIgnoreCase) ||
            !TryPopSegment(ref rem, out _) || // <profile> (e.g. Default, Profile 1, System Profile)
            !TryPopSegment(ref rem, out ReadOnlySpan<char> folder))
        {
            return false;
        }

        if (!rem.IsEmpty &&
            (folder.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("Code Cache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("GPUCache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("DawnCache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("DawnWebGPUCache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("GrShaderCache", StringComparison.OrdinalIgnoreCase) ||
             folder.Equals("ShaderCache", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (folder.Equals("Service Worker", StringComparison.OrdinalIgnoreCase))
        {
            return TryPopSegment(ref rem, out ReadOnlySpan<char> swSub) &&
                   swSub.Equals("CacheStorage", StringComparison.OrdinalIgnoreCase) &&
                   !rem.IsEmpty;
        }

        return false;
    }

    private static bool MatchSegmentsWithNonEmptyTail(ReadOnlySpan<char> rem, params ReadOnlySpan<string> expectedSegments)
    {
        foreach (string expected in expectedSegments)
        {
            if (!TryPopSegment(ref rem, out ReadOnlySpan<char> seg) ||
                !seg.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return !rem.IsEmpty;
    }

    private static bool TryPopSegment(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> segment)
    {
        span = span.TrimStart('\\').TrimStart('/');
        if (span.IsEmpty)
        {
            segment = ReadOnlySpan<char>.Empty;
            return false;
        }

        int idx = span.IndexOfAny('\\', '/');
        if (idx < 0)
        {
            segment = span;
            span = ReadOnlySpan<char>.Empty;
            return true;
        }

        segment = span[..idx];
        span = span[(idx + 1)..].TrimStart('\\').TrimStart('/');
        return true;
    }

    /// <summary>
    /// 判断文件是否属于高熵已压缩格式或大体积磁盘映像/安装包。
    /// 在 <c>WIM_MSG_COMPRESS</c> 回调中跳过对此类文件做无收益的二次 CPU 压缩，直接无损原样写入 WIM，大幅提升打包吞吐量。
    /// </summary>
    public static bool ShouldSkipCompressionForPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && ShouldSkipCompressionForPathSpan(path.AsSpan());

    public static bool ShouldSkipCompressionForPathSpan(ReadOnlySpan<char> path)
    {
        if (path.IsEmpty)
        {
            return false;
        }

        int lastDot = path.LastIndexOf('.');
        if (lastDot < 0)
        {
            return false;
        }

        int lastSep = path.LastIndexOfAny('\\', '/');
        if (lastDot < lastSep)
        {
            return false;
        }

        ReadOnlySpan<char> ext = path[lastDot..];
        if (ext.Length is < 3 or > 12)
        {
            return false;
        }

        return ext.Equals(".wim", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".esd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".swm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cab", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".msu", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".msi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".msix", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".msixbundle", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".appxbundle", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".iso", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vhdx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vhd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vmdk", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ova", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dmg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".apk", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pak", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vpk", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".7z", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tgz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bz2", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xz", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zst", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".lz4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".nupkg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".snupkg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".whl", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".asar", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wmv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".flv", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wma", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heic", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pnf", StringComparison.OrdinalIgnoreCase);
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
