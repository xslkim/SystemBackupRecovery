using System.Text.RegularExpressions;

namespace SysBack.Core.Text;

/// <summary>
/// 面向初级用户的日常简体中文主界面文案基线与禁用专业缩写检查器（PLAN.md §1.5、TASKS.md T15）。
/// </summary>
public static partial class UiTerminologyCatalog
{
    public const string AppHomeEntryBackup = "备份这台电脑";
    public const string AppHomeEntryMedia = "制作救援 U 盘";
    public const string AppHomeEntryManage = "查看我的备份";

    public const string AppStatusNoBackupNoMedia = "还没有备份这台电脑，也没有准备救援 U 盘";
    public const string AppStatusHasBackupNoMedia = "已有系统备份，还没有制作救援 U 盘";
    public const string AppStatusMediaUnverified = "救援 U 盘尚未验证";

    public const string ReHomeEntryBackup = "备份这台电脑";
    public const string ReHomeEntryRestore = "恢复这台电脑";
    public const string ReHomeEntryDryRun = "先检查，不改动硬盘";
    public const string ReHomeEntryMoreTools = "更多工具";

    public const string ModeADisplayName = "只恢复 Windows（保留其他分区）";
    public const string ModeBDisplayName = "清空整块硬盘并恢复";

    public const string PartitionBootDisplayName = "启动分区";
    public const string PartitionWinReDisplayName = "Windows 自带的恢复功能";
    public const string PartitionMsrDisplayName = "系统保留小分区";
    public const string PartitionWindowsDisplayName = "Windows 系统分区";

    public const string ImpactClearedLabel = "[✕ 将被清空]";
    public const string ImpactUpdatedLabel = "[↻ 将被更新]";
    public const string ImpactPreservedLabel = "[✓ 保持不变]";
    public const string ImpactUninspectableLabel = "[? 无法查看内容]";

    public const string ModeAConfirmCheckboxText = "我知道这台电脑的 Windows 分区会被覆盖(&K)";
    public const string ModeBConfirmCheckboxText = "我知道目标硬盘上的所有分区和全部数据都会被永久删除(&K)";

    public const string RestoreWriteCompletedPendingFirstBootTitle = "恢复写入完成，待首次启动确认";
    public const string DryRunCompletedTitle = "演练检查已完成（未对任何硬盘做改动）";
    public const string ProgressIndeterminateText = "正在处理文件，仍在进行中…";
    public const string PowerDoNotInterruptWarning = "正在读写磁盘，请勿断电、关机或拔下硬盘与 U 盘（笔记本请接好电源）。";
    public const string JournalDegradedBanner = "当前无可写日志盘，本次记录暂存在内存与屏幕中（关闭前请先查看）。";

    public static IReadOnlyList<string> ForbiddenMainUiTerms { get; } =
    [
        "ESP",
        "WinRE",
        "GPT",
        "MBR",
        "VSS",
        "WIM",
        "WIMGAPI",
        "LZX",
        "SHA-256",
        "BCD",
        "bcdboot",
        "ADK",
        "WinPE",
        "PE",
        "GUID",
        "EFS",
        "MountedDevices",
        "drvload",
    ];

    [GeneratedRegex(
        @"(?<![A-Za-z0-9-])(ESP|WinRE|GPT|MBR|VSS|WIMGAPI|WIM|LZX|SHA-256|bcdboot|BCD|ADK|WinPE|PE|GUID|EFS|MountedDevices|drvload)(?![A-Za-z0-9-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenTermRegex();

    public static IReadOnlyList<string> FindForbiddenMainUiTerms(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return ForbiddenTermRegex()
            .Matches(text)
            .Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> GetAllMainUiStrings() =>
    [
        AppHomeEntryBackup,
        AppHomeEntryMedia,
        AppHomeEntryManage,
        AppStatusNoBackupNoMedia,
        AppStatusHasBackupNoMedia,
        AppStatusMediaUnverified,
        ReHomeEntryBackup,
        ReHomeEntryRestore,
        ReHomeEntryDryRun,
        ReHomeEntryMoreTools,
        ModeADisplayName,
        ModeBDisplayName,
        PartitionBootDisplayName,
        PartitionWinReDisplayName,
        PartitionMsrDisplayName,
        PartitionWindowsDisplayName,
        ImpactClearedLabel,
        ImpactUpdatedLabel,
        ImpactPreservedLabel,
        ImpactUninspectableLabel,
        ModeAConfirmCheckboxText,
        ModeBConfirmCheckboxText,
        RestoreWriteCompletedPendingFirstBootTitle,
        DryRunCompletedTitle,
        ProgressIndeterminateText,
        PowerDoNotInterruptWarning,
        JournalDegradedBanner,
    ];
}
