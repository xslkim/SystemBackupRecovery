using System.Text;
using SysBack.Core.Diagnostics;
using SysBack.Windows.Boot;
using Xunit;

namespace SysBack.Windows.Tests.Boot;

public sealed class BootServicesTests : IDisposable
{
    private readonly string _tempRoot;

    public BootServicesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"SysBack_T41_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // ignore temp cleanup error
        }
    }

    [Fact]
    public void MountedDevicesBinaryCodec_EncodesAndDecodesExact24ByteDmioIdFormat()
    {
        // Exact GUID and 24-byte hex verified empirically in S3 Phase 2!
        Guid s3PartGuid = Guid.Parse("bb36ffaf-b65d-4470-8e46-3bbb31e66dc8");
        byte[] encoded = MountedDevicesBinaryCodec.EncodeGptPartitionMapping(s3PartGuid);

        Assert.Equal(24, encoded.Length);
        Assert.Equal("444D494F3A49443AAFFF36BB5DB670448E463BBB31E66DC8", Convert.ToHexString(encoded));

        Assert.True(MountedDevicesBinaryCodec.TryDecodeGptPartitionMapping(encoded, out Guid decoded));
        Assert.Equal(s3PartGuid, decoded);

        Assert.Throws<ArgumentException>(() => MountedDevicesBinaryCodec.EncodeGptPartitionMapping(Guid.Empty));
        Assert.False(MountedDevicesBinaryCodec.TryDecodeGptPartitionMapping(encoded[..23], out _));
        Assert.False(MountedDevicesBinaryCodec.TryDecodeGptPartitionMapping(new byte[24], out _));
    }

    [Fact]
    public void OfflineMountedDevices_WhenGuidAlreadyMatches_VerifiesOnlyWithoutBackingUpOrWriting_AndUnloads()
    {
        string winRoot = CreateSyntheticWindowsTree("win_same");
        string backupDir = Path.Combine(_tempRoot, "hive_bak_same");
        Guid sameGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var hive = new FakeOfflineHiveBackend();
        hive.SetBinary("MountedDevices", @"\DosDevices\C:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(sameGuid));
        hive.SetBinary("MountedDevices", @"\DosDevices\D:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(Guid.Parse("99999999-8888-7777-6666-555555555555")));

        var svc = new OfflineMountedDevicesService(hive);
        MountedDevicesFixResult res = svc.VerifyOrPatchOfflineDriveLetter(winRoot, 'C', sameGuid, backupDir);

        Assert.True(res.GuidWasAlreadyMatching);
        Assert.False(res.HiveBackedUp);
        Assert.Equal(0, hive.WritableLoadCount);
        Assert.Equal(0, hive.WriteCallCount);
        Assert.True(res.HiveUnloaded);
        Assert.Equal(hive.TotalLoadCount, hive.TotalUnloadCount);
    }

    [Fact]
    public void OfflineMountedDevices_WhenGuidDiffers_BacksUpHive_DeletesConflictingLetter_WritesReadsBack_AndUnloads()
    {
        string winRoot = CreateSyntheticWindowsTree("win_diff");
        string backupDir = Path.Combine(_tempRoot, "hive_bak_diff");
        Guid oldGuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid newGuid = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Guid unrelatedDataGuid = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        var hive = new FakeOfflineHiveBackend();
        hive.SetBinary("MountedDevices", @"\DosDevices\C:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(oldGuid));
        hive.SetBinary("MountedDevices", @"\DosDevices\F:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(newGuid)); // Stale letter pointing to newGuid!
        hive.SetBinary("MountedDevices", @"\DosDevices\D:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(unrelatedDataGuid));

        var svc = new OfflineMountedDevicesService(hive);
        MountedDevicesFixResult res = svc.VerifyOrPatchOfflineDriveLetter(winRoot, 'C', newGuid, backupDir);

        Assert.False(res.GuidWasAlreadyMatching);
        Assert.True(res.HiveBackedUp);
        Assert.True(File.Exists(Path.Combine(backupDir, "SYSTEM")));
        Assert.True(File.Exists(Path.Combine(backupDir, "SYSTEM.LOG1")));
        Assert.Contains(@"\DosDevices\F:", res.RemovedConflictingValueNames);
        Assert.True(res.ReadBackVerified);
        Assert.True(res.HiveUnloaded);
        Assert.Equal(hive.TotalLoadCount, hive.TotalUnloadCount);

        // Verify unrelated D: preserved, conflicting F: deleted, C: updated to newGuid
        Assert.Null(hive.GetBinary("MountedDevices", @"\DosDevices\F:"));
        Assert.NotNull(hive.GetBinary("MountedDevices", @"\DosDevices\D:"));
        Assert.True(MountedDevicesBinaryCodec.TryDecodeGptPartitionMapping(hive.GetBinary("MountedDevices", @"\DosDevices\C:")!, out Guid actualC));
        Assert.Equal(newGuid, actualC);

        // Also verify offline drive-letter reader for T43
        Assert.Equal('C', svc.TryReadOfflineWindowsDriveLetter(winRoot, newGuid));
    }

    [Theory]
    [InlineData("load")]
    [InlineData("readback")]
    [InlineData("unload")]
    public void OfflineMountedDevices_WhenLoadReadBackOrUnloadFails_ThrowsDriveLetterFixFailed_AndAttemptsUnload(string failureKind)
    {
        string winRoot = CreateSyntheticWindowsTree($"win_fail_{failureKind}");
        string backupDir = Path.Combine(_tempRoot, $"hive_bak_{failureKind}");
        Guid oldGuid = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid newGuid = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

        var hive = new FakeOfflineHiveBackend
        {
            FailOnLoad = failureKind == "load",
            CorruptNextWrite = failureKind == "readback",
            FailOnUnload = failureKind == "unload"
        };
        hive.SetBinary("MountedDevices", @"\DosDevices\C:", MountedDevicesBinaryCodec.EncodeGptPartitionMapping(oldGuid));

        var svc = new OfflineMountedDevicesService(hive);
        SysBackException ex = Assert.Throws<SysBackException>(() =>
            svc.VerifyOrPatchOfflineDriveLetter(winRoot, 'C', newGuid, backupDir));

        Assert.Equal(SysBackErrorId.DriveLetterFixFailed, ex.Error.Id);
        if (failureKind != "load")
        {
            Assert.Equal(hive.TotalLoadCount, hive.UnloadAttemptCount);
        }
    }

    [Fact]
    public void EspArchiver_CopiesEntireEspTree_VerifiesHashes_AndDetectsThirdPartyLoaders()
    {
        string espRoot = Path.Combine(_tempRoot, "esp_src");
        string archiveDir = Path.Combine(_tempRoot, "esp_archive");
        Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Microsoft\Boot"));
        Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Boot"));
        Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\ubuntu"));

        File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\bootmgfw.efi"), "MS_BOOTMGFW_SIGNED_2011");
        File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\BCD"), "BCD_STORE_CONTENT");
        File.WriteAllText(Path.Combine(espRoot, @"EFI\Boot\bootx64.efi"), "GRUB_SHIM_FALLBACK_X64");
        File.WriteAllText(Path.Combine(espRoot, @"EFI\ubuntu\grubx64.efi"), "UBUNTU_GRUB_X64");

        var archiver = new EspArchiver();
        EspArchiveResult res = archiver.ArchiveAndVerifyEsp(espRoot, archiveDir);

        Assert.Equal(4, res.ArchivedFileCount);
        Assert.True(res.HasThirdPartyEfiDirectories);
        Assert.Contains("ubuntu", res.ThirdPartyEfiDirectoryNames);
        Assert.True(res.HasCustomFallbackBootx64);
        Assert.True(File.Exists(Path.Combine(archiveDir, @"EFI\ubuntu\grubx64.efi")));
    }

    [Fact]
    public void UefiBootService_UsesAbsoluteBcdbootAndBinaryBcdVerification_WithoutParsingLocalizedText()
    {
        string winRoot = CreateSyntheticWindowsTree("win_boot_ok", includeBootMgfw: true);
        string espRoot = Path.Combine(_tempRoot, "esp_boot_ok");
        Directory.CreateDirectory(espRoot);

        Guid diskGuid = Guid.Parse("069f7d4d-c944-4317-b82a-e8a13e7c5347");
        Guid espPartGuid = Guid.Parse("47a1f381-cf33-4f74-a26a-59ce45be2308");
        Guid winPartGuid = Guid.Parse("bb36ffaf-b65d-4470-8e46-3bbb31e66dc8");
        Guid loaderGuid = Guid.Parse("792e639c-03b5-11f2-a5cd-c9d26bb5436a");

        var proc = new FakeProcessRunner((exe, args) =>
        {
            Assert.True(Path.IsPathRooted(exe));
            Assert.EndsWith("bcdboot.exe", exe, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/s", args);
            Assert.Contains("/f", args);
            Assert.Contains("UEFI", args);

            // Simulate bcdboot writing bootmgfw.efi + BCD (note: intentionally leave custom bootx64 to prove T41 repairs it!)
            Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Microsoft\Boot"));
            Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Boot"));
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\bootmgfw.efi"), "SIGNED_2011_BOOTMGFW");
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\BCD"), "REGF_BCD");
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Boot\bootx64.efi"), "STALE_CUSTOM_BOOTX64");

            // Return non-English / unparsed localized text to prove zero text parsing!
            return (0, "ブート ファイルは正常に作成されました。", string.Empty);
        });

        var bcdHive = BuildSyntheticBcdHive(diskGuid, espPartGuid, winPartGuid, loaderGuid, isRamdiskWinPe: false);
        var svc = new UefiBootService(proc, bcdHive);

        UefiBootRebuildResult res = svc.RebuildAndVerifyUefiBoot(new UefiBootRebuildRequest
        {
            WindowsVolumeRootPath = winRoot,
            EspVolumeRootPath = espRoot,
            TargetDiskGuid = diskGuid,
            TargetEspPartitionGuid = espPartGuid,
            TargetWindowsPartitionGuid = winPartGuid,
            UseBootEx2023Chain = false,
            AllowOverwriteThirdPartyFallbackBootx64 = true
        });

        Assert.Equal(loaderGuid, res.DefaultOsLoaderGuid);
        Assert.True(res.FallbackBootx64MatchesMicrosoftBootManager);
        Assert.Equal("SIGNED_2011_BOOTMGFW", File.ReadAllText(Path.Combine(espRoot, @"EFI\Boot\bootx64.efi")));
    }

    [Theory]
    [InlineData(true)]  // BCD points to WinPE Ramdisk X:!
    [InlineData(false)] // BCD points to OLD Disk 0 GUID!
    public void UefiBootService_WhenBcdPointsToWinPeOrWrongDisk_ThrowsBootRepairRequired(bool pointsToWinPeRamdisk)
    {
        string winRoot = CreateSyntheticWindowsTree($"win_bad_bcd_{pointsToWinPeRamdisk}", includeBootMgfw: true);
        string espRoot = Path.Combine(_tempRoot, $"esp_bad_bcd_{pointsToWinPeRamdisk}");
        Directory.CreateDirectory(espRoot);

        Guid targetDiskGuid = Guid.Parse("069f7d4d-c944-4317-b82a-e8a13e7c5347");
        Guid targetEspGuid = Guid.Parse("47a1f381-cf33-4f74-a26a-59ce45be2308");
        Guid targetWinGuid = Guid.Parse("bb36ffaf-b65d-4470-8e46-3bbb31e66dc8");
        Guid wrongDiskGuid = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
        Guid wrongWinGuid = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        Guid loaderGuid = Guid.Parse("792e639c-03b5-11f2-a5cd-c9d26bb5436a");

        var proc = new FakeProcessRunner((_, _) =>
        {
            Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Microsoft\Boot"));
            Directory.CreateDirectory(Path.Combine(espRoot, @"EFI\Boot"));
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\bootmgfw.efi"), "SIGNED_2011_BOOTMGFW");
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Boot\bootx64.efi"), "SIGNED_2011_BOOTMGFW");
            File.WriteAllText(Path.Combine(espRoot, @"EFI\Microsoft\Boot\BCD"), "REGF_BCD");
            return (0, string.Empty, string.Empty);
        });

        FakeOfflineHiveBackend badBcdHive = pointsToWinPeRamdisk
            ? BuildSyntheticBcdHive(targetDiskGuid, targetEspGuid, targetWinGuid, loaderGuid, isRamdiskWinPe: true)
            : BuildSyntheticBcdHive(wrongDiskGuid, targetEspGuid, wrongWinGuid, loaderGuid, isRamdiskWinPe: false);

        var svc = new UefiBootService(proc, badBcdHive);
        SysBackException ex = Assert.Throws<SysBackException>(() =>
            svc.RebuildAndVerifyUefiBoot(new UefiBootRebuildRequest
            {
                WindowsVolumeRootPath = winRoot,
                EspVolumeRootPath = espRoot,
                TargetDiskGuid = targetDiskGuid,
                TargetEspPartitionGuid = targetEspGuid,
                TargetWindowsPartitionGuid = targetWinGuid
            }));

        Assert.Equal(SysBackErrorId.BootRepairRequired, ex.Error.Id);
    }

    [Fact]
    public void WinReConfigurationService_ModeB_ClearsStaleReAgentXml_RunsSetReimage_AndMaps1287ToPendingEnable()
    {
        string winRoot = CreateSyntheticWindowsTree("win_re_b");
        string winReRoot = Path.Combine(_tempRoot, "winre_part_b");
        Directory.CreateDirectory(Path.Combine(winReRoot, @"Recovery\WindowsRE"));
        File.WriteAllText(Path.Combine(winReRoot, @"Recovery\WindowsRE\winre.wim"), "WINRE_WIM_BINARY");

        // Pre-populate stale ReAgent.xml with InstallState="1" (which caused exit code 183 in S3 if not cleared first!)
        string reagentXmlPath = Path.Combine(winRoot, @"Windows\System32\Recovery\ReAgent.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(reagentXmlPath)!);
        File.WriteAllText(reagentXmlPath, "<WindowsRE><InstallState state=\"1\"/></WindowsRE>");

        bool staleXmlWasClearedBeforeSetReimage = false;
        var proc = new FakeProcessRunner((exe, args) =>
        {
            Assert.EndsWith("reagentc.exe", exe, StringComparison.OrdinalIgnoreCase);
            if (args.Contains("/setreimage"))
            {
                staleXmlWasClearedBeforeSetReimage = !File.Exists(reagentXmlPath);
                File.WriteAllText(reagentXmlPath, "<WindowsRE><ImageLocation path=\"\\Recovery\\WindowsRE\"/><WinREStaged state=\"1\"/></WindowsRE>");
                return (0, string.Empty, string.Empty);
            }

            if (args.Contains("/enable"))
            {
                // External WinPE expected 1287 behavior verified in S3 Item 7!
                return (1287, string.Empty, string.Empty);
            }

            return (1, string.Empty, string.Empty);
        });

        var svc = new WinReConfigurationService(proc);
        WinReConfigurationResult res = svc.ConfigureModeBWinRe(
            winRoot,
            winReRoot,
            Guid.Parse("792e639c-03b5-11f2-a5cd-c9d26bb5436a"));

        Assert.True(staleXmlWasClearedBeforeSetReimage);
        Assert.Equal(WinReProvisioningState.PendingEnable, res.State);
        Assert.Equal(OperationPhase.WinRePendingEnable, res.Phase);
    }

    [Fact]
    public void WinReConfigurationService_ModeB_WhenNoWinReImage_ReturnsMissingWithoutCallingReagentc()
    {
        string winRoot = CreateSyntheticWindowsTree("win_no_re");
        int calls = 0;
        var proc = new FakeProcessRunner((_, _) =>
        {
            calls++;
            return (0, string.Empty, string.Empty);
        });

        var svc = new WinReConfigurationService(proc);
        WinReConfigurationResult res = svc.ConfigureModeBWinRe(winRoot, mountedWinReRootPath: null, Guid.NewGuid());

        Assert.Equal(0, calls);
        Assert.Equal(WinReProvisioningState.Missing, res.State);
        Assert.Equal(OperationPhase.WinReMissing, res.Phase);
    }

    private string CreateSyntheticWindowsTree(string name, bool includeBootMgfw = false)
    {
        string root = Path.Combine(_tempRoot, name);
        string configDir = Path.Combine(root, @"Windows\System32\config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "SYSTEM"), "REGF_SYNTHETIC_SYSTEM_HIVE");
        File.WriteAllText(Path.Combine(configDir, "SYSTEM.LOG1"), "REGF_LOG1");
        File.WriteAllText(Path.Combine(root, @"Windows\System32\winload.efi"), "WINLOAD_EFI");
        File.WriteAllText(Path.Combine(root, @"Windows\System32\reagentc.exe"), "REAGENTC_STUB");

        if (includeBootMgfw)
        {
            Directory.CreateDirectory(Path.Combine(root, @"Windows\Boot\EFI"));
            File.WriteAllText(Path.Combine(root, @"Windows\Boot\EFI\bootmgfw.efi"), "SIGNED_2011_BOOTMGFW");
        }

        return root;
    }

    private static FakeOfflineHiveBackend BuildSyntheticBcdHive(
        Guid diskGuid,
        Guid espPartGuid,
        Guid winPartGuid,
        Guid defaultLoaderGuid,
        bool isRamdiskWinPe)
    {
        var hive = new FakeOfflineHiveBackend();
        const string bootMgrKey = @"Objects\{9dea862c-5cdd-4e70-acc1-f32b344d4795}";
        string loaderKey = $@"Objects\{{{defaultLoaderGuid:D}}}";

        hive.SetString($@"{bootMgrKey}\Elements\23000003", "Element", $"{{{defaultLoaderGuid:D}}}");
        hive.SetString($@"{bootMgrKey}\Elements\12000002", "Element", @"\EFI\Microsoft\Boot\bootmgfw.efi");
        hive.SetBinary($@"{bootMgrKey}\Elements\11000001", "Element", BuildGptBcdPartitionDeviceBlob(diskGuid, espPartGuid, isRamdisk: false));

        hive.SetString($@"{loaderKey}\Elements\12000002", "Element", @"\Windows\system32\winload.efi");
        hive.SetString($@"{loaderKey}\Elements\22000002", "Element", @"\Windows");
        byte[] winDevBlob = BuildGptBcdPartitionDeviceBlob(diskGuid, winPartGuid, isRamdisk: isRamdiskWinPe);
        hive.SetBinary($@"{loaderKey}\Elements\11000001", "Element", winDevBlob);
        hive.SetBinary($@"{loaderKey}\Elements\21000001", "Element", winDevBlob);

        return hive;
    }

    private static byte[] BuildGptBcdPartitionDeviceBlob(Guid diskGuid, Guid partGuid, bool isRamdisk)
    {
        // Standard 88-byte Windows BCD PARTITION_DEVICE element layout:
        // [16..19] = DeviceType (6 = PartitionDevice, 5 = RamdiskDevice)
        // [32..47] = PartitionUniqueGuid (16 bytes)
        // [56..71] = GptDiskGuid (16 bytes)
        byte[] blob = new byte[88];
        BitConverter.GetBytes(isRamdisk ? 5u : 6u).CopyTo(blob, 16);
        if (!isRamdisk)
        {
            partGuid.ToByteArray().CopyTo(blob, 32);
            diskGuid.ToByteArray().CopyTo(blob, 56);
        }

        return blob;
    }

    private sealed class FakeProcessRunner(
        Func<string, IReadOnlyList<string>, (int ExitCode, string StdOut, string StdErr)> handler)
        : IExternalProcessRunner
    {
        public (int ExitCode, string StandardOutput, string StandardError) Run(
            string absoluteExecutablePath,
            IReadOnlyList<string> argumentList,
            TimeSpan? timeout = null) =>
            handler(absoluteExecutablePath, argumentList);
    }

    private sealed class FakeOfflineHiveBackend : IOfflineRegistryHiveBackend
    {
        private readonly Dictionary<string, Dictionary<string, object>> _store = new(StringComparer.OrdinalIgnoreCase);

        public bool FailOnLoad { get; init; }
        public bool CorruptNextWrite { get; init; }
        public bool FailOnUnload { get; init; }

        public int TotalLoadCount { get; private set; }
        public int WritableLoadCount { get; private set; }
        public int WriteCallCount { get; private set; }
        public int UnloadAttemptCount { get; private set; }
        public int TotalUnloadCount { get; private set; }

        public void SetBinary(string subKey, string name, byte[] data)
        {
            if (!_store.TryGetValue(subKey, out Dictionary<string, object>? dict))
            {
                dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                _store[subKey] = dict;
            }

            dict[name] = data.ToArray();
        }

        public void SetString(string subKey, string name, string val)
        {
            if (!_store.TryGetValue(subKey, out Dictionary<string, object>? dict))
            {
                dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                _store[subKey] = dict;
            }

            dict[name] = val;
        }

        public byte[]? GetBinary(string subKey, string name) =>
            _store.TryGetValue(subKey, out Dictionary<string, object>? d) && d.TryGetValue(name, out object? v) ? v as byte[] : null;

        public IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable)
        {
            if (FailOnLoad)
            {
                throw new IOException("Simulated RegLoadKeyW failure.");
            }

            TotalLoadCount++;
            if (writable)
            {
                WritableLoadCount++;
            }

            return new Session(this, writable);
        }

        private sealed class Session(FakeOfflineHiveBackend owner, bool writable) : IOfflineRegistryHiveSession
        {
            private bool _unloaded;

            public IReadOnlyList<string> GetValueNames(string relativeSubKeyPath) =>
                owner._store.TryGetValue(relativeSubKeyPath, out Dictionary<string, object>? d) ? d.Keys.ToArray() : [];

            public byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName) =>
                owner.GetBinary(relativeSubKeyPath, valueName)?.ToArray();

            public string? GetStringValue(string relativeSubKeyPath, string valueName) =>
                owner._store.TryGetValue(relativeSubKeyPath, out Dictionary<string, object>? d) && d.TryGetValue(valueName, out object? v) ? v as string : null;

            public void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data)
            {
                if (!writable)
                {
                    throw new InvalidOperationException("Hive opened read-only.");
                }

                owner.WriteCallCount++;
                byte[] stored = data.ToArray();
                if (owner.CorruptNextWrite && stored.Length > 0)
                {
                    stored[^1] ^= 0xFF;
                }

                owner.SetBinary(relativeSubKeyPath, valueName, stored);
            }

            public void DeleteValue(string relativeSubKeyPath, string valueName)
            {
                if (!writable)
                {
                    throw new InvalidOperationException("Hive opened read-only.");
                }

                if (owner._store.TryGetValue(relativeSubKeyPath, out Dictionary<string, object>? d))
                {
                    d.Remove(valueName);
                }
            }

            public void Flush()
            {
            }

            public void Unload()
            {
                if (_unloaded)
                {
                    return;
                }

                owner.UnloadAttemptCount++;
                if (owner.FailOnUnload)
                {
                    throw new IOException("Simulated RegUnLoadKeyW failure.");
                }

                _unloaded = true;
                owner.TotalUnloadCount++;
            }

            public void Dispose()
            {
                if (!_unloaded)
                {
                    Unload();
                }
            }
        }
    }
}
