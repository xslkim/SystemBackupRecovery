using System.Text;
using SysBack.Core.Devices;
using SysBack.Windows.Boot;

namespace SysBack.App.PostRestore;

/// <summary>
/// 恢复后首次启动状态评估器（PLAN.md §3.5、docs/ux/app-flows-and-wireframes.md P1、TASKS.md T45）。
/// 纯评估逻辑生成四张面向初级用户的中文状态卡（启动状态、系统盘符、Windows 自带的恢复功能、硬盘加密状态），不含任何云同步或 OneDrive 逻辑。
/// </summary>
public sealed class PostRestoreInspector
{
    private readonly IPostRestoreProbe _probe;

    public PostRestoreInspector(IPostRestoreProbe? probe = null)
    {
        _probe = probe ?? new WindowsPostRestoreProbe();
    }

    public PostRestoreInspectionReport Inspect()
    {
        PostRestoreContext? ctx = _probe.TryLoadDeployedContext();
        PostRestoreRawObservation obs = _probe.ObserveCurrentSystem();

        string expectedDrive = NormalizeDriveLetter(ctx?.ExpectedWindowsDriveLetter) ?? "C:";
        string actualDrive = NormalizeDriveLetter(obs.ActualWindowsDriveLetter) ?? "C:";
        bool driveMatched = string.Equals(actualDrive, expectedDrive, StringComparison.OrdinalIgnoreCase);

        PostRestoreStatusCard bootCard = BuildBootCard(obs);
        PostRestoreStatusCard driveCard = BuildDriveLetterCard(actualDrive, expectedDrive, driveMatched);
        PostRestoreStatusCard winReCard = BuildWinReCard(obs.WinReState);
        PostRestoreStatusCard bitLockerCard = BuildBitLockerCard(obs.SystemVolumeBitLockerState, ctx?.SourceWasBitLockerEncrypted ?? false);

        var tech = new StringBuilder();
        tech.AppendLine($"NormalWindows={obs.IsNormalWindowsNotWinPe}; UefiBoot={obs.IsUefiBoot}; SecureBoot={obs.IsSecureBootEnabled?.ToString() ?? "Unknown"}");
        tech.AppendLine($"ActualSystemDrive={actualDrive}; ExpectedSystemDrive={expectedDrive}; DriveMatched={driveMatched}");
        tech.AppendLine($"RecoveryEnvState={obs.WinReState}; Note={obs.WinReRawNote}");
        tech.AppendLine($"SystemBitLocker={obs.SystemVolumeBitLockerState}; SourceWasEncrypted={ctx?.SourceWasBitLockerEncrypted ?? false}");
        if (ctx is not null)
        {
            tech.AppendLine($"RestoreMode={ctx.RestoreMode}; RestoredUtc={ctx.RestoredUtc:O}");
        }

        return new PostRestoreInspectionReport
        {
            IsUefiBoot = obs.IsUefiBoot,
            IsSecureBootEnabled = obs.IsSecureBootEnabled,
            IsBootedFromLocalFixedDisk = obs.IsNormalWindowsNotWinPe,
            ActualWindowsDriveLetter = actualDrive,
            ExpectedWindowsDriveLetter = expectedDrive,
            IsDriveLetterMatched = driveMatched,
            WinReState = obs.WinReState,
            SystemVolumeBitLockerState = obs.SystemVolumeBitLockerState,
            SourceWasBitLockerEncrypted = ctx?.SourceWasBitLockerEncrypted ?? false,
            BootCard = bootCard,
            DriveLetterCard = driveCard,
            WinReCard = winReCard,
            BitLockerCard = bitLockerCard,
            TechnicalSummary = tech.ToString().TrimEnd()
        };
    }

    public (bool Succeeded, int ExitCode, string Message) TryEnableWinRe() => _probe.TryEnableWinRe();

    private static PostRestoreStatusCard BuildBootCard(PostRestoreRawObservation obs)
    {
        if (obs.IsNormalWindowsNotWinPe && obs.IsUefiBoot)
        {
            string sbText = obs.IsSecureBootEnabled switch
            {
                true => "UEFI 安全启动已开启",
                false => "UEFI 模式（安全启动当前处于关闭状态）",
                null => "UEFI 模式"
            };

            return new PostRestoreStatusCard(
                Title: "1. 电脑启动状态",
                BadgeText: "[✓] 已正常独立启动",
                Severity: PostRestoreCardSeverity.Healthy,
                SummaryText: $"当前电脑已从恢复后的内置硬盘正常启动进入 Windows（{sbText}）。",
                NextStepAdvice: "如果救援 U 盘或外置备份硬盘仍插在电脑上，建议安全弹出后分开妥善保管。");
        }

        return new PostRestoreStatusCard(
            Title: "1. 电脑启动状态",
            BadgeText: "[!] 启动模式需留意",
            Severity: PostRestoreCardSeverity.Attention,
            SummaryText: obs.IsNormalWindowsNotWinPe
                ? "当前系统已进入 Windows，但未检测到标准 UEFI 固件启动状态。"
                : "当前仍在临时救援环境中运行，尚未从内置硬盘独立启动。",
            NextStepAdvice: "请先关机并拔掉救援 U 盘与外置备份硬盘，再单独按下开机键确认电脑能否独立启动。");
    }

    private static PostRestoreStatusCard BuildDriveLetterCard(string actualDrive, string expectedDrive, bool matched)
    {
        if (matched)
        {
            return new PostRestoreStatusCard(
                Title: "2. 系统盘符位置",
                BadgeText: $"[✓] 盘符正常（{actualDrive}）",
                Severity: PostRestoreCardSeverity.Healthy,
                SummaryText: $"当前 Windows 运行在预期的 {actualDrive} 盘，与备份时的系统盘符一致。",
                NextStepAdvice: "桌面快捷方式与已安装的常用软件路径均可正常使用。");
        }

        return new PostRestoreStatusCard(
            Title: "2. 系统盘符位置",
            BadgeText: $"[✕] 盘符与预期不一致（当前 {actualDrive}）",
            Severity: PostRestoreCardSeverity.ActionNeeded,
            SummaryText: $"当前 Windows 运行在 {actualDrive} 盘，而备份记录的原系统盘符为 {expectedDrive} 盘。",
            NextStepAdvice: "若您刚换了新硬盘且旧系统盘仍插在机箱内，请先关机并物理断开旧系统盘后再重新开机核对。");
    }

    private static PostRestoreStatusCard BuildWinReCard(WinReProvisioningState state) =>
        state switch
        {
            WinReProvisioningState.Configured => new PostRestoreStatusCard(
                Title: "3. Windows 自带的恢复功能",
                BadgeText: "[✓] 已配置并启用",
                Severity: PostRestoreCardSeverity.Healthy,
                SummaryText: "系统自带的故障修复环境已就绪，需要时可从 Windows 高级启动菜单进入。",
                NextStepAdvice: "无需额外操作；平时仍建议同时保留好您的救援 U 盘作为双重保障。"),

            WinReProvisioningState.PendingEnable => new PostRestoreStatusCard(
                Title: "3. Windows 自带的恢复功能",
                BadgeText: "[!] 待启用（文件已就位）",
                Severity: PostRestoreCardSeverity.Attention,
                SummaryText: "恢复文件已在硬盘上准备完毕，仅需在首次进入 Windows 后完成最后一步启用登记。",
                NextStepAdvice: "请点击下方“立即启用恢复功能”按钮完成启用（需要管理员权限）。"),

            WinReProvisioningState.Missing => new PostRestoreStatusCard(
                Title: "3. Windows 自带的恢复功能",
                BadgeText: "[!] 本次恢复未包含",
                Severity: PostRestoreCardSeverity.Attention,
                SummaryText: "源备份中未包含独立的系统自带恢复环境，这不影响当前 Windows 日常办公和软件运行。",
                NextStepAdvice: "请妥善保管您制作的 SysBack 救援 U 盘，日后系统出现问题时可直接用救援 U 盘修复或恢复。"),

            _ => new PostRestoreStatusCard(
                Title: "3. Windows 自带的恢复功能",
                BadgeText: "[✕] 启用未成功",
                Severity: PostRestoreCardSeverity.ActionNeeded,
                SummaryText: "系统自带恢复功能的登记信息未能自动启用，但不影响 Windows 日常使用。",
                NextStepAdvice: "您可以点击下方“立即启用恢复功能”重试；平时也可直接使用 SysBack 救援 U 盘启动恢复。")
        };

    private static PostRestoreStatusCard BuildBitLockerCard(BitLockerState state, bool sourceWasEncrypted)
    {
        if (state is BitLockerState.Unlocked or BitLockerState.Locked)
        {
            return new PostRestoreStatusCard(
                Title: "4. 硬盘加密（BitLocker）状态",
                BadgeText: "[✓] 硬盘加密已开启",
                Severity: PostRestoreCardSeverity.Healthy,
                SummaryText: "当前系统分区已开启 BitLocker 硬盘加密保护。",
                NextStepAdvice: "请确认最新的 48 位 BitLocker 恢复密钥已抄写在纸上或保存在手机里（可访问 https://aka.ms/myrecoverykey 核对）。");
        }

        if (state == BitLockerState.NotEncrypted)
        {
            string summary = sourceWasEncrypted
                ? "备份前原电脑曾开启硬盘加密；恢复后的系统分区当前处于未加密的普通明文状态。"
                : "当前系统分区未开启硬盘加密（处于普通明文状态）。";

            return new PostRestoreStatusCard(
                Title: "4. 硬盘加密（BitLocker）状态",
                BadgeText: sourceWasEncrypted ? "[!] 当前未加密（可按需重新开启）" : "[✓] 未开启加密",
                Severity: sourceWasEncrypted ? PostRestoreCardSeverity.Attention : PostRestoreCardSeverity.Healthy,
                SummaryText: summary,
                NextStepAdvice: "如果您需要笔记本防丢失数据保护，可前往“Windows 设置 → 隐私和安全性 → 设备加密 / BitLocker”重新开启加密，并务必另存新生成的 48 位恢复密钥。");
        }

        return new PostRestoreStatusCard(
            Title: "4. 硬盘加密（BitLocker）状态",
            BadgeText: "[!] 需管理员权限查看详细加密状态",
            Severity: PostRestoreCardSeverity.Attention,
            SummaryText: "普通权限下暂未读取到完整的硬盘加密保护状态（恢复后的分区默认以未加密状态写入）。",
            NextStepAdvice: "您可在“Windows 设置 → 隐私和安全性 → 设备加密 / BitLocker”中查看并按需重新开启硬盘加密，开启后请保存好新的 48 位恢复密钥。");
    }

    private static string? NormalizeDriveLetter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        char c = char.ToUpperInvariant(trimmed[0]);
        return c is >= 'A' and <= 'Z' ? $"{c}:" : null;
    }
}
