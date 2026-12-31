using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

public enum DiskSegmentImpactKind
{
    Cleared,
    Updated,
    Preserved,
    Uninspectable
}

public enum DiskSegmentPatternKind
{
    DiagonalCrossStripe,
    DottedGrid,
    SolidDoubleFrame,
    DashedSparse
}

public sealed record DiskSegmentBadgeDescriptor(
    string SymbolPrefix,
    DiskSegmentPatternKind PatternKind,
    string ChineseStatusLabel);

public sealed record DiskBarSegmentViewModel(
    string Title,
    string CapacityText,
    long ProportionalWeight,
    DiskSegmentImpactKind Impact);

/// <summary>
/// 现代扁平圆角磁盘分区条形对比图控件（对照原型图 2 重构；PLAN.md §1.5、TASKS.md T15）。
/// 彻底移除陈旧的网格斜线纹理，改用高辨识度圆角分段条 + 左侧强调色条 + 状态胶囊标签（✕ / ↻ / ✓ / ?），
/// 同时满足不单靠颜色区分的无障碍原则并支持键盘左右方向键逐段查看。
/// </summary>
public sealed class DiskLayoutBarControl : Control
{
    private readonly List<DiskBarSegmentViewModel> _segments = [];
    private string _diskTitle = string.Empty;
    private int _selectedIndex;
    private int _hoveredIndex = -1;

    public DiskLayoutBarControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable
            | ControlStyles.UserPaint,
            true);

        TabStop = true;
        Height = 72;
        BackColor = UiTheme.CardBack;
        ForeColor = UiTheme.TextPrimary;
        AccessibleRole = AccessibleRole.Diagram;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedSegmentIndex => _selectedIndex;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string SelectedSegmentSummaryText
    {
        get
        {
            if (_segments.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _segments.Count)
            {
                return string.Empty;
            }

            DiskBarSegmentViewModel seg = _segments[_selectedIndex];
            DiskSegmentBadgeDescriptor badge = GetVisualBadgeDescriptor(seg.Impact);
            return $"{seg.Title}（{seg.CapacityText}）· {badge.ChineseStatusLabel}";
        }
    }

    public static DiskSegmentBadgeDescriptor GetVisualBadgeDescriptor(DiskSegmentImpactKind impact) =>
        impact switch
        {
            DiskSegmentImpactKind.Cleared => new("✕", DiskSegmentPatternKind.DiagonalCrossStripe, UiTerminologyCatalog.ImpactClearedLabel),
            DiskSegmentImpactKind.Updated => new("↻", DiskSegmentPatternKind.DottedGrid, UiTerminologyCatalog.ImpactUpdatedLabel),
            DiskSegmentImpactKind.Preserved => new("✓", DiskSegmentPatternKind.SolidDoubleFrame, UiTerminologyCatalog.ImpactPreservedLabel),
            DiskSegmentImpactKind.Uninspectable => new("?", DiskSegmentPatternKind.DashedSparse, UiTerminologyCatalog.ImpactUninspectableLabel),
            _ => throw new ArgumentOutOfRangeException(nameof(impact)),
        };

    public void SetDiskLayout(string diskTitle, IReadOnlyList<DiskBarSegmentViewModel> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        _diskTitle = diskTitle ?? string.Empty;
        _segments.Clear();
        _segments.AddRange(segments);
        _selectedIndex = _segments.Count > 0 ? 0 : -1;
        RecalculatePreferredHeight();
        UpdateAccessibilityMetadata();
        Invalidate();
    }

    public void MoveSegmentSelection(int delta)
    {
        if (_segments.Count == 0)
        {
            return;
        }

        int next = Math.Clamp(_selectedIndex + delta, 0, _segments.Count - 1);
        if (next != _selectedIndex)
        {
            _selectedIndex = next;
            UpdateAccessibilityMetadata();
            Invalidate();
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        RecalculatePreferredHeight();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right ? true : base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left)
        {
            MoveSegmentSelection(-1);
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Right)
        {
            MoveSegmentSelection(1);
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hit = HitTestSegment(e.Location);
        if (hit == _hoveredIndex)
        {
            return;
        }

        _hoveredIndex = hit;
        if (hit >= 0 && hit < _segments.Count)
        {
            DiskBarSegmentViewModel seg = _segments[hit];
            DiskSegmentBadgeDescriptor badge = GetVisualBadgeDescriptor(seg.Impact);
            string tip = $"{seg.Title}（{seg.CapacityText}）\n状态：{badge.ChineseStatusLabel}\n{DescribeImpactTooltip(seg.Impact)}";
            HoverHelp.ShowNow(this, tip, PointToScreen(new Point(e.X, Height + 2)));
        }
        else
        {
            HoverHelp.HideAll();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredIndex = -1;
        HoverHelp.HideAll();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int hit = HitTestSegment(e.Location);
        if (hit >= 0 && hit < _segments.Count)
        {
            _selectedIndex = hit;
            UpdateAccessibilityMetadata();
            Invalidate();
        }
    }

    private int HitTestSegment(Point pt)
    {
        if (_segments.Count == 0)
        {
            return -1;
        }

        int pad = 2;
        int lineHeight = Math.Max(18, Font.Height + 2);
        int barTop = 2 + lineHeight + 5;
        int barHeight = Math.Max(36, Font.Height + 20);
        if (pt.Y < barTop || pt.Y > barTop + barHeight)
        {
            return -1;
        }

        var barArea = new Rectangle(pad, barTop, Math.Max(40, Width - (2 * pad)), barHeight);
        int[] widths = CalculateSegmentWidths(barArea.Width, gap: 3);
        int x = barArea.Left;
        for (int i = 0; i < _segments.Count; i++)
        {
            int w = widths[i];
            if (pt.X >= x && pt.X <= x + w)
            {
                return i;
            }

            x += w + 3;
        }

        return -1;
    }

    private static string DescribeImpactTooltip(DiskSegmentImpactKind impact) => impact switch
    {
        DiskSegmentImpactKind.Cleared => "该分区将被格式化或清空，原有文件会永久丢失。",
        DiskSegmentImpactKind.Updated => "该分区将被新建或写入更新后的启动/系统配置。",
        DiskSegmentImpactKind.Preserved => "该分区不会被格式化或改动，原有个人文件保持原样。",
        _ => "无法读取该分区内容（可能已加密或为其他系统格式），继续清盘会永久删除。"
    };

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

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Color bg = UiGraphics.ResolveOpaqueParentBackColor(this, BackColor.A == 255 ? BackColor : UiTheme.CardBack);
        g.Clear(bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int pad = 2;
        int lineHeight = Math.Max(18, Font.Height + 2);
        int availWidth = Math.Max(40, Width - (2 * pad));

        using var titleFont = new Font(Font.FontFamily, Font.Size, FontStyle.Bold);
        var titleRect = new Rectangle(pad, 2, availWidth, lineHeight);
        TextRenderer.DrawText(
            g,
            _diskTitle,
            titleFont,
            titleRect,
            UiTheme.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        if ((Focused || _segments.Count > 2) && !string.IsNullOrEmpty(SelectedSegmentSummaryText))
        {
            using var hintFont = new Font(Font.FontFamily, Math.Max(7.5f, Font.Size * 0.88f), FontStyle.Regular);
            TextRenderer.DrawText(
                g,
                Focused ? $"←/→ 键切换：{SelectedSegmentSummaryText}" : SelectedSegmentSummaryText,
                hintFont,
                titleRect,
                UiTheme.TextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        int barTop = 2 + lineHeight + 5;
        int barHeight = Math.Max(36, Font.Height + 20);
        if (_segments.Count > 0)
        {
            DrawModernSegments(g, new Rectangle(pad, barTop, availWidth, barHeight));
        }
    }

    private void RecalculatePreferredHeight()
    {
        int lineHeight = Math.Max(18, Font.Height + 2);
        int barHeight = Math.Max(36, Font.Height + 20);
        Height = 2 + lineHeight + 5 + barHeight + 4;
    }

    private int[] CalculateSegmentWidths(int totalBarWidth, int gap)
    {
        int count = _segments.Count;
        if (count == 0)
        {
            return [];
        }

        int totalGaps = gap * (count - 1);
        int usable = Math.Max(count * 28, totalBarWidth - totalGaps);
        int minSegWidth = Math.Min(110, Math.Max(36, usable / Math.Max(1, count * 2)));
        double totalLogWeight = _segments.Sum(s => Math.Log10(Math.Max(10, s.ProportionalWeight)));

        int[] widths = new int[count];
        int allocated = 0;
        for (int i = 0; i < count; i++)
        {
            double ratio = Math.Log10(Math.Max(10, _segments[i].ProportionalWeight)) / Math.Max(0.01, totalLogWeight);
            widths[i] = Math.Max(minSegWidth, (int)Math.Round(usable * ratio));
            allocated += widths[i];
        }

        if (allocated != usable)
        {
            int largestIdx = 0;
            for (int i = 1; i < count; i++)
            {
                if (widths[i] > widths[largestIdx])
                {
                    largestIdx = i;
                }
            }

            widths[largestIdx] = Math.Max(28, widths[largestIdx] + (usable - allocated));
        }

        return widths;
    }

    private void DrawModernSegments(Graphics g, Rectangle barArea)
    {
        const int gap = 3;
        int count = _segments.Count;
        int[] widths = CalculateSegmentWidths(barArea.Width, gap);
        int updatedOrder = 0;
        int x = barArea.Left;

        using var labelFont = new Font(Font.FontFamily, Font.Size, FontStyle.Bold);
        using var pillFont = new Font(Font.FontFamily, Math.Max(7.5f, Font.Size * 0.86f), FontStyle.Bold);

        for (int i = 0; i < count; i++)
        {
            DiskBarSegmentViewModel seg = _segments[i];
            DiskSegmentBadgeDescriptor badge = GetVisualBadgeDescriptor(seg.Impact);
            int w = i == count - 1 ? Math.Max(24, barArea.Right - x) : widths[i];
            var rect = new Rectangle(x, barArea.Top, w, barArea.Height);

            bool roundLeft = i == 0;
            bool roundRight = i == count - 1;
            int currentUpdatedIdx = seg.Impact == DiskSegmentImpactKind.Updated ? updatedOrder++ : 0;

            (Color fill, Color? leftStripe, Color border, Color textColor, Color pillFill, Color pillFore, string shortPillText, bool dashed) =
                GetSegmentPalette(seg.Impact, currentUpdatedIdx);

            using GraphicsPath segPath = UiGraphics.CreateRoundedPath(
                rect,
                radius: 8,
                topLeft: roundLeft,
                topRight: roundRight,
                bottomRight: roundRight,
                bottomLeft: roundLeft);

            using (var fillBrush = new SolidBrush(fill))
            {
                g.FillPath(fillBrush, segPath);
            }

            // 叠加精致的非颜色斜纹/点阵微纹理（满足无障碍非颜色编码与设计稿一致）
            if (seg.Impact is DiskSegmentImpactKind.Cleared or DiskSegmentImpactKind.Updated)
            {
                Region prevHatchClip = g.Clip;
                g.SetClip(segPath, CombineMode.Intersect);
                HatchStyle hatchStyle = seg.Impact == DiskSegmentImpactKind.Cleared
                    ? HatchStyle.BackwardDiagonal
                    : HatchStyle.Percent10;
                Color hatchFore = seg.Impact == DiskSegmentImpactKind.Cleared
                    ? Color.FromArgb(46, 225, 29, 72)
                    : Color.FromArgb(42, 255, 255, 255);
                using var hatchBrush = new HatchBrush(hatchStyle, hatchFore, Color.Transparent);
                g.FillRectangle(hatchBrush, rect);
                g.Clip = prevHatchClip;
            }

            if (leftStripe is Color stripe)
            {
                Region prevClip = g.Clip;
                g.SetClip(segPath, CombineMode.Intersect);
                using (var stripeBrush = new SolidBrush(stripe))
                {
                    g.FillRectangle(stripeBrush, new Rectangle(rect.Left, rect.Top, 5, rect.Height));
                }

                g.Clip = prevClip;
            }

            bool showFocusBorder = Focused && i == _selectedIndex;
            using (var pen = new Pen(showFocusBorder ? UiTheme.BrandAccent : border, showFocusBorder ? 2f : 1f))
            {
                if (dashed && !showFocusBorder)
                {
                    pen.DashStyle = DashStyle.Dash;
                }

                g.DrawPath(pen, segPath);
            }

            // Draw right-aligned status pill if segment is wide enough, plus left-aligned partition title + capacity
            int leftPad = leftStripe.HasValue ? 12 : 10;
            Size pillMeasure = TextRenderer.MeasureText(g, shortPillText, pillFont, rect.Size, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int pillW = pillMeasure.Width + 14;
            int pillH = Math.Min(rect.Height - 10, Math.Max(20, pillMeasure.Height + 4));
            bool hasRoomForPill = rect.Width >= pillW + 110;

            if (hasRoomForPill)
            {
                var pillRect = new Rectangle(
                    rect.Right - pillW - 8,
                    rect.Top + ((rect.Height - pillH) / 2),
                    pillW,
                    pillH);
                UiGraphics.DrawPillBadge(g, pillRect, pillFill, borderColor: null, shortPillText, pillFont, pillFore);
            }

            int textRightLimit = hasRoomForPill ? (rect.Right - pillW - 14) : (rect.Right - 6);
            var textRect = new Rectangle(
                rect.Left + leftPad,
                rect.Top,
                Math.Max(12, textRightLimit - (rect.Left + leftPad)),
                rect.Height);

            string mainText = hasRoomForPill
                ? $"{seg.Title} · {seg.CapacityText}"
                : $"{badge.SymbolPrefix} {seg.Title} ({seg.CapacityText})";

            TextRenderer.DrawText(
                g,
                mainText,
                labelFont,
                textRect,
                textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            x += w + gap;
        }
    }

    private static (Color Fill, Color? LeftStripe, Color Border, Color TextColor, Color PillFill, Color PillFore, string ShortPill, bool Dashed)
        GetSegmentPalette(DiskSegmentImpactKind impact, int updatedOrder) =>
        impact switch
        {
            DiskSegmentImpactKind.Cleared => (
                Fill: Color.FromArgb(254, 226, 226),
                LeftStripe: Color.FromArgb(239, 68, 68),
                Border: Color.FromArgb(252, 165, 165),
                TextColor: Color.FromArgb(127, 29, 29),
                PillFill: Color.FromArgb(254, 202, 202),
                PillFore: Color.FromArgb(153, 27, 27),
                ShortPill: "✕ 将被清空",
                Dashed: false),

            DiskSegmentImpactKind.Updated when updatedOrder == 0 => (
                Fill: Color.FromArgb(37, 99, 235),
                LeftStripe: null,
                Border: Color.FromArgb(29, 78, 216),
                TextColor: Color.White,
                PillFill: Color.FromArgb(30, 64, 175),
                PillFore: Color.FromArgb(239, 246, 255),
                ShortPill: "↻ 新建/更新",
                Dashed: false),

            DiskSegmentImpactKind.Updated => (
                Fill: Color.FromArgb(13, 148, 136),
                LeftStripe: null,
                Border: Color.FromArgb(15, 118, 110),
                TextColor: Color.White,
                PillFill: Color.FromArgb(17, 94, 89),
                PillFore: Color.FromArgb(240, 253, 250),
                ShortPill: "↻ 可正常存文件",
                Dashed: false),

            DiskSegmentImpactKind.Preserved => (
                Fill: Color.FromArgb(220, 252, 231),
                LeftStripe: Color.FromArgb(22, 163, 74),
                Border: Color.FromArgb(134, 239, 172),
                TextColor: Color.FromArgb(20, 83, 45),
                PillFill: Color.FromArgb(187, 247, 208),
                PillFore: Color.FromArgb(22, 101, 52),
                ShortPill: "✓ 保持不变",
                Dashed: false),

            DiskSegmentImpactKind.Uninspectable or _ => (
                Fill: Color.FromArgb(241, 245, 249),
                LeftStripe: Color.FromArgb(148, 163, 184),
                Border: Color.FromArgb(148, 163, 184),
                TextColor: Color.FromArgb(51, 65, 85),
                PillFill: Color.FromArgb(226, 232, 240),
                PillFore: Color.FromArgb(71, 85, 105),
                ShortPill: "? 无法查看",
                Dashed: true),
        };

    private void UpdateAccessibilityMetadata()
    {
        AccessibleName = _diskTitle;
        AccessibleDescription = SelectedSegmentSummaryText;
    }
}
