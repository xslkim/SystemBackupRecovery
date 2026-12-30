using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SysBack.UI.Controls;
using SysBack.Windows.Boot;

namespace SysBack.App.PostRestore;

/// <summary>
/// P1 恢复后首次启动检查窗口（PLAN.md §3.5、docs/ux/app-flows-and-wireframes.md P1、TASKS.md T45）。
/// 单页只读展示四张状态卡（电脑启动状态、系统盘符位置、Windows 自带的恢复功能、硬盘加密状态），默认聚焦“关闭(&amp;C)”。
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
        MinimumSize = new Size(820, 560);
        ClientSize = new Size(900, 600);
        BackColor = UiTheme.CanvasBack;
        StartPosition = FormStartPosition.CenterScreen;
        AcceptButton = null;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(18, 14, 18, 14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headerPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        headerPanel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.3f, FontStyle.Bold),
            Text = "系统恢复后首次启动检查",
            Margin = new Padding(0, 0, 0, 4)
        });
        headerPanel.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = "本窗口仅做只读状态核对，不会修改任何硬盘分区。确认各项正常后即可关闭本窗口开始日常使用。",
            Margin = new Padding(0, 0, 0, 10)
        });
        root.Controls.Add(headerPanel, 0, 0);

        _cardsHost = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.CanvasBack
        };
        SysBack.UI.Controls.UiLayoutHelper.AttachAutoScrollReflow(_cardsHost);
        root.Controls.Add(_cardsHost, 0, 1);

        _actionNoticeLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 8, 0, 6)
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

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 0)
        };

        CloseButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(108, 36),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "关闭(&C)",
            TabIndex = 0,
        };
        CloseButton.Click += (_, _) => Close();

        EnableWinReButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(168, 36),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "立即启用恢复功能(&E)",
            TabIndex = 1,
            Visible = false
        };
        EnableWinReButton.Click += (_, _) => HandleEnableWinReClicked();

        RefreshButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(118, 36),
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
            MinimumSize = new Size(128, 36),
            Padding = new Padding(12, 4, 12, 4),
            Text = "显示详细信息(&D)",
            TabIndex = 3,
        };
        _toggleDetailsButton.Click += (_, _) =>
        {
            _detailsBox.Visible = !_detailsBox.Visible;
            _toggleDetailsButton.Text = _detailsBox.Visible ? "收起详细信息(&D)" : "显示详细信息(&D)";
        };

        footer.Controls.Add(CloseButton);
        footer.Controls.Add(EnableWinReButton);
        footer.Controls.Add(RefreshButton);
        footer.Controls.Add(_toggleDetailsButton);
        root.Controls.Add(footer, 0, 4);

        Controls.Add(root);
        CancelButton = CloseButton;

        LatestReport = _inspector.Inspect();
        RenderReport(LatestReport);

        Shown += (_, _) =>
        {
            SysBack.UI.Controls.UiLayoutHelper.ClampFormToWorkingArea(this);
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

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        stack.Controls.Add(CreateStatusCardControl(report.BootCard));
        stack.Controls.Add(CreateStatusCardControl(report.DriveLetterCard));
        stack.Controls.Add(CreateStatusCardControl(report.WinReCard));
        stack.Controls.Add(CreateStatusCardControl(report.BitLockerCard));

        _cardsHost.Controls.Add(stack);
        _cardsHost.ResumeLayout();

        foreach (Control c in old)
        {
            c.Dispose();
        }

        EnableWinReButton.Visible = report.WinReState is WinReProvisioningState.PendingEnable or WinReProvisioningState.Failed;
        _detailsBox.Text = report.TechnicalSummary.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
    }

    private Control CreateStatusCardControl(PostRestoreStatusCard card)
    {
        (Color fill, Color border, Color accent) = card.Severity switch
        {
            PostRestoreCardSeverity.Healthy => (UiTheme.CardBack, UiTheme.CardBorder, UiTheme.EmeraldAccent),
            PostRestoreCardSeverity.ActionNeeded => (UiTheme.DangerBannerBack, UiTheme.DangerBannerBorder, UiTheme.DangerAccent),
            _ => (UiTheme.WarnBannerBack, UiTheme.WarnBannerBorder, UiTheme.AmberAccent)
        };

        var panel = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = fill,
            BorderColor = border,
            LeftAccentColor = accent,
            Padding = new Padding(18, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10),
            ColumnCount = 1
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = $"{card.Title}  —  {card.BadgeText}",
            Margin = new Padding(0, 0, 0, 4)
        });

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = card.SummaryText,
            Margin = new Padding(0, 0, 0, 4)
        });

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = $"建议：{card.NextStepAdvice}"
        });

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
