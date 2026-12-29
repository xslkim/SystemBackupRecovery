using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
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
/// 磁盘分区条形对比图控件（PLAN.md §1.5、TASKS.md T15）。
/// 同时通过几何纹理画刷、符号前缀（✕ / ↻ / ✓ / ?）与简体中文状态文字区分影响范围，绝不只靠颜色表达；
/// 支持键盘左右方向键逐段浏览分区详情。
/// </summary>
public sealed class DiskLayoutBarControl : Control
{
    private readonly List<DiskBarSegmentViewModel> _segments = [];
    private string _diskTitle = string.Empty;
    private int _selectedIndex;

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
        Height = 148;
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
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.Clear(BackColor);

        int pad = 8;
        int lineHeight = Math.Max(20, Font.Height + 4);

        using var boldFont = new Font(Font, FontStyle.Bold);
        TextRenderer.DrawText(
            g,
            _diskTitle,
            boldFont,
            new Rectangle(pad, pad, Math.Max(10, Width - (2 * pad)), lineHeight),
            ForeColor,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

        int barTop = pad + lineHeight + 6;
        int barHeight = Math.Max(46, (lineHeight * 2) + 8);
        int barWidth = Math.Max(40, Width - (2 * pad));

        if (_segments.Count > 0)
        {
            DrawSegments(g, new Rectangle(pad, barTop, barWidth, barHeight));
        }

        int detailTop = barTop + barHeight + 6;
        string summary = SelectedSegmentSummaryText;
        TextRenderer.DrawText(
            g,
            $"当前查看分区（可用左右方向键切换）：{summary}",
            Font,
            new Rectangle(pad, detailTop, barWidth, lineHeight * 2),
            ForeColor,
            TextFormatFlags.Left | TextFormatFlags.WordBreak);

        if (Focused)
        {
            using var focusPen = new Pen(SystemColors.Highlight, 2f);
            Rectangle focusRect = ClientRectangle;
            focusRect.Inflate(-1, -1);
            g.DrawRectangle(focusPen, focusRect);
        }
    }

    private void DrawSegments(Graphics g, Rectangle barArea)
    {
        int count = _segments.Count;
        int minSegWidth = Math.Min(90, Math.Max(32, barArea.Width / Math.Max(1, count)));
        double totalLogWeight = _segments.Sum(s => Math.Log10(Math.Max(10, s.ProportionalWeight)));

        int[] widths = new int[count];
        int allocated = 0;
        for (int i = 0; i < count; i++)
        {
            double ratio = Math.Log10(Math.Max(10, _segments[i].ProportionalWeight)) / Math.Max(0.01, totalLogWeight);
            widths[i] = Math.Max(minSegWidth, (int)Math.Round(barArea.Width * ratio));
            allocated += widths[i];
        }

        if (allocated != barArea.Width && count > 0)
        {
            int largestIdx = 0;
            for (int i = 1; i < count; i++)
            {
                if (widths[i] > widths[largestIdx])
                {
                    largestIdx = i;
                }
            }

            widths[largestIdx] = Math.Max(24, widths[largestIdx] + (barArea.Width - allocated));
        }

        int x = barArea.Left;
        for (int i = 0; i < count; i++)
        {
            DiskBarSegmentViewModel seg = _segments[i];
            DiskSegmentBadgeDescriptor badge = GetVisualBadgeDescriptor(seg.Impact);
            int w = i == count - 1 ? Math.Max(16, barArea.Right - x) : widths[i];
            var rect = new Rectangle(x, barArea.Top, w, barArea.Height);

            using Brush fillBrush = CreatePatternBrush(badge.PatternKind);
            g.FillRectangle(fillBrush, rect);

            using var borderPen = new Pen(
                i == _selectedIndex ? SystemColors.Highlight : SystemColors.WindowFrame,
                i == _selectedIndex ? 3f : 1.5f);
            if (badge.PatternKind == DiskSegmentPatternKind.DashedSparse)
            {
                borderPen.DashStyle = DashStyle.Dash;
            }

            g.DrawRectangle(borderPen, rect);

            Rectangle textRect = Rectangle.Inflate(rect, -4, -3);
            string label = $"{seg.Title} ({seg.CapacityText})\n{badge.ChineseStatusLabel}";
            TextRenderer.DrawText(
                g,
                label,
                Font,
                textRect,
                SystemColors.ControlText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.WordBreak);

            x += w;
        }
    }

    private static Brush CreatePatternBrush(DiskSegmentPatternKind patternKind) =>
        patternKind switch
        {
            DiskSegmentPatternKind.DiagonalCrossStripe => new HatchBrush(HatchStyle.ForwardDiagonal, Color.FromArgb(140, 40, 40), Color.FromArgb(255, 238, 238)),
            DiskSegmentPatternKind.DottedGrid => new HatchBrush(HatchStyle.DottedGrid, Color.FromArgb(145, 105, 10), Color.FromArgb(255, 248, 224)),
            DiskSegmentPatternKind.SolidDoubleFrame => new SolidBrush(Color.FromArgb(236, 248, 238)),
            DiskSegmentPatternKind.DashedSparse => new HatchBrush(HatchStyle.Percent20, Color.FromArgb(100, 100, 100), Color.FromArgb(242, 242, 242)),
            _ => new SolidBrush(SystemColors.Window),
        };

    private void UpdateAccessibilityMetadata()
    {
        AccessibleName = _diskTitle;
        AccessibleDescription = SelectedSegmentSummaryText;
    }
}
