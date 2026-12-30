using System.Drawing;
using System.Windows.Forms;
using SysBack.UI.Controls;

namespace SysBack.App.Views;

/// <summary>
/// 自绘的分区与目录选择窗口（封装 <see cref="VolumeDirectoryBrowserControl"/>，绝不调用系统 Shell 文件对话框）。
/// </summary>
public sealed class DirectoryPickerDialog : Form
{
    private readonly VolumeDirectoryBrowserControl _browser;
    private readonly TextBox? _subFolderBox;
    private readonly Button _okButton;
    private readonly Button _cancelButton;

    public DirectoryPickerDialog(
        string dialogTitle,
        IReadOnlyList<BrowserVolumeItem> volumes,
        Func<string, IReadOnlyList<string>> subdirectoryProvider,
        string? initialRoot,
        bool allowAppendSubfolderName)
    {
        Text = dialogTitle;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimumSize = new Size(680, 440);
        ClientSize = new Size(720, 480);
        BackColor = UiTheme.CanvasBack;
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = allowAppendSubfolderName ? 3 : 2,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        if (allowAppendSubfolderName)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _browser = new VolumeDirectoryBrowserControl(volumes, subdirectoryProvider)
        {
            Dock = DockStyle.Fill
        };

        _okButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(108, 34),
            Padding = new Padding(12, 4, 12, 4),
            Text = "确定选择(&O)",
            Enabled = false
        };
        _okButton.Click += (_, _) => ConfirmSelection();

        _cancelButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(96, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            DialogResult = DialogResult.Cancel
        };

        _browser.CurrentPathChanged += (_, _) =>
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_browser.CurrentPath);
        };

        layout.Controls.Add(_browser, 0, 0);

        int buttonRow = 1;
        if (allowAppendSubfolderName)
        {
            var subRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 8, 0, 4)
            };
            subRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            subRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            subRow.Controls.Add(new Label
            {
                AutoSize = true,
                Text = "新建或追加子文件夹名（默认 SysBack）：",
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 8, 4)
            }, 0, 0);

            _subFolderBox = new TextBox
            {
                Dock = DockStyle.Top,
                Text = "SysBack",
                MaxLength = 64
            };
            subRow.Controls.Add(_subFolderBox, 1, 0);
            layout.Controls.Add(subRow, 0, 1);
            buttonRow = 2;
        }

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 8, 0, 0)
        };
        footer.Controls.Add(_okButton);
        footer.Controls.Add(_cancelButton);
        layout.Controls.Add(footer, 0, buttonRow);

        Controls.Add(layout);
        CancelButton = _cancelButton;

        if (!string.IsNullOrWhiteSpace(initialRoot))
        {
            string? root = Path.GetPathRoot(initialRoot);
            if (!string.IsNullOrWhiteSpace(root))
            {
                _ = _browser.SelectVolumeByRoot(root);
            }
        }
    }

    public string SelectedDirectoryPath { get; private set; } = string.Empty;

    private void ConfirmSelection()
    {
        if (string.IsNullOrWhiteSpace(_browser.CurrentPath))
        {
            return;
        }

        string basePath = _browser.CurrentPath;
        if (_subFolderBox is not null && !string.IsNullOrWhiteSpace(_subFolderBox.Text))
        {
            string leaf = _subFolderBox.Text.Trim().Trim('\\', '/');
            if (leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || leaf is "." or "..")
            {
                MessageBox.Show(
                    this,
                    "输入的子文件夹名称包含不允许的特殊字符，请修改后再试。",
                    "文件夹名称无效",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            if (!basePath.TrimEnd('\\').EndsWith(leaf, StringComparison.OrdinalIgnoreCase))
            {
                basePath = Path.Combine(basePath, leaf);
            }
        }

        SelectedDirectoryPath = basePath;
        DialogResult = DialogResult.OK;
        Close();
    }
}
