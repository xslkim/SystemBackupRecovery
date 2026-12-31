using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.UI.Controls;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Shell;

/// <summary>
/// WinPE 下的 BitLocker 加密分区解锁窗口（支持 48 位恢复密钥和加密密码两种方式；默认焦点在“取消”，解锁后立即清空敏感输入）。
/// </summary>
public sealed class VolumeUnlockDialog : Form
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReadOnlyList<VolumeInfo> _lockedVolumes;
    private readonly ComboBox _volumeSelector;
    private readonly RadioButton _useRecoveryKeyRadio;
    private readonly RadioButton _usePassphraseRadio;
    private readonly Panel _inputContainer;
    private readonly TextBox _passphraseBox;
    private readonly Label _statusLabel;
    private readonly Button _unlockButton;
    private readonly Button _cancelButton;
    private RecoveryKeyInputControl _recoveryKeyControl;

    public VolumeUnlockDialog(IReShellWorkspace workspace, IReadOnlyList<VolumeInfo> lockedVolumes)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(lockedVolumes);

        _workspace = workspace;
        _lockedVolumes = lockedVolumes;

        Text = "解锁已加密的硬盘分区";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(680, 440);
        Size = new Size(720, 470);
        MaximizeBox = false;
        MinimizeBox = false;
        AcceptButton = null;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(16)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var headRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        headRow.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.1f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "🔑 选择要解锁的加密分区",
            Margin = new Padding(0, 4, 10, 0)
        });
        headRow.Controls.Add(new StatusPillControl(
            "✓ 密钥仅留内存",
            StatusPillTone.Safe,
            "输入的 48 位恢复密钥或移动硬盘密码仅在内存中用于本次解锁，完成后立即擦除，绝不写入任何文件或日志。")
        {
            Margin = Padding.Empty
        });
        root.Controls.Add(headRow, 0, 0);

        _volumeSelector = new ComboBox
        {
            Dock = DockStyle.Top,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Margin = new Padding(0, 0, 0, 10)
        };
        for (int i = 0; i < _lockedVolumes.Count; i++)
        {
            VolumeInfo v = _lockedVolumes[i];
            string cap = v.SizeBytes is long b
                ? string.Create(CultureInfo.InvariantCulture, $"{b / (1024.0 * 1024.0 * 1024.0):F1} GB")
                : "容量未知";
            string letter = v.DriveLetter is char dl ? $"{char.ToUpperInvariant(dl)}: " : string.Empty;
            _volumeSelector.Items.Add($"加密分区 #{i + 1}（{letter}{cap}）");
        }

        if (_volumeSelector.Items.Count > 0)
        {
            _volumeSelector.SelectedIndex = 0;
        }

        _volumeSelector.SelectedIndexChanged += (_, _) => RebuildRecoveryKeyControl();
        root.Controls.Add(_volumeSelector, 0, 1);

        var modePanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        _useRecoveryKeyRadio = new RadioButton
        {
            AutoSize = true,
            Checked = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "使用 48 位数字恢复密钥解锁(&K)",
            UseMnemonic = true,
            Margin = new Padding(0, 0, 18, 0)
        };

        _usePassphraseRadio = new RadioButton
        {
            AutoSize = true,
            Checked = false,
            Font = new Font(Font, FontStyle.Bold),
            Text = "使用移动硬盘加密密码解锁(&P)",
            UseMnemonic = true
        };

        _useRecoveryKeyRadio.CheckedChanged += (_, _) => SwitchUnlockMode();
        _usePassphraseRadio.CheckedChanged += (_, _) => SwitchUnlockMode();
        modePanel.Controls.Add(_useRecoveryKeyRadio);
        modePanel.Controls.Add(_usePassphraseRadio);
        root.Controls.Add(modePanel, 0, 2);

        _inputContainer = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true
        };

        _passphraseBox = new TextBox
        {
            Dock = DockStyle.Top,
            UseSystemPasswordChar = true,
            MaxLength = 256,
            AccessibleName = "加密分区解锁密码输入框"
        };
        _passphraseBox.TextChanged += (_, _) => UpdateUnlockButtonState();

        _recoveryKeyControl = CreateRecoveryKeyControlForSelectedVolume();
        root.Controls.Add(_inputContainer, 0, 3);

        _statusLabel = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 6, 0, 8)
        };
        root.Controls.Add(_statusLabel, 0, 4);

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
            MinimumSize = new Size(106, 34),
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "取消(&C)",
            TabIndex = 0,
            DialogResult = DialogResult.Cancel
        };

        _unlockButton = new ModernButton(ModernButtonKind.Primary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(126, 34),
            Padding = new Padding(10, 4, 10, 4),
            Text = "立即解锁(&U)",
            TabIndex = 1,
            Enabled = false
        };
        _unlockButton.Click += (_, _) => ExecuteUnlock();

        footer.Controls.Add(_unlockButton);
        footer.Controls.Add(_cancelButton);
        root.Controls.Add(footer, 0, 5);

        Controls.Add(root);
        CancelButton = _cancelButton;
        SwitchUnlockMode();

        Shown += (_, _) =>
        {
            AcceptButton = null;
            _cancelButton.Select();
        };

        FormClosed += (_, _) => ScrubSecrets();
    }

    public bool AnyVolumeUnlocked { get; private set; }

    private RecoveryKeyInputControl CreateRecoveryKeyControlForSelectedVolume()
    {
        string? prefix = null;
        int idx = _volumeSelector.SelectedIndex;
        if (idx >= 0 && idx < _lockedVolumes.Count)
        {
            prefix = _workspace.TryGetRecoveryKeyIdPrefix(_lockedVolumes[idx]);
        }

        var ctrl = new RecoveryKeyInputControl(prefix)
        {
            Dock = DockStyle.Top
        };
        ctrl.ValidationChanged += (_, _) => UpdateUnlockButtonState();
        return ctrl;
    }

    private void RebuildRecoveryKeyControl()
    {
        _recoveryKeyControl.ClearSensitiveInput();
        _recoveryKeyControl.Dispose();
        _recoveryKeyControl = CreateRecoveryKeyControlForSelectedVolume();
        SwitchUnlockMode();
    }

    private void SwitchUnlockMode()
    {
        _inputContainer.SuspendLayout();
        _inputContainer.Controls.Clear();

        if (_useRecoveryKeyRadio.Checked)
        {
            _passphraseBox.Clear();
            _inputContainer.Controls.Add(_recoveryKeyControl);
        }
        else
        {
            _recoveryKeyControl.ClearSensitiveInput();
            var passLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2
            };
            passLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            passLayout.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                Text = "请输入您为这块移动硬盘或数据分区设置的解锁密码（若没有设置过密码，请切换为上方的 48 位数字恢复密钥解锁）：",
                Margin = new Padding(0, 0, 0, 8)
            }, 0, 0);
            passLayout.Controls.Add(_passphraseBox, 0, 1);
            _inputContainer.Controls.Add(passLayout);
        }

        _inputContainer.ResumeLayout();
        UpdateUnlockButtonState();
    }

    private void UpdateUnlockButtonState()
    {
        bool hasVol = _volumeSelector.SelectedIndex >= 0 && _volumeSelector.SelectedIndex < _lockedVolumes.Count;
        bool inputReady = _useRecoveryKeyRadio.Checked
            ? _recoveryKeyControl.IsValidRecoveryKey
            : _passphraseBox.TextLength > 0;
        _unlockButton.Enabled = hasVol && inputReady;
    }

    private void ExecuteUnlock()
    {
        int idx = _volumeSelector.SelectedIndex;
        if (idx < 0 || idx >= _lockedVolumes.Count)
        {
            return;
        }

        VolumeInfo target = _lockedVolumes[idx];
        BitLockerUnlockOutcome outcome = _useRecoveryKeyRadio.Checked
            ? _workspace.UnlockVolumeWithRecoveryKey(target, _recoveryKeyControl.GetNormalized48Digits())
            : _workspace.UnlockVolumeWithPassphrase(target, _passphraseBox.Text);

        ScrubSecrets();

        if (outcome.Succeeded)
        {
            AnyVolumeUnlocked = true;
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        _statusLabel.Text = $"[!] {outcome.UserMessage}";
    }

    private void ScrubSecrets()
    {
        _recoveryKeyControl.ClearSensitiveInput();
        _passphraseBox.Clear();
    }
}
