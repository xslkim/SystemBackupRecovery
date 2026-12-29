using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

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
        MinimumSize = new Size(640, 480);

        var headerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(16, 12, 16, 10),
            BackColor = SystemColors.Window,
        };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.25f, FontStyle.Bold),
            Text = "SysBack",
            Margin = new Padding(0, 0, 0, 4),
        };

        _stepLabel = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = string.Empty,
            Margin = Padding.Empty,
        };

        headerLayout.Controls.Add(_titleLabel, 0, 0);
        headerLayout.Controls.Add(_stepLabel, 0, 1);

        FooterPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            Padding = new Padding(16, 10, 16, 12),
            BackColor = SystemColors.ControlLight,
        };
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        FooterPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        CancelButton = CreateActionButton("取消(&C)", tabIndex: 0);
        BackButton = CreateActionButton("上一步(&B)", tabIndex: 1);
        NextButton = CreateActionButton("下一步(&N)", tabIndex: 2);

        FooterPanel.Controls.Add(CancelButton, 0, 0);
        FooterPanel.Controls.Add(new Panel { Width = 1, Height = 1, Margin = Padding.Empty }, 1, 0);
        FooterPanel.Controls.Add(BackButton, 2, 0);
        FooterPanel.Controls.Add(NextButton, 3, 0);

        BodyPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(16, 12, 16, 12),
        };

        Controls.Add(BodyPanel);
        Controls.Add(FooterPanel);
        Controls.Add(headerLayout);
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

    private static Button CreateActionButton(string text, int tabIndex) =>
        new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(6, 0, 6, 0),
            Text = text,
            TabIndex = tabIndex,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };
}
