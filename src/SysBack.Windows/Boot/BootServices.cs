using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Files;

namespace SysBack.Windows.Boot;

/// <summary>
/// 离线 <c>SYSTEM\MountedDevices</c> 盘符映射核对与修补服务（PLAN.md §5.4、TASKS.md T41）。
/// </summary>
public sealed class OfflineMountedDevicesService
{
    private const string MountedDevicesSubKey = "MountedDevices";
    private const string DosDevicesPrefix = @"\DosDevices\";

    private readonly IOfflineRegistryHiveBackend _hiveBackend;

    public OfflineMountedDevicesService(IOfflineRegistryHiveBackend? hiveBackend = null)
    {
        _hiveBackend = hiveBackend ?? new Win32OfflineRegistryHiveBackend();
    }

    public MountedDevicesFixResult VerifyOrPatchOfflineDriveLetter(
        string windowsRootPath,
        char expectedWindowsDriveLetter,
        Guid targetWindowsPartitionGuid,
        string hiveBackupArchiveDirectory)
    {
        if (string.IsNullOrWhiteSpace(windowsRootPath))
        {
            throw CreateBootError(SysBackErrorId.DriveLetterFixFailed, OperationPhase.WindowsApplied, "Windows root path cannot be empty.");
        }

        char upperLetter = char.ToUpperInvariant(expectedWindowsDriveLetter);
        if (!char.IsAsciiLetter(upperLetter) || upperLetter == 'X')
        {
            throw CreateBootError(SysBackErrorId.DriveLetterFixFailed, OperationPhase.WindowsApplied, $"Invalid target Windows drive letter '{expectedWindowsDriveLetter}:'.");
        }

        byte[] expected24 = MountedDevicesBinaryCodec.EncodeGptPartitionMapping(targetWindowsPartitionGuid);
        string targetValueName = $@"{DosDevicesPrefix}{upperLetter}:";
        string configDir = Path.Combine(windowsRootPath, @"Windows\System32\config");
        string systemHivePath = Path.Combine(configDir, "SYSTEM");

        if (!ProtectedFileAccess.FileExistsBackupSemantics(systemHivePath))
        {
            throw CreateBootError(SysBackErrorId.DriveLetterFixFailed, OperationPhase.WindowsApplied, $"Offline SYSTEM hive missing at '{systemHivePath}'.");
        }

        // 1. Read-only inspection first: if GUID already matches and no conflicting \DosDevices\?: points to target GUID, verify-only!
        bool alreadyMatchesAndClean = false;
        IOfflineRegistryHiveSession? inspectSession = null;
        try
        {
            inspectSession = _hiveBackend.LoadHive(systemHivePath, writable: false);
            byte[]? currentBytes = inspectSession.GetBinaryValue(MountedDevicesSubKey, targetValueName);
            bool targetMatches = currentBytes is not null && currentBytes.AsSpan().SequenceEqual(expected24);
            bool hasConflict = false;

            if (targetMatches)
            {
                foreach (string valName in inspectSession.GetValueNames(MountedDevicesSubKey))
                {
                    if (IsDosDriveLetterValueName(valName) &&
                        !string.Equals(valName, targetValueName, StringComparison.OrdinalIgnoreCase))
                    {
                        byte[]? otherBytes = inspectSession.GetBinaryValue(MountedDevicesSubKey, valName);
                        if (otherBytes is not null && otherBytes.AsSpan().SequenceEqual(expected24))
                        {
                            hasConflict = true;
                            break;
                        }
                    }
                }
            }

            alreadyMatchesAndClean = targetMatches && !hasConflict;
        }
        catch (Exception ex) when (ex is not SysBackException)
        {
            throw CreateBootError(SysBackErrorId.DriveLetterFixFailed, OperationPhase.WindowsApplied, $"Failed to load or inspect offline SYSTEM hive: {ex.Message}", ex);
        }
        finally
        {
            if (inspectSession is not null)
            {
                UnloadOrThrow(inspectSession);
            }
        }

        if (alreadyMatchesAndClean)
        {
            return new MountedDevicesFixResult(
                TargetDriveLetter: upperLetter,
                TargetPartitionGuid: targetWindowsPartitionGuid,
                GuidWasAlreadyMatching: true,
                RemovedConflictingValueNames: [],
                HiveBackedUp: false,
                ReadBackVerified: true,
                HiveUnloaded: true);
        }

        // 2. Backup SYSTEM hive and all SYSTEM* transaction logs before opening writable (§5.4, T41)
        BackupSystemHiveAndLogs(configDir, hiveBackupArchiveDirectory);

        // 3. Load writable, delete conflicting letters pointing to target GUID, write 24-byte DMIO:ID:, flush, read back, and unload
        var removedConflicts = new List<string>();
        IOfflineRegistryHiveSession? patchSession = null;
        try
        {
            patchSession = _hiveBackend.LoadHive(systemHivePath, writable: true);

            foreach (string valName in patchSession.GetValueNames(MountedDevicesSubKey))
            {
                if (IsDosDriveLetterValueName(valName) &&
                    !string.Equals(valName, targetValueName, StringComparison.OrdinalIgnoreCase))
                {
                    byte[]? existing = patchSession.GetBinaryValue(MountedDevicesSubKey, valName);
                    if (existing is not null && existing.AsSpan().SequenceEqual(expected24))
                    {
                        patchSession.DeleteValue(MountedDevicesSubKey, valName);
                        removedConflicts.Add(valName);
                    }
                }
            }

            patchSession.SetBinaryValue(MountedDevicesSubKey, targetValueName, expected24);
            patchSession.Flush();

            // Read-back verification before unloading
            byte[]? readBack = patchSession.GetBinaryValue(MountedDevicesSubKey, targetValueName);
            if (readBack is null || !readBack.AsSpan().SequenceEqual(expected24))
            {
                throw CreateBootError(
                    SysBackErrorId.DriveLetterFixFailed,
                    OperationPhase.WindowsApplied,
                    $"Offline MountedDevices read-back verification failed for '{targetValueName}'.");
            }

            foreach (string valName in patchSession.GetValueNames(MountedDevicesSubKey))
            {
                if (IsDosDriveLetterValueName(valName) &&
                    !string.Equals(valName, targetValueName, StringComparison.OrdinalIgnoreCase))
                {
                    byte[]? other = patchSession.GetBinaryValue(MountedDevicesSubKey, valName);
                    if (other is not null && other.AsSpan().SequenceEqual(expected24))
                    {
                        throw CreateBootError(
                            SysBackErrorId.DriveLetterFixFailed,
                            OperationPhase.WindowsApplied,
                            $"Conflicting drive letter '{valName}' remained bound to target partition GUID after patch.");
                    }
                }
            }
        }
        catch (SysBackException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw CreateBootError(
                SysBackErrorId.DriveLetterFixFailed,
                OperationPhase.WindowsApplied,
                $"Failed to write or verify offline SYSTEM\\MountedDevices: {ex.Message}",
                ex);
        }
        finally
        {
            if (patchSession is not null)
            {
                UnloadOrThrow(patchSession);
            }
        }

        return new MountedDevicesFixResult(
            TargetDriveLetter: upperLetter,
            TargetPartitionGuid: targetWindowsPartitionGuid,
            GuidWasAlreadyMatching: false,
            RemovedConflictingValueNames: removedConflicts,
            HiveBackedUp: true,
            ReadBackVerified: true,
            HiveUnloaded: true);
    }

    public char? TryReadOfflineWindowsDriveLetter(string windowsRootPath, Guid sourceWindowsPartitionGuid)
    {
        if (string.IsNullOrWhiteSpace(windowsRootPath) || sourceWindowsPartitionGuid == Guid.Empty)
        {
            return null;
        }

        string systemHivePath = Path.Combine(windowsRootPath, @"Windows\System32\config\SYSTEM");
        if (!ProtectedFileAccess.FileExistsBackupSemantics(systemHivePath))
        {
            return null;
        }

        byte[] expected24 = MountedDevicesBinaryCodec.EncodeGptPartitionMapping(sourceWindowsPartitionGuid);
        IOfflineRegistryHiveSession? session = null;
        try
        {
            session = _hiveBackend.LoadHive(systemHivePath, writable: false);
            foreach (string valName in session.GetValueNames(MountedDevicesSubKey).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                if (IsDosDriveLetterValueName(valName))
                {
                    byte[]? data = session.GetBinaryValue(MountedDevicesSubKey, valName);
                    if (data is not null && data.AsSpan().SequenceEqual(expected24))
                    {
                        return char.ToUpperInvariant(valName[DosDevicesPrefix.Length]);
                    }
                }
            }

            return null;
        }
        finally
        {
            session?.Dispose();
        }
    }

    private static void BackupSystemHiveAndLogs(string configDir, string backupDir)
    {
        try
        {
            Directory.CreateDirectory(backupDir);
            List<string> systemFiles = Directory.EnumerateFiles(configDir, "SYSTEM*", SearchOption.TopDirectoryOnly).ToList();
            if (systemFiles.Count == 0)
            {
                throw new FileNotFoundException("No SYSTEM hive files found to back up.");
            }

            foreach (string srcFile in systemFiles)
            {
                string fileName = Path.GetFileName(srcFile);
                string dstFile = Path.Combine(backupDir, fileName);
                ProtectedFileAccess.CopyFileReadBackupSemantics(srcFile, dstFile, overwrite: true);

                long srcLen = new FileInfo(srcFile).Length;
                long dstLen = new FileInfo(dstFile).Length;
                if (srcLen != dstLen)
                {
                    throw new IOException($"SYSTEM hive backup size mismatch for '{fileName}'.");
                }
            }
        }
        catch (Exception ex)
        {
            throw CreateBootError(
                SysBackErrorId.DriveLetterFixFailed,
                OperationPhase.WindowsApplied,
                $"Failed to archive SYSTEM hive before MountedDevices update: {ex.Message}",
                ex);
        }
    }

    private static void UnloadOrThrow(IOfflineRegistryHiveSession session)
    {
        try
        {
            session.Unload();
        }
        catch (Exception ex)
        {
            throw CreateBootError(
                SysBackErrorId.DriveLetterFixFailed,
                OperationPhase.WindowsApplied,
                $"Failed to unload offline SYSTEM registry hive cleanly: {ex.Message}",
                ex);
        }
    }

    private static bool IsDosDriveLetterValueName(string name) =>
        name.Length == DosDevicesPrefix.Length + 2
        && name.StartsWith(DosDevicesPrefix, StringComparison.OrdinalIgnoreCase)
        && char.IsAsciiLetter(name[DosDevicesPrefix.Length])
        && name[^1] == ':';

    internal static SysBackException CreateBootError(
        SysBackErrorId id,
        OperationPhase phase,
        string detail,
        Exception? inner = null,
        int? nativeCode = null) =>
        new(new SysBackError
        {
            Id = id,
            Phase = phase,
            NativeErrorCode = nativeCode,
            Detail = detail
        }, inner);
}

/// <summary>
/// 现有 ESP 独立留档与第三方引导检测服务（PLAN.md §5.2、§5.4、§5.7；TASKS.md T41）。
/// </summary>
public sealed class EspArchiver
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public EspArchiveResult ArchiveAndVerifyEsp(string espRootPath, string externalArchiveDirectory)
    {
        if (string.IsNullOrWhiteSpace(espRootPath) || !Directory.Exists(espRootPath))
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.Verified,
                $"Source ESP root directory does not exist: '{espRootPath}'.");
        }

        if (string.IsNullOrWhiteSpace(externalArchiveDirectory))
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.SourceConflict,
                OperationPhase.Verified,
                "External ESP archive directory path cannot be empty.");
        }

        string srcFull = Path.GetFullPath(espRootPath).TrimEnd('\\') + "\\";
        string dstFull = Path.GetFullPath(externalArchiveDirectory).TrimEnd('\\') + "\\";

        if (dstFull.StartsWith(srcFull, StringComparison.OrdinalIgnoreCase))
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.SourceConflict,
                OperationPhase.Verified,
                "ESP archive destination cannot reside inside the target ESP itself.");
        }

        try
        {
            Directory.CreateDirectory(dstFull);
            var archivedEntries = new List<object>();
            int count = 0;
            long totalBytes = 0;

            foreach (FileSystemInfo fsi in new DirectoryInfo(srcFull).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException($"Reparse point '{fsi.FullName}' is forbidden inside FAT32 ESP.");
                }

                if (fsi is not FileInfo fi)
                {
                    continue;
                }

                string rel = Path.GetRelativePath(srcFull, fi.FullName);
                string dstPath = Path.Combine(dstFull, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);

                string srcHash = ComputeFileSha256(fi.FullName);
                File.Copy(fi.FullName, dstPath, overwrite: true);
                string dstHash = ComputeFileSha256(dstPath);
                long dstLen = new FileInfo(dstPath).Length;

                if (dstLen != fi.Length || !string.Equals(srcHash, dstHash, StringComparison.Ordinal))
                {
                    throw new IOException($"ESP archive read-back SHA-256 verification failed for '{rel}'.");
                }

                count++;
                totalBytes = checked(totalBytes + dstLen);
                archivedEntries.Add(new { relativePath = rel.Replace('\\', '/'), sizeBytes = dstLen, sha256 = dstHash });
            }

            // Detect third-party EFI vendor folders under \EFI\ (excluding Microsoft and Boot)
            var thirdPartyDirs = new List<string>();
            string efiDir = Path.Combine(srcFull, "EFI");
            if (Directory.Exists(efiDir))
            {
                foreach (string subDir in Directory.EnumerateDirectories(efiDir))
                {
                    string name = Path.GetFileName(subDir);
                    if (!string.Equals(name, "Microsoft", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, "Boot", StringComparison.OrdinalIgnoreCase))
                    {
                        thirdPartyDirs.Add(name);
                    }
                }
            }

            // Detect custom/third-party \EFI\Boot\bootx64.efi differing from \EFI\Microsoft\Boot\bootmgfw.efi
            bool hasCustomBootx64 = false;
            string bootx64Path = Path.Combine(srcFull, @"EFI\Boot\bootx64.efi");
            string bootmgfwPath = Path.Combine(srcFull, @"EFI\Microsoft\Boot\bootmgfw.efi");
            if (File.Exists(bootx64Path))
            {
                if (!File.Exists(bootmgfwPath))
                {
                    hasCustomBootx64 = true;
                }
                else
                {
                    hasCustomBootx64 = !string.Equals(
                        ComputeFileSha256(bootx64Path),
                        ComputeFileSha256(bootmgfwPath),
                        StringComparison.Ordinal);
                }
            }

            File.WriteAllText(
                Path.Combine(dstFull, "esp-archive-manifest.json"),
                JsonSerializer.Serialize(new
                {
                    archivedUtc = DateTimeOffset.UtcNow.ToString("O"),
                    fileCount = count,
                    totalBytes,
                    thirdPartyEfiDirectories = thirdPartyDirs,
                    hasCustomFallbackBootx64 = hasCustomBootx64,
                    files = archivedEntries
                }, new JsonSerializerOptions { WriteIndented = true }),
                Utf8NoBom);

            return new EspArchiveResult(
                ArchiveDirectoryPath: dstFull,
                ArchivedFileCount: count,
                TotalArchivedBytes: totalBytes,
                HasThirdPartyEfiDirectories: thirdPartyDirs.Count > 0,
                ThirdPartyEfiDirectoryNames: thirdPartyDirs,
                HasCustomFallbackBootx64: hasCustomBootx64);
        }
        catch (SysBackException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.Verified,
                $"ESP archival or read-back verification failed: {ex.Message}",
                ex);
        }
    }

    internal static string ComputeFileSha256(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}

/// <summary>
/// UEFI 引导重建、二进制 BCD 配置单元目标设备核验与默认启动路径（<c>\EFI\Boot\bootx64.efi</c>）检查服务（PLAN.md §5.4、TASKS.md T41、S3 §4.2）。
/// 绝不解析本地化命令行文本，仅依据退出码、实际文件哈希与 BCD 二进制配置单元内的磁盘/分区 GUID 验证。
/// </summary>
public sealed class UefiBootService
{
    private const string BootMgrObjectSubKey = @"Objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}";

    private readonly IExternalProcessRunner _processRunner;
    private readonly IOfflineRegistryHiveBackend _hiveBackend;

    public UefiBootService(
        IExternalProcessRunner? processRunner = null,
        IOfflineRegistryHiveBackend? hiveBackend = null)
    {
        _processRunner = processRunner ?? new SystemExternalProcessRunner();
        _hiveBackend = hiveBackend ?? new Win32OfflineRegistryHiveBackend();
    }

    public UefiBootRebuildResult RebuildAndVerifyUefiBoot(UefiBootRebuildRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TargetDiskGuid == Guid.Empty
            || request.TargetEspPartitionGuid == Guid.Empty
            || request.TargetWindowsPartitionGuid == Guid.Empty)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                "UEFI boot verification requires non-empty GPT DiskGuid, EspPartitionGuid, and WindowsPartitionGuid.");
        }

        string winRoot = NormalizeDriveOrVolumeRoot(request.WindowsVolumeRootPath);
        string espRoot = NormalizeDriveOrVolumeRoot(request.EspVolumeRootPath);
        string windowsDir = Path.Combine(winRoot, "Windows");
        string winloadPath = Path.Combine(windowsDir, @"System32\winload.efi");

        if (!File.Exists(winloadPath))
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                $"Target Windows UEFI loader is missing: '{winloadPath}'.");
        }

        string espArg = ExtractDriveColonArgument(espRoot);
        bool useBootEx = request.UseBootEx2023Chain &&
                         File.Exists(Path.Combine(windowsDir, @"Boot\EFI_EX\bootmgfw_EX.efi"));

        string bcdbootExe = Path.Combine(Environment.SystemDirectory, "bcdboot.exe");
        var args = new List<string> { windowsDir, "/s", espArg, "/f", "UEFI" };
        if (useBootEx)
        {
            args.Add("/bootex");
        }

        (int exitCode, _, _) = _processRunner.Run(bcdbootExe, args);
        if (exitCode != 0)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                $"bcdboot.exe failed with exit code {exitCode}.",
                nativeCode: exitCode);
        }

        string espBootMgfw = Path.Combine(espRoot, @"EFI\Microsoft\Boot\bootmgfw.efi");
        string espBcdPath = Path.Combine(espRoot, @"EFI\Microsoft\Boot\BCD");
        string espFallbackBootx64 = Path.Combine(espRoot, @"EFI\Boot\bootx64.efi");

        if (!File.Exists(espBootMgfw) || new FileInfo(espBootMgfw).Length == 0 ||
            !File.Exists(espBcdPath) || new FileInfo(espBcdPath).Length == 0)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                "Expected EFI bootmgfw.efi or BCD store was not created on target ESP.");
        }

        // S3 §4.2 Item 2: Verify \EFI\Boot\bootx64.efi (bcdboot does not overwrite pre-existing custom bootx64.efi!)
        string expectedSignedSource = useBootEx && File.Exists(Path.Combine(windowsDir, @"Boot\EFI_EX\bootmgfw_EX.efi"))
            ? Path.Combine(windowsDir, @"Boot\EFI_EX\bootmgfw_EX.efi")
            : espBootMgfw;
        string expectedSha = EspArchiver.ComputeFileSha256(expectedSignedSource);

        bool fallbackMatches;
        bool preservedThirdParty = false;

        if (!File.Exists(espFallbackBootx64))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(espFallbackBootx64)!);
            File.Copy(expectedSignedSource, espFallbackBootx64, overwrite: true);
            fallbackMatches = EspArchiver.ComputeFileSha256(espFallbackBootx64) == expectedSha;
        }
        else
        {
            string currentBootx64Sha = EspArchiver.ComputeFileSha256(espFallbackBootx64);
            if (string.Equals(currentBootx64Sha, expectedSha, StringComparison.Ordinal))
            {
                fallbackMatches = true;
            }
            else if (request.AllowOverwriteThirdPartyFallbackBootx64)
            {
                File.Copy(expectedSignedSource, espFallbackBootx64, overwrite: true);
                fallbackMatches = EspArchiver.ComputeFileSha256(espFallbackBootx64) == expectedSha;
            }
            else
            {
                fallbackMatches = false;
                preservedThirdParty = true;
            }
        }

        if (request.AllowOverwriteThirdPartyFallbackBootx64 && !fallbackMatches)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                @"Failed to verify default UEFI boot path \EFI\Boot\bootx64.efi.");
        }

        // Binary BCD hive inspection (locale-independent: verifies {bootmgr} & default OS loader device elements point strictly to target disk & partitions, NOT PE X: or another disk!)
        Guid defaultLoaderGuid = VerifyBcdHiveTargetsStrictly(
            espBcdPath,
            request.TargetDiskGuid,
            request.TargetEspPartitionGuid,
            request.TargetWindowsPartitionGuid);

        return new UefiBootRebuildResult(
            DefaultOsLoaderGuid: defaultLoaderGuid,
            UsedBootEx2023Chain: useBootEx,
            FallbackBootx64MatchesMicrosoftBootManager: fallbackMatches,
            PreservedThirdPartyFallbackBootx64: preservedThirdParty);
    }

    private Guid VerifyBcdHiveTargetsStrictly(
        string bcdFilePath,
        Guid expectedDiskGuid,
        Guid expectedEspPartGuid,
        Guid expectedWinPartGuid)
    {
        IOfflineRegistryHiveSession? bcdSession = null;
        try
        {
            bcdSession = _hiveBackend.LoadHive(bcdFilePath, writable: false);

            string? defaultGuidRaw = bcdSession.GetStringValue($@"{BootMgrObjectSubKey}\Elements\23000003", "Element");
            if (string.IsNullOrWhiteSpace(defaultGuidRaw)
                || !Guid.TryParse(defaultGuidRaw.Trim().Trim('{', '}'), out Guid loaderGuid)
                || loaderGuid == Guid.Empty)
            {
                throw OfflineMountedDevicesService.CreateBootError(
                    SysBackErrorId.BootRepairRequired,
                    OperationPhase.DriveMappingVerified,
                    "BCD {bootmgr} is missing a valid default OS loader entry (23000003).");
            }

            byte[]? bootMgrDev = bcdSession.GetBinaryValue($@"{BootMgrObjectSubKey}\Elements\11000001", "Element");
            if (!DeviceBlobTargetsGptPartition(bootMgrDev, expectedDiskGuid, expectedEspPartGuid))
            {
                throw OfflineMountedDevicesService.CreateBootError(
                    SysBackErrorId.BootRepairRequired,
                    OperationPhase.DriveMappingVerified,
                    "BCD {bootmgr} ApplicationDevice does not match the target ESP partition on the target disk.");
            }

            string loaderSubKey = $@"Objects\{{{loaderGuid:D}}}";
            string? appPath = bcdSession.GetStringValue($@"{loaderSubKey}\Elements\12000002", "Element");
            string? sysRoot = bcdSession.GetStringValue($@"{loaderSubKey}\Elements\22000002", "Element");
            byte[]? appDev = bcdSession.GetBinaryValue($@"{loaderSubKey}\Elements\11000001", "Element");
            byte[]? osDev = bcdSession.GetBinaryValue($@"{loaderSubKey}\Elements\21000001", "Element");

            if (string.IsNullOrWhiteSpace(appPath) ||
                !appPath.EndsWith(@"\winload.efi", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(sysRoot))
            {
                throw OfflineMountedDevicesService.CreateBootError(
                    SysBackErrorId.BootRepairRequired,
                    OperationPhase.DriveMappingVerified,
                    $"BCD OS loader path ('{appPath}') or systemroot ('{sysRoot}') is invalid for UEFI boot.");
            }

            if (!DeviceBlobTargetsGptPartition(appDev, expectedDiskGuid, expectedWinPartGuid) ||
                !DeviceBlobTargetsGptPartition(osDev, expectedDiskGuid, expectedWinPartGuid))
            {
                throw OfflineMountedDevicesService.CreateBootError(
                    SysBackErrorId.BootRepairRequired,
                    OperationPhase.DriveMappingVerified,
                    "BCD OS loader device/osdevice points to WinPE ramdisk or another disk/partition instead of the target Windows partition.");
            }

            return loaderGuid;
        }
        catch (SysBackException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw OfflineMountedDevicesService.CreateBootError(
                SysBackErrorId.BootRepairRequired,
                OperationPhase.DriveMappingVerified,
                $"Failed to open or verify target BCD store: {ex.Message}",
                ex);
        }
        finally
        {
            if (bcdSession is not null)
            {
                try
                {
                    bcdSession.Unload();
                }
                catch (Exception unloadEx)
                {
                    throw OfflineMountedDevicesService.CreateBootError(
                        SysBackErrorId.BootRepairRequired,
                        OperationPhase.DriveMappingVerified,
                        $"Failed to unload verified BCD hive cleanly: {unloadEx.Message}",
                        unloadEx);
                }
            }
        }
    }

    private static bool DeviceBlobTargetsGptPartition(byte[]? blob, Guid expectedDiskGuid, Guid expectedPartGuid)
    {
        if (blob is null || blob.Length < 48)
        {
            return false;
        }

        // Reject RamdiskDevice (5) explicitly
        uint deviceType = BitConverter.ToUInt32(blob, 16);
        if (deviceType == 5u)
        {
            return false;
        }

        byte[] diskBytes = expectedDiskGuid.ToByteArray();
        byte[] partBytes = expectedPartGuid.ToByteArray();
        return ContainsBytes(blob, diskBytes) && ContainsBytes(blob, partBytes);
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDriveOrVolumeRoot(string path) =>
        path.Trim().TrimEnd('\\') + "\\";

    private static string ExtractDriveColonArgument(string normalizedRoot)
    {
        if (normalizedRoot.Length >= 2 && char.IsAsciiLetter(normalizedRoot[0]) && normalizedRoot[1] == ':')
        {
            return $"{char.ToUpperInvariant(normalizedRoot[0])}:";
        }

        throw OfflineMountedDevicesService.CreateBootError(
            SysBackErrorId.BootRepairRequired,
            OperationPhase.DriveMappingVerified,
            $"bcdboot.exe requires a temporary drive-letter mount for ESP (received '{normalizedRoot}').");
    }
}

/// <summary>
/// 模式 A 既有 WinRE 核查与模式 B 离线 WinRE 部署配置服务（PLAN.md §5.3、§5.4、§5.7；TASKS.md T41；S3 §4.2）。
/// </summary>
public sealed class WinReConfigurationService
{
    private readonly IExternalProcessRunner _processRunner;

    public WinReConfigurationService(IExternalProcessRunner? processRunner = null)
    {
        _processRunner = processRunner ?? new SystemExternalProcessRunner();
    }

    public WinReConfigurationResult InspectModeAPreservedWinRe(
        string windowsRootPath,
        bool hasPreservedRecoveryPartitionOnDisk)
    {
        string winRoot = windowsRootPath.Trim().TrimEnd('\\') + "\\";
        string reagentXml = Path.Combine(winRoot, @"Windows\System32\Recovery\ReAgent.xml");
        string inOsWinRe = Path.Combine(winRoot, @"Windows\System32\Recovery\Winre.wim");

        if (hasPreservedRecoveryPartitionOnDisk && File.Exists(reagentXml))
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Configured,
                OperationPhase.WinReConfigured,
                "已保留原硬盘上的系统恢复分区配置，首次开机后可在“恢复后检查”中核实状态。");
        }

        if (File.Exists(inOsWinRe) && new FileInfo(inOsWinRe).Length > 0)
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.PendingEnable,
                OperationPhase.WinRePendingEnable,
                "系统内包含恢复环境文件，首次进入系统后可启用自动修复环境。");
        }

        return new WinReConfigurationResult(
            WinReProvisioningState.Missing,
            OperationPhase.WinReMissing,
            "当前硬盘或备份中未包含独立的系统自动修复环境，这不影响正常开机使用；建议保留您的救援 U 盘。");
    }

    public WinReConfigurationResult ConfigureModeBWinRe(
        string windowsRootPath,
        string? mountedWinReRootPath,
        Guid defaultOsLoaderGuid)
    {
        if (string.IsNullOrWhiteSpace(mountedWinReRootPath))
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Missing,
                OperationPhase.WinReMissing,
                "本次备份未包含独立恢复分区文件，未创建空白恢复分区；系统可正常启动，日常救援请使用您的启动 U 盘。");
        }

        string winRoot = windowsRootPath.Trim().TrimEnd('\\') + "\\";
        string reRoot = mountedWinReRootPath.Trim().TrimEnd('\\') + "\\";
        string targetWinReDir = Path.Combine(reRoot, @"Recovery\WindowsRE");
        string targetWinReWim = Path.Combine(targetWinReDir, "winre.wim");
        string fallbackInOsWim = Path.Combine(winRoot, @"Windows\System32\Recovery\Winre.wim");

        // If recovery WIM image was not separately applied to R:\, copy matching in-OS Winre.wim if available (§5.4)
        if (!File.Exists(targetWinReWim) && File.Exists(fallbackInOsWim) && new FileInfo(fallbackInOsWim).Length > 0)
        {
            Directory.CreateDirectory(targetWinReDir);
            File.Copy(fallbackInOsWim, targetWinReWim, overwrite: true);
        }

        if (!File.Exists(targetWinReWim) || new FileInfo(targetWinReWim).Length == 0)
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Missing,
                OperationPhase.WinReMissing,
                "未找到匹配的恢复环境镜像文件（winre.wim）；系统可正常启动，请妥善保管启动 U 盘。");
        }

        string reagentcExe = Path.Combine(winRoot, @"Windows\System32\reagentc.exe");
        if (!File.Exists(reagentcExe))
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Failed,
                OperationPhase.WinReFailed,
                "目标系统中缺少恢复环境配置工具（reagentc.exe），无法离线绑定恢复分区。");
        }

        // S3 §4.2 Item 3 CRITICAL FIX: Archive/delete stale ReAgent.xml from online backup (which carries InstallState=1 and old disk GUID, causing exit code 183!)
        string reagentXmlPath = Path.Combine(winRoot, @"Windows\System32\Recovery\ReAgent.xml");
        if (File.Exists(reagentXmlPath))
        {
            string staleBackupPath = reagentXmlPath + ".sysback.prev";
            File.Copy(reagentXmlPath, staleBackupPath, overwrite: true);
            File.Delete(reagentXmlPath);
        }

        string targetWindowsDir = Path.Combine(winRoot, "Windows");
        (int setRc, _, _) = _processRunner.Run(
            reagentcExe,
            ["/setreimage", "/path", targetWinReDir, "/target", targetWindowsDir]);

        if (setRc != 0 || !File.Exists(reagentXmlPath))
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Failed,
                OperationPhase.WinReFailed,
                $"离线登记恢复分区位置未成功（代码 {setRc}），这不影响进入桌面，首次开机后可在“恢复后检查”中重试启用。",
                SetReimageExitCode: setRc);
        }

        (int enableRc, _, _) = _processRunner.Run(
            reagentcExe,
            ["/enable", "/osguid", $"{{{defaultOsLoaderGuid:D}}}"]);

        if (enableRc == 0)
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.Configured,
                OperationPhase.WinReConfigured,
                "系统自带恢复环境已配置并启用。",
                SetReimageExitCode: setRc,
                EnableExitCode: enableRc);
        }

        // S3 §4.2 Item 4: Exit code 1287 in external WinPE means winre.wim is staged & registered in ReAgent.xml, awaiting online activation on first boot!
        if (enableRc == 1287)
        {
            return new WinReConfigurationResult(
                WinReProvisioningState.PendingEnable,
                OperationPhase.WinRePendingEnable,
                "系统自带恢复环境文件已就绪（待启用），首次进入新系统后打开桌面上的“恢复后检查”即可一键完成启用。",
                SetReimageExitCode: setRc,
                EnableExitCode: enableRc);
        }

        return new WinReConfigurationResult(
            WinReProvisioningState.PendingEnable,
            OperationPhase.WinRePendingEnable,
            $"恢复环境文件已写入新硬盘，首次进入系统后可在“恢复后检查”中完成启用（离线返回码 {enableRc}）。",
            SetReimageExitCode: setRc,
            EnableExitCode: enableRc);
    }
}
