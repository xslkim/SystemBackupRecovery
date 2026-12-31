using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace SysBack.UI.Controls;

public sealed record BrowserVolumeItem(string RootPath, string DisplayText, bool IsSelectable);

public enum BrowserEntryKind
{
    Directory,
    File
}

public sealed record BrowserFileSystemEntry(
    string Name,
    string FullPath,
    BrowserEntryKind Kind,
    long? SizeBytes,
    DateTimeOffset? ModifiedLocal,
    bool IsHiddenOrSystem = false,
    bool IsReparsePoint = false);

public sealed record BrowserOperationResult(
    bool Succeeded,
    string? ErrorMessage = null,
    string? ResultPath = null);

/// <summary>
/// 注入到自绘文件浏览器的只读枚举与可选管理委托（保持 SysBack.UI 零直接磁盘 I/O）。
/// </summary>
public sealed record BrowserFileSystemCallbacks(
    Func<string, bool, IReadOnlyList<BrowserFileSystemEntry>> ListEntries,
    Func<string, string, BrowserOperationResult>? CreateDirectory = null,
    Func<string, string, BrowserOperationResult>? RenameEntry = null,
    Func<string, bool, BrowserOperationResult>? DeleteEntry = null);

/// <summary>
/// 完整重制的自绘分区与文件/文件夹浏览器（支持同时展示文件夹与文件、大小/修改时间/图标、实时搜索筛选、
/// 显示隐藏/系统项开关、新建文件夹/重命名/安全删除、单击选中与双击进入、悬停属性浮层，且自适应撑满弹窗高度）。
/// 绝不调用系统 Shell 对话框，也不直接访问磁盘。
/// </summary>
public sealed class VolumeDirectoryBrowserControl : UserControl
{
    private readonly IReadOnlyList<BrowserVolumeItem> _volumes;
    private readonly BrowserFileSystemCallbacks _callbacks;
    private readonly string? _fileExtensionFilter;

    private readonly ListBox _volumeListBox;
    private readonly ListView _entryListView;
    private readonly Label _currentPathLabel;
    private readonly TextBox _searchBox;
    private readonly CheckBox _showHiddenCheckBox;
    private readonly Button _upButton;
    private readonly Button _refreshButton;
    private readonly Button? _newFolderButton;
    private readonly Button? _renameButton;
    private readonly Button? _deleteButton;
    private readonly Label _statusBarLabel;

    private string _currentRoot = string.Empty;
    private string _currentPath = string.Empty;
    private IReadOnlyList<BrowserFileSystemEntry> _allEntriesInCurrentDir = [];
    private List<BrowserFileSystemEntry> _visibleEntries = [];
    private int _hoveredEntryIndex = -1;
    private bool _adjustingColumns;

    /// <summary>向后兼容的旧构造函数（仅列出子目录，不启用文件管理按钮）。</summary>
    public VolumeDirectoryBrowserControl(
        IReadOnlyList<BrowserVolumeItem> volumes,
        Func<string, IReadOnlyList<string>> subdirectoryProvider)
        : this(
            volumes,
            new BrowserFileSystemCallbacks(
                ListEntries: (dir, _) =>
                {
                    IReadOnlyList<string> dirs = subdirectoryProvider(dir);
                    return dirs
                        .Select(name => new BrowserFileSystemEntry(
                            name,
                            CombinePathSafe(dir, name),
                            BrowserEntryKind.Directory,
                            SizeBytes: null,
                            ModifiedLocal: null))
                        .ToArray();
                }))
    {
    }

    public VolumeDirectoryBrowserControl(
        IReadOnlyList<BrowserVolumeItem> volumes,
        BrowserFileSystemCallbacks callbacks,
        string? fileExtensionFilter = null)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(callbacks);

        _volumes = volumes;
        _callbacks = callbacks;
        _fileExtensionFilter = string.IsNullOrWhiteSpace(fileExtensionFilter) ? null : fileExtensionFilter.Trim();

        SetStyle(
            ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw
            | ControlStyles.UserPaint,
            true);

        AutoScaleMode = AutoScaleMode.Dpi;
        BorderStyle = BorderStyle.None;
        BackColor = UiTheme.CardBack;
        Padding = new Padding(12, 10, 12, 10);
        MinimumSize = new Size(420, 260);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            RowCount = 4,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Toolbar
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Path + filter row
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // Split volumes + entries
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Status bar

        // Row 0: Compact icon toolbar
        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6),
        };

        _upButton = CreateToolbarButton("↑ 上级(&U)", "返回上级文件夹（快捷键 Backspace）", enabled: false);
        _upButton.Click += (_, _) => NavigateUp();
        toolbar.Controls.Add(_upButton);

        _refreshButton = CreateToolbarButton("↻ 刷新(&R)", "重新读取当前文件夹内的最新内容（快捷键 F5）", enabled: false);
        _refreshButton.Click += (_, _) => RefreshCurrentDirectory();
        toolbar.Controls.Add(_refreshButton);

        if (_callbacks.CreateDirectory is not null)
        {
            _newFolderButton = CreateToolbarButton("+ 新建(&N)", "在当前文件夹下新建子文件夹", enabled: false);
            _newFolderButton.Click += (_, _) => PromptAndCreateNewFolder();
            toolbar.Controls.Add(_newFolderButton);
        }

        if (_callbacks.RenameEntry is not null)
        {
            _renameButton = CreateToolbarButton("✎ 重命名(&M)", "重命名当前选中的文件或文件夹（快捷键 F2；系统关键目录与符号链接受保护）", enabled: false);
            _renameButton.Click += (_, _) => PromptAndRenameSelected();
            toolbar.Controls.Add(_renameButton);
        }

        if (_callbacks.DeleteEntry is not null)
        {
            _deleteButton = CreateToolbarButton("✕ 删除(&X)", "永久删除当前选中的文件或文件夹（需二次确认，默认焦点在取消，绝不跟随符号链接）", enabled: false, isDanger: true);
            _deleteButton.Click += (_, _) => PromptAndDeleteSelected();
            toolbar.Controls.Add(_deleteButton);
        }

        _showHiddenCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = "显示隐藏项",
            Margin = new Padding(8, 6, 4, 2),
        };
        HoverHelp.Bind(_showHiddenCheckBox, "勾选后同时显示隐藏文件、系统文件夹与目录联接。");
        _showHiddenCheckBox.CheckedChanged += (_, _) => RefreshCurrentDirectory();
        toolbar.Controls.Add(_showHiddenCheckBox);

        // Row 1: Path display + inline search filter
        var pathRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 6),
        };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 185f));
        pathRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _currentPathLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.FromArgb(241, 245, 249),
            Padding = new Padding(8, 5, 8, 5),
            Text = "未选择分区",
            Margin = new Padding(0, 0, 8, 0),
        };

        _searchBox = new TextBox
        {
            Dock = DockStyle.Fill,
            PlaceholderText = "🔍 筛选名称…",
            BorderStyle = BorderStyle.FixedSingle,
            AccessibleName = "按名称筛选当前目录项目",
            Margin = Padding.Empty,
        };
        HoverHelp.Bind(_searchBox, "输入任意中文或英文关键词，实时过滤当前文件夹内的子目录与文件。");
        _searchBox.TextChanged += (_, _) => ApplyFilterAndPopulateListView();

        pathRow.Controls.Add(_currentPathLabel, 0, 0);
        pathRow.Controls.Add(_searchBox, 1, 0);

        // Row 2: Responsive 2-pane split (Left: Volumes 34%, Right: Folders + Files 66%)
        var split = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
        };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 66f));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _volumeListBox = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = UiTheme.TextPrimary,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = Math.Max(32, Font.Height + 14),
            IntegralHeight = false,
            Margin = new Padding(0, 0, 8, 0),
            AccessibleName = "可用硬盘分区列表",
        };
        foreach (BrowserVolumeItem v in _volumes)
        {
            _volumeListBox.Items.Add(v);
        }

        _volumeListBox.DrawItem += DrawVolumeListItem;
        _volumeListBox.SelectedIndexChanged += (_, _) =>
        {
            int idx = _volumeListBox.SelectedIndex;
            if (idx >= 0 && idx < _volumes.Count && _volumes[idx].IsSelectable)
            {
                SetCurrentPathInternal(NormalizeRoot(_volumes[idx].RootPath), NormalizeRoot(_volumes[idx].RootPath));
            }
        };

        _entryListView = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            ForeColor = UiTheme.TextPrimary,
            OwnerDraw = true,
            AccessibleName = "当前目录内的文件夹与文件列表",
            Margin = Padding.Empty,
        };
        _entryListView.Columns.Add("名称", 230);
        _entryListView.Columns.Add("类型", 78);
        _entryListView.Columns.Add("大小", 82, HorizontalAlignment.Right);
        _entryListView.Columns.Add("修改时间", 122);

        _entryListView.DrawColumnHeader += DrawEntryColumnHeader;
        _entryListView.DrawItem += (_, _) => { };
        _entryListView.DrawSubItem += DrawEntrySubItem;
        _entryListView.SelectedIndexChanged += (_, _) =>
        {
            UpdateToolbarButtonStates();
            UpdateStatusBar();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        };
        _entryListView.DoubleClick += (_, _) => ActivateSelectedEntry();
        _entryListView.KeyDown += HandleEntryListKeyDown;
        _entryListView.MouseMove += HandleEntryListMouseMove;
        _entryListView.MouseLeave += (_, _) =>
        {
            _hoveredEntryIndex = -1;
            HoverHelp.HideAll();
        };
        _entryListView.SizeChanged += (_, _) => AdjustListViewColumnWidths();

        split.Controls.Add(_volumeListBox, 0, 0);
        split.Controls.Add(_entryListView, 1, 0);

        // Row 3: Compact status bar
        _statusBarLabel = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            ForeColor = UiTheme.TextSecondary,
            BackColor = Color.Transparent,
            Text = "请选择左侧硬盘分区开始浏览",
            Margin = new Padding(2, 6, 2, 0),
        };

        root.Controls.Add(toolbar, 0, 0);
        root.Controls.Add(pathRow, 0, 1);
        root.Controls.Add(split, 0, 2);
        root.Controls.Add(_statusBarLabel, 0, 3);
        Controls.Add(root);
    }

    public event EventHandler? CurrentPathChanged;

    public event EventHandler? SelectionChanged;

    public event EventHandler<BrowserFileSystemEntry>? FileActivated;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string CurrentPath => _currentPath;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BrowserFileSystemEntry? SelectedEntry =>
        _entryListView.SelectedIndices.Count > 0 && _entryListView.SelectedIndices[0] < _visibleEntries.Count
            ? _visibleEntries[_entryListView.SelectedIndices[0]]
            : null;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedItemPath => SelectedEntry?.FullPath;

    /// <summary>单击选中子文件夹时优先返回该文件夹路径；否则返回当前已打开的目录路径。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string EffectiveSelectedDirectoryPath =>
        SelectedEntry is { Kind: BrowserEntryKind.Directory } dirEntry
            ? dirEntry.FullPath
            : _currentPath;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedFilePath =>
        SelectedEntry is { Kind: BrowserEntryKind.File } fileEntry
            ? fileEntry.FullPath
            : null;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IncludeHiddenAndSystem
    {
        get => _showHiddenCheckBox.Checked;
        set => _showHiddenCheckBox.Checked = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string SearchFilterText
    {
        get => _searchBox.Text;
        set => _searchBox.Text = value ?? string.Empty;
    }

    public IReadOnlyList<BrowserFileSystemEntry> VisibleEntries => _visibleEntries;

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

    /// <summary>
    /// 在不直接访问真实磁盘的前提下，按分段逐级进入匹配的已存在目录（若某层子目录尚未创建则停在最深已存在父目录）。
    /// </summary>
    public bool NavigateToDirectoryIfWithinVolume(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        string trimmed = directoryPath.Trim();
        BrowserVolumeItem? matchingVol = _volumes
            .Where(v => v.IsSelectable && trimmed.StartsWith(v.RootPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(v => v.RootPath.Length)
            .FirstOrDefault();

        if (matchingVol is null || !SelectVolumeByRoot(matchingVol.RootPath))
        {
            return false;
        }

        string rootNorm = NormalizeRoot(matchingVol.RootPath);
        if (trimmed.Length <= rootNorm.TrimEnd('\\').Length)
        {
            return true;
        }

        string remainder = trimmed[rootNorm.TrimEnd('\\').Length..].Trim('\\', '/');
        if (string.IsNullOrWhiteSpace(remainder))
        {
            return true;
        }

        foreach (string seg in remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!EnterSubdirectory(seg))
            {
                break;
            }
        }

        return true;
    }

    public bool EnterSubdirectory(string folderName)
    {
        if (string.IsNullOrWhiteSpace(_currentRoot) || string.IsNullOrWhiteSpace(folderName))
        {
            return false;
        }

        BrowserFileSystemEntry? match = _allEntriesInCurrentDir.FirstOrDefault(e =>
            e.Kind == BrowserEntryKind.Directory &&
            string.Equals(e.Name, folderName, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return false;
        }

        SetCurrentPathInternal(_currentRoot, match.FullPath);
        return true;
    }

    public bool SelectEntryByName(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            return false;
        }

        for (int i = 0; i < _visibleEntries.Count; i++)
        {
            if (string.Equals(_visibleEntries[i].Name, entryName, StringComparison.OrdinalIgnoreCase))
            {
                _entryListView.SelectedIndices.Clear();
                _entryListView.Items[i].Selected = true;
                _entryListView.Items[i].Focused = true;
                _entryListView.EnsureVisible(i);
                UpdateToolbarButtonStates();
                UpdateStatusBar();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
        }

        return false;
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

    public void RefreshCurrentDirectory()
    {
        if (string.IsNullOrWhiteSpace(_currentRoot) || string.IsNullOrWhiteSpace(_currentPath))
        {
            return;
        }

        string? previousSelection = SelectedEntry?.Name;
        _allEntriesInCurrentDir = _callbacks.ListEntries(_currentPath, _showHiddenCheckBox.Checked);
        ApplyFilterAndPopulateListView();

        if (!string.IsNullOrWhiteSpace(previousSelection))
        {
            _ = SelectEntryByName(previousSelection);
        }
    }

    public BrowserOperationResult TryCreateNewFolder(string folderName)
    {
        if (_callbacks.CreateDirectory is null || string.IsNullOrWhiteSpace(_currentPath))
        {
            return new BrowserOperationResult(false, "当前浏览模式不支持新建文件夹。");
        }

        BrowserOperationResult res = _callbacks.CreateDirectory(_currentPath, folderName);
        if (res.Succeeded)
        {
            RefreshCurrentDirectory();
            string? createdLeaf = string.IsNullOrWhiteSpace(res.ResultPath) ? folderName.Trim() : Path.GetFileName(res.ResultPath);
            if (!string.IsNullOrWhiteSpace(createdLeaf))
            {
                _ = SelectEntryByName(createdLeaf);
            }
        }

        return res;
    }

    public BrowserOperationResult TryRenameSelected(string newName)
    {
        BrowserFileSystemEntry? entry = SelectedEntry;
        if (_callbacks.RenameEntry is null || entry is null)
        {
            return new BrowserOperationResult(false, "请先选择要重命名的文件或文件夹。");
        }

        BrowserOperationResult res = _callbacks.RenameEntry(entry.FullPath, newName);
        if (res.Succeeded)
        {
            RefreshCurrentDirectory();
            string? renamedLeaf = string.IsNullOrWhiteSpace(res.ResultPath) ? newName.Trim() : Path.GetFileName(res.ResultPath);
            if (!string.IsNullOrWhiteSpace(renamedLeaf))
            {
                _ = SelectEntryByName(renamedLeaf);
            }
        }

        return res;
    }

    public BrowserOperationResult TryDeleteSelected()
    {
        BrowserFileSystemEntry? entry = SelectedEntry;
        if (_callbacks.DeleteEntry is null || entry is null)
        {
            return new BrowserOperationResult(false, "请先选择要删除的文件或文件夹。");
        }

        BrowserOperationResult res = _callbacks.DeleteEntry(entry.FullPath, entry.Kind == BrowserEntryKind.Directory);
        if (res.Succeeded)
        {
            RefreshCurrentDirectory();
        }

        return res;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (_volumeListBox is not null)
        {
            _volumeListBox.ItemHeight = Math.Max(32, Font.Height + 14);
        }

        AdjustListViewColumnWidths();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            HoverHelp.HideAll();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        Color parentBack = UiGraphics.ResolveOpaqueParentBackColor(this, UiTheme.CanvasBack);
        e.Graphics.Clear(parentBack);
        UiGraphics.DrawRoundedCard(e.Graphics, ClientRectangle, 10, UiTheme.CardBack, UiTheme.CardBorder);
    }

    private void SetCurrentPathInternal(string root, string newPath)
    {
        _currentRoot = root;
        _currentPath = newPath;
        _currentPathLabel.Text = _currentPath;
        HoverHelp.Bind(_currentPathLabel, $"当前路径：{_currentPath}", includeChildren: false);

        if (!string.IsNullOrEmpty(_searchBox.Text))
        {
            _searchBox.Text = string.Empty;
        }

        _allEntriesInCurrentDir = _callbacks.ListEntries(_currentPath, _showHiddenCheckBox.Checked);
        ApplyFilterAndPopulateListView();
        UpdateToolbarButtonStates();
        CurrentPathChanged?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyFilterAndPopulateListView()
    {
        string q = _searchBox.Text.Trim();
        _visibleEntries = _allEntriesInCurrentDir
            .Where(e =>
            {
                if (e.Kind == BrowserEntryKind.File && _fileExtensionFilter is not null)
                {
                    if (!e.Name.EndsWith(_fileExtensionFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                return string.IsNullOrEmpty(q) || e.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        _entryListView.BeginUpdate();
        _entryListView.Items.Clear();
        foreach (BrowserFileSystemEntry e in _visibleEntries)
        {
            string kindText = e.Kind == BrowserEntryKind.Directory
                ? (e.IsReparsePoint ? "目录联接" : "文件夹")
                : GetShortFileType(e.Name);
            string sizeText = e.Kind == BrowserEntryKind.Directory ? string.Empty : FormatByteSize(e.SizeBytes);
            string timeText = e.ModifiedLocal is DateTimeOffset dt
                ? dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : string.Empty;

            var lvi = new ListViewItem([e.Name, kindText, sizeText, timeText])
            {
                Tag = e
            };
            _entryListView.Items.Add(lvi);
        }

        _entryListView.EndUpdate();
        AdjustListViewColumnWidths();
        UpdateToolbarButtonStates();
        UpdateStatusBar();
    }

    private void ActivateSelectedEntry()
    {
        BrowserFileSystemEntry? entry = SelectedEntry;
        if (entry is null)
        {
            return;
        }

        if (entry.Kind == BrowserEntryKind.Directory)
        {
            SetCurrentPathInternal(_currentRoot, entry.FullPath);
        }
        else
        {
            FileActivated?.Invoke(this, entry);
        }
    }

    private void HandleEntryListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            ActivateSelectedEntry();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Back)
        {
            NavigateUp();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F5)
        {
            RefreshCurrentDirectory();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F2 && _renameButton is { Enabled: true })
        {
            PromptAndRenameSelected();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Delete && _deleteButton is { Enabled: true })
        {
            PromptAndDeleteSelected();
            e.Handled = true;
        }
    }

    private void HandleEntryListMouseMove(object? sender, MouseEventArgs e)
    {
        ListViewHitTestInfo hit = _entryListView.HitTest(e.Location);
        int idx = hit.Item?.Index ?? -1;
        if (idx == _hoveredEntryIndex)
        {
            return;
        }

        _hoveredEntryIndex = idx;
        if (idx < 0 || idx >= _visibleEntries.Count)
        {
            HoverHelp.HideAll();
            return;
        }

        BrowserFileSystemEntry entry = _visibleEntries[idx];
        var lines = new List<string>
        {
            entry.Kind == BrowserEntryKind.Directory ? $"文件夹：{entry.FullPath}" : $"文件：{entry.FullPath}"
        };
        if (entry.SizeBytes is long sz)
        {
            lines.Add($"大小：{FormatByteSize(sz)}（{sz:N0} 字节）");
        }

        if (entry.ModifiedLocal is DateTimeOffset dt)
        {
            lines.Add($"修改时间：{dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        }

        if (entry.IsHiddenOrSystem)
        {
            lines.Add("属性：隐藏或系统项目");
        }

        if (entry.IsReparsePoint)
        {
            lines.Add("属性：符号链接 / 目录联接（受安全保护，不支持直接删除或重命名）");
        }

        Point screenPt = _entryListView.PointToScreen(new Point(e.X, e.Y + 14));
        HoverHelp.ShowNow(_entryListView, string.Join(Environment.NewLine, lines), screenPt);
    }

    private void PromptAndCreateNewFolder()
    {
        string? name = ShowSingleNameInputDialog("新建文件夹", "请输入新文件夹名称：", "新建文件夹");
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        BrowserOperationResult res = TryCreateNewFolder(name);
        if (!res.Succeeded)
        {
            MessageBox.Show(FindForm(), res.ErrorMessage ?? "新建文件夹失败。", "无法新建", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void PromptAndRenameSelected()
    {
        BrowserFileSystemEntry? entry = SelectedEntry;
        if (entry is null)
        {
            return;
        }

        string? newName = ShowSingleNameInputDialog("重命名", $"将“{entry.Name}”重命名为：", entry.Name);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), entry.Name, StringComparison.Ordinal))
        {
            return;
        }

        BrowserOperationResult res = TryRenameSelected(newName);
        if (!res.Succeeded)
        {
            MessageBox.Show(FindForm(), res.ErrorMessage ?? "重命名失败。", "无法重命名", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void PromptAndDeleteSelected()
    {
        BrowserFileSystemEntry? entry = SelectedEntry;
        if (entry is null)
        {
            return;
        }

        if (!ShowSafeDeleteConfirmationDialog(entry))
        {
            return;
        }

        BrowserOperationResult res = TryDeleteSelected();
        if (!res.Succeeded)
        {
            MessageBox.Show(FindForm(), res.ErrorMessage ?? "删除失败。", "无法删除", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string? ShowSingleNameInputDialog(string title, string prompt, string initialText)
    {
        using var dlg = new Form
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(420, 148),
            BackColor = UiTheme.CanvasBack
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = prompt,
            Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);

        var textBox = new TextBox
        {
            Dock = DockStyle.Top,
            MaxLength = 128,
            Text = initialText,
            Margin = new Padding(0, 0, 0, 12)
        };
        layout.Controls.Add(textBox, 0, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        var okBtn = new ModernButton(ModernButtonKind.Primary)
        {
            MinimumSize = new Size(92, 34),
            Text = "确定(&O)",
            DialogResult = DialogResult.OK
        };
        var cancelBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            MinimumSize = new Size(92, 34),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            DialogResult = DialogResult.Cancel
        };

        footer.Controls.Add(okBtn);
        footer.Controls.Add(cancelBtn);
        layout.Controls.Add(footer, 0, 2);

        dlg.Controls.Add(layout);
        dlg.AcceptButton = okBtn;
        dlg.CancelButton = cancelBtn;
        dlg.Shown += (_, _) =>
        {
            textBox.SelectAll();
            textBox.Focus();
        };

        return dlg.ShowDialog(FindForm()) == DialogResult.OK ? textBox.Text.Trim() : null;
    }

    private bool ShowSafeDeleteConfirmationDialog(BrowserFileSystemEntry entry)
    {
        using var dlg = new Form
        {
            Text = "确认永久删除",
            StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ClientSize = new Size(500, 210),
            BackColor = UiTheme.CanvasBack,
            AcceptButton = null
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(16)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        string kindLabel = entry.Kind == BrowserEntryKind.Directory ? "文件夹（含内部全部文件）" : "文件";
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            Text = $"[!] 将永久删除以下{kindLabel}（不经过回收站，无法恢复）：",
            Margin = new Padding(0, 0, 0, 8)
        }, 0, 0);

        layout.Controls.Add(new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            Text = entry.FullPath,
            Margin = new Padding(0, 0, 0, 12)
        }, 0, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        var deleteBtn = new ModernButton(ModernButtonKind.Danger)
        {
            MinimumSize = new Size(110, 34),
            Text = "确认删除(&D)",
            DialogResult = DialogResult.Yes
        };
        var cancelBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            MinimumSize = new Size(100, 34),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            DialogResult = DialogResult.Cancel
        };

        footer.Controls.Add(deleteBtn);
        footer.Controls.Add(cancelBtn);
        layout.Controls.Add(footer, 0, 2);

        dlg.Controls.Add(layout);
        dlg.CancelButton = cancelBtn;
        dlg.Shown += (_, _) =>
        {
            dlg.AcceptButton = null;
            cancelBtn.Select();
        };

        return dlg.ShowDialog(FindForm()) == DialogResult.Yes;
    }

    private void UpdateToolbarButtonStates()
    {
        bool hasDir = !string.IsNullOrEmpty(_currentRoot) && !string.IsNullOrEmpty(_currentPath);
        _upButton.Enabled = hasDir && !string.Equals(_currentPath, _currentRoot, StringComparison.OrdinalIgnoreCase);
        _refreshButton.Enabled = hasDir;

        if (_newFolderButton is not null)
        {
            _newFolderButton.Enabled = hasDir;
        }

        BrowserFileSystemEntry? sel = SelectedEntry;
        bool canMutateSelected = hasDir && sel is not null && !sel.IsReparsePoint;
        if (_renameButton is not null)
        {
            _renameButton.Enabled = canMutateSelected;
        }

        if (_deleteButton is not null)
        {
            _deleteButton.Enabled = canMutateSelected;
        }
    }

    private void UpdateStatusBar()
    {
        if (string.IsNullOrEmpty(_currentPath))
        {
            _statusBarLabel.Text = "请选择左侧硬盘分区开始浏览";
            return;
        }

        int dirCount = _visibleEntries.Count(e => e.Kind == BrowserEntryKind.Directory);
        int fileCount = _visibleEntries.Count(e => e.Kind == BrowserEntryKind.File);
        BrowserFileSystemEntry? sel = SelectedEntry;

        string summary = _visibleEntries.Count == 0
            ? (string.IsNullOrWhiteSpace(_searchBox.Text) ? "此文件夹为空" : "没有匹配筛选条件的项目")
            : $"共 {dirCount} 个文件夹、{fileCount} 个文件";

        if (sel is not null)
        {
            string selHint = sel.Kind == BrowserEntryKind.Directory
                ? $"已选中文件夹：{sel.Name}（双击或按回车进入）"
                : $"已选中文件：{sel.Name}（{FormatByteSize(sel.SizeBytes)}）";
            _statusBarLabel.Text = $"{summary}　｜　{selHint}";
        }
        else
        {
            _statusBarLabel.Text = summary;
        }
    }

    private void AdjustListViewColumnWidths()
    {
        if (_adjustingColumns || _entryListView is null || _entryListView.Columns.Count < 4)
        {
            return;
        }

        int avail = _entryListView.ClientSize.Width - 6;
        if (avail < 220)
        {
            return;
        }

        _adjustingColumns = true;
        try
        {
            float scale = Math.Max(1.0f, Math.Max(DeviceDpi / 96.0f, Font.Height / 15.0f));
            int minNameWidth = Math.Min(120, avail * 36 / 100);
            int maxMetaBudget = Math.Max(90, avail - minNameWidth);

            int rawType = (int)Math.Round(76 * scale);
            int rawSize = (int)Math.Round(82 * scale);
            int rawTime = (int)Math.Round(124 * scale);
            int rawMetaSum = rawType + rawSize + rawTime;

            int colType;
            int colSize;
            int colTime;
            if (rawMetaSum <= maxMetaBudget)
            {
                colType = rawType;
                colSize = rawSize;
                colTime = rawTime;
            }
            else
            {
                colType = Math.Max(28, maxMetaBudget * rawType / rawMetaSum);
                colSize = Math.Max(28, maxMetaBudget * rawSize / rawMetaSum);
                colTime = Math.Max(34, maxMetaBudget - colType - colSize);
            }

            int colName = Math.Max(60, avail - colType - colSize - colTime);
            if (_entryListView.Columns[0].Width != colName)
            {
                _entryListView.Columns[0].Width = colName;
            }

            if (_entryListView.Columns[1].Width != colType)
            {
                _entryListView.Columns[1].Width = colType;
            }

            if (_entryListView.Columns[2].Width != colSize)
            {
                _entryListView.Columns[2].Width = colSize;
            }

            if (_entryListView.Columns[3].Width != colTime)
            {
                _entryListView.Columns[3].Width = colTime;
            }
        }
        finally
        {
            _adjustingColumns = false;
        }
    }

    private void DrawVolumeListItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _volumes.Count)
        {
            return;
        }

        BrowserVolumeItem vol = _volumes[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0 && vol.IsSelectable;
        Color bg = selected ? UiTheme.CardSelectedBack : Color.FromArgb(248, 250, 252);
        Color fg = !vol.IsSelectable ? UiTheme.TextMuted : (selected ? UiTheme.BrandAccentPressed : UiTheme.TextPrimary);

        using (var b = new SolidBrush(bg))
        {
            e.Graphics.FillRectangle(b, e.Bounds);
        }

        if (selected)
        {
            using var accent = new SolidBrush(UiTheme.BrandAccent);
            e.Graphics.FillRectangle(accent, e.Bounds.Left, e.Bounds.Top + 3, 3, e.Bounds.Height - 6);
        }

        // Crisp mini drive / lock icon
        var iconRect = new Rectangle(e.Bounds.Left + 8, e.Bounds.Top + ((e.Bounds.Height - 16) / 2), 16, 16);
        DrawMiniDriveIcon(e.Graphics, iconRect, vol.IsSelectable);

        var textRect = new Rectangle(iconRect.Right + 6, e.Bounds.Top, Math.Max(20, e.Bounds.Right - iconRect.Right - 10), e.Bounds.Height);
        string text = vol.IsSelectable ? vol.DisplayText : $"[不可选] {vol.DisplayText}";
        using var boldFont = new Font(Font, FontStyle.Bold);
        TextRenderer.DrawText(
            e.Graphics,
            text,
            selected ? boldFont : Font,
            textRect,
            fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static void DrawEntryColumnHeader(object? sender, DrawListViewColumnHeaderEventArgs e)
    {
        using var bg = new SolidBrush(Color.FromArgb(248, 250, 252));
        e.Graphics.FillRectangle(bg, e.Bounds);
        using var pen = new Pen(UiTheme.DividerLine, 1f);
        e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        var textRect = Rectangle.Inflate(e.Bounds, -6, 0);
        TextRenderer.DrawText(
            e.Graphics,
            e.Header?.Text ?? string.Empty,
            e.Font ?? SystemFonts.DefaultFont,
            textRect,
            UiTheme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    private void DrawEntrySubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.Item.Tag is not BrowserFileSystemEntry entry)
        {
            return;
        }

        bool selected = e.Item.Selected;
        Color bg = selected ? UiTheme.CardSelectedBack : Color.White;
        Color fg = entry.IsHiddenOrSystem
            ? UiTheme.TextMuted
            : (selected ? UiTheme.BrandAccentPressed : (e.ColumnIndex == 0 ? UiTheme.TextPrimary : UiTheme.TextSecondary));

        using (var b = new SolidBrush(bg))
        {
            e.Graphics.FillRectangle(b, e.Bounds);
        }

        if (e.ColumnIndex == 0)
        {
            var iconRect = new Rectangle(e.Bounds.Left + 6, e.Bounds.Top + ((e.Bounds.Height - 14) / 2), 16, 14);
            if (entry.Kind == BrowserEntryKind.Directory)
            {
                DrawMiniFolderIcon(e.Graphics, iconRect, entry.IsHiddenOrSystem);
            }
            else
            {
                DrawMiniFileIcon(e.Graphics, iconRect, entry.Name);
            }

            var textRect = new Rectangle(iconRect.Right + 6, e.Bounds.Top, Math.Max(16, e.Bounds.Right - iconRect.Right - 8), e.Bounds.Height);
            using var boldFont = new Font(Font, FontStyle.Bold);
            TextRenderer.DrawText(
                e.Graphics,
                e.SubItem?.Text ?? string.Empty,
                entry.Kind == BrowserEntryKind.Directory ? boldFont : Font,
                textRect,
                fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        else
        {
            TextFormatFlags align = e.ColumnIndex == 2 ? TextFormatFlags.Right : TextFormatFlags.Left;
            var textRect = Rectangle.Inflate(e.Bounds, -6, 0);
            TextRenderer.DrawText(
                e.Graphics,
                e.SubItem?.Text ?? string.Empty,
                Font,
                textRect,
                fg,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private static void DrawMiniDriveIcon(Graphics g, Rectangle r, bool selectable)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color c = selectable ? UiTheme.BrandAccent : UiTheme.TextMuted;
        using var pen = new Pen(c, 1.5f);
        var body = new Rectangle(r.Left + 1, r.Top + 4, r.Width - 2, r.Height - 6);
        g.DrawRectangle(pen, body);
        using var dot = new SolidBrush(c);
        g.FillEllipse(dot, body.Right - 5, body.Top + (body.Height / 2) - 1, 3, 3);
    }

    private static void DrawMiniFolderIcon(Graphics g, Rectangle r, bool muted)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color c = muted ? Color.FromArgb(148, 163, 184) : Color.FromArgb(245, 158, 11);
        using var b = new SolidBrush(c);
        g.FillRectangle(b, r.Left, r.Top, r.Width * 45 / 100, 4);
        using GraphicsPath p = UiGraphics.CreateRoundedPath(new Rectangle(r.Left, r.Top + 2, r.Width, r.Height - 2), 2);
        g.FillPath(b, p);
    }

    private static void DrawMiniFileIcon(Graphics g, Rectangle r, string fileName)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool isInf = fileName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase);
        Color c = isInf ? Color.FromArgb(109, 40, 217) : Color.FromArgb(100, 116, 139);
        var doc = new Rectangle(r.Left + 2, r.Top, r.Width - 4, r.Height);
        using var pen = new Pen(c, 1.3f);
        g.DrawRectangle(pen, doc);
        g.DrawLine(pen, doc.Left + 2, doc.Top + 4, doc.Right - 2, doc.Top + 4);
        g.DrawLine(pen, doc.Left + 2, doc.Top + 8, doc.Right - 3, doc.Top + 8);
    }

    private static ModernButton CreateToolbarButton(string text, string tooltip, bool enabled, bool isDanger = false)
    {
        var btn = new ModernButton(isDanger ? ModernButtonKind.Secondary : ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(76, 30),
            Padding = new Padding(8, 3, 8, 3),
            Margin = new Padding(0, 0, 6, 2),
            Text = text,
            Enabled = enabled,
        };
        if (isDanger)
        {
            btn.ForeColor = UiTheme.DangerBannerFore;
        }

        HoverHelp.Bind(btn, tooltip, includeChildren: false);
        return btn;
    }

    private static string GetShortFileType(string fileName)
    {
        string ext = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "文件" : $"{ext} 文件";
    }

    private static string FormatByteSize(long? bytes)
    {
        if (bytes is not long b)
        {
            return string.Empty;
        }

        if (b >= 1024L * 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{b / (1024.0 * 1024.0 * 1024.0):F2} GB");
        }

        if (b >= 1024L * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{b / (1024.0 * 1024.0):F1} MB");
        }

        if (b >= 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{b / 1024.0:F0} KB");
        }

        return $"{b} B";
    }

    private static string CombinePathSafe(string parent, string child) =>
        parent.EndsWith('\\') ? parent + child : parent + @"\" + child;

    private static string NormalizeRoot(string root)
    {
        string trimmed = root.Trim();
        return trimmed.EndsWith('\\') ? trimmed : trimmed + @"\";
    }
}
