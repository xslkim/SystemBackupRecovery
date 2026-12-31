using System.Drawing;
using System.Drawing.Printing;
using System.Text;
using System.Windows.Forms;
using SysBack.App.Views;
using SysBack.UI.Controls;

namespace SysBack.App.Media;

/// <summary>
/// 自绘的“一页离线恢复说明”预览、保存与打印窗口（绝不依赖系统 Shell <c>SaveFileDialog</c> 或 <c>PrintDialog</c>）。
/// </summary>
public sealed class OnePageRecoveryGuideDialog : Form
{
    private readonly string _guideText;
    private readonly Func<IReadOnlyList<BrowserVolumeItem>> _volumesProvider;
    private readonly Func<BrowserFileSystemCallbacks> _callbacksProvider;
    private readonly ComboBox _printerCombo;
    private readonly Label _statusLabel;

    public OnePageRecoveryGuideDialog(
        string guideText,
        Func<IReadOnlyList<BrowserVolumeItem>> volumesProvider,
        Func<string, IReadOnlyList<string>> subdirProvider)
        : this(
            guideText,
            volumesProvider,
            () => new BrowserFileSystemCallbacks(
                ListEntries: (dir, _) => subdirProvider(dir)
                    .Select(name => new BrowserFileSystemEntry(
                        name,
                        dir.EndsWith('\\') ? dir + name : dir + @"\" + name,
                        BrowserEntryKind.Directory,
                        SizeBytes: null,
                        ModifiedLocal: null))
                    .ToArray()))
    {
    }

    public OnePageRecoveryGuideDialog(
        string guideText,
        Func<IReadOnlyList<BrowserVolumeItem>> volumesProvider,
        Func<BrowserFileSystemCallbacks> callbacksProvider)
    {
        _guideText = guideText ?? string.Empty;
        _volumesProvider = volumesProvider;
        _callbacksProvider = callbacksProvider;

        Text = "打印或保存一页离线恢复说明";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        MinimumSize = new Size(700, 500);
        ClientSize = new Size(760, 540);
        BackColor = UiTheme.CanvasBack;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "建议将下方说明打印出来或拍张照片保存在手机里，以便电脑无法开机时随时对照：",
            Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);

        var previewBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = _guideText.Replace("\n", Environment.NewLine, StringComparison.Ordinal),
            AccessibleName = "一页离线恢复说明正文"
        };
        root.Controls.Add(previewBox, 0, 1);

        _statusLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 8, 0, 4)
        };
        root.Controls.Add(_statusLabel, 0, 2);

        var actionBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 0)
        };

        var closeBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "关闭(&C)",
            DialogResult = DialogResult.OK
        };

        var saveTxtBtn = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(150, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "保存到文件夹(&S)...",
        };
        saveTxtBtn.Click += (_, _) => HandleSaveToFolder();

        _printerCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 210,
            Margin = new Padding(8, 6, 4, 4),
            AccessibleName = "选择打印机"
        };
        PopulatePrinters();

        var printBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(120, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "立即打印(&P)",
            Enabled = _printerCombo.Items.Count > 0
        };
        printBtn.Click += (_, _) => HandlePrint();

        actionBar.Controls.Add(closeBtn);
        actionBar.Controls.Add(saveTxtBtn);
        actionBar.Controls.Add(_printerCombo);
        actionBar.Controls.Add(printBtn);
        root.Controls.Add(actionBar, 0, 3);

        Controls.Add(root);
        CancelButton = closeBtn;
        Shown += (_, _) => closeBtn.Select();
    }

    private void PopulatePrinters()
    {
        try
        {
            foreach (string? name in PrinterSettings.InstalledPrinters)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    _printerCombo.Items.Add(name);
                }
            }

            if (_printerCombo.Items.Count > 0)
            {
                _printerCombo.SelectedIndex = 0;
            }
        }
        catch
        {
            // 无打印服务时仅禁用打印按钮，仍可保存文本
        }
    }

    private void HandleSaveToFolder()
    {
        using var picker = new DirectoryPickerDialog(
            "选择保存恢复说明的文件夹",
            _volumesProvider(),
            _callbacksProvider(),
            initialRoot: null,
            allowAppendSubfolderName: false);

        if (picker.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(picker.SelectedDirectoryPath))
        {
            return;
        }

        try
        {
            string filePath = Path.Combine(picker.SelectedDirectoryPath, "SysBack-一页离线恢复说明.txt");
            File.WriteAllText(filePath, _guideText.Replace("\n", Environment.NewLine, StringComparison.Ordinal), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _statusLabel.Text = $"[✓] 已保存恢复说明到：{filePath}";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"[!] 保存失败：{ex.Message}";
        }
    }

    private void HandlePrint()
    {
        if (_printerCombo.SelectedItem is not string printerName)
        {
            return;
        }

        try
        {
            string[] lines = _guideText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            int lineIndex = 0;

            using var doc = new PrintDocument();
            doc.PrinterSettings.PrinterName = printerName;
            doc.DocumentName = "SysBack 一页离线恢复说明";
            doc.PrintPage += (_, e) =>
            {
                if (e.Graphics is null)
                {
                    e.HasMorePages = false;
                    return;
                }

                using var printFont = new Font("Microsoft YaHei UI", 10f);
                float lineHeight = printFont.GetHeight(e.Graphics) + 4f;
                float y = e.MarginBounds.Top;

                while (lineIndex < lines.Length && y + lineHeight <= e.MarginBounds.Bottom)
                {
                    e.Graphics.DrawString(lines[lineIndex], printFont, Brushes.Black, e.MarginBounds.Left, y);
                    y += lineHeight;
                    lineIndex++;
                }

                e.HasMorePages = lineIndex < lines.Length;
            };

            doc.Print();
            _statusLabel.Text = $"[✓] 已发送到打印机：{printerName}";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"[!] 打印未成功：{ex.Message}";
        }
    }
}
