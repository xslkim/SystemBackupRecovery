using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

public sealed record BrowserVolumeItem(string RootPath, string DisplayText, bool IsSelectable);

/// <summary>
/// 自绘的现代圆角卡片式硬盘分区与中文目录浏览控件（PLAN.md §4.2、§6.4；TASKS.md T15）。
/// 完全不依赖系统 OpenFileDialog / FolderBrowserDialog，也不直接访问磁盘，通过注入的只读枚举委托驱动。
/// </summary>
public sealed class VolumeDirectoryBrowserControl : UserControl
{
    private readonly IReadOnlyList<BrowserVolumeItem> _volumes;
    private readonly Func<string, IReadOnlyList<string>> _subdirectoryProvider;
    private readonly ListBox _volumeListBox;
    private readonly ListBox _folderListBox;
    private readonly Label _currentPathLabel;
    private readonly Button _upButton;
    private string _currentRoot = string.Empty;
    private string _currentPath = string.Empty;

    public VolumeDirectoryBrowserControl(
        IReadOnlyList<BrowserVolumeItem> volumes,
        Func<string, IReadOnlyList<string>> subdirectoryProvider)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(subdirectoryProvider);

        _volumes = volumes;
        _subdirectoryProvider = subdirectoryProvider;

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
        Padding = new Padding(16, 12, 16, 12);

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 3,
        };
        rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));
        rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _currentPathLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = "当前选择路径：（未选择分区）",
            Margin = new Padding(0, 4, 8, 8),
        };

        _upButton = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(128, 32),
            Padding = new Padding(12, 4, 12, 4),
            Text = "返回上级文件夹(&U)",
            Enabled = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 0, 0, 8),
        };
        _upButton.Click += (_, _) => NavigateUp();

        _volumeListBox = new ListBox
        {
            Dock = DockStyle.Top,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = UiTheme.TextPrimary,
            MinimumSize = new Size(120, 150),
            Height = 150,
            IntegralHeight = false,
            Margin = new Padding(0, 4, 8, 0),
            AccessibleName = "可用硬盘分区列表",
        };
        foreach (BrowserVolumeItem v in _volumes)
        {
            _volumeListBox.Items.Add(v.IsSelectable ? v.DisplayText : $"[不可选] {v.DisplayText}");
        }

        _volumeListBox.SelectedIndexChanged += (_, _) =>
        {
            int idx = _volumeListBox.SelectedIndex;
            if (idx >= 0 && idx < _volumes.Count && _volumes[idx].IsSelectable)
            {
                SetCurrentPathInternal(NormalizeRoot(_volumes[idx].RootPath), NormalizeRoot(_volumes[idx].RootPath));
            }
        };

        _folderListBox = new ListBox
        {
            Dock = DockStyle.Top,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = UiTheme.TextPrimary,
            MinimumSize = new Size(120, 150),
            Height = 150,
            IntegralHeight = false,
            Margin = new Padding(4, 4, 0, 0),
            AccessibleName = "当前文件夹下的子文件夹列表",
        };
        _folderListBox.DoubleClick += (_, _) => EnterSelectedFolder();
        _folderListBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                EnterSelectedFolder();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Back)
            {
                NavigateUp();
                e.Handled = true;
            }
        };

        rootLayout.Controls.Add(_currentPathLabel, 0, 0);
        rootLayout.Controls.Add(_upButton, 1, 0);
        rootLayout.Controls.Add(new Label { AutoSize = true, ForeColor = UiTheme.TextSecondary, BackColor = Color.Transparent, Text = "1. 选择硬盘分区：" }, 0, 1);
        rootLayout.Controls.Add(new Label { AutoSize = true, ForeColor = UiTheme.TextSecondary, BackColor = Color.Transparent, Text = "2. 双击或按回车进入文件夹：" }, 1, 1);
        rootLayout.Controls.Add(_volumeListBox, 0, 2);
        rootLayout.Controls.Add(_folderListBox, 1, 2);

        Controls.Add(rootLayout);
    }

    public event EventHandler? CurrentPathChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string CurrentPath => _currentPath;

    public bool SelectVolumeByRoot(string rootPrefix)
    {
        if (string.IsNullOrWhiteSpace(rootPrefix))
        {
            return false;
        }

        string normalized = NormalizeRoot(rootPrefix);
        for (int i = 0; i < _volumes.Count; i++)
        {
            if (_volumes[i].IsSelectable
                && string.Equals(NormalizeRoot(_volumes[i].RootPath), normalized, StringComparison.OrdinalIgnoreCase))
            {
                _volumeListBox.SelectedIndex = i;
                SetCurrentPathInternal(normalized, normalized);
                return true;
            }
        }

        return false;
    }

    public bool EnterSubdirectory(string folderName)
    {
        if (string.IsNullOrWhiteSpace(_currentRoot) || string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        IReadOnlyList<string> children = _subdirectoryProvider(_currentPath);
        string? match = children.FirstOrDefault(c => string.Equals(c, folderName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return false;
        }

        string combined = _currentPath.EndsWith('\\')
            ? _currentPath + match
            : _currentPath + @"\" + match;
        SetCurrentPathInternal(_currentRoot, combined);
        return true;
    }

    public void NavigateUp()
    {
        if (string.IsNullOrEmpty(_currentRoot)
            || string.Equals(_currentPath, _currentRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int lastSep = _currentPath.TrimEnd('\\').LastIndexOf('\\');
        if (lastSep < 0)
        {
            return;
        }

        string parent = _currentPath[..lastSep];
        if (parent.Length == 2 && parent[1] == ':')
        {
            parent += @"\";
        }

        SetCurrentPathInternal(_currentRoot, parent);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, UiTheme.CardBorder);
    }

    private void EnterSelectedFolder()
    {
        if (_folderListBox.SelectedItem is string folderName)
        {
            _ = EnterSubdirectory(folderName);
        }
    }

    private void SetCurrentPathInternal(string root, string newPath)
    {
        _currentRoot = root;
        _currentPath = newPath;
        _currentPathLabel.Text = $"当前选择路径：{_currentPath}";
        _upButton.Enabled = !string.Equals(_currentPath, _currentRoot, StringComparison.OrdinalIgnoreCase);

        _folderListBox.Items.Clear();
        foreach (string child in _subdirectoryProvider(_currentPath))
        {
            _folderListBox.Items.Add(child);
        }

        CurrentPathChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string NormalizeRoot(string root)
    {
        string trimmed = root.Trim();
        return trimmed.EndsWith('\\') ? trimmed : trimmed + @"\";
    }
}
