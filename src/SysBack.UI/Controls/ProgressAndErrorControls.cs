using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

public enum ProgressBannerMode
{
    DiskWriteDoNotPowerOff,
    NetworkDownload,
    ReadOnlyVerification
}

public sealed record ProgressStageBadge(string Title, bool IsCompleted, bool IsActive);

/// <summary>
/// 长耗时操作与网络下载进度展示控件（PLAN.md §1.5、§6.3；TASKS.md T15）。
/// 突出显示大号百分比数字、当前步骤、已下载/处理流量指标、剩余/已用时间及分阶段路线，彻底杜绝自动换行裁切。
/// </summary>
public sealed class OperationProgressControl : UserControl
{
    private readonly Panel _bannerCard;
    private readonly Label _warningBannerLabel;
    private readonly Label _degradedJournalBannerLabel;
    private readonly Label _stepTitleLabel;
    private readonly Label _bigPercentLabel;
    private readonly Label _statusDetailLabel;
    private readonly ProgressBar _progressBar;
    private readonly FlowLayoutPanel _stagesPanel;

    public OperationProgressControl()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(16, 14, 16, 14);
        Margin = new Padding(0, 0, 0, 10);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 6; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        _bannerCard = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.WarnBannerBack,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 10),
        };

        _warningBannerLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            Text = $"[!] {UiTerminologyCatalog.PowerDoNotInterruptWarning}",
            Margin = Padding.Empty,
        };
        _bannerCard.Controls.Add(_warningBannerLabel);

        _degradedJournalBannerLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            ForeColor = UiTheme.WarnBannerFore,
            Text = $"[!] {UiTerminologyCatalog.JournalDegradedBanner}",
            Margin = new Padding(0, 0, 0, 8),
        };

        var headerRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 2, 0, 6),
        };
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        headerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        headerRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _stepTitleLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Margin = new Padding(0, 4, 12, 2),
        };

        _bigPercentLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Font = new Font(Font.FontFamily, Font.Size * 1.65f, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccent,
            Text = "0%",
            Margin = new Padding(8, 0, 0, 0),
        };

        headerRow.Controls.Add(_stepTitleLabel, 0, 0);
        headerRow.Controls.Add(_bigPercentLabel, 1, 0);

        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 26,
            Minimum = 0,
            Maximum = 100,
            Margin = new Padding(0, 2, 0, 8),
        };

        _statusDetailLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            Margin = new Padding(0, 0, 0, 4),
        };

        _stagesPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Visible = false,
            Margin = new Padding(0, 6, 0, 0),
        };

        layout.Controls.Add(_bannerCard, 0, 0);
        layout.Controls.Add(_degradedJournalBannerLabel, 0, 1);
        layout.Controls.Add(headerRow, 0, 2);
        layout.Controls.Add(_progressBar, 0, 3);
        layout.Controls.Add(_statusDetailLabel, 0, 4);
        layout.Controls.Add(_stagesPanel, 0, 5);

        Controls.Add(layout);
    }

    public string StatusDetailText => _statusDetailLabel.Text;

    public string BigPercentText => _bigPercentLabel.Text;

    public void UpdateProgress(
        string currentStepTitle,
        int? percent,
        string? remainingEstimateText,
        bool isDegradedJournal = false)
    {
        string? etaText = string.IsNullOrWhiteSpace(remainingEstimateText)
            ? null
            : $"预计还需：{remainingEstimateText}";
        UpdateDetailedProgress(
            currentStepTitle,
            percent,
            transferMetricsText: null,
            timeEstimateOrElapsed: etaText,
            stages: null,
            bannerMode: ProgressBannerMode.DiskWriteDoNotPowerOff,
            isDegradedJournal: isDegradedJournal);
    }

    public void UpdateDetailedProgress(
        string currentStepTitle,
        int? percent,
        string? transferMetricsText = null,
        string? timeEstimateOrElapsed = null,
        IReadOnlyList<ProgressStageBadge>? stages = null,
        ProgressBannerMode bannerMode = ProgressBannerMode.DiskWriteDoNotPowerOff,
        bool isDegradedJournal = false)
    {
        if (IsDisposed || Disposing || _progressBar.IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            if (IsHandleCreated && !IsDisposed && !Disposing)
            {
                try
                {
                    BeginInvoke(() => UpdateDetailedProgress(
                        currentStepTitle,
                        percent,
                        transferMetricsText,
                        timeEstimateOrElapsed,
                        stages,
                        bannerMode,
                        isDegradedJournal));
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }

            return;
        }

        _stepTitleLabel.Text = currentStepTitle ?? string.Empty;
        _degradedJournalBannerLabel.Visible = isDegradedJournal;
        ApplyBannerStyle(bannerMode);

        if (percent is int p)
        {
            int clamped = Math.Clamp(p, 0, 100);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = clamped;
            _bigPercentLabel.Text = $"{clamped}%";

            var parts = new List<string>(3) { $"已完成 {clamped}%" };
            if (!string.IsNullOrWhiteSpace(transferMetricsText))
            {
                parts.Add(transferMetricsText.Trim());
            }

            parts.Add(string.IsNullOrWhiteSpace(timeEstimateOrElapsed)
                ? UiTerminologyCatalog.ProgressIndeterminateText
                : timeEstimateOrElapsed.Trim());

            _statusDetailLabel.Text = string.Join(" · ", parts);
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _bigPercentLabel.Text = "进行中";
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(transferMetricsText))
            {
                parts.Add(transferMetricsText.Trim());
            }

            parts.Add(string.IsNullOrWhiteSpace(timeEstimateOrElapsed)
                ? UiTerminologyCatalog.ProgressIndeterminateText
                : $"{timeEstimateOrElapsed.Trim()} · {UiTerminologyCatalog.ProgressIndeterminateText}");
            _statusDetailLabel.Text = string.Join(" · ", parts);
        }

        RenderStages(stages);
        if (ClientSize.Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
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

    private void ApplyBannerStyle(ProgressBannerMode mode)
    {
        switch (mode)
        {
            case ProgressBannerMode.NetworkDownload:
                _bannerCard.BackColor = UiTheme.WarnBannerBack;
                _warningBannerLabel.ForeColor = UiTheme.WarnBannerFore;
                _warningBannerLabel.Text = "[!] 正在从微软官方地址下载与配置启动组件，请保持联网，不要关闭窗口。";
                break;

            case ProgressBannerMode.ReadOnlyVerification:
                _bannerCard.BackColor = UiTheme.SafeBannerBack;
                _warningBannerLabel.ForeColor = UiTheme.SafeBannerFore;
                _warningBannerLabel.Text = "[✓] 正在顺序读取并核对文件完整性（只读检查，不会改动任何硬盘）。";
                break;

            default:
                _bannerCard.BackColor = UiTheme.WarnBannerBack;
                _warningBannerLabel.ForeColor = UiTheme.WarnBannerFore;
                _warningBannerLabel.Text = $"[!] {UiTerminologyCatalog.PowerDoNotInterruptWarning}";
                break;
        }
    }

    private void RenderStages(IReadOnlyList<ProgressStageBadge>? stages)
    {
        if (stages is null || stages.Count == 0)
        {
            if (_stagesPanel.Visible)
            {
                _stagesPanel.Visible = false;
                _stagesPanel.Controls.Clear();
            }

            return;
        }

        _stagesPanel.SuspendLayout();
        _stagesPanel.Controls.Clear();
        foreach (ProgressStageBadge s in stages)
        {
            string mark = s.IsCompleted ? "[✓]" : s.IsActive ? "[●]" : "[ ]";
            var lbl = new Label
            {
                AutoSize = true,
                Font = s.IsActive ? new Font(Font, FontStyle.Bold) : Font,
                ForeColor = s.IsCompleted
                    ? UiTheme.SafeBannerFore
                    : s.IsActive
                        ? UiTheme.BrandAccent
                        : UiTheme.TextSecondary,
                Text = $"{mark} {s.Title}",
                Margin = new Padding(0, 2, 16, 2),
            };
            _stagesPanel.Controls.Add(lbl);
        }

        _stagesPanel.Visible = true;
        _stagesPanel.ResumeLayout();
    }
}

/// <summary>
/// 统一三段式错误展示控件（原因、硬盘状态、下一步 + 默认聚焦安全按钮 + 折叠“详细信息”）。
/// 采用 <c>DockStyle.Top</c> + 动态折行宽度重排架构，100% 根除多行文字裁切底部按钮的问题。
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
        BackColor = UiTheme.CardBack;
        Padding = new Padding(16, 14, 16, 14);
        Margin = new Padding(0, 0, 0, 10);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 6; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        var titleBanner = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.DangerBannerBack,
            Padding = new Padding(10, 8, 10, 8),
            Margin = new Padding(0, 0, 0, 10),
        };
        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.12f, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            Text = $"[!] {message.Title}",
            Margin = Padding.Empty,
        };
        titleBanner.Controls.Add(titleLabel);

        bool untouched = message.DiskModificationStatus.Contains("未改动", StringComparison.Ordinal) ||
                         message.DiskModificationStatus.Contains("保持原样", StringComparison.Ordinal);

        Label whatLabel = CreateSectionLabel("• 原因：", message.WhatHappened, UiTheme.TextPrimary, bold: false);
        Label diskLabel = CreateSectionLabel(
            "• 硬盘状态：",
            message.DiskModificationStatus,
            untouched ? UiTheme.SafeBannerFore : UiTheme.DangerBannerFore,
            bold: true);
        Label nextLabel = CreateSectionLabel("• 下一步：", message.WhatToDoNext, UiTheme.TextPrimary, bold: false);

        var actionBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 8, 0, 4),
        };

        CancelOrReturnButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 36),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(0, 4, 10, 4),
            Text = message.CancelOrReturnActionText,
            TabIndex = 0,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };

        PrimaryActionButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 36),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(0, 4, 10, 4),
            Font = new Font(Font, FontStyle.Bold),
            Text = message.PrimaryActionText,
            TabIndex = 1,
            UseMnemonic = true,
            UseVisualStyleBackColor = true,
        };

        _toggleDetailsButton = new Button
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(116, 36),
            Padding = new Padding(12, 5, 12, 5),
            Margin = new Padding(0, 4, 0, 4),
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
            Height = 84,
            Visible = false,
            Margin = new Padding(0, 6, 0, 0),
            Text = message.TechnicalSummary.Replace("\n", Environment.NewLine, StringComparison.Ordinal),
            AccessibleName = "技术诊断详细信息",
        };

        _toggleDetailsButton.Click += (_, _) =>
        {
            _technicalDetailsBox.Visible = !_technicalDetailsBox.Visible;
            _toggleDetailsButton.Text = _technicalDetailsBox.Visible
                ? "收起详细信息(&D)"
                : "显示详细信息(&D)";
            if (Width > 40)
            {
                UiLayoutHelper.SyncWrappingTextWidths(this, Width);
            }

            PerformLayout();
            Parent?.PerformLayout();
        };

        actionBar.Controls.Add(CancelOrReturnButton);
        actionBar.Controls.Add(PrimaryActionButton);
        actionBar.Controls.Add(_toggleDetailsButton);

        layout.Controls.Add(titleBanner, 0, 0);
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

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
    }

    private Label CreateSectionLabel(string heading, string content, Color color, bool bold) =>
        new()
        {
            AutoSize = true,
            Font = bold ? new Font(Font, FontStyle.Bold) : Font,
            ForeColor = color,
            Text = $"{heading}{content}",
            Margin = new Padding(2, 0, 2, 8),
        };
}
