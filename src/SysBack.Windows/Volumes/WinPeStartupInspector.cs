using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SysBack.Core.Planning;

namespace SysBack.Windows.Volumes;

public sealed record RawBootCandidateVolume(
    Guid? VolumeGuid,
    string VolumeGuidPath,
    IReadOnlyList<string> MountPoints,
    bool IsOpticalDrive,
    bool HasValidMediaMarker,
    string? MediaId,
    bool HasBootWim,
    IReadOnlyList<int> DiskNumbers);

public sealed record WinPeRawObservation(
    bool IsMiniNt,
    bool IsX64Architecture,
    int? PeFirmwareType,
    string? PeBootType,
    string? PeBootRamdiskSourceDrive,
    long TotalPhysicalRamBytes,
    long AvailablePhysicalRamBytes,
    long? XDriveAvailableFreeBytes,
    bool HasWimgapiDll,
    bool HasChineseUiFont,
    bool HasStorageWmiNamespace,
    IReadOnlyList<RawBootCandidateVolume> Volumes);

public interface IWinPeEnvironmentProbe
{
    WinPeRawObservation Observe();
}

public sealed record WinPeStartupReport
{
    public required BootSourceResolution BootSource { get; init; }

    public required bool IsWinPe { get; init; }

    public required bool IsX64 { get; init; }

    public required bool IsUefiBoot { get; init; }

    public required bool MeetsMemoryAndScratchThresholds { get; init; }

    public required bool HasRequiredRuntimeDependencies { get; init; }

    public required long TotalPhysicalRamMiB { get; init; }

    public required long AvailablePhysicalRamMiB { get; init; }

    public required long? XDriveFreeMiB { get; init; }

    public required string ProtectedBootSourceSummary { get; init; }

    public required string? WriteDisabledUserReason { get; init; }

    public required string TechnicalEnvironmentSummary { get; init; }

    public bool CanExecuteRecoveryWrites =>
        IsWinPe &&
        IsX64 &&
        IsUefiBoot &&
        MeetsMemoryAndScratchThresholds &&
        HasRequiredRuntimeDependencies &&
        BootSource.Kind is BootSourceKind.OpticalDrive or BootSourceKind.PhysicalDisk;
}

/// <summary>
/// WinPE 运行环境与唯一启动源核验器（PLAN.md §4.2、§5.1 第 1 项、docs/decisions/S2.md §2.4–§2.5；TASKS.md T31）。
/// 普通 Windows、非 x64、Legacy BIOS、内存/暂存盘不足、启动源缺失或多候选冲突时，一律禁用恢复写盘，仅允许查看与诊断。
/// </summary>
public sealed class WinPeStartupInspector
{
    // S2 Gate G0 核准阈值：兼容 4 GiB 核显共享内存机型的可见物理内存 >= 3200 MiB，可用 >= 1024 MiB，X: 空闲 >= 256 MiB
    public const long MinimumTotalRamMiB = 3200;
    public const long MinimumAvailableRamMiB = 1024;
    public const long MinimumXDriveFreeMiB = 256;

    private readonly IWinPeEnvironmentProbe _probe;

    public WinPeStartupInspector(IWinPeEnvironmentProbe? probe = null)
    {
        _probe = probe ?? new Win32WinPeEnvironmentProbe();
    }

    public WinPeStartupReport Inspect()
    {
        WinPeRawObservation obs = _probe.Observe();

        bool isWinPe = obs.IsMiniNt;
        bool isX64 = obs.IsX64Architecture;
        bool isUefi = obs.PeFirmwareType == 2;
        bool isWinPeX64 = isWinPe && isX64;

        long totalRamMiB = obs.TotalPhysicalRamBytes / (1024 * 1024);
        long availRamMiB = obs.AvailablePhysicalRamBytes / (1024 * 1024);
        long? xFreeMiB = obs.XDriveAvailableFreeBytes is long xb ? xb / (1024 * 1024) : null;

        bool ramOk = totalRamMiB >= MinimumTotalRamMiB && availRamMiB >= MinimumAvailableRamMiB;
        bool scratchOk = !isWinPe || (xFreeMiB is long x && x >= MinimumXDriveFreeMiB);
        bool thresholdsOk = ramOk && scratchOk;
        bool depsOk = obs.HasWimgapiDll && obs.HasChineseUiFont && obs.HasStorageWmiNamespace;

        BootSourceResolution bootSource = ResolveBootSource(obs, isWinPeX64, isUefi);

        string? writeBlockReason = BuildWriteDisabledUserReason(
            isWinPe,
            isX64,
            isUefi,
            ramOk,
            scratchOk,
            depsOk,
            totalRamMiB,
            availRamMiB,
            xFreeMiB,
            bootSource);

        string protectedSummary = bootSource.Kind switch
        {
            BootSourceKind.OpticalDrive => "当前救援启动介质：只读救援光盘（已自动保护，不会被选为写盘目标）",
            BootSourceKind.PhysicalDisk => $"当前救援启动介质：救援启动盘（物理磁盘 #{bootSource.BootDiskNumber} 整盘已受保护，不会被误清空）",
            _ => "当前救援启动介质：未能唯一确认位置（已自动锁定写盘功能，保护所有硬盘）"
        };

        string techSummary = string.Join(Environment.NewLine,
        [
            $"IsMiniNT={isWinPe}",
            $"IsX64={isX64}",
            $"PEFirmwareType={(obs.PeFirmwareType is int fw ? $"0x{fw:X}" : "null")}",
            $"PEBootType={obs.PeBootType ?? "null"}",
            $"PEBootRamdiskSourceDrive={obs.PeBootRamdiskSourceDrive ?? "null"}",
            $"TotalRamMiB={totalRamMiB}",
            $"AvailableRamMiB={availRamMiB}",
            $"XDriveFreeMiB={(xFreeMiB?.ToString() ?? "null")}",
            $"HasWimgapi={obs.HasWimgapiDll}, HasChineseFont={obs.HasChineseUiFont}, HasStorageWmi={obs.HasStorageWmiNamespace}",
            $"BootSourceKind={bootSource.Kind}, BootDisk={bootSource.BootDiskNumber?.ToString() ?? "none"}, OpticalGuid={bootSource.OpticalVolumeGuid?.ToString("D") ?? "none"}",
            $"BootDiagnostic={bootSource.DiagnosticReason ?? "ok"}"
        ]);

        return new WinPeStartupReport
        {
            BootSource = bootSource,
            IsWinPe = isWinPe,
            IsX64 = isX64,
            IsUefiBoot = isUefi,
            MeetsMemoryAndScratchThresholds = thresholdsOk,
            HasRequiredRuntimeDependencies = depsOk,
            TotalPhysicalRamMiB = totalRamMiB,
            AvailablePhysicalRamMiB = availRamMiB,
            XDriveFreeMiB = xFreeMiB,
            ProtectedBootSourceSummary = protectedSummary,
            WriteDisabledUserReason = writeBlockReason,
            TechnicalEnvironmentSummary = techSummary
        };
    }

    private static BootSourceResolution ResolveBootSource(
        WinPeRawObservation obs,
        bool isWinPeX64,
        bool isUefi)
    {
        if (!isWinPeX64)
        {
            return BootSourceResolution.UnknownOrAmbiguous(
                "Current OS is not 64-bit Windows PE.",
                isWinPeX64: false,
                isUefiBoot: isUefi);
        }

        if (!isUefi)
        {
            return BootSourceResolution.UnknownOrAmbiguous(
                "System did not boot in UEFI firmware mode.",
                isWinPeX64: true,
                isUefiBoot: false);
        }

        // Exclude X:\ RAMDisk itself
        RawBootCandidateVolume[] eligible = obs.Volumes
            .Where(v => !v.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase)))
            .Where(v => v.HasValidMediaMarker && v.HasBootWim)
            .ToArray();

        bool expectOptical = string.Equals(obs.PeBootType, "Ramdisk:OpticalDrive", StringComparison.OrdinalIgnoreCase);
        if (expectOptical)
        {
            RawBootCandidateVolume[] opticalMatches = eligible.Where(v => v.IsOpticalDrive).ToArray();
            if (opticalMatches.Length == 1 && opticalMatches[0].VolumeGuid is Guid optGuid)
            {
                return BootSourceResolution.UniqueOpticalDrive(optGuid, isWinPeX64: true, isUefiBoot: true);
            }

            return BootSourceResolution.UnknownOrAmbiguous(
                opticalMatches.Length == 0
                    ? "Optical boot reported, but no CD/DVD volume contains valid SysBack media marker and boot.wim."
                    : $"Optical boot ambiguous: {opticalMatches.Length} optical drives carry SysBack rescue media.",
                isWinPeX64: true,
                isUefiBoot: true);
        }

        // If PEBootRamdiskSourceDrive is present (e.g. "E:"), verify that drive letter matches a valid single-disk media volume
        // AND ensure there isn't a second conflicting physical media disk claiming to be bootable rescue media!
        if (!string.IsNullOrWhiteSpace(obs.PeBootRamdiskSourceDrive))
        {
            string normalizedDrive = NormalizeDrivePrefix(obs.PeBootRamdiskSourceDrive!);
            RawBootCandidateVolume[] driveMatches = eligible
                .Where(v => v.MountPoints.Any(mp => NormalizeDrivePrefix(mp) == normalizedDrive))
                .ToArray();

            if (driveMatches.Length == 1)
            {
                RawBootCandidateVolume hit = driveMatches[0];
                if (hit.IsOpticalDrive && hit.VolumeGuid is Guid cdGuid)
                {
                    return BootSourceResolution.UniqueOpticalDrive(cdGuid, isWinPeX64: true, isUefiBoot: true);
                }

                int[] distinctDisks = hit.DiskNumbers.Distinct().ToArray();
                if (distinctDisks.Length == 1)
                {
                    return BootSourceResolution.UniquePhysicalDisk(distinctDisks[0], isWinPeX64: true, isUefiBoot: true);
                }
            }

            return BootSourceResolution.UnknownOrAmbiguous(
                $"PEBootRamdiskSourceDrive '{obs.PeBootRamdiskSourceDrive}' could not be uniquely verified against media marker and disk extents.",
                isWinPeX64: true,
                isUefiBoot: true);
        }

        // Source drive letter absent: only accept when strictly 1 candidate volume across the whole machine matches!
        if (eligible.Length == 1)
        {
            RawBootCandidateVolume sole = eligible[0];
            if (sole.IsOpticalDrive && sole.VolumeGuid is Guid soleOptGuid)
            {
                return BootSourceResolution.UniqueOpticalDrive(soleOptGuid, isWinPeX64: true, isUefiBoot: true);
            }

            int[] disks = sole.DiskNumbers.Distinct().ToArray();
            if (disks.Length == 1)
            {
                return BootSourceResolution.UniquePhysicalDisk(disks[0], isWinPeX64: true, isUefiBoot: true);
            }
        }

        return BootSourceResolution.UnknownOrAmbiguous(
            eligible.Length == 0
                ? "No volume carrying valid SysBack media marker and boot.wim was found."
                : $"Multiple ({eligible.Length}) volumes carry SysBack rescue media while PEBootRamdiskSourceDrive is absent.",
            isWinPeX64: true,
            isUefiBoot: true);
    }

    private static string? BuildWriteDisabledUserReason(
        bool isWinPe,
        bool isX64,
        bool isUefi,
        bool ramOk,
        bool scratchOk,
        bool depsOk,
        long totalRamMiB,
        long availRamMiB,
        long? xFreeMiB,
        BootSourceResolution bootSource)
    {
        if (!isWinPe)
        {
            return "当前程序正在普通 Windows 系统中运行（不能在正在运行的系统里直接覆盖自身）。为保护硬盘，写盘恢复已禁用；请从救援 U 盘重启电脑后再执行恢复。";
        }

        if (!isX64)
        {
            return "当前救援环境不是 64 位系统，不支持写盘恢复；您仍可查看诊断信息。";
        }

        if (!isUefi)
        {
            return "当前电脑是以旧式传统方式启动的救援盘（本工具仅支持新版 UEFI 启动方式恢复）。为防止误改硬盘，写盘恢复已禁用；请重启电脑并在开机启动菜单中选择带有“UEFI”字样的启动项。";
        }

        if (!ramOk)
        {
            return $"当前电脑内存不足（可见总内存 {totalRamMiB} MB，可用 {availRamMiB} MB；建议至少 4 GB 物理内存）。为防止恢复中途因内存耗尽失败，写盘恢复已禁用；您仍可查看诊断信息。";
        }

        if (!scratchOk)
        {
            return $"当前救援运行内存暂存盘剩余空间不足（仅剩 {xFreeMiB ?? 0} MB，至少需要 {MinimumXDriveFreeMiB} MB）。写盘恢复已禁用。";
        }

        if (!depsOk)
        {
            return "当前救援启动盘缺少必要的系统磁盘管理或映像组件。写盘恢复已禁用；请使用本工具重新制作完整的救援 U 盘，当前可进入“更多工具”查看诊断信息。";
        }

        if (bootSource.Kind == BootSourceKind.UnknownOrAmbiguous)
        {
            return "无法唯一确认当前救援启动盘的位置（例如同时插了多个相同的救援盘，或启动标记缺失）。为防止误把正在运行的救援盘清空，写盘恢复已自动禁用；请拔掉多余启动盘后重启，当前仍可只读浏览、解锁分区或查看诊断记录。";
        }

        return null;
    }

    private static string NormalizeDrivePrefix(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        return trimmed.ToUpperInvariant();
    }
}

public sealed class Win32WinPeEnvironmentProbe : IWinPeEnvironmentProbe
{
    private const uint DriveCdRom = 5;
    private const uint GenericZero = 0;
    private const uint FileShareReadWrite = 0x00000001 | 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    public WinPeRawObservation Observe()
    {
        bool isMiniNt;
        using (RegistryKey? miniKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT"))
        {
            isMiniNt = miniKey is not null;
        }

        bool isX64 = RuntimeInformation.OSArchitecture == Architecture.X64 &&
                     RuntimeInformation.ProcessArchitecture == Architecture.X64;

        if (isMiniNt)
        {
            TryRunWpeutilUpdateBootInfo();
        }

        int? fwType = null;
        string? bootType = null;
        string? ramdiskSourceDrive = null;
        using (RegistryKey? ctrlKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control"))
        {
            if (ctrlKey?.GetValue("PEFirmwareType") is int fw)
            {
                fwType = fw;
            }

            bootType = ctrlKey?.GetValue("PEBootType") as string;
            ramdiskSourceDrive = ctrlKey?.GetValue("PEBootRamdiskSourceDrive") as string;
        }

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        _ = GlobalMemoryStatusEx(ref mem);

        long? xFreeBytes = null;
        if (isMiniNt)
        {
            try
            {
                var xDrive = new DriveInfo(@"X:\");
                if (xDrive.IsReady)
                {
                    xFreeBytes = xDrive.AvailableFreeSpace;
                }
            }
            catch
            {
                // leave null
            }
        }

        bool hasWimgapi = File.Exists(Path.Combine(Environment.SystemDirectory, "wimgapi.dll"));
        bool hasChineseFont = CheckChineseFontInstalled();
        bool hasStorageWmi = CheckStorageWmiAvailable();
        IReadOnlyList<RawBootCandidateVolume> volumes = EnumerateRawBootCandidateVolumes();

        return new WinPeRawObservation(
            IsMiniNt: isMiniNt,
            IsX64Architecture: isX64,
            PeFirmwareType: fwType,
            PeBootType: bootType,
            PeBootRamdiskSourceDrive: ramdiskSourceDrive,
            TotalPhysicalRamBytes: unchecked((long)mem.ullTotalPhys),
            AvailablePhysicalRamBytes: unchecked((long)mem.ullAvailPhys),
            XDriveAvailableFreeBytes: xFreeBytes,
            HasWimgapiDll: hasWimgapi,
            HasChineseUiFont: hasChineseFont,
            HasStorageWmiNamespace: hasStorageWmi,
            Volumes: volumes);
    }

    private static void TryRunWpeutilUpdateBootInfo()
    {
        try
        {
            string wpeutil = Path.Combine(Environment.SystemDirectory, "wpeutil.exe");
            if (!File.Exists(wpeutil))
            {
                return;
            }

            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = wpeutil,
                Arguments = "UpdateBootInfo",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(10_000);
        }
        catch
        {
            // Non-fatal; registry values inspected next
        }
    }

    private static bool CheckChineseFontInstalled()
    {
        try
        {
            string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            string[] candidates = ["msyh.ttc", "msyhui.ttc", "msyh.ttf", "simsun.ttc", "simhei.ttf"];
            return candidates.Any(f => File.Exists(Path.Combine(fontsDir, f)));
        }
        catch
        {
            return false;
        }
    }

    private static bool CheckStorageWmiAvailable()
    {
        try
        {
            using CimSession session = CimSession.Create(null);
            foreach (CimInstance inst in session.QueryInstances(@"root\Microsoft\Windows\Storage", "WQL", "SELECT Number FROM MSFT_Disk"))
            {
                inst.Dispose();
                return true;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<RawBootCandidateVolume> EnumerateRawBootCandidateVolumes()
    {
        var list = new List<RawBootCandidateVolume>();
        var buffer = new StringBuilder(260);
        IntPtr findHandle = FindFirstVolumeW(buffer, (uint)buffer.Capacity);
        if (findHandle == IntPtr.Zero || findHandle == new IntPtr(-1))
        {
            return list;
        }

        try
        {
            do
            {
                string volPath = EnsureTrailingBackslash(buffer.ToString());
                Guid? volGuid = TryParseVolumeGuid(volPath);
                IReadOnlyList<string> mounts = QueryMountPoints(volPath);
                uint driveType = GetDriveTypeW(volPath);
                bool isOptical = driveType == DriveCdRom;

                bool hasMarker = false;
                string? mediaId = null;
                bool hasBootWim = false;

                try
                {
                    string markerPath = volPath + @"SysBack\media-marker.json";
                    string wimPath = volPath + @"sources\boot.wim";
                    if (File.Exists(markerPath) && File.Exists(wimPath))
                    {
                        hasBootWim = true;
                        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(markerPath, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("mediaId", out JsonElement idProp) &&
                            idProp.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(idProp.GetString()))
                        {
                            hasMarker = true;
                            mediaId = idProp.GetString();
                        }
                    }
                }
                catch
                {
                    // Locked/RAW/unformatted volumes won't have readable marker files
                }

                IReadOnlyList<int> diskNums = QueryDiskNumbers(volPath);
                list.Add(new RawBootCandidateVolume(
                    VolumeGuid: volGuid,
                    VolumeGuidPath: volPath,
                    MountPoints: mounts,
                    IsOpticalDrive: isOptical,
                    HasValidMediaMarker: hasMarker,
                    MediaId: mediaId,
                    HasBootWim: hasBootWim,
                    DiskNumbers: diskNums));

                buffer.Clear();
                buffer.EnsureCapacity(260);
            }
            while (FindNextVolumeW(findHandle, buffer, (uint)buffer.Capacity));
        }
        finally
        {
            _ = FindVolumeClose(findHandle);
        }

        return list;
    }

    private static IReadOnlyList<string> QueryMountPoints(string volumeGuidPath)
    {
        char[] buf = new char[512];
        if (!GetVolumePathNamesForVolumeNameW(volumeGuidPath, buf, (uint)buf.Length, out uint returnLen) || returnLen == 0)
        {
            return [];
        }

        var results = new List<string>();
        int start = 0;
        for (int i = 0; i < returnLen && i < buf.Length; i++)
        {
            if (buf[i] == '\0')
            {
                if (i > start)
                {
                    results.Add(new string(buf, start, i - start));
                }

                start = i + 1;
            }
        }

        return results;
    }

    private static IReadOnlyList<int> QueryDiskNumbers(string volumeGuidPath)
    {
        string deviceOpenPath = volumeGuidPath.TrimEnd('\\');
        using SafeFileHandle hVol = CreateFileW(
            deviceOpenPath,
            GenericZero,
            FileShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (hVol.IsInvalid)
        {
            return [];
        }

        byte[] outBuf = new byte[256];
        if (!DeviceIoControl(hVol, IoctlVolumeGetVolumeDiskExtents, IntPtr.Zero, 0, outBuf, (uint)outBuf.Length, out uint returned, IntPtr.Zero) ||
            returned < 32)
        {
            return [];
        }

        int count = BitConverter.ToInt32(outBuf, 0);
        var disks = new List<int>();
        int offset = 8;
        for (int i = 0; i < count && offset + 24 <= returned; i++)
        {
            disks.Add(BitConverter.ToInt32(outBuf, offset));
            offset += 24;
        }

        return disks;
    }

    private static Guid? TryParseVolumeGuid(string volPath)
    {
        int open = volPath.IndexOf('{');
        int close = volPath.IndexOf('}');
        if (open >= 0 && close > open && Guid.TryParse(volPath.AsSpan(open + 1, close - open - 1), out Guid g))
        {
            return g;
        }

        return null;
    }

    private static string EnsureTrailingBackslash(string s) => s.EndsWith('\\') ? s : s + "\\";

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW([Out] StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextVolumeW(IntPtr hFindVolume, [Out] StringBuilder lpszVolumeName, uint cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName,
        [Out] char[] lpszVolumePathNames,
        uint cchBufferLength,
        out uint lpcchReturnLength);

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
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        [Out] byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
