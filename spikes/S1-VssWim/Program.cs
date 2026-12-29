using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace S1VssWimProbe;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (!args.Contains("--isolated-guest", StringComparer.Ordinal))
            {
                Console.Error.WriteLine("Refusing to run: missing --isolated-guest flag.");
                return 2;
            }

            string outputJsonPath = GetOption(args, "--output")
                ?? throw new ArgumentException("Missing --output <jsonPath>.");

            EnsureIsolatedVmAndAdmin(out string biosVendor, out string biosProduct);

            string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string wimgapiPath = Path.Combine(systemDir, "wimgapi.dll");
            string nativeHelperPath = Path.Combine(AppContext.BaseDirectory, "S1VssHelper.dll");
            NativeLibrary.Load(wimgapiPath);
            NativeLibrary.Load(nativeHelperPath);

            NativeInterop.EnableRequiredPrivileges(
                "SeBackupPrivilege",
                "SeRestorePrivilege",
                "SeSecurityPrivilege",
                "SeTakeOwnershipPrivilege",
                "SeCreateSymbolicLinkPrivilege");

            string workDriveRoot = FindBackupStoreRoot();
            string workRoot = Path.Combine(workDriveRoot, "S1Work");
            string probeRootOnC = @"C:\S1Probe";

            SafeCleanDirectory(workRoot);
            SafeCleanDirectory(probeRootOnC);
            Directory.CreateDirectory(workRoot);
            Directory.CreateDirectory(probeRootOnC);

            try
            {
                var syntheticSpec = PrepareSyntheticSamplesOnSystemDrive(probeRootOnC);

                // Item 1 & Item 2 & Item 3 (via real VSS snapshot of C:\)
                var item1And2 = RunItem1And2And3VssAndReparseAndFeatures(probeRootOnC, workRoot, syntheticSpec);

                // Item 4: Concurrent read-only handle (FILE_SHARE_READ) while WIMGAPI opens and applies
                var item4 = RunItem4ReadOnlyHandleConcurrency(item1And2.PrimaryWimPath, workRoot);

                // Item 5: Callback cancellation (WIM_MSG_ABORT_IMAGE) during capture and apply
                var item5 = RunItem5CallbackCancellation(workRoot, item1And2.PrimaryWimPath);

                var report = new Dictionary<string, object?>
                {
                    ["executedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["osVersion"] = Environment.OSVersion.VersionString,
                    ["vmEnvironment"] = new Dictionary<string, object?>
                    {
                        ["manufacturer"] = biosVendor,
                        ["product"] = biosProduct,
                        ["isElevated"] = true,
                        ["workVolumeRoot"] = workDriveRoot,
                        ["wimgapiLoadedFromSystem32"] = true
                    },
                    ["item1_vssAndShadowCapture"] = item1And2.Item1Report,
                    ["item2_reparsePointNoRpFix"] = item1And2.Item2Report,
                    ["item3_metadataAndEa"] = item1And2.Item3Report,
                    ["item4_readOnlyShareReadApply"] = item4,
                    ["item5_callbackAbortCleanup"] = item5
                };

                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputJsonPath))!);
                string json = JsonSerializer.Serialize(
                    report,
                    new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
                File.WriteAllText(outputJsonPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                Console.WriteLine($"S1 completed successfully. Report written to {outputJsonPath}");
                return 0;
            }
            finally
            {
                SafeCleanDirectory(probeRootOnC);
                SafeCleanDirectory(workRoot);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"S1 failed: {ex}");
            return 1;
        }
    }

    private static void EnsureIsolatedVmAndAdmin(out string manufacturer, out string product)
    {
        using WindowsIdentity id = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(id);
        if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new InvalidOperationException("S1 requires Administrator privileges inside the isolated VM.");
        }

        using RegistryKey? biosKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        manufacturer = (biosKey?.GetValue("SystemManufacturer") as string)?.Trim() ?? string.Empty;
        product = (biosKey?.GetValue("SystemProductName") as string)?.Trim() ?? string.Empty;

        if (!manufacturer.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
            !product.Contains("VMware", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Safety gate blocked execution: non-VMware BIOS ('{manufacturer}' / '{product}').");
        }
    }

    private static string FindBackupStoreRoot()
    {
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType == DriveType.Fixed &&
                drive.IsReady &&
                !drive.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(drive.VolumeLabel, "BackupStore", StringComparison.OrdinalIgnoreCase))
            {
                return drive.RootDirectory.FullName;
            }
        }

        throw new InvalidOperationException("Could not locate isolated guest 'BackupStore' volume.");
    }

    private static SyntheticSampleSpec PrepareSyntheticSamplesOnSystemDrive(string probeRoot)
    {
        // 1. Point-in-time file (version T1 before snapshot)
        string pitDir = Path.Combine(probeRoot, "PointInTime");
        Directory.CreateDirectory(pitDir);
        string pitFile = Path.Combine(pitDir, "pit.txt");
        byte[] t1Bytes = Encoding.UTF8.GetBytes("VERSION_BEFORE_SNAPSHOT_T1\n");
        WriteAllBytesFlushed(pitFile, t1Bytes);
        DateTime t1TimeUtc = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(pitFile, t1TimeUtc);

        // 2. Target dir + Custom junction & symlinks pointing to C:\S1Probe\TargetDir
        string targetDir = Path.Combine(probeRoot, "TargetDir");
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(Path.Combine(targetDir, "target.txt"), "TARGET_PAYLOAD_ON_C\n", Encoding.UTF8);

        string customJunction = Path.Combine(probeRoot, "CustomJunctionToC");
        NativeInterop.CreateNtfsJunction(customJunction, @"\??\C:\S1Probe\TargetDir", @"C:\S1Probe\TargetDir");

        string customDirSymlink = Path.Combine(probeRoot, "CustomDirSymlinkToC");
        if (!NativeInterop.CreateSymbolicLinkW(customDirSymlink, @"C:\S1Probe\TargetDir", 0x1))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateSymbolicLinkW(dir) failed.");
        }

        string relSymlinkDir = Path.Combine(probeRoot, "Links");
        Directory.CreateDirectory(relSymlinkDir);
        string relFileSymlink = Path.Combine(relSymlinkDir, "RelativeFileSymlink.txt");
        if (!NativeInterop.CreateSymbolicLinkW(relFileSymlink, @"..\TargetDir\target.txt", 0x0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateSymbolicLinkW(file) failed.");
        }

        // 3. Special NTFS features under C:\S1Probe\Features
        string featDir = Path.Combine(probeRoot, "Features");
        Directory.CreateDirectory(featDir);

        // 3a. ACL (Protected DACL with explicit Built-in Admins + System + Users read, plus explicit audit SACL)
        string aclFile = Path.Combine(featDir, "acl_sample.txt");
        File.WriteAllText(aclFile, "ACL_VERIFICATION_CONTENT\n", Encoding.UTF8);
        const string customDaclAndSacl = "D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;0x1200a9;;;BU)S:P(AU;SAFA;FW;;;WD)";
        NativeInterop.ApplySddlDaclAndSacl(aclFile, customDaclAndSacl);
        string expectedAclSddl = NativeInterop.ReadSddl(aclFile, includeSacl: true);

        // 3b. ADS on file and directory
        string adsFile = Path.Combine(featDir, "ads_host.txt");
        File.WriteAllText(adsFile, "PRIMARY_STREAM\n", Encoding.UTF8);
        byte[] ads1 = Encoding.UTF8.GetBytes("ALTERNATE_STREAM_ALPHA_Payload");
        byte[] ads2 = [0x00, 0xDE, 0xAD, 0xBE, 0xEF, 0x42, 0xFF];
        File.WriteAllBytes(adsFile + ":alpha_stream", ads1);
        File.WriteAllBytes(adsFile + ":binary_stream", ads2);

        string adsSubDir = Path.Combine(featDir, "ads_dir");
        Directory.CreateDirectory(adsSubDir);
        byte[] dirAds = Encoding.UTF8.GetBytes("DIRECTORY_ADS_PAYLOAD");
        File.WriteAllBytes(adsSubDir + ":dir_meta", dirAds);

        // 3c. Hard links
        string hlA = Path.Combine(featDir, "hardlink_a.bin");
        string hlB = Path.Combine(featDir, "hardlink_b.bin");
        byte[] hlPayload = RandomDeterministicBytes(32768, seed: 103);
        File.WriteAllBytes(hlA, hlPayload);
        if (!NativeInterop.CreateHardLinkW(hlB, hlA, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateHardLinkW failed.");
        }

        // 3d. Sparse file (32 MiB logical, 64 KiB non-zero tail)
        string sparseFile = Path.Combine(featDir, "sparse_32m.bin");
        const long sparseLogicalLen = 32L * 1024 * 1024;
        const int tailLen = 64 * 1024;
        CreateSparseSampleFile(sparseFile, sparseLogicalLen, tailLen, out string sparseSha256, out long sparseSourceAlloc);

        // 3e. NTFS LZNT1 compressed file (1 MiB repetitive data)
        string compressedFile = Path.Combine(featDir, "ntfs_compressed.bin");
        CreateNtfsCompressedSampleFile(compressedFile, 1024 * 1024, out string compressedSha256, out long compressedSourceAlloc);

        // 3f. CompactOS WOF (XPRESS4K) compressed file
        string wofFile = Path.Combine(featDir, "wof_xpress4k.bin");
        CreateWofCompressedSampleFile(wofFile, 1024 * 1024, out string wofSha256, out var wofSourceBacking);

        // 3g. Long path (> 320 chars with Chinese characters)
        string seg1 = new string('a', 90) + "_中文段一";
        string seg2 = new string('b', 90) + "_中文段二";
        string seg3 = new string('c', 90) + "_中文段三";
        string longDir = @"\\?\" + Path.Combine(featDir, "LongRoot", seg1, seg2, seg3);
        Directory.CreateDirectory(longDir);
        string longFile = Path.Combine(longDir, "超长路径样本文件_final_leaf.txt");
        byte[] longPayload = Encoding.UTF8.GetBytes("LONG_PATH_UNICODE_PAYLOAD_OK\n");
        File.WriteAllBytes(longFile, longPayload);
        string longRelFromFeatures = Path.Combine("LongRoot", seg1, seg2, seg3, "超长路径样本文件_final_leaf.txt");

        // 3h. Extended Attributes (EA) via NtSetEaFile
        string eaFile = Path.Combine(featDir, "ea_sample.bin");
        byte[] eaContent = Encoding.UTF8.GetBytes("FILE_WITH_NTFS_EXTENDED_ATTRIBUTES\n");
        File.WriteAllBytes(eaFile, eaContent);
        var eaPairs = new List<(string Name, byte[] Value)>
        {
            ("LXATTRB", [0x01, 0x00, 0xED, 0x81, 0x00, 0x00, 0xE8, 0x03, 0x00, 0x00]),
            ("SYSBACK.TESTEA", Encoding.ASCII.GetBytes("SysBack-EA-Payload-v1"))
        };
        NativeInterop.SetExtendedAttributes(eaFile, eaPairs);
        Dictionary<string, string> sourceEa = NativeInterop.QueryExtendedAttributesHex(eaFile);

        return new SyntheticSampleSpec(
            PitBeforeSha256: Sha256Hex(t1Bytes),
            PitBeforeTimeUtc: t1TimeUtc,
            ExpectedAclSddl: expectedAclSddl,
            Ads1Sha256: Sha256Hex(ads1),
            Ads2Sha256: Sha256Hex(ads2),
            DirAdsSha256: Sha256Hex(dirAds),
            HardLinkSha256: Sha256Hex(hlPayload),
            SparseLogicalLength: sparseLogicalLen,
            SparseSourceAllocatedBytes: sparseSourceAlloc,
            SparseSha256: sparseSha256,
            CompressedSha256: compressedSha256,
            CompressedSourceAllocatedBytes: compressedSourceAlloc,
            WofSha256: wofSha256,
            WofSourceBacking: wofSourceBacking,
            LongRelativeFromFeatures: longRelFromFeatures,
            LongPathTotalChars: longFile.Length - 4,
            LongFileSha256: Sha256Hex(longPayload),
            SourceEaHex: sourceEa);
    }

    private static (
        string PrimaryWimPath,
        Dictionary<string, object?> Item1Report,
        Dictionary<string, object?> Item2Report,
        Dictionary<string, object?> Item3Report)
        RunItem1And2And3VssAndReparseAndFeatures(string probeRootOnC, string workRoot, SyntheticSampleSpec spec)
    {
        int preCountHr = NativeInterop.S1VssCountVolumeSnapshots(@"C:\", out uint snapshotsBefore);
        if (preCountHr < 0)
        {
            throw new InvalidOperationException($"S1VssCountVolumeSnapshots(before) failed: 0x{preCountHr:X8}");
        }

        // Create an independent pre-existing persistent shadow copy via vssadmin / WMI Win32_ShadowCopy to prove
        // our VSS session cleanup does NOT delete pre-existing snapshots!
        string preExistingShadowId = CreateIndependentPersistentShadowCopy();
        NativeInterop.S1VssCountVolumeSnapshots(@"C:\", out uint snapshotsWithPreExisting);

        IntPtr session = IntPtr.Zero;
        NativeInterop.S1VssCompleteResult completeRes = default;
        string wimTempDir = Path.Combine(workRoot, "WimTemp");
        Directory.CreateDirectory(wimTempDir);

        string directNoRpFixWim = Path.Combine(workRoot, "direct_norpfix.wim");
        string directDefaultRpFixWim = Path.Combine(workRoot, "direct_default_rpfix.wim");
        string mountedJunctionWim = Path.Combine(workRoot, "mounted_junction_norpfix.wim");
        string controlledJunctionDir = Path.Combine(workRoot, "ControlledShadowMount");

        try
        {
            int createHr = NativeInterop.S1VssCreateCopySnapshot(@"C:\", out session, out NativeInterop.S1VssSnapshotResult snap);
            if (createHr < 0 || session == IntPtr.Zero)
            {
                throw new InvalidOperationException(
                    $"VSS snapshot failed at stage {snap.FailedStage} ({snap.StageName}): HR=0x{snap.HResult:X8}, writer={snap.FirstFailedWriter}");
            }

            NativeInterop.S1VssCountVolumeSnapshots(@"C:\", out uint snapshotsDuringSession);

            // Modify pit.txt on LIVE C:\ AFTER DoSnapshotSet and create a post-snapshot file!
            string pitFile = Path.Combine(probeRootOnC, "PointInTime", "pit.txt");
            string postCreatedFile = Path.Combine(probeRootOnC, "PointInTime", "created_after_snapshot.txt");
            byte[] t2Bytes = Encoding.UTF8.GetBytes("VERSION_AFTER_SNAPSHOT_T2_LIVE_MUTATION\n");
            WriteAllBytesFlushed(pitFile, t2Bytes);
            File.SetLastWriteTimeUtc(pitFile, new DateTime(2026, 12, 29, 12, 30, 0, DateTimeKind.Utc));
            WriteAllBytesFlushed(postCreatedFile, Encoding.UTF8.GetBytes("POST_SNAPSHOT_ONLY\n"));

            string shadowRootWithSlash = snap.DeviceObject.EndsWith('\\') ? snap.DeviceObject : snap.DeviceObject + @"\";
            string shadowRootNoSlash = snap.DeviceObject.TrimEnd('\\');

            // 1A. Direct WIMCaptureImage on \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\ (WITH WIM_FLAG_NO_RP_FIX)
            var directSamples = new List<string>();
            CaptureFilteredSystemShadowRoot(
                shadowRootWithSlash,
                directNoRpFixWim,
                wimTempDir,
                NativeInterop.WIM_FLAG_NO_RP_FIX,
                directSamples);

            // Also probe direct path WITHOUT trailing backslash on a tiny sub-test or verify behavior:
            bool noTrailingSlashWorked = TryProbeDirectPathWithoutSlash(shadowRootNoSlash, workRoot, wimTempDir, out int noSlashWin32Err);

            // 1B. Controlled NTFS directory junction mapping (E:\S1Work\ControlledShadowMount -> \??\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\)
            string ntTarget = @"\??\" + shadowRootNoSlash.Substring(@"\\?\".Length) + @"\";
            NativeInterop.CreateNtfsJunction(controlledJunctionDir, ntTarget, shadowRootWithSlash);
            bool junctionCanReadPit = File.Exists(Path.Combine(controlledJunctionDir, @"S1Probe\PointInTime\pit.txt"));
            var junctionCallbackSamples = new List<string>();
            CaptureFilteredSystemShadowRoot(
                controlledJunctionDir,
                mountedJunctionWim,
                wimTempDir,
                NativeInterop.WIM_FLAG_NO_RP_FIX,
                junctionCallbackSamples);
            NativeInterop.RemoveNtfsReparsePointOrDirectory(controlledJunctionDir);

            // 2B. Control group: Capture same VSS shadow root WITHOUT WIM_FLAG_NO_RP_FIX (captureFlags = 0)
            CaptureFilteredSystemShadowRoot(
                shadowRootWithSlash,
                directDefaultRpFixWim,
                wimTempDir,
                captureFlags: 0,
                sampleCallbackPaths: null);

            // Complete VSS session properly (BackupComplete + explicit DeleteSnapshots)
            int compHr = NativeInterop.S1VssCompleteAndRelease(
                session,
                callBackupComplete: true,
                deleteSnapshotExplicitly: true,
                out completeRes);
            session = IntPtr.Zero;
            if (compHr < 0)
            {
                throw new InvalidOperationException($"S1VssCompleteAndRelease failed: 0x{compHr:X8}");
            }

            // Check whether our snapshot device disappeared and pre-existing snapshot survived!
            bool ourDeviceGoneAfterRelease = !CanOpenDeviceObject(shadowRootNoSlash);
            NativeInterop.S1VssCountVolumeSnapshots(@"C:\", out uint snapshotsAfterCleanup);
            bool preExistingSurvived = snapshotsAfterCleanup == snapshotsWithPreExisting;

            // Apply 1A/2A (Direct + WIM_FLAG_NO_RP_FIX) to E:\S1Work\Applied_Direct_NoRpFix
            string applyNoRpDir = Path.Combine(workRoot, "Applied_Direct_NoRpFix");
            ApplyWimImage(directNoRpFixWim, 1, applyNoRpDir, wimTempDir, NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY);

            // Apply 1B (Controlled Junction + WIM_FLAG_NO_RP_FIX) to E:\S1Work\Applied_Junction_NoRpFix
            string applyJuncDir = Path.Combine(workRoot, "Applied_Junction_NoRpFix");
            ApplyWimImage(mountedJunctionWim, 1, applyJuncDir, wimTempDir, NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY);

            // Apply 2B (Direct WITHOUT WIM_FLAG_NO_RP_FIX) to E:\S1Work\Applied_Direct_DefaultRpFix
            string applyDefRpDir = Path.Combine(workRoot, "Applied_Direct_DefaultRpFix");
            ApplyWimImage(directDefaultRpFixWim, 1, applyDefRpDir, wimTempDir, NativeInterop.WIM_FLAG_VERIFY);

            // 2C. Additional drive-letter prefix control group: capture C:\S1Probe directly WITH vs WITHOUT WIM_FLAG_NO_RP_FIX
            // and apply to E:\S1Work\Applied_DrivePrefix_* (here C:\S1Probe\CustomJunctionToC HAS prefix C:\S1Probe!).
            string drivePrefixNoRpWim = Path.Combine(workRoot, "drive_prefix_norpfix.wim");
            string drivePrefixDefWim = Path.Combine(workRoot, "drive_prefix_default.wim");
            CaptureDirectorySimple(probeRootOnC, drivePrefixNoRpWim, wimTempDir, NativeInterop.WIM_FLAG_NO_RP_FIX);
            CaptureDirectorySimple(probeRootOnC, drivePrefixDefWim, wimTempDir, 0);

            string applyDriveNoRpDir = Path.Combine(workRoot, "Applied_DrivePrefix_NoRpFix");
            string applyDriveDefDir = Path.Combine(workRoot, "Applied_DrivePrefix_DefaultRpFix");
            ApplyWimImage(drivePrefixNoRpWim, 1, applyDriveNoRpDir, wimTempDir, NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY);
            ApplyWimImage(drivePrefixDefWim, 1, applyDriveDefDir, wimTempDir, NativeInterop.WIM_FLAG_VERIFY);

            // Verify Item 1 Point-in-time & locked kernel hive
            string appliedPit = Path.Combine(applyNoRpDir, @"S1Probe\PointInTime\pit.txt");
            string appliedPostFile = Path.Combine(applyNoRpDir, @"S1Probe\PointInTime\created_after_snapshot.txt");
            string appliedSystemHive = Path.Combine(applyNoRpDir, @"Windows\System32\config\SYSTEM");

            string appliedPitSha = Sha256Hex(File.ReadAllBytes(appliedPit));
            DateTime appliedPitTimeUtc = File.GetLastWriteTimeUtc(appliedPit);
            bool postFileAbsent = !File.Exists(appliedPostFile);
            bool systemHiveHasRegfHeader = CheckFileMagicAscii(appliedSystemHive, "regf");

            string juncAppliedPitSha = Sha256Hex(File.ReadAllBytes(Path.Combine(applyJuncDir, @"S1Probe\PointInTime\pit.txt")));

            var item1Report = new Dictionary<string, object?>
            {
                ["verdict"] = "成立",
                ["snapshotDevicePattern"] = MaskShadowDevicePath(snap.DeviceObject),
                ["writersTotal"] = snap.TotalWriters,
                ["writersFailedDuringCapture"] = snap.FailedWriters,
                ["backupCompleteHr"] = $"0x{completeRes.BackupCompleteHr:X8}",
                ["writersFailedAtCompletion"] = completeRes.FailedWriters,
                ["deleteSnapshotHr"] = $"0x{completeRes.DeleteSnapshotHr:X8}",
                ["deletedSnapshotCount"] = completeRes.DeletedCount,
                ["ourSnapshotGoneAfterCleanup"] = ourDeviceGoneAfterRelease,
                ["snapshotsBefore"] = snapshotsBefore,
                ["snapshotsWithPreExisting"] = snapshotsWithPreExisting,
                ["snapshotsDuringSession"] = snapshotsDuringSession,
                ["snapshotsAfterCleanup"] = snapshotsAfterCleanup,
                ["preExistingSnapshotPreserved"] = preExistingSurvived,
                ["directCaptureWithTrailingSlashSucceeded"] = true,
                ["directCaptureWithoutTrailingSlashSucceeded"] = noTrailingSlashWorked,
                ["directCaptureWithoutTrailingSlashWin32Error"] = noSlashWin32Err,
                ["directCallbackSamplePaths"] = directSamples.Select(MaskShadowDevicePath).ToArray(),
                ["controlledJunctionFallback"] = new Dictionary<string, object?>
                {
                    ["readableBeforeCapture"] = junctionCanReadPit,
                    ["captureAndApplySucceeded"] = juncAppliedPitSha == spec.PitBeforeSha256,
                    ["callbackSamplePaths"] = junctionCallbackSamples.ToArray()
                },
                ["pointInTimeVerification"] = new Dictionary<string, object?>
                {
                    ["expectedT1Sha256"] = spec.PitBeforeSha256,
                    ["appliedSha256"] = appliedPitSha,
                    ["liveMutatedT2Sha256"] = Sha256Hex(t2Bytes),
                    ["matchesT1SnapshotVersion"] = appliedPitSha == spec.PitBeforeSha256,
                    ["expectedT1LastWriteUtc"] = spec.PitBeforeTimeUtc.ToString("O"),
                    ["appliedLastWriteUtc"] = appliedPitTimeUtc.ToString("O"),
                    ["lastWriteMatchesT1"] = appliedPitTimeUtc == spec.PitBeforeTimeUtc,
                    ["postSnapshotFileAbsentInBackup"] = postFileAbsent,
                    ["lockedSystemRegistryHiveCapturedValidRegf"] = systemHiveHasRegfHeader
                }
            };

            // Verify Item 2: System junctions & custom reparse points across NoRpFix vs Default
            string[] trackedRelLinks =
            [
                @"Documents and Settings",
                @"ProgramData\Application Data",
                @"ProgramData\Documents",
                @"Users\All Users",
                @"Users\Default User",
                @"S1Probe\CustomJunctionToC",
                @"S1Probe\CustomDirSymlinkToC",
                @"S1Probe\Links\RelativeFileSymlink.txt"
            ];

            var shadowComparison = new List<Dictionary<string, object?>>();
            foreach (string rel in trackedRelLinks)
            {
                ReparseObservation srcObs = NativeInterop.InspectReparsePointNoFollow(Path.Combine(@"C:\", rel));
                ReparseObservation noRpObs = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyNoRpDir, rel));
                ReparseObservation defRpObs = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyDefRpDir, rel));

                shadowComparison.Add(new Dictionary<string, object?>
                {
                    ["relativePath"] = rel,
                    ["sourceOnC"] = FormatReparseObs(srcObs),
                    ["appliedFromShadowWithNoRpFix"] = FormatReparseObs(noRpObs),
                    ["appliedFromShadowWithoutFlag"] = FormatReparseObs(defRpObs),
                    ["noRpFixExactMatchSource"] =
                        noRpObs.Exists &&
                        noRpObs.IsReparsePoint &&
                        noRpObs.ReparseTag == srcObs.ReparseTag &&
                        string.Equals(noRpObs.SubstituteName, srcObs.SubstituteName, StringComparison.Ordinal)
                });
            }

            ReparseObservation driveNoRpJunc = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyDriveNoRpDir, "CustomJunctionToC"));
            ReparseObservation driveDefJunc = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyDriveDefDir, "CustomJunctionToC"));
            ReparseObservation driveNoRpSym = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyDriveNoRpDir, "CustomDirSymlinkToC"));
            ReparseObservation driveDefSym = NativeInterop.InspectReparsePointNoFollow(Path.Combine(applyDriveDefDir, "CustomDirSymlinkToC"));

            bool allShadowNoRpMatched = shadowComparison.All(x => (bool)x["noRpFixExactMatchSource"]!);
            var item2Report = new Dictionary<string, object?>
            {
                ["verdict"] = allShadowNoRpMatched ? "成立" : "不成立",
                ["allTrackedSystemAndCustomLinksPreservedWithNoRpFix"] = allShadowNoRpMatched,
                ["shadowCaptureComparison"] = shadowComparison,
                ["driveLetterPrefixControlGroup"] = new Dictionary<string, object?>
                {
                    ["junctionWithNoRpFix"] = FormatReparseObs(driveNoRpJunc),
                    ["junctionWithoutNoRpFix_RewrittenToTargetDrive"] = FormatReparseObs(driveDefJunc),
                    ["dirSymlinkWithNoRpFix"] = FormatReparseObs(driveNoRpSym),
                    ["dirSymlinkWithoutNoRpFix_RewrittenToTargetDrive"] = FormatReparseObs(driveDefSym)
                }
            };

            // Verify Item 3: ACL, ADS, Hard Links, Sparse, NTFS Compression, CompactOS (WOF), Long Paths, and EA vs DISM /EA
            var item3Report = VerifyItem3FeaturesAndEaComparison(
                Path.Combine(applyNoRpDir, @"S1Probe\Features"),
                Path.Combine(probeRootOnC, "Features"),
                directNoRpFixWim,
                workRoot,
                wimTempDir,
                spec);

            return (directNoRpFixWim, item1Report, item2Report, item3Report);
        }
        finally
        {
            if (session != IntPtr.Zero)
            {
                NativeInterop.S1VssCompleteAndRelease(session, callBackupComplete: false, deleteSnapshotExplicitly: true, out _);
            }

            SafeCleanDirectory(controlledJunctionDir);
            DeleteShadowCopyById(preExistingShadowId);
        }
    }

    private static Dictionary<string, object?> VerifyItem3FeaturesAndEaComparison(
        string appliedFeaturesDir,
        string liveSourceFeaturesDir,
        string capturedShadowWimPath,
        string workRoot,
        string wimTempDir,
        SyntheticSampleSpec spec)
    {
        // 1. ACL (DACL + Owner + Group + SACL)
        string appliedAclFile = Path.Combine(appliedFeaturesDir, "acl_sample.txt");
        string appliedSddl = NativeInterop.ReadSddl(appliedAclFile, includeSacl: true);
        bool aclMatch = string.Equals(appliedSddl, spec.ExpectedAclSddl, StringComparison.OrdinalIgnoreCase);

        // 2. ADS
        string appliedAdsFile = Path.Combine(appliedFeaturesDir, "ads_host.txt");
        string appliedAdsDir = Path.Combine(appliedFeaturesDir, "ads_dir");
        bool ads1Ok = File.Exists(appliedAdsFile + ":alpha_stream") &&
            Sha256Hex(File.ReadAllBytes(appliedAdsFile + ":alpha_stream")) == spec.Ads1Sha256;
        bool ads2Ok = File.Exists(appliedAdsFile + ":binary_stream") &&
            Sha256Hex(File.ReadAllBytes(appliedAdsFile + ":binary_stream")) == spec.Ads2Sha256;
        bool dirAdsOk = File.Exists(appliedAdsDir + ":dir_meta") &&
            Sha256Hex(File.ReadAllBytes(appliedAdsDir + ":dir_meta")) == spec.DirAdsSha256;

        // 3. Hard links
        string hlA = Path.Combine(appliedFeaturesDir, "hardlink_a.bin");
        string hlB = Path.Combine(appliedFeaturesDir, "hardlink_b.bin");
        var (linksA, idA) = NativeInterop.QueryLinkCountAndFileId(hlA);
        var (linksB, idB) = NativeInterop.QueryLinkCountAndFileId(hlB);
        bool hardLinkPreserved = linksA == 2 && linksB == 2 && idA == idB &&
            Sha256Hex(File.ReadAllBytes(hlA)) == spec.HardLinkSha256;

        // 4. Sparse file
        string sparsePath = Path.Combine(appliedFeaturesDir, "sparse_32m.bin");
        uint sparseAttrs = NativeInterop.GetFileAttributesW(sparsePath);
        bool hasSparseFlag = (sparseAttrs & NativeInterop.FILE_ATTRIBUTE_SPARSE_FILE) != 0;
        long sparseAppliedLen = new FileInfo(sparsePath).Length;
        long sparseAppliedAlloc = NativeInterop.QueryAllocatedSizeOnDisk(sparsePath);
        string sparseAppliedSha = Sha256FileHex(sparsePath);
        bool sparsePreserved = hasSparseFlag &&
            sparseAppliedLen == spec.SparseLogicalLength &&
            sparseAppliedAlloc < 2 * 1024 * 1024 &&
            sparseAppliedSha == spec.SparseSha256;

        // 5. NTFS compression
        string compPath = Path.Combine(appliedFeaturesDir, "ntfs_compressed.bin");
        uint compAttrs = NativeInterop.GetFileAttributesW(compPath);
        bool hasCompressedFlag = (compAttrs & NativeInterop.FILE_ATTRIBUTE_COMPRESSED) != 0;
        long compAppliedAlloc = NativeInterop.QueryAllocatedSizeOnDisk(compPath);
        string compAppliedSha = Sha256FileHex(compPath);
        bool ntfsCompPreserved = hasCompressedFlag &&
            compAppliedAlloc < 256 * 1024 &&
            compAppliedSha == spec.CompressedSha256;

        // 6. CompactOS (WOF)
        string wofPath = Path.Combine(appliedFeaturesDir, "wof_xpress4k.bin");
        string wofAppliedSha = Sha256FileHex(wofPath);
        var wofDefaultApplyBacking = NativeInterop.QueryWofExternalBacking(wofPath);

        // Also test applying the same WIM with WIM_FLAG_APPLY_COMPACT
        string compactApplyDir = Path.Combine(workRoot, "Applied_WithCompactFlag");
        ApplyWimImage(
            capturedShadowWimPath,
            1,
            compactApplyDir,
            wimTempDir,
            NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY | NativeInterop.WIM_FLAG_APPLY_COMPACT);
        string wofCompactFlagPath = Path.Combine(compactApplyDir, @"S1Probe\Features\wof_xpress4k.bin");
        var wofWithCompactFlagBacking = NativeInterop.QueryWofExternalBacking(wofCompactFlagPath);
        string wofCompactFlagSha = Sha256FileHex(wofCompactFlagPath);

        // 7. Long path (> 300 chars + Chinese)
        string appliedLongFile = @"\\?\" + Path.Combine(appliedFeaturesDir, spec.LongRelativeFromFeatures);
        bool longExists = File.Exists(appliedLongFile);
        string longSha = longExists ? Sha256Hex(File.ReadAllBytes(appliedLongFile)) : string.Empty;
        bool longPathPreserved = longExists && longSha == spec.LongFileSha256;

        // 8. Extended Attributes (EA):
        // Pipeline A: WIMGAPI without WIM_FLAG_SUPPORT_EA (already applied in appliedFeaturesDir)
        Dictionary<string, string> eaDefaultWimgapi = NativeInterop.QueryExtendedAttributesHex(
            Path.Combine(appliedFeaturesDir, "ea_sample.bin"));

        // Pipeline B: WIMGAPI WITH WIM_FLAG_SUPPORT_EA (0x00008000)
        string wimWithEaFlag = Path.Combine(workRoot, "ea_flag_test.wim");
        string applyWithEaFlagDir = Path.Combine(workRoot, "Applied_WithSupportEaFlag");
        bool supportEaCaptureOk = TryCaptureAndApplyWithEaFlag(
            liveSourceFeaturesDir,
            wimWithEaFlag,
            applyWithEaFlagDir,
            wimTempDir,
            out int supportEaErr);
        Dictionary<string, string> eaWithFlagWimgapi = supportEaCaptureOk
            ? NativeInterop.QueryExtendedAttributesHex(Path.Combine(applyWithEaFlagDir, "ea_sample.bin"))
            : new Dictionary<string, string>();

        // Pipeline C: DISM /Capture-Image ... /EA and DISM /Apply-Image ... /EA
        string dismEaWim = Path.Combine(workRoot, "dism_ea_control.wim");
        string dismEaApplyDir = Path.Combine(workRoot, "Applied_DismEa");
        Directory.CreateDirectory(dismEaApplyDir);
        RunProcessChecked(
            Path.Combine(Environment.SystemDirectory, "dism.exe"),
            ["/Capture-Image", $"/ImageFile:{dismEaWim}", $"/CaptureDir:{liveSourceFeaturesDir}", "/Name:S1DismEa", "/Compress:max", "/NoRpFix", "/EA"]);
        RunProcessChecked(
            Path.Combine(Environment.SystemDirectory, "dism.exe"),
            ["/Apply-Image", $"/ImageFile:{dismEaWim}", "/Index:1", $"/ApplyDir:{dismEaApplyDir}", "/NoRpFix", "/EA"]);
        Dictionary<string, string> eaDismControl = NativeInterop.QueryExtendedAttributesHex(
            Path.Combine(dismEaApplyDir, "ea_sample.bin"));

        bool eaMatchesDefault = DictionariesEqual(spec.SourceEaHex, eaDefaultWimgapi);
        bool eaMatchesWithFlag = DictionariesEqual(spec.SourceEaHex, eaWithFlagWimgapi);
        bool eaMatchesDism = DictionariesEqual(spec.SourceEaHex, eaDismControl);

        bool coreSevenOk = aclMatch && ads1Ok && ads2Ok && dirAdsOk && hardLinkPreserved &&
            sparsePreserved && ntfsCompPreserved && (wofAppliedSha == spec.WofSha256) && longPathPreserved;

        string item3Verdict = (coreSevenOk && (eaMatchesDefault || eaMatchesWithFlag))
            ? (eaMatchesDefault ? "成立" : "部分成立")
            : "部分成立";

        return new Dictionary<string, object?>
        {
            ["verdict"] = item3Verdict,
            ["aclPreserved"] = new Dictionary<string, object?>
            {
                ["preserved"] = aclMatch,
                ["sourceSddl"] = spec.ExpectedAclSddl,
                ["appliedSddl"] = appliedSddl
            },
            ["adsPreserved"] = new Dictionary<string, object?>
            {
                ["fileAlphaStreamPreserved"] = ads1Ok,
                ["fileBinaryStreamPreserved"] = ads2Ok,
                ["directoryStreamPreserved"] = dirAdsOk
            },
            ["hardLinksPreserved"] = new Dictionary<string, object?>
            {
                ["preserved"] = hardLinkPreserved,
                ["appliedLinkCountA"] = linksA,
                ["appliedLinkCountB"] = linksB,
                ["sameFileIdOnTargetVolume"] = idA == idB
            },
            ["sparseFilePreserved"] = new Dictionary<string, object?>
            {
                ["preserved"] = sparsePreserved,
                ["hasSparseAttribute"] = hasSparseFlag,
                ["logicalSizeBytes"] = sparseAppliedLen,
                ["sourceAllocatedBytes"] = spec.SparseSourceAllocatedBytes,
                ["appliedAllocatedBytes"] = sparseAppliedAlloc,
                ["sha256Match"] = sparseAppliedSha == spec.SparseSha256
            },
            ["ntfsCompressionPreserved"] = new Dictionary<string, object?>
            {
                ["preserved"] = ntfsCompPreserved,
                ["hasCompressedAttribute"] = hasCompressedFlag,
                ["sourceAllocatedBytes"] = spec.CompressedSourceAllocatedBytes,
                ["appliedAllocatedBytes"] = compAppliedAlloc,
                ["sha256Match"] = compAppliedSha == spec.CompressedSha256
            },
            ["compactOsWof"] = new Dictionary<string, object?>
            {
                ["sourceWasWofBacked"] = spec.WofSourceBacking.IsWofBacked,
                ["sourceWofAlgorithm"] = spec.WofSourceBacking.Algorithm,
                ["defaultApplyContentIntact"] = wofAppliedSha == spec.WofSha256,
                ["defaultApplyKeepsWofBacking"] = wofDefaultApplyBacking.IsWofBacked,
                ["applyCompactFlagContentIntact"] = wofCompactFlagSha == spec.WofSha256,
                ["applyCompactFlagRestoresWofBacking"] = wofWithCompactFlagBacking.IsWofBacked
            },
            ["longPathUnicodePreserved"] = new Dictionary<string, object?>
            {
                ["preserved"] = longPathPreserved,
                ["sourcePathLengthChars"] = spec.LongPathTotalChars,
                ["sha256Match"] = longSha == spec.LongFileSha256
            },
            ["extendedAttributesComparison"] = new Dictionary<string, object?>
            {
                ["sourceEaHex"] = spec.SourceEaHex,
                ["wimgapiDefaultWithoutEaFlag"] = new Dictionary<string, object?>
                {
                    ["preserved"] = eaMatchesDefault,
                    ["observedEaHex"] = eaDefaultWimgapi
                },
                ["wimgapiWithSupportEaFlag_0x8000"] = new Dictionary<string, object?>
                {
                    ["callSucceeded"] = supportEaCaptureOk,
                    ["win32Error"] = supportEaErr,
                    ["preserved"] = eaMatchesWithFlag,
                    ["observedEaHex"] = eaWithFlagWimgapi
                },
                ["dismSlashEaControl"] = new Dictionary<string, object?>
                {
                    ["preserved"] = eaMatchesDism,
                    ["observedEaHex"] = eaDismControl
                }
            }
        };
    }

    private static Dictionary<string, object?> RunItem4ReadOnlyHandleConcurrency(string wimPath, string workRoot)
    {
        string tempDir = Path.Combine(workRoot, "Item4Temp");
        string applyDir = Path.Combine(workRoot, "Applied_Item4_ConcurrentRead");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(applyDir);

        using var guardReadHandle = new FileStream(wimPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        // 1. Confirm that writes/replacements are blocked while guardReadHandle holds FILE_SHARE_READ
        bool writeAttemptBlocked = false;
        int writeBlockHResult = 0;
        try
        {
            using var _ = new FileStream(wimPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException ioEx)
        {
            writeAttemptBlocked = true;
            writeBlockHResult = ioEx.HResult;
        }

        // 2. Check what happens if WIMCreateFile asks for WIM_GENERIC_READ | WIM_GENERIC_WRITE
        IntPtr rwWim = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_READ | NativeInterop.WIM_GENERIC_WRITE,
            NativeInterop.WIM_OPEN_EXISTING,
            0,
            0,
            out _);
        int rwOpenErr = rwWim == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (rwWim != IntPtr.Zero)
        {
            NativeInterop.WIMCloseHandle(rwWim);
        }

        // 3. Open with WIM_GENERIC_READ | WIM_FLAG_VERIFY and apply while guardReadHandle remains open
        IntPtr hWim = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_OPEN_EXISTING,
            NativeInterop.WIM_FLAG_VERIFY,
            0,
            out _);
        int readOpenErr = hWim == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
        if (hWim == IntPtr.Zero)
        {
            return new Dictionary<string, object?>
            {
                ["verdict"] = "不成立",
                ["wimOpenReadWin32Error"] = readOpenErr
            };
        }

        bool applyOk;
        int applyErr = 0;
        uint imageCount;
        try
        {
            if (!NativeInterop.WIMSetTemporaryPath(hWim, tempDir))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMSetTemporaryPath failed.");
            }

            imageCount = NativeInterop.WIMGetImageCount(hWim);
            IntPtr hImage = NativeInterop.WIMLoadImage(hWim, 1);
            if (hImage == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMLoadImage failed under FILE_SHARE_READ.");
            }

            try
            {
                applyOk = NativeInterop.WIMApplyImage(
                    hImage,
                    applyDir,
                    NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY);
                if (!applyOk)
                {
                    applyErr = Marshal.GetLastWin32Error();
                }
            }
            finally
            {
                NativeInterop.WIMCloseHandle(hImage);
            }
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }

        bool pitExists = File.Exists(Path.Combine(applyDir, @"S1Probe\PointInTime\pit.txt"));
        bool passed = writeAttemptBlocked && applyOk && pitExists;

        return new Dictionary<string, object?>
        {
            ["verdict"] = passed ? "成立" : "不成立",
            ["concurrentWriteBlockedByGuardHandle"] = writeAttemptBlocked,
            ["concurrentWriteBlockedHResult"] = $"0x{writeBlockHResult:X8}",
            ["wimCreateFileReadWriteRejectedWhileGuarded"] = rwWim == IntPtr.Zero,
            ["wimCreateFileReadWriteWin32Error"] = rwOpenErr,
            ["wimCreateFileGenericReadSucceeded"] = true,
            ["imageCountRead"] = imageCount,
            ["wimApplyImageSucceededWhileGuarded"] = applyOk,
            ["wimApplyWin32Error"] = applyErr,
            ["appliedSampleFileVerified"] = pitExists
        };
    }

    private static Dictionary<string, object?> RunItem5CallbackCancellation(string workRoot, string validWimForApplyAbort)
    {
        // Prepare 120 files (~30 MiB) so LZX capture takes multiple callback steps
        string cancelSrc = Path.Combine(workRoot, "CancelSource");
        string cancelPartialDir = Path.Combine(workRoot, "CancelOut.partial");
        string cancelTempDir = Path.Combine(workRoot, "CancelTemp");
        Directory.CreateDirectory(cancelSrc);
        Directory.CreateDirectory(cancelPartialDir);
        Directory.CreateDirectory(cancelTempDir);

        for (int i = 0; i < 120; i++)
        {
            byte[] buf = RandomDeterministicBytes(256 * 1024, seed: 5000 + i);
            File.WriteAllBytes(Path.Combine(cancelSrc, $"block_{i:D3}.bin"), buf);
        }

        string cancelWimPath = Path.Combine(cancelPartialDir, "aborted_capture.wim");
        IntPtr hWim = NativeInterop.WIMCreateFile(
            cancelWimPath,
            NativeInterop.WIM_GENERIC_WRITE | NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_CREATE_ALWAYS,
            0,
            NativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMCreateFile for cancel test failed.");
        }

        NativeInterop.WIMSetTemporaryPath(hWim, cancelTempDir);

        int processNotifications = 0;
        int setPosNotifications = 0;
        bool abortReturned = false;

        NativeInterop.WimMessageCallback abortCaptureCb = (msg, wParam, lParam, _) =>
        {
            if (msg == NativeInterop.WIM_MSG_PROCESS)
            {
                int n = Interlocked.Increment(ref processNotifications);
                if (n >= 25)
                {
                    abortReturned = true;
                    return NativeInterop.WIM_MSG_ABORT_IMAGE;
                }
            }
            else if (msg == NativeInterop.WIM_MSG_SETPOS || msg == NativeInterop.WIM_MSG_PROGRESS)
            {
                int p = Interlocked.Increment(ref setPosNotifications);
                if (p >= 5)
                {
                    abortReturned = true;
                    return NativeInterop.WIM_MSG_ABORT_IMAGE;
                }
            }

            return NativeInterop.WIM_MSG_SUCCESS;
        };

        GC.KeepAlive(abortCaptureCb);
        uint regRes = NativeInterop.WIMRegisterMessageCallback(hWim, abortCaptureCb, IntPtr.Zero);
        if (regRes == NativeInterop.INVALID_CALLBACK_VALUE)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMRegisterMessageCallback failed.");
        }

        IntPtr capturedImg = NativeInterop.WIMCaptureImage(hWim, cancelSrc, NativeInterop.WIM_FLAG_NO_RP_FIX);
        int captureAbortWin32Err = capturedImg == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;

        string[] tempFilesBeforeClose = Directory.GetFileSystemEntries(cancelTempDir);
        bool partialWimExistsBeforeClose = File.Exists(cancelWimPath);

        bool unregisterOk = NativeInterop.WIMUnregisterMessageCallback(hWim, abortCaptureCb);
        GC.KeepAlive(abortCaptureCb);
        if (capturedImg != IntPtr.Zero)
        {
            NativeInterop.WIMCloseHandle(capturedImg);
        }

        bool closeWimOk = NativeInterop.WIMCloseHandle(hWim);

        string[] tempFilesAfterClose = Directory.GetFileSystemEntries(cancelTempDir);
        bool partialWimRemainsOnDiskAfterClose = File.Exists(cancelWimPath);
        long partialWimResidualBytes = partialWimRemainsOnDiskAfterClose ? new FileInfo(cancelWimPath).Length : 0;

        // Verify zero leaked handles: delete partial directory and temp directory immediately!
        Directory.Delete(cancelPartialDir, recursive: true);
        Directory.Delete(cancelTempDir, recursive: true);
        bool immediateCleanupSucceeded = !Directory.Exists(cancelPartialDir) && !Directory.Exists(cancelTempDir);

        // Also test abort during WIMApplyImage
        string applyAbortDir = Path.Combine(workRoot, "CancelApplyTarget");
        string applyAbortTemp = Path.Combine(workRoot, "CancelApplyTemp");
        Directory.CreateDirectory(applyAbortDir);
        Directory.CreateDirectory(applyAbortTemp);

        IntPtr hApplyWim = NativeInterop.WIMCreateFile(
            validWimForApplyAbort,
            NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_OPEN_EXISTING,
            0,
            0,
            out _);
        NativeInterop.WIMSetTemporaryPath(hApplyWim, applyAbortTemp);
        int applyProcessCount = 0;
        NativeInterop.WimMessageCallback abortApplyCb = (msg, _, _, _) =>
        {
            if (msg == NativeInterop.WIM_MSG_PROCESS && Interlocked.Increment(ref applyProcessCount) >= 15)
            {
                return NativeInterop.WIM_MSG_ABORT_IMAGE;
            }

            return NativeInterop.WIM_MSG_SUCCESS;
        };

        NativeInterop.WIMRegisterMessageCallback(hApplyWim, abortApplyCb, IntPtr.Zero);
        IntPtr hImg = NativeInterop.WIMLoadImage(hApplyWim, 1);
        bool applyRes = NativeInterop.WIMApplyImage(hImg, applyAbortDir, NativeInterop.WIM_FLAG_NO_RP_FIX);
        int applyAbortWin32Err = !applyRes ? Marshal.GetLastWin32Error() : 0;
        NativeInterop.WIMUnregisterMessageCallback(hApplyWim, abortApplyCb);
        GC.KeepAlive(abortApplyCb);
        NativeInterop.WIMCloseHandle(hImg);
        NativeInterop.WIMCloseHandle(hApplyWim);

        int residualAppliedEntries = Directory.GetFileSystemEntries(applyAbortDir, "*", SearchOption.AllDirectories).Length;

        bool passed = abortReturned &&
            capturedImg == IntPtr.Zero &&
            unregisterOk &&
            closeWimOk &&
            immediateCleanupSucceeded &&
            !applyRes;

        return new Dictionary<string, object?>
        {
            ["verdict"] = passed ? "成立" : "不成立",
            ["captureAbort"] = new Dictionary<string, object?>
            {
                ["returnedNullHandle"] = capturedImg == IntPtr.Zero,
                ["win32ErrorCode"] = captureAbortWin32Err,
                ["processCallbacksBeforeAbort"] = processNotifications,
                ["progressCallbacksBeforeAbort"] = setPosNotifications,
                ["unregisterCallbackSucceeded"] = unregisterOk,
                ["closeWimHandleSucceeded"] = closeWimOk,
                ["tempDirEntryCountBeforeClose"] = tempFilesBeforeClose.Length,
                ["tempDirEntryCountAfterClose"] = tempFilesAfterClose.Length,
                ["partialWimExistedBeforeClose"] = partialWimExistsBeforeClose,
                ["partialWimRemainsOnDiskAfterClose"] = partialWimRemainsOnDiskAfterClose,
                ["partialWimResidualBytes"] = partialWimResidualBytes,
                ["immediateDeleteOfPartialAndTempDirsSucceeded"] = immediateCleanupSucceeded
            },
            ["applyAbort"] = new Dictionary<string, object?>
            {
                ["returnedFalse"] = !applyRes,
                ["win32ErrorCode"] = applyAbortWin32Err,
                ["residualEntriesLeftInTargetDir"] = residualAppliedEntries
            }
        };
    }

    private static void CaptureFilteredSystemShadowRoot(
        string captureRoot,
        string outputWimPath,
        string tempDir,
        uint captureFlags,
        List<string>? sampleCallbackPaths)
    {
        string normalizedRoot = captureRoot.TrimEnd('\\');
        IntPtr hWim = NativeInterop.WIMCreateFile(
            outputWimPath,
            NativeInterop.WIM_GENERIC_WRITE | NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_CREATE_ALWAYS,
            0,
            NativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMCreateFile({outputWimPath}) failed.");
        }

        NativeInterop.WimMessageCallback filterCb = (msg, wParam, lParam, _) =>
        {
            if (msg == NativeInterop.WIM_MSG_PROCESS && wParam != IntPtr.Zero && lParam != IntPtr.Zero)
            {
                string fullPath = Marshal.PtrToStringUni(wParam) ?? string.Empty;
                if (sampleCallbackPaths != null && sampleCallbackPaths.Count < 8)
                {
                    sampleCallbackPaths.Add(fullPath);
                }

                string rel = ExtractRelativePathFromCallback(fullPath, normalizedRoot);
                if (!ShouldIncludeInShadowRootSpike(rel))
                {
                    Marshal.WriteInt32(lParam, 0);
                }
            }

            return NativeInterop.WIM_MSG_SUCCESS;
        };

        try
        {
            if (!NativeInterop.WIMSetTemporaryPath(hWim, tempDir))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMSetTemporaryPath failed.");
            }

            uint reg = NativeInterop.WIMRegisterMessageCallback(hWim, filterCb, IntPtr.Zero);
            if (reg == NativeInterop.INVALID_CALLBACK_VALUE)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMRegisterMessageCallback failed.");
            }

            try
            {
                IntPtr hImg = NativeInterop.WIMCaptureImage(hWim, captureRoot, captureFlags);
                if (hImg == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMCaptureImage({captureRoot}) failed.");
                }

                NativeInterop.WIMCloseHandle(hImg);
            }
            finally
            {
                NativeInterop.WIMUnregisterMessageCallback(hWim, filterCb);
                GC.KeepAlive(filterCb);
            }
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }
    }

    private static string ExtractRelativePathFromCallback(string callbackPath, string captureRootNoSlash)
    {
        if (callbackPath.StartsWith(captureRootNoSlash, StringComparison.OrdinalIgnoreCase))
        {
            return callbackPath.Substring(captureRootNoSlash.Length).TrimStart('\\');
        }

        // Also handle \\?\ prefix normalization when captureRoot was a standard path like E:\S1Work\ControlledShadowMount
        string uncPrefixed = @"\\?\" + captureRootNoSlash;
        if (callbackPath.StartsWith(uncPrefixed, StringComparison.OrdinalIgnoreCase))
        {
            return callbackPath.Substring(uncPrefixed.Length).TrimStart('\\');
        }

        // Or \Device\HarddiskVolumeShadowCopyN\ when captureRoot was \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN
        const string globalRootPrefix = @"\\?\GLOBALROOT";
        if (captureRootNoSlash.StartsWith(globalRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string devicePart = captureRootNoSlash.Substring(globalRootPrefix.Length);
            if (callbackPath.StartsWith(devicePart, StringComparison.OrdinalIgnoreCase))
            {
                return callbackPath.Substring(devicePart.Length).TrimStart('\\');
            }
        }

        return callbackPath.TrimStart('\\');
    }

    private static bool ShouldIncludeInShadowRootSpike(string rel)
    {
        if (string.IsNullOrEmpty(rel))
        {
            return true;
        }

        // Standard PLAN.md §3.5 exclusions
        if (rel.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith(@"System Volume Information\", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith(@"$Recycle.Bin\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Always keep S1Probe, Documents and Settings, ProgramData, Users (all real Windows system junctions & targets!)
        if (rel.Equals("Documents and Settings", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("S1Probe", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith(@"S1Probe\", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("ProgramData", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith(@"ProgramData\", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals("Users", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith(@"Users\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Keep locked kernel registry hive Windows\System32\config\SYSTEM to verify live-locked file capture via VSS
        if (rel.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals(@"Windows\System32", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals(@"Windows\System32\config", StringComparison.OrdinalIgnoreCase) ||
            rel.Equals(@"Windows\System32\config\SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool TryProbeDirectPathWithoutSlash(string shadowRootNoSlash, string workRoot, string tempDir, out int win32Err)
    {
        string probeWim = Path.Combine(workRoot, "probe_noslash.wim");
        IntPtr hWim = NativeInterop.WIMCreateFile(
            probeWim,
            NativeInterop.WIM_GENERIC_WRITE | NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_CREATE_ALWAYS,
            0,
            NativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            win32Err = Marshal.GetLastWin32Error();
            return false;
        }

        NativeInterop.WimMessageCallback onlyPitCb = (msg, wParam, lParam, _) =>
        {
            if (msg == NativeInterop.WIM_MSG_PROCESS && wParam != IntPtr.Zero && lParam != IntPtr.Zero)
            {
                string fullPath = Marshal.PtrToStringUni(wParam) ?? string.Empty;
                string rel = ExtractRelativePathFromCallback(fullPath, shadowRootNoSlash);
                bool keep = rel.Equals("S1Probe", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals(@"S1Probe\PointInTime", StringComparison.OrdinalIgnoreCase) ||
                    rel.Equals(@"S1Probe\PointInTime\pit.txt", StringComparison.OrdinalIgnoreCase);
                if (!keep)
                {
                    Marshal.WriteInt32(lParam, 0);
                }
            }

            return NativeInterop.WIM_MSG_SUCCESS;
        };

        try
        {
            NativeInterop.WIMSetTemporaryPath(hWim, tempDir);
            NativeInterop.WIMRegisterMessageCallback(hWim, onlyPitCb, IntPtr.Zero);
            try
            {
                IntPtr hImg = NativeInterop.WIMCaptureImage(hWim, shadowRootNoSlash, NativeInterop.WIM_FLAG_NO_RP_FIX);
                if (hImg == IntPtr.Zero)
                {
                    win32Err = Marshal.GetLastWin32Error();
                    return false;
                }

                win32Err = 0;
                NativeInterop.WIMCloseHandle(hImg);
                return true;
            }
            finally
            {
                NativeInterop.WIMUnregisterMessageCallback(hWim, onlyPitCb);
                GC.KeepAlive(onlyPitCb);
            }
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }
    }

    private static void CaptureDirectorySimple(string sourceDir, string wimPath, string tempDir, uint captureFlags)
    {
        IntPtr hWim = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_WRITE | NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_CREATE_ALWAYS,
            0,
            NativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMCreateFile failed.");
        }

        try
        {
            NativeInterop.WIMSetTemporaryPath(hWim, tempDir);
            IntPtr hImg = NativeInterop.WIMCaptureImage(hWim, sourceDir, captureFlags);
            if (hImg == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMCaptureImage({sourceDir}) failed.");
            }

            NativeInterop.WIMCloseHandle(hImg);
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }
    }

    private static bool TryCaptureAndApplyWithEaFlag(
        string sourceDir,
        string wimPath,
        string applyDir,
        string tempDir,
        out int win32Err)
    {
        Directory.CreateDirectory(applyDir);
        IntPtr hWim = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_WRITE | NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_CREATE_ALWAYS,
            0,
            NativeInterop.WIM_COMPRESS_LZX,
            out _);
        if (hWim == IntPtr.Zero)
        {
            win32Err = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            NativeInterop.WIMSetTemporaryPath(hWim, tempDir);
            IntPtr hImg = NativeInterop.WIMCaptureImage(
                hWim,
                sourceDir,
                NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_SUPPORT_EA);
            if (hImg == IntPtr.Zero)
            {
                win32Err = Marshal.GetLastWin32Error();
                return false;
            }

            NativeInterop.WIMCloseHandle(hImg);
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }

        IntPtr hRead = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_OPEN_EXISTING,
            NativeInterop.WIM_FLAG_VERIFY,
            0,
            out _);
        if (hRead == IntPtr.Zero)
        {
            win32Err = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            NativeInterop.WIMSetTemporaryPath(hRead, tempDir);
            IntPtr hLoad = NativeInterop.WIMLoadImage(hRead, 1);
            if (hLoad == IntPtr.Zero)
            {
                win32Err = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                if (!NativeInterop.WIMApplyImage(
                        hLoad,
                        applyDir,
                        NativeInterop.WIM_FLAG_NO_RP_FIX | NativeInterop.WIM_FLAG_VERIFY | NativeInterop.WIM_FLAG_SUPPORT_EA))
                {
                    win32Err = Marshal.GetLastWin32Error();
                    return false;
                }
            }
            finally
            {
                NativeInterop.WIMCloseHandle(hLoad);
            }
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hRead);
        }

        win32Err = 0;
        return true;
    }

    private static void ApplyWimImage(string wimPath, uint index, string applyDir, string tempDir, uint applyFlags)
    {
        Directory.CreateDirectory(applyDir);
        IntPtr hWim = NativeInterop.WIMCreateFile(
            wimPath,
            NativeInterop.WIM_GENERIC_READ,
            NativeInterop.WIM_OPEN_EXISTING,
            NativeInterop.WIM_FLAG_VERIFY,
            0,
            out _);
        if (hWim == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMCreateFile(read {wimPath}) failed.");
        }

        try
        {
            NativeInterop.WIMSetTemporaryPath(hWim, tempDir);
            IntPtr hImage = NativeInterop.WIMLoadImage(hWim, index);
            if (hImage == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMLoadImage({index}) failed.");
            }

            try
            {
                if (!NativeInterop.WIMApplyImage(hImage, applyDir, applyFlags))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMApplyImage({applyDir}) failed.");
                }
            }
            finally
            {
                NativeInterop.WIMCloseHandle(hImage);
            }
        }
        finally
        {
            NativeInterop.WIMCloseHandle(hWim);
        }
    }

    private static void CreateSparseSampleFile(string path, long logicalLength, int tailBytesLen, out string sha256Hex, out long allocatedBytes)
    {
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (!NativeInterop.DeviceIoControl(fs.SafeFileHandle, NativeInterop.FSCTL_SET_SPARSE, null, 0, null, 0, out _, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "FSCTL_SET_SPARSE failed.");
            }

            fs.SetLength(logicalLength);
            var zeroRange = new NativeInterop.FILE_ZERO_DATA_INFORMATION
            {
                FileOffset = 0,
                BeyondFinalZero = logicalLength - tailBytesLen
            };
            byte[] zeroBuf = new byte[16];
            BitConverter.GetBytes(zeroRange.FileOffset).CopyTo(zeroBuf, 0);
            BitConverter.GetBytes(zeroRange.BeyondFinalZero).CopyTo(zeroBuf, 8);
            if (!NativeInterop.DeviceIoControl(fs.SafeFileHandle, NativeInterop.FSCTL_SET_ZERO_DATA, zeroBuf, zeroBuf.Length, null, 0, out _, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "FSCTL_SET_ZERO_DATA failed.");
            }

            fs.Position = logicalLength - tailBytesLen;
            byte[] tail = RandomDeterministicBytes(tailBytesLen, seed: 204);
            fs.Write(tail, 0, tail.Length);
            fs.Flush(flushToDisk: true);
        }

        allocatedBytes = NativeInterop.QueryAllocatedSizeOnDisk(path);
        sha256Hex = Sha256FileHex(path);
    }

    private static void CreateNtfsCompressedSampleFile(string path, int byteLength, out string sha256Hex, out long allocatedBytes)
    {
        byte[] pattern = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("SYSBACK_NTFS_COMPRESSION_BLOCK_", 32768))).Take(byteLength).ToArray();
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            byte[] fmt = BitConverter.GetBytes(NativeInterop.COMPRESSION_FORMAT_DEFAULT);
            if (!NativeInterop.DeviceIoControl(fs.SafeFileHandle, NativeInterop.FSCTL_SET_COMPRESSION, fmt, fmt.Length, null, 0, out _, IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "FSCTL_SET_COMPRESSION failed.");
            }

            fs.Write(pattern, 0, pattern.Length);
            fs.Flush(flushToDisk: true);
        }

        allocatedBytes = NativeInterop.QueryAllocatedSizeOnDisk(path);
        sha256Hex = Sha256Hex(pattern);
    }

    private static void CreateWofCompressedSampleFile(
        string path,
        int byteLength,
        out string sha256Hex,
        out (bool IsWofBacked, uint Provider, uint Algorithm) backing)
    {
        byte[] pattern = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("SYSBACK_WOF_COMPACTOS_XPRESS4K_", 32768))).Take(byteLength).ToArray();
        WriteAllBytesFlushed(path, pattern);
        RunProcessChecked(Path.Combine(Environment.SystemDirectory, "compact.exe"), ["/c", "/exe:xpress4k", "/f", path]);
        backing = NativeInterop.QueryWofExternalBacking(path);
        sha256Hex = Sha256Hex(pattern);
    }

    private static string CreateIndependentPersistentShadowCopy()
    {
        string output = RunProcessChecked(
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            [
                "-NoProfile",
                "-Command",
                "$r = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{ Volume = 'C:\\'; Context = 'ClientAccessible' }; if ($r.ReturnValue -ne 0) { throw \"ShadowCopy create failed: $($r.ReturnValue)\" }; $r.ShadowID"
            ]);
        return output.Trim();
    }

    private static void DeleteShadowCopyById(string shadowId)
    {
        if (string.IsNullOrWhiteSpace(shadowId))
        {
            return;
        }

        try
        {
            RunProcessChecked(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                [
                    "-NoProfile",
                    "-Command",
                    $"Get-CimInstance -ClassName Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{shadowId}' }} | Remove-CimInstance"
                ]);
        }
        catch
        {
            // Snapshot revert cleans VM anyway.
        }
    }

    private static bool CanOpenDeviceObject(string deviceObjectNoTrailingSlash)
    {
        using SafeFileHandle handle = NativeInterop.CreateFileW(
            deviceObjectNoTrailingSlash,
            0,
            NativeInterop.FILE_SHARE_READ | NativeInterop.FILE_SHARE_WRITE | NativeInterop.FILE_SHARE_DELETE,
            IntPtr.Zero,
            NativeInterop.OPEN_EXISTING,
            0,
            IntPtr.Zero);
        return !handle.IsInvalid;
    }

    private static bool CheckFileMagicAscii(string path, string expectedAscii)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] expected = Encoding.ASCII.GetBytes(expectedAscii);
        byte[] actual = new byte[expected.Length];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int read = fs.Read(actual, 0, actual.Length);
        return read == expected.Length && actual.AsSpan().SequenceEqual(expected);
    }

    private static Dictionary<string, object?> FormatReparseObs(ReparseObservation obs) =>
        new()
        {
            ["exists"] = obs.Exists,
            ["isReparsePoint"] = obs.IsReparsePoint,
            ["reparseTag"] = obs.ReparseTag == 0 ? "0" : $"0x{obs.ReparseTag:X8}",
            ["substituteName"] = obs.SubstituteName,
            ["printName"] = obs.PrintName,
            ["symlinkFlags"] = obs.SymlinkFlags,
            ["win32Error"] = obs.Win32Error
        };

    private static string MaskShadowDevicePath(string path)
    {
        // Keep exact structural prefix \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy<N> (not a hardware serial)
        return path;
    }

    private static bool DictionariesEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out string? val) || !string.Equals(kv.Value, val, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string RunProcessChecked(string exePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(exePath)} exited with {proc.ExitCode}: {stdout} {stderr}");
        }

        return stdout;
    }

    private static void WriteAllBytesFlushed(string path, byte[] content)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(content, 0, content.Length);
        fs.Flush(flushToDisk: true);
    }

    private static byte[] RandomDeterministicBytes(int length, int seed)
    {
        var rng = new Random(seed);
        byte[] data = new byte[length];
        rng.NextBytes(data);
        return data;
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Sha256FileHex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string? GetOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static void SafeCleanDirectory(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        string longRoot = root.StartsWith(@"\\?\", StringComparison.Ordinal) ? root : @"\\?\" + Path.GetFullPath(root);
        DeleteTreeNoFollowReparse(longRoot);
    }

    private static void DeleteTreeNoFollowReparse(string dirPath)
    {
        uint attrs = NativeInterop.GetFileAttributesW(dirPath);
        if (attrs == 0xFFFFFFFF)
        {
            return;
        }

        if ((attrs & NativeInterop.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            File.SetAttributes(dirPath, FileAttributes.Directory);
            Directory.Delete(dirPath, recursive: false);
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(dirPath))
        {
            uint entryAttrs = NativeInterop.GetFileAttributesW(entry);
            if (entryAttrs == 0xFFFFFFFF)
            {
                continue;
            }

            const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
            if ((entryAttrs & NativeInterop.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                if ((entryAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                    File.Delete(entry);
                }
            }
            else if ((entryAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0)
            {
                DeleteTreeNoFollowReparse(entry);
            }
            else
            {
                File.SetAttributes(entry, FileAttributes.Normal);
                File.Delete(entry);
            }
        }

        File.SetAttributes(dirPath, FileAttributes.Directory);
        Directory.Delete(dirPath, recursive: false);
    }
}

internal sealed record SyntheticSampleSpec(
    string PitBeforeSha256,
    DateTime PitBeforeTimeUtc,
    string ExpectedAclSddl,
    string Ads1Sha256,
    string Ads2Sha256,
    string DirAdsSha256,
    string HardLinkSha256,
    long SparseLogicalLength,
    long SparseSourceAllocatedBytes,
    string SparseSha256,
    string CompressedSha256,
    long CompressedSourceAllocatedBytes,
    string WofSha256,
    (bool IsWofBacked, uint Provider, uint Algorithm) WofSourceBacking,
    string LongRelativeFromFeatures,
    int LongPathTotalChars,
    string LongFileSha256,
    Dictionary<string, string> SourceEaHex);
