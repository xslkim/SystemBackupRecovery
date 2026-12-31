using System.Drawing;
using System.Windows.Forms;
using SysBack.UI.Controls;

namespace SysBack.App.Views;

/// <summary>
/// 完整重制的自绘分区与文件/目录选择弹窗（封装新版 <see cref="VolumeDirectoryBrowserControl"/>，绝不调用系统 Shell 文件对话框）。
/// 支持同时浏览文件夹与文件、实时筛选、显示隐藏项、新建文件夹、重命名与安全删除，且自适应撑满窗口高度。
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
        : this(
            dialogTitle,
            volumes,
            new BrowserFileSystemCallbacks(
                ListEntries: (dir, _) => subdirectoryProvider(dir)
                    .Select(name => new BrowserFileSystemEntry(
                        name,
                        dir.EndsWith('\\') ? dir + name : dir + @"\" + name,
                        BrowserEntryKind.Directory,
                        SizeBytes: null,
                        ModifiedLocal: null))
                    .ToArray()),
            initialRoot,
            allowAppendSubfolderName)
    {
    }

    public DirectoryPickerDialog(
        string dialogTitle,
        IReadOnlyList<BrowserVolumeItem> volumes,
        BrowserFileSystemCallbacks callbacks,
        string? initialRoot,
        bool allowAppendSubfolderName)
    {
        Text = dialogTitle;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(760, 500);
        ClientSize = new Size(840, 560);
        BackColor = UiTheme.CanvasBack;
        MaximizeBox = false;
        MinimizeBox = false;
        AcceptButton = null;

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

        _browser = new VolumeDirectoryBrowserControl(volumes, callbacks)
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
        HoverHelp.Bind(_okButton, "选定右侧当前打开或单击高亮的文件夹。", includeChildren: false);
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

        void SyncOkState()
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_browser.EffectiveSelectedDirectoryPath);
        }

        _browser.CurrentPathChanged += (_, _) => SyncOkState();
        _browser.SelectionChanged += (_, _) => SyncOkState();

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

            var subLbl = new Label
            {
                AutoSize = true,
                Text = "追加子文件夹名：",
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 5, 8, 4)
            };
            HoverHelp.Bind(subLbl, "默认追加 SysBack 子文件夹；留空则直接使用上面选定的文件夹。");
            subRow.Controls.Add(subLbl, 0, 0);

            _subFolderBox = new TextBox
            {
                Dock = DockStyle.Top,
                Text = "SysBack",
                PlaceholderText = "留空则直接使用所选目录",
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
            if (!_browser.NavigateToDirectoryIfWithinVolume(initialRoot))
            {
                string? root = Path.GetPathRoot(initialRoot);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    _ = _browser.SelectVolumeByRoot(root);
                }
            }
        }

        Shown += (_, _) =>
        {
            AcceptButton = null;
            _cancelButton.Select();
        };
    }

    public string SelectedDirectoryPath { get; private set; } = string.Empty;

    private void ConfirmSelection()
    {
        string basePath = _browser.EffectiveSelectedDirectoryPath;
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return;
        }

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

            if (!basePath.TrimEnd('\\').EndsWith("\\" + leaf, StringComparison.OrdinalIgnoreCase))
            {
                basePath = Path.Combine(basePath, leaf);
            }
        }

        SelectedDirectoryPath = basePath;
        DialogResult = DialogResult.OK;
        Close();
    }
}
