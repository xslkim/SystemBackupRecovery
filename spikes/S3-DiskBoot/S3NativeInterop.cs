using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace S3DiskBootProbe;

internal static class S3NativeInterop
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint CreateAlways = 2;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlDiskSetDriveLayoutEx = 0x0007C054;
    private const uint IoctlDiskUpdateProperties = 0x00070140;
    private const uint IoctlStorageQueryProperty = 0x002D1400;

    public const uint WimGenericRead = 0x80000000;
    public const uint WimOpenExisting = 3;
    public const uint WimFlagVerify = 0x00000002;
    public const uint WimFlagNoRpFix = 0x00000100;
    public const uint WimFlagSupportEa = 0x00008000;

    public sealed record Win32PartitionEntry(
        int PartitionNumber,
        long OffsetBytes,
        long LengthBytes,
        Guid TypeGuid,
        Guid UniqueGuid,
        ulong GptAttributes);

    public static (int LogicalSectorBytes, int PhysicalSectorBytes) QueryDiskSectorSizes(int diskNumber)
    {
        using SafeFileHandle hDisk = CreateFileW(
            $@"\\.\PhysicalDrive{diskNumber}",
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (hDisk.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open PhysicalDrive{diskNumber}.");
        }

        byte[] query = new byte[12];
        BitConverter.GetBytes(6).CopyTo(query, 0); // StorageAccessAlignmentProperty = 6
        byte[] outBuf = new byte[64];
        if (!DeviceIoControl(hDisk, IoctlStorageQueryProperty, query, (uint)query.Length, outBuf, (uint)outBuf.Length, out uint ret, IntPtr.Zero) || ret < 28)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "IOCTL_STORAGE_QUERY_PROPERTY StorageAccessAlignmentProperty failed.");
        }

        int logical = BitConverter.ToInt32(outBuf, 16);
        int physical = BitConverter.ToInt32(outBuf, 20);
        return (logical, physical);
    }

    public static (Guid DiskGuid, IReadOnlyList<Win32PartitionEntry> Partitions) QueryGptLayoutWin32(int diskNumber)
    {
        using SafeFileHandle hDisk = CreateFileW(
            $@"\\.\PhysicalDrive{diskNumber}",
            0,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (hDisk.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open PhysicalDrive{diskNumber}.");
        }

        byte[] buf = new byte[48 + (128 * 144)];
        if (!DeviceIoControl(hDisk, IoctlDiskGetDriveLayoutEx, null, 0, buf, (uint)buf.Length, out uint ret, IntPtr.Zero) || ret < 48)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "IOCTL_DISK_GET_DRIVE_LAYOUT_EX failed.");
        }

        int style = BitConverter.ToInt32(buf, 0);
        int count = BitConverter.ToInt32(buf, 4);
        if (style != 1) // 1 = PARTITION_STYLE_GPT
        {
            return (Guid.Empty, []);
        }

        Guid diskGuid = new(buf.AsSpan(8, 16));
        var list = new List<Win32PartitionEntry>();
        for (int i = 0; i < count; i++)
        {
            int entryOff = 48 + (i * 144);
            if (entryOff + 144 > ret)
            {
                break;
            }

            long start = BitConverter.ToInt64(buf, entryOff + 8);
            long len = BitConverter.ToInt64(buf, entryOff + 16);
            int partNum = BitConverter.ToInt32(buf, entryOff + 24);
            if (len <= 0)
            {
                continue;
            }

            Guid typeGuid = new(buf.AsSpan(entryOff + 32, 16));
            Guid uniqueGuid = new(buf.AsSpan(entryOff + 48, 16));
            ulong attrs = BitConverter.ToUInt64(buf, entryOff + 64);
            list.Add(new Win32PartitionEntry(partNum, start, len, typeGuid, uniqueGuid, attrs));
        }

        return (diskGuid, list.OrderBy(p => p.OffsetBytes).ToArray());
    }

    public static ulong SetGptPartitionAttributesWin32(int diskNumber, Guid targetUniqueGuid, ulong newAttributes)
    {
        using SafeFileHandle hDisk = CreateFileW(
            $@"\\.\PhysicalDrive{diskNumber}",
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (hDisk.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open PhysicalDrive{diskNumber} for read/write.");
        }

        byte[] buf = new byte[48 + (128 * 144)];
        if (!DeviceIoControl(hDisk, IoctlDiskGetDriveLayoutEx, null, 0, buf, (uint)buf.Length, out uint ret, IntPtr.Zero) || ret < 48)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "IOCTL_DISK_GET_DRIVE_LAYOUT_EX failed.");
        }

        int style = BitConverter.ToInt32(buf, 0);
        int count = BitConverter.ToInt32(buf, 4);
        if (style != 1)
        {
            throw new InvalidOperationException("Target disk is not GPT.");
        }

        bool found = false;
        for (int i = 0; i < count; i++)
        {
            int entryOff = 48 + (i * 144);
            if (entryOff + 144 > ret)
            {
                break;
            }

            long len = BitConverter.ToInt64(buf, entryOff + 16);
            if (len <= 0)
            {
                continue;
            }

            Guid uniqueGuid = new(buf.AsSpan(entryOff + 48, 16));
            if (uniqueGuid == targetUniqueGuid)
            {
                buf[entryOff + 28] = 1; // RewritePartition = TRUE
                BitConverter.GetBytes(newAttributes).CopyTo(buf, entryOff + 64);
                found = true;
            }
            else
            {
                buf[entryOff + 28] = 0; // RewritePartition = FALSE
            }
        }

        if (!found)
        {
            throw new InvalidOperationException($"Partition {targetUniqueGuid} not found in DRIVE_LAYOUT_INFORMATION_EX.");
        }

        int inSize = 48 + (count * 144);
        byte[] setIn = buf[..inSize];
        byte[] dummyOut = new byte[16];
        if (!DeviceIoControl(hDisk, IoctlDiskSetDriveLayoutEx, setIn, (uint)setIn.Length, dummyOut, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "IOCTL_DISK_SET_DRIVE_LAYOUT_EX failed.");
        }

        _ = DeviceIoControl(hDisk, IoctlDiskUpdateProperties, null, 0, dummyOut, 0, out _, IntPtr.Zero);

        var (_, verifyParts) = QueryGptLayoutWin32(diskNumber);
        return verifyParts.First(p => p.UniqueGuid == targetUniqueGuid).GptAttributes;
    }

    public static (long ClusterSizeBytes, long TotalBytes, long FreeBytes) QueryVolumeClusterAndFreeSpace(string rootPathWithSlash)
    {
        if (!GetDiskFreeSpaceW(
                rootPathWithSlash,
                out uint sectorsPerCluster,
                out uint bytesPerSector,
                out uint numberOfFreeClusters,
                out uint totalNumberOfClusters))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetDiskFreeSpaceW failed on {rootPathWithSlash}");
        }

        long clusterBytes = (long)sectorsPerCluster * bytesPerSector;
        if (!GetDiskFreeSpaceExW(rootPathWithSlash, out _, out ulong totalBytes, out ulong freeBytes))
        {
            totalBytes = (ulong)totalNumberOfClusters * (ulong)clusterBytes;
            freeBytes = (ulong)numberOfFreeClusters * (ulong)clusterBytes;
        }

        return (clusterBytes, (long)totalBytes, (long)freeBytes);
    }

    public static string ReadBootSectorOemSignature(string volumeGuidPathWithoutTrailingSlash)
    {
        using SafeFileHandle hVol = CreateFileW(
            volumeGuidPathWithoutTrailingSlash,
            GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (hVol.IsInvalid)
        {
            return $"<open-failed:{Marshal.GetLastWin32Error()}>";
        }

        byte[] sector = new byte[4096];
        if (!ReadFile(hVol, sector, 4096, out uint read, IntPtr.Zero) || read < 16)
        {
            return $"<read-failed:{Marshal.GetLastWin32Error()}>";
        }

        return Encoding.ASCII.GetString(sector, 3, 8);
    }

    public static void ApplyWimImage(string wimPath, int imageIndex, string targetRootPath, string tempDirPath)
    {
        EnablePrivilege("SeBackupPrivilege");
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeSecurityPrivilege");
        EnablePrivilege("SeTakeOwnershipPrivilege");

        Directory.CreateDirectory(tempDirPath);
        Directory.CreateDirectory(targetRootPath);

        IntPtr hWim = WIMCreateFile(wimPath, WimGenericRead, WimOpenExisting, WimFlagVerify, 0, out _);
        if (hWim == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMCreateFile failed on {wimPath}");
        }

        try
        {
            if (!WIMSetTemporaryPath(hWim, tempDirPath))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WIMSetTemporaryPath failed.");
            }

            IntPtr hImg = WIMLoadImage(hWim, (uint)imageIndex);
            if (hImg == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMLoadImage(index={imageIndex}) failed.");
            }

            try
            {
                if (!WIMApplyImage(hImg, targetRootPath, WimFlagNoRpFix | WimFlagVerify | WimFlagSupportEa))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"WIMApplyImage(index={imageIndex} -> {targetRootPath}) failed.");
                }
            }
            finally
            {
                WIMCloseHandle(hImg);
            }
        }
        finally
        {
            WIMCloseHandle(hWim);
        }
    }

    public static byte[] BuildDmioId24Bytes(Guid gptPartitionUniqueGuid)
    {
        byte[] result = new byte[24];
        Encoding.ASCII.GetBytes("DMIO:ID:").CopyTo(result, 0);
        gptPartitionUniqueGuid.ToByteArray().CopyTo(result, 8);
        return result;
    }

    public static (string ExistingDosCValueHex, Guid? ExistingDosCPartitionGuid) InspectOfflineMountedDevices(string systemHiveFilePath)
    {
        EnablePrivilege("SeBackupPrivilege");
        EnablePrivilege("SeRestorePrivilege");

        const uint HkeyLocalMachine = 0x80000002;
        string subKeyName = $"S3Inspect_{Guid.NewGuid():N}";
        int loadRc = RegLoadKeyW(new IntPtr(unchecked((int)HkeyLocalMachine)), subKeyName, systemHiveFilePath);
        if (loadRc != 0)
        {
            throw new Win32Exception(loadRc, $"RegLoadKeyW failed ({loadRc}) on {systemHiveFilePath}");
        }

        try
        {
            using RegistryKey? mdKey = Registry.LocalMachine.OpenSubKey($@"{subKeyName}\MountedDevices", writable: false);
            byte[]? rawC = mdKey?.GetValue(@"\DosDevices\C:") as byte[];
            if (rawC is null)
            {
                return ("<missing>", null);
            }

            string hex = Convert.ToHexString(rawC);
            Guid? parsedGuid = null;
            if (rawC.Length == 24 && Encoding.ASCII.GetString(rawC, 0, 8) == "DMIO:ID:")
            {
                parsedGuid = new Guid(rawC.AsSpan(8, 16));
            }

            return (hex, parsedGuid);
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            int unloadRc = RegUnLoadKeyW(new IntPtr(unchecked((int)HkeyLocalMachine)), subKeyName);
            if (unloadRc != 0)
            {
                throw new Win32Exception(unloadRc, $"RegUnLoadKeyW failed ({unloadRc})");
            }
        }
    }

    /// <summary>
    /// 按 PLAN.md §5.4 离线修补 SYSTEM\MountedDevices：
    /// 1. 先备份 SYSTEM 及其日志文件；
    /// 2. 将 \DosDevices\C: 设为 8 字节 ASCII "DMIO:ID:" + 16 字节新 GPT 分区 GUID（共 24 字节）；
    /// 3. 删除指向同一目标 GUID 的其他盘符（\DosDevices\X:），保留其余映射；
    /// 4. 写后回读核对、Flush 并卸载配置单元。
    /// </summary>
    public static Dictionary<string, object?> ApplyOfflineMountedDevicesFix(
        string windowsRootPath,
        string backupArchiveDir,
        char targetDriveLetter,
        Guid newWindowsPartitionGuid)
    {
        EnablePrivilege("SeBackupPrivilege");
        EnablePrivilege("SeRestorePrivilege");

        string configDir = Path.Combine(windowsRootPath, @"Windows\System32\config");
        string systemHivePath = Path.Combine(configDir, "SYSTEM");
        Directory.CreateDirectory(backupArchiveDir);

        foreach (string fileName in Directory.EnumerateFiles(configDir, "SYSTEM*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!))
        {
            File.Copy(Path.Combine(configDir, fileName), Path.Combine(backupArchiveDir, fileName), overwrite: true);
        }

        byte[] expected24 = BuildDmioId24Bytes(newWindowsPartitionGuid);
        string targetValueName = $@"\DosDevices\{char.ToUpperInvariant(targetDriveLetter)}:";

        const uint HkeyLocalMachine = 0x80000002;
        string mountName = $"S3Patch_{Guid.NewGuid():N}";
        int loadRc = RegLoadKeyW(new IntPtr(unchecked((int)HkeyLocalMachine)), mountName, systemHivePath);
        if (loadRc != 0)
        {
            throw new Win32Exception(loadRc, $"RegLoadKeyW failed ({loadRc})");
        }

        var removedOtherLetters = new List<string>();
        byte[]? readBackBytes;

        try
        {
            using (RegistryKey mdKey = Registry.LocalMachine.OpenSubKey($@"{mountName}\MountedDevices", writable: true)
                   ?? Registry.LocalMachine.CreateSubKey($@"{mountName}\MountedDevices"))
            {
                foreach (string valName in mdKey.GetValueNames())
                {
                    if (valName.StartsWith(@"\DosDevices\", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(valName, targetValueName, StringComparison.OrdinalIgnoreCase) &&
                        mdKey.GetValue(valName) is byte[] existingBytes &&
                        existingBytes.AsSpan().SequenceEqual(expected24))
                    {
                        mdKey.DeleteValue(valName, throwOnMissingValue: false);
                        removedOtherLetters.Add(valName);
                    }
                }

                mdKey.SetValue(targetValueName, expected24, RegistryValueKind.Binary);
                mdKey.Flush();
            }

            using (RegistryKey verifyKey = Registry.LocalMachine.OpenSubKey($@"{mountName}\MountedDevices", writable: false)!)
            {
                readBackBytes = verifyKey.GetValue(targetValueName) as byte[];
            }

            if (readBackBytes is null || !readBackBytes.AsSpan().SequenceEqual(expected24))
            {
                throw new InvalidOperationException("Offline MountedDevices read-back verification failed!");
            }
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            int unloadRc = RegUnLoadKeyW(new IntPtr(unchecked((int)HkeyLocalMachine)), mountName);
            if (unloadRc != 0)
            {
                throw new Win32Exception(unloadRc, $"RegUnLoadKeyW failed ({unloadRc})");
            }
        }

        return new Dictionary<string, object?>
        {
            ["targetValueName"] = targetValueName,
            ["written24ByteHex"] = Convert.ToHexString(expected24),
            ["newPartitionGuid"] = newWindowsPartitionGuid.ToString("D"),
            ["removedConflictingDosLetters"] = removedOtherLetters,
            ["readBackVerified"] = true,
            ["hiveUnloadedCleanly"] = true
        };
    }

    public static void TryWriteSerialCom1(string tag, string content)
    {
        try
        {
            using SafeFileHandle hCom = CreateFileW(
                @"\\.\COM1",
                GenericWrite,
                0,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (hCom.IsInvalid)
            {
                return;
            }

            byte[] payload = Encoding.UTF8.GetBytes($"==={tag}_BEGIN===\r\n{content}\r\n==={tag}_END===\r\n");
            int offset = 0;
            while (offset < payload.Length)
            {
                int chunk = Math.Min(4096, payload.Length - offset);
                byte[] buf = payload.AsSpan(offset, chunk).ToArray();
                if (!WriteFile(hCom, buf, (uint)chunk, out uint written, IntPtr.Zero) || written == 0)
                {
                    break;
                }

                offset += (int)written;
            }
        }
        catch
        {
            // Serial output is supplementary telemetry; disk JSON remains primary.
        }
    }

    private const string EfiGlobalVariableGuid = "{8be4df61-93ca-11d2-aa0d-00e098032b8c}";

    public static string RegisterCleanUefiDiskBootEntryAndOrder(
        ushort bootOptionNumber,
        string description,
        uint espPartitionNumber,
        ulong espStartLba,
        ulong espSizeLba,
        Guid espPartitionGuid)
    {
        EnablePrivilege("SeSystemEnvironmentPrivilege");

        // Build HARDDRIVE_DEVICE_PATH (42 bytes) + FILEPATH_DEVICE_PATH + END_DEVICE_PATH (4 bytes) with 0-byte OptionalData
        byte[] hdDp = new byte[42];
        hdDp[0] = 0x04; // MEDIA_DEVICE_PATH
        hdDp[1] = 0x01; // MEDIA_HARDDRIVE_DP
        BitConverter.GetBytes((ushort)42).CopyTo(hdDp, 2);
        BitConverter.GetBytes(espPartitionNumber).CopyTo(hdDp, 4);
        BitConverter.GetBytes(espStartLba).CopyTo(hdDp, 8);
        BitConverter.GetBytes(espSizeLba).CopyTo(hdDp, 16);
        espPartitionGuid.ToByteArray().CopyTo(hdDp, 24);
        hdDp[40] = 0x02; // MBR_TYPE_EFI_PARTITION_TABLE_HEADER (GPT)
        hdDp[41] = 0x02; // SIGNATURE_TYPE_GUID

        byte[] fileUtf16 = Encoding.Unicode.GetBytes(@"\EFI\Microsoft\Boot\bootmgfw.efi" + "\0");
        byte[] fpDp = new byte[4 + fileUtf16.Length];
        fpDp[0] = 0x04; // MEDIA_DEVICE_PATH
        fpDp[1] = 0x04; // MEDIA_FILEPATH_DP
        BitConverter.GetBytes((ushort)fpDp.Length).CopyTo(fpDp, 2);
        fileUtf16.CopyTo(fpDp, 4);

        byte[] endDp = [0x7F, 0xFF, 0x04, 0x00];

        ushort filePathListLen = (ushort)(hdDp.Length + fpDp.Length + endDp.Length);
        byte[] descUtf16 = Encoding.Unicode.GetBytes(description + "\0");

        byte[] loadOption = new byte[4 + 2 + descUtf16.Length + filePathListLen];
        BitConverter.GetBytes(1u).CopyTo(loadOption, 0); // LOAD_OPTION_ACTIVE
        BitConverter.GetBytes(filePathListLen).CopyTo(loadOption, 4);
        int pos = 6;
        descUtf16.CopyTo(loadOption, pos);
        pos += descUtf16.Length;
        hdDp.CopyTo(loadOption, pos);
        pos += hdDp.Length;
        fpDp.CopyTo(loadOption, pos);
        pos += fpDp.Length;
        endDp.CopyTo(loadOption, pos);

        string bootVarName = $"Boot{bootOptionNumber:X4}";
        if (!SetFirmwareEnvironmentVariableW(bootVarName, EfiGlobalVariableGuid, loadOption, (uint)loadOption.Length))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"SetFirmwareEnvironmentVariableW({bootVarName}) failed.");
        }

        // Read existing BootOrder, find SATA CDROM (0.0) if present, and order: [CDROM_0_0, bootOptionNumber, ...others]
        byte[] orderBuf = new byte[256];
        uint orderBytes = GetFirmwareEnvironmentVariableW("BootOrder", EfiGlobalVariableGuid, orderBuf, (uint)orderBuf.Length);
        var existingOrder = new List<ushort>();
        if (orderBytes >= 2)
        {
            for (int off = 0; off + 1 < orderBytes; off += 2)
            {
                existingOrder.Add(BitConverter.ToUInt16(orderBuf, off));
            }
        }

        ushort? cdrom0Id = FindBootOptionByDescription(existingOrder, "CDROM", "(0.0)")
                           ?? FindBootOptionByDescription(existingOrder, "CDROM", null);

        var newOrder = new List<ushort>();
        if (cdrom0Id.HasValue)
        {
            newOrder.Add(cdrom0Id.Value);
        }

        newOrder.Add(bootOptionNumber);
        foreach (ushort id in existingOrder)
        {
            if (!newOrder.Contains(id))
            {
                newOrder.Add(id);
            }
        }

        byte[] newOrderBytes = new byte[newOrder.Count * 2];
        for (int i = 0; i < newOrder.Count; i++)
        {
            BitConverter.GetBytes(newOrder[i]).CopyTo(newOrderBytes, i * 2);
        }

        if (!SetFirmwareEnvironmentVariableW("BootOrder", EfiGlobalVariableGuid, newOrderBytes, (uint)newOrderBytes.Length))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetFirmwareEnvironmentVariableW(BootOrder) failed.");
        }

        return $"{bootVarName} (BootOrder: {string.Join(",", newOrder.Select(x => $"0x{x:X4}"))})";
    }

    private static ushort? FindBootOptionByDescription(IEnumerable<ushort> ids, string sub1, string? sub2)
    {
        byte[] optBuf = new byte[2048];
        foreach (ushort id in ids)
        {
            uint len = GetFirmwareEnvironmentVariableW($"Boot{id:X4}", EfiGlobalVariableGuid, optBuf, (uint)optBuf.Length);
            if (len <= 8)
            {
                continue;
            }

            int end = 6;
            while (end + 1 < len && (optBuf[end] != 0 || optBuf[end + 1] != 0))
            {
                end += 2;
            }

            string desc = Encoding.Unicode.GetString(optBuf, 6, end - 6);
            if (desc.Contains(sub1, StringComparison.OrdinalIgnoreCase) &&
                (sub2 is null || desc.Contains(sub2, StringComparison.OrdinalIgnoreCase)))
            {
                return id;
            }
        }

        return null;
    }

    public static ushort? TrySetUefiBootNextByDescription(string requiredSubstring, string? excludeSubstring = null)
    {
        EnablePrivilege("SeSystemEnvironmentPrivilege");
        byte[] orderBuf = new byte[256];
        uint orderBytes = GetFirmwareEnvironmentVariableW("BootOrder", EfiGlobalVariableGuid, orderBuf, (uint)orderBuf.Length);
        var candidateIds = new List<ushort>();
        if (orderBytes >= 2)
        {
            for (int off = 0; off + 1 < orderBytes; off += 2)
            {
                candidateIds.Add(BitConverter.ToUInt16(orderBuf, off));
            }
        }

        for (ushort id = 0; id < 32; id++)
        {
            if (!candidateIds.Contains(id))
            {
                candidateIds.Add(id);
            }
        }

        byte[] optBuf = new byte[2048];
        foreach (ushort id in candidateIds)
        {
            string varName = $"Boot{id:X4}";
            uint len = GetFirmwareEnvironmentVariableW(varName, EfiGlobalVariableGuid, optBuf, (uint)optBuf.Length);
            if (len <= 8)
            {
                continue;
            }

            // EFI_LOAD_OPTION: Attributes (4B), FilePathListLength (2B), Description (null-terminated UTF-16LE starting at offset 6)
            int end = 6;
            while (end + 1 < len && (optBuf[end] != 0 || optBuf[end + 1] != 0))
            {
                end += 2;
            }

            string desc = Encoding.Unicode.GetString(optBuf, 6, end - 6);
            if (desc.Contains(requiredSubstring, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(excludeSubstring) || !desc.Contains(excludeSubstring, StringComparison.OrdinalIgnoreCase)))
            {
                byte[] bootNextVal = BitConverter.GetBytes(id);
                if (SetFirmwareEnvironmentVariableW("BootNext", EfiGlobalVariableGuid, bootNextVal, 2))
                {
                    return id;
                }
            }
        }

        return null;
    }

    public static void EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out IntPtr hToken))
        {
            return;
        }

        try
        {
            if (LookupPrivilegeValueW(null, privilegeName, out LUID luid))
            {
                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = 0x00000002
                };
                _ = AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKeyW(IntPtr hKey, string lpSubKey, string lpFile);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKeyW(IntPtr hKey, string lpSubKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFirmwareEnvironmentVariableW(
        string lpName,
        string lpGuid,
        [Out] byte[] pBuffer,
        uint nSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFirmwareEnvironmentVariableW(
        string lpName,
        string lpGuid,
        byte[] pValue,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(
        SafeFileHandle hFile,
        [Out] byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WIMCreateFile(
        string pszWimPath,
        uint dwDesiredAccess,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        uint dwCompressionType,
        out uint pdwCreationResult);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMSetTemporaryPath(IntPtr hWim, string pszPath);

    [DllImport("wimgapi.dll", SetLastError = true)]
    private static extern IntPtr WIMLoadImage(IntPtr hWim, uint dwImageIndex);

    [DllImport("wimgapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMApplyImage(IntPtr hImage, string pszPath, uint dwApplyFlags);

    [DllImport("wimgapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WIMCloseHandle(IntPtr hObject);
}
