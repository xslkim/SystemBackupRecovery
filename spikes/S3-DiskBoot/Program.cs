using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;

namespace S3DiskBootProbe;

internal static class Program
{
    private const string StorageNamespace = @"root\Microsoft\Windows\Storage";
    private const string BitLockerNamespace = @"root\CIMV2\Security\MicrosoftVolumeEncryption";

    private const string GptEspType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private const string GptMsrType = "{e3c9e316-0b5c-4db8-817d-f92df00215ae}";
    private const string GptBasicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
    private const string GptWinReType = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}";

    private static int Main(string[] args)
    {
        string phase = args.Length >= 2 && args[0] == "--phase" ? args[1] : DetectPhaseFromOpticalOrDefault();

        // === MANDATORY THREE-CONDITION DESTRUCTIVE SAFETY GATE (TASKS.md §2) ===
        // 1. SYSBACK_DESTRUCTIVE_TESTS=1
        string? envGate = Environment.GetEnvironmentVariable("SYSBACK_DESTRUCTIVE_TESTS");
        if (!string.Equals(envGate, "1", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("SAFETY GATE BLOCKED: SYSBACK_DESTRUCTIVE_TESTS=1 is not set.");
            return 10;
        }

        // 2. Confirmed isolated VMware WinPE guest (MiniNT + VMware BIOS)
        using RegistryKey? miniNt = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
        using RegistryKey? bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        string mfg = (bios?.GetValue("SystemManufacturer") as string) ?? string.Empty;
        string prod = (bios?.GetValue("SystemProductName") as string) ?? string.Empty;
        if (miniNt is null ||
            (!mfg.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
             !prod.Contains("VMware", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("SAFETY GATE BLOCKED: Not running inside isolated VMware WinPE guest.");
            return 11;
        }

        string backupRoot = FindBackupStoreRoot();
        string stageDir = Path.Combine(backupRoot, "S3Stage");
        string outDir = Path.Combine(backupRoot, "S3Out");
        Directory.CreateDirectory(outDir);

        try
        {
            using JsonDocument cfg = JsonDocument.Parse(File.ReadAllText(Path.Combine(stageDir, "s3-config.json"), Encoding.UTF8));
            string allowedDiskUniqueId = cfg.RootElement.GetProperty("allowedDisk2UniqueId").GetString()
                ?? throw new InvalidOperationException("allowedDisk2UniqueId missing.");

            using CimSession session = CimSession.Create(null);

            // 3. Target disk unique hardware ID must match explicit allowlist (and strictly NOT Disk 0 or Disk 1!)
            using CimInstance targetDisk = FindAndVerifyAllowedTargetDisk(session, allowedDiskUniqueId);
            int targetDiskNum = Convert.ToInt32(targetDisk.CimInstanceProperties["Number"].Value, CultureInfo.InvariantCulture);

            if (phase == "1")
            {
                RunPhase1AllStorageAndUnfixedRestoreChecks(session, targetDisk, targetDiskNum, cfg.RootElement, backupRoot, outDir);
            }
            else if (phase == "2")
            {
                RunPhase2ApplyMountedDevicesFix(session, targetDiskNum, outDir);
            }
            else if (phase == "bootnext-disk2")
            {
                SetBootNextToDisk2FirmwareEntry(outDir);
            }
            else if (phase == "bootnext-disk0")
            {
                SetBootNextToOldDisk0FirmwareEntry(cfg.RootElement);
            }
            else if (phase == "harvest-5b")
            {
                HarvestStandalone5BBootReportToBackupStore(session, targetDiskNum, outDir, cfg.RootElement);
            }
            else
            {
                throw new InvalidOperationException($"Unknown phase '{phase}'.");
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(outDir, $"s3-phase{phase}-fatal.txt"), ex.ToString(), new UTF8Encoding(false));
            S3NativeInterop.TryWriteSerialCom1($"S3_PHASE{phase}_FATAL", ex.ToString());
        }

        ShutdownWinPe();
        return 0;
    }

    private static void RunPhase1AllStorageAndUnfixedRestoreChecks(
        CimSession session,
        CimInstance initialTargetDisk,
        int diskNum,
        JsonElement cfg,
        string backupRoot,
        string outDir)
    {
        var report = new Dictionary<string, object?>
        {
            ["executedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["targetDiskNumber"] = diskNum,
            ["targetDiskUniqueIdMasked"] = MaskId(initialTargetDisk.CimInstanceProperties["UniqueId"]?.Value?.ToString())
        };

        // Record sector geometry for all 3 disks
        var allDisksGeometry = new List<object>();
        foreach (CimInstance d in session.QueryInstances(StorageNamespace, "WQL", "SELECT * FROM MSFT_Disk"))
        {
            using (d)
            {
                int n = Convert.ToInt32(d.CimInstanceProperties["Number"].Value, CultureInfo.InvariantCulture);
                var (ioctlLog, ioctlPhys) = S3NativeInterop.QueryDiskSectorSizes(n);
                allDisksGeometry.Add(new
                {
                    diskNumber = n,
                    sizeBytes = Convert.ToInt64(d.CimInstanceProperties["Size"].Value, CultureInfo.InvariantCulture),
                    wmiLogicalSectorSize = Convert.ToInt32(d.CimInstanceProperties["LogicalSectorSize"].Value, CultureInfo.InvariantCulture),
                    wmiPhysicalSectorSize = Convert.ToInt32(d.CimInstanceProperties["PhysicalSectorSize"].Value, CultureInfo.InvariantCulture),
                    ioctlLogicalSectorSize = ioctlLog,
                    ioctlPhysicalSectorSize = ioctlPhys,
                    sectorClassification = (ioctlLog == 512 && ioctlPhys == 4096) ? "512e" :
                                           (ioctlLog == 4096 && ioctlPhys == 4096) ? "4Kn" : $"{ioctlLog}/{ioctlPhys}"
                });
            }
        }

        report["disksSectorGeometry"] = allDisksGeometry;

        // =========================================================================
        // ITEM 3: MSFT_Volume.Format on Unlocked vs Locked BitLocker volumes
        // =========================================================================
        string unlockPartGuid = cfg.GetProperty("bitLockerToUnlockPartGuid").GetString()!;
        string unlockKey48 = cfg.GetProperty("bitLockerToUnlockKey48").GetString()!;
        string keepLockedPartGuid = cfg.GetProperty("bitLockerKeepLockedPartGuid").GetString()!;
        report["item3_bitLockerFormatBehavior"] = MeasureBitLockerFormatBehavior(
            session,
            diskNum,
            unlockPartGuid,
            unlockKey48,
            keepLockedPartGuid);

        // =========================================================================
        // ITEM 1: MSFT_Disk.Clear, Initialize(GPT) auto-MSR & 3-cycle delete/recreate
        // =========================================================================
        report["item1_clearInitializeAndAutoMsr"] = MeasureClearInitializeAndAutoMsr(session, diskNum);

        // =========================================================================
        // ITEM 2: Explicit Offset & Size placement on 512e (512/4096) + Mode B layout
        // =========================================================================
        (Dictionary<string, object?> item2Report, Guid newEspGuid, Guid newWinGuid, Guid newWinReGuid) =
            MeasurePartitionPlacementAndBuildModeBLayout(session, diskNum);
        report["item2_partitionPlacement512e"] = item2Report;

        // Apply real T23 Windows 11 + WinRE WIM images onto W:\ and R:\
        string wimPath = cfg.GetProperty("t23WimRelativeToBackupRoot").GetString()!;
        string fullWimPath = Path.Combine(backupRoot, wimPath.TrimStart('\\'));
        string wimTempDir = Path.Combine(backupRoot, "S3WimTemp");
        Directory.CreateDirectory(wimTempDir);

        S3NativeInterop.ApplyWimImage(fullWimPath, imageIndex: 1, targetRootPath: @"W:\", tempDirPath: wimTempDir);
        S3NativeInterop.ApplyWimImage(fullWimPath, imageIndex: 2, targetRootPath: @"R:\", tempDirPath: wimTempDir);
        if (Directory.Exists(wimTempDir))
        {
            Directory.Delete(wimTempDir, recursive: true);
        }

        // =========================================================================
        // ITEM 4 & ITEM 6: 100 MiB ESP space calibration, bcdboot /s S: /f UEFI, /bootex, \EFI\Boot\bootx64.efi & NVRAM impact
        // =========================================================================
        report["item4_and_item6_bcdbootAnd100MiBEsp"] = MeasureBcdbootAnd100MiBEspSpace();

        // =========================================================================
        // ITEM 7: Offline reagentc /setreimage & /enable /osguid in WinPE
        // =========================================================================
        report["item7_offlineReagentc"] = MeasureOfflineReagentc(session, diskNum, newWinReGuid);

        // =========================================================================
        // ITEM 5 (Phase 1 baseline): Record UNFIXED MountedDevices \DosDevices\C: & register Disk 2 UEFI firmware entry
        // =========================================================================
        var (rawHexC, oldWinPartGuidInHive) = S3NativeInterop.InspectOfflineMountedDevices(@"W:\Windows\System32\config\SYSTEM");

        // Inject lightweight SYSTEM startup script into W:\ so even if VMware Tools cannot log in during Control 5A/5B
        // (e.g., if wrong C: breaks user profile or services!), SYSTEM startup still dumps exact C: -> PartitionGuid mapping!
        InstallStartupProbeTaskIntoOfflineWindows(@"W:\");

        string fwEntryInfo = S3NativeInterop.RegisterCleanUefiDiskBootEntryAndOrder(
            bootOptionNumber: 0x0019,
            description: "SysBack-S3-Disk2",
            espPartitionNumber: 1,
            espStartLba: (1024UL * 1024UL) / 512UL,
            espSizeLba: (100UL * 1024UL * 1024UL) / 512UL,
            espPartitionGuid: newEspGuid);

        report["item5_phase1UnfixedState"] = new Dictionary<string, object?>
        {
            ["newDisk2EspPartitionGuid"] = newEspGuid.ToString("D"),
            ["newDisk2WindowsPartitionGuid"] = newWinGuid.ToString("D"),
            ["newDisk2WinRePartitionGuid"] = newWinReGuid.ToString("D"),
            ["unfixedMountedDevicesDosCPartitionGuid"] = oldWinPartGuidInHive?.ToString("D") ?? "<none>",
            ["unfixedPointsToOldDisk0Partition"] = oldWinPartGuidInHive.HasValue && oldWinPartGuidInHive.Value != newWinGuid,
            ["registeredFirmwareEntryGuid"] = fwEntryInfo
        };

        // Save Disk 2 new partition GUIDs for Phase 2
        File.WriteAllText(
            Path.Combine(outDir, "s3-disk2-guids.json"),
            JsonSerializer.Serialize(new
            {
                diskNumber = diskNum,
                newEspGuid = newEspGuid.ToString("D"),
                newWinGuid = newWinGuid.ToString("D"),
                newWinReGuid = newWinReGuid.ToString("D"),
                firmwareEntryGuid = fwEntryInfo
            }, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));

        // Remove temporary S: and W: access paths before shutting down WinPE
        RemoveDriveLetterIfPresent(session, diskNum, 'S');
        RemoveDriveLetterIfPresent(session, diskNum, 'W');

        File.WriteAllText(
            Path.Combine(outDir, "s3-phase1-winpe-report.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        S3NativeInterop.TryWriteSerialCom1("S3_PHASE1_REPORT", File.ReadAllText(Path.Combine(outDir, "s3-phase1-winpe-report.json"), Encoding.UTF8));
    }

    private static void RunPhase2ApplyMountedDevicesFix(CimSession session, int diskNum, string outDir)
    {
        using JsonDocument stateDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "s3-disk2-guids.json"), Encoding.UTF8));
        Guid newWinGuid = Guid.Parse(stateDoc.RootElement.GetProperty("newWinGuid").GetString()!);
        Guid newEspGuid = Guid.Parse(stateDoc.RootElement.GetProperty("newEspGuid").GetString()!);
        string fwGuid = stateDoc.RootElement.GetProperty("firmwareEntryGuid").GetString()!;

        var (winRoot, assignedLetter) = GetExistingOrAssignDriveRoot(session, diskNum, newWinGuid, 'W');
        try
        {
            string hiveBackupDir = Path.Combine(outDir, "SystemHiveBackupBeforeFix");
            Dictionary<string, object?> patchReport = S3NativeInterop.ApplyOfflineMountedDevicesFix(
                winRoot,
                hiveBackupDir,
                'C',
                newWinGuid);

            patchReport["accessedViaRoot"] = winRoot;
            patchReport["bootNextFirmwareGuid"] = fwGuid;
            patchReport["espGuid"] = newEspGuid.ToString("D");

            File.WriteAllText(
                Path.Combine(outDir, "s3-phase2-patch-report.json"),
                JsonSerializer.Serialize(patchReport, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            S3NativeInterop.TryWriteSerialCom1("S3_PHASE2_REPORT", File.ReadAllText(Path.Combine(outDir, "s3-phase2-patch-report.json"), Encoding.UTF8));
        }
        finally
        {
            if (assignedLetter is char ch)
            {
                RemoveDriveLetterIfPresent(session, diskNum, ch);
            }
        }
    }

    private static void SetBootNextToDisk2FirmwareEntry(string outDir)
    {
        ushort? uefiId = S3NativeInterop.TrySetUefiBootNextByDescription("SysBack-S3-Disk2");
        if (uefiId.HasValue)
        {
            return;
        }

        using JsonDocument stateDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "s3-disk2-guids.json"), Encoding.UTF8));
        string fwGuid = stateDoc.RootElement.GetProperty("firmwareEntryGuid").GetString()!;
        SetFirmwareBootSequence(fwGuid);
    }

    private static void SetBootNextToOldDisk0FirmwareEntry(JsonElement cfg)
    {
        ushort? uefiId = S3NativeInterop.TrySetUefiBootNextByDescription("Windows Boot Manager", excludeSubstring: "SysBack-S3");
        if (uefiId.HasValue)
        {
            return;
        }

        if (cfg.TryGetProperty("oldDisk0FirmwareGuid", out JsonElement el) &&
            el.GetString() is string g &&
            !string.IsNullOrWhiteSpace(g))
        {
            SetFirmwareBootSequence(g);
        }
    }

    private static void HarvestStandalone5BBootReportToBackupStore(CimSession session, int diskNum, string outDir, JsonElement cfg)
    {
        using JsonDocument stateDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "s3-disk2-guids.json"), Encoding.UTF8));
        Guid newWinGuid = Guid.Parse(stateDoc.RootElement.GetProperty("newWinGuid").GetString()!);

        var (winRoot, assignedLetter) = GetExistingOrAssignDriveRoot(session, diskNum, newWinGuid, 'W');
        try
        {
            string srcJson = Path.Combine(winRoot, @"Windows\Temp\s3-last-boot.json");
            if (File.Exists(srcJson))
            {
                File.Copy(srcJson, Path.Combine(outDir, "5B-unfixed-standalone-boot.json"), overwrite: true);
            }

            string srcErr = Path.Combine(winRoot, @"Windows\Temp\s3-boot-err.txt");
            if (File.Exists(srcErr))
            {
                File.Copy(srcErr, Path.Combine(outDir, "5B-unfixed-standalone-err.txt"), overwrite: true);
            }

            File.WriteAllText(Path.Combine(outDir, "5B-harvest-meta.txt"), $"Accessed via {winRoot}, found={File.Exists(srcJson)}");
        }
        finally
        {
            if (assignedLetter is char ch)
            {
                RemoveDriveLetterIfPresent(session, diskNum, ch);
            }
        }

        SetBootNextToOldDisk0FirmwareEntry(cfg);
    }

    private static Dictionary<string, object?> MeasureBitLockerFormatBehavior(
        CimSession session,
        int diskNum,
        string unlockPartGuidText,
        string unlockKey48,
        string keepLockedPartGuidText)
    {
        Guid unlockPartGuid = Guid.Parse(unlockPartGuidText.Trim().Trim('{', '}'));
        Guid lockedPartGuid = Guid.Parse(keepLockedPartGuidText.Trim().Trim('{', '}'));

        // Case A: Unlock BitLocker volume first, then MSFT_Volume.Format(NTFS)
        var caseUnlocked = new Dictionary<string, object?>();
        using (CimInstance partA = FindPartitionByGuid(session, diskNum, unlockPartGuid))
        {
            string volPathA = ResolveVolumeGuidPathForPartition(session, diskNum, unlockPartGuid);
            caseUnlocked["bootSectorBeforeUnlock"] = S3NativeInterop.ReadBootSectorOemSignature(volPathA.TrimEnd('\\'));

            using (CimInstance encA = FindEncryptableVolume(session, volPathA)
                   ?? throw new InvalidOperationException($"Win32_EncryptableVolume not found for {volPathA}"))
            {
                using var unlockParams = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("NumericalPassword", unlockKey48, CimType.String, CimFlags.In)
                };
                CimMethodResult unlockRes = session.InvokeMethod(encA, "UnlockWithNumericalPassword", unlockParams);
                caseUnlocked["unlockReturnValue"] = Convert.ToUInt32(unlockRes.ReturnValue.Value, CultureInfo.InvariantCulture);
            }

            RefreshStorageCache(session, diskNum);
            using (CimInstance volA = WaitAndFindMsftVolumeForPartition(session, diskNum, unlockPartGuid, volPathA)
                   ?? throw new InvalidOperationException($"MSFT_Volume not found after unlocking {volPathA}"))
            {
                var (fmtRv, fmtExt) = FormatMsftVolume(session, volA, "NTFS", "S3FmtUnlocked");
                caseUnlocked["formatReturnValue"] = fmtRv;
                caseUnlocked["formatExtendedStatus"] = fmtExt;
            }

            RefreshStorageCache(session, diskNum);
            caseUnlocked["bootSectorAfterFormat"] = S3NativeInterop.ReadBootSectorOemSignature(volPathA.TrimEnd('\\'));
            caseUnlocked["bitLockerStateAfterFormat"] = QueryEncryptableVolumeStateSummary(session, volPathA);
            File.WriteAllText(volPathA + "plaintext_check.txt", "PLAIN_NTFS_OK");
            caseUnlocked["plaintextReadWriteVerified"] = File.ReadAllText(volPathA + "plaintext_check.txt") == "PLAIN_NTFS_OK";
        }

        // Case B: Keep BitLocker volume LOCKED, then call MSFT_Volume.Format(NTFS)
        var caseLocked = new Dictionary<string, object?>();
        using (CimInstance partB = FindPartitionByGuid(session, diskNum, lockedPartGuid))
        {
            string volPathB = ResolveVolumeGuidPathForPartition(session, diskNum, lockedPartGuid);
            caseLocked["bootSectorBeforeFormat"] = S3NativeInterop.ReadBootSectorOemSignature(volPathB.TrimEnd('\\'));
            caseLocked["bitLockerStateBeforeFormat"] = QueryEncryptableVolumeStateSummary(session, volPathB);

            using CimInstance? volB = WaitAndFindMsftVolumeForPartition(session, diskNum, lockedPartGuid, volPathB, maxAttempts: 3);
            if (volB is null)
            {
                caseLocked["msftVolumeFoundWhileLocked"] = false;
            }
            else
            {
                caseLocked["msftVolumeFoundWhileLocked"] = true;
                var (fmtRv, fmtExt) = FormatMsftVolume(session, volB, "NTFS", "S3FmtLocked", force: false);
                caseLocked["formatNonForceReturnValue"] = fmtRv;
                caseLocked["formatNonForceExtendedStatus"] = fmtExt;
                caseLocked["bootSectorAfterNonForceFormat"] = S3NativeInterop.ReadBootSectorOemSignature(volPathB.TrimEnd('\\'));
                caseLocked["bitLockerStateAfterNonForceFormat"] = QueryEncryptableVolumeStateSummary(session, volPathB);

                if (fmtRv != 0)
                {
                    var (forceRv, forceExt) = FormatMsftVolume(session, volB, "NTFS", "S3FmtLockedF", force: true);
                    caseLocked["formatForceReturnValue"] = forceRv;
                    caseLocked["formatForceExtendedStatus"] = forceExt;
                }
            }

            caseLocked["bootSectorAfterFormat"] = S3NativeInterop.ReadBootSectorOemSignature(volPathB.TrimEnd('\\'));
            caseLocked["bitLockerStateAfterFormat"] = QueryEncryptableVolumeStateSummary(session, volPathB);
        }

        return new Dictionary<string, object?>
        {
            ["unlockedVolumeFormat"] = caseUnlocked,
            ["lockedVolumeFormat"] = caseLocked
        };
    }

    private static Dictionary<string, object?> MeasureClearInitializeAndAutoMsr(CimSession session, int diskNum)
    {
        var cycles = new List<object>();

        for (int cycle = 1; cycle <= 3; cycle++)
        {
            using CimInstance diskBefore = GetDiskByNumber(session, diskNum);
            using var clearParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("RemoveData", true, CimType.Boolean, CimFlags.In),
                CimMethodParameter.Create("RemoveOEM", true, CimType.Boolean, CimFlags.In),
                CimMethodParameter.Create("ZeroOutEntireDisk", false, CimType.Boolean, CimFlags.In)
            };
            CimMethodResult clearRes = session.InvokeMethod(diskBefore, "Clear", clearParams);
            uint clearRv = Convert.ToUInt32(clearRes.ReturnValue.Value, CultureInfo.InvariantCulture);

            RefreshDisk(session, diskNum);
            using CimInstance diskAfterClear = GetDiskByNumber(session, diskNum);
            int styleAfterClear = Convert.ToInt32(diskAfterClear.CimInstanceProperties["PartitionStyle"].Value, CultureInfo.InvariantCulture);

            using var initParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("PartitionStyle", (ushort)2, CimType.UInt16, CimFlags.In) // 2 = GPT
            };
            CimMethodResult initRes = session.InvokeMethod(diskAfterClear, "Initialize", initParams);
            uint initRv = Convert.ToUInt32(initRes.ReturnValue.Value, CultureInfo.InvariantCulture);

            var (_, win32PartsAfterInit) = S3NativeInterop.QueryGptLayoutWin32(diskNum);
            CimInstance[] wmiPartsAfterInit = QueryPartitionsOnDisk(session, diskNum);

            bool autoMsrCreated = win32PartsAfterInit.Count == 1 &&
                                  win32PartsAfterInit[0].TypeGuid == Guid.Parse(GptMsrType.Trim('{', '}'));
            long? autoMsrOffset = autoMsrCreated ? win32PartsAfterInit[0].OffsetBytes : null;
            long? autoMsrSize = autoMsrCreated ? win32PartsAfterInit[0].LengthBytes : null;

            uint? deleteMsrRv = null;
            foreach (CimInstance p in wmiPartsAfterInit)
            {
                using (p)
                {
                    CimMethodResult delRes = session.InvokeMethod(p, "DeleteObject", null);
                    deleteMsrRv = Convert.ToUInt32(delRes.ReturnValue.Value, CultureInfo.InvariantCulture);
                }
            }

            var (_, partsAfterDelete) = S3NativeInterop.QueryGptLayoutWin32(diskNum);

            // Recreate explicit MSR + test data partition to prove repeatable delete & recreate
            var (msrCreateRv, _, _) = CreateGptPartition(session, diskNum, 1048576L, 16L * 1024 * 1024, GptMsrType);
            var (dataCreateRv, _, _) = CreateGptPartition(session, diskNum, 18L * 1024 * 1024, 64L * 1024 * 1024, GptBasicDataType);
            var (_, partsAfterRecreate) = S3NativeInterop.QueryGptLayoutWin32(diskNum);

            cycles.Add(new
            {
                cycle,
                clearReturnValue = clearRv,
                partitionStyleAfterClear = styleAfterClear, // 0 = RAW
                initializeGptReturnValue = initRv,
                partitionCountImmediatelyAfterInitialize = win32PartsAfterInit.Count,
                autoCreatedMsr = autoMsrCreated,
                autoMsrOffsetBytes = autoMsrOffset,
                autoMsrLengthBytes = autoMsrSize,
                deleteAutoMsrReturnValue = deleteMsrRv,
                partitionCountAfterDeleteMsr = partsAfterDelete.Count,
                recreateMsrReturnValue = msrCreateRv,
                recreateDataReturnValue = dataCreateRv,
                partitionCountAfterRecreate = partsAfterRecreate.Count
            });
        }

        return new Dictionary<string, object?>
        {
            ["threeCycleResults"] = cycles
        };
    }

    private static (Dictionary<string, object?> Report, Guid EspGuid, Guid WinGuid, Guid WinReGuid)
        MeasurePartitionPlacementAndBuildModeBLayout(CimSession session, int diskNum)
    {
        // Subtest 2A-1: Non-1MiB (4 KiB-aligned: 1 MiB + 4 KiB = 1,052,672) WITHOUT explicit Alignment parameter
        ClearAndInitializeEmptyGpt(session, diskNum);
        const long req4kOffset = (1024 * 1024) + 4096; // 1,052,672
        const long req4kSize = (64 * 1024 * 1024) + 4096; // 67,112,960
        var (rv4kNoAlign, wmiOff4kNoAlign, wmiSize4kNoAlign) = CreateGptPartition(session, diskNum, req4kOffset, req4kSize, GptBasicDataType, alignmentBytes: null);
        var (_, win324kNoAlign) = S3NativeInterop.QueryGptLayoutWin32(diskNum);

        var subtest4kWithoutAlign = new
        {
            requestedOffsetBytes = req4kOffset,
            requestedSizeBytes = req4kSize,
            alignmentParameter = "<omitted>",
            createReturnValue = rv4kNoAlign,
            wmiActualOffsetBytes = wmiOff4kNoAlign,
            wmiActualSizeBytes = wmiSize4kNoAlign,
            win32ActualOffsetBytes = win324kNoAlign.FirstOrDefault()?.OffsetBytes,
            win32ActualSizeBytes = win324kNoAlign.FirstOrDefault()?.LengthBytes,
            exactByteMatch = win324kNoAlign.Count == 1 && win324kNoAlign[0].OffsetBytes == req4kOffset && win324kNoAlign[0].LengthBytes == req4kSize
        };

        // Subtest 2A-2: Non-1MiB (4 KiB-aligned: 1 MiB + 4 KiB = 1,052,672) WITH explicit Alignment = 4096
        ClearAndInitializeEmptyGpt(session, diskNum);
        var (rv4kWithAlign, wmiOff4kWithAlign, wmiSize4kWithAlign) = CreateGptPartition(session, diskNum, req4kOffset, req4kSize, GptBasicDataType, alignmentBytes: 4096);
        var (_, win324kWithAlign) = S3NativeInterop.QueryGptLayoutWin32(diskNum);

        var subtest4kWithAlign = new
        {
            requestedOffsetBytes = req4kOffset,
            requestedSizeBytes = req4kSize,
            alignmentParameter = 4096,
            createReturnValue = rv4kWithAlign,
            wmiActualOffsetBytes = wmiOff4kWithAlign,
            wmiActualSizeBytes = wmiSize4kWithAlign,
            win32ActualOffsetBytes = win324kWithAlign.FirstOrDefault()?.OffsetBytes,
            win32ActualSizeBytes = win324kWithAlign.FirstOrDefault()?.LengthBytes,
            exactByteMatch = win324kWithAlign.Count == 1 && win324kWithAlign[0].OffsetBytes == req4kOffset && win324kWithAlign[0].LengthBytes == req4kSize
        };

        // Subtest 2B: Exact 1 MiB-aligned Mode B layout (100 MiB ESP -> 16 MiB MSR -> 100 GiB Windows -> 1 GiB WinRE) with Alignment = 1048576
        ClearAndInitializeEmptyGpt(session, diskNum);

        const long mib = 1024L * 1024;
        const long gib = 1024L * mib;

        long espOff = 1 * mib;
        long espSize = 100 * mib; // 100 MiB specifically to calibrate §5.3 100 MiB ESP bcdboot space in Item 6!
        long msrOff = espOff + espSize; // 101 MiB
        long msrSize = 16 * mib;
        long winOff = msrOff + msrSize; // 117 MiB
        long winSize = 100 * gib;
        long winReOff = winOff + winSize;
        long winReSize = 1 * gib;

        _ = CreateGptPartition(session, diskNum, espOff, espSize, GptEspType, alignmentBytes: mib);
        _ = CreateGptPartition(session, diskNum, msrOff, msrSize, GptMsrType, alignmentBytes: mib);
        _ = CreateGptPartition(session, diskNum, winOff, winSize, GptBasicDataType, alignmentBytes: mib);
        _ = CreateGptPartition(session, diskNum, winReOff, winReSize, GptWinReType, alignmentBytes: mib);

        var (newDiskGuid, win32Parts) = S3NativeInterop.QueryGptLayoutWin32(diskNum);
        Guid espGuid = win32Parts[0].UniqueGuid;
        Guid msrGuid = win32Parts[1].UniqueGuid;
        Guid winGuid = win32Parts[2].UniqueGuid;
        Guid winReGuid = win32Parts[3].UniqueGuid;

        // Format ESP (FAT32), Windows (NTFS), WinRE (NTFS) via MSFT_PartitionToVolume and mount S:, W:, R:
        RefreshStorageCache(session, diskNum);

        string espMountMethod;
        {
            using CimInstance vEsp = WaitAndFindMsftVolumeForPartition(session, diskNum, espGuid, fallbackVolPath: null)
                ?? throw new InvalidOperationException("MSFT_Volume for newly created ESP partition not found.");
            var (rv, ext) = FormatMsftVolume(session, vEsp, "FAT32", "SYSTEM");
            if (rv != 0)
            {
                throw new InvalidOperationException($"Format ESP FAT32 failed: rv={rv}, ext={ext}");
            }

            espMountMethod = AssignDriveLetterOrWin32Mount(session, diskNum, espGuid, 'S');
        }

        string winMountMethod;
        {
            using CimInstance vWin = WaitAndFindMsftVolumeForPartition(session, diskNum, winGuid, fallbackVolPath: null)
                ?? throw new InvalidOperationException("MSFT_Volume for newly created Windows partition not found.");
            var (rv, ext) = FormatMsftVolume(session, vWin, "NTFS", "Windows");
            if (rv != 0)
            {
                throw new InvalidOperationException($"Format Windows NTFS failed: rv={rv}, ext={ext}");
            }

            winMountMethod = AssignDriveLetterOrWin32Mount(session, diskNum, winGuid, 'W');
        }

        string reMountMethod;
        {
            using CimInstance vRe = WaitAndFindMsftVolumeForPartition(session, diskNum, winReGuid, fallbackVolPath: null)
                ?? throw new InvalidOperationException("MSFT_Volume for newly created WinRE partition not found.");
            var (rv, ext) = FormatMsftVolume(session, vRe, "NTFS", "Recovery");
            if (rv != 0)
            {
                throw new InvalidOperationException($"Format WinRE NTFS failed: rv={rv}, ext={ext}");
            }

            reMountMethod = AssignDriveLetterOrWin32Mount(session, diskNum, winReGuid, 'R');
        }

        var espCluster = S3NativeInterop.QueryVolumeClusterAndFreeSpace(@"S:\");
        var winCluster = S3NativeInterop.QueryVolumeClusterAndFreeSpace(@"W:\");
        var reCluster = S3NativeInterop.QueryVolumeClusterAndFreeSpace(@"R:\");

        var report = new Dictionary<string, object?>
        {
            ["non1MiB_4KiBPlacement_WithoutAlignmentParam"] = subtest4kWithoutAlign,
            ["non1MiB_4KiBPlacement_WithExplicit4KiBAlignment"] = subtest4kWithAlign,
            ["modeB_1MiBAlignedPlacement"] = new
            {
                newDiskGuid = newDiskGuid.ToString("D"),
                esp = new { requestedOffset = espOff, actualOffset = win32Parts[0].OffsetBytes, requestedSize = espSize, actualSize = win32Parts[0].LengthBytes, clusterSizeBytes = espCluster.ClusterSizeBytes, fsTotalBytes = espCluster.TotalBytes, mountMethod = espMountMethod },
                msr = new { requestedOffset = msrOff, actualOffset = win32Parts[1].OffsetBytes, requestedSize = msrSize, actualSize = win32Parts[1].LengthBytes, guid = msrGuid.ToString("D") },
                windows = new { requestedOffset = winOff, actualOffset = win32Parts[2].OffsetBytes, requestedSize = winSize, actualSize = win32Parts[2].LengthBytes, clusterSizeBytes = winCluster.ClusterSizeBytes, mountMethod = winMountMethod },
                winRe = new { requestedOffset = winReOff, actualOffset = win32Parts[3].OffsetBytes, requestedSize = winReSize, actualSize = win32Parts[3].LengthBytes, clusterSizeBytes = reCluster.ClusterSizeBytes, mountMethod = reMountMethod },
                allOffsetsAndSizesExactMatch =
                    win32Parts[0].OffsetBytes == espOff && win32Parts[0].LengthBytes == espSize &&
                    win32Parts[1].OffsetBytes == msrOff && win32Parts[1].LengthBytes == msrSize &&
                    win32Parts[2].OffsetBytes == winOff && win32Parts[2].LengthBytes == winSize &&
                    win32Parts[3].OffsetBytes == winReOff && win32Parts[3].LengthBytes == winReSize
            },
            ["4Kn_4096_4096"] = new
            {
                status = "未执行",
                reason = "VMware Workstation Pro 17.6.0 on 512e host disk refused 4096/4096 VMDK power-on with [msg.disk.sectorSizeIncompat] Disk has virtual sector sizes (4096 logical and 4096 physical) that are incompatible with the backend device."
            }
        };

        return (report, espGuid, winGuid, winReGuid);
    }

    private static Dictionary<string, object?> MeasureBcdbootAnd100MiBEspSpace()
    {
        string bcdbootExe = Path.Combine(Environment.SystemDirectory, "bcdboot.exe");
        string bcdeditExe = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");

        // 1. Test /bootex first
        bool sourceHasEfiEx = File.Exists(@"W:\Windows\Boot\EFI_EX\bootmgfw_EX.efi");
        string srcBootMgfwSha = File.Exists(@"W:\Windows\Boot\EFI\bootmgfw.efi")
            ? Sha256File(@"W:\Windows\Boot\EFI\bootmgfw.efi")
            : "<missing>";
        string srcBootMgfwExSha = sourceHasEfiEx
            ? Sha256File(@"W:\Windows\Boot\EFI_EX\bootmgfw_EX.efi")
            : "<missing>";

        var (bootExExit, bootExOut) = RunProcess(bcdbootExe, [@"W:\Windows", "/s", "S:", "/f", "UEFI", "/bootex"]);
        bool bootExWroteBootx64 = File.Exists(@"S:\EFI\Boot\bootx64.efi");
        string bootExBootx64Sha = bootExWroteBootx64 ? Sha256File(@"S:\EFI\Boot\bootx64.efi") : "<missing>";
        bool bootExMatchedExBinary = bootExWroteBootx64 && bootExBootx64Sha == srcBootMgfwExSha;
        string bootExSignerHint = bootExWroteBootx64 ? DetectUefiCaHint(@"S:\EFI\Boot\bootx64.efi") : "<missing>";

        // Clean S:\ completely so 100 MiB ESP measurement starts from a pristine empty FAT32 filesystem
        foreach (string dir in Directory.GetDirectories(@"S:\"))
        {
            Directory.Delete(dir, recursive: true);
        }

        foreach (string f in Directory.GetFiles(@"S:\"))
        {
            File.Delete(f);
        }

        var (clusterSize, totalBytes, freeBeforeBcdboot) = S3NativeInterop.QueryVolumeClusterAndFreeSpace(@"S:\");
        var (_, fwBefore) = RunProcess(bcdeditExe, ["/enum", "firmware"]);

        // 2. Run standard bcdboot W:\Windows /s S: /f UEFI on empty 100 MiB FAT32 ESP
        var (stdExit, stdOut) = RunProcess(bcdbootExe, [@"W:\Windows", "/s", "S:", "/f", "UEFI"]);
        var (_, _, freeAfterBcdboot) = S3NativeInterop.QueryVolumeClusterAndFreeSpace(@"S:\");
        var (_, fwAfter) = RunProcess(bcdeditExe, ["/enum", "firmware"]);

        bool wroteDefaultBootx64 = File.Exists(@"S:\EFI\Boot\bootx64.efi");
        string stdBootx64Sha = wroteDefaultBootx64 ? Sha256File(@"S:\EFI\Boot\bootx64.efi") : "<missing>";
        bool stdBootx64MatchesStdBootMgfw = wroteDefaultBootx64 && stdBootx64Sha == srcBootMgfwSha;
        string stdSignerHint = wroteDefaultBootx64 ? DetectUefiCaHint(@"S:\EFI\Boot\bootx64.efi") : "<missing>";
        var (_, bcdStoreEnumAll) = RunProcess(bcdeditExe, ["/store", @"S:\EFI\Microsoft\Boot\BCD", "/enum", "all", "/v"]);

        long rawFileBytesSum = 0;
        long clusterRoundedBytesSum = 0;
        int fileCount = 0;
        long bcdBytes = 0;
        long bcdLogBytes = 0;

        foreach (string file in Directory.EnumerateFiles(@"S:\", "*", SearchOption.AllDirectories))
        {
            var fi = new FileInfo(file);
            fileCount++;
            rawFileBytesSum += fi.Length;
            long rounded = fi.Length == 0 ? 0 : ((fi.Length + clusterSize - 1) / clusterSize) * clusterSize;
            clusterRoundedBytesSum += rounded;

            if (file.EndsWith(@"\EFI\Microsoft\Boot\BCD", StringComparison.OrdinalIgnoreCase))
            {
                bcdBytes = fi.Length;
            }
            else if (file.Contains(@"\EFI\Microsoft\Boot\BCD.LOG", StringComparison.OrdinalIgnoreCase))
            {
                bcdLogBytes += fi.Length;
            }
        }

        long actualFreeDeltaBytes = freeBeforeBcdboot - freeAfterBcdboot;

        // 3. Test impact on pre-existing third-party EFI directory & custom \EFI\Boot\bootx64.efi overwrite behavior
        Directory.CreateDirectory(@"S:\EFI\ThirdParty");
        File.WriteAllText(@"S:\EFI\ThirdParty\vendor.efi", "THIRD_PARTY_BOOTLOADER_STUB");
        File.WriteAllText(@"S:\EFI\Boot\bootx64.efi", "CUSTOM_FALLBACK_BOOTX64");

        var (reRunExit, _) = RunProcess(bcdbootExe, [@"W:\Windows", "/s", "S:", "/f", "UEFI"]);
        bool thirdPartyPreserved = File.Exists(@"S:\EFI\ThirdParty\vendor.efi") &&
                                   File.ReadAllText(@"S:\EFI\ThirdParty\vendor.efi") == "THIRD_PARTY_BOOTLOADER_STUB";
        bool customFallbackBootx64Overwritten = Sha256File(@"S:\EFI\Boot\bootx64.efi") == srcBootMgfwSha;
        Directory.Delete(@"S:\EFI\ThirdParty", recursive: true);

        // Restore clean signed \EFI\Boot\bootx64.efi and clean BCD (so re-run test does not leave dummy fallback or duplicate resume entry!)
        foreach (string dir in Directory.GetDirectories(@"S:\"))
        {
            Directory.Delete(dir, recursive: true);
        }

        foreach (string f in Directory.GetFiles(@"S:\"))
        {
            File.Delete(f);
        }

        var (cleanRebuildExit, _) = RunProcess(bcdbootExe, [@"W:\Windows", "/s", "S:", "/f", "UEFI"]);
        if (cleanRebuildExit != 0 || Sha256File(@"S:\EFI\Boot\bootx64.efi") != srcBootMgfwSha)
        {
            throw new InvalidOperationException("Failed to rebuild clean S:\\ ESP after custom bootx64 overwrite test.");
        }

        return new Dictionary<string, object?>
        {
            ["standardBcdbootExitCode"] = stdExit,
            ["standardBcdbootOutput"] = stdOut.Trim(),
            ["wroteEfiBootBootx64"] = wroteDefaultBootx64,
            ["bootx64Matches2011Bootmgfw"] = stdBootx64MatchesStdBootMgfw,
            ["standardBootx64SignerHint"] = stdSignerHint,
            ["nvramFirmwareEntriesUnchangedWithSlashS"] = string.Equals(fwBefore.Trim(), fwAfter.Trim(), StringComparison.Ordinal),
            ["thirdPartyEfiFolderPreserved"] = thirdPartyPreserved,
            ["existingFallbackBootx64Overwritten"] = customFallbackBootx64Overwritten,
            ["reRunExitCode"] = reRunExit,
            ["espBcdEnumAll"] = bcdStoreEnumAll.Trim(),
            ["bootExTest"] = new
            {
                sourceWindowsHasBootEfiEx = sourceHasEfiEx,
                bootExExitCode = bootExExit,
                bootExOutput = bootExOut.Trim(),
                bootExMatched2023Binary = bootExMatchedExBinary,
                bootExSignerHint
            },
            ["esp100MiBSpaceCalibration"] = new
            {
                partitionBytes = 100L * 1024 * 1024,
                fat32FormattedTotalBytes = totalBytes,
                fat32ClusterSizeBytes = clusterSize,
                freeBytesBeforeBcdboot = freeBeforeBcdboot,
                freeBytesAfterBcdboot = freeAfterBcdboot,
                actualConsumedBytes = actualFreeDeltaBytes,
                actualConsumedMiB = Math.Round(actualFreeDeltaBytes / (1024.0 * 1024.0), 2),
                writtenFileCount = fileCount,
                sumRawFileBytes = rawFileBytesSum,
                sumClusterRoundedFileBytes = clusterRoundedBytesSum,
                directoryAndMetadataOverheadBytes = actualFreeDeltaBytes - clusterRoundedBytesSum,
                bcdStoreBytes = bcdBytes,
                bcdLogsBytes = bcdLogBytes
            }
        };
    }

    private static Dictionary<string, object?> MeasureOfflineReagentc(
        CimSession session,
        int diskNum,
        Guid winRePartGuid)
    {
        string bcdeditExe = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
        string reagentcExe = @"W:\Windows\System32\reagentc.exe";

        var (_, bcdDefaultOut) = RunProcess(bcdeditExe, ["/store", @"S:\EFI\Microsoft\Boot\BCD", "/enum", "{default}", "/v"]);
        Match m = Regex.Match(bcdDefaultOut, @"\{[0-9a-fA-F\-]{36}\}");
        string osLoaderGuid = m.Success ? m.Value : string.Empty;

        bool winReWimExists = File.Exists(@"R:\Recovery\WindowsRE\winre.wim");
        long winReWimSize = winReWimExists ? new FileInfo(@"R:\Recovery\WindowsRE\winre.wim").Length : 0;

        var (setWithoutResetExit, setWithoutResetOut) = RunProcess(reagentcExe, ["/setreimage", "/path", @"R:\Recovery\WindowsRE", "/target", @"W:\Windows"]);
        string reagentXmlStaleFromBackup = File.Exists(@"W:\Windows\System32\Recovery\ReAgent.xml")
            ? File.ReadAllText(@"W:\Windows\System32\Recovery\ReAgent.xml")
            : "<missing>";

        // Reset stale ReAgent.xml (which carried InstallState=1 and OLD disk's WinRE partition GUID from live backup!)
        string reagentXmlPath = @"W:\Windows\System32\Recovery\ReAgent.xml";
        if (File.Exists(reagentXmlPath))
        {
            File.Delete(reagentXmlPath);
        }

        var (setExit, setOut) = RunProcess(reagentcExe, ["/setreimage", "/path", @"R:\Recovery\WindowsRE", "/target", @"W:\Windows"]);
        string reagentXmlAfterSet = File.Exists(reagentXmlPath)
            ? File.ReadAllText(reagentXmlPath)
            : "<missing>";

        var (_, bcdBeforeEnable) = RunProcess(bcdeditExe, ["/store", @"S:\EFI\Microsoft\Boot\BCD", "/enum", "all", "/v"]);
        var (enableOsGuidExit, enableOsGuidOut) = RunProcess(reagentcExe, ["/enable", "/osguid", osLoaderGuid]);
        var (_, bcdAfterEnable) = RunProcess(bcdeditExe, ["/store", @"S:\EFI\Microsoft\Boot\BCD", "/enum", "all", "/v"]);
        var (offlineInfoExit, offlineInfoOut) = RunProcess(reagentcExe, ["/info", "/target", @"W:\Windows"]);

        string reagentXmlAfterEnable = File.Exists(@"W:\Windows\System32\Recovery\ReAgent.xml")
            ? File.ReadAllText(@"W:\Windows\System32\Recovery\ReAgent.xml")
            : "<missing>";

        // Apply §5.3 GPT attributes 0x8000000000000001 (PlatformRequired bit 0 + NoDefaultDriveLetter bit 63) and remove R:
        RemoveDriveLetterIfPresent(session, diskNum, 'R');
        using (CimInstance pRe = FindPartitionByGuid(session, diskNum, winRePartGuid))
        {
            using var attrParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("GptType", GptWinReType, CimType.String, CimFlags.In),
                CimMethodParameter.Create("IsHidden", false, CimType.Boolean, CimFlags.In),
                CimMethodParameter.Create("NoDefaultDriveLetter", true, CimType.Boolean, CimFlags.In)
            };
            _ = session.InvokeMethod(pRe, "SetAttributes", attrParams);
        }

        var (_, partsAfterWmiAttr) = S3NativeInterop.QueryGptLayoutWin32(diskNum);
        ulong? wmiGptAttr = partsAfterWmiAttr.FirstOrDefault(p => p.UniqueGuid == winRePartGuid)?.GptAttributes;

        ulong finalGptAttr = wmiGptAttr ?? 0UL;
        if (finalGptAttr != 0x8000000000000001UL)
        {
            finalGptAttr = S3NativeInterop.SetGptPartitionAttributesWin32(diskNum, winRePartGuid, 0x8000000000000001UL);
        }

        return new Dictionary<string, object?>
        {
            ["winReWimPresentOnR"] = winReWimExists,
            ["winReWimSizeBytes"] = winReWimSize,
            ["targetBcdOsLoaderGuid"] = osLoaderGuid,
            ["setreimageWithoutResetExitCode"] = setWithoutResetExit,
            ["setreimageWithoutResetOutput"] = setWithoutResetOut.Trim(),
            ["reAgentXmlStaleFromOnlineBackup"] = RedactXmlGuidsIfNeeded(reagentXmlStaleFromBackup),
            ["setreimageAfterResetExitCode"] = setExit,
            ["setreimageAfterResetOutput"] = setOut.Trim(),
            ["enableOsGuidExitCode"] = enableOsGuidExit,
            ["enableOsGuidOutput"] = enableOsGuidOut.Trim(),
            ["espBcdModifiedByOfflineEnableOsGuid"] = !string.Equals(bcdBeforeEnable.Trim(), bcdAfterEnable.Trim(), StringComparison.Ordinal),
            ["espBcdAfterEnableOsGuid"] = bcdAfterEnable.Trim(),
            ["offlineReagentcInfoExitCode"] = offlineInfoExit,
            ["offlineReagentcInfoOutput"] = offlineInfoOut.Trim(),
            ["reAgentXmlAfterSetReimage"] = RedactXmlGuidsIfNeeded(reagentXmlAfterSet),
            ["reAgentXmlAfterEnableOsGuid"] = RedactXmlGuidsIfNeeded(reagentXmlAfterEnable),
            ["wmiSetAttributesHex"] = wmiGptAttr.HasValue ? $"0x{wmiGptAttr.Value:X16}" : "null",
            ["finalWinReGptAttributesHex"] = $"0x{finalGptAttr:X16}"
        };
    }

    private static void InstallStartupProbeTaskIntoOfflineWindows(string winRoot)
    {
        // Write a tiny boot probe PowerShell script + Setup/Startup cmd hooked into offline SYSTEM Setup CmdLine or Run service?
        // Even better without touching Winlogon SetupType: register a tiny Windows Service or Group Policy Startup script?
        // Simplest zero-side-effect boot recorder: drop C:\SysBackS3BootProbe.ps1 so BOTH an AtStartup Scheduled Task XML (or service cmd) AND vmrun can call it!
        // Look: how can an offline Windows image run a command automatically at boot as SYSTEM even if user login isn't reached?
        // By adding a one-shot service in offline SYSTEM\ControlSet001\Services\SysBackS3BootProbe:
        // ImagePath = "cmd.exe /c powershell.exe -NoProfile -ExecutionPolicy Bypass -File %SystemRoot%\Temp\s3-boot-probe.ps1"
        // Start = 2 (AUTO_START), Type = 16 (WIN32_OWN_PROCESS)! When SCM starts it at boot, cmd.exe runs s3-boot-probe.ps1 (writing s3-boot-state.json to ALL writable fixed volumes!), and exits (SCM logs harmless 1053 after 30s or exits immediately without affecting anything!).
        string scriptDir = Path.Combine(winRoot, @"Windows\Temp");
        Directory.CreateDirectory(scriptDir);
        string ps1Path = Path.Combine(scriptDir, "s3-boot-probe.ps1");

        string ps1 = @"
$ErrorActionPreference = 'Continue'
try {
    for ($i = 0; $i -lt 15; $i++) {
        if (Get-Partition -ErrorAction SilentlyContinue) { break }
        Start-Sleep -Seconds 1
    }
    Start-Sleep -Seconds 3
    $sysDrive = $env:SystemDrive
    $sysRoot = $env:SystemRoot
    $cPart = Get-Partition -DriveLetter C -ErrorAction SilentlyContinue
    $cDisk = if ($cPart) { Get-Disk -Number $cPart.DiskNumber -ErrorAction SilentlyContinue } else { $null }
    $bootLetter = $sysRoot.Substring(0, 1)
    $bootPart = Get-Partition -DriveLetter $bootLetter -ErrorAction SilentlyContinue
    $bootDisk = if ($bootPart) { Get-Disk -Number $bootPart.DiskNumber -ErrorAction SilentlyContinue } else { $null }
    $pitOnC = if (Test-Path 'C:\SysBackT23Sample\pit_check.txt') { (Get-Content 'C:\SysBackT23Sample\pit_check.txt' -Raw).Trim() } else { '<missing>' }
    $pitOnSys = if (Test-Path ""$sysDrive\SysBackT23Sample\pit_check.txt"") { (Get-Content ""$sysDrive\SysBackT23Sample\pit_check.txt"" -Raw).Trim() } else { '<missing>' }
    $reagentOut = (& ""$sysRoot\System32\reagentc.exe"" /info 2>&1 | Out-String).Trim()
    $bcdCurOut = (& ""$sysRoot\System32\bcdedit.exe"" /enum '{current}' 2>&1 | Out-String).Trim()
    $mdKey = Get-Item 'HKLM:\SYSTEM\MountedDevices' -ErrorAction SilentlyContinue
    $dosMap = [ordered]@{}
    if ($mdKey) {
        foreach ($vn in ($mdKey.GetValueNames() | Where-Object { $_ -like '\DosDevices\?:' } | Sort-Object)) {
            $bytes = [byte[]]$mdKey.GetValue($vn)
            if ($bytes -and $bytes.Length -eq 24 -and [System.Text.Encoding]::ASCII.GetString($bytes, 0, 8) -eq 'DMIO:ID:') {
                $gBytes = New-Object byte[] 16
                [Array]::Copy($bytes, 8, $gBytes, 0, 16)
                $dosMap[$vn] = 'DMIO:ID:' + ([Guid]::new($gBytes)).ToString('D')
            } elseif ($bytes) {
                $dosMap[$vn] = 'HEX:' + ([BitConverter]::ToString($bytes) -replace '-','')
            }
        }
    }
    $allVols = Get-Volume | Where-Object { $_.DriveType -eq 'Fixed' } | Select-Object DriveLetter, FileSystemLabel, Size | ForEach-Object {
        @{ driveLetter = [string]$_.DriveLetter; label = [string]$_.FileSystemLabel; sizeBytes = [int64]$_.Size }
    }

    $obj = [ordered]@{
        recordedUtc = [DateTimeOffset]::UtcNow.ToString('O')
        envSystemDrive = $sysDrive
        envSystemRoot = $sysRoot
        cDrivePartitionGuid = if ($cPart) { [string]$cPart.Guid } else { '<none>' }
        cDriveDiskSizeGiB = if ($cDisk) { [Math]::Round($cDisk.Size / 1GB, 1) } else { 0 }
        bootVolumeDriveLetter = $bootLetter
        bootPartitionGuid = if ($bootPart) { [string]$bootPart.Guid } else { '<none>' }
        bootDiskSizeGiB = if ($bootDisk) { [Math]::Round($bootDisk.Size / 1GB, 1) } else { 0 }
        pitSampleOnC = $pitOnC
        pitSampleOnSystemDrive = $pitOnSys
        mountedDevicesDosMap = $dosMap
        reagentcInfo = $reagentOut
        bcdCurrent = $bcdCurOut
        fixedVolumes = @($allVols)
    }
    $json = $obj | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText(""$sysRoot\Temp\s3-last-boot.json"", $json, [System.Text.UTF8Encoding]::new($false))
    foreach ($d in [System.IO.DriveInfo]::GetDrives()) {
        if ($d.IsReady -and $d.DriveType -eq 'Fixed') {
            try {
                [System.IO.File]::WriteAllText((Join-Path $d.RootDirectory.FullName 's3-last-boot.json'), $json, [System.Text.UTF8Encoding]::new($false))
            } catch {}
        }
    }
    try {
        $sp = New-Object System.IO.Ports.SerialPort 'COM1', 115200, 'None', 8, 'One'
        $sp.Encoding = [System.Text.UTF8Encoding]::new($false)
        $sp.Open()
        $sp.WriteLine('===S3_BOOT_JSON_BEGIN===')
        $sp.WriteLine($json)
        $sp.WriteLine('===S3_BOOT_JSON_END===')
        $sp.Close()
    } catch {}
} catch {
    try {
        $errTxt = ($_ | Out-String)
        [System.IO.File]::WriteAllText(""$env:SystemRoot\Temp\s3-boot-err.txt"", $errTxt)
        $sp = New-Object System.IO.Ports.SerialPort 'COM1', 115200, 'None', 8, 'One'
        $sp.Open()
        $sp.WriteLine('===S3_BOOT_ERR===')
        $sp.WriteLine($errTxt)
        $sp.WriteLine('===S3_BOOT_JSON_END===')
        $sp.Close()
    } catch {}
}
";
        File.WriteAllText(ps1Path, ps1, new UTF8Encoding(false));

        // Register auto-start boot probe in offline SYSTEM hive ControlSet001\Services\SysBackS3Probe
        S3NativeInterop.EnablePrivilege("SeBackupPrivilege");
        S3NativeInterop.EnablePrivilege("SeRestorePrivilege");
        string sysHive = Path.Combine(winRoot, @"Windows\System32\config\SYSTEM");
        string mountName = $"S3Svc_{Guid.NewGuid():N}";
        int rc = RegLoadKeyForSvc(mountName, sysHive);
        if (rc == 0)
        {
            try
            {
                using RegistryKey? selectKey = Registry.LocalMachine.OpenSubKey($@"{mountName}\Select", writable: false);
                int currentSet = Convert.ToInt32(selectKey?.GetValue("Current") ?? 1, CultureInfo.InvariantCulture);
                string csName = $"ControlSet{currentSet:D3}";
                using RegistryKey svcKey = Registry.LocalMachine.CreateSubKey($@"{mountName}\{csName}\Services\SysBackS3Probe");
                svcKey.SetValue("Type", 16, RegistryValueKind.DWord);
                svcKey.SetValue("Start", 2, RegistryValueKind.DWord);
                svcKey.SetValue("ErrorControl", 0, RegistryValueKind.DWord);
                svcKey.SetValue("ObjectName", "LocalSystem", RegistryValueKind.String);
                svcKey.SetValue(
                    "ImagePath",
                    @"%SystemRoot%\System32\cmd.exe /c start """" /b ""%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -ExecutionPolicy Bypass -File ""%SystemRoot%\Temp\s3-boot-probe.ps1""",
                    RegistryValueKind.ExpandString);
                svcKey.Flush();
            }
            finally
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                UnLoadKeyForSvc(mountName);
            }
        }
    }

    private static int RegLoadKeyForSvc(string subKey, string file)
    {
        return NativeRegLoad(new IntPtr(unchecked((int)0x80000002)), subKey, file);
    }

    private static void UnLoadKeyForSvc(string subKey)
    {
        _ = NativeRegUnload(new IntPtr(unchecked((int)0x80000002)), subKey);
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", EntryPoint = "RegLoadKeyW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int NativeRegLoad(IntPtr hKey, string lpSubKey, string lpFile);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", EntryPoint = "RegUnLoadKeyW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int NativeRegUnload(IntPtr hKey, string lpSubKey);

    private static string DetectPhaseFromOpticalOrDefault()
    {
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType == DriveType.CDRom)
                {
                    string phaseFile = Path.Combine(d.RootDirectory.FullName, "s3-phase.txt");
                    if (File.Exists(phaseFile))
                    {
                        string val = File.ReadAllText(phaseFile, Encoding.UTF8).Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            return val;
                        }
                    }
                }
            }
            catch
            {
                // ignore
            }
        }

        return "1";
    }

    private static string RegisterDisk2UefiFirmwareEntryAndConfigureDisplayOrder(string espDriveColon, string cdromFwGuid)
    {
        string bcdedit = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
        var (copyRc, copyOut) = RunProcess(bcdedit, ["/copy", "{bootmgr}", "/d", "SysBack-S3-Disk2"]);
        if (copyRc != 0)
        {
            throw new InvalidOperationException($"bcdedit /copy {{bootmgr}} failed ({copyRc}): {copyOut}");
        }

        Match m = Regex.Match(copyOut, @"\{[0-9a-fA-F\-]{36}\}");
        if (!m.Success)
        {
            throw new InvalidOperationException($"Could not parse GUID from bcdedit /copy output: {copyOut}");
        }

        string newGuid = m.Value;

        // IMPORTANT S3 FINDING: {newGuid} copied from {bootmgr} already carries path=\EFI\Microsoft\Boot\bootmgfw.efi.
        // Configure {fwbootmgr} displayorder BEFORE switching {newGuid}'s device to partition=S:, because once
        // UEFI NVRAM holds two bootmgr entries pointing to two distinct ESPs (Disk 0 and Disk 2), any subsequent
        // bcdedit invocation without /store fails BcdOpenSystemStore (ambiguous multiple system devices)!
        _ = RunProcess(bcdedit, ["/set", "{fwbootmgr}", "displayorder", newGuid, "/addfirst"]);
        if (!string.IsNullOrWhiteSpace(cdromFwGuid))
        {
            _ = RunProcess(bcdedit, ["/set", "{fwbootmgr}", "displayorder", cdromFwGuid, "/addfirst"]);
        }

        var (r1, o1) = RunProcess(bcdedit, ["/set", newGuid, "device", $"partition={espDriveColon}"]);
        if (r1 != 0)
        {
            throw new InvalidOperationException($"bcdedit /set device on {newGuid} failed: {o1}");
        }

        return newGuid;
    }

    private static void SetFirmwareBootSequence(string fwGuid)
    {
        string bcdedit = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
        var (rc, output) = RunProcess(bcdedit, ["/set", "{fwbootmgr}", "bootsequence", fwGuid]);
        if (rc != 0)
        {
            throw new InvalidOperationException($"bcdedit bootsequence {fwGuid} failed ({rc}): {output}");
        }
    }

    private static void ClearAndInitializeEmptyGpt(CimSession session, int diskNum)
    {
        using (CimInstance d = GetDiskByNumber(session, diskNum))
        {
            int style = Convert.ToInt32(d.CimInstanceProperties["PartitionStyle"].Value, CultureInfo.InvariantCulture);
            if (style != 0)
            {
                using var cp = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("RemoveData", true, CimType.Boolean, CimFlags.In),
                    CimMethodParameter.Create("RemoveOEM", true, CimType.Boolean, CimFlags.In),
                    CimMethodParameter.Create("ZeroOutEntireDisk", false, CimType.Boolean, CimFlags.In)
                };
                _ = session.InvokeMethod(d, "Clear", cp);
            }
        }

        RefreshDisk(session, diskNum);
        using (CimInstance d2 = GetDiskByNumber(session, diskNum))
        {
            using var ip = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("PartitionStyle", (ushort)2, CimType.UInt16, CimFlags.In)
            };
            _ = session.InvokeMethod(d2, "Initialize", ip);
        }

        foreach (CimInstance autoPart in QueryPartitionsOnDisk(session, diskNum))
        {
            using (autoPart)
            {
                _ = session.InvokeMethod(autoPart, "DeleteObject", null);
            }
        }
    }

    private static (uint ReturnValue, long? ActualOffset, long? ActualSize) CreateGptPartition(
        CimSession session,
        int diskNum,
        long offsetBytes,
        long sizeBytes,
        string gptType,
        long? alignmentBytes = 1048576L)
    {
        using CimInstance disk = GetDiskByNumber(session, diskNum);
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("Offset", (ulong)offsetBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("Size", (ulong)sizeBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("GptType", gptType, CimType.String, CimFlags.In),
            CimMethodParameter.Create("AssignDriveLetter", false, CimType.Boolean, CimFlags.In)
        };
        if (alignmentBytes.HasValue)
        {
            inParams.Add(CimMethodParameter.Create("Alignment", (uint)alignmentBytes.Value, CimType.UInt32, CimFlags.In));
        }

        CimMethodResult res = session.InvokeMethod(disk, "CreatePartition", inParams);
        uint rv = Convert.ToUInt32(res.ReturnValue.Value, CultureInfo.InvariantCulture);

        long? actOff = null;
        long? actSize = null;
        if (TryGetOutParam(res, "CreatedPartition") is CimInstance created)
        {
            using (created)
            {
                actOff = Convert.ToInt64(created.CimInstanceProperties["Offset"]?.Value ?? 0L, CultureInfo.InvariantCulture);
                actSize = Convert.ToInt64(created.CimInstanceProperties["Size"]?.Value ?? 0L, CultureInfo.InvariantCulture);
            }
        }

        return (rv, actOff, actSize);
    }

    private static (string DriveRoot, char? NewlyAssignedLetter) GetExistingOrAssignDriveRoot(
        CimSession session,
        int diskNum,
        Guid partGuid,
        char preferredLetter)
    {
        RefreshStorageCache(session, diskNum);
        using (CimInstance partition = FindPartitionByGuid(session, diskNum, partGuid))
        {
            if (partition.CimInstanceProperties["AccessPaths"]?.Value is string[] paths)
            {
                string? existingLetterRoot = paths.FirstOrDefault(p =>
                    p.Length >= 2 &&
                    char.IsLetter(p[0]) &&
                    p[1] == ':' &&
                    char.ToUpperInvariant(p[0]) != 'X');
                if (existingLetterRoot is not null)
                {
                    string norm = existingLetterRoot.EndsWith('\\') ? existingLetterRoot : existingLetterRoot + "\\";
                    if (Directory.Exists(norm))
                    {
                        return (norm, null);
                    }
                }
            }
        }

        _ = AssignDriveLetterOrWin32Mount(session, diskNum, partGuid, preferredLetter);
        return ($"{char.ToUpperInvariant(preferredLetter)}:\\", char.ToUpperInvariant(preferredLetter));
    }

    private static string AssignDriveLetterOrWin32Mount(CimSession session, int diskNum, Guid partGuid, char letter)
    {
        char upper = char.ToUpperInvariant(letter);
        RefreshStorageCache(session, diskNum);
        using CimInstance partition = FindPartitionByGuid(session, diskNum, partGuid);
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("AccessPath", $"{upper}:", CimType.String, CimFlags.In)
        };
        CimMethodResult res = session.InvokeMethod(partition, "AddAccessPath", inParams);
        uint rv = Convert.ToUInt32(res.ReturnValue?.Value ?? 1u, CultureInfo.InvariantCulture);
        if (rv == 0 && Directory.Exists($"{upper}:\\"))
        {
            return "MSFT_Partition.AddAccessPath";
        }

        string volGuidPath = ResolveVolumeGuidPathForPartition(session, diskNum, partGuid);
        _ = S3NativeInterop.DeleteVolumeMountPointW($"{upper}:\\");
        if (!S3NativeInterop.SetVolumeMountPointW($"{upper}:\\", volGuidPath))
        {
            throw new InvalidOperationException(
                $"Both AddAccessPath({upper}: rv={rv}) and SetVolumeMountPointW({upper}:\\ -> {volGuidPath}) failed.");
        }

        return $"SetVolumeMountPointW(AddAccessPathRv={rv})";
    }

    private static void RemoveDriveLetterIfPresent(CimSession session, int diskNum, char letter)
    {
        char upper = char.ToUpperInvariant(letter);
        string target = $"{upper}:\\";
        foreach (CimInstance p in QueryPartitionsOnDisk(session, diskNum))
        {
            using (p)
            {
                if (p.CimInstanceProperties["AccessPaths"]?.Value is string[] paths &&
                    paths.Any(ap => string.Equals(ap, target, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(ap, $"{upper}:", StringComparison.OrdinalIgnoreCase)))
                {
                    using var inParams = new CimMethodParametersCollection
                    {
                        CimMethodParameter.Create("AccessPath", $"{upper}:", CimType.String, CimFlags.In)
                    };
                    _ = session.InvokeMethod(p, "RemoveAccessPath", inParams);
                }
            }
        }

        if (Directory.Exists(target))
        {
            _ = S3NativeInterop.DeleteVolumeMountPointW(target);
        }
    }

    private static (uint ReturnValue, string? ExtendedStatus) FormatMsftVolume(
        CimSession session,
        CimInstance volume,
        string fileSystem,
        string label,
        bool force = false)
    {
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("FileSystem", fileSystem, CimType.String, CimFlags.In),
            CimMethodParameter.Create("FileSystemLabel", label, CimType.String, CimFlags.In),
            CimMethodParameter.Create("Full", false, CimType.Boolean, CimFlags.In),
            CimMethodParameter.Create("Force", force, CimType.Boolean, CimFlags.In)
        };
        CimMethodResult res = session.InvokeMethod(volume, "Format", inParams);
        uint rv = Convert.ToUInt32(res.ReturnValue?.Value ?? 1u, CultureInfo.InvariantCulture);
        string? ext = null;
        if (TryGetOutParam(res, "ExtendedStatus") is CimInstance extInst)
        {
            using (extInst)
            {
                ext = extInst.CimInstanceProperties["Description"]?.Value?.ToString()
                      ?? extInst.CimInstanceProperties["ErrorCode"]?.Value?.ToString();
            }
        }

        return (rv, ext);
    }

    private static object? TryGetOutParam(CimMethodResult result, string paramName) =>
        result.OutParameters.FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string NormalizeDiskUniqueId(string raw)
    {
        string t = raw.Trim();
        return t.StartsWith("eui.", StringComparison.OrdinalIgnoreCase) ? t[4..].Trim() : t;
    }

    private static CimInstance FindAndVerifyAllowedTargetDisk(CimSession session, string allowedUniqueId)
    {
        CimInstance? match = null;
        int matchCount = 0;
        string normAllowed = NormalizeDiskUniqueId(allowedUniqueId);

        foreach (CimInstance d in session.QueryInstances(StorageNamespace, "WQL", "SELECT * FROM MSFT_Disk"))
        {
            string uid = d.CimInstanceProperties["UniqueId"]?.Value?.ToString() ?? string.Empty;
            long size = Convert.ToInt64(d.CimInstanceProperties["Size"]?.Value ?? 0L, CultureInfo.InvariantCulture);
            bool idMatches = !string.IsNullOrWhiteSpace(uid) &&
                             (string.Equals(uid, allowedUniqueId, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(NormalizeDiskUniqueId(uid), normAllowed, StringComparison.OrdinalIgnoreCase));

            if (idMatches)
            {
                matchCount++;
                if (match is not null || size < 150L * 1024 * 1024 * 1024)
                {
                    d.Dispose();
                    match?.Dispose();
                    throw new InvalidOperationException("SAFETY GATE BLOCKED: Duplicate or wrong-capacity disk matched allowlist ID!");
                }

                match = d;
            }
            else
            {
                d.Dispose();
            }
        }

        if (match is null || matchCount != 1)
        {
            match?.Dispose();
            throw new InvalidOperationException("SAFETY GATE BLOCKED: Allowed target disk UniqueId was not uniquely found.");
        }

        return match;
    }

    private static void RefreshStorageCache(CimSession session, int diskNum)
    {
        try
        {
            RefreshDisk(session, diskNum);
        }
        catch
        {
            // ignore transient refresh failure
        }
    }

    private static string ResolveVolumeGuidPathForPartition(CimSession session, int diskNum, Guid partGuid)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            using CimInstance part = FindPartitionByGuid(session, diskNum, partGuid);
            if (part.CimInstanceProperties["AccessPaths"]?.Value is string[] paths)
            {
                string? volGuid = paths.FirstOrDefault(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
                if (volGuid is not null)
                {
                    return volGuid.EndsWith('\\') ? volGuid : volGuid + "\\";
                }
            }

            foreach (CimInstance assocVol in session.EnumerateAssociatedInstances(
                         StorageNamespace,
                         part,
                         "MSFT_PartitionToVolume",
                         "MSFT_Volume",
                         "Partition",
                         "Volume"))
            {
                using (assocVol)
                {
                    string? vPath = assocVol.CimInstanceProperties["Path"]?.Value?.ToString();
                    if (!string.IsNullOrWhiteSpace(vPath) && vPath.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
                    {
                        return vPath.EndsWith('\\') ? vPath : vPath + "\\";
                    }
                }
            }

            RefreshStorageCache(session, diskNum);
            Thread.Sleep(400);
        }

        throw new InvalidOperationException($"Partition {{{partGuid:D}}} did not expose a \\\\?\\Volume{{guid}}\\ path.");
    }

    private static CimInstance? WaitAndFindMsftVolumeForPartition(
        CimSession session,
        int diskNum,
        Guid partGuid,
        string? fallbackVolPath,
        int maxAttempts = 20)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using CimInstance part = FindPartitionByGuid(session, diskNum, partGuid);
                foreach (CimInstance assocVol in session.EnumerateAssociatedInstances(
                             StorageNamespace,
                             part,
                             "MSFT_PartitionToVolume",
                             "MSFT_Volume",
                             "Partition",
                             "Volume"))
                {
                    return assocVol;
                }
            }
            catch
            {
                // fallback below
            }

            if (!string.IsNullOrWhiteSpace(fallbackVolPath))
            {
                CimInstance? byPath = FindMsftVolumeByGuidPath(session, fallbackVolPath);
                if (byPath is not null)
                {
                    return byPath;
                }
            }

            RefreshStorageCache(session, diskNum);
            Thread.Sleep(400);
        }

        return null;
    }

    private static CimInstance GetDiskByNumber(CimSession session, int diskNum) =>
        session.QueryInstances(StorageNamespace, "WQL", $"SELECT * FROM MSFT_Disk WHERE Number = {diskNum}").First();

    private static void RefreshDisk(CimSession session, int diskNum)
    {
        using CimInstance d = GetDiskByNumber(session, diskNum);
        _ = session.InvokeMethod(d, "Refresh", null);
    }

    private static CimInstance[] QueryPartitionsOnDisk(CimSession session, int diskNum) =>
        session.QueryInstances(StorageNamespace, "WQL", $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNum}").ToArray();

    private static CimInstance FindPartitionByGuid(CimSession session, int diskNum, Guid partGuid)
    {
        string target = $"{{{partGuid:D}}}";
        foreach (CimInstance p in QueryPartitionsOnDisk(session, diskNum))
        {
            string g = p.CimInstanceProperties["Guid"]?.Value?.ToString() ?? string.Empty;
            if (string.Equals(g, target, StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }

            p.Dispose();
        }

        throw new InvalidOperationException($"Partition {target} not found on Disk {diskNum}.");
    }

    private static string GetPartitionVolumeGuidPath(CimInstance partition)
    {
        if (partition.CimInstanceProperties["AccessPaths"]?.Value is string[] paths)
        {
            string? volGuid = paths.FirstOrDefault(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
            if (volGuid is not null)
            {
                return volGuid.EndsWith('\\') ? volGuid : volGuid + "\\";
            }
        }

        throw new InvalidOperationException("Partition has no \\\\?\\Volume{guid}\\ access path.");
    }

    private static CimInstance? FindMsftVolumeByGuidPath(CimSession session, string volumeGuidPathWithSlash)
    {
        foreach (CimInstance v in session.QueryInstances(StorageNamespace, "WQL", "SELECT * FROM MSFT_Volume"))
        {
            string path = v.CimInstanceProperties["Path"]?.Value?.ToString() ?? string.Empty;
            if (string.Equals(path.TrimEnd('\\'), volumeGuidPathWithSlash.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }

            v.Dispose();
        }

        return null;
    }

    private static CimInstance? FindEncryptableVolume(CimSession session, string volumeGuidPathWithSlash)
    {
        string norm = NormalizeBraceGuidOrPath(volumeGuidPathWithSlash);
        foreach (CimInstance enc in session.QueryInstances(BitLockerNamespace, "WQL", "SELECT * FROM Win32_EncryptableVolume"))
        {
            string devId = NormalizeBraceGuidOrPath(enc.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? string.Empty);
            if (string.Equals(devId, norm, StringComparison.OrdinalIgnoreCase))
            {
                return enc;
            }

            enc.Dispose();
        }

        return null;
    }

    private static string NormalizeBraceGuidOrPath(string raw)
    {
        string t = raw.Trim().TrimEnd('\\');
        int o = t.IndexOf('{');
        int c = t.IndexOf('}');
        return (o >= 0 && c > o) ? t[(o + 1)..c].ToUpperInvariant() : t.ToUpperInvariant();
    }

    private static Dictionary<string, object?> QueryEncryptableVolumeStateSummary(CimSession session, string volumeGuidPath)
    {
        using CimInstance? enc = FindEncryptableVolume(session, volumeGuidPath);
        if (enc is null)
        {
            return new Dictionary<string, object?> { ["encryptableVolumePresent"] = false };
        }

        CimMethodResult lockRes = session.InvokeMethod(enc, "GetLockStatus", null);
        CimMethodResult convRes = session.InvokeMethod(enc, "GetConversionStatus", null);
        CimMethodResult protRes = session.InvokeMethod(enc, "GetProtectionStatus", null);

        return new Dictionary<string, object?>
        {
            ["encryptableVolumePresent"] = true,
            ["lockStatus"] = Convert.ToUInt32(TryGetOutParam(lockRes, "LockStatus") ?? 99u, CultureInfo.InvariantCulture),
            ["conversionStatus"] = Convert.ToUInt32(TryGetOutParam(convRes, "ConversionStatus") ?? 99u, CultureInfo.InvariantCulture),
            ["protectionStatus"] = Convert.ToUInt32(TryGetOutParam(protRes, "ProtectionStatus") ?? 99u, CultureInfo.InvariantCulture)
        };
    }

    private static (int ExitCode, string Output) RunProcess(string exePath, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(120_000);
        return (p.ExitCode, $"{stdout}\n{stderr}");
    }

    private static string DetectUefiCaHint(string efiBinaryPath)
    {
        byte[] bytes = File.ReadAllBytes(efiBinaryPath);
        string ascii = Encoding.ASCII.GetString(bytes);
        string utf16 = Encoding.Unicode.GetString(bytes);
        bool has2023 = ascii.Contains("Windows UEFI CA 2023", StringComparison.OrdinalIgnoreCase) ||
                       utf16.Contains("Windows UEFI CA 2023", StringComparison.OrdinalIgnoreCase);
        bool has2011 = ascii.Contains("Microsoft Windows Production PCA 2011", StringComparison.OrdinalIgnoreCase) ||
                       utf16.Contains("Microsoft Windows Production PCA 2011", StringComparison.OrdinalIgnoreCase);
        return (has2023, has2011) switch
        {
            (true, false) => "Windows UEFI CA 2023",
            (false, true) => "Microsoft Windows Production PCA 2011",
            (true, true) => "Both 2011 & 2023 present",
            _ => "Unknown CA"
        };
    }

    private static string Sha256File(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string MaskId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "<empty>";
        }

        string t = id.Trim();
        return t.Length <= 8 ? "****" : $"{t[..4]}...{t[^4..]}";
    }

    private static string RedactXmlGuidsIfNeeded(string xml) => xml;

    private static string FindBackupStoreRoot()
    {
        foreach (DriveInfo d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType == DriveType.Fixed &&
                    !d.Name.StartsWith("X:", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(Path.Combine(d.RootDirectory.FullName, "S3Stage")))
                {
                    return d.RootDirectory.FullName;
                }
            }
            catch
            {
                // skip
            }
        }

        throw new InvalidOperationException("BackupStore with S3Stage not found.");
    }

    private static void ShutdownWinPe()
    {
        string wpeutil = Path.Combine(Environment.SystemDirectory, "wpeutil.exe");
        if (File.Exists(wpeutil))
        {
            using Process? p = Process.Start(new ProcessStartInfo(wpeutil, "Shutdown")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(15_000);
        }
    }
}
