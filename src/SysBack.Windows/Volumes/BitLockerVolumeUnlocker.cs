using Microsoft.Management.Infrastructure;
using SysBack.Core.Text;

namespace SysBack.Windows.Volumes;

public sealed record BitLockerUnlockOutcome(
    bool Succeeded,
    string UserMessage,
    uint? WmiReturnCode = null);

public interface IBitLockerWmiBackend
{
    uint UnlockByNumericalPassword(string volumePathOrGuid, string numericalPassword);

    uint UnlockByPassphrase(string volumePathOrGuid, string passphrase);

    string? QueryRecoveryKeyProtectorIdPrefix(string volumePathOrGuid);

    IReadOnlySet<string> QueryLockedVolumeTokens();
}

/// <summary>
/// 基于 <c>Microsoft.Management.Infrastructure</c> 调用 <c>Win32_EncryptableVolume</c> 解锁 BitLocker 卷（S2 §2.2、T31）。
/// 复用单次调用内的 <see cref="CimSession"/> 并逐个释放 <see cref="CimInstance"/>；密码与 48 位恢复密钥绝不落盘或记入日志。
/// </summary>
public sealed class MmiBitLockerWmiBackend : IBitLockerWmiBackend
{
    private const string BitLockerWmiNamespace = @"root\CIMV2\Security\MicrosoftVolumeEncryption";

    public uint UnlockByNumericalPassword(string volumePathOrGuid, string numericalPassword)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? target = FindMatchingEncryptableVolume(session, volumePathOrGuid);
        if (target is null)
        {
            return 0x80310000u;
        }

        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("NumericalPassword", numericalPassword, CimType.String, CimFlags.In)
        };

        CimMethodResult result = session.InvokeMethod(target, "UnlockWithNumericalPassword", inParams);
        uint rv = Convert.ToUInt32(result.ReturnValue?.Value ?? 1u);
        if (rv != 0)
        {
            return rv;
        }

        return VerifyUnlockedStatus(session, target) ? 0u : 0x80310008u;
    }

    public uint UnlockByPassphrase(string volumePathOrGuid, string passphrase)
    {
        using CimSession session = CimSession.Create(null);
        using CimInstance? target = FindMatchingEncryptableVolume(session, volumePathOrGuid);
        if (target is null)
        {
            return 0x80310000u;
        }

        using var inParams = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("Passphrase", passphrase, CimType.String, CimFlags.In)
        };

        CimMethodResult result = session.InvokeMethod(target, "UnlockWithPassphrase", inParams);
        uint rv = Convert.ToUInt32(result.ReturnValue?.Value ?? 1u);
        if (rv != 0)
        {
            return rv;
        }

        return VerifyUnlockedStatus(session, target) ? 0u : 0x80310008u;
    }

    public string? QueryRecoveryKeyProtectorIdPrefix(string volumePathOrGuid)
    {
        try
        {
            using CimSession session = CimSession.Create(null);
            using CimInstance? target = FindMatchingEncryptableVolume(session, volumePathOrGuid);
            if (target is null)
            {
                return null;
            }

            // KeyProtectorType = 3 -> Numerical Password (48-digit recovery key)
            using var inParams = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("KeyProtectorType", 3u, CimType.UInt32, CimFlags.In)
            };

            CimMethodResult res = session.InvokeMethod(target, "GetKeyProtectors", inParams);
            if (res.OutParameters["VolumeKeyProtectorID"]?.Value is string[] ids && ids.Length > 0)
            {
                string clean = ids[0].Trim().Trim('{', '}');
                return clean.Length >= 8 ? clean[..8].ToUpperInvariant() : clean.ToUpperInvariant();
            }
        }
        catch
        {
            // 查询密钥 ID 失败不阻断用户输入密钥解锁
        }

        return null;
    }

    public IReadOnlySet<string> QueryLockedVolumeTokens()
    {
        var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using CimSession session = CimSession.Create(null);
            foreach (CimInstance inst in session.QueryInstances(BitLockerWmiNamespace, "WQL", "SELECT * FROM Win32_EncryptableVolume"))
            {
                using (inst)
                {
                    uint status = 0;
                    if (inst.CimInstanceProperties["LockStatus"]?.Value is object propVal)
                    {
                        status = Convert.ToUInt32(propVal);
                    }
                    else
                    {
                        CimMethodResult res = session.InvokeMethod(inst, "GetLockStatus", null);
                        status = Convert.ToUInt32(res.OutParameters["LockStatus"]?.Value ?? 0u);
                    }

                    if (status == 1)
                    {
                        string? devId = inst.CimInstanceProperties["DeviceID"]?.Value?.ToString();
                        if (!string.IsNullOrWhiteSpace(devId))
                        {
                            locked.Add(NormalizeVolumeToken(devId));
                        }

                        string? dl = inst.CimInstanceProperties["DriveLetter"]?.Value?.ToString();
                        if (!string.IsNullOrWhiteSpace(dl))
                        {
                            locked.Add(NormalizeVolumeToken(dl));
                        }
                    }
                }
            }
        }
        catch
        {
            // BitLocker WMI unavailable -> empty set
        }

        return locked;
    }

    private static bool VerifyUnlockedStatus(CimSession session, CimInstance target)
    {
        CimMethodResult lockRes = session.InvokeMethod(target, "GetLockStatus", null);
        uint status = Convert.ToUInt32(lockRes.OutParameters["LockStatus"]?.Value ?? 1u);
        return status == 0; // 0 = Unlocked
    }

    private static CimInstance? FindMatchingEncryptableVolume(CimSession session, string volumePathOrGuid)
    {
        string normalizedTarget = NormalizeVolumeToken(volumePathOrGuid);
        CimInstance? matched = null;

        foreach (CimInstance inst in session.QueryInstances(BitLockerWmiNamespace, "WQL", "SELECT * FROM Win32_EncryptableVolume"))
        {
            if (matched is not null)
            {
                inst.Dispose();
                continue;
            }

            string deviceId = inst.CimInstanceProperties["DeviceID"]?.Value?.ToString() ?? string.Empty;
            string driveLetter = inst.CimInstanceProperties["DriveLetter"]?.Value?.ToString() ?? string.Empty;

            if (NormalizeVolumeToken(deviceId) == normalizedTarget ||
                (!string.IsNullOrWhiteSpace(driveLetter) && NormalizeVolumeToken(driveLetter) == normalizedTarget))
            {
                matched = inst;
            }
            else
            {
                inst.Dispose();
            }
        }

        return matched;
    }

    private static string NormalizeVolumeToken(string raw)
    {
        string trimmed = raw.Trim().TrimEnd('\\');
        int braceOpen = trimmed.IndexOf('{');
        int braceClose = trimmed.IndexOf('}');
        if (braceOpen >= 0 && braceClose > braceOpen)
        {
            return trimmed[(braceOpen + 1)..braceClose].ToUpperInvariant();
        }

        return trimmed.ToUpperInvariant();
    }
}

/// <summary>
/// BitLocker 密码与 48 位恢复密钥解锁服务（PLAN.md §1.5、§5.1 第 2 项；TASKS.md T31）。
/// 任何错误消息均不回显用户输入的密钥或密码。
/// </summary>
public sealed class BitLockerVolumeUnlocker
{
    private readonly IBitLockerWmiBackend _backend;

    public BitLockerVolumeUnlocker(IBitLockerWmiBackend? backend = null)
    {
        _backend = backend ?? new MmiBitLockerWmiBackend();
    }

    public static string NormalizeToken(string raw)
    {
        string trimmed = raw.Trim().TrimEnd('\\');
        int braceOpen = trimmed.IndexOf('{');
        int braceClose = trimmed.IndexOf('}');
        if (braceOpen >= 0 && braceClose > braceOpen)
        {
            return trimmed[(braceOpen + 1)..braceClose].ToUpperInvariant();
        }

        return trimmed.ToUpperInvariant();
    }

    public IReadOnlySet<string> GetLockedVolumeTokens() => _backend.QueryLockedVolumeTokens();

    public string? TryGetRecoveryKeyIdPrefix(string volumePathOrGuid)
    {
        if (string.IsNullOrWhiteSpace(volumePathOrGuid))
        {
            return null;
        }

        return _backend.QueryRecoveryKeyProtectorIdPrefix(volumePathOrGuid);
    }

    public BitLockerUnlockOutcome UnlockWithRecoveryKey(string volumePathOrGuid, string rawRecoveryKey)
    {
        if (string.IsNullOrWhiteSpace(volumePathOrGuid))
        {
            return new BitLockerUnlockOutcome(false, "未指定要解锁的加密分区。");
        }

        BitLockerKeyValidationResult validation = BitLockerKeyValidator.Validate(rawRecoveryKey);
        if (!validation.IsValid)
        {
            string badGroups = validation.InvalidGroupNumbers.Count > 0
                ? $"（第 {string.Join("、", validation.InvalidGroupNumbers)} 组数字有误或未填满）"
                : string.Empty;
            return new BitLockerUnlockOutcome(
                false,
                $"输入的 48 位恢复密钥格式或校验位不正确{badGroups}，请逐组核对 6 位数字后重试。");
        }

        string formattedNumericalPassword = BitLockerKeyValidator.FormatGrouped(validation.NormalizedDigits);

        try
        {
            uint rv = _backend.UnlockByNumericalPassword(volumePathOrGuid, formattedNumericalPassword);
            if (rv == 0)
            {
                return new BitLockerUnlockOutcome(true, "已成功解锁该 BitLocker 加密分区。", 0);
            }

            return new BitLockerUnlockOutcome(
                false,
                "恢复密钥与该加密分区不匹配，或该分区当前无法解锁。请核对密钥 ID 前 8 位后重试。",
                rv);
        }
        catch
        {
            return new BitLockerUnlockOutcome(
                false,
                "调用系统加密解锁服务时发生异常，请确认当前处于完整的救援环境中。");
        }
    }

    public BitLockerUnlockOutcome UnlockWithPassphrase(string volumePathOrGuid, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(volumePathOrGuid))
        {
            return new BitLockerUnlockOutcome(false, "未指定要解锁的加密分区。");
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            return new BitLockerUnlockOutcome(false, "请输入该分区的 BitLocker 加密密码。");
        }

        try
        {
            uint rv = _backend.UnlockByPassphrase(volumePathOrGuid, passphrase);
            if (rv == 0)
            {
                return new BitLockerUnlockOutcome(true, "已使用密码成功解锁该加密分区。", 0);
            }

            return new BitLockerUnlockOutcome(
                false,
                "输入的加密密码不正确，或该分区未设置密码解锁方式（若是系统盘，请改用 48 位恢复密钥解锁）。",
                rv);
        }
        catch
        {
            return new BitLockerUnlockOutcome(
                false,
                "调用系统加密解锁服务时发生异常，请稍后重试或改用 48 位恢复密钥。");
        }
    }
}
