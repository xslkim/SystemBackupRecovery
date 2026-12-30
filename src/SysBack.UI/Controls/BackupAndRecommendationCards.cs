using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

/// <summary>
/// 备份摘要可选卡片控件（显示日期、Windows 版本、大小、所在硬盘、完整性检查状态与备注；支持键盘选中）。
/// </summary>
public sealed class BackupSummaryCardControl : UserControl
{
    private readonly Label _titleLabel;
    private readonly Label _badgeLabel;
    private readonly Label _metaLabel;
    private readonly Label _noteLabel;
    private string _rawTitle = string.Empty;
    private bool _isSelected;

    public BackupSummaryCardControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        Padding = new Padding(14, 10, 14, 10);
        Margin = new Padding(0, 0, 0, 8);
        TabStop = true;
        BackColor = UiTheme.CardBack;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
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
            Margin = new Padding(0, 0, 8, 4),
        };

        _badgeLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccent,
            Margin = new Padding(8, 0, 0, 4),
        };

        _metaLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextPrimary,
            Margin = new Padding(0, 0, 0, 4),
        };

        _noteLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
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
        WireClickSelection(this);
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
        set => _metaLabel.Text = value ?? string.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string UserNote
    {
        get => _noteLabel.Text;
        set
        {
            _noteLabel.Text = string.IsNullOrWhiteSpace(value) ? "备注：无" : $"备注：{value}";
            _noteLabel.Visible = !string.IsNullOrWhiteSpace(value);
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

    private void UpdateVisualState()
    {
        string prefix = _isSelected ? "(●) " : "( ) ";
        _titleLabel.Text = string.IsNullOrEmpty(_rawTitle) ? string.Empty : prefix + _rawTitle;
        BackColor = _isSelected ? UiTheme.CardSelectedBack : UiTheme.CardBack;
    }

    private void WireClickSelection(Control root)
    {
        root.Click += (_, _) =>
        {
            Focus();
            IsSelected = true;
        };

        foreach (Control child in root.Controls)
        {
            WireClickSelection(child);
        }
    }
}

/// <summary>
/// 恢复向导“推荐方案”卡片控件（PLAN.md §1.5 第 5 项）。
/// 硬性不变量：初始化永远为未选中状态（<see cref="IsSelected"/> == false），必须由用户主动点击或按空格键选择。
/// </summary>
public sealed class RecommendationCardControl : UserControl
{
    private readonly Label _selectionStateLabel;
    private readonly Label _titleLabel;
    private readonly Label _explanationLabel;
    private readonly Label _impactLabel;
    private bool _isSelected;

    public RecommendationCardControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        Padding = new Padding(14, 12, 14, 12);
        Margin = new Padding(0, 0, 0, 10);
        TabStop = true;
        BackColor = UiTheme.CardBack;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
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
            Text = "( ) [推荐方案] 请点击选择",
            Margin = new Padding(0, 0, 0, 4),
        };

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Margin = new Padding(0, 0, 0, 4),
        };

        _explanationLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4),
        };

        _impactLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextPrimary,
            Margin = Padding.Empty,
        };

        layout.Controls.Add(_selectionStateLabel, 0, 0);
        layout.Controls.Add(_titleLabel, 0, 1);
        layout.Controls.Add(_explanationLabel, 0, 2);
        layout.Controls.Add(_impactLabel, 0, 3);

        Controls.Add(layout);
        WireClick(this);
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
        set => _explanationLabel.Text = value ?? string.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string ImpactSummary
    {
        get => _impactLabel.Text;
        set => _impactLabel.Text = value ?? string.Empty;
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
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            IsSelected = true;
            e.Handled = true;
        }
    }

    private void WireClick(Control root)
    {
        root.Click += (_, _) =>
        {
            Focus();
            IsSelected = true;
        };

        foreach (Control child in root.Controls)
        {
            WireClick(child);
        }
    }
}
