using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;
using SysBack.UI.Controls;

namespace SysBack.App.Views;

/// <summary>
/// A0 Windows 端三入口首页（对照文生图原型图 1 重构；PLAN.md §1.4、§1.5、TASKS.md T24）。
/// 采用固定视口无滚动条现代卡片式布局：顶部品牌盾牌与状态胶囊、简洁提醒横幅、三张带矢量图标的功能卡片及底部只读安全承诺栏。
/// </summary>
public sealed class HomeView : UserControl
{
    private readonly PillLabel _readinessPill;
    private readonly ModernCardPanel _mediaWarningBanner;
    private readonly Label _unverifiedMediaLabel;
    private readonly ModernCardPanel _noticeBannerPanel;
    private readonly Label _noticeBannerLabel;
    private readonly ModernCardPanel _backupCard;
    private readonly ModernCardPanel _mediaCard;
    private readonly ModernButton _backupBtn;
    private readonly ModernButton _mediaBtn;

    public HomeView(string? versionTag = null)
    {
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

        // 1. Hero Header Row (Brand Shield+Drive Icon + Title + Status Pill + Version Pill)
        var heroHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 14)
        };
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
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
            Text = "电脑系统备份与恢复",
            Margin = new Padding(0, 0, 0, 2)
        }, 0, 0);

        titleStack.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Text = "平时一键保存好用的系统，电脑进不去桌面或换新硬盘时插上 U 盘即可救回",
            Margin = Padding.Empty
        }, 0, 1);

        _readinessPill = new PillLabel(
            $"[!] {UiTerminologyCatalog.AppStatusNoBackupNoMedia}",
            UiTheme.WarnBannerBack,
            UiTheme.WarnBannerBorder,
            UiTheme.WarnBannerFore)
        {
            Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 8, 0)
        };

        var versionPill = new PillLabel(
            string.IsNullOrWhiteSpace(versionTag) ? "v1.0.0" : versionTag.Trim(),
            Color.FromArgb(226, 232, 240),
            null,
            UiTheme.TextSecondary)
        {
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty
        };

        heroHeader.Controls.Add(brandIcon, 0, 0);
        heroHeader.Controls.Add(titleStack, 1, 0);
        heroHeader.Controls.Add(_readinessPill, 2, 0);
        heroHeader.Controls.Add(versionPill, 3, 0);

        // 2. Concise rounded media-verification reminder strip (TASKS.md T24)
        _mediaWarningBanner = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.WarnBannerBack,
            BorderColor = UiTheme.WarnBannerBorder,
            LeftAccentColor = UiTheme.AmberAccent,
            Padding = new Padding(18, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 12)
        };
        _unverifiedMediaLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.WarnBannerFore,
            BackColor = Color.Transparent,
            Text = $"[!] {UiTerminologyCatalog.AppStatusMediaUnverified}：做好救援 U 盘后，建议重启试用一次“先检查，不改动硬盘”确保关键时刻可用。"
        };
        _mediaWarningBanner.Controls.Add(_unverifiedMediaLabel);

        // 3. Optional inline notice banner (e.g. UAC elevation canceled)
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
            Margin = new Padding(0, 0, 0, 10),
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

        // 4. Three Feature Action Cards (Prototype 1)
        _backupBtn = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(118, 38),
            Text = "立即备份(&1)",
            TabIndex = 0
        };
        _mediaBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(118, 38),
            Text = "开始制作(&2)",
            TabIndex = 1
        };
        var manageBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(118, 38),
            Text = "打开列表(&3)",
            TabIndex = 2
        };

        BackupEntryButton = _backupBtn;
        MediaEntryButton = _mediaBtn;
        ManageEntryButton = manageBtn;

        _backupCard = CreateFeatureCard(
            FeatureIconKind.ShieldCheck,
            UiTerminologyCatalog.AppHomeEntryBackup,
            "无需关机，把当前 Windows 系统完整存到移动硬盘",
            _backupBtn,
            isRecommended: true);

        _mediaCard = CreateFeatureCard(
            FeatureIconKind.UsbDrive,
            UiTerminologyCatalog.AppHomeEntryMedia,
            "系统进不去或换新硬盘时，插上 U 盘就能开机救回",
            _mediaBtn,
            isRecommended: false);

        ModernCardPanel manageCard = CreateFeatureCard(
            FeatureIconKind.ArchiveBox,
            UiTerminologyCatalog.AppHomeEntryManage,
            "检查已有系统备份是否完好、查看备份时间与大小",
            manageBtn,
            isRecommended: false);

        // 5. Calm bottom reassurance footer + subtle exit button
        var footerBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 8, 0, 0)
        };
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var safetyCaption = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = UiTheme.TextSecondary,
            Text = "[✓] 只读扫描硬件 · 任何改盘操作前均需双重确认",
            Margin = new Padding(4, 6, 0, 6)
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

        footerBar.Controls.Add(safetyCaption, 0, 0);
        footerBar.Controls.Add(ExitButton, 1, 0);

        root.Controls.Add(heroHeader, 0, 0);
        root.Controls.Add(_mediaWarningBanner, 0, 1);
        root.Controls.Add(_noticeBannerPanel, 0, 2);
        root.Controls.Add(_backupCard, 0, 3);
        root.Controls.Add(_mediaCard, 0, 4);
        root.Controls.Add(manageCard, 0, 5);
        root.Controls.Add(footerBar, 0, 6);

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
                UiTheme.WarnBannerBack,
                UiTheme.WarnBannerBorder,
                UiTheme.WarnBannerFore);
            _backupCard.LeftAccentColor = UiTheme.BrandAccent;
            _backupBtn.Kind = ModernButtonKind.Primary;
            _mediaCard.LeftAccentColor = null;
            _mediaBtn.Kind = ModernButtonKind.Secondary;
        }
        else
        {
            _readinessPill.UpdatePill(
                $"[✓] 已有 {DiscoveredBackupCount} 份系统备份",
                UiTheme.SafeBannerBack,
                UiTheme.SafeBannerBorder,
                UiTheme.SafeBannerFore);
            _backupCard.LeftAccentColor = null;
            _backupBtn.Kind = ModernButtonKind.Secondary;
            _mediaCard.LeftAccentColor = UiTheme.BrandAccent;
            _mediaBtn.Kind = ModernButtonKind.Primary;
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
        Button target = DiscoveredBackupCount > 0 ? MediaEntryButton : BackupEntryButton;
        target.Select();
    }

    private ModernCardPanel CreateFeatureCard(
        FeatureIconKind iconKind,
        string title,
        string subtitle,
        ModernButton actionButton,
        bool isRecommended)
    {
        var card = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 12,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            LeftAccentColor = isRecommended ? UiTheme.BrandAccent : null,
            Padding = new Padding(20, 16, 20, 16),
            Margin = new Padding(0, 0, 0, 12),
            Cursor = Cursors.Hand
        };

        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 3,
            RowCount = 1
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var icon = new FeatureIconBadge(iconKind, size: 48)
        {
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 16, 0),
            Cursor = Cursors.Hand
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
            Margin = new Padding(0, 2, 16, 2),
            Cursor = Cursors.Hand
        };
        textCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        textCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        textCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var titleLbl = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = title,
            Margin = new Padding(0, 0, 0, 3),
            Cursor = Cursors.Hand
        };

        var subLbl = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = subtitle,
            Margin = Padding.Empty,
            Cursor = Cursors.Hand
        };

        textCol.Controls.Add(titleLbl, 0, 0);
        textCol.Controls.Add(subLbl, 0, 1);

        actionButton.Anchor = AnchorStyles.Right;
        row.Controls.Add(icon, 0, 0);
        row.Controls.Add(textCol, 1, 0);
        row.Controls.Add(actionButton, 2, 0);
        card.Controls.Add(row);

        void WireHoverAndClick(Control c)
        {
            if (c != actionButton)
            {
                c.Click += (_, _) =>
                {
                    if (actionButton.Enabled)
                    {
                        actionButton.PerformClick();
                    }
                };
            }

            c.MouseEnter += (_, _) => card.BorderColor = UiTheme.CardHoverBorder;
            c.MouseLeave += (_, _) => card.BorderColor = UiTheme.CardBorder;
            foreach (Control child in c.Controls)
            {
                WireHoverAndClick(child);
            }
        }

        WireHoverAndClick(card);
        return card;
    }

    private sealed class PillLabel : Control
    {
        private Color _fill;
        private Color? _border;
        private Color _fore;

        public PillLabel(string text, Color fill, Color? border, Color fore)
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint,
                true);
            TabStop = false;
            Text = text;
            _fill = fill;
            _border = border;
            _fore = fore;
            RecalcSize();
        }

        public void UpdatePill(string text, Color fill, Color? border, Color fore)
        {
            Text = text;
            _fill = fill;
            _border = border;
            _fore = fore;
            RecalcSize();
            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            RecalcSize();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack));
            using var bold = new Font(Font.FontFamily, Math.Max(8f, Font.Size * 0.9f), FontStyle.Bold);
            var rect = new Rectangle(0, 0, Math.Max(10, Width - 1), Math.Max(10, Height - 1));
            UiGraphics.DrawPillBadge(e.Graphics, rect, _fill, _border, Text, bold, _fore);
        }

        private void RecalcSize()
        {
            using var bold = new Font(Font.FontFamily, Math.Max(8f, Font.Size * 0.9f), FontStyle.Bold);
            Size sz = TextRenderer.MeasureText(Text, bold, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            Size = new Size(sz.Width + 24, Math.Max(28, sz.Height + 10));
        }
    }
}
