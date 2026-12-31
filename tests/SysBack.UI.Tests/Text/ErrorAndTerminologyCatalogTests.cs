using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Text;
using Xunit;

namespace SysBack.UI.Tests.Text;

public sealed class ErrorAndTerminologyCatalogTests
{
    public static TheoryData<SysBackErrorId, bool> AllErrorIdsAndWriteStates
    {
        get
        {
            var data = new TheoryData<SysBackErrorId, bool>();
            foreach (SysBackErrorId id in Enum.GetValues<SysBackErrorId>())
            {
                data.Add(id, false);
                data.Add(id, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(AllErrorIdsAndWriteStates))]
    public void EveryErrorId_HasCompleteThreePartCopyAndNoForbiddenTechnicalAcronyms(
        SysBackErrorId errorId,
        bool wasWriteStarted)
    {
        var error = new SysBackError
        {
            Id = errorId,
            NativeErrorCode = -2147024891,
            Phase = wasWriteStarted ? OperationPhase.WriteStarted : OperationPhase.Verified,
            Detail = "internal-diagnostic-detail",
        };

        UserErrorMessage message = ErrorMessageCatalog.Format(
            error,
            OperationKind.RestoreModeA,
            wasWriteStarted,
            targetDeviceDisplayName: "Samsung SSD 990",
            affectedRangeText: "C: Windows 系统分区",
            spaceBudgetText: "至少需要 48.0 GB，当前可用 30.0 GB，还差 18.0 GB");

        Assert.Equal(errorId, message.ErrorId);
        Assert.False(string.IsNullOrWhiteSpace(message.Title));
        Assert.False(string.IsNullOrWhiteSpace(message.WhatHappened));
        Assert.False(string.IsNullOrWhiteSpace(message.DiskModificationStatus));
        Assert.False(string.IsNullOrWhiteSpace(message.WhatToDoNext));
        Assert.False(string.IsNullOrWhiteSpace(message.PrimaryActionText));
        Assert.False(string.IsNullOrWhiteSpace(message.CancelOrReturnActionText));
        Assert.Contains(errorId.ToString(), message.TechnicalSummary, StringComparison.Ordinal);

        string combinedMainUiText = string.Join(
            "\n",
            message.Title,
            message.WhatHappened,
            message.DiskModificationStatus,
            message.WhatToDoNext,
            message.PrimaryActionText,
            message.CancelOrReturnActionText);

        IReadOnlyList<string> violations = UiTerminologyCatalog.FindForbiddenMainUiTerms(combinedMainUiText);
        Assert.Empty(violations);
    }

    [Fact]
    public void AllPrimaryTerminologyConstants_ContainZeroForbiddenTechnicalTerms()
    {
        foreach (string copy in UiTerminologyCatalog.GetAllMainUiStrings())
        {
            Assert.False(string.IsNullOrWhiteSpace(copy));
            IReadOnlyList<string> violations = UiTerminologyCatalog.FindForbiddenMainUiTerms(copy);
            Assert.True(violations.Count == 0, $"Copy '{copy}' contains forbidden terms: {string.Join(", ", violations)}");
        }
    }

    [Fact]
    public void BitLockerKeyValidator_ValidatesEightSixDigitMod11GroupsAndDetectsTypos()
    {
        // Each group is a multiple of 11 and < 720896:
        // 110000, 220000, 330000, 440000, 550000, 660000, 121000, 242000
        const string validRaw = "110000220000330000440000550000660000121000242000";
        string grouped = BitLockerKeyValidator.FormatGrouped(validRaw);
        Assert.Equal("110000-220000-330000-440000-550000-660000-121000-242000", grouped);

        BitLockerKeyValidationResult ok = BitLockerKeyValidator.Validate(grouped);
        Assert.True(ok.IsValid);
        Assert.Empty(ok.InvalidGroupNumbers);

        // Group 3 changed to 330001 (not divisible by 11) and Group 8 changed to 720896 (out of 16-bit * 11 range)
        BitLockerKeyValidationResult bad = BitLockerKeyValidator.Validate(
            "110000-220000-330001-440000-550000-660000-121000-720896");
        Assert.False(bad.IsValid);
        Assert.Equal([3, 8], bad.InvalidGroupNumbers);
    }

    [Theory]
    [InlineData(SysBackErrorId.VersionUnsupported)]
    [InlineData(SysBackErrorId.BackupInvalid)]
    public void UsbMediaPreWriteErrors_GiveUsbSpecificPlainChineseCopy_AndNeverMentionBackupRestore(SysBackErrorId errorId)
    {
        var error = new SysBackError
        {
            Id = errorId,
            Phase = OperationPhase.Verified,
            Detail = "USB media preparation check failed."
        };

        UserErrorMessage msg = ErrorMessageCatalog.Format(
            error,
            OperationKind.UsbMedia,
            wasWriteStarted: false);

        string visible = $"{msg.Title}\n{msg.WhatHappened}\n{msg.WhatToDoNext}";
        Assert.DoesNotContain("这份备份", visible, StringComparison.Ordinal);
        Assert.DoesNotContain("这份系统备份", visible, StringComparison.Ordinal);
        Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(visible));
    }

    [Fact]
    public void ErrorMessageCatalog_WhenAdviceContainsTechnicalAcronyms_TranslatesToPlainChineseInsteadOfDroppingAdvice()
    {
        var error = new SysBackError
        {
            Id = SysBackErrorId.VolumeInUse,
            Phase = OperationPhase.Verified,
            Advice = "源系统分区包含 EFS 加密或 GPT/WinRE/WIM 锁定句柄，请在 WinPE 中重试。",
            Detail = "raw-detail"
        };

        UserErrorMessage msg = ErrorMessageCatalog.Format(
            error,
            OperationKind.BackupOffline,
            wasWriteStarted: false);

        Assert.Contains("单文件加密", msg.WhatHappened, StringComparison.Ordinal);
        Assert.Contains("救援环境", msg.WhatHappened, StringComparison.Ordinal);
        Assert.Empty(UiTerminologyCatalog.FindForbiddenMainUiTerms(msg.WhatHappened));
    }
}
