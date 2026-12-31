using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

/// <summary>
/// 现代圆角备份摘要可选卡片控件（显示日期、Windows 版本、大小、所在硬盘、完整性检查状态与备注；支持键盘选中）。
/// </summary>
public sealed class BackupSummaryCardControl : UserControl
{
    private readonly Label _titleLabel;
    private readonly Label _badgeLabel;
    private readonly Label _metaLabel;
    private readonly Label _noteLabel;
    private string _rawTitle = string.Empty;
    private bool _isSelected;
    private bool _isHovered;

    public BackupSummaryCardControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.None;
        Padding = new Padding(18, 12, 16, 12);
        Margin = new Padding(0, 0, 0, 10);
        TabStop = true;
        Cursor = Cursors.Hand;
        BackColor = UiTheme.CardBack;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 3,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 8, 4),
        };

        _badgeLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccent,
            BackColor = Color.Transparent,
            Margin = new Padding(8, 0, 0, 4),
        };

        _metaLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4),
        };

        _noteLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };

        layout.Controls.Add(_titleLabel, 0, 0);
        layout.Controls.Add(_badgeLabel, 1, 0);
        layout.Controls.Add(_metaLabel, 0, 1);
        layout.SetColumnSpan(_metaLabel, 2);
        layout.Controls.Add(_noteLabel, 0, 2);
        layout.SetColumnSpan(_noteLabel, 2);

        Controls.Add(layout);
        UpdateVisualState();
        WireClickAndHover(this);
    }

    public event EventHandler? SelectedChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                UpdateVisualState();
                SelectedChanged?.Invoke(this, EventArgs.Empty);
                Invalidate();
            }
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string BackupTitle
    {
        get => _rawTitle;
        set
        {
            _rawTitle = value ?? string.Empty;
            UpdateVisualState();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string VerificationBadge
    {
        get => _badgeLabel.Text;
        set
        {
            _badgeLabel.Text = value ?? string.Empty;
            _badgeLabel.ForeColor = _badgeLabel.Text.Contains('✓')
                ? UiTheme.SafeBannerFore
                : UiTheme.TextSecondary;
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string BackupMeta
    {
        get => _metaLabel.Text;
        set
        {
            _metaLabel.Text = value ?? string.Empty;
            RebuildDefaultHoverTooltip();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string HoverTooltipText
    {
        get => HoverHelp.GetHoverText(this) ?? string.Empty;
        set => HoverHelp.Bind(this, value ?? string.Empty, includeChildren: true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string UserNote
    {
        get => _noteLabel.Text;
        set
        {
            _noteLabel.Text = string.IsNullOrWhiteSpace(value) ? "备注：无" : $"备注：{value}";
            _noteLabel.Visible = false; // 极简主卡片：详细备注与完整路径统一通过悬停浮层展示
            RebuildDefaultHoverTooltip();
        }
    }

    private void RebuildDefaultHoverTooltip()
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(_rawTitle))
        {
            lines.Add(_rawTitle);
        }

        if (!string.IsNullOrWhiteSpace(_metaLabel.Text))
        {
            lines.Add(_metaLabel.Text);
        }

        if (!string.IsNullOrWhiteSpace(_noteLabel.Text) && _noteLabel.Text != "备注：无")
        {
            lines.Add(_noteLabel.Text);
        }

        if (lines.Count > 0)
        {
            HoverHelp.Bind(this, string.Join(Environment.NewLine, lines), includeChildren: true);
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            IsSelected = true;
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

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);

        Color fill = _isSelected ? UiTheme.CardSelectedBack : UiTheme.CardBack;
        Color border = _isSelected || Focused
            ? UiTheme.CardSelectedBorder
            : _isHovered
                ? UiTheme.CardHoverBorder
                : UiTheme.CardBorder;
        Color? leftAccent = _isSelected ? UiTheme.BrandAccent : null;
        float bw = _isSelected || Focused ? 1.6f : 1f;

        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, fill, border, leftAccent, bw);
    }

    private void UpdateVisualState()
    {
        string prefix = _isSelected ? "(●) " : "( ) ";
        _titleLabel.Text = string.IsNullOrEmpty(_rawTitle) ? string.Empty : prefix + _rawTitle;
        BackColor = _isSelected ? UiTheme.CardSelectedBack : UiTheme.CardBack;
        Invalidate();
    }

    private void WireClickAndHover(Control root)
    {
        root.Click += (_, _) =>
        {
            Focus();
            IsSelected = true;
        };
        root.MouseEnter += (_, _) =>
        {
            _isHovered = true;
            Invalidate();
        };
        root.MouseLeave += (_, _) =>
        {
            _isHovered = false;
            Invalidate();
        };

        foreach (Control child in root.Controls)
        {
            child.Cursor = Cursors.Hand;
            WireClickAndHover(child);
        }
    }
}

/// <summary>
/// 恢复向导“推荐方案”圆角卡片控件（PLAN.md §1.5 第 5 项）。
/// 硬性不变量：初始化永远为未选中状态（<see cref="IsSelected"/> == false），必须由用户主动点击或按空格键选择。
/// </summary>
public sealed class RecommendationCardControl : UserControl
{
    private readonly Label _selectionStateLabel;
    private readonly Label _titleLabel;
    private readonly Label _explanationLabel;
    private readonly Label _impactLabel;
    private bool _isSelected;
    private bool _isHovered;

    public RecommendationCardControl()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.None;
        Padding = new Padding(18, 12, 16, 12);
        Margin = new Padding(0, 0, 0, 10);
        TabStop = true;
        Cursor = Cursors.Hand;
        BackColor = UiTheme.CardBack;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 4,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 4; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        _selectionStateLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccent,
            BackColor = Color.Transparent,
            Text = "( ) [推荐方案] 请点击选择",
            Margin = new Padding(0, 0, 0, 4),
        };

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4),
        };

        _explanationLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4),
        };

        _impactLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };

        layout.Controls.Add(_selectionStateLabel, 0, 0);
        layout.Controls.Add(_titleLabel, 0, 1);
        layout.Controls.Add(_explanationLabel, 0, 2);
        layout.Controls.Add(_impactLabel, 0, 3);

        Controls.Add(layout);
        WireClickAndHover(this);
    }

    public event EventHandler? SelectionChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsSelected
    {
        get => _isSelected;
        private set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                _selectionStateLabel.Text = _isSelected
                    ? "(●) [已选推荐方案]"
                    : "( ) [推荐方案] 请点击选择";
                BackColor = _isSelected ? UiTheme.CardSelectedBack : UiTheme.CardBack;
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                Invalidate();
            }
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string PlanTitle
    {
        get => _titleLabel.Text;
        set => _titleLabel.Text = value ?? string.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string MatchExplanation
    {
        get => _explanationLabel.Text;
        set
        {
            _explanationLabel.Text = value ?? string.Empty;
            _explanationLabel.Visible = false;
            UpdateRecommendationHoverTip();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string ImpactSummary
    {
        get => _impactLabel.Text;
        set
        {
            _impactLabel.Text = value ?? string.Empty;
            _impactLabel.Visible = false;
            UpdateRecommendationHoverTip();
        }
    }

    private void UpdateRecommendationHoverTip()
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(_explanationLabel.Text))
        {
            lines.Add(_explanationLabel.Text);
        }

        if (!string.IsNullOrWhiteSpace(_impactLabel.Text))
        {
            lines.Add(_impactLabel.Text);
        }

        if (lines.Count > 0)
        {
            HoverHelp.Bind(this, string.Join(Environment.NewLine, lines), includeChildren: true);
        }
    }

    public void ClearSelection() => IsSelected = false;

    public void SimulateKeyPress(Keys key)
    {
        if (key is Keys.Space or Keys.Enter)
        {
            IsSelected = true;
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        SimulateKeyPress(e.KeyCode);
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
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

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);

        Color fill = _isSelected ? UiTheme.CardSelectedBack : UiTheme.CardBack;
        Color border = _isSelected || Focused
            ? UiTheme.CardSelectedBorder
            : _isHovered
                ? UiTheme.CardHoverBorder
                : UiTheme.CardBorder;
        Color? leftAccent = _isSelected ? UiTheme.BrandAccent : Color.FromArgb(147, 197, 253);
        float bw = _isSelected || Focused ? 1.6f : 1f;

        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, fill, border, leftAccent, bw);
    }

    private void WireClickAndHover(Control root)
    {
        root.Click += (_, _) =>
        {
            Focus();
            IsSelected = true;
        };
        root.MouseEnter += (_, _) =>
        {
            _isHovered = true;
            Invalidate();
        };
        root.MouseLeave += (_, _) =>
        {
            _isHovered = false;
            Invalidate();
        };

        foreach (Control child in root.Controls)
        {
            child.Cursor = Cursors.Hand;
            WireClickAndHover(child);
        }
    }
}
