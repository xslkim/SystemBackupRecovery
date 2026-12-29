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
/// 全部 14 个 <see cref="SysBackErrorId"/> 的标准三段式简体中文文案目录（docs/ux/error-catalog.md）。
/// </summary>
public static class ErrorMessageCatalog
{
    private const string DiskUntouchedText = "[✓ 未改动] 您的所有硬盘和原有文件均未受到任何改动，保持原样。";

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
            ? $"[!] 已开始写入：目标设备（{deviceLabel}）上的 {rangeLabel} 可能已被清空或部分改写；受保护的备份盘与救援启动盘未被改动。"
            : DiskUntouchedText;

        string technicalSummary = BuildTechnicalSummary(error, taskKind);

        return error.Id switch
        {
            SysBackErrorId.DeviceIdentityChanged => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "连接的硬盘或 U 盘发生了变化，已暂停操作",
                WhatHappened = "在您确认操作后、正式写入前（或写入过程中），电脑上的存储设备发生了插拔、重新扫描或分区变化，或者设备缺少唯一硬件标识，无法安全锁定目标。",
                DiskModificationStatus = dynamicDiskStatus,
                WhatToDoNext = "请检查数据线与接口连接是否稳固，然后重新扫描并重新选择目标设备，确认无误后再继续。",
                PrimaryActionText = "重新扫描并重新选择(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.SourceConflict => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "不能选择这个位置，里面存有正在使用的系统或备份",
                WhatHappened = "您选择的目标位置与当前正在备份的系统分区、系统备份所在硬盘（或分区），或正在运行的程序文件相冲突。为保护您的数据，程序已拒绝此操作。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请返回上一步，改选另一块独立的硬盘或分区（恢复系统时不能清空存有备份的硬盘或分区；备份系统时请保存到系统分区以外的其他硬盘）。",
                PrimaryActionText = "返回重新选择位置(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.BootDiskConflict => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "不能清空或覆盖当前正在使用的启动盘",
                WhatHappened = "您选中的设备正是当前正在运行救援环境（或当前系统启动所依赖）的硬盘或 U 盘，或者当前无法唯一确认救援启动盘的位置。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请换选电脑里需要恢复的目标硬盘（或另一块空闲 U 盘）。如果启动救援环境时连接了多个相同的启动盘，请拔掉多余设备后重新启动救援环境。",
                PrimaryActionText = "返回重新选择设备(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.VolumeInUse => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "目标硬盘或分区正在被占用，或尚未完成解锁确认",
                WhatHappened = "目标分区当前正被其他程序打开、处于写保护或离线状态，或者存在尚未解锁/尚未勾选确认删除的加密分区，无法安全执行操作。",
                DiskModificationStatus = dynamicDiskStatus,
                WhatToDoNext = "请关闭正在访问该磁盘的窗口；若该盘开启了加密锁或写保护开关，请先完成解锁、关闭写保护或确认分区处理方式后再重试。",
                PrimaryActionText = "重新检查并重试(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.InsufficientSpace => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "所选硬盘或分区的可用空间不够",
                WhatHappened = string.IsNullOrWhiteSpace(spaceBudgetText)
                    ? "当前所选位置的可用容量小于本次操作所需的最小安全空间。"
                    : $"当前所选位置的可用容量小于本次操作所需的最小安全空间（{spaceBudgetText.Trim()}）。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请清理目标盘上的无关大文件，或更换一块容量更大的移动硬盘或目标硬盘后再试。",
                PrimaryActionText = "返回更换硬盘或位置(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.BackupInvalid => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "这份系统备份不完整或已损坏，无法用于恢复",
                WhatHappened = "程序在核对备份说明文件与系统备份文件时发现数据不一致、文件缺失或内容损坏。为防止把损坏的数据写进您的电脑硬盘，操作已在写盘前停止。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请改选另一份通过完整性检查的系统备份；如果移动硬盘连接不稳定，可更换电脑后置 USB 接口或数据线后重新检查。",
                PrimaryActionText = "重新选择其他备份(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.VersionUnsupported => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "当前环境或这份备份的格式版本暂不支持",
                WhatHappened = "这份备份是由更新版本的工具创建的，或者当前目标设备与启动方式超出了本版本支持范围（例如旧式传统启动方式、32 位系统或超过分区格式上限的超大启动区）。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请使用与该备份配套或更新版本的救援 U 盘；若是电脑启动方式问题，请在开机启动菜单中选择新版 UEFI 启动项重新进入救援环境。",
                PrimaryActionText = "查看兼容要求与处理步骤(&G)",
                CancelOrReturnActionText = "返回(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.UnsupportedFile => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "发现无法直接处理的特殊文件或不支持的磁盘类型",
                WhatHappened = "检查过程中发现了受限制的内容（例如开启了 Windows 单文件加密的文件、超过 4 GB 单文件上限的启动盘文件、网络共享路径、动态磁盘、存储池或挂载的虚拟磁盘文件）。",
                DiskModificationStatus = DiskUntouchedText,
                WhatToDoNext = "请先在文件属性中取消单文件加密或移出系统盘，并将操作目标改到本地基本硬盘或移动硬盘后再点击重新检查。",
                PrimaryActionText = "处理后重新检查(&R)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.VssFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "无法在 Windows 运行期间创建系统运行中快照",
                WhatHappened = "Windows 系统内置的快照服务未能稳定就绪或报告了组件错误。为保证备份一致性，程序不会直接读取正在改动的系统盘，已停止本次在线备份。",
                DiskModificationStatus = "[✓ 未改动] 您的系统盘未受改动；本次在备份盘上创建的临时文件夹已自动清理。",
                WhatToDoNext = "您可以先重启一次电脑后再尝试备份；若仍然出现此提示，请先制作救援 U 盘，从救援 U 盘启动后进入“更多工具 → 备份这台电脑上的现有系统”完成离线备份。",
                PrimaryActionText = "去制作救援 U 盘离线备份(&M)",
                CancelOrReturnActionText = "关闭(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.WimFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "读取或写入系统备份文件时发生错误",
                WhatHappened = "在打包保存或还原展开系统文件期间，底层文件读写出现错误（常见原因包括移动硬盘接口松动供电不足、磁盘出现坏块或源文件无法读取）。",
                DiskModificationStatus = taskKind is OperationKind.BackupOnline or OperationKind.BackupOffline || !wasWriteStarted
                    ? "[✓ 未改动] 您的系统盘未受任何改动；未完成的临时备份文件已清理，不会留下损坏的半成品。"
                    : $"[!] 目标硬盘（{deviceLabel}）上的 {rangeLabel} 已被格式化并写入了部分文件，当前系统尚不完整，暂时不能正常开机；您的备份盘与其他保留资料分区未被改动。",
                WhatToDoNext = "请将移动硬盘插到电脑主板后置 USB 接口（不要使用松动的转接集线器），然后重新运行完整检查并重新执行备份或恢复。",
                PrimaryActionText = "返回重新检查设备(&R)",
                CancelOrReturnActionText = "返回首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.DriveLetterFixFailed => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "系统文件已写入，但自动修正系统盘符记录时未成功",
                WhatHappened = "Windows 系统文件已经写入目标硬盘，但在更新目标系统的盘符位置记录时遇到配置读取或写回异常。直接开机可能会出现盘符错乱或无法正常进入桌面。",
                DiskModificationStatus = $"[!] 目标硬盘（{deviceLabel}）上的 Windows 系统文件已写入，但系统盘符与启动配置尚未完成；保留资料分区与备份盘未被改动。",
                WhatToDoNext = "请不要直接拔盘开机；点击下方“进入启动修复工具”对刚恢复的系统分区重新执行一次盘符与启动修复，或重新执行一次恢复。",
                PrimaryActionText = "进入启动修复工具(&F)",
                CancelOrReturnActionText = "返回救援首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.RepartitionRequired => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "这块硬盘需要重新建立分区才能恢复系统",
                WhatHappened = "目标硬盘采用旧版分区格式、缺少可用的启动分区且没有连续空闲空间新建，或者要覆盖的目标系统分区已加密或损坏且无法解锁读取，“只恢复 Windows（保留其他分区）”无法安全执行。",
                DiskModificationStatus = "[✓ 未改动] 程序没有自动切换模式，您的所有硬盘和原有文件均未受到任何改动。",
                WhatToDoNext = "如果目标分区开启了加密，请先返回输入恢复密钥解锁；如果该硬盘可以清空，请先确认盘上其他分区的个人资料已另行备份，再返回手动改选“清空整块硬盘并恢复”。",
                PrimaryActionText = "返回重新选择恢复方式或解锁(&B)",
                CancelOrReturnActionText = "取消(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.BootRepairRequired => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "电脑启动配置需要明确指定或进一步修复",
                WhatHappened = wasWriteStarted
                    ? "Windows 系统文件已写入目标硬盘，但在更新启动分区或核对电脑开机启动文件时未通过检查，目前直接开机可能无法进入 Windows。"
                    : "目标硬盘上存在多个启动分区或原有启动分区文件系统异常，程序无法自动猜测或安全复用。",
                DiskModificationStatus = wasWriteStarted
                    ? $"[!] 目标硬盘（{deviceLabel}）上的 Windows 分区已完成写入，启动分区可能已部分更新；其他保留资料分区与备份盘未被改动。"
                    : DiskUntouchedText,
                WhatToDoNext = wasWriteStarted
                    ? "请点击“运行启动修复”重新检查并修复目标启动分区；若原有启动分区本身已损坏，建议在确认资料已备份后改用“清空整块硬盘并恢复”重建全新的启动分区。"
                    : "请明确选择与目标 Windows 对应的启动分区，或在确认备份好个人资料后改用“清空整块硬盘并恢复”。",
                PrimaryActionText = wasWriteStarted ? "运行启动修复(&F)" : "返回检查启动分区设置(&B)",
                CancelOrReturnActionText = "返回救援首页(&C)",
                TechnicalSummary = technicalSummary,
            },

            SysBackErrorId.Canceled => new UserErrorMessage
            {
                ErrorId = error.Id,
                Title = "操作已取消",
                WhatHappened = "您主动取消了当前正在进行的操作，程序已在安全边界停止。",
                DiskModificationStatus = taskKind is OperationKind.BackupOnline or OperationKind.BackupOffline || !wasWriteStarted
                    ? "[✓ 未改动] 您的硬盘和原有文件未受任何改动，本次产生的临时文件已清理。"
                    : $"[!] 由于取消时写盘已经开始，目标设备（{deviceLabel}）上的 {rangeLabel} 已被清空或部分改写，当前不能直接正常使用；备份盘与救援启动盘未被改动。",
                WhatToDoNext = wasWriteStarted && taskKind is not (OperationKind.BackupOnline or OperationKind.BackupOffline)
                    ? "在下次正常使用该目标硬盘或 U 盘前，请重新运行恢复向导或重新格式化该 U 盘。"
                    : "您可以随时重新开始操作或直接返回首页。",
                PrimaryActionText = "返回首页(&H)",
                CancelOrReturnActionText = "返回首页(&H)",
                TechnicalSummary = technicalSummary,
            },

            _ => throw new ArgumentOutOfRangeException(nameof(error), error.Id, "Unhandled SysBackErrorId."),
        };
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
