using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

public enum ProgressBannerMode
{
    DiskWriteDoNotPowerOff,
    NetworkDownload,
    ReadOnlyVerification,
    ReadOnlySystemCheck
}

public sealed record ProgressStageBadge(string Title, bool IsCompleted, bool IsActive);

/// <summary>
/// 现代圆角长耗时操作与网络下载进度展示卡片控件（PLAN.md §1.5、§6.3；TASKS.md T15）。
/// 突出显示大号百分比数字、现代抗锯齿胶囊进度条、流量指标、剩余/已用时间及分阶段路线。
/// </summary>
public sealed class OperationProgressControl : UserControl
{
    private readonly ModernCardPanel _bannerCard;
    private readonly Label _warningBannerLabel;
    private readonly Label _degradedJournalBannerLabel;
    private readonly Label _stepTitleLabel;
    private readonly Label _bigPercentLabel;
    private readonly Label _statusDetailLabel;
    private readonly SleekProgressBar _sleekBar;
    private readonly FlowLayoutPanel _stagesPanel;

    public OperationProgressControl()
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
        BackColor = UiTheme.CardBack;
        Padding = new Padding(18, 14, 18, 14);
        Margin = new Padding(0, 0, 0, 10);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 6,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 6; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        _bannerCard = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.WarnBannerBack,
            BorderColor = UiTheme.WarnBannerBorder,
            LeftAccentColor = UiTheme.AmberAccent,
            Padding = new Padding(14, 8, 12, 8),
            Margin = new Padding(0, 0, 0, 12),
        };

        _warningBannerLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.WarnBannerFore,
            BackColor = Color.Transparent,
            Text = $"[!] {UiTerminologyCatalog.PowerDoNotInterruptWarning}",
            Margin = Padding.Empty,
        };
        _bannerCard.Controls.Add(_warningBannerLabel);

        _degradedJournalBannerLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            ForeColor = UiTheme.WarnBannerFore,
            BackColor = Color.Transparent,
            Text = $"[!] {UiTerminologyCatalog.JournalDegradedBanner}",
            Margin = new Padding(0, 0, 0, 8),
        };

        var headerRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 2, 0, 8),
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
            BackColor = Color.Transparent,
            Margin = new Padding(0, 4, 12, 2),
        };

        _bigPercentLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Font = new Font(Font.FontFamily, Font.Size * 1.65f, FontStyle.Bold),
            ForeColor = UiTheme.BrandAccent,
            BackColor = Color.Transparent,
            Text = "0%",
            Margin = new Padding(8, 0, 0, 0),
        };

        headerRow.Controls.Add(_stepTitleLabel, 0, 0);
        headerRow.Controls.Add(_bigPercentLabel, 1, 0);

        _sleekBar = new SleekProgressBar
        {
            Dock = DockStyle.Top,
            Height = 14,
            Margin = new Padding(0, 2, 0, 10),
        };

        _statusDetailLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4),
        };

        _stagesPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Visible = false,
            Margin = new Padding(0, 8, 0, 0),
        };

        layout.Controls.Add(_bannerCard, 0, 0);
        layout.Controls.Add(_degradedJournalBannerLabel, 0, 1);
        layout.Controls.Add(headerRow, 0, 2);
        layout.Controls.Add(_sleekBar, 0, 3);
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
        if (IsDisposed || Disposing || _sleekBar.IsDisposed)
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
            _sleekBar.SetPercent(clamped);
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
            _sleekBar.SetPercent(null);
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
            PerformLayout();
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, UiTheme.CardBorder);
    }

    private void ApplyBannerStyle(ProgressBannerMode mode)
    {
        switch (mode)
        {
            case ProgressBannerMode.NetworkDownload:
                _bannerCard.CardFillColor = UiTheme.BrandSoftBack;
                _bannerCard.BorderColor = UiTheme.CardHoverBorder;
                _bannerCard.LeftAccentColor = UiTheme.BrandAccent;
                _warningBannerLabel.ForeColor = UiTheme.BrandAccentPressed;
                _warningBannerLabel.Text = "☁ 正在下载配置微软启动工具（保持联网）";
                HoverHelp.Bind(_bannerCard, "正在从微软官方地址下载并核验数字签名，请保持联网，不要关闭窗口。");
                break;

            case ProgressBannerMode.ReadOnlyVerification:
                _bannerCard.CardFillColor = UiTheme.SafeBannerBack;
                _bannerCard.BorderColor = UiTheme.SafeBannerBorder;
                _bannerCard.LeftAccentColor = UiTheme.EmeraldAccent;
                _warningBannerLabel.ForeColor = UiTheme.SafeBannerFore;
                _warningBannerLabel.Text = "✓ 只读完整性校验（不改动硬盘）";
                HoverHelp.Bind(_bannerCard, "正在顺序读取并核对备份文件完整性，全程只读，不会改动任何硬盘。");
                break;

            case ProgressBannerMode.ReadOnlySystemCheck:
                _bannerCard.CardFillColor = UiTheme.SafeBannerBack;
                _bannerCard.BorderColor = UiTheme.SafeBannerBorder;
                _bannerCard.LeftAccentColor = UiTheme.EmeraldAccent;
                _warningBannerLabel.ForeColor = UiTheme.SafeBannerFore;
                _warningBannerLabel.Text = "✓ 只读环境与安全检查";
                HoverHelp.Bind(_bannerCard, "正在做备份前环境、空间与文件加密安全检查，尚未开始写盘。");
                break;

            default:
                _bannerCard.CardFillColor = UiTheme.WarnBannerBack;
                _bannerCard.BorderColor = UiTheme.WarnBannerBorder;
                _bannerCard.LeftAccentColor = UiTheme.AmberAccent;
                _warningBannerLabel.ForeColor = UiTheme.WarnBannerFore;
                _warningBannerLabel.Text = "⚡ 请勿断电或拔盘";
                HoverHelp.Bind(_bannerCard, UiTerminologyCatalog.PowerDoNotInterruptWarning);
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
                BackColor = Color.Transparent,
                Text = $"{mark} {s.Title}",
                Margin = new Padding(0, 2, 16, 2),
            };
            _stagesPanel.Controls.Add(lbl);
        }

        _stagesPanel.Visible = true;
        _stagesPanel.ResumeLayout();
    }

    private sealed class SleekProgressBar : Control
    {
        private readonly System.Windows.Forms.Timer _marqueeTimer;
        private int? _percent = 0;
        private double _marqueePhase;

        public SleekProgressBar()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint,
                true);
            TabStop = false;
            AccessibleRole = AccessibleRole.ProgressBar;

            _marqueeTimer = new System.Windows.Forms.Timer { Interval = 40 };
            _marqueeTimer.Tick += (_, _) =>
            {
                if (IsDisposed || !Visible || _percent is not null)
                {
                    _marqueeTimer.Stop();
                    return;
                }

                _marqueePhase = (_marqueePhase + 0.032) % 1.0;
                Invalidate();
            };
        }

        public void SetPercent(int? percent)
        {
            _percent = percent;
            AccessibleDescription = percent is int p ? $"{p}%" : "进行中";
            SyncMarqueeTimer();
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            SyncMarqueeTimer();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SyncMarqueeTimer();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _marqueeTimer.Stop();
                _marqueeTimer.Dispose();
            }

            base.Dispose(disposing);
        }

        private void SyncMarqueeTimer()
        {
            bool shouldRun = _percent is null && Visible && IsHandleCreated && !IsDisposed;
            if (shouldRun && !_marqueeTimer.Enabled)
            {
                _marqueeTimer.Start();
            }
            else if (!shouldRun && _marqueeTimer.Enabled)
            {
                _marqueeTimer.Stop();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CardBack));
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var trackRect = new Rectangle(0, 1, Math.Max(12, Width - 1), Math.Max(8, Height - 3));
            int radius = trackRect.Height / 2;

            using (GraphicsPath trackPath = UiGraphics.CreateRoundedPath(trackRect, radius))
            using (var trackBrush = new SolidBrush(Color.FromArgb(226, 232, 240)))
            {
                g.FillPath(trackBrush, trackPath);
            }

            if (_percent is int pct)
            {
                if (pct > 0)
                {
                    int fillW = Math.Max(trackRect.Height, (int)Math.Round(trackRect.Width * (pct / 100.0)));
                    fillW = Math.Min(trackRect.Width, fillW);
                    var fillRect = new Rectangle(trackRect.Left, trackRect.Top, fillW, trackRect.Height);

                    using GraphicsPath fillPath = UiGraphics.CreateRoundedPath(fillRect, radius);
                    using var grad = new LinearGradientBrush(
                        fillRect,
                        Color.FromArgb(59, 130, 246),
                        UiTheme.BrandAccent,
                        LinearGradientMode.Horizontal);
                    g.FillPath(grad, fillPath);
                }
            }
            else
            {
                double wave = 0.5 - (0.5 * Math.Cos(_marqueePhase * Math.PI * 2.0));
                int pillW = Math.Clamp((int)Math.Round(trackRect.Width * 0.32), trackRect.Height * 2, trackRect.Width);
                int pillX = trackRect.Left + (int)Math.Round((trackRect.Width - pillW) * wave);
                var pillRect = new Rectangle(pillX, trackRect.Top, pillW, trackRect.Height);

                using GraphicsPath pillPath = UiGraphics.CreateRoundedPath(pillRect, radius);
                using var grad = new LinearGradientBrush(
                    pillRect,
                    Color.FromArgb(96, 165, 250),
                    UiTheme.BrandAccent,
                    LinearGradientMode.Horizontal);
                g.FillPath(grad, pillPath);
            }
        }
    }
}

/// <summary>
/// 现代圆角三段式错误展示卡片控件（原因、硬盘状态、下一步 + 默认聚焦安全按钮 + 折叠“详细信息”）。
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
        BackColor = UiTheme.CardBack;
        Padding = new Padding(18, 14, 18, 14);
        Margin = new Padding(0, 0, 0, 10);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 6,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int i = 0; i < 6; i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        var titleBanner = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.DangerBannerBack,
            BorderColor = UiTheme.DangerBannerBorder,
            LeftAccentColor = UiTheme.DangerAccent,
            Padding = new Padding(14, 8, 12, 8),
            Margin = new Padding(0, 0, 0, 12),
        };
        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.12f, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            BackColor = Color.Transparent,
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
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 8, 0, 4),
        };

        CancelOrReturnButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(106, 36),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(0, 4, 10, 4),
            Text = message.CancelOrReturnActionText,
            TabIndex = 0,
        };

        PrimaryActionButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(124, 36),
            Padding = new Padding(14, 5, 14, 5),
            Margin = new Padding(0, 4, 10, 4),
            Text = message.PrimaryActionText,
            TabIndex = 1,
        };

        _toggleDetailsButton = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(116, 36),
            Padding = new Padding(12, 5, 12, 5),
            Margin = new Padding(0, 4, 0, 4),
            Text = "显示详细信息(&D)",
            TabIndex = 2,
        };

        _technicalDetailsBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 250, 252),
            Height = 84,
            Visible = false,
            Margin = new Padding(0, 8, 0, 0),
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

        // 遵循高危/错误页保留 1-2 行精简警示条的决策，同时将详细处理说明绑定到主按钮悬停浮层
        HoverHelp.Bind(PrimaryActionButton, $"原因：{message.WhatHappened}\n建议：{message.WhatToDoNext}", includeChildren: false);
        HoverHelp.Bind(_toggleDetailsButton, "点击展开或收起技术诊断摘要（仅用于排错参考）。", includeChildren: false);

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
            PerformLayout();
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, UiTheme.DangerBannerBorder);
    }

    private Label CreateSectionLabel(string heading, string content, Color color, bool bold) =>
        new()
        {
            AutoSize = true,
            Font = bold ? new Font(Font, FontStyle.Bold) : Font,
            ForeColor = color,
            BackColor = Color.Transparent,
            Text = $"{heading}{content}",
            Margin = new Padding(2, 0, 2, 8),
        };
}
