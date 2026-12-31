using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.UI.Controls;

namespace SysBack.RE.Shell;

/// <summary>
/// 完整重制的 WinPE 自绘分区、文件/目录与驱动(.inf)选择弹窗（基于新版 <see cref="VolumeDirectoryBrowserControl"/>，绝不调用 Shell 对话框）。
/// 同时展示文件夹与文件、支持实时筛选、显示隐藏项、悬停属性浮层，以及在非只读场景下支持新建/重命名/安全删除。
/// </summary>
public sealed class PeDirectoryAndDriverBrowserDialog : Form
{
    private readonly IReShellWorkspace _workspace;
    private readonly bool _selectInfFileMode;
    private readonly bool _allowFileManagement;
    private readonly bool _standaloneBrowseOnlyMode;
    private readonly Panel _browserHost;
    private readonly Button _unlockButton;
    private readonly Button _okButton;
    private readonly Button _cancelButton;
    private VolumeDirectoryBrowserControl _browser;

    public PeDirectoryAndDriverBrowserDialog(
        IReShellWorkspace workspace,
        string title,
        bool selectInfFileMode,
        bool allowFileManagement = false,
        bool standaloneBrowseOnlyMode = false)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _selectInfFileMode = selectInfFileMode;
        _allowFileManagement = allowFileManagement && !selectInfFileMode;
        _standaloneBrowseOnlyMode = standaloneBrowseOnlyMode && !selectInfFileMode;

        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = new Size(760, 500);
        Size = new Size(860, 560);
        BackColor = UiTheme.CanvasBack;
        MaximizeBox = false;
        MinimizeBox = false;
        AcceptButton = null;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        _unlockButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(136, 32),
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 0, 8, 0),
            Text = "🔑 解锁加密(&U)",
        };
        HoverHelp.Bind(_unlockButton, "输入 48 位恢复密钥或移动硬盘密码解锁加密分区，解锁后自动刷新分区列表。", includeChildren: false);
        _unlockButton.Click += (_, _) => OpenUnlockAndReload();

        var refreshBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(110, 32),
            Padding = new Padding(10, 3, 10, 3),
            Margin = new Padding(0, 0, 8, 0),
            Text = "↻ 刷新分区(&R)",
        };
        HoverHelp.Bind(refreshBtn, "重新枚举所有已连接硬盘分区并按需临时挂载数据分区。", includeChildren: false);
        refreshBtn.Click += (_, _) => ReloadBrowser();

        topBar.Controls.Add(_unlockButton);
        topBar.Controls.Add(refreshBtn);

        if (_selectInfFileMode)
        {
            topBar.Controls.Add(new StatusPillControl(
                "仅显示文件夹与 .inf 驱动文件",
                StatusPillTone.Brand,
                "双击进入驱动所在文件夹，单击或双击目标 .inf 文件即可加载。")
            {
                Margin = new Padding(4, 2, 0, 0)
            });
        }

        layout.Controls.Add(topBar, 0, 0);

        _browserHost = new Panel
        {
            Dock = DockStyle.Fill
        };
        layout.Controls.Add(_browserHost, 0, 1);

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 8, 0, 0)
        };

        _cancelButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(100, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, _standaloneBrowseOnlyMode ? 0 : 8, 0),
            Text = _standaloneBrowseOnlyMode ? "关闭(&C)" : "取消(&C)",
            TabIndex = 0,
            DialogResult = DialogResult.Cancel
        };

        _okButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(120, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = _selectInfFileMode ? "加载所选驱动(&L)" : "选定此文件夹(&O)",
            TabIndex = 1,
            Enabled = false,
            Visible = !_standaloneBrowseOnlyMode
        };
        _okButton.Click += (_, _) => ConfirmSelection();

        if (!_standaloneBrowseOnlyMode)
        {
            footer.Controls.Add(_okButton);
        }

        footer.Controls.Add(_cancelButton);
        layout.Controls.Add(footer, 0, 2);

        Controls.Add(layout);
        CancelButton = _cancelButton;

        _browser = BuildBrowserInstance();
        _browserHost.Controls.Add(_browser);
        RefreshUnlockButtonState();

        Shown += (_, _) =>
        {
            AcceptButton = null;
            _cancelButton.Select();
        };
    }

    public string SelectedPath { get; private set; } = string.Empty;

    private VolumeDirectoryBrowserControl BuildBrowserInstance()
    {
        IReadOnlyList<BrowserVolumeItem> vols = _workspace.MountAndGetBrowsableDataVolumes();
        BrowserFileSystemCallbacks callbacks = _workspace.CreateFileBrowserCallbacks(allowManagement: _allowFileManagement);

        var ctrl = new VolumeDirectoryBrowserControl(
            vols,
            callbacks,
            fileExtensionFilter: _selectInfFileMode ? ".inf" : null)
        {
            Dock = DockStyle.Fill
        };
        ctrl.CurrentPathChanged += (_, _) => UpdateOkState();
        ctrl.SelectionChanged += (_, _) => UpdateOkState();
        ctrl.FileActivated += (_, entry) =>
        {
            if (_selectInfFileMode && entry.Name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            {
                SelectedPath = entry.FullPath;
                DialogResult = DialogResult.OK;
                Close();
            }
        };
        return ctrl;
    }

    private void ReloadBrowser()
    {
        _browserHost.SuspendLayout();
        VolumeDirectoryBrowserControl old = _browser;
        _browserHost.Controls.Clear();
        _browser = BuildBrowserInstance();
        _browserHost.Controls.Add(_browser);
        _browserHost.ResumeLayout();
        old.Dispose();

        RefreshUnlockButtonState();
        UpdateOkState();
    }

    private void OpenUnlockAndReload()
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        if (locked.Count == 0)
        {
            MessageBox.Show(
                this,
                "当前没有发现处于加密锁定状态的分区。",
                "无需解锁",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            RefreshUnlockButtonState();
            return;
        }

        using var dlg = new VolumeUnlockDialog(_workspace, locked);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.AnyVolumeUnlocked)
        {
            ReloadBrowser();
        }
    }

    private void RefreshUnlockButtonState()
    {
        IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
        _unlockButton.Text = locked.Count > 0
            ? $"🔑 解锁加密 ({locked.Count})(&U)"
            : "🔑 检查加密(&U)";
    }

    private void UpdateOkState()
    {
        if (_selectInfFileMode)
        {
            string? file = _browser.SelectedFilePath;
            _okButton.Enabled = !string.IsNullOrWhiteSpace(file)
                                && file.EndsWith(".inf", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_browser.EffectiveSelectedDirectoryPath);
        }
    }

    private void ConfirmSelection()
    {
        if (_selectInfFileMode)
        {
            string? file = _browser.SelectedFilePath;
            if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            SelectedPath = file;
        }
        else
        {
            string dir = _browser.EffectiveSelectedDirectoryPath;
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            SelectedPath = dir;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
