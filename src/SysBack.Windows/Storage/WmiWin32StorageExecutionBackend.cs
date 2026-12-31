using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Devices;
using SysBack.Windows.Devices;

namespace SysBack.Windows.Storage;

/// <summary>
/// 基于 <c>Microsoft.Management.Infrastructure</c>（<c>root\Microsoft\Windows\Storage</c>）与 Win32 IOCTL 的生产存储执行后端（PLAN.md §5.6、S3 §4.1）。
/// </summary>
public sealed class WmiWin32StorageExecutionBackend : IStorageExecutionBackend
{
    private const string StorageWmiNamespace = @"root\Microsoft\Windows\Storage";
    private const string BitLockerWmiNamespace = @"root\CIMV2\Security\MicrosoftVolumeEncryption";

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlDiskSetDriveLayoutEx = 0x0007C054;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    private readonly IDeviceEnumerator _deviceEnumerator;

    public WmiWin32StorageExecutionBackend(IDeviceEnumerator? deviceEnumerator = null)
    {
        _deviceEnumerator = deviceEnumerator ?? new WindowsDeviceEnumerator();
    }

    public Task<DeviceSnapshot> EnumerateLiveDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _deviceEnumerator.Enumerate(cancellationToken), cancellationToken);

    public Win32DiskLayoutObservation QueryWin32DiskLayout(int diskNumber)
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
            int err = Marshal.GetLastWin32Error();
            // Uninitialized RAW disk may return ERROR_INVALID_FUNCTION / PartitionStyle RAW
            if (ret < 8)
            {
                return new Win32DiskLayoutObservation(PartitionStyle.Unknown, null, null, []);
            }

            _ = err;
        }

        int rawStyle = BitConverter.ToInt32(buf, 0);
        int count = BitConverter.ToInt32(buf, 4);

        PartitionStyle style = rawStyle switch
        {
            0 => PartitionStyle.Mbr,
            1 => PartitionStyle.Gpt,
            2 => PartitionStyle.Unknown, // PARTITION_STYLE_RAW
            _ => PartitionStyle.Unknown
        };

        if (style == PartitionStyle.Unknown)
        {
            return new Win32DiskLayoutObservation(PartitionStyle.Unknown, null, null, []);
        }

        Guid? gptDiskGuid = style == PartitionStyle.Gpt ? new Guid(buf.AsSpan(8, 16)) : null;
        uint? mbrSig = style == PartitionStyle.Mbr ? BitConverter.ToUInt32(buf, 8) : null;

        // Note: Windows reports MBR with signature 0 and 0 partitions on newly cleared disks in some drivers;
        // verify whether all MBR entries are unused when rawStyle == 0 and mbrSig == 0!
        var partitions = new List<Win32PartitionObservation>();
        for (int i = 0; i < count; i++)
        {
            int entryOff = 48 + (i * 144);
            if (entryOff + 144 > ret)
            {
                break;
            }

            int entryStyle = BitConverter.ToInt32(buf, entryOff);
            long start = BitConverter.ToInt64(buf, entryOff + 8);
            long len = BitConverter.ToInt64(buf, entryOff + 16);
            int partNum = BitConverter.ToInt32(buf, entryOff + 24);
            if (len <= 0)
            {
                continue;
            }

            if (entryStyle == 1) // GPT
            {
                Guid typeGuid = new(buf.AsSpan(entryOff + 32, 16));
                Guid uniqueGuid = new(buf.AsSpan(entryOff + 48, 16));
                ulong attrs = BitConverter.ToUInt64(buf, entryOff + 64);
                partitions.Add(new Win32PartitionObservation(partNum, start, len, typeGuid, uniqueGuid, attrs, null, false));
            }
            else if (entryStyle == 0) // MBR
            {
                byte mbrType = buf[entryOff + 32];
                bool bootInd = buf[entryOff + 33] != 0;
                bool recognized = buf[entryOff + 34] != 0;
                if (mbrType == 0 && !recognized)
                {
                    continue;
                }

                partitions.Add(new Win32PartitionObservation(partNum, start, len, null, null, 0UL, mbrType, bootInd));
            }
        }

        if (style == PartitionStyle.Mbr && mbrSig == 0 && partitions.Count == 0)
        {
            // Confirm against Storage WMI PartitionStyle (0 = RAW vs 1 = MBR)
            using CimSession session = CimSession.Create(null);
            using CimInstance? d = TryFindDiskInstance(session, diskNumber, expectedUniqueId: null);
            if (d is not null)
            {
                int wmiStyle = Convert.ToInt32(d.CimInstanceProperties["PartitionStyle"]?.Value ?? 0, CultureInfo.InvariantCulture);
                if (wmiStyle == 0)
                {
                    return new Win32DiskLayoutObservation(PartitionStyle.Unknown, null, null, []);
                }
            }
        }

        return new Win32DiskLayoutObservation(
            style,
            gptDiskGuid,
            mbrSig,
            partitions.OrderBy(p => p.OffsetBytes).ToArray());
    }

    public bool TryProbeVolumeExclusiveAccess(string volumeGuidPath, out int win32Error)
    {
        string trimmed = volumeGuidPath.Trim().TrimEnd('\\');
        using SafeFileHandle hVol = CreateFileW(
            trimmed,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (hVol.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        byte[] dummy = new byte[16];
        if (!DeviceIoControl(hVol, FsctlLockVolume, null, 0, dummy, 0, out _, IntPtr.Zero))
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        // Immediately unlock and close so Storage WMI provider can acquire its own lock (§5.6 item 3)
        _ = DeviceIoControl(hVol, FsctlUnlockVolume, null, 0, dummy, 0, out _, IntPtr.Zero);
        win32Error = 0;
        return true;
    }

    public bool IsVolumeBitLockerEncryptedOrLocked(string volumeGuidPath)
    {
        string trimmed = volumeGuidPath.Trim().TrimEnd('\\');

        // 1. Check boot sector OEM signature for "-FVE-FS-"
        using (SafeFileHandle hVol = CreateFileW(
                   trimmed,
                   GenericRead,
                   FileShareRead | FileShareWrite,
                   IntPtr.Zero,
                   OpenExisting,
                   0,
                   IntPtr.Zero))
        {
            if (hVol.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == unchecked((int)0x80310000) || err == 5)
                {
                    return true;
                }
            }
            else
            {
                byte[] sector = new byte[4096];
                if (ReadFile(hVol, sector, 4096, out uint read, IntPtr.Zero) && read >= 16)
                {
                    string oem = Encoding.ASCII.GetString(sector, 3, 8);
                    if (string.Equals(oem, "-FVE-FS-", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        // 2. Check Win32_EncryptableVolume (LockStatus != 0 or ConversionStatus != 0 [FullyDecrypted])
        try
        {
            string normTarget = NormalizeBraceGuid(trimmed);
            using CimSession session = CimSession.Create(null);
            foreach (CimInstance enc in session.QueryInstances(BitLockerWmiNamespace, "WQL", "SELECT * FROM Win32_EncryptableVolume"))
            {
                using (enc)
                {
                    string devId = NormalizeBraceGuid(enc.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? string.Empty);
                    if (!string.Equals(devId, normTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    CimMethodResult lockRes = session.InvokeMethod(enc, "GetLockStatus", null);
                    uint lockStatus = Convert.ToUInt32(TryGetOutParam(lockRes, "LockStatus") ?? 0u, CultureInfo.InvariantCulture);
                    if (lockStatus != 0)
                    {
                        return true;
                    }

                    CimMethodResult convRes = session.InvokeMethod(enc, "GetConversionStatus", null);
                    uint convStatus = Convert.ToUInt32(TryGetOutParam(convRes, "ConversionStatus") ?? 0u, CultureInfo.InvariantCulture);
                    return convStatus != 0; // 0 = FullyDecrypted
                }
            }
        }
        catch
        {
            // BitLocker WMI namespace absent -> boot sector check above already confirmed non-FVE
        }

        return false;
    }

    public StorageProviderCallResult ClearDisk(int diskNumber, string? expectedUniqueId)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? disk = TryFindDiskInstance(session, diskNumber, expectedUniqueId);
        if (disk is null)
        {
            return new StorageProviderCallResult(2, "Target MSFT_Disk object not found or UniqueId mismatch.");
        }

        int wmiStyle = Convert.ToInt32(disk.CimInstanceProperties["PartitionStyle"]?.Value ?? -1, CultureInfo.InvariantCulture);
        if (wmiStyle == 0 && QueryWin32DiskLayout(diskNumber).Partitions.Count == 0)
        {
            return StorageProviderCallResult.Ok();
        }

        // Explicitly remove existing drive letters before clearing so mountmgr.sys drops active DosDevices bindings
        // instead of immediately re-mounting the old letter onto the first newly created RAW partition.
        TryStripAllDriveLettersOnDiskSafe(session, diskNumber);

        // S3 §4.1 Item 1: Exact MOF parameter names RemoveData, RemoveOEM, ZeroOutEntireDisk (NOT ZeroDisk!)
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("RemoveData", true, CimType.Boolean, CimFlags.In),
            CimMethodParameter.Create("RemoveOEM", true, CimType.Boolean, CimFlags.In),
            CimMethodParameter.Create("ZeroOutEntireDisk", false, CimType.Boolean, CimFlags.In)
        };
        CimMethodResult res = session.InvokeMethod(disk, "Clear", inParams);
        RefreshDiskSafe(session, diskNumber);
        StorageProviderCallResult callRes = ToCallResult(res);

        // Storage WMI 41000 = disk is already uninitialized (RAW); accept only when Win32 confirms 0 partitions
        if (!callRes.IsSuccess
            && (callRes.ReturnValue == 41000u || callRes.ExtendedErrorCode == 41000)
            && QueryWin32DiskLayout(diskNumber).Partitions.Count == 0)
        {
            return StorageProviderCallResult.Ok();
        }

        return callRes;
    }

    public StorageProviderCallResult InitializeDisk(int diskNumber, string? expectedUniqueId, PartitionStyle targetStyle)
    {
        ushort wmiStyle = targetStyle switch
        {
            PartitionStyle.Mbr => 1,
            PartitionStyle.Gpt => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(targetStyle))
        };

        using CimSession session = CimSession.Create(null);
        using CimInstance? disk = TryFindDiskInstance(session, diskNumber, expectedUniqueId);
        if (disk is null)
        {
            return new StorageProviderCallResult(2, "Target MSFT_Disk object not found or UniqueId mismatch.");
        }

        // Removable USB flash drives (RMB=1) often transition directly to empty MBR (PartitionStyle=1, 0 partitions)
        // right after MSFT_Disk.Clear, causing MSFT_Disk.Initialize(1) to return 41001 ("already initialized").
        if (targetStyle == PartitionStyle.Mbr)
        {
            int currentWmiStyle = Convert.ToInt32(disk.CimInstanceProperties["PartitionStyle"]?.Value ?? 0, CultureInfo.InvariantCulture);
            if (currentWmiStyle == 1)
            {
                Win32DiskLayoutObservation obs = QueryWin32DiskLayout(diskNumber);
                if (obs.PartitionStyle == PartitionStyle.Mbr && obs.Partitions.Count == 0)
                {
                    RefreshDiskSafe(session, diskNumber);
                    return StorageProviderCallResult.Ok();
                }
            }
        }

        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("PartitionStyle", wmiStyle, CimType.UInt16, CimFlags.In)
        };
        CimMethodResult res = session.InvokeMethod(disk, "Initialize", inParams);
        RefreshDiskSafe(session, diskNumber);
        StorageProviderCallResult callRes = ToCallResult(res);

        if (!callRes.IsSuccess
            && targetStyle == PartitionStyle.Mbr
            && (callRes.ReturnValue == 41001u || callRes.ExtendedErrorCode == 41001))
        {
            Win32DiskLayoutObservation obs = QueryWin32DiskLayout(diskNumber);
            if (obs.PartitionStyle == PartitionStyle.Mbr && obs.Partitions.Count == 0)
            {
                return StorageProviderCallResult.Ok();
            }
        }

        return callRes;
    }

    public StorageProviderCallResult DeletePartition(int diskNumber, long offsetBytes, long lengthBytes, Guid? expectedPartitionGuid)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? part = TryFindPartitionInstance(session, diskNumber, offsetBytes, lengthBytes, expectedPartitionGuid);
        if (part is null)
        {
            return new StorageProviderCallResult(2, "Target MSFT_Partition object not found.");
        }

        CimMethodResult res = session.InvokeMethod(part, "DeleteObject", null);
        RefreshDiskSafe(session, diskNumber);
        return ToCallResult(res);
    }

    public StorageProviderCallResult CreateGptPartition(
        int diskNumber,
        string? expectedUniqueId,
        long offsetBytes,
        long sizeBytes,
        uint alignmentBytes,
        Guid gptTypeGuid)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? disk = TryFindDiskInstance(session, diskNumber, expectedUniqueId);
        if (disk is null)
        {
            return new StorageProviderCallResult(2, "Target MSFT_Disk object not found or UniqueId mismatch.");
        }

        // S3 §4.1 Item 2: ALWAYS pass explicit Alignment!
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("Offset", (ulong)offsetBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("Size", (ulong)sizeBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("Alignment", alignmentBytes, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("GptType", $"{{{gptTypeGuid:D}}}", CimType.String, CimFlags.In),
            CimMethodParameter.Create("AssignDriveLetter", false, CimType.Boolean, CimFlags.In)
        };

        CimMethodResult res = session.InvokeMethod(disk, "CreatePartition", inParams);
        if (TryGetOutParam(res, "CreatedPartition") is CimInstance created)
        {
            using (created)
            {
                // Removable USB sticks (RMB=1) can auto-reattach a cached drive letter in mountmgr.sys while the new
                // partition is still RAW, causing Explorer to pop up "You need to format the disk before you can use it".
                // Strip any drive letter immediately while RAW; SYSBACK_DATA gets its clean letter only AFTER Format completes.
                TryStripDriveLetterFromPartitionInstanceSafe(session, created);
            }
        }

        RefreshDiskSafe(session, diskNumber);
        return ToCallResult(res);
    }

    public StorageProviderCallResult CreateMbrPartition(
        int diskNumber,
        string? expectedUniqueId,
        long offsetBytes,
        long sizeBytes,
        uint alignmentBytes,
        ushort mbrType,
        bool isActive)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? disk = TryFindDiskInstance(session, diskNumber, expectedUniqueId);
        if (disk is null)
        {
            return new StorageProviderCallResult(2, "Target MSFT_Disk object not found or UniqueId mismatch.");
        }

        // MSFT_Disk::CreatePartition strictly enforces MbrType ValueMap = {1, 4, 5, 6, 7, 12} (FAT12/FAT16/Extended/Huge/IFS/FAT32).
        // Passing raw hidden type bytes (0x1C = 28, 0x17 = 23) ALWAYS fails with Storage WMI error 41006 (0xA02E, invalid partition type)!
        // Attempt 1: Pass standard MbrType (0x0C / 0x07) with IsHidden = true so providers that support MBR hiding keep RAW partitions letterless.
        // Attempt 2: If the Storage WMI provider rejects IsHidden on MBR (e.g. error 41006/40001 on Windows 11), immediately retry with standard
        //            MbrType + IsActive + AssignDriveLetter = false (without IsHidden) and strip any auto-assigned drive letter immediately.
        ushort wmiMbrType = ToVisibleMbrType(mbrType);

        StorageProviderCallResult firstAttempt = InvokeCreateMbrPartitionWmi(
            session,
            disk,
            offsetBytes,
            sizeBytes,
            alignmentBytes,
            wmiMbrType,
            isActive,
            includeHiddenFlag: true);

        if (firstAttempt.IsSuccess)
        {
            RefreshDiskSafe(session, diskNumber);
            return firstAttempt;
        }

        StorageProviderCallResult fallbackAttempt = InvokeCreateMbrPartitionWmi(
            session,
            disk,
            offsetBytes,
            sizeBytes,
            alignmentBytes,
            wmiMbrType,
            isActive,
            includeHiddenFlag: false);

        RefreshDiskSafe(session, diskNumber);
        return fallbackAttempt;
    }

    private static StorageProviderCallResult InvokeCreateMbrPartitionWmi(
        CimSession session,
        CimInstance disk,
        long offsetBytes,
        long sizeBytes,
        uint alignmentBytes,
        ushort wmiMbrType,
        bool isActive,
        bool includeHiddenFlag)
    {
        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("Offset", (ulong)offsetBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("Size", (ulong)sizeBytes, CimType.UInt64, CimFlags.In),
            CimMethodParameter.Create("Alignment", alignmentBytes, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("MbrType", wmiMbrType, CimType.UInt16, CimFlags.In),
            CimMethodParameter.Create("IsActive", isActive, CimType.Boolean, CimFlags.In),
            CimMethodParameter.Create("AssignDriveLetter", false, CimType.Boolean, CimFlags.In)
        };

        if (includeHiddenFlag)
        {
            inParams.Add(CimMethodParameter.Create("IsHidden", true, CimType.Boolean, CimFlags.In));
        }

        CimMethodResult res = session.InvokeMethod(disk, "CreatePartition", inParams);
        if (TryGetOutParam(res, "CreatedPartition") is CimInstance created)
        {
            using (created)
            {
                TryStripDriveLetterFromPartitionInstanceSafe(session, created);
            }
        }

        return ToCallResult(res);
    }

    public static bool IsSupportedWmiCreatePartitionMbrType(ushort mbrType) =>
        mbrType is 1 or 4 or 5 or 6 or 7 or 12;

    public static ushort ToHiddenMbrType(ushort mbrType) =>
        mbrType is 0x07 or 0x0C or 0x0B or 0x06 or 0x0E or 0x01 or 0x04
            ? (ushort)(mbrType | 0x10)
            : mbrType;

    public static ushort ToVisibleMbrType(ushort mbrType) =>
        mbrType is 0x17 or 0x1C or 0x1B or 0x16 or 0x1E or 0x11 or 0x14
            ? (ushort)(mbrType & ~0x10)
            : mbrType;

    public StorageProviderCallResult FormatPartitionVolume(
        int diskNumber,
        long partitionOffsetBytes,
        long partitionLengthBytes,
        Guid? expectedPartitionGuid,
        string fileSystem,
        string label)
    {
        using CimSession session = CimSession.Create(null);
        bool isUsbBootMbr = expectedPartitionGuid is null && string.Equals(label, "SYSBACK_PE", StringComparison.OrdinalIgnoreCase);
        bool isUsbDataMbr = expectedPartitionGuid is null && string.Equals(label, "SYSBACK_DATA", StringComparison.OrdinalIgnoreCase);
        bool isUsbMbr = isUsbBootMbr || isUsbDataMbr;
        ushort targetVisibleMbrType = isUsbBootMbr ? (ushort)0x0C : (ushort)0x07;

        StorageProviderCallResult? callRes = null;

        // 1. Format while partition is STILL hidden (0x1C / 0x17) so zero drive letter exists during the RAW state!
        using (CimInstance? hiddenVol = WaitAndFindAssociatedVolume(
                   session,
                   diskNumber,
                   partitionOffsetBytes,
                   partitionLengthBytes,
                   expectedPartitionGuid,
                   maxAttempts: isUsbMbr ? 10 : 25))
        {
            if (hiddenVol is not null)
            {
                using var inParams = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("FileSystem", fileSystem, CimType.String, CimFlags.In),
                    CimMethodParameter.Create("FileSystemLabel", label, CimType.String, CimFlags.In),
                    CimMethodParameter.Create("Full", false, CimType.Boolean, CimFlags.In),
                    CimMethodParameter.Create("Force", false, CimType.Boolean, CimFlags.In)
                };

                CimMethodResult res = session.InvokeMethod(hiddenVol, "Format", inParams);
                if (TryGetOutParam(res, "FormattedVolume") is CimInstance fmtVol)
                {
                    fmtVol.Dispose();
                }

                callRes = ToCallResult(res);
            }
        }

        // 2. Fallback safety net: if an exotic storage bridge did not expose MSFT_Volume while hidden, unhide and format
        if (isUsbMbr && (callRes is null || !callRes.IsSuccess))
        {
            TryRestoreVisibleMbrTypeSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, targetVisibleMbrType, isActive: isUsbBootMbr);
            TryStripDriveLetterAfterFormatSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, expectedPartitionGuid);

            using CimInstance? fallbackVol = WaitAndFindAssociatedVolume(
                session,
                diskNumber,
                partitionOffsetBytes,
                partitionLengthBytes,
                expectedPartitionGuid,
                maxAttempts: 20);

            if (fallbackVol is null)
            {
                return new StorageProviderCallResult(2, $"Associated MSFT_Volume did not appear for partition at offset {partitionOffsetBytes}.");
            }

            using var inParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("FileSystem", fileSystem, CimType.String, CimFlags.In),
                CimMethodParameter.Create("FileSystemLabel", label, CimType.String, CimFlags.In),
                CimMethodParameter.Create("Full", false, CimType.Boolean, CimFlags.In),
                CimMethodParameter.Create("Force", false, CimType.Boolean, CimFlags.In)
            };

            CimMethodResult res = session.InvokeMethod(fallbackVol, "Format", inParams);
            if (TryGetOutParam(res, "FormattedVolume") is CimInstance fmtVol)
            {
                fmtVol.Dispose();
            }

            callRes = ToCallResult(res);
        }

        if (callRes is null)
        {
            return new StorageProviderCallResult(2, $"Associated MSFT_Volume did not appear for partition at offset {partitionOffsetBytes}.");
        }

        if (callRes.IsSuccess)
        {
            if (isUsbBootMbr)
            {
                // Restore standard UEFI-bootable 0x0C FAT32 LBA type AFTER valid FAT32 filesystem is already on disk,
                // while keeping SYSBACK_PE drive-letter-less so users cannot accidentally delete boot files.
                TryRestoreVisibleMbrTypeSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, visibleMbrType: 0x0C, isActive: true);
                TryStripDriveLetterAfterFormatSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, expectedPartitionGuid);
            }
            else if (isUsbDataMbr)
            {
                // Restore standard 0x07 NTFS/exFAT type AFTER valid filesystem is already on disk, then mount clean drive letter!
                TryRestoreVisibleMbrTypeSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, visibleMbrType: 0x07, isActive: false);
                TryAssignDriveLetterAfterFormatSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, expectedPartitionGuid);
                TryWriteDailyDataPartitionReadmeSafe(session, diskNumber, partitionOffsetBytes, partitionLengthBytes, expectedPartitionGuid);
            }
        }

        RefreshDiskSafe(session, diskNumber);
        return callRes;
    }

    private void TryRestoreVisibleMbrTypeSafe(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        ushort visibleMbrType,
        bool isActive)
    {
        try
        {
            Win32DiskLayoutObservation initialCheck = QueryWin32DiskLayout(diskNumber);
            Win32PartitionObservation? initialObs = initialCheck.Partitions.FirstOrDefault(p => p.OffsetBytes == offsetBytes && p.LengthBytes == lengthBytes);
            if (initialObs is not null && initialObs.MbrType == (byte)visibleMbrType && initialObs.MbrBootIndicator == isActive)
            {
                return;
            }
        }
        catch
        {
            // Proceed to restore attempt below
        }

        try
        {
            using CimInstance? part = TryFindPartitionInstance(session, diskNumber, offsetBytes, lengthBytes, expectedGuid: null);
            if (part is not null)
            {
                using var setParams = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("IsHidden", false, CimType.Boolean, CimFlags.In),
                    CimMethodParameter.Create("MbrType", visibleMbrType, CimType.UInt16, CimFlags.In),
                    CimMethodParameter.Create("IsActive", isActive, CimType.Boolean, CimFlags.In)
                };
                _ = session.InvokeMethod(part, "SetAttributes", setParams);
            }
        }
        catch
        {
            // Fall through to authoritative Win32 IOCTL check/update below
        }

        // Authoritative Win32 IOCTL verification & update so MBR partition table on disk ALWAYS has exact 0x0C / 0x07!
        try
        {
            Win32DiskLayoutObservation check = QueryWin32DiskLayout(diskNumber);
            Win32PartitionObservation? obs = check.Partitions.FirstOrDefault(p => p.OffsetBytes == offsetBytes && p.LengthBytes == lengthBytes);
            if (obs is not null && obs.MbrType == (byte)visibleMbrType && obs.MbrBootIndicator == isActive)
            {
                return;
            }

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
                return;
            }

            byte[] buf = new byte[48 + (16 * 144)];
            if (!DeviceIoControl(hDisk, IoctlDiskGetDriveLayoutEx, null, 0, buf, (uint)buf.Length, out uint ret, IntPtr.Zero) || ret < 48)
            {
                return;
            }

            int style = BitConverter.ToInt32(buf, 0);
            int count = BitConverter.ToInt32(buf, 4);
            if (style != 0)
            {
                return;
            }

            bool matched = false;
            for (int i = 0; i < count; i++)
            {
                int entryOff = 48 + (i * 144);
                if (entryOff + 144 > ret)
                {
                    break;
                }

                long start = BitConverter.ToInt64(buf, entryOff + 8);
                long len = BitConverter.ToInt64(buf, entryOff + 16);
                if (len <= 0)
                {
                    continue;
                }

                if (start == offsetBytes && len == lengthBytes)
                {
                    buf[entryOff + 28] = 1; // RewritePartition = TRUE
                    buf[entryOff + 32] = (byte)visibleMbrType;
                    buf[entryOff + 33] = isActive ? (byte)1 : (byte)0;
                    matched = true;
                }
                else
                {
                    buf[entryOff + 28] = 0;
                }
            }

            if (matched)
            {
                int inSize = 48 + (count * 144);
                byte[] setIn = buf[..inSize];
                byte[] dummyOut = new byte[16];
                _ = DeviceIoControl(hDisk, IoctlDiskSetDriveLayoutEx, setIn, (uint)setIn.Length, dummyOut, 0, out _, IntPtr.Zero);
                _ = DeviceIoControl(hDisk, IoctlDiskUpdateProperties, null, 0, dummyOut, 0, out _, IntPtr.Zero);
            }
        }
        catch
        {
            // Best-effort; post-step verification will catch any genuine layout anomaly
        }
    }

    private static void TryStripDriveLetterAfterFormatSafe(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        Guid? expectedGuid)
    {
        try
        {
            using CimInstance? part = TryFindPartitionInstance(session, diskNumber, offsetBytes, lengthBytes, expectedGuid);
            if (part is not null)
            {
                TryStripDriveLetterFromPartitionInstanceSafe(session, part);
            }

            using CimInstance? vol = WaitAndFindAssociatedVolume(session, diskNumber, offsetBytes, lengthBytes, expectedGuid, maxAttempts: 2);
            string? volPath = vol?.CimInstanceProperties["Path"]?.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(volPath))
            {
                Media.Win32UsbVolumeAccessBackend.TryStripAllDosDriveLettersFromVolumeBestEffort(volPath);
                Thread.Sleep(120);
                Media.Win32UsbVolumeAccessBackend.TryStripAllDosDriveLettersFromVolumeBestEffort(volPath);
            }
        }
        catch
        {
            // Non-fatal best-effort
        }
    }

    private static void TryStripAllDriveLettersOnDiskSafe(CimSession session, int diskNumber)
    {
        try
        {
            foreach (CimInstance part in session.QueryInstances(
                         StorageWmiNamespace,
                         "WQL",
                         $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"))
            {
                using (part)
                {
                    TryStripDriveLetterFromPartitionInstanceSafe(session, part);
                }
            }
        }
        catch
        {
            // Non-fatal best-effort
        }
    }

    private static void TryStripDriveLetterFromPartitionInstanceSafe(CimSession session, CimInstance partitionInstance)
    {
        try
        {
            object? rawDl = partitionInstance.CimInstanceProperties["DriveLetter"]?.Value;
            char letter = '\0';
            if (rawDl is char c && char.IsAsciiLetter(c))
            {
                letter = char.ToUpperInvariant(c);
            }
            else if (rawDl?.ToString() is string s && s.Length >= 1 && char.IsAsciiLetter(s[0]))
            {
                letter = char.ToUpperInvariant(s[0]);
            }

            if (letter == '\0')
            {
                return;
            }

            using var rmParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("AccessPath", $"{letter}:\\", CimType.String, CimFlags.In)
            };
            _ = session.InvokeMethod(partitionInstance, "RemoveAccessPath", rmParams);
        }
        catch
        {
            // Non-fatal best-effort
        }
    }

    private static void TryWriteDailyDataPartitionReadmeSafe(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        Guid? expectedGuid)
    {
        try
        {
            using CimInstance? vol = WaitAndFindAssociatedVolume(session, diskNumber, offsetBytes, lengthBytes, expectedGuid);
            string? volPath = vol?.CimInstanceProperties["Path"]?.Value?.ToString();
            if (string.IsNullOrWhiteSpace(volPath))
            {
                return;
            }

            string root = volPath.EndsWith('\\') ? volPath : volPath + "\\";
            string readmePath = Path.Combine(root, "救援U盘使用说明（启动系统已隐藏保护）.txt");
            const string content =
                "============================================================\r\n" +
                "        SysBack 救援 U 盘已制作成功！（启动区已隐藏保护）\r\n" +
                "============================================================\r\n\r\n" +
                "1. 为什么在“此电脑”打开这个 U 盘看不到启动系统文件？\r\n" +
                "   • 这是正常的安全保护设计！1.0 GB 的“救援启动区”已被独立隐藏（不分配盘符），\r\n" +
                "     防止平时传文件时误删、格式化或被病毒破坏启动文件。\r\n" +
                "   • 您当前打开的这个分区是留给您平时正常存放普通文档、驱动等文件的“日常资料区”。\r\n" +
                "     （注意：请勿把几十 GB 的电脑系统备份存到同一只救援 U 盘里，系统备份请另存到移动硬盘。）\r\n\r\n" +
                "2. 如何用这只救援 U 盘开机（极速离线备份 / 恢复电脑系统）：\r\n" +
                "   • 方式一：在 Windows 里打开 SysBack 软件，点击“现在重启试启动”或“重启进 U 盘极速备份”。\r\n" +
                "   • 方式二：电脑彻底关机后插上本 U 盘，按开机键同时连续轻按启动菜单键\r\n" +
                "     （联想/戴尔 F12、华硕 F8 或 Esc、惠普 F9 或 Esc、微星 F11），选择带 UEFI 字样的本 U 盘回车即可。\r\n";

            File.WriteAllText(readmePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch
        {
            // Non-fatal: daily data partition remains completely usable even if readme write is skipped
        }
    }

    private static void TryAssignDriveLetterAfterFormatSafe(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        Guid? expectedGuid)
    {
        try
        {
            using CimInstance? part = TryFindPartitionInstance(session, diskNumber, offsetBytes, lengthBytes, expectedGuid);
            if (part is null)
            {
                return;
            }

            object? rawDl = part.CimInstanceProperties["DriveLetter"]?.Value;
            if (rawDl is char c && char.IsAsciiLetter(c))
            {
                return;
            }

            string? dlStr = rawDl?.ToString();
            if (!string.IsNullOrWhiteSpace(dlStr) && dlStr.Length >= 1 && char.IsAsciiLetter(dlStr[0]))
            {
                return;
            }

            using var inParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("AssignDriveLetter", true, CimType.Boolean, CimFlags.In)
            };
            _ = session.InvokeMethod(part, "AddAccessPath", inParams);
        }
        catch
        {
            // Non-fatal: formatting already succeeded; keep SYSBACK_DATA usable even if no drive letter is free
        }
    }

    public ulong SetAndVerifyGptPartitionAttributes(int diskNumber, Guid partitionUniqueGuid, ulong gptAttributes)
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
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open PhysicalDrive{diskNumber} for GPT attribute update.");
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
            if (uniqueGuid == partitionUniqueGuid)
            {
                buf[entryOff + 28] = 1; // RewritePartition = TRUE
                BitConverter.GetBytes(gptAttributes).CopyTo(buf, entryOff + 64);
                found = true;
            }
            else
            {
                buf[entryOff + 28] = 0;
            }
        }

        if (!found)
        {
            throw new InvalidOperationException($"GPT partition {partitionUniqueGuid:D} not found on PhysicalDrive{diskNumber}.");
        }

        int inSize = 48 + (count * 144);
        byte[] setIn = buf[..inSize];
        byte[] dummyOut = new byte[16];
        if (!DeviceIoControl(hDisk, IoctlDiskSetDriveLayoutEx, setIn, (uint)setIn.Length, dummyOut, 0, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "IOCTL_DISK_SET_DRIVE_LAYOUT_EX failed.");
        }

        _ = DeviceIoControl(hDisk, IoctlDiskUpdateProperties, null, 0, dummyOut, 0, out _, IntPtr.Zero);

        Win32DiskLayoutObservation verify = QueryWin32DiskLayout(diskNumber);
        Win32PartitionObservation? updated = verify.Partitions.FirstOrDefault(p => p.GptUniqueGuid == partitionUniqueGuid);
        if (updated is null || updated.GptAttributes != gptAttributes)
        {
            throw new InvalidOperationException($"GPT attribute read-back mismatch (expected=0x{gptAttributes:X16}, actual=0x{updated?.GptAttributes ?? 0UL:X16}).");
        }

        return updated.GptAttributes;
    }

    private static CimInstance? TryFindDiskInstance(CimSession session, int diskNumber, string? expectedUniqueId)
    {
        foreach (CimInstance d in session.QueryInstances(StorageWmiNamespace, "WQL", $"SELECT * FROM MSFT_Disk WHERE Number = {diskNumber}"))
        {
            if (!string.IsNullOrWhiteSpace(expectedUniqueId))
            {
                string uid = d.CimInstanceProperties["UniqueId"]?.Value?.ToString() ?? string.Empty;
                string serial = d.CimInstanceProperties["SerialNumber"]?.Value?.ToString() ?? string.Empty;
                if (!UniqueIdsEqual(uid, expectedUniqueId) && !UniqueIdsEqual(serial, expectedUniqueId))
                {
                    d.Dispose();
                    return null;
                }
            }

            return d;
        }

        return null;
    }

    private static CimInstance? TryFindPartitionInstance(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        Guid? expectedGuid)
    {
        foreach (CimInstance p in session.QueryInstances(StorageWmiNamespace, "WQL", $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNumber}"))
        {
            long off = Convert.ToInt64(p.CimInstanceProperties["Offset"]?.Value ?? -1L, CultureInfo.InvariantCulture);
            long size = Convert.ToInt64(p.CimInstanceProperties["Size"]?.Value ?? -1L, CultureInfo.InvariantCulture);

            bool guidMatches = true;
            if (expectedGuid is Guid g && g != Guid.Empty)
            {
                string rawG = (p.CimInstanceProperties["Guid"]?.Value?.ToString() ?? string.Empty).Trim().Trim('{', '}');
                guidMatches = Guid.TryParse(rawG, out Guid parsed) && parsed == g;
            }

            if (off == offsetBytes && size == lengthBytes && guidMatches)
            {
                return p;
            }

            p.Dispose();
        }

        return null;
    }

    private static CimInstance? WaitAndFindAssociatedVolume(
        CimSession session,
        int diskNumber,
        long offsetBytes,
        long lengthBytes,
        Guid? expectedGuid,
        int maxAttempts = 25)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            using (CimInstance? part = TryFindPartitionInstance(session, diskNumber, offsetBytes, lengthBytes, expectedGuid))
            {
                if (part is not null)
                {
                    foreach (CimInstance vol in session.EnumerateAssociatedInstances(
                                 StorageWmiNamespace,
                                 part,
                                 "MSFT_PartitionToVolume",
                                 "MSFT_Volume",
                                 "Partition",
                                 "Volume"))
                    {
                        return vol;
                    }
                }
            }

            RefreshDiskSafe(session, diskNumber);
            Thread.Sleep(350);
        }

        return null;
    }

    private static void RefreshDiskSafe(CimSession session, int diskNumber)
    {
        try
        {
            using CimInstance? disk = TryFindDiskInstance(session, diskNumber, expectedUniqueId: null);
            if (disk is not null)
            {
                _ = session.InvokeMethod(disk, "Refresh", null);
            }
        }
        catch
        {
            // ignore transient refresh failure
        }
    }

    private static StorageProviderCallResult ToCallResult(CimMethodResult res)
    {
        uint rv = Convert.ToUInt32(res.ReturnValue?.Value ?? 1u, CultureInfo.InvariantCulture);
        string? extDesc = null;
        int? extCode = null;

        if (TryGetOutParam(res, "ExtendedStatus") is CimInstance extInst)
        {
            using (extInst)
            {
                extDesc = extInst.CimInstanceProperties["Description"]?.Value?.ToString();
                if (extInst.CimInstanceProperties["ErrorCode"]?.Value is object codeVal)
                {
                    extCode = Convert.ToInt32(codeVal, CultureInfo.InvariantCulture);
                }
            }
        }

        return rv == 0
            ? StorageProviderCallResult.Ok()
            : new StorageProviderCallResult(rv, extDesc, extCode);
    }

    private static object? TryGetOutParam(CimMethodResult res, string name) =>
        res.OutParameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static bool UniqueIdsEqual(string a, string b)
    {
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        static string StripPrefix(string s)
        {
            string t = s.Trim();
            if (t.StartsWith("eui.", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("naa.", StringComparison.OrdinalIgnoreCase))
            {
                return t[4..].Trim();
            }

            return t;
        }

        return string.Equals(StripPrefix(a), StripPrefix(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeBraceGuid(string raw)
    {
        string t = raw.Trim().TrimEnd('\\');
        int o = t.IndexOf('{');
        int c = t.IndexOf('}');
        return (o >= 0 && c > o) ? t[(o + 1)..c].ToUpperInvariant() : t.ToUpperInvariant();
    }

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
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
