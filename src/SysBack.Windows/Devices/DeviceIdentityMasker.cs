using System.Security.Cryptography;
using System.Text;

namespace SysBack.Windows.Devices;

/// <summary>
/// 设备唯一标识与序列号脱敏辅助工具（§3.2、§9.3、T12），确保测试输出与日志绝不包含完整序列号。
/// </summary>
public static class DeviceIdentityMasker
{
    public static string MaskSerialOrUniqueId(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return "<empty>";
        }

        string trimmed = rawValue.Trim();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        string fingerprint = Convert.ToHexStringLower(hash.AsSpan(0, 4));
        return $"<redacted-id:len={trimmed.Length},sha256_8={fingerprint}>";
    }
}
