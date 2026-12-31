using System.Globalization;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;

namespace SysBack.Core.Text;

/// <summary>
/// 三段式错误提示模型（发生了什么、硬盘有没有被改动、现在该做什么 + 可点击下一步）。
/// </summary>
public sealed record UserErrorMessage
{
    public required SysBackErrorId ErrorId { get; init; }

    public required string Title { get; init; }

    public required string WhatHappened { get; init; }

    public required string DiskModificationStatus { get; init; }

    public required string WhatToDoNext { get; init; }

    public required string PrimaryActionText { get; init; }

    public required string CancelOrReturnActionText { get; init; }

    /// <summary>仅展示在默认折叠的“详细信息”面板中的技术诊断摘要。</summary>
    public required string TechnicalSummary { get; init; }
}

/// <summary>
/// 全部 14 个 <see cref="SysBackErrorId"/> 的分场景精简简体中文文案目录（docs/ux/error-catalog.md）。
/// 针对“制作救援 U 盘”、“系统备份”、“系统恢复/启动修复”分别给出直白人话短句，杜绝文不对题。
/// </summary>
public static class ErrorMessageCatalog
{
    private const string DiskUntouchedText = "[✓ 未改动] 您的所有硬盘和原有文件均未受任何改动，保持原样。";

    public static UserErrorMessage Format(
        SysBackError error,
        OperationKind taskKind,
        bool wasWriteStarted,
        string? targetDeviceDisplayName = null,
        string? affectedRangeText = null,
        string? spaceBudgetText = null)
    {
        ArgumentNullException.ThrowIfNull(error);

        string deviceLabel = string.IsNullOrWhiteSpace(targetDeviceDisplayName) ? "所选目标设备" : targetDeviceDisplayName.Trim();
        string rangeLabel = string.IsNullOrWhiteSpace(affectedRangeText) ? "计划写入的分区范围" : affectedRangeText.Trim();
        string dynamicDiskStatus = wasWriteStarted
            ? $"[!] 已开始写入：{deviceLabel} 上的 {rangeLabel} 可能已被清空或改写；受保护的备份盘与救援盘未受影响。"
            : DiskUntouchedText;

        string technicalSummary = BuildTechnicalSummary(error, taskKind);
        string? cleanAdvice = SanitizePlainUiAdvice(error.Advice);

        return error.Id switch
        {
            SysBackErrorId.DeviceIdentityChanged => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "连接的硬盘或 U 盘发生了变化，已暂停",
                WhatHappened = cleanAdvice ?? "确认后电脑上的存储设备发生了插拔或变化，程序已自动暂停以防写错设备。",
                DiskModificationStatus = dynamicDiskStatus,
                WhatToDoNext = "请检查数据线连接稳固后点击“重新扫描”，重新点选目标设备。",
                PrimaryActionText = "重新扫描(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.SourceConflict => taskKind == OperationKind.UsbMedia
                ? new UserErrorMessage
                {
                    ErrorId = error.Id,
                    Title = "不能清空这只设备，里面存有备份或运行中的程序",
                    WhatHappened = "所选设备存有系统备份文件或当前正在运行的软件，程序已自动拦截保护。",
                    DiskModificationStatus = DiskUntouchedText,
                    WhatToDoNext = "请拔下备份移动硬盘（并确保软件放在电脑桌面运行），换选一只空闲 U 盘。",
                    PrimaryActionText = "返回重选(&B)",
                    CancelOrReturnActionText = "取消(&C)",
                    TechnicalSummary = technicalSummary,
                }
                : new UserErrorMessage
                {
                    ErrorId = error.Id,
                    Title = "不能选这个位置，里面存有正在使用的系统或备份",
                    WhatHappened = "所选位置与正在备份的系统盘或存放备份的硬盘相冲突，程序已自动拦截保护。",
                    DiskModificationStatus = DiskUntouchedText,
                    WhatToDoNext = "请返回改选另一块独立的移动硬盘或分区。",
                    PrimaryActionText = "返回重选(&B)",
                    CancelOrReturnActionText = "取消(&C)",
                    TechnicalSummary = technicalSummary,
                },

            SysBackErrorId.BootDiskConflict => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "不能清空或覆盖当前正在使用的启动盘",
                WhatHappened = "所选设备正是当前系统或救援环境正在运行的启动盘（或无法唯一确认启动盘位置）。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请换选需要恢复的目标硬盘（或另一只空闲 U 盘）；若插了多只救援盘请拔掉多余设备后重启。",
                PrimaryActionText = "返回重选(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.VolumeInUse => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = taskKind == OperationKind.BackupOffline && !string.IsNullOrWhiteSpace(cleanAdvice)
                    ? "当前无法直接读取系统分区执行离线备份"
                    : "目标磁盘正在被占用，或尚未完成解锁",
                WhatHappened = !string.IsNullOrWhiteSpace(cleanAdvice)
                    ? cleanAdvice
                    : "目标分区正被其他窗口打开、处于写保护，或含有未解锁/未勾选确认的加密分区。",
                DiskModificationStatus = dynamicDiskStatus,
                WhatToDoNext = taskKind == OperationKind.BackupOffline && !string.IsNullOrWhiteSpace(cleanAdvice)
                    ? "请按上方原因提示处理后重新点击检查；如有需要也可拔下 U 盘先正常进一次 Windows 选择“重启”再进入救援 U 盘。"
                    : "请关闭访问该盘的窗口、关闭写保护，或先完成加密解锁与勾选确认后再试。",
                PrimaryActionText = "重新检查(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.InsufficientSpace => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "所选位置的可用空间不够",
                WhatHappened = string.IsNullOrWhiteSpace(spaceBudgetText)
                    ? "当前所选位置的剩余容量小于本次操作所需的最小安全空间。"
                    : $"当前可用空间不足（{spaceBudgetText.Trim()}）。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = taskKind == OperationKind.UsbMedia
                    ? "请更换一只容量 8 GB 以上的空闲 U 盘后再试。"
                    : "请清理目标盘上的无关大文件，或更换容量更大的硬盘后再试。",
                PrimaryActionText = "返回更换位置(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.BackupInvalid => FormatBackupInvalidByTask(error, taskKind, wasWriteStarted, dynamicDiskStatus, cleanAdvice, technicalSummary),

            SysBackErrorId.VersionUnsupported => FormatVersionUnsupportedByTask(error, taskKind, cleanAdvice, technicalSummary),

            SysBackErrorId.UnsupportedFile => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "发现暂不支持的单文件加密或特殊磁盘",
                WhatHappened = "检测到开启了“Windows 单文件加密”的文件、网络共享路径，或跨盘合并卷/虚拟磁盘。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请先在文件属性中取消单文件加密（或移出系统盘），并改选普通本地硬盘后重检。",
                PrimaryActionText = "处理后重检(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.VssFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "无法在系统运行中创建备份快照",
                WhatHappened = "Windows 系统快照服务当前繁忙或异常；为防备份出错，程序已安全停止。",
                DiskModificationStatus = "[✓ 未改动] 您的系统盘未受改动，临时文件已自动清理。",
                WhatToDoNext = "请先重启电脑后再试；若仍出现此提示，请制作救援 U 盘，重启进“更多工具”执行离线备份。",
                PrimaryActionText = "去制作救援 U 盘(&M)",
                CancelOrReturnActionText = "关闭(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.WimFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "读写系统备份文件时出错",
                WhatHappened = "打包或展开系统文件时出现读写中断（常见于移动硬盘接口松动、供电不足或磁盘坏块）。",
                DiskModificationStatus = taskKind is OperationKind.BackupOnline or OperationKind.BackupOffline || !wasWriteStarted
                    ? "[✓ 未改动] 系统盘未受改动，未完成的临时文件已自动清理。"
                    : $"[!] 目标硬盘（{deviceLabel}）上的 {rangeLabel} 已被部分改写，暂时不能正常开机；备份盘与保留分区完好无损。",
                WhatToDoNext = "请将移动硬盘插到电脑主板后置 USB 接口（不要用松动的集线器），重新检查后再试。",
                PrimaryActionText = "返回重新检查(&R)",
                CancelOrReturnActionText = "返回首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.DriveLetterFixFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "系统文件已写入，但盘符记录尚未修正成功",
                WhatHappened = "更新目标系统的盘符位置记录时遇到异常，直接开机可能出现盘符错乱或进不去桌面。",
                DiskModificationStatus = $"[!] 目标硬盘（{deviceLabel}）已写入系统文件，但盘符与启动配置未完成；备份盘与保留分区未改动。",
                WhatToDoNext = "请先不要拔盘开机，点击“进入启动修复”对刚恢复的系统重新执行一次修复。",
                PrimaryActionText = "进入启动修复(&F)",
                CancelOrReturnActionText = "返回救援首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.RepartitionRequired => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "这块硬盘无法使用“只恢复 Windows”",
                WhatHappened = "目标硬盘为旧版分区格式、缺少可用启动分区，或要覆盖的系统分区已加密且未解锁。",
                DiskModificationStatus = "[✓ 未改动] 程序没有自动切换模式，所有硬盘和原有文件均保持原样。",
                WhatToDoNext = "若目标分区已加密请先返回解锁；若整盘资料已另行备份，可返回手动改选“清空整块硬盘并恢复”。",
                PrimaryActionText = "返回解锁或重选(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.BootRepairRequired => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = wasWriteStarted ? "系统文件已写入，但开机启动配置还需修复" : "无法自动确定要使用的启动分区",
                WhatHappened = wasWriteStarted
                    ? "核对目标启动分区时未通过检查，目前直接开机可能无法进入 Windows。"
                    : "目标硬盘存在多个启动分区或原启动分区异常，程序不会盲目猜测。",
                DiskModificationStatus = wasWriteStarted
                    ? $"[!] 目标硬盘（{deviceLabel}）的系统分区已写入，启动分区可能已部分更新；保留分区与备份盘未改动。"
                    : DiskUntouchedText,
                WhatToDoNext = wasWriteStarted
                    ? "请点击“运行启动修复”重试；若原启动分区已损坏，建议确认资料已备份后改用“清空整块硬盘并恢复”。"
                    : "请返回明确选择对应的启动分区，或在备份好整盘资料后改用“清空整块硬盘并恢复”。",
                PrimaryActionText = wasWriteStarted ? "运行启动修复(&F)" : "返回指定分区(&B)",
                CancelOrReturnActionText = "返回救援首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.Canceled => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "操作已取消",
                WhatHappened = "已按您的要求在安全边界停止当前操作。",
                DiskModificationStatus = taskKind is OperationKind.BackupOnline or OperationKind.BackupOffline || !wasWriteStarted
                    ? "[✓ 未改动] 所有硬盘和原有文件均未受改动，临时文件已清理。"
                    : $"[!] 取消前写盘已开始，{deviceLabel} 上的 {rangeLabel} 已被清空或部分改写；备份盘与救援盘未受影响。",
                WhatToDoNext = wasWriteStarted && taskKind is not (OperationKind.BackupOnline or OperationKind.BackupOffline)
                    ? "下次正常使用该目标硬盘或 U 盘前，请重新运行恢复或重新格式化该 U 盘。"
                    : "您可以随时重新开始操作或返回首页。",
                PrimaryActionText = "返回首页(&H)",
                CancelOrReturnActionText = "返回首页(&H)",
                TechnicalSummary = technicalSummary,
            },

            _ => throw new ArgumentOutOfRangeException(nameof(error), error.Id, "Unhandled SysBackErrorId."),
        };
    }

    private static UserErrorMessage FormatVersionUnsupportedByTask(
        SysBackError error,
        OperationKind taskKind,
        string? cleanAdvice,
        string technicalSummary)
    {
        if (taskKind == OperationKind.UsbMedia)
        {
            bool isUsbCapacityIssue = !string.IsNullOrWhiteSpace(error.Detail) &&
                                      (error.Detail.Contains("2 TiB", StringComparison.OrdinalIgnoreCase) ||
                                       error.Detail.Contains("FAT32", StringComparison.OrdinalIgnoreCase) ||
                                       error.Detail.Contains("MBR", StringComparison.OrdinalIgnoreCase));

            return new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = isUsbCapacityIssue ? "所选 U 盘容量或分区规格超出支持范围" : "本机微软启动工具尚未准备就绪",
                WhatHappened = isUsbCapacityIssue
                    ? "所选设备容量超出了救援 U 盘启动分区的规格上限（建议使用 8 GB～128 GB 的普通 U 盘）。"
                    : "本机尚未安装完整配套版本的微软启动工具组件，暂时无法直接生成救援启动文件。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = cleanAdvice ?? (isUsbCapacityIssue
                    ? "请换选一只 8 GB～128 GB 的空闲 U 盘后重试。"
                    : "请返回第 1 步勾选同意后自动下载安装配套启动工具，或导入另一台电脑已生成的救援文件目录。"),
                PrimaryActionText = "返回重新准备(&R)",
                CancelOrReturnActionText = "返回首页(&C)",
                TechnicalSummary = technicalSummary,
            };
        }

        if (taskKind is OperationKind.BackupOnline or OperationKind.BackupOffline)
        {
            return new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "当前电脑系统或启动方式暂不支持备份",
                WhatHappened = "本工具仅支持采用新版 UEFI 方式启动的 64 位 Windows 10 / 11 系统。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请在符合条件的 64 位 Windows 10 / 11 电脑上使用本工具。",
                PrimaryActionText = "返回(&G)",
                CancelOrReturnActionText = "返回(&C)",
                TechnicalSummary = technicalSummary,
            };
        }

        return new UserErrorMessage
        {
            ErrorId = error.Id,
            Title = "备份版本过新，或当前启动方式不支持",
            WhatHappened = "这份备份由更新版本的软件创建，或当前电脑未以新版 UEFI 方式启动救援 U 盘。",
            DiskModificationStatus = DiskUntouchedText,
            WhatToDoNext = "请使用配套新版的救援 U 盘，或在开机启动菜单选择带“UEFI”字样的启动项重进。",
            PrimaryActionText = "返回重选(&G)",
            CancelOrReturnActionText = "返回(&C)",
            TechnicalSummary = technicalSummary,
        };
    }

    private static UserErrorMessage FormatBackupInvalidByTask(
        SysBackError error,
        OperationKind taskKind,
        bool wasWriteStarted,
        string dynamicDiskStatus,
        string? cleanAdvice,
        string technicalSummary)
    {
        if (taskKind == OperationKind.UsbMedia)
        {
            if (!wasWriteStarted)
            {
                return new UserErrorMessage
                {
                    ErrorId = error.Id,
                    Title = "下载或准备救援启动文件未成功",
                    WhatHappened = cleanAdvice ?? "网络下载中断、安装包未通过微软官方签名核对，或导入目录的 64 位校验码不匹配。",
                    DiskModificationStatus = DiskUntouchedText,
                    WhatToDoNext = "请检查网络连接并确认系统盘留有 5 GB 以上空间后重试；离线电脑可改用导入已有目录。",
                    PrimaryActionText = "返回重新准备(&R)",
                    CancelOrReturnActionText = "返回首页(&C)",
                    TechnicalSummary = technicalSummary,
                };
            }

            return new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "救援 U 盘写入或读回核对未通过",
                WhatHappened = "写入后重新打开 U 盘核对文件时发现内容不一致（常见于 USB 接口松动或 U 盘闪存异常）。",
                DiskModificationStatus = dynamicDiskStatus,
                WhatToDoNext = "该 U 盘当前不可用于救机。请换插主板后置 USB 接口，或换一只完好的 U 盘重做。",
                PrimaryActionText = "换盘重做(&R)",
                CancelOrReturnActionText = "返回首页(&C)",
                TechnicalSummary = technicalSummary,
            };
        }

        return new UserErrorMessage
        {
            ErrorId = error.Id,
            Title = "这份系统备份不完整或已损坏",
            WhatHappened = "核对备份文件时发现文件缺失或内容损坏，已在写盘前安全停止。",
            DiskModificationStatus = DiskUntouchedText,
            WhatToDoNext = "请改选另一份完好的备份，或将移动硬盘换插到电脑主板后置 USB 接口后重检。",
            PrimaryActionText = "重选其他备份(&B)",
            CancelOrReturnActionText = "取消(&C)",
            TechnicalSummary = technicalSummary,
        };
    }

    private static string? SanitizePlainUiAdvice(string? advice)
    {
        if (string.IsNullOrWhiteSpace(advice))
        {
            return null;
        }

        string text = advice.Trim();
        if (UiTerminologyCatalog.FindForbiddenMainUiTerms(text).Count == 0)
        {
            return text;
        }

        text = text
            .Replace("Windows 文件加密（EFS）", "Windows 单文件加密", StringComparison.OrdinalIgnoreCase)
            .Replace("（EFS）", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(EFS)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("WinRE", UiTerminologyCatalog.PartitionWinReDisplayName, StringComparison.OrdinalIgnoreCase)
            .Replace("WinPE", "救援环境", StringComparison.OrdinalIgnoreCase)
            .Replace("WIMGAPI", "系统映像组件", StringComparison.OrdinalIgnoreCase)
            .Replace("WIM", "系统备份文件", StringComparison.OrdinalIgnoreCase)
            .Replace("LZX", "高压缩", StringComparison.OrdinalIgnoreCase)
            .Replace("bcdboot", "启动修复工具", StringComparison.OrdinalIgnoreCase)
            .Replace("BCD", "启动配置", StringComparison.OrdinalIgnoreCase)
            .Replace("ESP", UiTerminologyCatalog.PartitionBootDisplayName, StringComparison.OrdinalIgnoreCase)
            .Replace("GPT", "新版分区表", StringComparison.OrdinalIgnoreCase)
            .Replace("MBR", "旧版分区表", StringComparison.OrdinalIgnoreCase)
            .Replace("SHA-256", "完整性校验值", StringComparison.OrdinalIgnoreCase)
            .Replace("VSS", "系统快照", StringComparison.OrdinalIgnoreCase)
            .Replace("ADK", "微软启动工具", StringComparison.OrdinalIgnoreCase)
            .Replace("EFS", "Windows 单文件加密", StringComparison.OrdinalIgnoreCase)
            .Replace("GUID", "唯一标识", StringComparison.OrdinalIgnoreCase)
            .Replace("MountedDevices", "系统盘符记录", StringComparison.OrdinalIgnoreCase)
            .Replace("drvload", "驱动加载工具", StringComparison.OrdinalIgnoreCase)
            .Replace("PE", "救援环境", StringComparison.OrdinalIgnoreCase);

        foreach (string remaining in UiTerminologyCatalog.FindForbiddenMainUiTerms(text))
        {
            text = text.Replace(remaining, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        }

        return string.IsNullOrWhiteSpace(text) || UiTerminologyCatalog.FindForbiddenMainUiTerms(text).Count > 0
            ? null
            : text;
    }

    private static string BuildTechnicalSummary(SysBackError error, OperationKind taskKind)
    {
        string nativePart = error.NativeErrorCode is int code
            ? $"NativeCode={code} (0x{unchecked((uint)code):X8})"
            : "NativeCode=none";
        string detailPart = string.IsNullOrWhiteSpace(error.Detail)
            ? string.Empty
            : $"\nDetail={DiagnosticRedactor.Redact(error.Detail)}";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"ErrorId={error.Id} | Task={taskKind} | Phase={error.Phase} | {nativePart}{detailPart}");
    }
}
