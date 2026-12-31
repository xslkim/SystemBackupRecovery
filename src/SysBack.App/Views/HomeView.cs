using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;

namespace SysBack.App.Views;

/// <summary>
/// A0 Windows 端极简图标化三入口首页（对照设计稿 01-app-home.jpg 重构；PLAN.md §1.4、§1.5、TASKS.md T24）。
/// 主画面仅保留图标、状态胶囊与三张大图标磁贴按钮，所有详细说明通过鼠标悬停与键盘聚焦浮层展示。
/// </summary>
public sealed class HomeView : UserControl
{
    private readonly StatusPillControl _readinessPill;
    private readonly StatusPillControl _unverifiedMediaPill;
    private readonly ModernCardPanel _noticeBannerPanel;
    private readonly Label _noticeBannerLabel;
    private readonly IconActionTileButton _backupTile;
    private readonly IconActionTileButton _mediaTile;
    private readonly IconActionTileButton _manageTile;

    public HomeView(string? versionTag = null)
    {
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
            RowCount = 5
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Hero Header
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Status Pills Row
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Optional Inline Notice
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // 3 Big Icon Tiles
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Minimal Footer

        // 1. Slim Brand Header
        var heroHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 12)
        };
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroHeader.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var brandIcon = new FeatureIconBadge(FeatureIconKind.BrandShieldDrive, size: 44)
        {
            Margin = new Padding(0, 0, 12, 0),
            Anchor = AnchorStyles.Left
        };

        var titleLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Font.FontFamily, Font.Size * 1.45f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "电脑系统备份与恢复",
            Margin = Padding.Empty
        };

        var versionPill = new StatusPillControl(
            string.IsNullOrWhiteSpace(versionTag) ? "v1.0.0" : versionTag.Trim(),
            StatusPillTone.Neutral)
        {
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty
        };

        heroHeader.Controls.Add(brandIcon, 0, 0);
        heroHeader.Controls.Add(titleLabel, 1, 0);
        heroHeader.Controls.Add(versionPill, 2, 0);

        // 2. Compact Status Pill Strip (detailed explanations on hover)
        var statusStrip = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 14)
        };

        _readinessPill = new StatusPillControl(
            "[!] 尚未创建系统备份",
            StatusPillTone.Warning,
            UiTerminologyCatalog.AppStatusNoBackupNoMedia)
        {
            Margin = new Padding(0, 0, 8, 4)
        };

        var offlineRecommendPill = new StatusPillControl(
            "★ 优先推荐：救援 U 盘离线备份",
            StatusPillTone.Brand,
            "强烈建议先制作救援 U 盘并重启进入纯净救援环境执行“离线备份”：系统未运行时无后台程序与杀毒软件干扰，打包更干净彻底，同时备好救机启动盘。")
        {
            Margin = new Padding(0, 0, 8, 4)
        };

        _unverifiedMediaPill = new StatusPillControl(
            $"[!] {UiTerminologyCatalog.AppStatusMediaUnverified}",
            StatusPillTone.Warning,
            "电脑无法开机时必须依靠救援 U 盘启动恢复；做好救援 U 盘后建议重启直接执行纯净离线备份，或在“更多工具”中运行只读演练检测。")
        {
            Margin = new Padding(0, 0, 8, 4)
        };

        statusStrip.Controls.Add(offlineRecommendPill);
        statusStrip.Controls.Add(_readinessPill);
        statusStrip.Controls.Add(_unverifiedMediaPill);

        // 3. Optional inline notice (e.g. UAC elevation canceled)
        _noticeBannerPanel = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.BrandSoftBack,
            BorderColor = UiTheme.CardHoverBorder,
            LeftAccentColor = UiTheme.BrandAccent,
            Padding = new Padding(14, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 12),
            Visible = false
        };
        _noticeBannerLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccentPressed,
            BackColor = Color.Transparent
        };
        _noticeBannerPanel.Controls.Add(_noticeBannerLabel);

        // 4. Three Symmetrical Large Icon-Button Tiles (Design 01-app-home.jpg)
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

        _backupTile = new IconActionTileButton(
            FeatureIconKind.ShieldCheck,
            $"{UiTerminologyCatalog.AppHomeEntryBackup}(&1)",
            "在线热备份：无需关机直接备份当前运行中的 Windows；若追求最纯净彻底的系统镜像，建议优先使用右侧“制作救援 U 盘”启动后执行离线备份。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 6, 12, 6),
            IsRecommended = false,
            BadgeText = "在线热备",
            BadgeTone = StatusPillTone.Neutral,
            TabIndex = 0
        };

        _mediaTile = new IconActionTileButton(
            FeatureIconKind.UsbDrive,
            $"{UiTerminologyCatalog.AppHomeEntryMedia}(&2)",
            "优先推荐：制作可启动的救援 U 盘，重启后在纯净离线环境下全速备份这台电脑（无后台占用），电脑无法开机或换新硬盘时也可直接恢复。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(6, 6, 6, 6),
            IsRecommended = true,
            BadgeText = "优先推荐 · 离线备份",
            BadgeTone = StatusPillTone.Brand,
            TabIndex = 1
        };

        _manageTile = new IconActionTileButton(
            FeatureIconKind.ArchiveBox,
            $"{UiTerminologyCatalog.AppHomeEntryManage}(&3)",
            "无需管理员权限即可浏览已保存的备份、运行整文件完整性检查或清理旧备份。")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(12, 6, 0, 6),
            TabIndex = 2
        };

        BackupEntryButton = _backupTile;
        MediaEntryButton = _mediaTile;
        ManageEntryButton = _manageTile;

        tilesGrid.Controls.Add(_backupTile, 0, 0);
        tilesGrid.Controls.Add(_mediaTile, 1, 0);
        tilesGrid.Controls.Add(_manageTile, 2, 0);

        // 5. Minimal Bottom Bar
        var footerBar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty
        };
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var safetyPill = new StatusPillControl(
            "✓ 只读扫描 · 双重确认",
            StatusPillTone.Safe,
            "首页仅做只读扫描；任何写入或清盘操作均需管理员授权与明确双重确认。")
        {
            Anchor = AnchorStyles.Left,
            Margin = Padding.Empty
        };

        ExitButton = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(92, 34),
            Padding = new Padding(12, 4, 12, 4),
            Text = "退出(&X)",
            TabIndex = 3,
            Anchor = AnchorStyles.Right
        };

        footerBar.Controls.Add(safetyPill, 0, 0);
        footerBar.Controls.Add(ExitButton, 1, 0);

        root.Controls.Add(heroHeader, 0, 0);
        root.Controls.Add(statusStrip, 0, 1);
        root.Controls.Add(_noticeBannerPanel, 0, 2);
        root.Controls.Add(tilesGrid, 0, 3);
        root.Controls.Add(footerBar, 0, 4);

        Controls.Add(root);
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
            _readinessPill.UpdatePill(
                "[!] 尚未创建系统备份",
                StatusPillTone.Warning,
                UiTerminologyCatalog.AppStatusNoBackupNoMedia);
            _backupTile.IsRecommended = false;
            _backupTile.BadgeText = "在线热备";
            _backupTile.BadgeTone = StatusPillTone.Neutral;
            _mediaTile.IsRecommended = true;
            _mediaTile.BadgeText = "优先推荐 · 离线备份";
            _mediaTile.BadgeTone = StatusPillTone.Brand;
        }
        else
        {
            _readinessPill.UpdatePill(
                $"[✓] 已有 {DiscoveredBackupCount} 份系统备份",
                StatusPillTone.Safe,
                UiTerminologyCatalog.AppStatusHasBackupNoMedia);
            _backupTile.IsRecommended = false;
            _backupTile.BadgeText = "在线热备";
            _backupTile.BadgeTone = StatusPillTone.Neutral;
            _mediaTile.IsRecommended = true;
            _mediaTile.BadgeText = "优先推荐 · 离线备份与救机";
            _mediaTile.BadgeTone = StatusPillTone.Brand;
        }
    }

    public void ShowInlineNotice(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _noticeBannerPanel.Visible = false;
            _noticeBannerLabel.Text = string.Empty;
            return;
        }

        _noticeBannerLabel.Text = $"[!] {message.Trim()}";
        _noticeBannerPanel.Visible = true;
    }

    public void FocusRecommendedEntry()
    {
        MediaEntryButton.Select();
    }
}
