using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.UI.Controls;

namespace SysBack.RE.Shell;

/// <summary>
/// WinPE 自绘分区/中文目录及驱动文件选择窗口（完全基于 <see cref="VolumeDirectoryBrowserControl"/>，不调用任何 Shell 文件对话框）。
/// </summary>
public sealed class PeDirectoryAndDriverBrowserDialog : Form
{
    private readonly IReShellWorkspace _workspace;
    private readonly bool _selectInfFileMode;
    private readonly Panel _browserHost;
    private readonly ListBox? _infFilesListBox;
    private readonly Button _unlockButton;
    private readonly Button _okButton;
    private readonly Button _cancelButton;
    private VolumeDirectoryBrowserControl _browser;

    public PeDirectoryAndDriverBrowserDialog(
        IReShellWorkspace workspace,
        string title,
        bool selectInfFileMode)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
        _selectInfFileMode = selectInfFileMode;

        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(700, 480);
        Size = new Size(760, 520);
        MaximizeBox = false;
        MinimizeBox = false;
        AcceptButton = null;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = selectInfFileMode ? 4 : 3,
            Padding = new Padding(14)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        if (selectInfFileMode)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6)
        };

        _unlockButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(160, 32),
            Padding = new Padding(8, 3, 8, 3),
            Margin = new Padding(0, 0, 8, 0),
            Text = "解锁加密分区(&U)...",
        };
        _unlockButton.Click += (_, _) => OpenUnlockAndReload();

        var refreshBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(130, 32),
            Padding = new Padding(8, 3, 8, 3),
            Text = "刷新分区列表(&R)",
        };
        refreshBtn.Click += (_, _) => ReloadBrowser();

        topBar.Controls.Add(_unlockButton);
        topBar.Controls.Add(refreshBtn);
        layout.Controls.Add(topBar, 0, 0);

        _browserHost = new Panel
        {
            Dock = DockStyle.Fill
        };
        layout.Controls.Add(_browserHost, 0, 1);

        int footerRow = 2;
        if (selectInfFileMode)
        {
            var infPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0, 8, 0, 6)
            };
            infPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            infPanel.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Text = "3. 选择当前文件夹内的硬盘控制器驱动文件（.inf）：",
                Margin = new Padding(0, 0, 0, 4)
            }, 0, 0);

            _infFilesListBox = new ListBox
            {
                Dock = DockStyle.Top,
                Height = 90,
                IntegralHeight = false,
                AccessibleName = "当前目录内的驱动文件列表"
            };
            _infFilesListBox.SelectedIndexChanged += (_, _) => UpdateOkState();
            infPanel.Controls.Add(_infFilesListBox, 0, 1);
            layout.Controls.Add(infPanel, 0, 2);
            footerRow = 3;
        }

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        _cancelButton = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(100, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            TabIndex = 0,
            DialogResult = DialogResult.Cancel
        };

        _okButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(116, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = selectInfFileMode ? "加载所选驱动(&L)" : "选定此文件夹(&O)",
            TabIndex = 1,
            Enabled = false
        };
        _okButton.Click += (_, _) => ConfirmSelection();

        footer.Controls.Add(_okButton);
        footer.Controls.Add(_cancelButton);
        layout.Controls.Add(footer, 0, footerRow);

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
        var ctrl = new VolumeDirectoryBrowserControl(vols, _workspace.ListSubdirectoriesSafe)
        {
            Dock = DockStyle.Fill
        };
        ctrl.CurrentPathChanged += (_, _) =>
        {
            PopulateInfFiles(ctrl.CurrentPath);
            UpdateOkState();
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

        PopulateInfFiles(_browser.CurrentPath);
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
            ? $"解锁加密分区（共 {locked.Count} 个）(&U)..."
            : "检查加密分区(&U)";
    }

    private void PopulateInfFiles(string directoryPath)
    {
        if (_infFilesListBox is null)
        {
            return;
        }

        _infFilesListBox.Items.Clear();
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        foreach (string inf in _workspace.ListInfFilesSafe(directoryPath))
        {
            _infFilesListBox.Items.Add(inf);
        }

        if (_infFilesListBox.Items.Count > 0)
        {
            _infFilesListBox.SelectedIndex = 0;
        }
    }

    private void UpdateOkState()
    {
        if (_selectInfFileMode)
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_browser.CurrentPath) &&
                                _infFilesListBox?.SelectedItem is string;
        }
        else
        {
            _okButton.Enabled = !string.IsNullOrWhiteSpace(_browser.CurrentPath);
        }
    }

    private void ConfirmSelection()
    {
        if (string.IsNullOrWhiteSpace(_browser.CurrentPath))
        {
            return;
        }

        if (_selectInfFileMode)
        {
            if (_infFilesListBox?.SelectedItem is not string infName)
            {
                return;
            }

            SelectedPath = Path.Combine(_browser.CurrentPath, infName);
        }
        else
        {
            SelectedPath = _browser.CurrentPath;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
