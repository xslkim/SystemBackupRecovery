using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

/// <summary>
/// 现代 Windows 11 Fluent 浅色卡片式高对比度色彩令牌（所有状态同时保留符号前缀与文字标签，绝不只靠颜色区分）。
/// </summary>
public static class UiTheme
{
    public static readonly Color CanvasBack = Color.FromArgb(244, 246, 249);
    public static readonly Color HeaderFooterBack = Color.FromArgb(255, 255, 255);
    public static readonly Color DividerLine = Color.FromArgb(226, 232, 240);

    public static readonly Color CardBack = Color.FromArgb(255, 255, 255);
    public static readonly Color CardBorder = Color.FromArgb(226, 232, 240);
    public static readonly Color CardHoverBorder = Color.FromArgb(147, 197, 253);
    public static readonly Color CardSelectedBack = Color.FromArgb(239, 246, 255);
    public static readonly Color CardSelectedBorder = Color.FromArgb(59, 130, 246);
    public static readonly Color CardDisabledBack = Color.FromArgb(248, 250, 252);

    public static readonly Color BrandAccent = Color.FromArgb(37, 99, 235);
    public static readonly Color BrandAccentHover = Color.FromArgb(29, 78, 216);
    public static readonly Color BrandAccentPressed = Color.FromArgb(30, 64, 175);
    public static readonly Color BrandSoftBack = Color.FromArgb(219, 234, 254);

    public static readonly Color DangerAccent = Color.FromArgb(225, 29, 72);
    public static readonly Color DangerAccentHover = Color.FromArgb(190, 18, 60);
    public static readonly Color DangerAccentPressed = Color.FromArgb(159, 18, 57);

    public static readonly Color EmeraldAccent = Color.FromArgb(13, 148, 136);
    public static readonly Color AmberAccent = Color.FromArgb(245, 158, 11);

    public static readonly Color TextPrimary = Color.FromArgb(15, 23, 42);
    public static readonly Color TextSecondary = Color.FromArgb(100, 116, 139);
    public static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

    public static readonly Color SafeBannerBack = Color.FromArgb(236, 253, 245);
    public static readonly Color SafeBannerBorder = Color.FromArgb(167, 243, 208);
    public static readonly Color SafeBannerFore = Color.FromArgb(6, 95, 70);

    public static readonly Color WarnBannerBack = Color.FromArgb(255, 251, 235);
    public static readonly Color WarnBannerBorder = Color.FromArgb(253, 230, 138);
    public static readonly Color WarnBannerFore = Color.FromArgb(146, 64, 14);

    public static readonly Color DangerBannerBack = Color.FromArgb(254, 242, 242);
    public static readonly Color DangerBannerBorder = Color.FromArgb(254, 202, 202);
    public static readonly Color DangerBannerFore = Color.FromArgb(153, 27, 27);
}

/// <summary>
/// 抗锯齿圆角卡片、胶囊徽章与矢量图标 GDI+ 绘制工具集（零外部第三方 UI 库依赖）。
/// </summary>
public static partial class UiGraphics
{
    [GeneratedRegex(@"\s*[\(（]&[A-Za-z0-9][\)）]", RegexOptions.CultureInvariant)]
    private static partial Regex MnemonicSuffixRegex();

    public static string StripMnemonicForDisplay(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return string.Empty;
        }

        return MnemonicSuffixRegex().Replace(rawText, string.Empty).Replace("&", string.Empty).Trim();
    }

    /// <summary>
    /// 向上查找第一个不透明（Alpha == 255）的父容器背景色，彻底杜绝 WinForms <c>Color.Transparent</c> 在 <c>Graphics.Clear</c> 时刷出黑色圆角三角。
    /// </summary>
    public static Color ResolveOpaqueParentBackColor(Control? control, Color fallback)
    {
        Control? current = control?.Parent;
        while (current is not null)
        {
            if (current is ModernCardPanel mcp && mcp.CardFillColor.A == 255)
            {
                return mcp.CardFillColor;
            }

            if (current is ModernCardTable mct && mct.CardFillColor.A == 255)
            {
                return mct.CardFillColor;
            }

            Color bc = current.BackColor;
            if (bc != Color.Empty && bc != Color.Transparent && bc.A == 255)
            {
                return bc;
            }

            current = current.Parent;
        }

        return fallback;
    }

    public static GraphicsPath CreateRoundedPath(
        Rectangle rect,
        int radius,
        bool topLeft = true,
        bool topRight = true,
        bool bottomRight = true,
        bool bottomLeft = true)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            path.AddRectangle(new Rectangle(rect.X, rect.Y, Math.Max(1, rect.Width), Math.Max(1, rect.Height)));
            return path;
        }

        int maxR = Math.Min(rect.Width, rect.Height) / 2;
        int r = Math.Clamp(radius, 0, maxR);
        if (r <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }

        int d = r * 2;
        if (topLeft)
        {
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        }
        else
        {
            path.AddLine(rect.Left, rect.Top, rect.Left, rect.Top);
        }

        if (topRight)
        {
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        }
        else
        {
            path.AddLine(rect.Right, rect.Top, rect.Right, rect.Top);
        }

        if (bottomRight)
        {
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        }
        else
        {
            path.AddLine(rect.Right, rect.Bottom, rect.Right, rect.Bottom);
        }

        if (bottomLeft)
        {
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        }
        else
        {
            path.AddLine(rect.Left, rect.Bottom, rect.Left, rect.Bottom);
        }

        path.CloseFigure();
        return path;
    }

    public static void DrawRoundedCard(
        Graphics g,
        Rectangle clientRect,
        int radius,
        Color fillColor,
        Color borderColor,
        Color? leftAccentColor = null,
        float borderWidth = 1f)
    {
        if (clientRect.Width <= 4 || clientRect.Height <= 4)
        {
            return;
        }

        SmoothingMode prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            var cardRect = new Rectangle(
                clientRect.X,
                clientRect.Y,
                clientRect.Width - 1,
                clientRect.Height - 1);

            using GraphicsPath path = CreateRoundedPath(cardRect, radius);
            using (var fillBrush = new SolidBrush(fillColor))
            {
                g.FillPath(fillBrush, path);
            }

            if (leftAccentColor is Color accent)
            {
                Region prevClip = g.Clip;
                g.SetClip(path, CombineMode.Intersect);
                using (var accentBrush = new SolidBrush(accent))
                {
                    g.FillRectangle(accentBrush, new Rectangle(cardRect.Left, cardRect.Top, 5, cardRect.Height + 1));
                }

                g.Clip = prevClip;
            }

            using var borderPen = new Pen(borderColor, borderWidth);
            g.DrawPath(borderPen, path);
        }
        finally
        {
            g.SmoothingMode = prevSmooth;
        }
    }

    public static void DrawPillBadge(
        Graphics g,
        Rectangle rect,
        Color fillColor,
        Color? borderColor,
        string text,
        Font font,
        Color textColor)
    {
        if (rect.Width <= 4 || rect.Height <= 4)
        {
            return;
        }

        SmoothingMode prevSmooth = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            int radius = rect.Height / 2;
            using GraphicsPath path = CreateRoundedPath(rect, radius);
            using (var fill = new SolidBrush(fillColor))
            {
                g.FillPath(fill, path);
            }

            if (borderColor is Color bc)
            {
                using var pen = new Pen(bc, 1f);
                g.DrawPath(pen, path);
            }

            TextRenderer.DrawText(
                g,
                text,
                font,
                rect,
                textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
        finally
        {
            g.SmoothingMode = prevSmooth;
        }
    }
}

public enum ModernButtonKind
{
    Secondary,
    Primary,
    Danger,
    AutoPrimary,
    Subtle
}

/// <summary>
/// 现代圆角扁平按钮（保留完整 WinForms <see cref="Button"/> 键盘焦点、助记键与无障碍语义，消除老旧灰框与 (&amp;X) 视觉杂音）。
/// </summary>
public sealed class ModernButton : Button
{
    private bool _isHovered;
    private bool _isPressed;
    private ModernButtonKind _kind;

    public ModernButton(ModernButtonKind kind = ModernButtonKind.Secondary)
    {
        _kind = kind;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);

        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        UseMnemonic = true;
        Cursor = Cursors.Hand;
        MinimumSize = new Size(104, 36);
        Padding = new Padding(16, 6, 16, 6);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ModernButtonKind Kind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                Invalidate();
            }
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        string clean = UiGraphics.StripMnemonicForDisplay(Text);
        using Font measureFont = GetEffectiveFont();
        Size textSize = TextRenderer.MeasureText(
            string.IsNullOrEmpty(clean) ? "按钮" : clean,
            measureFont,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        int w = Math.Max(MinimumSize.Width, textSize.Width + Padding.Horizontal + 12);
        int h = Math.Max(MinimumSize.Height, textSize.Height + Padding.Vertical + 6);
        return new Size(w, h);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        _isPressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        base.OnMouseDown(mevent);
        if (mevent.Button == MouseButtons.Left)
        {
            _isPressed = true;
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        base.OnMouseUp(mevent);
        _isPressed = false;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Parent?.PerformLayout();
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        Graphics g = pevent.Graphics;
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.HeaderFooterBack);
        g.Clear(parentBack);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        ModernButtonKind effective = ResolveEffectiveKind();
        (Color fill, Color border, Color fore) = GetPalette(effective);

        var rect = new Rectangle(1, 1, Math.Max(4, Width - 3), Math.Max(4, Height - 3));
        using (GraphicsPath path = UiGraphics.CreateRoundedPath(rect, 8))
        {
            using (var brush = new SolidBrush(fill))
            {
                g.FillPath(brush, path);
            }

            using (var pen = new Pen(border, 1f))
            {
                g.DrawPath(pen, path);
            }
        }

        if (Focused && Enabled)
        {
            var focusRect = Rectangle.Inflate(rect, -2, -2);
            Color focusColor = effective is ModernButtonKind.Primary or ModernButtonKind.Danger
                ? Color.FromArgb(210, 255, 255, 255)
                : UiTheme.BrandAccent;
            using GraphicsPath focusPath = UiGraphics.CreateRoundedPath(focusRect, 6);
            using var focusPen = new Pen(focusColor, 1.5f) { DashStyle = DashStyle.Dot };
            g.DrawPath(focusPen, focusPath);
        }

        string display = UiGraphics.StripMnemonicForDisplay(Text);
        using Font drawFont = GetEffectiveFont();
        TextRenderer.DrawText(
            g,
            display,
            drawFont,
            rect,
            fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private Font GetEffectiveFont()
    {
        ModernButtonKind eff = ResolveEffectiveKind();
        bool bold = Font.Bold || eff is ModernButtonKind.Primary or ModernButtonKind.Danger;
        return new Font(Font.FontFamily, Font.Size, bold ? FontStyle.Bold : FontStyle.Regular);
    }

    private ModernButtonKind ResolveEffectiveKind()
    {
        if (_kind != ModernButtonKind.AutoPrimary)
        {
            return _kind;
        }

        string t = Text ?? string.Empty;
        if (t.Contains("清空", StringComparison.Ordinal)
            || t.Contains("删除", StringComparison.Ordinal)
            || t.Contains("覆盖", StringComparison.Ordinal))
        {
            return ModernButtonKind.Danger;
        }

        return ModernButtonKind.Primary;
    }

    private (Color Fill, Color Border, Color Fore) GetPalette(ModernButtonKind kind)
    {
        if (!Enabled)
        {
            return kind is ModernButtonKind.Primary or ModernButtonKind.Danger
                ? (Color.FromArgb(203, 213, 225), Color.FromArgb(203, 213, 225), Color.FromArgb(248, 250, 252))
                : (Color.FromArgb(248, 250, 252), UiTheme.DividerLine, UiTheme.TextMuted);
        }

        return kind switch
        {
            ModernButtonKind.Primary => _isPressed
                ? (UiTheme.BrandAccentPressed, UiTheme.BrandAccentPressed, Color.White)
                : _isHovered
                    ? (UiTheme.BrandAccentHover, UiTheme.BrandAccentHover, Color.White)
                    : (UiTheme.BrandAccent, UiTheme.BrandAccent, Color.White),

            ModernButtonKind.Danger => _isPressed
                ? (UiTheme.DangerAccentPressed, UiTheme.DangerAccentPressed, Color.White)
                : _isHovered
                    ? (UiTheme.DangerAccentHover, UiTheme.DangerAccentHover, Color.White)
                    : (UiTheme.DangerAccent, UiTheme.DangerAccent, Color.White),

            ModernButtonKind.Subtle => _isPressed
                ? (Color.FromArgb(226, 232, 240), UiTheme.DividerLine, UiTheme.TextPrimary)
                : _isHovered
                    ? (Color.FromArgb(235, 240, 247), UiTheme.CardHoverBorder, UiTheme.TextPrimary)
                    : (Color.FromArgb(241, 245, 249), UiTheme.DividerLine, UiTheme.TextPrimary),

            _ => _isPressed
                ? (Color.FromArgb(226, 232, 240), Color.FromArgb(148, 163, 184), UiTheme.TextPrimary)
                : _isHovered
                    ? (Color.FromArgb(248, 250, 252), Color.FromArgb(148, 163, 184), UiTheme.TextPrimary)
                    : (Color.White, Color.FromArgb(203, 213, 225), UiTheme.TextPrimary),
        };
    }
}

/// <summary>
/// 圆角卡片容器（彻底替代生硬黑框 <c>BorderStyle.FixedSingle</c>）。
/// </summary>
public class ModernCardPanel : Panel
{
    private Color _cardFillColor = UiTheme.CardBack;
    private Color _borderColor = UiTheme.CardBorder;
    private Color? _leftAccentColor;
    private int _cornerRadius = 10;
    private float _borderWidth = 1f;

    public ModernCardPanel()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);

        BorderStyle = BorderStyle.None;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(16, 12, 16, 12);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CardFillColor
    {
        get => _cardFillColor;
        set
        {
            _cardFillColor = value;
            BackColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor
    {
        get => _borderColor;
        set
        {
            _borderColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? LeftAccentColor
    {
        get => _leftAccentColor;
        set
        {
            _leftAccentColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius
    {
        get => _cornerRadius;
        set
        {
            _cornerRadius = Math.Max(0, value);
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float BorderWidth
    {
        get => _borderWidth;
        set
        {
            _borderWidth = Math.Max(1f, value);
            Invalidate();
        }
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if (e.Control is Label lbl && lbl.Dock == DockStyle.None && lbl.Location == Point.Empty)
        {
            lbl.Dock = DockStyle.Top;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(
            e.Graphics,
            ClientRectangle,
            _cornerRadius,
            _cardFillColor,
            _borderColor,
            _leftAccentColor,
            _borderWidth);
    }
}

/// <summary>
/// 圆角卡片式 <see cref="TableLayoutPanel"/> 容器。
/// </summary>
public sealed class ModernCardTable : TableLayoutPanel
{
    private Color _cardFillColor = UiTheme.CardBack;
    private Color _borderColor = UiTheme.CardBorder;
    private Color? _leftAccentColor;
    private int _cornerRadius = 10;
    private float _borderWidth = 1f;

    public ModernCardTable()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BorderStyle = BorderStyle.None;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(16, 12, 16, 12);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color CardFillColor
    {
        get => _cardFillColor;
        set
        {
            _cardFillColor = value;
            BackColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor
    {
        get => _borderColor;
        set
        {
            _borderColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? LeftAccentColor
    {
        get => _leftAccentColor;
        set
        {
            _leftAccentColor = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius
    {
        get => _cornerRadius;
        set
        {
            _cornerRadius = Math.Max(0, value);
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float BorderWidth
    {
        get => _borderWidth;
        set
        {
            _borderWidth = Math.Max(1f, value);
            Invalidate();
        }
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if (e.Control is Label lbl && lbl.Dock == DockStyle.None && lbl.Location == Point.Empty)
        {
            lbl.Dock = DockStyle.Top;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(
            e.Graphics,
            ClientRectangle,
            _cornerRadius,
            _cardFillColor,
            _borderColor,
            _leftAccentColor,
            _borderWidth);
    }
}

public enum FeatureIconKind
{
    BrandShieldDrive,
    ShieldCheck,
    UsbDrive,
    ArchiveBox,
    SafeInspect,
    Toolbox,
    OfflineBackup,
    BootRepair,
    FolderBrowse,
    UnlockKey,
    DriverChip,
    RescanRefresh,
    DiagnosticsDoc,
    ModeARestore,
    ModeBWipe,
    PowerRestart,
    PowerOff,
    GuidePrint,
    WarningShield,
    CheckCircle,
    InfoCircle,
    CloudDownload,
    ImportFolder
}

/// <summary>
/// 首页与功能入口的高精度矢量图标徽章（纯 GDI+ 抗锯齿绘制，零外部图标资源依赖）。
/// </summary>
public sealed class FeatureIconBadge : Control
{
    private readonly FeatureIconKind _kind;

    public FeatureIconBadge(FeatureIconKind kind, int size = 46)
    {
        _kind = kind;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);
        TabStop = false;
        Size = new Size(size, size);
        MinimumSize = new Size(size, size);
        MaximumSize = new Size(size, size);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CardBack));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var tileRect = new Rectangle(1, 1, Width - 3, Height - 3);
        DrawGlyphInRect(g, tileRect, _kind, Enabled);
    }

    public static void DrawGlyphInRect(Graphics g, Rectangle tileRect, FeatureIconKind kind, bool enabled = true)
    {
        if (tileRect.Width <= 8 || tileRect.Height <= 8)
        {
            return;
        }

        int radius = Math.Max(10, tileRect.Width / 4);
        Color mutedBg = Color.FromArgb(241, 245, 249);
        Color mutedFg = Color.FromArgb(148, 163, 184);

        switch (kind)
        {
            case FeatureIconKind.BrandShieldDrive:
            {
                using GraphicsPath tilePath = UiGraphics.CreateRoundedPath(tileRect, radius);
                using var grad = new LinearGradientBrush(
                    tileRect,
                    enabled ? Color.FromArgb(59, 130, 246) : mutedFg,
                    enabled ? Color.FromArgb(29, 78, 216) : mutedFg,
                    LinearGradientMode.ForwardDiagonal);
                g.FillPath(grad, tilePath);
                DrawShieldGlyph(g, tileRect, Color.White, fill: true, drawCheck: false);
                var drv = new Rectangle(tileRect.Left + (tileRect.Width * 52 / 100), tileRect.Top + (tileRect.Height * 56 / 100), tileRect.Width * 30 / 100, tileRect.Height * 22 / 100);
                using var bluePen = new Pen(Color.FromArgb(29, 78, 216), 1.6f);
                using var whiteBrush = new SolidBrush(Color.White);
                g.FillRectangle(whiteBrush, drv);
                g.DrawRectangle(bluePen, drv);
                break;
            }

            case FeatureIconKind.ShieldCheck:
            case FeatureIconKind.ModeARestore:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(219, 234, 254) : mutedBg);
                DrawShieldGlyph(g, tileRect, enabled ? UiTheme.BrandAccent : mutedFg, fill: true, drawCheck: true);
                break;
            }

            case FeatureIconKind.SafeInspect:
            case FeatureIconKind.CheckCircle:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(209, 250, 229) : mutedBg);
                DrawShieldGlyph(g, tileRect, enabled ? Color.FromArgb(5, 150, 105) : mutedFg, fill: true, drawCheck: true);
                break;
            }

            case FeatureIconKind.ModeBWipe:
            case FeatureIconKind.WarningShield:
            {
                FillSoftTile(g, tileRect, radius, enabled ? UiTheme.DangerBannerBack : mutedBg);
                DrawShieldGlyph(g, tileRect, enabled ? UiTheme.DangerAccent : mutedFg, fill: true, drawCheck: false);
                float cx = tileRect.Left + (tileRect.Width / 2f);
                using var warnPen = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(warnPen, cx, tileRect.Top + (tileRect.Height * 0.36f), cx, tileRect.Top + (tileRect.Height * 0.56f));
                using var dotBrush = new SolidBrush(Color.White);
                g.FillEllipse(dotBrush, cx - 1.8f, tileRect.Top + (tileRect.Height * 0.62f), 3.6f, 3.6f);
                break;
            }

            case FeatureIconKind.UsbDrive:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(204, 251, 241) : mutedBg);
                Color teal = enabled ? Color.FromArgb(13, 148, 136) : mutedFg;
                int cx = tileRect.Left + (tileRect.Width / 2);
                int plugW = Math.Max(10, tileRect.Width * 28 / 100);
                int plugH = Math.Max(7, tileRect.Height * 16 / 100);
                int bodyW = Math.Max(14, tileRect.Width * 38 / 100);
                int bodyH = Math.Max(16, tileRect.Height * 38 / 100);
                int topY = tileRect.Top + (tileRect.Height * 22 / 100);

                using var plugPen = new Pen(teal, 1.8f);
                g.DrawRectangle(plugPen, cx - (plugW / 2), topY, plugW, plugH);
                g.DrawLine(plugPen, cx - 3, topY + 3, cx - 3, topY + plugH - 2);
                g.DrawLine(plugPen, cx + 3, topY + 3, cx + 3, topY + plugH - 2);

                var bodyRect = new Rectangle(cx - (bodyW / 2), topY + plugH, bodyW, bodyH);
                using GraphicsPath bodyPath = UiGraphics.CreateRoundedPath(bodyRect, 4);
                using var bodyBrush = new SolidBrush(teal);
                g.FillPath(bodyBrush, bodyPath);
                break;
            }

            case FeatureIconKind.OfflineBackup:
            case FeatureIconKind.CloudDownload:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(219, 234, 254) : mutedBg);
                Color fg = enabled ? UiTheme.BrandAccent : mutedFg;
                float cx = tileRect.Left + (tileRect.Width / 2f);
                float cy = tileRect.Top + (tileRect.Height / 2f);
                using var pen = new Pen(fg, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                bool down = kind == FeatureIconKind.CloudDownload;
                float topY = cy - (tileRect.Height * 0.22f);
                float botY = cy + (tileRect.Height * 0.14f);
                g.DrawLine(pen, cx, topY, cx, botY);
                if (down)
                {
                    g.DrawLines(pen, [new PointF(cx - 7, botY - 6), new PointF(cx, botY), new PointF(cx + 7, botY - 6)]);
                }
                else
                {
                    g.DrawLines(pen, [new PointF(cx - 7, topY + 6), new PointF(cx, topY), new PointF(cx + 7, topY + 6)]);
                }

                g.DrawLine(pen, cx - 11, cy + (tileRect.Height * 0.24f), cx + 11, cy + (tileRect.Height * 0.24f));
                break;
            }

            case FeatureIconKind.BootRepair:
            case FeatureIconKind.Toolbox:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(224, 231, 255) : mutedBg);
                Color fg = enabled ? Color.FromArgb(67, 56, 202) : mutedFg;
                float cx = tileRect.Left + (tileRect.Width / 2f);
                float cy = tileRect.Top + (tileRect.Height / 2f);
                float r = tileRect.Width * 0.22f;
                using var pen = new Pen(fg, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, 40, 280);
                g.DrawLine(pen, cx, cy - r - 3, cx, cy - 2);
                break;
            }

            case FeatureIconKind.FolderBrowse:
            case FeatureIconKind.ImportFolder:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(254, 243, 199) : mutedBg);
                Color fg = enabled ? Color.FromArgb(217, 119, 6) : mutedFg;
                int w = Math.Max(18, tileRect.Width * 52 / 100);
                int h = Math.Max(14, tileRect.Height * 38 / 100);
                int left = tileRect.Left + ((tileRect.Width - w) / 2);
                int top = tileRect.Top + ((tileRect.Height - h) / 2) + 2;
                using var brush = new SolidBrush(fg);
                g.FillRectangle(brush, left, top - 4, w * 45 / 100, 5);
                using GraphicsPath folderPath = UiGraphics.CreateRoundedPath(new Rectangle(left, top, w, h), 3);
                g.FillPath(brush, folderPath);
                break;
            }

            case FeatureIconKind.UnlockKey:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(254, 243, 199) : mutedBg);
                Color fg = enabled ? Color.FromArgb(180, 83, 9) : mutedFg;
                int cx = tileRect.Left + (tileRect.Width / 2);
                int cy = tileRect.Top + (tileRect.Height / 2);
                int bw = Math.Max(16, tileRect.Width * 40 / 100);
                int bh = Math.Max(12, tileRect.Height * 30 / 100);
                using var pen = new Pen(fg, 2.2f);
                g.DrawArc(pen, cx - (bw / 3), cy - bh + 1, (bw * 2) / 3, bh, 180, 180);
                using GraphicsPath lockBody = UiGraphics.CreateRoundedPath(new Rectangle(cx - (bw / 2), cy - 2, bw, bh), 3);
                using var b = new SolidBrush(fg);
                g.FillPath(b, lockBody);
                break;
            }

            case FeatureIconKind.DriverChip:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(237, 233, 254) : mutedBg);
                Color fg = enabled ? Color.FromArgb(109, 40, 217) : mutedFg;
                int sz = Math.Max(16, tileRect.Width * 40 / 100);
                var core = new Rectangle(tileRect.Left + ((tileRect.Width - sz) / 2), tileRect.Top + ((tileRect.Height - sz) / 2), sz, sz);
                using var pen = new Pen(fg, 2f);
                using GraphicsPath p = UiGraphics.CreateRoundedPath(core, 3);
                g.DrawPath(pen, p);
                g.DrawLine(pen, core.Left + 4, core.Top - 4, core.Left + 4, core.Top);
                g.DrawLine(pen, core.Right - 4, core.Top - 4, core.Right - 4, core.Top);
                g.DrawLine(pen, core.Left + 4, core.Bottom, core.Left + 4, core.Bottom + 4);
                g.DrawLine(pen, core.Right - 4, core.Bottom, core.Right - 4, core.Bottom + 4);
                g.DrawLine(pen, core.Left - 4, core.Top + 4, core.Left, core.Top + 4);
                g.DrawLine(pen, core.Left - 4, core.Bottom - 4, core.Left, core.Bottom - 4);
                g.DrawLine(pen, core.Right, core.Top + 4, core.Right + 4, core.Top + 4);
                g.DrawLine(pen, core.Right, core.Bottom - 4, core.Right + 4, core.Bottom - 4);
                break;
            }

            case FeatureIconKind.RescanRefresh:
            case FeatureIconKind.PowerRestart:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(224, 242, 254) : mutedBg);
                Color fg = enabled ? Color.FromArgb(2, 132, 199) : mutedFg;
                float cx = tileRect.Left + (tileRect.Width / 2f);
                float cy = tileRect.Top + (tileRect.Height / 2f);
                float r = tileRect.Width * 0.22f;
                using var pen = new Pen(fg, 2.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, -45, 290);
                g.DrawLines(pen, [new PointF(cx + r - 5, cy - r - 1), new PointF(cx + r + 1, cy - r + 4), new PointF(cx + r - 5, cy - r + 6)]);
                break;
            }

            case FeatureIconKind.PowerOff:
            {
                FillSoftTile(g, tileRect, radius, enabled ? UiTheme.DangerBannerBack : mutedBg);
                Color fg = enabled ? UiTheme.DangerAccent : mutedFg;
                float cx = tileRect.Left + (tileRect.Width / 2f);
                float cy = tileRect.Top + (tileRect.Height / 2f);
                float r = tileRect.Width * 0.22f;
                using var pen = new Pen(fg, 2.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(pen, cx - r, cy - r, r * 2, r * 2, -55, 290);
                g.DrawLine(pen, cx, cy - r - 3, cx, cy - 1);
                break;
            }

            case FeatureIconKind.DiagnosticsDoc:
            case FeatureIconKind.GuidePrint:
            case FeatureIconKind.InfoCircle:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(241, 245, 249) : mutedBg);
                Color fg = enabled ? Color.FromArgb(51, 65, 85) : mutedFg;
                int w = Math.Max(16, tileRect.Width * 42 / 100);
                int h = Math.Max(20, tileRect.Height * 50 / 100);
                var docRect = new Rectangle(tileRect.Left + ((tileRect.Width - w) / 2), tileRect.Top + ((tileRect.Height - h) / 2), w, h);
                using var pen = new Pen(fg, 2f);
                using GraphicsPath p = UiGraphics.CreateRoundedPath(docRect, 3);
                g.DrawPath(pen, p);
                g.DrawLine(pen, docRect.Left + 4, docRect.Top + 7, docRect.Right - 4, docRect.Top + 7);
                g.DrawLine(pen, docRect.Left + 4, docRect.Top + 12, docRect.Right - 4, docRect.Top + 12);
                g.DrawLine(pen, docRect.Left + 4, docRect.Top + 17, docRect.Right - 7, docRect.Top + 17);
                break;
            }

            case FeatureIconKind.ArchiveBox:
            default:
            {
                FillSoftTile(g, tileRect, radius, enabled ? Color.FromArgb(241, 245, 249) : mutedBg);
                Color slate = enabled ? Color.FromArgb(71, 85, 105) : mutedFg;
                int w = Math.Max(18, tileRect.Width * 48 / 100);
                int h = Math.Max(14, tileRect.Height * 36 / 100);
                int left = tileRect.Left + ((tileRect.Width - w) / 2);
                int top = tileRect.Top + ((tileRect.Height - h) / 2) + 2;

                using var brush = new SolidBrush(slate);
                using var whitePen = new Pen(Color.White, 1.8f);
                var lidRect = new Rectangle(left - 1, top - 5, w + 2, 5);
                var boxRect = new Rectangle(left, top + 1, w, h - 2);
                g.FillRectangle(brush, lidRect);
                using GraphicsPath boxPath = UiGraphics.CreateRoundedPath(boxRect, 3);
                g.FillPath(brush, boxPath);
                int handleW = Math.Max(6, w / 3);
                g.DrawLine(whitePen, left + ((w - handleW) / 2), top + (h / 2), left + ((w + handleW) / 2), top + (h / 2));
                break;
            }
        }
    }

    private static void FillSoftTile(Graphics g, Rectangle rect, int radius, Color fill)
    {
        using GraphicsPath path = UiGraphics.CreateRoundedPath(rect, radius);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, path);
    }

    private static void DrawShieldGlyph(Graphics g, Rectangle tile, Color color, bool fill, bool drawCheck)
    {
        float cx = tile.Left + (tile.Width / 2f);
        float top = tile.Top + (tile.Height * 0.22f);
        float bottom = tile.Top + (tile.Height * 0.78f);
        float halfW = tile.Width * 0.23f;

        using var shield = new GraphicsPath();
        shield.AddLines(
        [
            new PointF(cx, top),
            new PointF(cx + halfW, top + (tile.Height * 0.08f)),
            new PointF(cx + halfW, top + (tile.Height * 0.30f)),
            new PointF(cx, bottom),
            new PointF(cx - halfW, top + (tile.Height * 0.30f)),
            new PointF(cx - halfW, top + (tile.Height * 0.08f)),
        ]);
        shield.CloseFigure();

        if (fill)
        {
            using var b = new SolidBrush(color);
            g.FillPath(b, shield);
        }
        else
        {
            using var p = new Pen(color, 2f);
            g.DrawPath(p, shield);
        }

        if (drawCheck)
        {
            float cy = (top + bottom) * 0.50f;
            using var checkPen = new Pen(Color.White, 2.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(
                checkPen,
                [
                    new PointF(cx - (halfW * 0.42f), cy),
                    new PointF(cx - (halfW * 0.08f), cy + (halfW * 0.34f)),
                    new PointF(cx + (halfW * 0.48f), cy - (halfW * 0.28f))
                ]);
        }
    }
}

/// <summary>
/// WinForms 多行中文自动折行与高 DPI（100%～200%）防裁切布局辅助器。
/// </summary>
public static class UiLayoutHelper
{
    public static void AttachAutoScrollReflow(ScrollableControl scrollHost)
    {
        ArgumentNullException.ThrowIfNull(scrollHost);

        void Reflow()
        {
            if (scrollHost.IsDisposed || scrollHost.ClientSize.Width <= 40)
            {
                return;
            }

            int scrollReserve = scrollHost.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 4;
            int usableWidth = Math.Max(
                200,
                scrollHost.ClientSize.Width - scrollHost.Padding.Horizontal - scrollReserve - 4);

            scrollHost.SuspendLayout();
            try
            {
                foreach (Control topChild in scrollHost.Controls)
                {
                    SyncWrappingTextWidths(topChild, usableWidth);
                }
            }
            finally
            {
                scrollHost.ResumeLayout(performLayout: true);
            }
        }

        scrollHost.SizeChanged += (_, _) => Reflow();
        scrollHost.FontChanged += (_, _) => Reflow();
        scrollHost.ControlAdded += (_, _) => Reflow();
    }

    public static void SyncWrappingTextWidths(Control control, int parentAvailableWidth)
    {
        if (control is null || control.IsDisposed || parentAvailableWidth <= 40)
        {
            return;
        }

        int selfMaxWidth = Math.Max(80, parentAvailableWidth - control.Margin.Horizontal);

        if (control is Label or CheckBox or RadioButton)
        {
            if (control.AutoSize)
            {
                Size targetMax = new(selfMaxWidth, 0);
                if (control.MaximumSize != targetMax)
                {
                    control.MaximumSize = targetMax;
                }
            }

            return;
        }

        int borderAllowance = control is UserControl or ModernCardPanel or ModernCardTable or Panel { BorderStyle: not BorderStyle.None } or TableLayoutPanel { BorderStyle: not BorderStyle.None }
            ? 4
            : 0;
        int innerWidth = Math.Max(80, selfMaxWidth - control.Padding.Horizontal - borderAllowance);

        if (control is TableLayoutPanel tlp && tlp.ColumnCount == 2 && tlp.Controls.Count >= 2)
        {
            Control? col0 = tlp.GetControlFromPosition(0, 0);
            int col0W = col0 is not null && tlp.ColumnStyles.Count > 0 && tlp.ColumnStyles[0].SizeType == SizeType.AutoSize
                ? col0.PreferredSize.Width + col0.Margin.Horizontal + 8
                : 0;

            foreach (Control child in tlp.Controls)
            {
                int col = tlp.GetColumn(child);
                int span = tlp.GetColumnSpan(child);
                int cellW = (span >= 2 || col0W == 0)
                    ? innerWidth
                    : (col == 0 ? Math.Max(80, col0W) : Math.Max(80, innerWidth - col0W));
                SyncWrappingTextWidths(child, cellW);
            }

            return;
        }

        if (control is FlowLayoutPanel)
        {
            foreach (Control child in control.Controls)
            {
                if (child is Label or CheckBox or RadioButton)
                {
                    SyncWrappingTextWidths(child, innerWidth);
                }
            }

            return;
        }

        foreach (Control child in control.Controls)
        {
            SyncWrappingTextWidths(child, innerWidth);
        }
    }

    public static void ClampFormToWorkingArea(Form form)
    {
        if (form is null || form.IsDisposed)
        {
            return;
        }

        Rectangle work = Screen.FromControl(form).WorkingArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return;
        }

        if (form.MinimumSize.Width > work.Width || form.MinimumSize.Height > work.Height)
        {
            form.MinimumSize = new Size(
                Math.Min(form.MinimumSize.Width, work.Width),
                Math.Min(form.MinimumSize.Height, work.Height));
        }

        if (form.Width > work.Width || form.Height > work.Height)
        {
            form.Size = new Size(
                Math.Min(form.Width, work.Width),
                Math.Min(form.Height, work.Height));
        }
    }
}

/// <summary>
/// 双端共用向导外壳控件（PLAN.md §1.5、TASKS.md T15）。
/// 顶部内嵌与原型图 2 一致的圆角胶囊步骤指示条（Stepper Pill Bar），中间为自适应内容区，底部为现代圆角按钮操作栏。
/// </summary>
public sealed partial class WizardShellControl : UserControl
{
    [GeneratedRegex(@"第\s*(\d+)\s*(?:/|步\s*[（(]?\s*共)\s*(\d+)\s*步\s*[）)]?[：:\s]*(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedStepRegex();

    private readonly StepperHeaderCard _stepperHeader;
    private string _headerTitle = "SysBack";
    private string _rawStepText = string.Empty;
    private IReadOnlyList<string>? _explicitStepTitles;
    private int _explicitActiveStepOneBased;

    public WizardShellControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = Size.Empty;
        BackColor = UiTheme.CanvasBack;

        var topHost = new Panel
        {
            Dock = DockStyle.Top,
            Height = 70,
            Padding = new Padding(22, 12, 22, 4),
            BackColor = UiTheme.CanvasBack,
        };

        _stepperHeader = new StepperHeaderCard
        {
            Dock = DockStyle.Fill,
        };
        topHost.Controls.Add(_stepperHeader);

        var bottomDivider = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 1,
            BackColor = UiTheme.DividerLine,
        };

        FooterPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Padding = new Padding(22, 10, 22, 12),
            BackColor = UiTheme.HeaderFooterBack,
        };
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        CancelButton = CreateActionButton("取消(&C)", tabIndex: 0, kind: ModernButtonKind.Secondary);
        BackButton = CreateActionButton("上一步(&B)", tabIndex: 1, kind: ModernButtonKind.Secondary);
        NextButton = CreateActionButton("下一步(&N)", tabIndex: 2, kind: ModernButtonKind.AutoPrimary);

        FooterPanel.Controls.Add(CancelButton, 0, 0);
        FooterPanel.Controls.Add(new Panel { Width = 1, Height = 1, Margin = Padding.Empty }, 1, 0);
        FooterPanel.Controls.Add(BackButton, 2, 0);
        FooterPanel.Controls.Add(NextButton, 3, 0);

        BodyPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.CanvasBack,
            Padding = new Padding(22, 8, 22, 10),
        };
        UiLayoutHelper.AttachAutoScrollReflow(BodyPanel);

        FontChanged += (_, _) =>
        {
            topHost.Height = Math.Max(66, (Font.Height * 3) + 16);
            FooterPanel.PerformLayout();
            RefreshStepperHeader();
        };

        Controls.Add(BodyPanel);
        Controls.Add(topHost);
        Controls.Add(bottomDivider);
        Controls.Add(FooterPanel);
        RefreshStepperHeader();
    }

    public Panel BodyPanel { get; }

    public TableLayoutPanel FooterPanel { get; }

    public Button CancelButton { get; }

    public Button BackButton { get; }

    public Button NextButton { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string HeaderTitle
    {
        get => _headerTitle;
        set
        {
            _headerTitle = value ?? string.Empty;
            RefreshStepperHeader();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string StepText
    {
        get => _rawStepText;
        set
        {
            _rawStepText = value ?? string.Empty;
            RefreshStepperHeader();
        }
    }

    /// <summary>显式配置横向胶囊步骤条（例如 ["准备启动文件", "选择 U 盘", "确认制作"]）。</summary>
    public void SetStepDefinitions(IReadOnlyList<string>? stepTitles, int activeStepOneBased = 1)
    {
        _explicitStepTitles = stepTitles;
        _explicitActiveStepOneBased = activeStepOneBased;
        RefreshStepperHeader();
    }

    /// <summary>配置确认页防误触焦点：清空窗体默认回车按钮并将键盘焦点锁定在“取消”。</summary>
    public void ApplyConfirmationPageSafety(Form? hostForm = null)
    {
        Form? targetForm = hostForm ?? FindForm();
        if (targetForm is not null)
        {
            targetForm.AcceptButton = null;
        }

        ActiveControl = CancelButton;
        if (targetForm is not null && targetForm.Controls.Contains(this))
        {
            targetForm.ActiveControl = this;
        }

        CancelButton.Select();
    }

    /// <summary>执行或写盘正式开始后立即隐藏并禁用“上一步”与“下一步”（§1.5 流程第 3 项）。</summary>
    public void LockNavigationDuringWrite()
    {
        BackButton.Enabled = false;
        BackButton.Visible = false;
        NextButton.Enabled = false;
        NextButton.Visible = false;
    }

    private void RefreshStepperHeader()
    {
        if (_explicitStepTitles is { Count: > 0 } explicitSteps && _explicitActiveStepOneBased > 0)
        {
            _stepperHeader.UpdateState(_headerTitle, _rawStepText, explicitSteps, _explicitActiveStepOneBased);
            return;
        }

        Match m = NumberedStepRegex().Match(_rawStepText);
        if (m.Success
            && int.TryParse(m.Groups[1].Value, out int cur)
            && int.TryParse(m.Groups[2].Value, out int total)
            && total is >= 2 and <= 6
            && cur >= 1
            && cur <= total)
        {
            string activeDesc = m.Groups[3].Value.Trim();
            var generated = new string[total];
            for (int i = 0; i < total; i++)
            {
                int num = i + 1;
                generated[i] = (num == cur && !string.IsNullOrEmpty(activeDesc))
                    ? activeDesc
                    : $"步骤 {num}";
            }

            _stepperHeader.UpdateState(_headerTitle, _rawStepText, generated, cur);
            return;
        }

        _stepperHeader.UpdateState(_headerTitle, _rawStepText, steps: null, activeOneBased: 0);
    }

    private static ModernButton CreateActionButton(string text, int tabIndex, ModernButtonKind kind) =>
        new(kind)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 36),
            Padding = new Padding(16, 6, 16, 6),
            Margin = new Padding(tabIndex == 0 ? 0 : 8, 0, 0, 0),
            Text = text,
            TabIndex = tabIndex,
        };

    private sealed class StepperHeaderCard : Control
    {
        private string _title = string.Empty;
        private string _subtitle = string.Empty;
        private IReadOnlyList<string>? _steps;
        private int _activeOneBased;

        public StepperHeaderCard()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint,
                true);
            TabStop = false;
        }

        public void UpdateState(string title, string subtitle, IReadOnlyList<string>? steps, int activeOneBased)
        {
            _title = title;
            _subtitle = subtitle;
            _steps = steps;
            _activeOneBased = activeOneBased;
            AccessibleName = string.IsNullOrWhiteSpace(subtitle) ? title : $"{title} - {subtitle}";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            UiGraphics.DrawRoundedCard(g, ClientRectangle, 10, Color.White, UiTheme.CardBorder);

            if (_steps is { Count: >= 2 } steps && _activeOneBased >= 1)
            {
                DrawHorizontalStepper(g, steps, _activeOneBased);
                return;
            }

            // Single-line / non-stepped header (e.g. Completed, Executing, Error, Backup Manager, More Tools)
            using var titleFont = new Font(Font.FontFamily, Font.Size * 1.12f, FontStyle.Bold);
            var inner = Rectangle.Inflate(ClientRectangle, -16, -6);

            if (string.IsNullOrWhiteSpace(_subtitle))
            {
                TextRenderer.DrawText(
                    g,
                    _title,
                    titleFont,
                    inner,
                    UiTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            else
            {
                Size titleSz = TextRenderer.MeasureText(g, _title, titleFont, inner.Size, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                var titleRect = new Rectangle(inner.Left, inner.Top, Math.Min(inner.Width, titleSz.Width + 8), inner.Height);
                TextRenderer.DrawText(
                    g,
                    _title,
                    titleFont,
                    titleRect,
                    UiTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                int subLeft = titleRect.Right + 12;
                if (subLeft < inner.Right - 40)
                {
                    using var divPen = new Pen(UiTheme.DividerLine, 1f);
                    g.DrawLine(divPen, titleRect.Right + 4, inner.Top + 8, titleRect.Right + 4, inner.Bottom - 8);
                    var subRect = new Rectangle(subLeft, inner.Top, inner.Right - subLeft, inner.Height);
                    TextRenderer.DrawText(
                        g,
                        _subtitle,
                        Font,
                        subRect,
                        UiTheme.TextSecondary,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }

        private void DrawHorizontalStepper(Graphics g, IReadOnlyList<string> steps, int activeOneBased)
        {
            var inner = Rectangle.Inflate(ClientRectangle, -16, -6);
            using var boldFont = new Font(Font.FontFamily, Font.Size, FontStyle.Bold);
            using var regFont = new Font(Font.FontFamily, Font.Size, FontStyle.Regular);

            // Left title badge + centered/right horizontal pill stepper
            Size titleMeasure = TextRenderer.MeasureText(g, _title, boldFont, inner.Size, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int titleW = Math.Min(inner.Width / 3, titleMeasure.Width + 8);
            var titleRect = new Rectangle(inner.Left, inner.Top, titleW, inner.Height);
            TextRenderer.DrawText(
                g,
                _title,
                boldFont,
                titleRect,
                UiTheme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            int stepperLeft = titleRect.Right + 16;
            int availW = Math.Max(100, inner.Right - stepperLeft);

            // Measure each step item width
            int count = steps.Count;
            var itemLabels = new string[count];
            var itemWidths = new int[count];
            int totalItemsW = 0;
            int pillH = Math.Min(inner.Height - 4, Math.Max(28, Font.Height + 12));

            for (int i = 0; i < count; i++)
            {
                string raw = steps[i].Trim();
                bool hasNumPrefix = raw.Length >= 2 && char.IsAsciiDigit(raw[0]) && raw[1] is '.' or '、';
                string label = hasNumPrefix ? raw : $"{i + 1}. {raw}";
                itemLabels[i] = label;

                bool isActive = (i + 1) == activeOneBased;
                Size sz = TextRenderer.MeasureText(
                    g,
                    label,
                    isActive ? boldFont : regFont,
                    new Size(availW, pillH),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int iconAllowance = isActive ? 28 : 26;
                itemWidths[i] = Math.Min(availW / count + 60, sz.Width + iconAllowance);
                totalItemsW += itemWidths[i];
            }

            int connectorGap = count > 1
                ? Math.Clamp((availW - totalItemsW) / (count - 1), 10, 44)
                : 0;
            int totalStepperW = totalItemsW + (connectorGap * Math.Max(0, count - 1));
            int startX = stepperLeft + Math.Max(0, (availW - totalStepperW) / 2);
            int centerY = inner.Top + (inner.Height / 2);

            int x = startX;
            for (int i = 0; i < count; i++)
            {
                int stepNum = i + 1;
                bool isDone = stepNum < activeOneBased;
                bool isActive = stepNum == activeOneBased;
                int w = itemWidths[i];
                var pillRect = new Rectangle(x, centerY - (pillH / 2), w, pillH);

                if (isActive)
                {
                    using GraphicsPath activePath = UiGraphics.CreateRoundedPath(pillRect, pillH / 2);
                    using (var fill = new SolidBrush(UiTheme.BrandAccent))
                    {
                        g.FillPath(fill, activePath);
                    }

                    // Small white radio dot inside active pill (matching Prototype 2)
                    int dotSz = 8;
                    using (var whiteBrush = new SolidBrush(Color.White))
                    {
                        g.FillEllipse(whiteBrush, pillRect.Left + 10, centerY - (dotSz / 2), dotSz, dotSz);
                    }

                    var txtRect = new Rectangle(pillRect.Left + 22, pillRect.Top, Math.Max(10, pillRect.Width - 28), pillRect.Height);
                    TextRenderer.DrawText(
                        g,
                        itemLabels[i],
                        boldFont,
                        txtRect,
                        Color.White,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                else
                {
                    int circleSz = 18;
                    var circleRect = new Rectangle(pillRect.Left + 2, centerY - (circleSz / 2), circleSz, circleSz);
                    Color circleFill = isDone ? UiTheme.BrandAccent : Color.FromArgb(226, 232, 240);
                    using (var cb = new SolidBrush(circleFill))
                    {
                        g.FillEllipse(cb, circleRect);
                    }

                    if (isDone)
                    {
                        using var checkPen = new Pen(Color.White, 1.8f)
                        {
                            StartCap = LineCap.Round,
                            EndCap = LineCap.Round,
                            LineJoin = LineJoin.Round
                        };
                        g.DrawLines(
                            checkPen,
                            [
                                new PointF(circleRect.Left + 4.5f, centerY + 0.5f),
                                new PointF(circleRect.Left + 8.0f, centerY + 3.8f),
                                new PointF(circleRect.Right - 4.2f, centerY - 3.5f)
                            ]);
                    }
                    else
                    {
                        using var numFont = new Font(Font.FontFamily, Math.Max(7.5f, Font.Size * 0.82f), FontStyle.Bold);
                        TextRenderer.DrawText(
                            g,
                            stepNum.ToString(),
                            numFont,
                            circleRect,
                            UiTheme.TextSecondary,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    }

                    var txtRect = new Rectangle(circleRect.Right + 6, pillRect.Top, Math.Max(10, pillRect.Right - circleRect.Right - 6), pillRect.Height);
                    TextRenderer.DrawText(
                        g,
                        itemLabels[i],
                        isDone ? boldFont : regFont,
                        txtRect,
                        isDone ? UiTheme.TextPrimary : UiTheme.TextSecondary,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }

                x += w;
                if (i < count - 1 && connectorGap >= 10)
                {
                    Color lineColor = isDone ? Color.FromArgb(147, 197, 253) : UiTheme.DividerLine;
                    using var connPen = new Pen(lineColor, 1.5f);
                    g.DrawLine(connPen, x + 4, centerY, x + connectorGap - 4, centerY);
                    x += connectorGap;
                }
            }
        }
    }
}
