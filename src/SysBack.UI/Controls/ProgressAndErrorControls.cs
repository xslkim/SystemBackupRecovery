using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

/// <summary>
/// 长耗时操作进度展示控件（PLAN.md §1.5、§6.3；TASKS.md T15）。
/// 显示当前步骤、进度条、剩余时间估算（无法估算时显示“仍在进行中…”）、防断电提示及日志降级内存提示。
/// </summary>
public sealed class OperationProgressControl : UserControl
{
    private readonly Label _warningBannerLabel;
    private readonly Label _degradedJournalBannerLabel;
    private readonly Label _stepTitleLabel;
    private readonly Label _statusDetailLabel;
    private readonly ProgressBar _progressBar;

    public OperationProgressControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _warningBannerLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = $"[!] {UiTerminologyCatalog.PowerDoNotInterruptWarning}",
            Margin = new Padding(0, 0, 0, 6),
        };

        _degradedJournalBannerLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Text = $"[!] {UiTerminologyCatalog.JournalDegradedBanner}",
            Margin = new Padding(0, 0, 0, 6),
        };

        _stepTitleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold),
            Margin = new Padding(0, 2, 0, 4),
        };

        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 26,
            Minimum = 0,
            Maximum = 100,
            Margin = new Padding(0, 2, 0, 6),
        };

        _statusDetailLabel = new Label
        {
            AutoSize = true,
            Margin = Padding.Empty,
        };

        layout.Controls.Add(_warningBannerLabel, 0, 0);
        layout.Controls.Add(_degradedJournalBannerLabel, 0, 1);
        layout.Controls.Add(_stepTitleLabel, 0, 2);
        layout.Controls.Add(_progressBar, 0, 3);
        layout.Controls.Add(_statusDetailLabel, 0, 4);

        Controls.Add(layout);
    }

    public string StatusDetailText => _statusDetailLabel.Text;

    public void UpdateProgress(
        string currentStepTitle,
        int? percent,
        string? remainingEstimateText,
        bool isDegradedJournal = false)
    {
        _stepTitleLabel.Text = currentStepTitle ?? string.Empty;
        _degradedJournalBannerLabel.Visible = isDegradedJournal;

        if (percent is int p)
        {
            int clamped = Math.Clamp(p, 0, 100);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = clamped;
            string eta = string.IsNullOrWhiteSpace(remainingEstimateText)
                ? UiTerminologyCatalog.ProgressIndeterminateText
                : $"预计剩余时间：{remainingEstimateText}";
            _statusDetailLabel.Text = $"已完成 {clamped}% · {eta}";
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _statusDetailLabel.Text = UiTerminologyCatalog.ProgressIndeterminateText;
        }
    }
}

/// <summary>
/// 统一三段式错误展示控件（发生了什么、硬盘有没有被改动、现在该做什么 + 默认聚焦安全按钮 + 折叠“详细信息”）。
/// </summary>
public sealed class StructuredErrorControl : UserControl
{
    private readonly Button _toggleDetailsButton;
    private readonly TextBox _technicalDetailsBox;

    public StructuredErrorControl(UserErrorMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        Message = message;

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        Padding = new Padding(14, 12, 14, 12);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 7,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            Text = $"[!] {message.Title}",
            Margin = new Padding(0, 0, 0, 8),
        };

        Label whatLabel = CreateSectionLabel("1. 发生了什么：", message.WhatHappened);
        Label diskLabel = CreateSectionLabel("2. 硬盘有没有被改动：", message.DiskModificationStatus);
        Label nextLabel = CreateSectionLabel("3. 现在该做什么：", message.WhatToDoNext);

        var actionBar = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 6),
        };

        CancelOrReturnButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(100, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = message.CancelOrReturnActionText,
            TabIndex = 0,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };

        PrimaryActionButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(120, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = message.PrimaryActionText,
            TabIndex = 1,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };

        _toggleDetailsButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(110, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "显示详细信息(&D)",
            TabIndex = 2,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };

        _technicalDetailsBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 76,
            Visible = false,
            Text = message.TechnicalSummary.Replace("\n", Environment.NewLine, StringComparison.Ordinal),
            AccessibleName = "技术诊断详细信息",
        };

        _toggleDetailsButton.Click += (_, _) =>
        {
            _technicalDetailsBox.Visible = !_technicalDetailsBox.Visible;
            _toggleDetailsButton.Text = _technicalDetailsBox.Visible
                ? "收起详细信息(&D)"
                : "显示详细信息(&D)";
        };

        actionBar.Controls.Add(CancelOrReturnButton);
        actionBar.Controls.Add(PrimaryActionButton);
        actionBar.Controls.Add(_toggleDetailsButton);

        layout.Controls.Add(titleLabel, 0, 0);
        layout.Controls.Add(whatLabel, 0, 1);
        layout.Controls.Add(diskLabel, 0, 2);
        layout.Controls.Add(nextLabel, 0, 3);
        layout.Controls.Add(actionBar, 0, 4);
        layout.Controls.Add(_technicalDetailsBox, 0, 5);

        Controls.Add(layout);
    }

    public UserErrorMessage Message { get; }

    public Button CancelOrReturnButton { get; }

    public Button PrimaryActionButton { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsDetailsExpanded => _technicalDetailsBox.Visible;

    public void FocusSafeDefaultButton(Form? hostForm = null)
    {
        Form? targetForm = hostForm ?? FindForm();
        if (targetForm is not null)
        {
            targetForm.AcceptButton = null;
        }

        Control child = CancelOrReturnButton;
        Control? parent = child.Parent;
        while (parent is not null)
        {
            if (parent is ContainerControl container)
            {
                container.ActiveControl = child;
                child = container;
            }

            parent = parent.Parent;
        }

        CancelOrReturnButton.Select();
    }

    private Label CreateSectionLabel(string heading, string content) =>
        new()
        {
            AutoSize = true,
            Text = $"{heading}\n    {content}",
            Margin = new Padding(0, 0, 0, 6),
        };
}
