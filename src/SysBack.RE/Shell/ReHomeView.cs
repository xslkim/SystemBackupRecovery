using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// R0 WinPE 极简图标化救援中心首页（对照设计稿 12-re-home.jpg 重构；PLAN.md §1.5、§5.1；TASKS.md T31）。
/// 主画面仅展示保护状态胶囊、三张大图标按钮磁贴与精简底栏图标按钮；详细说明通过鼠标悬停与键盘聚焦浮层展示。
/// </summary>
public sealed class ReHomeView : UserControl
{
    public ReHomeView(WinPeStartupReport startupReport)
    {
        ArgumentNullException.ThrowIfNull(startupReport);

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = UiTheme.CanvasBack;
        Padding = new Padding(28, 22, 28, 18);
        UiLayoutHelper.AttachAutoScrollReflow(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 4
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Header
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Status Pills
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 3 Big Icon Tiles
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Minimal Bottom Bar

        // 1. Slim Hero Header
        var heroHeader = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 12)
        };
        heroHeader.Controls.Add(new FeatureIconBadge(FeatureIconKind.SafeInspect, size: 42)
        {
            Margin = new Padding(0, 0, 12, 0)
        });
        heroHeader.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.45f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "系统救援中心",
            Margin = new Padding(0, 6, 0, 0)
        });

        // 2. Status Pills Row
        var statusStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 14)
        };

        string bootPillText = !startupReport.CanExecuteRecoveryWrites
            ? "! 只读诊断模式"
            : startupReport.BootSource.Kind == Core.Planning.BootSourceKind.DetachedAfterRamdiskBoot
                ? "✓ 内存救援运行中 · U 盘已拔出"
                : "✓ 救援启动盘已锁定保护";

        statusStrip.Controls.Add(new StatusPillControl(
            bootPillText,
            startupReport.CanExecuteRecoveryWrites ? StatusPillTone.Safe : StatusPillTone.Warning,
            startupReport.ProtectedBootSourceSummary)
        {
            Margin = new Padding(0, 0, 8, 4)
        });

        if (!startupReport.CanExecuteRecoveryWrites && !string.IsNullOrWhiteSpace(startupReport.WriteDisabledUserReason))
        {
            statusStrip.Controls.Add(new StatusPillControl(
                "[!] 已禁用写盘恢复（悬停查看原因）",
                StatusPillTone.Warning,
                startupReport.WriteDisabledUserReason)
            {
                Margin = new Padding(0, 0, 0, 4)
            });
        }

        // 3. Three Symmetrical Large Icon-Button Tiles (Design 12-re-home.jpg)
        var tilesGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 16)
        };
        tilesGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        tilesGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        tilesGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        tilesGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var backupTile = new IconActionTileButton(
            FeatureIconKind.OfflineBackup,
            $"{UiTerminologyCatalog.ReHomeEntryBackup}(&1)",
            startupReport.CanExecuteRecoveryWrites
                ? "纯净离线备份：系统未运行时全速打包本机 Windows（无后台占用与杀软干扰），支持保存到移动硬盘、本机其他硬盘或同盘其他分区；启动后拔出 U 盘也不受影响。"
                : startupReport.WriteDisabledUserReason ?? "当前启动方式不支持写盘操作。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 6, 12, 6),
            IsRecommended = startupReport.CanExecuteRecoveryWrites,
            BadgeText = startupReport.CanExecuteRecoveryWrites ? "纯净离线" : string.Empty,
            BadgeTone = StatusPillTone.Brand,
            Enabled = startupReport.CanExecuteRecoveryWrites,
            TabIndex = 0
        };

        var restoreTile = new IconActionTileButton(
            FeatureIconKind.ShieldCheck,
            $"{UiTerminologyCatalog.ReHomeEntryRestore}(&2)",
            startupReport.CanExecuteRecoveryWrites
                ? "把之前保存的系统备份还原回电脑硬盘，支持只恢复 Windows（保留资料分区）或清空整盘重建。"
                : startupReport.WriteDisabledUserReason ?? "当前启动方式不支持写盘恢复。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(6, 6, 6, 6),
            Enabled = startupReport.CanExecuteRecoveryWrites,
            TabIndex = 1
        };

        var moreToolsTile = new IconActionTileButton(
            FeatureIconKind.Toolbox,
            $"{UiTerminologyCatalog.ReHomeEntryMoreTools}(&3)",
            "先检查不改动硬盘（只读恢复检测）、独立修复开机启动、浏览与管理文件、解锁加密盘、加载驱动与脱敏诊断。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(12, 6, 0, 6),
            IsRecommended = !startupReport.CanExecuteRecoveryWrites,
            TabIndex = 2
        };

        BackupEntryButton = backupTile;
        RestoreEntryButton = restoreTile;
        MoreToolsEntryButton = moreToolsTile;

        tilesGrid.Controls.Add(backupTile, 0, 0);
        tilesGrid.Controls.Add(restoreTile, 1, 0);
        tilesGrid.Controls.Add(moreToolsTile, 2, 0);

        // 4. Bottom Action Bar
        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 4,
            RowCount = 1,
            Margin = Padding.Empty
        };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        RebootButton = CreateFooterButton("↻ 重启电脑(&R)", "安全卸载临时挂载并重启电脑。", tabIndex: 3);
        FontScaleToggleButton = CreateFooterButton("🔍 放大字号(&Z)", "在高分辨率屏幕上切换大字号/标准字号。", tabIndex: 4);
        ShutdownButton = CreateFooterButton("⏻ 关闭电脑(&S)", "安全卸载临时挂载并关闭电脑。", tabIndex: 5);

        bottomBar.Controls.Add(RebootButton, 0, 0);
        bottomBar.Controls.Add(FontScaleToggleButton, 1, 0);
        bottomBar.Controls.Add(new Panel { Width = 1, Height = 1, BackColor = Color.Transparent }, 2, 0);
        bottomBar.Controls.Add(ShutdownButton, 3, 0);

        root.Controls.Add(heroHeader, 0, 0);
        root.Controls.Add(statusStrip, 0, 1);
        root.Controls.Add(tilesGrid, 0, 2);
        root.Controls.Add(bottomBar, 0, 3);

        Controls.Add(root);
    }

    public Button BackupEntryButton { get; }

    public Button RestoreEntryButton { get; }

    public Button MoreToolsEntryButton { get; }

    public Button RebootButton { get; }

    public Button FontScaleToggleButton { get; }

    public Button ShutdownButton { get; }

    private static Button CreateFooterButton(string text, string tooltip, int tabIndex)
    {
        var btn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(108, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = text,
            TabIndex = tabIndex,
        };
        HoverHelp.Bind(btn, tooltip, includeChildren: false);
        return btn;
    }
}
