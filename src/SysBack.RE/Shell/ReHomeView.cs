using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// R0 WinPE 救援环境首页（对照文生图原型图 1 重构；PLAN.md §1.5、§5.1；TASKS.md T31）。
/// 当启动环境不满足恢复写盘前提时，醒目提示并禁用“恢复这台电脑”写盘入口，仅开放只读检查、浏览解锁与诊断功能。
/// </summary>
public sealed class ReHomeView : UserControl
{
    private readonly Label _bootSourceStatusLabel;
    private readonly ModernCardPanel _writeDisabledBannerPanel;
    private readonly Label _writeDisabledReasonLabel;

    public ReHomeView(WinPeStartupReport startupReport)
    {
        ArgumentNullException.ThrowIfNull(startupReport);

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = UiTheme.CanvasBack;
        Padding = new Padding(28, 20, 28, 16);
        UiLayoutHelper.AttachAutoScrollReflow(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 7
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 7; i++)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        // 1. Hero Header
        var heroHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 12)
        };
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heroHeader.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var brandIcon = new FeatureIconBadge(FeatureIconKind.BrandShieldDrive, size: 52)
        {
            Margin = new Padding(0, 0, 14, 0),
            Anchor = AnchorStyles.Left
        };

        var titleStack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 2,
            Anchor = AnchorStyles.Left,
            Margin = Padding.Empty
        };
        titleStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        titleStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        titleStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        titleStack.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.45f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "系统救援中心",
            Margin = new Padding(0, 0, 0, 2)
        }, 0, 0);

        titleStack.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Text = "从备份恢复电脑系统，或先做一次不改动任何硬盘数据的安全演练检查",
            Margin = Padding.Empty
        }, 0, 1);

        heroHeader.Controls.Add(brandIcon, 0, 0);
        heroHeader.Controls.Add(titleStack, 1, 0);

        // 2. Boot source status card
        var bootStatusCard = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = startupReport.CanExecuteRecoveryWrites ? UiTheme.SafeBannerBack : UiTheme.CardBack,
            BorderColor = startupReport.CanExecuteRecoveryWrites ? UiTheme.SafeBannerBorder : UiTheme.CardBorder,
            LeftAccentColor = startupReport.CanExecuteRecoveryWrites ? UiTheme.EmeraldAccent : UiTheme.BrandAccent,
            Padding = new Padding(14, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 8)
        };
        _bootSourceStatusLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = startupReport.CanExecuteRecoveryWrites ? UiTheme.SafeBannerFore : UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = startupReport.ProtectedBootSourceSummary
        };
        bootStatusCard.Controls.Add(_bootSourceStatusLabel);

        // 3. Optional write-disabled warning banner
        _writeDisabledBannerPanel = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.WarnBannerBack,
            BorderColor = UiTheme.WarnBannerBorder,
            LeftAccentColor = UiTheme.AmberAccent,
            Padding = new Padding(14, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 10),
            Visible = !startupReport.CanExecuteRecoveryWrites
        };
        _writeDisabledReasonLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            BackColor = Color.Transparent,
            Text = string.IsNullOrWhiteSpace(startupReport.WriteDisabledUserReason)
                ? string.Empty
                : $"[!] {startupReport.WriteDisabledUserReason}"
        };
        _writeDisabledBannerPanel.Controls.Add(_writeDisabledReasonLabel);

        // 4. Three Feature Cards
        var restoreBtn = new ModernButton(startupReport.CanExecuteRecoveryWrites ? ModernButtonKind.Primary : ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 38),
            Text = "开始恢复(&1)",
            TabIndex = 0,
            Enabled = startupReport.CanExecuteRecoveryWrites
        };
        var dryRunBtn = new ModernButton(startupReport.CanExecuteRecoveryWrites ? ModernButtonKind.Secondary : ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 38),
            Text = "开始演练(&2)",
            TabIndex = 1
        };
        var moreToolsBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 38),
            Text = "打开工具(&3)",
            TabIndex = 2
        };

        RestoreEntryButton = restoreBtn;
        DryRunEntryButton = dryRunBtn;
        MoreToolsEntryButton = moreToolsBtn;

        ModernCardPanel card1 = CreateFeatureCard(
            FeatureIconKind.ShieldCheck,
            UiTerminologyCatalog.ReHomeEntryRestore,
            "把之前保存的系统备份还原回电脑硬盘（支持只恢复系统或整盘重建）",
            restoreBtn,
            hasAccent: startupReport.CanExecuteRecoveryWrites);

        ModernCardPanel card2 = CreateFeatureCard(
            FeatureIconKind.SafeInspect,
            UiTerminologyCatalog.ReHomeEntryDryRun,
            "完整读取并检验备份与目标硬盘兼容性，全程绝不改写任何数据",
            dryRunBtn,
            hasAccent: !startupReport.CanExecuteRecoveryWrites);

        ModernCardPanel card3 = CreateFeatureCard(
            FeatureIconKind.Toolbox,
            UiTerminologyCatalog.ReHomeEntryMoreTools,
            "备份现有系统、修复开机启动、解锁加密盘、加载驱动或导出诊断",
            moreToolsBtn,
            hasAccent: false);

        // 5. Bottom action bar
        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 6, 0, 0)
        };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        RebootButton = CreateFooterButton("重启电脑(&R)", tabIndex: 3);
        FontScaleToggleButton = CreateFooterButton("放大字号(&Z)", tabIndex: 4);
        ShutdownButton = CreateFooterButton("关闭电脑(&S)", tabIndex: 5);

        bottomBar.Controls.Add(RebootButton, 0, 0);
        bottomBar.Controls.Add(FontScaleToggleButton, 1, 0);
        bottomBar.Controls.Add(new Panel { Width = 1, Height = 1, BackColor = Color.Transparent }, 2, 0);
        bottomBar.Controls.Add(ShutdownButton, 3, 0);

        root.Controls.Add(heroHeader, 0, 0);
        root.Controls.Add(bootStatusCard, 0, 1);
        root.Controls.Add(_writeDisabledBannerPanel, 0, 2);
        root.Controls.Add(card1, 0, 3);
        root.Controls.Add(card2, 0, 4);
        root.Controls.Add(card3, 0, 5);
        root.Controls.Add(bottomBar, 0, 6);

        Controls.Add(root);
    }

    public Button RestoreEntryButton { get; }

    public Button DryRunEntryButton { get; }

    public Button MoreToolsEntryButton { get; }

    public Button RebootButton { get; }

    public Button FontScaleToggleButton { get; }

    public Button ShutdownButton { get; }

    private static Button CreateFooterButton(string text, int tabIndex) =>
        new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(112, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = text,
            TabIndex = tabIndex,
        };

    private ModernCardPanel CreateFeatureCard(
        FeatureIconKind iconKind,
        string title,
        string subtitle,
        ModernButton btn,
        bool hasAccent)
    {
        var card = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 12,
            CardFillColor = btn.Enabled ? UiTheme.CardBack : UiTheme.CardDisabledBack,
            BorderColor = UiTheme.CardBorder,
            LeftAccentColor = hasAccent ? UiTheme.BrandAccent : null,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0, 0, 0, 10),
            Cursor = btn.Enabled ? Cursors.Hand : Cursors.Default
        };

        var inner = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 1
        };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var icon = new FeatureIconBadge(iconKind, size: 46)
        {
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 16, 0)
        };

        var textCol = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 2,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 2, 16, 2)
        };
        textCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        textCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        textCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        textCol.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.12f, FontStyle.Bold),
            ForeColor = btn.Enabled ? UiTheme.TextPrimary : UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = title,
            Margin = new Padding(0, 0, 0, 2)
        }, 0, 0);

        textCol.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = subtitle,
            Margin = Padding.Empty
        }, 0, 1);

        btn.Anchor = AnchorStyles.Right;
        inner.Controls.Add(icon, 0, 0);
        inner.Controls.Add(textCol, 1, 0);
        inner.Controls.Add(btn, 2, 0);
        card.Controls.Add(inner);

        if (btn.Enabled)
        {
            void WireClick(Control c)
            {
                if (c != btn)
                {
                    c.Cursor = Cursors.Hand;
                    c.Click += (_, _) =>
                    {
                        if (btn.Enabled)
                        {
                            btn.PerformClick();
                        }
                    };
                }

                c.MouseEnter += (_, _) => card.BorderColor = UiTheme.CardHoverBorder;
                c.MouseLeave += (_, _) => card.BorderColor = UiTheme.CardBorder;
                foreach (Control child in c.Controls)
                {
                    WireClick(child);
                }
            }

            WireClick(card);
        }

        return card;
    }
}
