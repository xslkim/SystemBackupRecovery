using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.UI.Controls;
using SysBack.Windows.Devices;
using SysBack.Windows.Diagnostics;
using SysBack.Windows.Media;
using SysBack.Windows.Storage;

namespace SysBack.App.Media;

/// <summary>
/// Windows 端救援 U 盘制作真实后端（连接 <see cref="AdkProvisioningService"/>、T30 介质构建脚本、T32 <see cref="PayloadVerifier"/> /
/// <see cref="UsbCandidateInspector"/> / <see cref="UsbMediaWriter"/> 及 T40 <see cref="WindowsStorageExecutor"/>）。
/// </summary>
public sealed class WindowsMediaMakerBackend : IMediaMakerBackend
{
    private readonly AdkProvisioningService _adkService;
    private readonly WindowsDeviceEnumerator _deviceEnumerator = new();
    private readonly PayloadVerifier _payloadVerifier = new();
    private readonly UsbCandidateInspector _candidateInspector = new();

    public WindowsMediaMakerBackend(AdkProvisioningService? adkService = null)
    {
        _adkService = adkService ?? new AdkProvisioningService();
    }

    public AdkDetectionResult DetectAdk() => _adkService.DetectInstalledAdk();

    public Task<AdkDetectionResult> ProvisionAdkAsync(
        bool userAcceptedLicenseTerms,
        IProgress<MediaPreparationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(
            () => _adkService.DownloadVerifyAndInstallAdkAsync(userAcceptedLicenseTerms, progress, cancellationToken),
            cancellationToken);

    public async Task<VerifiedMediaPayload> BuildLocalPayloadAsync(
        string? optionalDriversDirectory,
        bool use2023BootSignature,
        IProgress<MediaPreparationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        AdkDetectionResult adk = _adkService.DetectInstalledAdk();
        if (!adk.IsReady)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.VersionUnsupported,
                Phase = OperationPhase.Verified,
                Advice = "本机尚未安装配套版本的微软启动工具，请先返回第 1 步准备启动工具或导入已生成的启动文件目录。",
                Detail = adk.SummaryText
            });
        }

        string buildScriptPath = LocatePeBuildScriptPath();
        string rePublishDir = LocateRePublishDirectory();
        string? postRestoreDir = TryLocatePostRestorePublishDirectory();

        string mediaCacheBase = Path.Combine(AdkProvisioningService.GetUnifiedTempCacheRoot(), "MediaBuild");
        string cacheKey = ComputeLocalMediaBuildCacheKey(adk, buildScriptPath, rePublishDir, postRestoreDir, optionalDriversDirectory, use2023BootSignature);
        string outputRoot = Path.Combine(mediaCacheBase, cacheKey);
        string payloadDir = Path.Combine(outputRoot, "payload");
        string isoPath = Path.Combine(outputRoot, "SysBack-Rescue.iso");
        string digestPath = Path.Combine(outputRoot, "payload.sha256");

        // Reuse already-built and verified payload from unified temp cache if unchanged!
        if (Directory.Exists(payloadDir) && File.Exists(digestPath))
        {
            try
            {
                progress?.Report(new MediaPreparationProgress(
                    "正在核对本机临时缓存中的救援启动文件（50%）…",
                    50,
                    TransferMetricsText: "检测到本机缓存，正在校验文件完整性"));
                string cachedDigest = (await File.ReadAllTextAsync(digestPath, cancellationToken).ConfigureAwait(false)).Trim();
                if (cachedDigest.Length > 64)
                {
                    cachedDigest = cachedDigest.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
                }

                VerifiedMediaPayload cachedVerified = await Task.Run(
                    () => _payloadVerifier.VerifyPayloadDirectory(payloadDir, cachedDigest),
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new MediaPreparationProgress(
                    "已直接复用本机临时缓存的救援启动文件（100%）。",
                    100,
                    TransferMetricsText: "[✓] 缓存校验通过，无需重复生成"));
                return cachedVerified;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Stale or incomplete cache entry -> rebuild cleanly below
            }
        }

        TryPruneOldMediaBuildCaches(mediaCacheBase, keepCacheKey: cacheKey);
        Directory.CreateDirectory(outputRoot);
        DateTimeOffset buildStartUtc = DateTimeOffset.UtcNow;
        progress?.Report(new MediaPreparationProgress(
            "正在调用本机启动工具封装救援环境（15%）…",
            15,
            TransferMetricsText: "正在建立干净构建目录与基础映像",
            ElapsedOrEtaText: "已用时 00:00"));

        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(buildScriptPath);
        psi.ArgumentList.Add("-ReAppPublishDir");
        psi.ArgumentList.Add(rePublishDir);
        psi.ArgumentList.Add("-OutputPayloadDir");
        psi.ArgumentList.Add(payloadDir);
        psi.ArgumentList.Add("-OutputIsoPath");
        psi.ArgumentList.Add(isoPath);
        psi.ArgumentList.Add("-OutputManifestDigestPath");
        psi.ArgumentList.Add(digestPath);
        psi.ArgumentList.Add("-Clean");

        if (!string.IsNullOrWhiteSpace(postRestoreDir) && Directory.Exists(postRestoreDir))
        {
            psi.ArgumentList.Add("-PostRestorePublishDir");
            psi.ArgumentList.Add(postRestoreDir);
        }

        if (!string.IsNullOrWhiteSpace(optionalDriversDirectory))
        {
            psi.ArgumentList.Add("-DriversDir");
            psi.ArgumentList.Add(optionalDriversDirectory);
        }

        if (use2023BootSignature)
        {
            psi.ArgumentList.Add("-UseBootEx");
        }

        using Process proc = Process.Start(psi)
            ?? throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = "未能启动救援介质构建进程。"
            });

        Task<string> stdOutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stdErrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        Task waitTask = proc.WaitForExitAsync(cancellationToken);

        while (!waitTask.IsCompleted)
        {
            Task finished = await Task.WhenAny(waitTask, Task.Delay(1000, cancellationToken)).ConfigureAwait(false);
            if (finished == waitTask)
            {
                break;
            }

            TimeSpan elapsed = DateTimeOffset.UtcNow - buildStartUtc;
            // Smoothly advance 18% -> 85% over ~95s typical local WinPE customize time while updating elapsed clock every second
            int pct = Math.Clamp(18 + (int)Math.Round(67.0 * (1.0 - Math.Exp(-elapsed.TotalSeconds / 42.0))), 18, 85);
            string phaseHint = pct switch
            {
                < 35 => "正在挂载基础启动映像并配置中文语言包",
                < 65 => "正在注入硬盘存储、加密解锁与中文显示组件",
                < 80 => "正在打包救援中心与恢复后检查程序",
                _ => "正在封装启动文件并检查配置可移植性"
            };

            progress?.Report(new MediaPreparationProgress(
                $"正在生成本机救援启动文件（{pct}%）…",
                pct,
                TransferMetricsText: phaseHint,
                ElapsedOrEtaText: string.Create(CultureInfo.InvariantCulture, $"已用时 {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}")));
        }

        await waitTask.ConfigureAwait(false);
        string stdErr = await stdErrTask.ConfigureAwait(false);
        _ = await stdOutTask.ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            string buildAdvice = !string.IsNullOrWhiteSpace(optionalDriversDirectory)
                ? "生成救援启动文件未完成。您添加了额外驱动目录，请确认其中的驱动带有有效的硬件厂商数字签名且适配 64 位系统。"
                : "调用本机启动工具封装救援环境时未完成，请确认系统盘留有 5 GB 以上可用空间后重试（点击“显示详细信息”可查看具体报错）。";

            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                NativeErrorCode = proc.ExitCode,
                Phase = OperationPhase.Verified,
                Advice = buildAdvice,
                Detail = string.IsNullOrWhiteSpace(stdErr) ? $"Media build script exited with {proc.ExitCode}." : stdErr.Trim()
            });
        }

        progress?.Report(new MediaPreparationProgress("正在完整核验新生成的救援启动文件与独立校验码…", 88));
        string independentDigest = (await File.ReadAllTextAsync(digestPath, cancellationToken).ConfigureAwait(false)).Trim();
        if (independentDigest.Length > 64)
        {
            independentDigest = independentDigest.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
        }

        VerifiedMediaPayload verified = await Task.Run(
            () => _payloadVerifier.VerifyPayloadDirectory(payloadDir, independentDigest),
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new MediaPreparationProgress("救援启动文件已就绪。", 100));
        return verified;
    }

    public Task<VerifiedMediaPayload> ImportAndVerifyPayloadAsync(
        string payloadDirectoryPath,
        string independentManifestSha256,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(independentManifestSha256) || independentManifestSha256.Trim().Length != 64)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Advice = "导入另一台电脑生成的救援启动目录时，必须粘贴构建时生成的完整 64 位独立校验码。",
                Detail = "Independent 64-character manifest digest is required when importing an external payload directory."
            });
        }

        return Task.Run(
            () => _payloadVerifier.VerifyPayloadDirectory(payloadDirectoryPath, independentManifestSha256.Trim()),
            cancellationToken);
    }

    public MediaUsbScanSnapshot ScanUsbCandidates(string? activePayloadDirectory)
    {
        DeviceSnapshot snapshot = _deviceEnumerator.Enumerate();

        IReadOnlyList<int> runningDisks = ResolveDiskNumbersForPath(snapshot, AppContext.BaseDirectory);
        IReadOnlyList<int> tempDisks = ResolveDiskNumbersForPath(snapshot, Path.GetTempPath());
        IReadOnlyList<int> payloadDisks = !string.IsNullOrWhiteSpace(activePayloadDirectory)
            ? ResolveDiskNumbersForPath(snapshot, activePayloadDirectory)
            : [];

        var candidates = new List<MediaUsbCandidateViewModel>();
        var allDetectedBackups = new List<DetectedBackupLocation>();

        foreach (DiskInfo disk in snapshot.Disks.Where(d => d.BusType == StorageBusType.Usb).OrderBy(d => d.DiskNumber))
        {
            UsbCandidateInspectionResult inspection = _candidateInspector.InspectCandidateDisk(
                snapshot,
                disk.DiskNumber,
                runningDisks,
                tempDisks,
                payloadDisks);

            foreach (DetectedBackupLocation b in inspection.DetectedBackups)
            {
                allDetectedBackups.Add(b);
            }

            string model = string.IsNullOrWhiteSpace(disk.Model) ? $"USB 存储设备 #{disk.DiskNumber}" : disk.Model.Trim();
            string title = $"{model} · {FormatBytes(disk.SizeBytes)}";
            string serial = FormatMaskedSerialSummary(disk.UniqueId);

            (string partSummary, IReadOnlyList<DiskBarSegmentViewModel> segments) = BuildUsbExistingPartitionPresentation(
                snapshot,
                disk,
                inspection.IsEligible);

            candidates.Add(new MediaUsbCandidateViewModel(
                DiskNumber: disk.DiskNumber,
                DisplayTitle: title,
                SerialSummary: serial,
                ExistingPartitionsSummary: partSummary,
                IsEligible: inspection.IsEligible,
                RejectionReason: inspection.RejectionError?.Detail,
                ExistingSegments: segments));
        }

        return new MediaUsbScanSnapshot(
            Snapshot: snapshot,
            Candidates: candidates,
            AllDetectedBackups: allDetectedBackups,
            RunningProgramDiskNumbers: runningDisks,
            TemporaryWorkingDiskNumbers: tempDisks,
            PayloadSourceDiskNumbers: payloadDisks);
    }

    public async Task<UsbMediaWriteResult> ExecuteUsbWriteAsync(
        DeviceSnapshot confirmedSnapshot,
        VerifiedMediaPayload verifiedPayload,
        string? independentExpectedManifestSha256,
        OperationPlan usbPlan,
        Confirmation confirmation,
        IProgress<UsbWriteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmedSnapshot);
        ArgumentNullException.ThrowIfNull(verifiedPayload);
        ArgumentNullException.ThrowIfNull(usbPlan);
        ArgumentNullException.ThrowIfNull(confirmation);

        int usbDiskNumber = usbPlan.Steps[0].Target.DiskNumber;
        string tempLogDir = Path.Combine(Path.GetTempPath(), "SysBackLogs");
        string logPath = Path.Combine(tempLogDir, $"usb-media-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl");

        VolumeInfo? logVol = TryFindVolumeByPath(confirmedSnapshot, tempLogDir);
        using FileBackedOperationJournal journal = FileBackedOperationJournal.CreateWithMemoryFallback(
            journalFilePath: logPath,
            plan: usbPlan,
            logVolumeExtents: logVol?.DiskExtents,
            isLogVolumeReadOnly: logVol?.IsReadOnly ?? false);

        var contextProvider = new FixedConfirmationContextProvider(
            confirmedSnapshot,
            new ConfirmedSourceIdentity.MediaPayload(verifiedPayload.Identity));

        var storageBackend = new WmiWin32StorageExecutionBackend(_deviceEnumerator);
        var storageExecutor = new WindowsStorageExecutor(storageBackend, contextProvider, journal);
        var volumeAccess = new Win32UsbVolumeAccessBackend();
        var bcdChecker = new Win32BcdPortabilityChecker();

        var writer = new UsbMediaWriter(
            storageExecutor,
            _payloadVerifier,
            volumeAccess,
            bcdChecker,
            journal);

        _ = usbDiskNumber;
        return await Task.Run(
            () => writer.WriteAndVerifyAsync(
                verifiedPayload,
                independentExpectedManifestSha256,
                usbPlan,
                confirmation,
                progress,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<BrowserVolumeItem> GetBrowsableLocalVolumes()
    {
        DeviceSnapshot snapshot = _deviceEnumerator.Enumerate();
        var items = new List<BrowserVolumeItem>();

        foreach (VolumeInfo vol in snapshot.Volumes.Where(v => v.DriveLetter is not null).OrderBy(v => v.DriveLetter))
        {
            char dl = char.ToUpperInvariant(vol.DriveLetter!.Value);
            string root = $"{dl}:\\";
            string label = string.IsNullOrWhiteSpace(vol.Label) ? "本地分区" : vol.Label.Trim();
            bool selectable = !vol.IsOffline && vol.BitLockerState != BitLockerState.Locked && !string.IsNullOrWhiteSpace(vol.FileSystem);
            string display = $"{dl}: ({label} · {FormatBytes(vol.SizeBytes ?? 0)})";
            items.Add(new BrowserVolumeItem(root, display, selectable));
        }

        return items;
    }

    public IReadOnlyList<string> ListSubdirectoriesSafe(string parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath) || !Directory.Exists(parentPath))
        {
            return [];
        }

        var names = new List<string>();
        try
        {
            var dirInfo = new DirectoryInfo(parentPath);
            foreach (DirectoryInfo sub in dirInfo.EnumerateDirectories("*", new EnumerationOptions
                     {
                         RecurseSubdirectories = false,
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.System
                     }))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                names.Add(sub.Name);
            }
        }
        catch
        {
            return [];
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    public BrowserFileSystemCallbacks CreateFileBrowserCallbacks(bool allowManagement) =>
        new(
            ListEntries: (dir, includeHidden) => SysBack.Windows.Files.SafeLocalFileBrowserService
                .ListEntriesSafe(dir, includeHidden, hidePartialTempDirs: true)
                .Select(e => new BrowserFileSystemEntry(
                    e.Name,
                    e.FullPath,
                    e.IsDirectory ? BrowserEntryKind.Directory : BrowserEntryKind.File,
                    e.SizeBytes,
                    e.ModifiedLocal,
                    e.IsHiddenOrSystem,
                    e.IsReparsePoint))
                .ToArray(),
            CreateDirectory: allowManagement
                ? (parent, name) =>
                {
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.CreateDirectorySafe(parent, name);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            RenameEntry: allowManagement
                ? (path, newName) =>
                {
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.RenameEntrySafe(path, newName);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null,
            DeleteEntry: allowManagement
                ? (path, isDir) =>
                {
                    SysBack.Windows.Files.LocalFileBrowserResult r = SysBack.Windows.Files.SafeLocalFileBrowserService.DeleteEntrySafe(path, isDir);
                    return new BrowserOperationResult(r.Succeeded, r.ErrorMessage, r.ResultPath);
                }
                : null);

    public void RestartToAdvancedBootMenu()
    {
        string shutdownExe = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
        var psi = new ProcessStartInfo
        {
            FileName = shutdownExe,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/r");
        psi.ArgumentList.Add("/o");
        psi.ArgumentList.Add("/t");
        psi.ArgumentList.Add("0");

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.BootRepairRequired,
                Phase = OperationPhase.Verified,
                Advice = "您可以手动按住键盘 Shift 键并点击 Windows 开始菜单中的“重启”，进入蓝色高级启动菜单后选择“使用设备”。",
                Detail = "Failed to start shutdown.exe /r /o /t 0."
            });
        }
    }

    private static (string Summary, IReadOnlyList<DiskBarSegmentViewModel> Segments) BuildUsbExistingPartitionPresentation(
        DeviceSnapshot snapshot,
        DiskInfo disk,
        bool isEligible)
    {
        if (disk.Partitions.Count == 0)
        {
            var emptySeg = new DiskBarSegmentViewModel(
                "尚未分区的空白空间",
                FormatBytes(disk.SizeBytes),
                Math.Max(1, disk.SizeBytes),
                isEligible ? DiskSegmentImpactKind.Cleared : DiskSegmentImpactKind.Preserved);
            return ("空白设备（无现有分区）", [emptySeg]);
        }

        var parts = new List<string>();
        var segments = new List<DiskBarSegmentViewModel>();
        DiskSegmentImpactKind impact = isEligible ? DiskSegmentImpactKind.Cleared : DiskSegmentImpactKind.Preserved;

        foreach (PartitionInfo p in disk.Partitions.OrderBy(x => x.OffsetBytes))
        {
            VolumeInfo? vol = snapshot.Volumes.FirstOrDefault(v =>
                v.DiskExtents.Any(e => e.DiskNumber == disk.DiskNumber && e.OffsetBytes == p.OffsetBytes));

            string name = vol?.DriveLetter is char dl
                ? $"{char.ToUpperInvariant(dl)}: {(string.IsNullOrWhiteSpace(vol.Label) ? "分区" : vol.Label.Trim())}"
                : $"分区 #{p.PartitionNumber}";

            string sizeText = FormatBytes(p.LengthBytes);
            parts.Add($"{name} ({sizeText})");
            segments.Add(new DiskBarSegmentViewModel(name, sizeText, Math.Max(1, p.LengthBytes), impact));
        }

        string summary = string.Join("、", parts);
        if (isEligible)
        {
            summary += " · 未发现系统备份";
        }

        return (summary, segments);
    }

    private static IReadOnlyList<int> ResolveDiskNumbersForPath(DeviceSnapshot snapshot, string path)
    {
        VolumeInfo? vol = TryFindVolumeByPath(snapshot, path);
        if (vol is null)
        {
            return [];
        }

        return vol.DiskExtents.Select(e => e.DiskNumber).Distinct().OrderBy(n => n).ToArray();
    }

    private static VolumeInfo? TryFindVolumeByPath(DeviceSnapshot snapshot, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }

        // Prefer longest matching mount point or drive root
        return snapshot.Volumes
            .SelectMany(v =>
            {
                var roots = new List<string>();
                if (v.DriveLetter is char dl)
                {
                    roots.Add($"{char.ToUpperInvariant(dl)}:\\");
                }

                roots.AddRange(v.MountPoints);
                return roots.Select(r => (Volume: v, Root: r.EndsWith('\\') ? r : r + "\\"));
            })
            .Where(x => full.StartsWith(x.Root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Root.Length)
            .Select(x => x.Volume)
            .FirstOrDefault();
    }

    private static string LocatePeBuildScriptPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, @"pe\Build-SysBackPeMedia.ps1"),
            Path.Combine(AppContext.BaseDirectory, @"build\pe\Build-SysBackPeMedia.ps1")
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                return Path.GetFullPath(c);
            }
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string siblingPeCandidate = Path.Combine(dir.FullName, @"pe\Build-SysBackPeMedia.ps1");
            if (File.Exists(siblingPeCandidate))
            {
                return siblingPeCandidate;
            }

            string repoCandidate = Path.Combine(dir.FullName, @"build\pe\Build-SysBackPeMedia.ps1");
            if (File.Exists(repoCandidate))
            {
                return repoCandidate;
            }

            dir = dir.Parent;
        }

        throw new SysBackException(new SysBackError
        {
            Id = SysBackErrorId.BackupInvalid,
            Phase = OperationPhase.Verified,
            Detail = "未找到救援介质构建脚本 Build-SysBackPeMedia.ps1。"
        });
    }

    private static string LocateRePublishDirectory()
    {
        string? rawReDir = null;
        string bundled = Path.Combine(AppContext.BaseDirectory, "RE");
        if (File.Exists(Path.Combine(bundled, "SysBack.RE.exe")))
        {
            rawReDir = bundled;
        }
        else
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string siblingRe = Path.Combine(dir.FullName, "RE");
                if (File.Exists(Path.Combine(siblingRe, "SysBack.RE.exe")))
                {
                    rawReDir = siblingRe;
                    break;
                }

                string pub = Path.Combine(dir.FullName, @"src\SysBack.RE\bin\Release\net10.0-windows\win-x64\publish");
                if (File.Exists(Path.Combine(pub, "SysBack.RE.exe")))
                {
                    rawReDir = pub;
                    break;
                }

                string bin = Path.Combine(dir.FullName, @"src\SysBack.RE\bin\Release\net10.0-windows\win-x64");
                if (File.Exists(Path.Combine(bin, "SysBack.RE.exe")))
                {
                    rawReDir = bin;
                    break;
                }

                dir = dir.Parent;
            }
        }

        if (rawReDir is not null)
        {
            return EnsureHydratedRePublishDirectory(
                rawReDir,
                AppContext.BaseDirectory,
                AdkProvisioningService.GetUnifiedTempCacheRoot());
        }

        throw new SysBackException(new SysBackError
        {
            Id = SysBackErrorId.BackupInvalid,
            Phase = OperationPhase.Verified,
            Advice = "未找到救援环境程序目录（SysBack.RE.exe），请确认程序发布包完整，或导入已生成的救援启动目录。",
            Detail = "SysBack.RE publish directory not found."
        });
    }

    public static string EnsureHydratedRePublishDirectory(
        string reSourceDir,
        string appRuntimeDirectory,
        string cacheRootDirectory)
    {
        if (File.Exists(Path.Combine(reSourceDir, "coreclr.dll")) &&
            File.Exists(Path.Combine(reSourceDir, "System.Windows.Forms.dll")))
        {
            return reSourceDir;
        }

        if (!File.Exists(Path.Combine(appRuntimeDirectory, "coreclr.dll")) ||
            !File.Exists(Path.Combine(appRuntimeDirectory, "System.Windows.Forms.dll")))
        {
            return reSourceDir;
        }

        string keyInput = $"{HashFileOrZero(Path.Combine(reSourceDir, "SysBack.RE.exe"))}|{HashFileOrZero(Path.Combine(reSourceDir, "SysBack.RE.dll"))}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyInput))).ToLowerInvariant()[..12];
        string hydratedDir = Path.Combine(cacheRootDirectory, "HydratedRE", key);

        if (File.Exists(Path.Combine(hydratedDir, "SysBack.RE.exe")) &&
            File.Exists(Path.Combine(hydratedDir, "coreclr.dll")) &&
            File.Exists(Path.Combine(hydratedDir, "System.Windows.Forms.dll")))
        {
            return hydratedDir;
        }

        if (Directory.Exists(hydratedDir))
        {
            Directory.Delete(hydratedDir, recursive: true);
        }

        Directory.CreateDirectory(hydratedDir);
        CopySharedDotNetRuntimeExcludingAppAndVss(appRuntimeDirectory, hydratedDir, isTopLevel: true);

        foreach (string reFile in Directory.EnumerateFiles(reSourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var fi = new FileInfo(reFile);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 ||
                fi.Name.Contains("vss", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(reFile, Path.Combine(hydratedDir, fi.Name), overwrite: true);
        }

        return hydratedDir;
    }

    private static void CopySharedDotNetRuntimeExcludingAppAndVss(string sourceDir, string destDir, bool isTopLevel)
    {
        Directory.CreateDirectory(destDir);

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var fi = new FileInfo(file);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            if (fi.Name.StartsWith("SysBack.App.", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Equals("SysBack.App", StringComparison.OrdinalIgnoreCase) ||
                fi.Name.Contains("vss", StringComparison.OrdinalIgnoreCase) ||
                fi.Extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(destDir, fi.Name), overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var di = new DirectoryInfo(subDir);
            if ((di.Attributes & FileAttributes.ReparsePoint) != 0 ||
                di.Name.Contains("vss", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (isTopLevel &&
                (di.Name.Equals("RE", StringComparison.OrdinalIgnoreCase) ||
                 di.Name.Equals("pe", StringComparison.OrdinalIgnoreCase) ||
                 di.Name.Equals("PostRestore", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            CopySharedDotNetRuntimeExcludingAppAndVss(subDir, Path.Combine(destDir, di.Name), isTopLevel: false);
        }
    }

    private static string? TryLocatePostRestorePublishDirectory()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "PostRestore");
        if (Directory.Exists(bundled))
        {
            return bundled;
        }

        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "SysBack.App.exe")))
        {
            return AppContext.BaseDirectory;
        }

        return null;
    }

    private static string FormatMaskedSerialSummary(string? uniqueId)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return "未报告序列号";
        }

        string trimmed = uniqueId.Trim();
        return trimmed.Length <= 4
            ? "****"
            : $"****{trimmed[^4..]}";
    }

    internal static string FormatBytes(long bytes)
    {
        const double gib = 1024.0 * 1024.0 * 1024.0;
        const double mib = 1024.0 * 1024.0;
        return bytes >= 1024L * 1024L * 1024L
            ? $"{bytes / gib:F1} GB"
            : $"{Math.Max(1.0, bytes / mib):F0} MB";
    }

    private static string ComputeLocalMediaBuildCacheKey(
        AdkDetectionResult adk,
        string buildScriptPath,
        string rePublishDir,
        string? postRestoreDir,
        string? optionalDriversDirectory,
        bool use2023BootSignature)
    {
        var sb = new StringBuilder();
        sb.Append("adk=").Append(adk.AdkVersion).Append('|');
        sb.Append("pe=").Append(adk.WinPeVersion).Append('|');
        sb.Append("boot2023=").Append(use2023BootSignature).Append('|');
        sb.Append("ps1=").Append(HashFileOrZero(buildScriptPath)).Append('|');
        string? scriptDir = Path.GetDirectoryName(buildScriptPath);
        if (!string.IsNullOrWhiteSpace(scriptDir))
        {
            sb.Append("psm1=").Append(HashFileOrZero(Path.Combine(scriptDir, "SysBack.PeBuild.psm1"))).Append('|');
        }

        sb.Append("re=").Append(HashFileOrZero(Path.Combine(rePublishDir, "SysBack.RE.dll"))).Append('|');
        sb.Append("reCore=").Append(HashFileOrZero(Path.Combine(rePublishDir, "SysBack.Core.dll"))).Append('|');
        sb.Append("reWin=").Append(HashFileOrZero(Path.Combine(rePublishDir, "SysBack.Windows.dll"))).Append('|');
        sb.Append("reUi=").Append(HashFileOrZero(Path.Combine(rePublishDir, "SysBack.UI.dll"))).Append('|');
        if (!string.IsNullOrWhiteSpace(postRestoreDir))
        {
            sb.Append("post=").Append(HashFileOrZero(Path.Combine(postRestoreDir, "SysBack.App.dll"))).Append('|');
            sb.Append("postVss=").Append(HashFileOrZero(Path.Combine(postRestoreDir, "SysBack.Vss.Native.dll"))).Append('|');
        }

        if (!string.IsNullOrWhiteSpace(optionalDriversDirectory) && Directory.Exists(optionalDriversDirectory))
        {
            foreach (string inf in Directory.EnumerateFiles(optionalDriversDirectory, "*.inf", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append("drv=").Append(Path.GetFileName(inf)).Append(':').Append(HashFileOrZero(inf)).Append('|');
            }
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(digest).ToLowerInvariant()[..16];
    }

    private static string HashFileOrZero(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "missing";
            }

            using FileStream fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch
        {
            return "unreadable";
        }
    }

    private static void TryPruneOldMediaBuildCaches(string mediaCacheBase, string keepCacheKey)
    {
        try
        {
            if (Directory.Exists(mediaCacheBase))
            {
                foreach (string dir in Directory.EnumerateDirectories(mediaCacheBase))
                {
                    if (!string.Equals(Path.GetFileName(dir), keepCacheKey, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            Directory.Delete(dir, recursive: true);
                        }
                        catch
                        {
                            // ignore locked cache dir
                        }
                    }
                }
            }

            foreach (string legacyDir in Directory.EnumerateDirectories(Path.GetTempPath(), "SysBackLocalMedia_*"))
            {
                try
                {
                    Directory.Delete(legacyDir, recursive: true);
                }
                catch
                {
                    // ignore locked legacy dir
                }
            }
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    private sealed class FixedConfirmationContextProvider(
        DeviceSnapshot snapshot,
        ConfirmedSourceIdentity sourceIdentity) : IStorageConfirmationContextProvider
    {
        public (DeviceSnapshot BaselineSnapshot, ConfirmedSourceIdentity CurrentSourceIdentity) GetActiveContext() =>
            (snapshot, sourceIdentity);
    }
}
