using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.App.Views;

/// <summary>
/// A0 Windows 端三入口首页（PLAN.md §1.4、§1.5、docs/ux/app-flows-and-wireframes.md）。
/// 展示一句话准备进度、独立的“救援介质尚未验证”提示卡片，以及三个清晰的操作入口。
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
        Padding = new Padding(20, 16, 20, 16);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 8
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.4f, FontStyle.Bold),
            Text = "SysBack 系统备份与恢复",
            Margin = new Padding(0, 0, 0, 4)
        };

        var subtitleLabel = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = "免费开源的 Windows 系统整机备份与救援恢复工具（无需账号，离线可用）",
            Margin = new Padding(0, 0, 0, 12)
        };

        var statusPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = SystemColors.Window,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10)
        };

        _readinessHeadlineLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = $"当前准备进度：[!] {UiTerminologyCatalog.AppStatusNoBackupNoMedia}"
        };
        statusPanel.Controls.Add(_readinessHeadlineLabel);

        // TASKS.md T24 明确要求单独展示“救援介质尚未验证”
        var mediaWarningCard = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = SystemColors.Info,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 1,
            RowCount = 2
        };
        mediaWarningCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _unverifiedMediaTitleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = $"[!] {UiTerminologyCatalog.AppStatusMediaUnverified}",
            Margin = new Padding(0, 0, 0, 4)
        };

        _unverifiedMediaBodyLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Text = "光有系统备份文件还不够——当电脑系统损坏无法开机时，必须依靠救援 U 盘启动电脑才能把系统恢复回来。建议完成备份后制作一个救援 U 盘，并重启试用一次“先检查，不改动硬盘”。"
        };

        mediaWarningCard.Controls.Add(_unverifiedMediaTitleLabel, 0, 0);
        mediaWarningCard.Controls.Add(_unverifiedMediaBodyLabel, 0, 1);

        _noticeBannerLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 10)
        };

        BackupEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryBackup}(&1)", tabIndex: 0);
        MediaEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryMedia}(&2)", tabIndex: 1);
        ManageEntryButton = CreateEntryButton($"{UiTerminologyCatalog.AppHomeEntryManage}(&3)", tabIndex: 2);

        Panel card1 = CreateEntryCard(
            BackupEntryButton,
            "把当前 Windows 系统完整保存到移动硬盘，不重启电脑，不影响其他独立资料盘。");
        Panel card2 = CreateEntryCard(
            MediaEntryButton,
            "准备一个在电脑打不开系统时也能启动并恢复电脑的专用救援 U 盘。");
        Panel card3 = CreateEntryCard(
            ManageEntryButton,
            "查看已保存的系统备份、完整检查备份文件是否完好，或安全删除不再需要的旧备份（普通权限即可浏览）。");

        var footerBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 8, 0, 0)
        };

        ExitButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(100, 34),
            Padding = new Padding(10, 4, 10, 4),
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
            _readinessHeadlineLabel.Text = $"当前准备进度：[!] {UiTerminologyCatalog.AppStatusNoBackupNoMedia}";
        }
        else
        {
            _readinessHeadlineLabel.Text =
                $"当前准备进度：[!] 已找到 {DiscoveredBackupCount} 份系统备份 · {UiTerminologyCatalog.AppStatusHasBackupNoMedia}";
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

    private static Button CreateEntryButton(string text, int tabIndex) => new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(190, 38),
        Padding = new Padding(12, 6, 12, 6),
        Font = new Font(Control.DefaultFont, FontStyle.Bold),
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
            BackColor = SystemColors.Window,
            Padding = new Padding(14, 12, 14, 12),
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

        var descLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Text = description,
            Margin = new Padding(14, 6, 4, 6)
        };

        layout.Controls.Add(actionButton, 0, 0);
        layout.Controls.Add(descLabel, 1, 0);
        panel.Controls.Add(layout);
        return panel;
    }
}
