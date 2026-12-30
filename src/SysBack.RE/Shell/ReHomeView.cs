using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// R0 WinPE 救援环境首页（PLAN.md §1.5、§5.1、docs/ux/re-flows-and-wireframes.md；TASKS.md T31）。
/// 当启动环境不满足恢复写盘前提（普通 Windows、非 x64、传统启动方式、启动源不明或多匹配）时，
/// 醒目提示并禁用“恢复这台电脑”写盘入口，仅开放只读检查、浏览解锁与诊断功能。
/// </summary>
public sealed class ReHomeView : UserControl
{
    private readonly Label _bootSourceStatusLabel;
    private readonly Panel _writeDisabledBannerPanel;
    private readonly Label _writeDisabledReasonLabel;

    public ReHomeView(WinPeStartupReport startupReport)
    {
        ArgumentNullException.ThrowIfNull(startupReport);

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = UiTheme.CanvasBack;
        Padding = new Padding(22, 18, 22, 18);
        UiLayoutHelper.AttachAutoScrollReflow(this);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 8
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 8; i++)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.35f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "SysBack 系统救援中心",
            Margin = new Padding(0, 0, 0, 4)
        }, 0, 0);

        root.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Text = "从备份恢复 Windows 系统，或先做一次不改动硬盘的安全检查",
            Margin = new Padding(0, 0, 0, 12)
        }, 0, 1);

        var bootStatusCard = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.CardBack,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 8)
        };
        _bootSourceStatusLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = startupReport.ProtectedBootSourceSummary
        };
        bootStatusCard.Controls.Add(_bootSourceStatusLabel);
        root.Controls.Add(bootStatusCard, 0, 2);

        _writeDisabledBannerPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.WarnBannerBack,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 12),
            Visible = !startupReport.CanExecuteRecoveryWrites
        };
        _writeDisabledReasonLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            Text = string.IsNullOrWhiteSpace(startupReport.WriteDisabledUserReason)
                ? string.Empty
                : $"[!] {startupReport.WriteDisabledUserReason}"
        };
        _writeDisabledBannerPanel.Controls.Add(_writeDisabledReasonLabel);
        root.Controls.Add(_writeDisabledBannerPanel, 0, 3);

        RestoreEntryButton = CreatePrimaryButton($"{UiTerminologyCatalog.ReHomeEntryRestore}(&1)", tabIndex: 0);
        RestoreEntryButton.Enabled = startupReport.CanExecuteRecoveryWrites;

        DryRunEntryButton = CreatePrimaryButton($"{UiTerminologyCatalog.ReHomeEntryDryRun}(&2)", tabIndex: 1);
        MoreToolsEntryButton = CreatePrimaryButton($"{UiTerminologyCatalog.ReHomeEntryMoreTools}(&3)", tabIndex: 2);

        root.Controls.Add(CreateEntryCard(
            RestoreEntryButton,
            "把之前保存的 Windows 系统备份装回电脑硬盘。"), 0, 4);

        root.Controls.Add(CreateEntryCard(
            DryRunEntryButton,
            "试着读取备份并检查硬盘，绝不改写任何数据。"), 0, 5);

        root.Controls.Add(CreateEntryCard(
            MoreToolsEntryButton,
            "备份现有系统、修复开机启动、解锁加密盘、加载驱动或导出诊断。"), 0, 6);

        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 0)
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
        bottomBar.Controls.Add(new Panel { Width = 1, Height = 1 }, 2, 0);
        bottomBar.Controls.Add(ShutdownButton, 3, 0);
        root.Controls.Add(bottomBar, 0, 7);

        Controls.Add(root);
    }

    public Button RestoreEntryButton { get; }

    public Button DryRunEntryButton { get; }

    public Button MoreToolsEntryButton { get; }

    public Button RebootButton { get; }

    public Button FontScaleToggleButton { get; }

    public Button ShutdownButton { get; }

    private Button CreatePrimaryButton(string text, int tabIndex) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(196, 40),
        Padding = new Padding(14, 6, 14, 6),
        Font = new Font(Font, FontStyle.Bold),
        Text = text,
        TabIndex = tabIndex,
        UseMnemonic = true,
        UseVisualStyleBackColor = true
    };

    private static Button CreateFooterButton(string text, int tabIndex) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(116, 36),
        Padding = new Padding(12, 5, 12, 5),
        Margin = new Padding(0, 0, 8, 0),
        Text = text,
        TabIndex = tabIndex,
        UseMnemonic = true,
        UseVisualStyleBackColor = true
    };

    private static Panel CreateEntryCard(Button btn, string desc)
    {
        var card = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.CardBack,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };

        var inner = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1
        };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        inner.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        inner.Controls.Add(btn, 0, 0);
        inner.Controls.Add(new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = UiTheme.TextPrimary,
            Text = desc,
            Margin = new Padding(16, 8, 4, 8)
        }, 1, 0);

        card.Controls.Add(inner);
        return card;
    }
}
