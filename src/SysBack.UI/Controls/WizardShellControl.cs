using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

/// <summary>
/// 现代 Windows 11 卡片式高对比度色彩令牌（所有状态同时保留 [✓] / [!] / [✕] / (●) 符号前缀，绝不只靠颜色区分）。
/// </summary>
public static class UiTheme
{
    public static readonly Color CanvasBack = Color.FromArgb(243, 244, 246);
    public static readonly Color HeaderFooterBack = Color.FromArgb(255, 255, 255);
    public static readonly Color DividerLine = Color.FromArgb(229, 231, 235);

    public static readonly Color CardBack = Color.FromArgb(255, 255, 255);
    public static readonly Color CardSelectedBack = Color.FromArgb(238, 246, 255);
    public static readonly Color CardDisabledBack = Color.FromArgb(243, 244, 246);

    public static readonly Color BrandAccent = Color.FromArgb(0, 103, 192);
    public static readonly Color TextPrimary = Color.FromArgb(17, 24, 39);
    public static readonly Color TextSecondary = Color.FromArgb(75, 85, 99);

    public static readonly Color SafeBannerBack = Color.FromArgb(236, 253, 245);
    public static readonly Color SafeBannerFore = Color.FromArgb(6, 95, 70);

    public static readonly Color WarnBannerBack = Color.FromArgb(255, 251, 235);
    public static readonly Color WarnBannerFore = Color.FromArgb(146, 64, 14);

    public static readonly Color DangerBannerBack = Color.FromArgb(254, 242, 242);
    public static readonly Color DangerBannerFore = Color.FromArgb(153, 27, 27);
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

            int usableWidth = Math.Max(
                200,
                scrollHost.ClientSize.Width - scrollHost.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 6);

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

        int borderAllowance = control is UserControl or Panel { BorderStyle: not BorderStyle.None } or TableLayoutPanel { BorderStyle: not BorderStyle.None }
            ? 6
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
/// 顶部显示任务标题与步骤，中间为自适应滚动内容区，底部固定“取消 / 上一步 / 下一步”栏。
/// 写盘开始后调用 <see cref="LockNavigationDuringWrite"/> 立即隐藏“上一步”；确认页默认聚焦“取消”。
/// </summary>
public sealed class WizardShellControl : UserControl
{
    private readonly Label _titleLabel;
    private readonly Label _stepLabel;

    public WizardShellControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = Size.Empty;
        BackColor = UiTheme.CanvasBack;

        var headerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(20, 14, 20, 12),
            BackColor = UiTheme.HeaderFooterBack,
        };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        headerLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.25f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "SysBack",
            Margin = new Padding(0, 0, 0, 4),
        };

        _stepLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Text = string.Empty,
            Margin = Padding.Empty,
        };

        headerLayout.Controls.Add(_titleLabel, 0, 0);
        headerLayout.Controls.Add(_stepLabel, 0, 1);

        var topDivider = new Panel
        {
            Dock = DockStyle.Top,
            Height = 1,
            BackColor = UiTheme.DividerLine,
        };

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
            Padding = new Padding(20, 10, 20, 12),
            BackColor = UiTheme.HeaderFooterBack,
        };
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        CancelButton = CreateActionButton("取消(&C)", tabIndex: 0, isPrimary: false);
        BackButton = CreateActionButton("上一步(&B)", tabIndex: 1, isPrimary: false);
        NextButton = CreateActionButton("下一步(&N)", tabIndex: 2, isPrimary: true);

        FooterPanel.Controls.Add(CancelButton, 0, 0);
        FooterPanel.Controls.Add(new Panel { Width = 1, Height = 1, Margin = Padding.Empty }, 1, 0);
        FooterPanel.Controls.Add(BackButton, 2, 0);
        FooterPanel.Controls.Add(NextButton, 3, 0);

        BodyPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.CanvasBack,
            Padding = new Padding(20, 14, 20, 14),
        };
        UiLayoutHelper.AttachAutoScrollReflow(BodyPanel);

        Controls.Add(BodyPanel);
        Controls.Add(topDivider);
        Controls.Add(headerLayout);
        Controls.Add(bottomDivider);
        Controls.Add(FooterPanel);
    }

    public Panel BodyPanel { get; }

    public TableLayoutPanel FooterPanel { get; }

    public Button CancelButton { get; }

    public Button BackButton { get; }

    public Button NextButton { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string HeaderTitle
    {
        get => _titleLabel.Text;
        set => _titleLabel.Text = value ?? string.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string StepText
    {
        get => _stepLabel.Text;
        set => _stepLabel.Text = value ?? string.Empty;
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

    /// <summary>写盘正式开始后立即隐藏并禁用“上一步”（§1.5 流程第 3 项）。</summary>
    public void LockNavigationDuringWrite()
    {
        BackButton.Enabled = false;
        BackButton.Visible = false;
    }

    private Button CreateActionButton(string text, int tabIndex, bool isPrimary) =>
        new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(102, 36),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(6, 0, 6, 0),
            Font = isPrimary ? new Font(Font, FontStyle.Bold) : Font,
            Text = text,
            TabIndex = tabIndex,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };
}
