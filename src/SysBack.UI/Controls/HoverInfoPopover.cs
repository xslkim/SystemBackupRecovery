using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

/// <summary>
/// 深色圆角悬停说明浮层管理器（支持鼠标悬停 180ms + 键盘聚焦/F1 双触发，绝不抢占焦点，兼容 WinPE 纯键盘操作）。
/// </summary>
public static class HoverHelp
{
    private static readonly ConditionalWeakTable<Control, HoverRegistration> Registrations = new();

    /// <summary>
    /// 为目标控件绑定悬停与键盘聚焦说明文案。
    /// </summary>
    public static void Bind(Control target, string tooltipText, bool includeChildren = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        string clean = (tooltipText ?? string.Empty).Trim();

        if (Registrations.TryGetValue(target, out HoverRegistration? existing))
        {
            existing.Text = clean;
            if (string.IsNullOrEmpty(clean))
            {
                HoverPopoverHost.HideIfOwner(target);
            }

            return;
        }

        if (string.IsNullOrEmpty(clean))
        {
            return;
        }

        var reg = new HoverRegistration(target, clean);
        Registrations.Add(target, reg);
        AttachEvents(target, reg, includeChildren);
    }

    public static string? GetHoverText(Control target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Registrations.TryGetValue(target, out HoverRegistration? reg) ? reg.Text : null;
    }

    public static void ShowNow(Control anchor, string text, Point? preferredScreenPoint = null)
    {
        if (anchor is null || anchor.IsDisposed || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        HoverPopoverHost.ShowFor(anchor, text.Trim(), preferredScreenPoint);
    }

    public static void HideAll() => HoverPopoverHost.HideAll();

    /// <summary>递归收集控件树上绑定的全部悬停说明文案（便于自动化测试执行禁词与内容覆盖校验）。</summary>
    public static IReadOnlyList<string> CollectAllBoundHoverTexts(Control root)
    {
        var results = new List<string>();
        var stack = new Stack<Control>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Control cur = stack.Pop();
            if (Registrations.TryGetValue(cur, out HoverRegistration? reg) && !string.IsNullOrWhiteSpace(reg.Text))
            {
                results.Add(reg.Text);
            }

            foreach (Control child in cur.Controls)
            {
                stack.Push(child);
            }
        }

        return results;
    }

    private static void AttachEvents(Control target, HoverRegistration reg, bool includeChildren)
    {
        void HookSingle(Control ctrl)
        {
            ctrl.MouseEnter += (_, _) =>
            {
                if (!target.IsDisposed && target.Visible && !string.IsNullOrWhiteSpace(reg.Text))
                {
                    HoverPopoverHost.ScheduleShow(target, reg.Text);
                }
            };
            ctrl.MouseLeave += (_, _) =>
            {
                if (!target.IsDisposed && !IsPointerInsideControl(target))
                {
                    HoverPopoverHost.CancelOrHide(target);
                }
            };
            ctrl.MouseDown += (_, _) => HoverPopoverHost.CancelOrHide(target);
            ctrl.GotFocus += (_, _) =>
            {
                // 仅当控件处于真实可见顶层窗口且用户通过键盘切换焦点时温和展示，绝不抢占焦点
                if (!target.IsDisposed && target.Visible && target.IsHandleCreated && !string.IsNullOrWhiteSpace(reg.Text))
                {
                    Form? host = target.FindForm();
                    if (host is { Visible: true } && host.Location.X > -10000)
                    {
                        HoverPopoverHost.ScheduleShow(target, reg.Text, delayMs: 260);
                    }
                }
            };
            ctrl.LostFocus += (_, _) => HoverPopoverHost.CancelOrHide(target);
            ctrl.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                {
                    HoverPopoverHost.CancelOrHide(target);
                }
                else if (e.KeyCode == Keys.F1 && !string.IsNullOrWhiteSpace(reg.Text))
                {
                    HoverPopoverHost.ToggleFor(target, reg.Text);
                    e.Handled = true;
                }
            };
        }

        HookSingle(target);
        target.VisibleChanged += (_, _) =>
        {
            if (!target.Visible)
            {
                HoverPopoverHost.CancelOrHide(target);
            }
        };
        target.Disposed += (_, _) => HoverPopoverHost.CancelOrHide(target);

        if (includeChildren)
        {
            void HookSubtree(Control parent)
            {
                foreach (Control child in parent.Controls)
                {
                    if (!Registrations.TryGetValue(child, out HoverRegistration? _))
                    {
                        HookSingle(child);
                    }

                    HookSubtree(child);
                }
            }

            HookSubtree(target);
            target.ControlAdded += (_, e) =>
            {
                if (e.Control is not null && !Registrations.TryGetValue(e.Control, out HoverRegistration? _))
                {
                    HookSingle(e.Control);
                    HookSubtree(e.Control);
                }
            };
        }
    }

    private static bool IsPointerInsideControl(Control ctrl)
    {
        if (ctrl.IsDisposed || !ctrl.IsHandleCreated || !ctrl.Visible)
        {
            return false;
        }

        Point clientPt = ctrl.PointToClient(Cursor.Position);
        return ctrl.ClientRectangle.Contains(clientPt);
    }

    private sealed class HoverRegistration(Control owner, string text)
    {
        public Control Owner { get; } = owner;

        public string Text { get; set; } = text;
    }

    private static class HoverPopoverHost
    {
        [ThreadStatic]
        private static DarkPopoverForm? _popup;

        [ThreadStatic]
        private static System.Windows.Forms.Timer? _delayTimer;

        [ThreadStatic]
        private static Control? _pendingOwner;

        [ThreadStatic]
        private static string? _pendingText;

        [ThreadStatic]
        private static Control? _activeOwner;

        public static void ScheduleShow(Control owner, string text, int delayMs = 180)
        {
            if (owner.IsDisposed || !owner.IsHandleCreated || !owner.Visible)
            {
                return;
            }

            Form? host = owner.FindForm();
            if (host is null || !host.Visible || host.Location.X <= -10000)
            {
                return;
            }

            _pendingOwner = owner;
            _pendingText = text;

            if (_delayTimer is null)
            {
                _delayTimer = new System.Windows.Forms.Timer();
                _delayTimer.Tick += (_, _) =>
                {
                    _delayTimer?.Stop();
                    if (_pendingOwner is not null && !_pendingOwner.IsDisposed && _pendingOwner.Visible && !string.IsNullOrWhiteSpace(_pendingText))
                    {
                        ShowFor(_pendingOwner, _pendingText, null);
                    }
                };
            }

            _delayTimer.Stop();
            _delayTimer.Interval = Math.Max(40, delayMs);
            _delayTimer.Start();
        }

        public static void ToggleFor(Control owner, string text)
        {
            if (_activeOwner == owner && _popup is { Visible: true })
            {
                HideAll();
                return;
            }

            ShowFor(owner, text, null);
        }

        public static void ShowFor(Control owner, string text, Point? preferredScreenPoint)
        {
            if (owner.IsDisposed || !owner.IsHandleCreated || !owner.Visible || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            Form? host = owner.FindForm();
            if (host is null || !host.Visible || host.Location.X <= -10000)
            {
                return;
            }

            _delayTimer?.Stop();

            if (_popup is null || _popup.IsDisposed)
            {
                _popup = new DarkPopoverForm();
            }

            _activeOwner = owner;
            _popup.SetContentAndPosition(owner, text, preferredScreenPoint);
            if (!_popup.Visible)
            {
                _popup.Show();
            }
        }

        public static void CancelOrHide(Control owner)
        {
            if (_pendingOwner == owner)
            {
                _delayTimer?.Stop();
                _pendingOwner = null;
                _pendingText = null;
            }

            if (_activeOwner == owner)
            {
                HideAll();
            }
        }

        public static void HideIfOwner(Control owner) => CancelOrHide(owner);

        public static void HideAll()
        {
            _delayTimer?.Stop();
            _pendingOwner = null;
            _pendingText = null;
            _activeOwner = null;
            if (_popup is not null && !_popup.IsDisposed && _popup.Visible)
            {
                _popup.Hide();
            }
        }
    }

    private sealed class DarkPopoverForm : Form
    {
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int ArrowHeight = 7;

        private string _text = string.Empty;
        private bool _arrowOnTop = true;
        private int _arrowCenterX = 24;

        public DarkPopoverForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(30, 41, 59);
            ForeColor = Color.White;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WsExToolWindow | WsExNoActivate;
                return cp;
            }
        }

        public void SetContentAndPosition(Control anchor, string text, Point? preferredScreenPoint)
        {
            _text = text;
            using var drawFont = new Font(anchor.Font.FontFamily, Math.Max(8.5f, anchor.Font.Size * 0.94f), FontStyle.Regular);
            int maxTextWidth = Math.Clamp(drawFont.Height * 22, 280, 420);
            const int padX = 14;
            const int padY = 10;

            Size measured = TextRenderer.MeasureText(
                _text,
                drawFont,
                new Size(maxTextWidth, 600),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);

            int boxW = Math.Clamp(measured.Width + (padX * 2), 140, maxTextWidth + (padX * 2));
            int boxH = Math.Max(34, measured.Height + (padY * 2));
            Size = new Size(boxW, boxH + ArrowHeight);

            Rectangle anchorRect = anchor.RectangleToScreen(anchor.ClientRectangle);
            Point targetCenter = preferredScreenPoint ?? new Point(anchorRect.Left + (anchorRect.Width / 2), anchorRect.Bottom);
            Rectangle work = Screen.FromControl(anchor).WorkingArea;

            int minLeft = work.Left + 8;
            int maxLeft = Math.Max(minLeft, work.Right - boxW - 8);
            Form? hostForm = anchor.FindForm();
            if (hostForm is not null && hostForm.Visible && hostForm.Width >= boxW + 24)
            {
                Rectangle hostBounds = hostForm.Bounds;
                int hostMinLeft = Math.Max(minLeft, hostBounds.Left + 12);
                int hostMaxLeft = Math.Min(maxLeft, hostBounds.Right - boxW - 12);
                if (hostMaxLeft >= hostMinLeft)
                {
                    minLeft = hostMinLeft;
                    maxLeft = hostMaxLeft;
                }
            }

            int left = Math.Clamp(targetCenter.X - (boxW / 2), minLeft, maxLeft);
            int belowTop = (preferredScreenPoint?.Y ?? anchorRect.Bottom) + 6;
            int aboveTop = (preferredScreenPoint?.Y ?? anchorRect.Top) - Height - 6;

            if (belowTop + Height <= work.Bottom - 8 || aboveTop < work.Top + 8)
            {
                _arrowOnTop = true;
                Location = new Point(left, Math.Min(belowTop, Math.Max(work.Top + 8, work.Bottom - Height - 8)));
            }
            else
            {
                _arrowOnTop = false;
                Location = new Point(left, aboveTop);
            }

            _arrowCenterX = Math.Clamp(targetCenter.X - Location.X, 16, boxW - 16);
            UpdateRoundedRegion();
            Invalidate();
        }

        private void UpdateRoundedRegion()
        {
            var bodyRect = _arrowOnTop
                ? new Rectangle(0, ArrowHeight, Width, Height - ArrowHeight)
                : new Rectangle(0, 0, Width, Height - ArrowHeight);

            using GraphicsPath path = UiGraphics.CreateRoundedPath(bodyRect, 8);
            var arrow = new GraphicsPath();
            if (_arrowOnTop)
            {
                arrow.AddPolygon(
                [
                    new Point(_arrowCenterX, 0),
                    new Point(_arrowCenterX + 7, ArrowHeight + 1),
                    new Point(_arrowCenterX - 7, ArrowHeight + 1)
                ]);
            }
            else
            {
                arrow.AddPolygon(
                [
                    new Point(_arrowCenterX, Height),
                    new Point(_arrowCenterX + 7, Height - ArrowHeight - 1),
                    new Point(_arrowCenterX - 7, Height - ArrowHeight - 1)
                ]);
            }

            var region = new Region(path);
            region.Union(arrow);
            Region?.Dispose();
            Region = region;
            arrow.Dispose();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg = Color.FromArgb(30, 41, 59);
            Color border = Color.FromArgb(51, 65, 85);
            g.Clear(bg);

            var bodyRect = _arrowOnTop
                ? new Rectangle(0, ArrowHeight, Width - 1, Height - ArrowHeight - 1)
                : new Rectangle(0, 0, Width - 1, Height - ArrowHeight - 1);

            using (GraphicsPath path = UiGraphics.CreateRoundedPath(bodyRect, 8))
            using (var pen = new Pen(border, 1f))
            {
                g.DrawPath(pen, path);
            }

            var textRect = Rectangle.Inflate(bodyRect, -13, -8);
            using var drawFont = new Font(Font.FontFamily, Math.Max(8.5f, Font.Size * 0.94f), FontStyle.Regular);
            TextRenderer.DrawText(
                g,
                _text,
                drawFont,
                textRect,
                Color.White,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
        }
    }
}

public enum StatusPillTone
{
    Neutral,
    Brand,
    Safe,
    Warning,
    Danger,
    Dark
}

/// <summary>
/// 极简圆角状态胶囊徽章（支持绑定悬停说明）。
/// </summary>
public sealed class StatusPillControl : Control
{
    private StatusPillTone _tone;

    public StatusPillControl(string text, StatusPillTone tone = StatusPillTone.Neutral, string? hoverText = null)
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);
        TabStop = false;
        Text = text ?? string.Empty;
        _tone = tone;
        Cursor = string.IsNullOrWhiteSpace(hoverText) ? Cursors.Default : Cursors.Help;
        RecalcSize();

        if (!string.IsNullOrWhiteSpace(hoverText))
        {
            HoverHelp.Bind(this, hoverText, includeChildren: false);
        }
    }

    public void UpdatePill(string text, StatusPillTone tone, string? hoverText = null)
    {
        Text = text ?? string.Empty;
        _tone = tone;
        if (hoverText is not null)
        {
            Cursor = string.IsNullOrWhiteSpace(hoverText) ? Cursors.Default : Cursors.Help;
            HoverHelp.Bind(this, hoverText, includeChildren: false);
        }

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
        (Color fill, Color? border, Color fore) = GetTonePalette(_tone);
        using var bold = new Font(Font.FontFamily, Math.Max(8f, Font.Size * 0.9f), FontStyle.Bold);
        var rect = new Rectangle(0, 0, Math.Max(10, Width - 1), Math.Max(10, Height - 1));
        UiGraphics.DrawPillBadge(e.Graphics, rect, fill, border, Text, bold, fore);
    }

    private void RecalcSize()
    {
        using var bold = new Font(Font.FontFamily, Math.Max(8f, Font.Size * 0.9f), FontStyle.Bold);
        Size sz = TextRenderer.MeasureText(
            string.IsNullOrEmpty(Text) ? "状态" : Text,
            bold,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        Size = new Size(sz.Width + 24, Math.Max(28, sz.Height + 10));
    }

    private static (Color Fill, Color? Border, Color Fore) GetTonePalette(StatusPillTone tone) => tone switch
    {
        StatusPillTone.Brand => (UiTheme.BrandSoftBack, UiTheme.CardHoverBorder, UiTheme.BrandAccentPressed),
        StatusPillTone.Safe => (UiTheme.SafeBannerBack, UiTheme.SafeBannerBorder, UiTheme.SafeBannerFore),
        StatusPillTone.Warning => (UiTheme.WarnBannerBack, UiTheme.WarnBannerBorder, UiTheme.WarnBannerFore),
        StatusPillTone.Danger => (UiTheme.DangerBannerBack, UiTheme.DangerBannerBorder, UiTheme.DangerBannerFore),
        StatusPillTone.Dark => (Color.FromArgb(30, 41, 59), null, Color.White),
        _ => (Color.FromArgb(226, 232, 240), Color.FromArgb(203, 213, 225), UiTheme.TextSecondary),
    };
}

/// <summary>
/// 极简大图标卡片按钮（继承自 <see cref="Button"/>，兼容全部键盘操作、快捷键与 <c>PerformClick</c>；
/// 主画面仅展示大矢量图标 + 极短标签 + 可选小胶囊 + 右上角 <c>?</c> 徽章，详细说明通过悬停与键盘聚焦浮层展示）。
/// </summary>
public sealed class IconActionTileButton : Button
{
    private FeatureIconKind _iconKind;
    private bool _isRecommended;
    private bool _isDanger;
    private bool _isHovered;
    private bool _isPressed;
    private string _badgeText = string.Empty;
    private StatusPillTone _badgeTone = StatusPillTone.Brand;
    private bool _showHelpIndicator = true;

    public IconActionTileButton(FeatureIconKind iconKind, string title, string? hoverTooltip = null)
    {
        _iconKind = iconKind;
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
        Text = title;
        MinimumSize = new Size(156, 138);
        Size = new Size(200, 158);
        Padding = new Padding(12);

        if (!string.IsNullOrWhiteSpace(hoverTooltip))
        {
            HoverHelp.Bind(this, hoverTooltip, includeChildren: false);
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FeatureIconKind IconKind
    {
        get => _iconKind;
        set
        {
            _iconKind = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsRecommended
    {
        get => _isRecommended;
        set
        {
            _isRecommended = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsDanger
    {
        get => _isDanger;
        set
        {
            _isDanger = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string BadgeText
    {
        get => _badgeText;
        set
        {
            _badgeText = value ?? string.Empty;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public StatusPillTone BadgeTone
    {
        get => _badgeTone;
        set
        {
            _badgeTone = value;
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowHelpIndicator
    {
        get => _showHelpIndicator;
        set
        {
            _showHelpIndicator = value;
            Invalidate();
        }
    }

    public void SetHoverTooltip(string tooltipText)
    {
        HoverHelp.Bind(this, tooltipText, includeChildren: false);
        _showHelpIndicator = !string.IsNullOrWhiteSpace(tooltipText);
        Invalidate();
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

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        Graphics g = pevent.Graphics;
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        g.Clear(parentBack);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        Color fill = !Enabled
            ? UiTheme.CardDisabledBack
            : _isPressed
                ? Color.FromArgb(224, 238, 255)
                : _isHovered || _isRecommended
                    ? (_isDanger ? UiTheme.DangerBannerBack : UiTheme.CardSelectedBack)
                    : UiTheme.CardBack;

        Color border = !Enabled
            ? UiTheme.DividerLine
            : Focused
                ? UiTheme.TextPrimary
                : _isHovered || _isRecommended
                    ? (_isDanger ? UiTheme.DangerAccent : UiTheme.BrandAccent)
                    : UiTheme.CardBorder;

        float bw = Focused ? 2.2f : (_isHovered || _isRecommended ? 1.6f : 1f);
        var cardRect = new Rectangle(1, 1, Math.Max(12, Width - 3), Math.Max(12, Height - 3));
        UiGraphics.DrawRoundedCard(g, cardRect, 12, fill, border, leftAccentColor: null, borderWidth: bw);

        // Top-right subtle "?" indicator when hover help is bound
        if (_showHelpIndicator && Enabled)
        {
            int qSz = 20;
            var qRect = new Rectangle(cardRect.Right - qSz - 9, cardRect.Top + 9, qSz, qSz);
            using var qBg = new SolidBrush(_isHovered ? UiTheme.BrandSoftBack : Color.FromArgb(241, 245, 249));
            g.FillEllipse(qBg, qRect);
            using var qFont = new Font(Font.FontFamily, Math.Max(7.5f, Font.Size * 0.8f), FontStyle.Bold);
            TextRenderer.DrawText(
                g,
                "?",
                qFont,
                qRect,
                _isHovered ? UiTheme.BrandAccent : UiTheme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        // Centered vector icon badge
        int iconSize = Math.Clamp(Math.Min(Width / 3, Height / 3), 40, 56);
        int hasBadgeOffset = string.IsNullOrWhiteSpace(_badgeText) ? 0 : 12;
        int iconY = Math.Max(14, ((Height - iconSize - Font.Height - 16 - hasBadgeOffset) / 2));
        var iconRect = new Rectangle((Width - iconSize) / 2, iconY, iconSize, iconSize);
        FeatureIconBadge.DrawGlyphInRect(g, iconRect, _iconKind, enabled: Enabled);

        // Centered crisp title
        string displayTitle = UiGraphics.StripMnemonicForDisplay(Text);
        using var titleFont = new Font(Font.FontFamily, Font.Size * 1.08f, FontStyle.Bold);
        var titleRect = new Rectangle(10, iconRect.Bottom + 10, Math.Max(20, Width - 20), Math.Max(24, Font.Height + 10));
        TextRenderer.DrawText(
            g,
            displayTitle,
            titleFont,
            titleRect,
            !Enabled ? UiTheme.TextMuted : (_isDanger ? UiTheme.DangerBannerFore : UiTheme.TextPrimary),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Optional compact bottom status pill
        if (!string.IsNullOrWhiteSpace(_badgeText))
        {
            using var badgeFont = new Font(Font.FontFamily, Math.Max(7.5f, Font.Size * 0.82f), FontStyle.Bold);
            Size bSz = TextRenderer.MeasureText(g, _badgeText, badgeFont, new Size(Width - 24, 24), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int bwPill = Math.Min(Width - 24, bSz.Width + 16);
            int bhPill = Math.Max(20, bSz.Height + 4);
            var bRect = new Rectangle((Width - bwPill) / 2, titleRect.Bottom + 3, bwPill, bhPill);

            (Color bFill, Color? bBorder, Color bFore) = _badgeTone switch
            {
                StatusPillTone.Safe => (UiTheme.SafeBannerBack, UiTheme.SafeBannerBorder, UiTheme.SafeBannerFore),
                StatusPillTone.Warning => (UiTheme.WarnBannerBack, UiTheme.WarnBannerBorder, UiTheme.WarnBannerFore),
                StatusPillTone.Danger => (UiTheme.DangerBannerBack, UiTheme.DangerBannerBorder, UiTheme.DangerBannerFore),
                StatusPillTone.Brand => (UiTheme.BrandSoftBack, UiTheme.CardHoverBorder, UiTheme.BrandAccentPressed),
                _ => (Color.FromArgb(241, 245, 249), UiTheme.DividerLine, UiTheme.TextSecondary),
            };
            UiGraphics.DrawPillBadge(g, bRect, bFill, bBorder, _badgeText, badgeFont, bFore);
        }
    }
}
