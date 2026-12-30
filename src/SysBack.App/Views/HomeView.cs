using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;

namespace SysBack.App.Views;

/// <summary>
/// A0 Windows 端三入口首页（PLAN.md §1.4、§1.5、docs/ux/app-flows-and-wireframes.md）。
/// 展示一句话准备进度、独立的“救援 U 盘尚未验证”提示卡片，以及三个极简大白话操作入口。
/// </summary>
public sealed class HomeView : UserControl
{
    private readonly Label _readinessHeadlineLabel;
    private readonly Label _unverifiedMediaTitleLabel;
    private readonly Label _unverifiedMediaBodyLabel;
    private readonly Label _noticeBannerLabel;

    public HomeView()
    {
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

        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.35f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "SysBack 系统备份与恢复",
            Margin = new Padding(0, 0, 0, 4)
        };

        var subtitleLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Text = "平时把好用的系统备份到移动硬盘，电脑开不了机时插上救援 U 盘一键还原",
            Margin = new Padding(0, 0, 0, 12)
        };

        var statusPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.CardBack,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 8)
        };

        _readinessHeadlineLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = $"准备进度：[!] {UiTerminologyCatalog.AppStatusNoBackupNoMedia}"
        };
        statusPanel.Controls.Add(_readinessHeadlineLabel);

        // TASKS.md T24 明确要求单独展示“救援 U 盘尚未验证”
        var mediaWarningCard = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.WarnBannerBack,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 1,
            RowCount = 2
        };
        mediaWarningCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        mediaWarningCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mediaWarningCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _unverifiedMediaTitleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            Text = $"[!] {UiTerminologyCatalog.AppStatusMediaUnverified}",
            Margin = new Padding(0, 0, 0, 2)
        };

        _unverifiedMediaBodyLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.WarnBannerFore,
            Text = "电脑开不了机时必须靠救援 U 盘启动恢复。做好 U 盘后，请重启试用一次“先检查，不改动硬盘”。"
        };

        mediaWarningCard.Controls.Add(_unverifiedMediaTitleLabel, 0, 0);
        mediaWarningCard.Controls.Add(_unverifiedMediaBodyLabel, 0, 1);

        _noticeBannerLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            Margin = new Padding(0, 0, 0, 10)
        };

        BackupEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryBackup}(&1)", tabIndex: 0);
        MediaEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryMedia}(&2)", tabIndex: 1);
        ManageEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryManage}(&3)", tabIndex: 2);

        Panel card1 = CreateEntryCard(
            BackupEntryButton,
            "把当前 C 盘系统存到移动硬盘，不用重启电脑。");
        Panel card2 = CreateEntryCard(
            MediaEntryButton,
            "准备一只电脑开不了机时用来救系统的启动 U 盘。");
        Panel card3 = CreateEntryCard(
            ManageEntryButton,
            "查看已有备份、检查文件是否完好，或删除旧备份。");

        var footerBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 6, 0, 0)
        };

        ExitButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(104, 36),
            Padding = new Padding(12, 4, 12, 4),
            Text = "退出(&X)",
            TabIndex = 3,
            UseMnemonic = true,
            UseVisualStyleBackColor = true
        };
        footerBar.Controls.Add(ExitButton);

        root.Controls.Add(titleLabel, 0, 0);
        root.Controls.Add(subtitleLabel, 0, 1);
        root.Controls.Add(statusPanel, 0, 2);
        root.Controls.Add(mediaWarningCard, 0, 3);
        root.Controls.Add(_noticeBannerLabel, 0, 4);
        root.Controls.Add(card1, 0, 5);
        root.Controls.Add(card2, 0, 6);
        root.Controls.Add(card3, 0, 7);

        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2
        };
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        outer.Controls.Add(root, 0, 0);
        outer.Controls.Add(footerBar, 0, 1);

        Controls.Add(outer);
    }

    public Button BackupEntryButton { get; }

    public Button MediaEntryButton { get; }

    public Button ManageEntryButton { get; }

    public Button ExitButton { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int DiscoveredBackupCount { get; private set; }

    public void UpdateReadinessState(int validBackupCount)
    {
        DiscoveredBackupCount = Math.Max(0, validBackupCount);
        if (DiscoveredBackupCount == 0)
        {
            _readinessHeadlineLabel.Text = $"准备进度：[!] {UiTerminologyCatalog.AppStatusNoBackupNoMedia}";
        }
        else
        {
            _readinessHeadlineLabel.Text =
                $"准备进度：[!] 已有 {DiscoveredBackupCount} 份系统备份 · {UiTerminologyCatalog.AppStatusHasBackupNoMedia}";
        }
    }

    public void ShowInlineNotice(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _noticeBannerLabel.Visible = false;
            _noticeBannerLabel.Text = string.Empty;
            return;
        }

        _noticeBannerLabel.Text = $"提示：{message.Trim()}";
        _noticeBannerLabel.Visible = true;
    }

    public void FocusRecommendedEntry()
    {
        Button target = DiscoveredBackupCount > 0 ? MediaEntryButton : BackupEntryButton;
        target.Select();
    }

    private Button CreateEntryButton(string text, int tabIndex) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(192, 40),
        Padding = new Padding(14, 6, 14, 6),
        Font = new Font(Font, FontStyle.Bold),
        Text = text,
        TabIndex = tabIndex,
        UseMnemonic = true,
        UseVisualStyleBackColor = true
    };

    private static Panel CreateEntryCard(Button actionButton, string description)
    {
        var panel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = UiTheme.CardBack,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var descLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = UiTheme.TextPrimary,
            Text = description,
            Margin = new Padding(16, 8, 4, 8)
        };

        layout.Controls.Add(actionButton, 0, 0);
        layout.Controls.Add(descLabel, 1, 0);
        panel.Controls.Add(layout);
        return panel;
    }
}
