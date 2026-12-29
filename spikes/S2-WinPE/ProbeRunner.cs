using System.Diagnostics;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;

namespace S2WinPeProbe;

internal static class ProbeRunner
{
    public const string ExpectedMediaId = "sysback-s2-winpe-20261229";
    public const string MediaMarkerRelativePath = @"SysBack\media-marker.json";
    public const string BootWimRelativePath = @"sources\boot.wim";

    public static Dictionary<string, object?> ExecuteAllChecks(Form hostForm, Action<string> logStatus)
    {
        var report = new Dictionary<string, object?>
        {
            ["executedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["osVersion"] = Environment.OSVersion.VersionString,
            ["dotnetVersion"] = Environment.Version.ToString(),
            ["processArch"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["systemDirectory"] = Environment.SystemDirectory
        };

        // Locate writable BackupStore volume (outside Disk 0 system disk & outside optical boot media)
        string backupStoreRoot = FindBackupStoreRoot();
        string outDir = Path.Combine(backupStoreRoot, "S2Out");
        Directory.CreateDirectory(outDir);

        logStatus("1/8 正在检查 WinForms 窗口、简体中文字体与高分屏 DPI...");
        report["check1_winformsFontsDpi"] = RunSafe(() =>
            hostForm.InvokeRequired
                ? hostForm.Invoke(() => CheckWinFormsFontsAndDpi(hostForm))
                : CheckWinFormsFontsAndDpi(hostForm));

        logStatus("2/8 正在扫描 WinPE 系统 DLL 可用性矩阵...");
        report["check2_systemDllMatrix"] = RunSafe(CheckSystemDllMatrix);

        logStatus("3/8 正在对比 Microsoft.Management.Infrastructure 与 System.Management 查询 Storage WMI...");
        report["check3_storageWmiComparison"] = RunSafe(CheckStorageWmiBothLibraries);

        logStatus("4/8 正在测试 Win32_EncryptableVolume 解锁 BitLocker 加密测试卷...");
        report["check4_bitlockerUnlock"] = RunSafe(() => CheckBitLockerUnlock(backupStoreRoot));

        logStatus("5/8 正在测试 X:\\Windows\\System32\\wimgapi.dll 加载与捕获还原...");
        report["check5_wimgapiInWinPe"] = RunSafe(() => CheckWimgapiRoundTrip(outDir));

        logStatus("6/8 正在测量 X: 可用空间、物理内存与进程内存占用...");
        report["check6_scratchSpaceAndMemory"] = RunSafe(CheckScratchSpaceAndMemory);

        logStatus("7/8 正在执行 wpeutil UpdateBootInfo 并核验 UEFI/SecureBoot 与光驱启动源识别...");
        report["check7_firmwareSecureBootAndBootSource"] = RunSafe(() => CheckFirmwareAndBootSourceResolution(backupStoreRoot));

        logStatus("8/8 正在核验日志、暂存与启动分区留档位于计划写入范围之外...");
        report["check8_outOfScopeArtifacts"] = RunSafe(() => CheckOutOfScopePlacement(backupStoreRoot, outDir));

        report["outputDirectoryOnBackupVolume"] = outDir;
        return report;
    }

    private static Dictionary<string, object?> RunSafe(Func<Dictionary<string, object?>> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["unhandledCheckException"] = ex.GetType().FullName,
                ["message"] = ex.Message,
                ["stackTrace"] = ex.StackTrace
            };
        }
    }

    public static string FindBackupStoreRoot()
    {
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            if (d.DriveType == DriveType.Fixed &&
                d.IsReady &&
                !d.Name.StartsWith("X:", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.VolumeLabel, "BackupStore", StringComparison.OrdinalIgnoreCase))
            {
                return d.RootDirectory.FullName;
            }
        }

        throw new InvalidOperationException("BackupStore writable volume not found in WinPE.");
    }

    private static Dictionary<string, object?> CheckWinFormsFontsAndDpi(Form form)
    {
        using var fontCollection = new InstalledFontCollection();
        string[] allFonts = fontCollection.Families.Select(f => f.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] cjkMatches = allFonts
            .Where(n =>
                n.Contains("YaHei", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("雅黑", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("SimSun", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("宋体", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("SimHei", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("黑体", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("MingLiU", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Gothic", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        bool chineseGlyphDistinct = VerifyChineseGlyphNotTofuBox(form.Font, out int diffPixels);
        Rectangle screenBounds = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;

        return new Dictionary<string, object?>
        {
            ["windowHandleCreated"] = form.IsHandleCreated,
            ["windowClientSize"] = $"{form.ClientSize.Width}x{form.ClientSize.Height}",
            ["primaryScreenBounds"] = $"{screenBounds.Width}x{screenBounds.Height}",
            ["deviceDpi"] = form.DeviceDpi,
            ["highDpiMode"] = Application.HighDpiMode.ToString(),
            ["defaultMessageBoxFont"] = SystemFonts.MessageBoxFont?.Name ?? "<null>",
            ["formFontName"] = form.Font.Name,
            ["installedFontCount"] = allFonts.Length,
            ["cjkFontFamilies"] = cjkMatches,
            ["installedFontFamiliesSample"] = allFonts.Take(40).ToArray(),
            ["chineseGlyphDistinctFromMissingTofuBox"] = chineseGlyphDistinct,
            ["chineseVsMissingGlyphDiffPixels"] = diffPixels
        };
    }

    private static bool VerifyChineseGlyphNotTofuBox(Font baseFont, out int diffPixels)
    {
        using var testFont = new Font(baseFont.FontFamily, 24f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bmpChinese = RenderSingleChar(testFont, "恢");
        using var bmpAnother = RenderSingleChar(testFont, "复");
        using var bmpMissing = RenderSingleChar(testFont, "\uFFFE");

        int diffVsMissing = CountDifferentPixels(bmpChinese, bmpMissing);
        int diffBetweenTwoChinese = CountDifferentPixels(bmpChinese, bmpAnother);
        diffPixels = Math.Min(diffVsMissing, diffBetweenTwoChinese);
        // If both '恢' and '复' rendered as the identical tofu box '□', diffBetweenTwoChinese would be 0!
        return diffBetweenTwoChinese > 30 && diffVsMissing > 30;
    }

    private static Bitmap RenderSingleChar(Font font, string text)
    {
        var bmp = new Bitmap(48, 48, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        TextRenderer.DrawText(g, text, font, new Point(4, 4), Color.Black);
        return bmp;
    }

    private static int CountDifferentPixels(Bitmap a, Bitmap b)
    {
        int diff = 0;
        for (int y = 0; y < a.Height; y++)
        {
            for (int x = 0; x < a.Width; x++)
            {
                if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb())
                {
                    diff++;
                }
            }
        }

        return diff;
    }

    private static Dictionary<string, object?> CheckSystemDllMatrix()
    {
        string[] probeDlls =
        [
            "kernel32.dll",
            "user32.dll",
            "gdi32.dll",
            "gdiplus.dll",
            "comctl32.dll",
            "uxtheme.dll",
            "dwmapi.dll",
            "imm32.dll",
            "shell32.dll",
            "shlwapi.dll",
            "comdlg32.dll",
            "explorerframe.dll",
            "ole32.dll",
            "oleaut32.dll",
            "oleacc.dll",
            "uiautomationcore.dll",
            "d2d1.dll",
            "dwrite.dll",
            "winspool.drv",
            "cldapi.dll",
            "wimgapi.dll",
            "mi.dll",
            "wbemcomn.dll",
            "fveapi.dll",
            "virtdisk.dll",
            "vssapi.dll"
        ];

        var present = new List<string>();
        var missing = new List<string>();

        foreach (string dll in probeDlls)
        {
            string fullPath = Path.Combine(Environment.SystemDirectory, dll);
            bool fileExists = File.Exists(fullPath);
            if (fileExists && NativeLibrary.TryLoad(fullPath, out IntPtr handle))
            {
                present.Add(dll);
                NativeLibrary.Free(handle);
            }
            else
            {
                missing.Add($"{dll} (fileExists={fileExists})");
            }
        }

        return new Dictionary<string, object?>
        {
            ["presentAndLoadable"] = present,
            ["missingOrUnloadable"] = missing
        };
    }

    private static Dictionary<string, object?> CheckStorageWmiBothLibraries()
    {
        var mmiResult = new Dictionary<string, object?>();
        try
        {
            var sw = Stopwatch.StartNew();
            using CimSession session = CimSession.Create(null);
            CimInstance[] disks = session.QueryInstances(@"root\Microsoft\Windows\Storage", "WQL", "SELECT * FROM MSFT_Disk").ToArray();
            CimInstance[] parts = session.QueryInstances(@"root\Microsoft\Windows\Storage", "WQL", "SELECT * FROM MSFT_Partition").ToArray();
            CimInstance[] vols = session.QueryInstances(@"root\Microsoft\Windows\Storage", "WQL", "SELECT * FROM MSFT_Volume").ToArray();
            sw.Stop();

            var diskSummaries = disks
                .OrderBy(d => Convert.ToUInt32(d.CimInstanceProperties["Number"].Value))
                .Select(d => new Dictionary<string, object?>
                {
                    ["number"] = d.CimInstanceProperties["Number"]?.Value,
                    ["sizeBytes"] = d.CimInstanceProperties["Size"]?.Value,
                    ["logicalSectorSize"] = d.CimInstanceProperties["LogicalSectorSize"]?.Value,
                    ["physicalSectorSize"] = d.CimInstanceProperties["PhysicalSectorSize"]?.Value,
                    ["busType"] = d.CimInstanceProperties["BusType"]?.Value,
                    ["partitionStyle"] = d.CimInstanceProperties["PartitionStyle"]?.Value,
                    ["isReadOnly"] = d.CimInstanceProperties["IsReadOnly"]?.Value
                })
                .ToArray();

            foreach (CimInstance c in disks.Concat(parts).Concat(vols))
            {
                c.Dispose();
            }

            mmiResult["succeeded"] = true;
            mmiResult["elapsedMs"] = sw.ElapsedMilliseconds;
            mmiResult["diskCount"] = disks.Length;
            mmiResult["partitionCount"] = parts.Length;
            mmiResult["volumeCount"] = vols.Length;
            mmiResult["disks"] = diskSummaries;
        }
        catch (Exception ex)
        {
            mmiResult["succeeded"] = false;
            mmiResult["exceptionType"] = ex.GetType().FullName;
            mmiResult["message"] = ex.Message;
        }

        var sysMgmtResult = new Dictionary<string, object?>();
        try
        {
            var sw = Stopwatch.StartNew();
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var diskSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Disk"));
            using ManagementObjectCollection disks = diskSearcher.Get();
            int diskCount = disks.Count;
            var diskSummaries = new List<Dictionary<string, object?>>();
            foreach (ManagementBaseObject d in disks)
            {
                diskSummaries.Add(new Dictionary<string, object?>
                {
                    ["number"] = d["Number"],
                    ["sizeBytes"] = d["Size"],
                    ["logicalSectorSize"] = d["LogicalSectorSize"],
                    ["physicalSectorSize"] = d["PhysicalSectorSize"],
                    ["busType"] = d["BusType"],
                    ["partitionStyle"] = d["PartitionStyle"]
                });
            }

            using var partSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Partition"));
            using ManagementObjectCollection parts = partSearcher.Get();
            int partCount = parts.Count;

            using var volSearcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Volume"));
            using ManagementObjectCollection vols = volSearcher.Get();
            int volCount = vols.Count;
            sw.Stop();

            sysMgmtResult["succeeded"] = true;
            sysMgmtResult["elapsedMs"] = sw.ElapsedMilliseconds;
            sysMgmtResult["diskCount"] = diskCount;
            sysMgmtResult["partitionCount"] = partCount;
            sysMgmtResult["volumeCount"] = volCount;
            sysMgmtResult["disks"] = diskSummaries.OrderBy(x => Convert.ToUInt32(x["number"])).ToArray();
        }
        catch (Exception ex)
        {
            sysMgmtResult["succeeded"] = false;
            sysMgmtResult["exceptionType"] = ex.GetType().FullName;
            sysMgmtResult["message"] = ex.Message;
        }

        return new Dictionary<string, object?>
        {
            ["microsoftManagementInfrastructure"] = mmiResult,
            ["systemManagement"] = sysMgmtResult
        };
    }

    private static Dictionary<string, object?> CheckBitLockerUnlock(string backupStoreRoot)
    {
        string configPath = Path.Combine(backupStoreRoot, @"S2Stage\s2-bitlocker-config.json");
        if (!File.Exists(configPath))
        {
            return new Dictionary<string, object?>
            {
                ["succeeded"] = false,
                ["reason"] = "Missing S2Stage\\s2-bitlocker-config.json on BackupStore."
            };
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath, Encoding.UTF8));
        string recoveryPassword = doc.RootElement.GetProperty("recoveryPassword").GetString()
            ?? throw new InvalidOperationException("Empty recoveryPassword in S2 test config.");
        string expectedMarkerContent = doc.RootElement.GetProperty("expectedMarker").GetString() ?? string.Empty;

        var result = new Dictionary<string, object?>
        {
            ["recoveryKeyRedacted"] = "<redacted-48-digit-key>"
        };

        // First try via Microsoft.Management.Infrastructure; if MMI fails to load, test via System.Management (and record both!)
        bool unlocked = false;
        string unlockedVolumeDeviceId = string.Empty;

        try
        {
            using CimSession session = CimSession.Create(null);
            CimInstance[] encVols = session.QueryInstances(
                @"root\CIMV2\Security\MicrosoftVolumeEncryption",
                "WQL",
                "SELECT * FROM Win32_EncryptableVolume").ToArray();

            result["mmiEncryptableVolumeCount"] = encVols.Length;
            foreach (CimInstance vol in encVols)
            {
                using (vol)
                {
                    CimMethodResult lockBefore = session.InvokeMethod(vol, "GetLockStatus", null);
                    uint lockStatusBefore = Convert.ToUInt32(lockBefore.OutParameters["LockStatus"].Value);
                    if (lockStatusBefore == 1) // 1 = Locked
                    {
                        unlockedVolumeDeviceId = vol.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? string.Empty;
                        result["initialLockStatus"] = lockStatusBefore;

                        var inParams = new CimMethodParametersCollection
                        {
                            CimMethodParameter.Create("NumericalPassword", recoveryPassword, Microsoft.Management.Infrastructure.CimType.String, CimFlags.In)
                        };
                        CimMethodResult unlockCall = session.InvokeMethod(vol, "UnlockWithNumericalPassword", inParams);
                        uint unlockRv = Convert.ToUInt32(unlockCall.ReturnValue.Value);

                        CimMethodResult lockAfter = session.InvokeMethod(vol, "GetLockStatus", null);
                        uint lockStatusAfter = Convert.ToUInt32(lockAfter.OutParameters["LockStatus"].Value);

                        result["unlockedVia"] = "Microsoft.Management.Infrastructure";
                        result["unlockReturnValue"] = unlockRv;
                        result["postUnlockLockStatus"] = lockStatusAfter;
                        unlocked = unlockRv == 0 && lockStatusAfter == 0;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result["mmiUnlockException"] = $"{ex.GetType().Name}: {ex.Message}";
        }

        // Also verify System.Management access to Win32_EncryptableVolume (and perform unlock if MMI didn't)
        try
        {
            var encScope = new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption");
            encScope.Connect();
            using var searcher = new ManagementObjectSearcher(encScope, new ObjectQuery("SELECT * FROM Win32_EncryptableVolume"));
            using ManagementObjectCollection vols = searcher.Get();
            result["systemManagementEncryptableVolumeCount"] = vols.Count;

            foreach (ManagementObject vol in vols)
            {
                using (vol)
                {
                    ManagementBaseObject lockOut = vol.InvokeMethod("GetLockStatus", null!, null!);
                    uint status = Convert.ToUInt32(lockOut["LockStatus"]);
                    if (!unlocked && status == 1)
                    {
                        unlockedVolumeDeviceId = vol["DeviceID"]?.ToString() ?? string.Empty;
                        result["initialLockStatus"] = status;

                        ManagementBaseObject inParams = vol.GetMethodParameters("UnlockWithNumericalPassword");
                        inParams["NumericalPassword"] = recoveryPassword;
                        ManagementBaseObject unlockOut = vol.InvokeMethod("UnlockWithNumericalPassword", inParams, null!);
                        uint rv = Convert.ToUInt32(unlockOut["ReturnValue"]);

                        ManagementBaseObject afterOut = vol.InvokeMethod("GetLockStatus", null!, null!);
                        uint statusAfter = Convert.ToUInt32(afterOut["LockStatus"]);

                        result["unlockedVia"] = "System.Management";
                        result["unlockReturnValue"] = rv;
                        result["postUnlockLockStatus"] = statusAfter;
                        unlocked = rv == 0 && statusAfter == 0;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            result["systemManagementUnlockException"] = $"{ex.GetType().Name}: {ex.Message}";
        }

        bool markerVerified = false;
        if (unlocked && !string.IsNullOrEmpty(unlockedVolumeDeviceId))
        {
            string volumeRoot = unlockedVolumeDeviceId.EndsWith('\\') ? unlockedVolumeDeviceId : unlockedVolumeDeviceId + @"\";
            string markerPath = volumeRoot + "S2_BITLOCKER_MARKER.txt";
            if (File.Exists(markerPath))
            {
                string actual = File.ReadAllText(markerPath, Encoding.UTF8).Trim();
                markerVerified = string.Equals(actual, expectedMarkerContent, StringComparison.Ordinal);
            }
        }

        result["succeeded"] = unlocked && markerVerified;
        result["markerFileVerifiedAfterUnlock"] = markerVerified;
        return result;
    }

    private static Dictionary<string, object?> CheckWimgapiRoundTrip(string outDir)
    {
        string wimgapiPath = Path.Combine(Environment.SystemDirectory, "wimgapi.dll");
        IntPtr lib = NativeLibrary.Load(wimgapiPath);
        string version = FileVersionInfo.GetVersionInfo(wimgapiPath).FileVersion ?? string.Empty;

        string workDir = Path.Combine(outDir, "WimProbe");
        string srcDir = Path.Combine(workDir, "Src");
        string tempDir = Path.Combine(workDir, "Temp");
        string applyDir = Path.Combine(workDir, "Applied");
        string wimPath = Path.Combine(workDir, "pe_roundtrip.wim");

        if (Directory.Exists(workDir))
        {
            Directory.Delete(workDir, recursive: true);
        }

        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(applyDir);

        string chineseFile = Path.Combine(srcDir, "救援环境中文样本.txt");
        byte[] payload = Encoding.UTF8.GetBytes("WINPE_WIMGAPI_ROUNDTRIP_OK_2026\n");
        File.WriteAllBytes(chineseFile, payload);
        string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        IntPtr hWim = WinPeNativeInterop.WIMCreateFile(
            wimPath,
            WinPeNativeInterop.GENERIC_READ | WinPeNativeInterop.GENERIC_WRITE,
            WinPeNativeInterop.CREATE_ALWAYS,
            0,
            WinPeNativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            throw new InvalidOperationException($"WIMCreateFile failed: {Marshal.GetLastWin32Error()}");
        }

        try
        {
            WinPeNativeInterop.WIMSetTemporaryPath(hWim, tempDir);
            IntPtr hCap = WinPeNativeInterop.WIMCaptureImage(hWim, srcDir, WinPeNativeInterop.WIM_FLAG_NO_RP_FIX);
            if (hCap == IntPtr.Zero)
            {
                throw new InvalidOperationException($"WIMCaptureImage failed: {Marshal.GetLastWin32Error()}");
            }

            WinPeNativeInterop.WIMCloseHandle(hCap);
        }
        finally
        {
            WinPeNativeInterop.WIMCloseHandle(hWim);
        }

        IntPtr hRead = WinPeNativeInterop.WIMCreateFile(
            wimPath,
            WinPeNativeInterop.GENERIC_READ,
            WinPeNativeInterop.OPEN_EXISTING,
            WinPeNativeInterop.WIM_FLAG_VERIFY,
            0,
            out _);
        try
        {
            WinPeNativeInterop.WIMSetTemporaryPath(hRead, tempDir);
            IntPtr hImg = WinPeNativeInterop.WIMLoadImage(hRead, 1);
            try
            {
                if (!WinPeNativeInterop.WIMApplyImage(hImg, applyDir, WinPeNativeInterop.WIM_FLAG_NO_RP_FIX | WinPeNativeInterop.WIM_FLAG_VERIFY))
                {
                    throw new InvalidOperationException($"WIMApplyImage failed: {Marshal.GetLastWin32Error()}");
                }
            }
            finally
            {
                WinPeNativeInterop.WIMCloseHandle(hImg);
            }
        }
        finally
        {
            WinPeNativeInterop.WIMCloseHandle(hRead);
        }

        string appliedChineseFile = Path.Combine(applyDir, "救援环境中文样本.txt");
        string actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(appliedChineseFile))).ToLowerInvariant();
        Directory.Delete(workDir, recursive: true);
        _ = lib;

        return new Dictionary<string, object?>
        {
            ["loadedFromSystemDirectory"] = wimgapiPath,
            ["fileVersion"] = version,
            ["captureAndApplySucceeded"] = actualSha == expectedSha,
            ["chineseFilenameRoundTripSha256Match"] = actualSha == expectedSha
        };
    }

    private static Dictionary<string, object?> CheckScratchSpaceAndMemory()
    {
        var xDrive = new DriveInfo(@"X:\");
        var mem = new WinPeNativeInterop.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<WinPeNativeInterop.MEMORYSTATUSEX>()
        };
        WinPeNativeInterop.GlobalMemoryStatusEx(ref mem);

        using Process self = Process.GetCurrentProcess();
        self.Refresh();

        return new Dictionary<string, object?>
        {
            ["xDriveTotalBytes"] = xDrive.TotalSize,
            ["xDriveTotalMiB"] = Math.Round(xDrive.TotalSize / (1024.0 * 1024.0), 2),
            ["xDriveAvailableFreeBytes"] = xDrive.AvailableFreeSpace,
            ["xDriveAvailableFreeMiB"] = Math.Round(xDrive.AvailableFreeSpace / (1024.0 * 1024.0), 2),
            ["totalPhysicalRamMiB"] = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0), 2),
            ["availablePhysicalRamMiB"] = Math.Round(mem.ullAvailPhys / (1024.0 * 1024.0), 2),
            ["memoryLoadPercent"] = mem.dwMemoryLoad,
            ["probeProcessWorkingSetMiB"] = Math.Round(self.WorkingSet64 / (1024.0 * 1024.0), 2),
            ["probeProcessPrivateBytesMiB"] = Math.Round(self.PrivateMemorySize64 / (1024.0 * 1024.0), 2),
            ["probeProcessPeakWorkingSetMiB"] = Math.Round(self.PeakWorkingSet64 / (1024.0 * 1024.0), 2),
            ["managedHeapMiB"] = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 2)
        };
    }

    private static Dictionary<string, object?> CheckFirmwareAndBootSourceResolution(string backupStoreRoot)
    {
        // Execute wpeutil UpdateBootInfo
        int wpeutilExitCode = -1;
        string wpeutilPath = Path.Combine(Environment.SystemDirectory, "wpeutil.exe");
        if (File.Exists(wpeutilPath))
        {
            using Process p = Process.Start(new ProcessStartInfo(wpeutilPath, "UpdateBootInfo")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            p.WaitForExit();
            wpeutilExitCode = p.ExitCode;
        }

        using RegistryKey? ctrlKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control");
        object? fwTypeRaw = ctrlKey?.GetValue("PEFirmwareType");
        string? peBootType = ctrlKey?.GetValue("PEBootType") as string;
        string? ramdiskSourceDrive = ctrlKey?.GetValue("PEBootRamdiskSourceDrive") as string;
        string? systemStartOptions = ctrlKey?.GetValue("SystemStartOptions") as string;

        // Query UEFI SecureBoot firmware variable
        bool privEnabled = WinPeNativeInterop.TryEnablePrivilege("SeSystemEnvironmentPrivilege");
        byte[] sbBuf = new byte[4];
        uint sbRead = WinPeNativeInterop.GetFirmwareEnvironmentVariableW(
            "SecureBoot",
            "{8be4df61-93ca-11d2-aa0d-00e098032b8c}",
            sbBuf,
            (uint)sbBuf.Length);
        int sbWin32Err = sbRead == 0 ? Marshal.GetLastWin32Error() : 0;
        bool secureBootEnabled = sbRead >= 1 && sbBuf[0] == 1;

        // Subtest 7A: Normal optical boot source resolution (even with PEBootRamdiskSourceDrive missing!)
        BootSourceResolution normalRes = ResolveOpticalOrRemovableBootSource(peBootType, ramdiskSourceDrive, ExpectedMediaId);

        // Subtest 7B: Temporarily unmount optical drive letter (testing pure Volume GUID resolution with zero drive letter!)
        BootSourceResolution noDriveLetterRes = normalRes;
        string? savedOpticalMount = normalRes.MatchedVolume?.MountPoints.FirstOrDefault();
        string? savedOpticalVolGuid = normalRes.MatchedVolume?.VolumeGuidPath;
        bool unmountedTemporarily = false;
        bool remountedCleanly = false;
        if (!string.IsNullOrEmpty(savedOpticalMount) && !string.IsNullOrEmpty(savedOpticalVolGuid))
        {
            if (WinPeNativeInterop.DeleteVolumeMountPointW(savedOpticalMount))
            {
                unmountedTemporarily = true;
                try
                {
                    noDriveLetterRes = ResolveOpticalOrRemovableBootSource(peBootType, null, ExpectedMediaId);
                }
                finally
                {
                    remountedCleanly = WinPeNativeInterop.SetVolumeMountPointW(savedOpticalMount, savedOpticalVolGuid);
                }
            }
        }

        // Subtest 7C: Zero matching candidates (unknown source -> diagnostics-only, writes disabled)
        BootSourceResolution zeroCandidateRes = ResolveOpticalOrRemovableBootSource(peBootType, null, "non-existent-media-id");

        // Subtest 7D: Multiple candidates conflict (decoy media marker + boot.wim stub on another volume -> diagnostics-only!)
        string decoyMarker = Path.Combine(backupStoreRoot, MediaMarkerRelativePath);
        string decoyWim = Path.Combine(backupStoreRoot, BootWimRelativePath);
        BootSourceResolution multiCandidateRes;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(decoyMarker)!);
            Directory.CreateDirectory(Path.GetDirectoryName(decoyWim)!);
            File.WriteAllText(decoyMarker, JsonSerializer.Serialize(new { mediaId = ExpectedMediaId }), Encoding.UTF8);
            File.WriteAllBytes(decoyWim, [0x4D, 0x53, 0x57, 0x49, 0x4D, 0x00, 0x00, 0x00]);

            // Allow scanning all volumes with matching marker + boot.wim when testing multi-candidate ambiguity
            multiCandidateRes = ResolveOpticalOrRemovableBootSource(
                "Ramdisk:SourceUnidentified",
                null,
                ExpectedMediaId,
                allowAnyVolumeTypeForConflictTest: true);
        }
        finally
        {
            try
            {
                if (File.Exists(decoyMarker))
                {
                    File.Delete(decoyMarker);
                }

                if (File.Exists(decoyWim))
                {
                    File.Delete(decoyWim);
                }

                string sysBackDir = Path.Combine(backupStoreRoot, "SysBack");
                if (Directory.Exists(sysBackDir) && !Directory.EnumerateFileSystemEntries(sysBackDir).Any())
                {
                    Directory.Delete(sysBackDir);
                }

                string sourcesDir = Path.Combine(backupStoreRoot, "sources");
                if (Directory.Exists(sourcesDir) && !Directory.EnumerateFileSystemEntries(sourcesDir).Any())
                {
                    Directory.Delete(sourcesDir);
                }
            }
            catch
            {
                // Ignore cleanup error
            }
        }

        return new Dictionary<string, object?>
        {
            ["wpeutilUpdateBootInfoExitCode"] = wpeutilExitCode,
            ["peFirmwareType"] = fwTypeRaw is int fwInt ? $"0x{fwInt:X}" : (fwTypeRaw?.ToString() ?? "<missing>"),
            ["isUefiFirmware"] = fwTypeRaw is int i && i == 2,
            ["peBootType"] = peBootType ?? "<missing>",
            ["peBootRamdiskSourceDrive"] = ramdiskSourceDrive ?? "<missing>",
            ["systemStartOptions"] = systemStartOptions ?? "<missing>",
            ["seSystemEnvironmentPrivilegeEnabled"] = privEnabled,
            ["uefiSecureBootEnabled"] = secureBootEnabled,
            ["uefiSecureBootWin32Error"] = sbWin32Err,
            ["caseA_opticalBootWithoutSourceDriveKey"] = FormatResolution(normalRes),
            ["caseB_opticalBootWithDriveLetterRemoved"] = new Dictionary<string, object?>
            {
                ["driveLetterTemporarilyRemoved"] = unmountedTemporarily,
                ["driveLetterRestoredAfterCheck"] = remountedCleanly,
                ["resolution"] = FormatResolution(noDriveLetterRes)
            },
            ["caseC_zeroCandidatesUnknownSource"] = FormatResolution(zeroCandidateRes),
            ["caseD_multipleCandidatesConflict"] = FormatResolution(multiCandidateRes)
        };
    }

    private static BootSourceResolution ResolveOpticalOrRemovableBootSource(
        string? peBootType,
        string? ramdiskSourceDrive,
        string expectedMediaId,
        bool allowAnyVolumeTypeForConflictTest = false)
    {
        const uint DRIVE_CDROM = 5;
        bool expectOptical = string.Equals(peBootType, "Ramdisk:OpticalDrive", StringComparison.OrdinalIgnoreCase);

        List<VolumeRawEntry> allVolumes = WinPeNativeInterop.EnumerateAllVolumesWin32();
        var matches = new List<VolumeRawEntry>();

        foreach (VolumeRawEntry vol in allVolumes)
        {
            // Exclude X:\ RAM disk itself
            if (vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (expectOptical && !allowAnyVolumeTypeForConflictTest && vol.DriveType != DRIVE_CDROM)
            {
                continue;
            }

            string markerPath = vol.VolumeGuidPath + MediaMarkerRelativePath;
            string bootWimPath = vol.VolumeGuidPath + BootWimRelativePath;

            if (!File.Exists(markerPath) || !File.Exists(bootWimPath))
            {
                continue;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(markerPath, Encoding.UTF8));
                string? id = doc.RootElement.TryGetProperty("mediaId", out JsonElement prop) ? prop.GetString() : null;
                if (string.Equals(id, expectedMediaId, StringComparison.Ordinal))
                {
                    matches.Add(vol);
                }
            }
            catch
            {
                // Corrupt marker does not qualify
            }
        }

        _ = ramdiskSourceDrive;
        if (matches.Count == 1)
        {
            return new BootSourceResolution("UniqueVerified", WriteOperationsAllowed: true, matches.Count, matches[0]);
        }

        if (matches.Count == 0)
        {
            return new BootSourceResolution("UnknownZeroCandidates", WriteOperationsAllowed: false, 0, null);
        }

        return new BootSourceResolution("AmbiguousMultipleCandidates", WriteOperationsAllowed: false, matches.Count, null);
    }

    private static Dictionary<string, object?> FormatResolution(BootSourceResolution res) =>
        new()
        {
            ["status"] = res.Status,
            ["writeOperationsAllowed"] = res.WriteOperationsAllowed,
            ["candidateCount"] = res.CandidateCount,
            ["matchedDriveType"] = res.MatchedVolume?.DriveType,
            ["matchedMountPoints"] = res.MatchedVolume?.MountPoints ?? [],
            ["matchedDiskNumbers"] = res.MatchedVolume?.DiskNumbers ?? []
        };

    private static Dictionary<string, object?> CheckOutOfScopePlacement(string backupStoreRoot, string outDir)
    {
        // Planned write scope for Mode A/B on system disk = Disk 0.
        const uint plannedTargetDiskNumber = 0;
        List<VolumeRawEntry> vols = WinPeNativeInterop.EnumerateAllVolumesWin32();
        VolumeRawEntry backupVol = vols.First(v =>
            v.MountPoints.Any(m => string.Equals(m, backupStoreRoot, StringComparison.OrdinalIgnoreCase)));

        bool disjointFromTargetDisk = !backupVol.DiskNumbers.Contains(plannedTargetDiskNumber);
        bool notOnRamDisk = !backupStoreRoot.StartsWith("X:", StringComparison.OrdinalIgnoreCase);

        string journalFile = Path.Combine(outDir, "Logs", "s2-operation-journal.jsonl");
        string wimTempDir = Path.Combine(outDir, "Temp", "wim-scratch");
        string espArchiveFile = Path.Combine(outDir, "EspArchive", "esp-backup-check.bin");

        Directory.CreateDirectory(Path.GetDirectoryName(journalFile)!);
        Directory.CreateDirectory(wimTempDir);
        Directory.CreateDirectory(Path.GetDirectoryName(espArchiveFile)!);

        File.WriteAllText(journalFile, "{\"step\":\"S2JournalScopeCheck\",\"intent\":true}\n", Encoding.UTF8);
        File.WriteAllBytes(espArchiveFile, Encoding.ASCII.GetBytes("ESP_BACKUP_OUT_OF_SCOPE_VERIFIED"));

        return new Dictionary<string, object?>
        {
            ["plannedWriteTargetDiskNumber"] = plannedTargetDiskNumber,
            ["artifactVolumeDiskNumbers"] = backupVol.DiskNumbers,
            ["strictlyOutsidePlannedWriteScope"] = disjointFromTargetDisk && notOnRamDisk && backupVol.DiskNumbers.Length > 0,
            ["journalWrittenAndVerified"] = File.Exists(journalFile),
            ["wimTempCreatedOutsideRamDisk"] = Directory.Exists(wimTempDir),
            ["espArchiveCreatedAndVerified"] = File.Exists(espArchiveFile)
        };
    }

    private sealed record BootSourceResolution(
        string Status,
        bool WriteOperationsAllowed,
        int CandidateCount,
        VolumeRawEntry? MatchedVolume);
}
