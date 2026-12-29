using SysBack.Core.Devices;

namespace SysBack.Windows.Files;

/// <summary>从已打开句柄解析出的真实文件身份与物理盘区间（PLAN.md §3.3 第 1 项、§5.1 第 3 项）。</summary>
public sealed record FileIdentityInfo
{
    public required string FinalDosPath { get; init; }

    public required string FinalVolumeGuidPath { get; init; }

    public required string VolumeGuidRootPath { get; init; }

    public Guid? VolumeGuid { get; init; }

    public required ulong VolumeSerialNumber { get; init; }

    public required ulong FileIdLow { get; init; }

    public required ulong FileIdHigh { get; init; }

    public required long FileSizeBytes { get; init; }

    public required FileAttributes Attributes { get; init; }

    public required bool IsRemoteOrNetwork { get; init; }

    public required IReadOnlyList<VolumeDiskExtent> DiskExtents { get; init; }

    public bool IsEncryptedEfs => (Attributes & FileAttributes.Encrypted) != 0;

    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;

    public bool IsSpannedAcrossDisks =>
        DiskExtents.Select(e => e.DiskNumber).Distinct().Count() > 1;

    /// <summary>核对两次按句柄读取的文件身份是否仍指向同一底层卷与同一 128 位文件 ID。</summary>
    public bool HasSameFileIdentity(FileIdentityInfo other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (VolumeGuid != other.VolumeGuid
            || VolumeSerialNumber != other.VolumeSerialNumber
            || FileIdLow != other.FileIdLow
            || FileIdHigh != other.FileIdHigh
            || DiskExtents.Count != other.DiskExtents.Count)
        {
            return false;
        }

        for (int i = 0; i < DiskExtents.Count; i++)
        {
            if (DiskExtents[i] != other.DiskExtents[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>持有只读独占防替换句柄及其已解析的文件身份（§5.5 第 1 项）。</summary>
public sealed class LockedFileIdentity : IDisposable
{
    public LockedFileIdentity(Microsoft.Win32.SafeHandles.SafeFileHandle handle, FileIdentityInfo identity)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(identity);
        Handle = handle;
        Identity = identity;
    }

    public Microsoft.Win32.SafeHandles.SafeFileHandle Handle { get; }

    public FileIdentityInfo Identity { get; }

    public void Dispose() => Handle.Dispose();
}
