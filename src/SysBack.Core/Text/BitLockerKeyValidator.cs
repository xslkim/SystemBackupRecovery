using System.Globalization;
using System.Text;

namespace SysBack.Core.Text;

public sealed record BitLockerKeyValidationResult
{
    public required bool IsValid { get; init; }

    public required string NormalizedDigits { get; init; }

    /// <summary>1..8 起始的有误分组编号列表。</summary>
    public required IReadOnlyList<int> InvalidGroupNumbers { get; init; }
}

/// <summary>
/// BitLocker 48 位数字恢复密钥的 8×6 自动分组与逐组校验器（PLAN.md §1.5、TASKS.md T15）。
/// 每组 6 位十进制数必须满足 0 &lt;= value &lt; 720896（65536 × 11）且能被 11 整除。
/// </summary>
public static class BitLockerKeyValidator
{
    public const int GroupCount = 8;
    public const int DigitsPerGroup = 6;
    public const int TotalDigits = GroupCount * DigitsPerGroup; // 48
    public const int MaxValidGroupValueExclusive = 65536 * 11; // 720896

    public static string ExtractDigitsOnly(string? rawInput)
    {
        if (string.IsNullOrEmpty(rawInput))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(TotalDigits);
        foreach (char c in rawInput)
        {
            if (char.IsAsciiDigit(c) && sb.Length < TotalDigits)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public static string FormatGrouped(string? rawInput)
    {
        string digits = ExtractDigitsOnly(rawInput);
        if (digits.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(55);
        for (int i = 0; i < digits.Length; i++)
        {
            if (i > 0 && i % DigitsPerGroup == 0)
            {
                sb.Append('-');
            }

            sb.Append(digits[i]);
        }

        return sb.ToString();
    }

    public static bool IsValidSixDigitGroup(ReadOnlySpan<char> groupDigits)
    {
        if (groupDigits.Length != DigitsPerGroup)
        {
            return false;
        }

        foreach (char c in groupDigits)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        if (!int.TryParse(groupDigits, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
        {
            return false;
        }

        return value >= 0 && value < MaxValidGroupValueExclusive && (value % 11 == 0);
    }

    public static BitLockerKeyValidationResult Validate(string? input)
    {
        string digits = ExtractDigitsOnly(input);
        var invalidGroups = new List<int>();

        for (int g = 0; g < GroupCount; g++)
        {
            int start = g * DigitsPerGroup;
            if (start + DigitsPerGroup > digits.Length)
            {
                invalidGroups.Add(g + 1);
                continue;
            }

            ReadOnlySpan<char> slice = digits.AsSpan(start, DigitsPerGroup);
            if (!IsValidSixDigitGroup(slice))
            {
                invalidGroups.Add(g + 1);
            }
        }

        return new BitLockerKeyValidationResult
        {
            IsValid = digits.Length == TotalDigits && invalidGroups.Count == 0,
            NormalizedDigits = digits,
            InvalidGroupNumbers = invalidGroups,
        };
    }
}
