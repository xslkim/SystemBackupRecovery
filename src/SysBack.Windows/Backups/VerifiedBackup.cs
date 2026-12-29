using Microsoft.Win32.SafeHandles;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Windows.Files;

namespace SysBack.Windows.Backups;

/// <summary>
/// 经完整结构、跨文件一致性与全量 SHA-256 校验通过的受保护备份会话（PLAN.md §5.5 第 1 项、TASKS.md T22）。
/// 持有 WIM、JSON 及所在父目录的只读防替换句柄直至释放；恢复流程只接收本类型。
/// </summary>
public sealed class VerifiedBackup : IDisposable
{
    private readonly SafeFileHandle? _directoryGuardHandle;
    private readonly LockedFileIdentity _wimLock;
    private readonly LockedFileIdentity _manifestLock;
    private readonly WindowsFileIdentityResolver _identityResolver;
    private int _disposed;

    internal VerifiedBackup(
        string directoryPath,
        string wimPath,
        string manifestPath,
        BackupManifest manifest,
        BackupFileIdentity backupIdentity,
        SafeFileHandle? directoryGuardHandle,
        LockedFileIdentity wimLock,
        LockedFileIdentity manifestLock,
        WindowsFileIdentityResolver identityResolver)
    {
        DirectoryPath = directoryPath;
        WimPath = wimPath;
        ManifestPath = manifestPath;
        Manifest = manifest;
        BackupIdentity = backupIdentity;
        _directoryGuardHandle = directoryGuardHandle;
        _wimLock = wimLock;
        _manifestLock = manifestLock;
        _identityResolver = identityResolver;
    }

    public string DirectoryPath { get; }

    public string WimPath { get; }

    public string ManifestPath { get; }

    public BackupManifest Manifest { get; }

    public BackupFileIdentity BackupIdentity { get; }

    public FileIdentityInfo WimFileIdentity => _wimLock.Identity;

    public FileIdentityInfo ManifestFileIdentity => _manifestLock.Identity;

    /// <summary>
    /// 按路径重新打开并复核底层 128 位文件 ID、卷身份和物理盘区间未发生变化（PLAN.md §3.6）。
    /// </summary>
    public void ReverifyOpenIdentity()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using LockedFileIdentity currentWim = _identityResolver.OpenReadAndResolve(WimPath, disallowReparsePoint: true);
        using LockedFileIdentity currentJson = _identityResolver.OpenReadAndResolve(ManifestPath, disallowReparsePoint: true);

        if (!_wimLock.Identity.HasSameFileIdentity(currentWim.Identity) ||
            currentWim.Identity.FileSizeBytes != BackupIdentity.WimFileSizeBytes)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Advice = "检测到备份映像文件在校验后发生变更，已停止操作以确保安全。",
                Detail = "WIM file identity or byte length changed after verification."
            });
        }

        if (!_manifestLock.Identity.HasSameFileIdentity(currentJson.Identity) ||
            currentJson.Identity.FileSizeBytes != BackupIdentity.ManifestFileSizeBytes)
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.DeviceIdentityChanged,
                Phase = OperationPhase.Verified,
                Advice = "检测到备份清单文件在校验后发生变更，已停止操作以确保安全。",
                Detail = "Manifest file identity or byte length changed after verification."
            });
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _wimLock.Dispose();
        _manifestLock.Dispose();
        _directoryGuardHandle?.Dispose();
    }
}
