using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

/// <summary>
/// 高危整盘清空 / 制作 U 盘专用的 4 位随机纯数字圆角确认卡片（对照原型图 2 重构；PLAN.md §1.5、TASKS.md T15）。
/// 左侧显示目标设备与 4 枚立体键帽数字徽章，右侧为现代圆角大号输入框；禁用输入法，无需抄写序列号。
/// </summary>
public sealed class FourDigitConfirmControl : UserControl
{
    private readonly Label _targetDiskLabel;
    private readonly Label _promptLabel;
    private readonly KeycapCodeStrip _keycapStrip;
    private readonly ModernCardPanel _inputHostCard;
    private readonly TextBox _digitInputBox;
    private string _expectedCode;

    public FourDigitConfirmControl(string targetDiskSummary, string? expectedCode = null)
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
        Padding = new Padding(18, 12, 18, 12);

        _expectedCode = NormalizeOrGenerateCode(expectedCode);

        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
        };
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var leftCol = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 0, 12, 0),
        };
        leftCol.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        leftCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftCol.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _targetDiskLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = $"目标设备：{targetDiskSummary}",
            Margin = new Padding(0, 0, 0, 6),
        };

        var codeRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
        };

        _promptLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = "请输入右侧 4 位确认码：",
            Margin = new Padding(0, 6, 6, 2),
        };

        _keycapStrip = new KeycapCodeStrip(_expectedCode)
        {
            Margin = new Padding(0, 1, 0, 1),
        };

        codeRow.Controls.Add(_promptLabel);
        codeRow.Controls.Add(_keycapStrip);
        leftCol.Controls.Add(_targetDiskLabel, 0, 0);
        leftCol.Controls.Add(codeRow, 0, 1);

        _inputHostCard = new ModernCardPanel
        {
            AutoSize = false,
            Size = new Size(176, 40),
            MinimumSize = new Size(164, 38),
            CornerRadius = 8,
            CardFillColor = Color.White,
            BorderColor = Color.FromArgb(148, 163, 184),
            Padding = new Padding(10, 7, 10, 5),
            Anchor = AnchorStyles.Right,
            Margin = new Padding(4, 6, 0, 4),
        };

        _digitInputBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = Color.White,
            ForeColor = UiTheme.TextPrimary,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            TextAlign = HorizontalAlignment.Center,
            MaxLength = 4,
            PlaceholderText = "输入 4 位数字",
            ImeMode = ImeMode.Disable,
            AccessibleName = "输入 4 位确认数字",
        };
        _digitInputBox.GotFocus += (_, _) => UpdateInputBorderState();
        _digitInputBox.LostFocus += (_, _) => UpdateInputBorderState();
        _digitInputBox.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsAsciiDigit(e.KeyChar))
            {
                e.Handled = true;
            }
        };
        _digitInputBox.TextChanged += (_, _) => SanitizeInputAndNotify();
        _inputHostCard.Controls.Add(_digitInputBox);
        _inputHostCard.Click += (_, _) => _digitInputBox.Focus();

        outer.Controls.Add(leftCol, 0, 0);
        outer.Controls.Add(_inputHostCard, 1, 0);

        Controls.Add(outer);
        RefreshCodeDisplay();
    }

    public event EventHandler? MatchStateChanged;

    public string ExpectedCode => _expectedCode;

    public string EnteredText => _digitInputBox.Text;

    public bool IsCodeMatched => string.Equals(_digitInputBox.Text, _expectedCode, StringComparison.Ordinal);

    public void RegenerateCode()
    {
        _expectedCode = NormalizeOrGenerateCode(null);
        _digitInputBox.Text = string.Empty;
        RefreshCodeDisplay();
        MatchStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnterDigits(string raw)
    {
        var sb = new StringBuilder(4);
        if (!string.IsNullOrEmpty(raw))
        {
            foreach (char c in raw)
            {
                if (char.IsAsciiDigit(c) && sb.Length < 4)
                {
                    sb.Append(c);
                }
            }
        }

        _digitInputBox.Text = sb.ToString();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        int boxH = Math.Max(38, (Font.Height * 2) + 4);
        int boxW = Math.Max(168, Font.Height * 10);
        _inputHostCard.Size = new Size(boxW, boxH);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);

        Color accent = IsCodeMatched ? Color.FromArgb(16, 185, 129) : Color.FromArgb(245, 158, 11);
        Color border = IsCodeMatched ? UiTheme.SafeBannerBorder : UiTheme.CardBorder;
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, border, accent, 1f);
    }

    private void SanitizeInputAndNotify()
    {
        var sb = new StringBuilder(4);
        foreach (char c in _digitInputBox.Text)
        {
            if (char.IsAsciiDigit(c) && sb.Length < 4)
            {
                sb.Append(c);
            }
        }

        string clean = sb.ToString();
        if (!string.Equals(_digitInputBox.Text, clean, StringComparison.Ordinal))
        {
            _digitInputBox.Text = clean;
            _digitInputBox.SelectionStart = clean.Length;
            return;
        }

        RefreshCodeDisplay();
        MatchStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshCodeDisplay()
    {
        _keycapStrip.SetCode(_expectedCode, IsCodeMatched);
        _promptLabel.Text = IsCodeMatched
            ? "[✓] 确认码已核对一致："
            : "请输入右侧 4 位确认码：";
        _promptLabel.ForeColor = IsCodeMatched ? UiTheme.SafeBannerFore : UiTheme.TextPrimary;
        UpdateInputBorderState();
        Invalidate();
    }

    private void UpdateInputBorderState()
    {
        if (IsCodeMatched)
        {
            _inputHostCard.BorderColor = Color.FromArgb(16, 185, 129);
            _inputHostCard.BorderWidth = 1.6f;
        }
        else if (_digitInputBox.Focused)
        {
            _inputHostCard.BorderColor = UiTheme.BrandAccent;
            _inputHostCard.BorderWidth = 1.6f;
        }
        else
        {
            _inputHostCard.BorderColor = Color.FromArgb(148, 163, 184);
            _inputHostCard.BorderWidth = 1f;
        }
    }

    private static string NormalizeOrGenerateCode(string? candidate)
    {
        if (!string.IsNullOrEmpty(candidate) && candidate.Length == 4 && candidate.All(char.IsAsciiDigit))
        {
            return candidate;
        }

        int value = RandomNumberGenerator.GetInt32(1000, 10000);
        return value.ToString("D4", CultureInfo.InvariantCulture);
    }

    private sealed class KeycapCodeStrip : Control
    {
        private string _code;
        private bool _matched;

        public KeycapCodeStrip(string code)
        {
            _code = code;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint,
                true);
            TabStop = false;
            UpdateMetrics();
        }

        public void SetCode(string code, bool matched)
        {
            _code = code;
            _matched = matched;
            AccessibleName = $"确认码 {string.Join(" ", code.ToCharArray())}";
            UpdateMetrics();
            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            UpdateMetrics();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CardBack));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            int capH = Math.Max(28, Height - 2);
            int capW = Math.Max(26, (Width - 20) / 4);
            const int gap = 5;

            using var digitFont = new Font(Font.FontFamily, Font.Size * 1.08f, FontStyle.Bold);
            Color fill = _matched ? UiTheme.SafeBannerBack : Color.FromArgb(15, 23, 42);
            Color border = _matched ? UiTheme.SafeBannerBorder : Color.FromArgb(51, 65, 85);
            Color fore = _matched ? UiTheme.SafeBannerFore : Color.White;

            for (int i = 0; i < Math.Min(4, _code.Length); i++)
            {
                int x = 1 + (i * (capW + gap));
                var rect = new Rectangle(x, 1, capW, capH - 1);
                using GraphicsPath path = UiGraphics.CreateRoundedPath(rect, 6);
                using (var b = new SolidBrush(fill))
                {
                    g.FillPath(b, path);
                }

                using (var p = new Pen(border, 1f))
                {
                    g.DrawPath(p, path);
                }

                TextRenderer.DrawText(
                    g,
                    _code[i].ToString(),
                    digitFont,
                    rect,
                    fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        private void UpdateMetrics()
        {
            int capH = Math.Max(28, Font.Height + 12);
            int capW = Math.Max(26, Font.Height + 10);
            Size = new Size((capW * 4) + 18, capH + 2);
        }
    }
}

/// <summary>
/// BitLocker 48 位恢复密钥 8×6 分组输入与逐组校验圆角卡片控件（PLAN.md §1.5、TASKS.md T15）。
/// 显示密钥 ID 前 8 位及 https://aka.ms/myrecoverykey 查找指引；支持纯键盘跨组输入与一键清空内存中的敏感文本。
/// </summary>
public sealed class RecoveryKeyInputControl : UserControl
{
    private readonly Label _guidanceLabel;
    private readonly string _guidanceFullText;
    private readonly TextBox[] _groupBoxes = new TextBox[BitLockerKeyValidator.GroupCount];
    private readonly Label _validationStatusLabel;
    private bool _suppressEvents;

    public RecoveryKeyInputControl(string? keyIdPrefix8 = null)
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
        Padding = new Padding(18, 12, 16, 12);

        string safeKeyPrefix = string.IsNullOrWhiteSpace(keyIdPrefix8)
            ? "未知"
            : keyIdPrefix8.Trim()[..Math.Min(8, keyIdPrefix8.Trim().Length)];

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 3,
        };
        rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var guideRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8),
        };

        string fullGuidance = $"此分区已开启加密。请输入密钥 ID 前 8 位为【{safeKeyPrefix}】的 48 位 BitLocker 恢复密钥。\n" +
                              "可在手机浏览器打开 https://aka.ms/myrecoverykey 登录查询，密钥仅留内存绝不落盘。";

        _guidanceLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = $"密钥 ID：{safeKeyPrefix}",
            Margin = new Padding(0, 4, 8, 2),
        };
        _guidanceFullText = fullGuidance;

        var helpPill = new StatusPillControl("? 如何查找恢复密钥", StatusPillTone.Brand, fullGuidance)
        {
            Margin = Padding.Empty,
        };
        guideRow.Controls.Add(_guidanceLabel);
        guideRow.Controls.Add(helpPill);

        var groupsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
        };

        for (int i = 0; i < _groupBoxes.Length; i++)
        {
            int groupIndex = i;
            var box = new TextBox
            {
                Width = 76,
                MaxLength = BitLockerKeyValidator.DigitsPerGroup,
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = HorizontalAlignment.Center,
                ImeMode = ImeMode.Disable,
                AccessibleName = $"恢复密钥第 {i + 1} 组（6 位数字）",
                Margin = new Padding(0, 2, 6, 4),
            };

            box.KeyPress += (_, e) =>
            {
                if (!char.IsControl(e.KeyChar) && !char.IsAsciiDigit(e.KeyChar))
                {
                    e.Handled = true;
                }
            };

            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Back && box.SelectionStart == 0 && box.SelectionLength == 0 && groupIndex > 0)
                {
                    TextBox prev = _groupBoxes[groupIndex - 1];
                    prev.Focus();
                    prev.SelectionStart = prev.Text.Length;
                }
            };

            box.TextChanged += (_, _) => OnGroupBoxTextChanged(groupIndex);
            _groupBoxes[i] = box;
            groupsPanel.Controls.Add(box);
        }

        _validationStatusLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = "[!] 请输入完整的 8 组（共 48 位）恢复密钥数字",
            Margin = Padding.Empty,
        };

        rootLayout.Controls.Add(guideRow, 0, 0);
        rootLayout.Controls.Add(groupsPanel, 0, 1);
        rootLayout.Controls.Add(_validationStatusLabel, 0, 2);

        Controls.Add(rootLayout);
    }

    public event EventHandler? ValidationChanged;

    public string GuidanceText => _guidanceFullText;

    public string ValidationStatusText => _validationStatusLabel.Text;

    public bool IsValidRecoveryKey => BitLockerKeyValidator.Validate(GetNormalized48Digits()).IsValid;

    public void SetFullRecoveryKeyInput(string? rawInput)
    {
        string digits = BitLockerKeyValidator.ExtractDigitsOnly(rawInput);
        _suppressEvents = true;
        try
        {
            for (int i = 0; i < _groupBoxes.Length; i++)
            {
                int start = i * BitLockerKeyValidator.DigitsPerGroup;
                if (start >= digits.Length)
                {
                    _groupBoxes[i].Text = string.Empty;
                }
                else
                {
                    int len = Math.Min(BitLockerKeyValidator.DigitsPerGroup, digits.Length - start);
                    _groupBoxes[i].Text = digits.Substring(start, len);
                }
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        UpdateValidationState();
    }

    public string GetNormalized48Digits()
    {
        var sb = new StringBuilder(BitLockerKeyValidator.TotalDigits);
        foreach (TextBox box in _groupBoxes)
        {
            sb.Append(box.Text);
        }

        return sb.ToString();
    }

    /// <summary>解锁提交或取消后立即抹除界面输入框中的恢复密钥，防止残留（§5.1、§6.5）。</summary>
    public void ClearSensitiveInput()
    {
        _suppressEvents = true;
        try
        {
            foreach (TextBox box in _groupBoxes)
            {
                box.Clear();
            }
        }
        finally
        {
            _suppressEvents = false;
        }

        UpdateValidationState();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, UiTheme.CardBorder, UiTheme.BrandAccent);
    }

    private void OnGroupBoxTextChanged(int groupIndex)
    {
        if (_suppressEvents)
        {
            return;
        }

        TextBox current = _groupBoxes[groupIndex];
        string digits = BitLockerKeyValidator.ExtractDigitsOnly(current.Text);
        if (!string.Equals(current.Text, digits, StringComparison.Ordinal))
        {
            _suppressEvents = true;
            current.Text = digits;
            current.SelectionStart = digits.Length;
            _suppressEvents = false;
        }

        if (digits.Length == BitLockerKeyValidator.DigitsPerGroup && groupIndex + 1 < _groupBoxes.Length)
        {
            _groupBoxes[groupIndex + 1].Focus();
        }

        UpdateValidationState();
    }

    private void UpdateValidationState()
    {
        var wrongCompletedGroups = new List<int>();
        int completedCount = 0;

        for (int i = 0; i < _groupBoxes.Length; i++)
        {
            string t = _groupBoxes[i].Text;
            bool isBad = false;
            if (t.Length == BitLockerKeyValidator.DigitsPerGroup)
            {
                completedCount++;
                if (!BitLockerKeyValidator.IsValidSixDigitGroup(t))
                {
                    wrongCompletedGroups.Add(i + 1);
                    isBad = true;
                }
            }

            _groupBoxes[i].BackColor = isBad ? UiTheme.DangerBannerBack : Color.White;
            _groupBoxes[i].ForeColor = isBad ? UiTheme.DangerBannerFore : UiTheme.TextPrimary;
        }

        if (wrongCompletedGroups.Count > 0)
        {
            string joined = string.Join("、", wrongCompletedGroups.Select(n => $"第 {n} 组"));
            _validationStatusLabel.Text = $"[!] {joined} 数字有误，请核对是否抄错";
            _validationStatusLabel.ForeColor = UiTheme.DangerBannerFore;
        }
        else if (completedCount == BitLockerKeyValidator.GroupCount)
        {
            _validationStatusLabel.Text = "[✓] 8 组恢复密钥数字格式校验通过";
            _validationStatusLabel.ForeColor = UiTheme.SafeBannerFore;
        }
        else
        {
            _validationStatusLabel.Text = $"[!] 已输入 {completedCount} / 8 组数字";
            _validationStatusLabel.ForeColor = UiTheme.TextSecondary;
        }

        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }
}
