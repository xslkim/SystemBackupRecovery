using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using SysBack.Core.Text;

namespace SysBack.UI.Controls;

/// <summary>
/// 高危整盘清空 / 制作 U 盘专用的 4 位随机纯数字确认控件（PLAN.md §1.5、TASKS.md T15）。
/// 数字紧邻目标硬盘信息展示，禁用输入法，不要求输入任何中文或长序列号。
/// </summary>
public sealed class FourDigitConfirmControl : UserControl
{
    private readonly Label _targetDiskLabel;
    private readonly Label _promptAndCodeLabel;
    private readonly TextBox _digitInputBox;
    private readonly Label _matchStatusLabel;
    private string _expectedCode;

    public FourDigitConfirmControl(string targetDiskSummary, string? expectedCode = null)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(14, 12, 14, 12);

        _expectedCode = NormalizeOrGenerateCode(expectedCode);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 3,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _targetDiskLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = $"目标设备：{targetDiskSummary}",
            Margin = new Padding(0, 0, 0, 6),
        };

        _promptAndCodeLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.08f, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            Margin = new Padding(0, 4, 12, 4),
        };

        _digitInputBox = new TextBox
        {
            Width = 110,
            MaxLength = 4,
            ImeMode = ImeMode.Disable,
            AccessibleName = "输入 4 位确认数字",
            Margin = new Padding(0, 2, 0, 4),
        };
        _digitInputBox.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsAsciiDigit(e.KeyChar))
            {
                e.Handled = true;
            }
        };
        _digitInputBox.TextChanged += (_, _) => SanitizeInputAndNotify();

        _matchStatusLabel = new Label
        {
            AutoSize = true,
            Margin = new Padding(0, 4, 0, 0),
        };

        layout.Controls.Add(_targetDiskLabel, 0, 0);
        layout.SetColumnSpan(_targetDiskLabel, 2);
        layout.Controls.Add(_promptAndCodeLabel, 0, 1);
        layout.Controls.Add(_digitInputBox, 1, 1);
        layout.Controls.Add(_matchStatusLabel, 0, 2);
        layout.SetColumnSpan(_matchStatusLabel, 2);

        Controls.Add(layout);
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

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 40)
        {
            UiLayoutHelper.SyncWrappingTextWidths(this, Width);
        }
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
        string spacedCode = string.Join(" ", _expectedCode.ToCharArray());
        _promptAndCodeLabel.Text = $"确认设备无误后，请输入右侧 4 位数字：【 {spacedCode} 】";
        _matchStatusLabel.Text = IsCodeMatched
            ? "[✓] 数字核对一致，可以继续"
            : "[!] 请输入上方 4 位数字以解锁执行按钮";
        _matchStatusLabel.ForeColor = IsCodeMatched ? UiTheme.SafeBannerFore : UiTheme.TextSecondary;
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
}

/// <summary>
/// BitLocker 48 位恢复密钥 8×6 分组输入与逐组校验控件（PLAN.md §1.5、TASKS.md T15）。
/// 显示密钥 ID 前 8 位及 https://aka.ms/myrecoverykey 查找指引；支持纯键盘跨组输入与一键清空内存中的敏感文本。
/// </summary>
public sealed class RecoveryKeyInputControl : UserControl
{
    private readonly Label _guidanceLabel;
    private readonly TextBox[] _groupBoxes = new TextBox[BitLockerKeyValidator.GroupCount];
    private readonly Label _validationStatusLabel;
    private bool _suppressEvents;

    public RecoveryKeyInputControl(string? keyIdPrefix8 = null)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BorderStyle = BorderStyle.FixedSingle;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(14, 12, 14, 12);

        string safeKeyPrefix = string.IsNullOrWhiteSpace(keyIdPrefix8)
            ? "未知"
            : keyIdPrefix8.Trim()[..Math.Min(8, keyIdPrefix8.Trim().Length)];

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
        };
        rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _guidanceLabel = new Label
        {
            AutoSize = true,
            ForeColor = UiTheme.TextPrimary,
            Text = $"此分区已开启加密。请输入密钥 ID 前 8 位为【{safeKeyPrefix}】的 48 位 BitLocker 恢复密钥。\n" +
                   "可在手机浏览器打开 https://aka.ms/myrecoverykey 登录查询。",
            Margin = new Padding(0, 0, 0, 8),
        };

        var groupsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
        };

        for (int i = 0; i < _groupBoxes.Length; i++)
        {
            int groupIndex = i;
            var box = new TextBox
            {
                Width = 74,
                MaxLength = BitLockerKeyValidator.DigitsPerGroup,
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
            Text = "[!] 请输入完整的 8 组（共 48 位）恢复密钥数字",
            Margin = Padding.Empty,
        };

        rootLayout.Controls.Add(_guidanceLabel, 0, 0);
        rootLayout.Controls.Add(groupsPanel, 0, 1);
        rootLayout.Controls.Add(_validationStatusLabel, 0, 2);

        Controls.Add(rootLayout);
    }

    public event EventHandler? ValidationChanged;

    public string GuidanceText => _guidanceLabel.Text;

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
            if (t.Length == BitLockerKeyValidator.DigitsPerGroup)
            {
                completedCount++;
                if (!BitLockerKeyValidator.IsValidSixDigitGroup(t))
                {
                    wrongCompletedGroups.Add(i + 1);
                }
            }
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
