using SysBack.Core.Diagnostics;

namespace SysBack.Windows.Boot;

/// <summary>
/// 固定 24 字节 <c>SYSTEM\MountedDevices</c> GPT 分区盘符映射纯函数编解码器（PLAN.md §5.4、TASKS.md T41）。
/// 编码格式：8 字节 ASCII <c>"DMIO:ID:"</c> + 16 字节目标 GPT 分区唯一 GUID（Windows GUID 内存序，总长固定 24 字节）。
/// </summary>
public static class MountedDevicesBinaryCodec
{
    public const int FixedByteLength = 24;
    private static readonly byte[] DmioIdPrefix = "DMIO:ID:"u8.ToArray();

    public static byte[] EncodeGptPartitionMapping(Guid partitionUniqueGuid)
    {
        if (partitionUniqueGuid == Guid.Empty)
        {
            throw new ArgumentException("Target GPT partition GUID cannot be Guid.Empty.", nameof(partitionUniqueGuid));
        }

        byte[] buffer = new byte[FixedByteLength];
        DmioIdPrefix.CopyTo(buffer, 0);
        partitionUniqueGuid.ToByteArray().CopyTo(buffer, 8);
        return buffer;
    }

    public static bool TryDecodeGptPartitionMapping(ReadOnlySpan<byte> rawBytes, out Guid partitionUniqueGuid)
    {
        if (rawBytes.Length != FixedByteLength || !rawBytes[..8].SequenceEqual(DmioIdPrefix))
        {
            partitionUniqueGuid = Guid.Empty;
            return false;
        }

        var parsed = new Guid(rawBytes.Slice(8, 16));
        if (parsed == Guid.Empty)
        {
            partitionUniqueGuid = Guid.Empty;
            return false;
        }

        partitionUniqueGuid = parsed;
        return true;
    }
}

public enum WinReProvisioningState
{
    Configured,
    PendingEnable,
    Missing,
    Failed
}

public sealed record MountedDevicesFixResult(
    char TargetDriveLetter,
    Guid TargetPartitionGuid,
    bool GuidWasAlreadyMatching,
    IReadOnlyList<string> RemovedConflictingValueNames,
    bool HiveBackedUp,
    bool ReadBackVerified,
    bool HiveUnloaded);

public sealed record EspArchiveResult(
    string ArchiveDirectoryPath,
    int ArchivedFileCount,
    long TotalArchivedBytes,
    bool HasThirdPartyEfiDirectories,
    IReadOnlyList<string> ThirdPartyEfiDirectoryNames,
    bool HasCustomFallbackBootx64);

public sealed record UefiBootRebuildRequest
{
    public required string WindowsVolumeRootPath { get; init; }

    public required string EspVolumeRootPath { get; init; }

    public required Guid TargetDiskGuid { get; init; }

    public required Guid TargetEspPartitionGuid { get; init; }

    public required Guid TargetWindowsPartitionGuid { get; init; }

    public bool UseBootEx2023Chain { get; init; }

    public bool AllowOverwriteThirdPartyFallbackBootx64 { get; init; } = true;
}

public sealed record UefiBootRebuildResult(
    Guid DefaultOsLoaderGuid,
    bool UsedBootEx2023Chain,
    bool FallbackBootx64MatchesMicrosoftBootManager,
    bool PreservedThirdPartyFallbackBootx64);

public sealed record WinReConfigurationResult(
    WinReProvisioningState State,
    OperationPhase Phase,
    string UserNotice,
    int? SetReimageExitCode = null,
    int? EnableExitCode = null);

/// <summary>外部命令调用抽象（始终接收系统绝对路径与参数数组，严禁拼接 shell 字符串或解析本地化输出，T41）。</summary>
public interface IExternalProcessRunner
{
    (int ExitCode, string StandardOutput, string StandardError) Run(
        string absoluteExecutablePath,
        IReadOnlyList<string> argumentList,
        TimeSpan? timeout = null);
}

/// <summary>离线注册表配置单元（包含 <c>SYSTEM</c> 与 <c>BCD</c> 配置单元）挂载、读写与强制卸载后端抽象。</summary>
public interface IOfflineRegistryHiveBackend
{
    IOfflineRegistryHiveSession LoadHive(string hiveFilePath, bool writable);
}

public interface IOfflineRegistryHiveSession : IDisposable
{
    IReadOnlyList<string> GetValueNames(string relativeSubKeyPath);

    byte[]? GetBinaryValue(string relativeSubKeyPath, string valueName);

    string? GetStringValue(string relativeSubKeyPath, string valueName);

    void SetBinaryValue(string relativeSubKeyPath, string valueName, byte[] data);

    void DeleteValue(string relativeSubKeyPath, string valueName);

    void Flush();

    /// <summary>显式卸载配置单元；卸载失败时必须抛出异常，禁止静默忽略。</summary>
    void Unload();
}
