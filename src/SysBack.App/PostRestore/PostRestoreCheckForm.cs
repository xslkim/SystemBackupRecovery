using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SysBack.UI.Controls;
using SysBack.Windows.Boot;

namespace SysBack.App.PostRestore;

/// <summary>
/// P1 恢复后首次启动检查窗口（对照设计稿 11-app-post-restore.jpg 重构；PLAN.md §3.5、TASKS.md T45）。
/// 2×2 极简四张图标状态卡（电脑启动状态、系统盘符、自带恢复功能、硬盘加密），详细建议与操作说明统一通过悬停浮层展示；默认聚焦“关闭(&amp;C)”。
/// </summary>
public sealed class PostRestoreCheckForm : Form
{
    private readonly PostRestoreInspector _inspector;
    private readonly IElevationService? _elevation;
    private readonly Panel _cardsHost;
    private readonly Label _actionNoticeLabel;
    private readonly TextBox _detailsBox;
    private readonly Button _toggleDetailsButton;

    public PostRestoreCheckForm(
        PostRestoreInspector? inspector = null,
        IElevationService? elevation = null)
    {
        _inspector = inspector ?? new PostRestoreInspector();
        _elevation = elevation;

        string rawVer = typeof(PostRestoreCheckForm).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion?.Split('+')[0].Trim() ?? "1.0.0";
        Text = $"SysBack 恢复后检查 v{rawVer.TrimStart('v', 'V')}";
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimumSize = new Size(820, 520);
        ClientSize = new Size(880, 560);
        BackColor = UiTheme.CanvasBack;
        StartPosition = FormStartPosition.CenterScreen;
        AcceptButton = null;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(22, 16, 22, 14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 12)
        };
        headerRow.Controls.Add(new FeatureIconBadge(FeatureIconKind.ShieldCheck, size: 36)
        {
            Margin = new Padding(0, 0, 10, 0)
        });
        headerRow.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.35f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "恢复后检查",
            Margin = new Padding(0, 5, 10, 0)
        });
        headerRow.Controls.Add(new StatusPillControl(
            "✓ 只读核对",
            StatusPillTone.Safe,
            "本窗口仅做只读状态检查，不会修改任何硬盘分区；将鼠标悬停在任意卡片上可查看详细建议。")
        {
            Margin = new Padding(0, 4, 0, 0)
        });
        root.Controls.Add(headerRow, 0, 0);

        _cardsHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.CanvasBack
        };
        UiLayoutHelper.AttachAutoScrollReflow(_cardsHost);
        root.Controls.Add(_cardsHost, 0, 1);

        _actionNoticeLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccentPressed,
            Margin = new Padding(0, 6, 0, 4)
        };
        root.Controls.Add(_actionNoticeLabel, 0, 2);

        _detailsBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 76,
            Visible = false,
            Margin = new Padding(0, 4, 0, 8),
            AccessibleName = "恢复后检查技术摘要"
        };
        root.Controls.Add(_detailsBox, 0, 3);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        CloseButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(104, 36),
            Padding = new Padding(14, 4, 14, 4),
            Text = "关闭(&C)",
            TabIndex = 0,
        };
        CloseButton.Click += (_, _) => Close();

        EnableWinReButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(146, 36),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(8, 0, 8, 0),
            Text = "立即启用恢复功能(&E)",
            TabIndex = 1,
            Visible = false
        };
        HoverHelp.Bind(EnableWinReButton, "点击将以管理员权限激活 Windows 自带恢复功能，完成后自动刷新状态。", includeChildren: false);
        EnableWinReButton.Click += (_, _) => HandleEnableWinReClicked();

        RefreshButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 36),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "重新检查(&R)",
            TabIndex = 2,
        };
        RefreshButton.Click += (_, _) => RefreshReport();

        _toggleDetailsButton = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(112, 36),
            Padding = new Padding(12, 4, 12, 4),
            Text = "详细信息(&D)",
            TabIndex = 3,
        };
        HoverHelp.Bind(_toggleDetailsButton, "展开或收起恢复后检查技术摘要。", includeChildren: false);
        _toggleDetailsButton.Click += (_, _) =>
        {
            _detailsBox.Visible = !_detailsBox.Visible;
            _toggleDetailsButton.Text = _detailsBox.Visible ? "收起详情(&D)" : "详细信息(&D)";
        };

        var leftFooter = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = Padding.Empty
        };
        leftFooter.Controls.Add(CloseButton);
        leftFooter.Controls.Add(EnableWinReButton);

        footer.Controls.Add(leftFooter, 0, 0);
        footer.Controls.Add(new Panel { Width = 1, Height = 1 }, 1, 0);
        footer.Controls.Add(RefreshButton, 2, 0);
        footer.Controls.Add(_toggleDetailsButton, 3, 0);
        root.Controls.Add(footer, 0, 4);

        Controls.Add(root);
        CancelButton = CloseButton;

        LatestReport = _inspector.Inspect();
        RenderReport(LatestReport);

        Shown += (_, _) =>
        {
            UiLayoutHelper.ClampFormToWorkingArea(this);
            FocusSafeCloseButton();
        };
        FocusSafeCloseButton();
    }

    public Button CloseButton { get; }

    public Button EnableWinReButton { get; }

    public Button RefreshButton { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public PostRestoreInspectionReport LatestReport { get; private set; }

    public void RefreshReport(string? notice = null)
    {
        LatestReport = _inspector.Inspect();
        RenderReport(LatestReport);
        if (!string.IsNullOrWhiteSpace(notice))
        {
            _actionNoticeLabel.Text = notice;
            _actionNoticeLabel.Visible = true;
        }

        FocusSafeCloseButton();
    }

    public void TriggerEnableWinReForTest() => HandleEnableWinReClicked();

    private void RenderReport(PostRestoreInspectionReport report)
    {
        _cardsHost.SuspendLayout();
        Control[] old = _cardsHost.Controls.Cast<Control>().ToArray();
        _cardsHost.Controls.Clear();

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Color.Transparent
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        grid.Controls.Add(CreateStatusCardControl(report.BootCard, FeatureIconKind.PowerRestart, new Padding(0, 0, 8, 12)), 0, 0);
        grid.Controls.Add(CreateStatusCardControl(report.DriveLetterCard, FeatureIconKind.ArchiveBox, new Padding(8, 0, 0, 12)), 1, 0);
        grid.Controls.Add(CreateStatusCardControl(report.WinReCard, FeatureIconKind.BootRepair, new Padding(0, 0, 8, 8)), 0, 1);
        grid.Controls.Add(CreateStatusCardControl(report.BitLockerCard, FeatureIconKind.UnlockKey, new Padding(8, 0, 0, 8)), 1, 1);

        _cardsHost.Controls.Add(grid);
        _cardsHost.ResumeLayout();

        foreach (Control c in old)
        {
            c.Dispose();
        }

        EnableWinReButton.Visible = report.WinReState is WinReProvisioningState.PendingEnable or WinReProvisioningState.Failed;
        _detailsBox.Text = report.TechnicalSummary.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
    }

    private Control CreateStatusCardControl(PostRestoreStatusCard card, FeatureIconKind iconKind, Padding margin)
    {
        (Color fill, Color border, Color accent, StatusPillTone tone) = card.Severity switch
        {
            PostRestoreCardSeverity.Healthy => (UiTheme.CardBack, UiTheme.CardBorder, UiTheme.EmeraldAccent, StatusPillTone.Safe),
            PostRestoreCardSeverity.ActionNeeded => (UiTheme.DangerBannerBack, UiTheme.DangerBannerBorder, UiTheme.DangerAccent, StatusPillTone.Danger),
            _ => (UiTheme.WarnBannerBack, UiTheme.WarnBannerBorder, UiTheme.AmberAccent, StatusPillTone.Warning)
        };

        var panel = new ModernCardTable
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(220, 118),
            CornerRadius = 12,
            CardFillColor = fill,
            BorderColor = border,
            LeftAccentColor = accent,
            Padding = new Padding(18, 14, 16, 14),
            Margin = margin,
            ColumnCount = 2,
            RowCount = 2,
            Cursor = Cursors.Help
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var icon = new FeatureIconBadge(iconKind, size: 42)
        {
            Margin = new Padding(0, 2, 12, 0),
            Anchor = AnchorStyles.Left
        };
        panel.Controls.Add(icon, 0, 0);
        panel.SetRowSpan(icon, 2);

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.06f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = card.Title,
            Margin = new Padding(0, 2, 0, 8)
        }, 1, 0);

        panel.Controls.Add(new StatusPillControl(card.BadgeText, tone)
        {
            Margin = Padding.Empty
        }, 1, 1);

        HoverHelp.Bind(panel, $"{card.SummaryText}\n建议：{card.NextStepAdvice}", includeChildren: true);
        return panel;
    }

    private void HandleEnableWinReClicked()
    {
        if (_elevation is { IsRunningAsAdministrator: false })
        {
            DialogResult prompt = MessageBox.Show(
                this,
                "启用 Windows 自带的恢复功能需要获取 Windows 管理员权限。\n\n是否现在打开管理员权限检查窗口继续启用？",
                "需要管理员权限",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2);

            if (prompt == DialogResult.OK && _elevation.TryRelaunchElevated(AppLaunchTask.PostRestore) == ElevationLaunchOutcome.Started)
            {
                Close();
            }

            return;
        }

        (bool ok, _, string msg) = _inspector.TryEnableWinRe();
        string prefix = ok ? "[✓] " : "[!] ";
        RefreshReport(prefix + msg);
    }

    private void FocusSafeCloseButton()
    {
        AcceptButton = null;
        ActiveControl = CloseButton;
        CloseButton.Select();
    }
}
