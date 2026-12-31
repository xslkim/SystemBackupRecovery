using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.UI.Controls;
using SysBack.Windows.Backup;
using SysBack.Windows.OfflineBackup;
using SysBack.Windows.Volumes;

namespace SysBack.RE.Tools;

/// <summary>
/// 离线系统备份向导（“备份这台电脑上的现有系统”，PLAN.md §3.4；docs/ux/re-flows-and-wireframes.md；TASKS.md T43/T44）。
/// 自动排除救援环境自身；支持保存到外置移动硬盘、本机其他硬盘或当前系统盘所在硬盘的其他分区（同盘保存需确认单盘故障风险）；
/// 支持热插拔实时刷新与确认作废（PLAN.md §5.5 第 4 项）。
/// </summary>
public sealed class OfflineBackupWizardView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Action _onReturn;

    private IReadOnlyList<OfflineWindowsInstallationCandidate> _candidates = [];
    private OfflineWindowsInstallationCandidate? _selectedInstallation;
    private string _targetDirectoryPath = string.Empty;
    private bool _includeSeparateRecovery = true;
    private bool _useMaxCompression;
    private Core.Manifest.BackupEngineKind _selectedEngine = Core.Manifest.BackupEngineKind.Block;
    private OnlineBackupResult? _backupResult;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;
    private Label? _step1InlineWarningLabel;
    private Label? _step2HotPlugWarningLabel;

    public OfflineBackupWizardView(
        IReShellWorkspace workspace,
        IReToolsBackend toolsBackend,
        Action onReturn)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(toolsBackend);
        ArgumentNullException.ThrowIfNull(onReturn);

        _workspace = workspace;
        _toolsBackend = toolsBackend;
        _onReturn = onReturn;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryBackup
        };

        Shell.CancelButton.Click += (_, _) => HandleCancel();
        Shell.BackButton.Click += (_, _) => HandleBack();
        Shell.NextButton.Click += (_, _) => HandleNext();

        Controls.Add(Shell);

        LoadStep1SelectSourceAndTarget();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public OfflineBackupWizardStep CurrentStep { get; private set; } = OfflineBackupWizardStep.SelectSourceAndDestination;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public OfflineWindowsInstallationCandidate? SelectedInstallation => _selectedInstallation;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Core.Manifest.BackupEngineKind SelectedEngine
    {
        get => _selectedEngine;
        set => _selectedEngine = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public CheckBox? ConfirmCheckBox { get; private set; }

    public void SelectInstallationAndTargetForTest(int candidateIndex, string targetDirectoryPath)
    {
        _selectedInstallation = _candidates[candidateIndex];
        _targetDirectoryPath = targetDirectoryPath;
        UpdateStep1NextEnabled();
    }

    /// <summary>
    /// 热插拔（例如拔出救援 U 盘、插上移动硬盘）后立即刷新候选列表，并在确认页自动作废既有勾选（PLAN.md §5.5 第 4 项）。
    /// </summary>
    public void NotifyHardwareEnvironmentChanged()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == OfflineBackupWizardStep.ConfirmBackup)
        {
            if (ConfirmCheckBox is not null)
            {
                ConfirmCheckBox.Checked = false;
            }

            Shell.NextButton.Enabled = false;
            if (_step2HotPlugWarningLabel is not null)
            {
                _step2HotPlugWarningLabel.Text = "[!] 检测到硬盘或 U 盘插拔变化，刚才的确认已作废！请重新核对保存位置并重新勾选确认，或返回上一步重选。";
                _step2HotPlugWarningLabel.Visible = true;
            }

            RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
        }
        else if (CurrentStep == OfflineBackupWizardStep.SelectSourceAndDestination)
        {
            LoadStep1SelectSourceAndTarget(preserveSelectionIfStillPresent: true);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke(() => RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm()));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _activeCts?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void LoadStep1SelectSourceAndTarget(bool preserveSelectionIfStillPresent = false)
    {
        Guid? prevSelectedWinGuid = preserveSelectionIfStillPresent ? _selectedInstallation?.WindowsPartitionGuid : null;
        string prevTarget = preserveSelectionIfStillPresent ? _targetDirectoryPath : string.Empty;

        _selectedInstallation = null;
        _targetDirectoryPath = string.Empty;
        ConfirmCheckBox = null;
        _step1InlineWarningLabel = null;
        _step2HotPlugWarningLabel = null;

        CurrentStep = OfflineBackupWizardStep.SelectSourceAndDestination;
        Shell.HeaderTitle = UiTerminologyCatalog.ReHomeEntryBackup;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        // 按需挂载无盘符数据分区（含本机其他硬盘和同盘其他数据分区），再强制刷新设备快照确保盘符映射最新
        _ = _workspace.MountAndGetBrowsableDataVolumes();
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: true);

        _candidates = _toolsBackend.DiscoverOfflineInstallations();
        bool singleAutoSelected = _candidates.Count == 1;
        if (singleAutoSelected)
        {
            _selectedInstallation = _candidates[0];
        }
        else if (prevSelectedWinGuid.HasValue)
        {
            _selectedInstallation = _candidates.FirstOrDefault(c => c.WindowsPartitionGuid == prevSelectedWinGuid.Value);
        }

        if (_selectedInstallation?.IsBitLockerEncryptedUnlocked == true)
        {
            _selectedEngine = Core.Manifest.BackupEngineKind.Wim;
        }

        if (!string.IsNullOrWhiteSpace(prevTarget) && DirectoryRootExistsInSnapshot(snap, prevTarget))
        {
            _targetDirectoryPath = prevTarget;
        }

        RenderStep1Body(snap, singleAutoSelected);
    }

    private void RenderStep1Body(DeviceSnapshot snap, bool singleAutoSelected)
    {
        Shell.StepText = singleAutoSelected
            ? "第 1 / 2 步：已自动识别本机系统，请选择保存位置"
            : "第 1 / 2 步：选择要备份的 Windows 系统与备份保存文件夹";

        var root = CreateScrollColumn();

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = singleAutoSelected ? UiTheme.SafeBannerFore : UiTheme.TextPrimary,
            Text = _candidates.Count == 0
                ? "暂未发现已解锁且可读的 Windows 系统分区。若系统盘开启了加密，请先点击下方按钮输入恢复密钥解锁："
                : singleAutoSelected
                    ? "1. [✓] 已自动识别并选定本机唯一的 Windows 系统："
                    : "1. 检测到多个系统，请选择需要离线备份的 Windows 系统：",
            Margin = new Padding(0, 0, 0, 6)
        });

        foreach (OfflineWindowsInstallationCandidate item in _candidates)
        {
            string friendlyOs = Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName(
                item.ProductName,
                item.ProductName,
                item.WindowsBuild);
            string osName = RePlanningHelper.SanitizePlainUiText(friendlyOs);
            string diskModel = RePlanningHelper.SanitizePlainUiText(item.DiskDisplayModel);
            bool isInitiallyChecked = ReferenceEquals(_selectedInstallation, item);

            var card = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                CardFillColor = isInitiallyChecked ? UiTheme.CardSelectedBack : UiTheme.CardBack,
                BorderColor = isInitiallyChecked ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
                LeftAccentColor = isInitiallyChecked ? UiTheme.BrandAccent : null,
                Padding = new Padding(14, 10, 14, 10),
                Margin = new Padding(0, 0, 0, 8)
            };

            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = isInitiallyChecked,
                Font = new Font(Font, FontStyle.Bold),
                BackColor = Color.Transparent,
                Text = $"{osName}（版本 {item.WindowsBuild}）· 原系统盘符 {item.OfflineRegistryWindowsDriveLetter} · 硬盘 #{item.DiskNumber}（{diskModel}，{RePlanningHelper.FormatCapacity(item.WindowsPartitionLengthBytes)}）",
                Margin = Padding.Empty
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked && !ReferenceEquals(_selectedInstallation, item))
                {
                    _selectedInstallation = item;
                    _targetDirectoryPath = string.Empty;
                    _selectedEngine = item.IsBitLockerEncryptedUnlocked
                        ? Core.Manifest.BackupEngineKind.Wim
                        : Core.Manifest.BackupEngineKind.Block;
                    RenderStep1Body(snap, singleAutoSelected: false);
                }
            };
            card.Controls.Add(rb);
            root.Controls.Add(card);
        }

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "2. 选择备份保存位置（支持外置移动硬盘、本机其他硬盘或当前硬盘的其他分区）：",
            Margin = new Padding(0, 10, 0, 6)
        });

        IReadOnlyList<OfflineTargetVolumeCardModel> targetCards = BuildOfflineTargetVolumeCards(snap, _selectedInstallation);
        var targetCardsPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Margin = new Padding(0, 0, 0, 4)
        };
        targetCardsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var targetPathLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = string.IsNullOrWhiteSpace(_targetDirectoryPath) ? UiTheme.TextSecondary : UiTheme.TextPrimary,
            Text = string.IsNullOrWhiteSpace(_targetDirectoryPath)
                ? "当前未选择保存文件夹（可点选上方分区卡片，或点击下方浏览自定义文件夹）"
                : $"已选定保存目录：{_targetDirectoryPath}",
            Margin = new Padding(0, 2, 0, 6)
        };

        foreach (OfflineTargetVolumeCardModel tCard in targetCards)
        {
            bool isPicked = tCard.IsSelectable &&
                            !string.IsNullOrWhiteSpace(_targetDirectoryPath) &&
                            _targetDirectoryPath.StartsWith(tCard.RootPath, StringComparison.OrdinalIgnoreCase);

            var cardPanel = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 9,
                CardFillColor = !tCard.IsSelectable
                    ? UiTheme.CardDisabledBack
                    : isPicked
                        ? UiTheme.CardSelectedBack
                        : UiTheme.CardBack,
                BorderColor = isPicked ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
                LeftAccentColor = isPicked ? UiTheme.BrandAccent : null,
                Padding = new Padding(14, 9, 14, 9),
                Margin = new Padding(0, 0, 0, 6),
                Cursor = tCard.IsSelectable ? Cursors.Hand : Cursors.Default
            };

            var row = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                ColumnCount = 2,
                RowCount = 1
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            if (tCard.IsSelectable)
            {
                var radio = new RadioButton
                {
                    AutoSize = true,
                    Checked = isPicked,
                    Font = new Font(Font, FontStyle.Bold),
                    ForeColor = UiTheme.TextPrimary,
                    BackColor = Color.Transparent,
                    Text = tCard.TitleText,
                    Cursor = Cursors.Hand
                };
                void SelectThisVolume()
                {
                    _targetDirectoryPath = Path.Combine(tCard.RootPath, "SysBack");
                    RenderStep1Body(snap, singleAutoSelected);
                }

                radio.Click += (_, _) =>
                {
                    if (!isPicked)
                    {
                        SelectThisVolume();
                    }
                };
                cardPanel.Click += (_, _) =>
                {
                    if (!isPicked)
                    {
                        SelectThisVolume();
                    }
                };
                row.Controls.Add(radio, 0, 0);
            }
            else
            {
                row.Controls.Add(new Label
                {
                    AutoSize = true,
                    ForeColor = UiTheme.TextSecondary,
                    BackColor = Color.Transparent,
                    Text = tCard.TitleText
                }, 0, 0);
            }

            row.Controls.Add(new StatusPillControl(tCard.BadgeText, tCard.BadgeTone)
            {
                Anchor = AnchorStyles.Right,
                Margin = new Padding(8, 0, 0, 0)
            }, 1, 0);

            HoverHelp.Bind(cardPanel, tCard.HoverDetailText, includeChildren: true);
            cardPanel.Controls.Add(row);
            targetCardsPanel.Controls.Add(cardPanel);
        }

        if (targetCards.Count > 0)
        {
            root.Controls.Add(targetCardsPanel);
        }

        root.Controls.Add(targetPathLabel);

        _step1InlineWarningLabel = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            Margin = new Padding(0, 2, 0, 6)
        };
        root.Controls.Add(_step1InlineWarningLabel);

        bool encryptedInstall = _selectedInstallation?.IsBitLockerEncryptedUnlocked == true;
        var engineFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 4)
        };
        engineFlow.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "备份引擎：",
            Margin = new Padding(0, 4, 8, 2)
        });
        var rbBlock = new RadioButton
        {
            AutoSize = true,
            Checked = !encryptedInstall && _selectedEngine == Core.Manifest.BackupEngineKind.Block,
            Enabled = !encryptedInstall,
            Font = new Font(Font, FontStyle.Bold),
            Text = "⚡ 极速整分区备份（推荐 · 只打包已用数据并压缩，不占全盘空间）",
            Margin = new Padding(0, 2, 12, 2)
        };
        HoverHelp.Bind(
            rbBlock,
            encryptedInstall
                ? "所选系统盘开启了磁盘加密，为保证恢复后加密状态稳妥，已自动选用文件级兼容备份。"
                : "自动跳过空闲未使用空间及虚拟内存、休眠文件，只并行压缩实际已用有效数据块（如 256 GB 系统盘实际占用 100 GB，备份文件仅约 40～60 GB，无需 256 GB 空间；仅要求将来恢复的目标分区容量不小于原系统分区）。");

        var rbWim = new RadioButton
        {
            AutoSize = true,
            Checked = encryptedInstall || _selectedEngine == Core.Manifest.BackupEngineKind.Wim,
            Text = "📦 文件级兼容备份（支持迁移到更小硬盘或加密盘）",
            Margin = new Padding(0, 2, 4, 2)
        };
        HoverHelp.Bind(
            rbWim,
            "逐个文件打包压缩，耗时较长，但支持将来恢复到总容量更小的新硬盘，且适配开启了磁盘加密的系统分区。");

        var includeWinReCb = new CheckBox
        {
            AutoSize = true,
            Checked = _includeSeparateRecovery,
            Text = $"同时包含 {UiTerminologyCatalog.PartitionWinReDisplayName}（推荐）(&W)",
            UseMnemonic = true,
            Margin = new Padding(0, 4, 0, 4)
        };
        includeWinReCb.CheckedChanged += (_, _) => _includeSeparateRecovery = includeWinReCb.Checked;

        var maxCompCb = new CheckBox
        {
            AutoSize = true,
            Checked = _useMaxCompression,
            Visible = encryptedInstall || _selectedEngine == Core.Manifest.BackupEngineKind.Wim,
            Text = "文件级模式下使用极限高压缩（体积约再小 10%，但耗时会增加数倍；默认不勾选以极速备份）(&M)",
            UseMnemonic = true,
            Margin = new Padding(0, 2, 0, 8)
        };
        HoverHelp.Bind(maxCompCb, "默认采用高速压缩引擎并自动直通已压缩音视频与压缩包；仅在文件级模式且空间极度紧张时才需勾选此项。");
        maxCompCb.CheckedChanged += (_, _) => _useMaxCompression = maxCompCb.Checked;

        rbBlock.CheckedChanged += (_, _) =>
        {
            if (rbBlock.Checked)
            {
                _selectedEngine = Core.Manifest.BackupEngineKind.Block;
                maxCompCb.Visible = false;
            }
        };
        rbWim.CheckedChanged += (_, _) =>
        {
            if (rbWim.Checked)
            {
                _selectedEngine = Core.Manifest.BackupEngineKind.Wim;
                maxCompCb.Visible = true;
            }
        };

        engineFlow.Controls.Add(rbBlock);
        engineFlow.Controls.Add(rbWim);
        root.Controls.Add(engineFlow);
        root.Controls.Add(includeWinReCb);
        root.Controls.Add(maxCompCb);

        var btnBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true
        };

        Button browseTargetBtn = CreateActionButton("📁 浏览自定义文件夹(&B)");
        HoverHelp.Bind(browseTargetBtn, "打开完整中文文件浏览器，在外置移动硬盘、本机其他硬盘或同盘其他分区中选择或新建备份文件夹。", includeChildren: false);
        browseTargetBtn.Click += (_, _) =>
        {
            using var dlg = new PeDirectoryAndDriverBrowserDialog(_workspace, "选择离线系统备份保存文件夹", selectInfFileMode: false, allowFileManagement: true);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                DeviceSnapshot refreshedSnap = _workspace.GetLatestDevices(forceRescan: true);
                if (_selectedInstallation is not null && IsPathOnSourceWindowsVolume(refreshedSnap, _selectedInstallation, dlg.SelectedPath))
                {
                    if (_step1InlineWarningLabel is not null)
                    {
                        _step1InlineWarningLabel.ForeColor = UiTheme.DangerBannerFore;
                        _step1InlineWarningLabel.Text = "[!] 不能将备份保存到正在被备份的 Windows 系统分区自身，请选择本机其他分区、另一块内置硬盘或外置移动硬盘。";
                        _step1InlineWarningLabel.Visible = true;
                    }

                    return;
                }

                string leaf = Path.GetFileName(dlg.SelectedPath.TrimEnd('\\'));
                _targetDirectoryPath = string.Equals(leaf, "SysBack", StringComparison.OrdinalIgnoreCase)
                    ? dlg.SelectedPath
                    : Path.Combine(dlg.SelectedPath, "SysBack");
                RenderStep1Body(refreshedSnap, singleAutoSelected);
            }
        };

        Button unlockBtn = CreateActionButton("🔑 解锁加密分区(&U)");
        HoverHelp.Bind(unlockBtn, "若系统盘、本机数据分区或移动硬盘开启了加密，请先点击此处解锁。", includeChildren: false);
        unlockBtn.Click += (_, _) =>
        {
            IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
            if (locked.Count == 0)
            {
                if (_step1InlineWarningLabel is not null)
                {
                    _step1InlineWarningLabel.ForeColor = UiTheme.SafeBannerFore;
                    _step1InlineWarningLabel.Text = "[✓] 当前没有发现处于加密锁定状态的分区，无需解锁。";
                    _step1InlineWarningLabel.Visible = true;
                }

                return;
            }

            using var dlg = new VolumeUnlockDialog(_workspace, locked);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
            {
                LoadStep1SelectSourceAndTarget();
            }
        };

        Button rescanBtn = CreateActionButton("↻ 重新扫描(&R)");
        HoverHelp.Bind(rescanBtn, "拔插移动硬盘或 U 盘后点击此处立即重新识别所有硬盘与分区。", includeChildren: false);
        rescanBtn.Click += (_, _) => LoadStep1SelectSourceAndTarget(preserveSelectionIfStillPresent: true);

        btnBar.Controls.Add(browseTargetBtn);
        btnBar.Controls.Add(unlockBtn);
        btnBar.Controls.Add(rescanBtn);
        root.Controls.Add(btnBar);

        SwapBody(root);
        UpdateStep1NextEnabled();
    }

    private IReadOnlyList<OfflineTargetVolumeCardModel> BuildOfflineTargetVolumeCards(
        DeviceSnapshot snap,
        OfflineWindowsInstallationCandidate? sourceInstall)
    {
        var list = new List<OfflineTargetVolumeCardModel>();
        BootSourceResolution bootSource = _workspace.StartupReport.BootSource;
        int? liveSourceDiskNum = sourceInstall is not null
            ? (snap.Disks.FirstOrDefault(d => d.Partitions.Any(p => p.UniqueGuid == sourceInstall.WindowsPartitionGuid))?.DiskNumber
               ?? sourceInstall.DiskNumber)
            : null;

        foreach (VolumeInfo vol in snap.Volumes)
        {
            if (vol.DriveLetter is 'X' or 'x' ||
                vol.MountPoints.Any(m => m.StartsWith("X:", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (TemporaryVolumeMountManager.IsHiddenSystemPartition(vol, snap))
            {
                continue;
            }

            string? mountRoot = GetPrimaryRoot(vol);
            if (mountRoot is null)
            {
                continue;
            }

            DiskInfo? disk = vol.DiskExtents.Count == 1
                ? snap.Disks.FirstOrDefault(d => d.DiskNumber == vol.DiskExtents[0].DiskNumber)
                : null;
            if (disk is null)
            {
                continue;
            }

            bool isSourceWinVol = sourceInstall is not null &&
                                  IsVolumeMatchingSourcePartition(vol, disk, sourceInstall);
            bool isSameDisk = liveSourceDiskNum is int sdn && disk.DiskNumber == sdn;
            bool isExternal = disk.BusType is StorageBusType.Usb or StorageBusType.Sd or StorageBusType.Mmc or StorageBusType.Ieee1394;
            bool isBootMediaDisk = bootSource.IsDiskProtectedBootMedia(disk);

            string roleTag = isSourceWinVol
                ? "待备份系统分区"
                : isBootMediaDisk
                    ? "救援 U 盘数据区"
                    : isExternal
                        ? "外置移动硬盘"
                        : isSameDisk
                            ? "当前硬盘其他分区"
                            : "本机其他硬盘";

            string cleanLabel = string.IsNullOrWhiteSpace(vol.Label)
                ? mountRoot.TrimEnd('\\')
                : $"{mountRoot.TrimEnd('\\')} {RePlanningHelper.SanitizePlainUiText(vol.Label)}";
            string modelPart = string.IsNullOrWhiteSpace(disk.Model)
                ? string.Empty
                : $" · {RePlanningHelper.SanitizePlainUiText(disk.Model)}";
            string capPart = vol.FreeBytes is long free && vol.SizeBytes is long total
                ? $"剩余 {RePlanningHelper.FormatCapacity(free)} / 共 {RePlanningHelper.FormatCapacity(total)}"
                : vol.SizeBytes is long totOnly
                    ? $"共 {RePlanningHelper.FormatCapacity(totOnly)}"
                    : "容量未知";
            string title = $"{roleTag}（{cleanLabel}{modelPart}）· {capPart}";

            if (isSourceWinVol)
            {
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    $"[不可选] {title}",
                    "🔒 系统分区自身",
                    StatusPillTone.Neutral,
                    "不能将离线系统备份保存到正在被备份的 Windows 分区自身，请选择其他分区或硬盘。",
                    IsSelectable: false,
                    SortRank: 90));
                continue;
            }

            if (vol.IsOffline || vol.IsReadOnly || disk.IsReadOnly || vol.BitLockerState == BitLockerState.Locked)
            {
                string detail = vol.BitLockerState == BitLockerState.Locked
                    ? "该分区已加密锁定，请先点击下方“解锁加密分区”按钮输入密钥或密码。"
                    : "该分区处于只读或脱机状态，无法写入备份文件。";
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    $"[不可选] {title}",
                    "🔒 不可写入",
                    StatusPillTone.Neutral,
                    detail,
                    IsSelectable: false,
                    SortRank: 85));
                continue;
            }

            bool supportedFs = string.Equals(vol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(vol.FileSystem, "exFAT", StringComparison.OrdinalIgnoreCase);
            if (!supportedFs)
            {
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    $"[不可选] {title}",
                    "🔒 格式不支持",
                    StatusPillTone.Neutral,
                    "该分区格式不支持超过 4 GB 的单个系统备份文件，请换用其他大容量分区或移动硬盘。",
                    IsSelectable: false,
                    SortRank: 80));
                continue;
            }

            if (!isSameDisk && isExternal && !isBootMediaDisk)
            {
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    title,
                    "✓ 推荐外置盘",
                    StatusPillTone.Brand,
                    "独立外置移动硬盘，与本机硬盘物理隔离，建议优先保存到这里。",
                    IsSelectable: true,
                    SortRank: 10));
            }
            else if (!isSameDisk && !isBootMediaDisk)
            {
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    title,
                    "✓ 独立内置盘",
                    StatusPillTone.Safe,
                    "本机上的另一块独立物理硬盘，可直接保存离线系统备份。",
                    IsSelectable: true,
                    SortRank: 20));
            }
            else if (isSameDisk)
            {
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    title,
                    "! 同盘其他分区",
                    StatusPillTone.Warning,
                    "与待备份系统在同一块物理硬盘的不同分区，支持直接保存（下一步勾选确认同盘单盘故障风险即可；建议事后另存外置盘）。",
                    IsSelectable: true,
                    SortRank: 35));
            }
            else
            {
                // 救援 U 盘的数据分区（NTFS/exFAT）在容量足够时也可存放备份
                list.Add(new OfflineTargetVolumeCardModel(
                    mountRoot,
                    title,
                    "可用数据区",
                    StatusPillTone.Safe,
                    "当前救援 U 盘上的可写大容量数据分区（如果空间充足也可存放备份）。",
                    IsSelectable: true,
                    SortRank: 45));
            }
        }

        return list
            .OrderBy(x => x.SortRank)
            .ThenBy(x => x.RootPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void UpdateStep1NextEnabled()
    {
        Shell.NextButton.Enabled = _selectedInstallation is not null && !string.IsNullOrWhiteSpace(_targetDirectoryPath);
    }

    private void RenderStep2Confirm()
    {
        if (_selectedInstallation is null || string.IsNullOrWhiteSpace(_targetDirectoryPath))
        {
            return;
        }

        CurrentStep = OfflineBackupWizardStep.ConfirmBackup;
        Shell.StepText = "第 2 / 2 步：核对离线备份信息并确认";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "开始离线备份(&S)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        bool isSameDisk = IsTargetOnSamePhysicalDisk(_selectedInstallation.DiskNumber, _targetDirectoryPath);

        var root = CreateScrollColumn();

        _step2HotPlugWarningLabel = CreateBannerLabel(string.Empty);
        _step2HotPlugWarningLabel.Visible = false;
        root.Controls.Add(_step2HotPlugWarningLabel);

        if (isSameDisk)
        {
            root.Controls.Add(CreateBannerLabel(
                "[!] 风险提醒：您选择的保存位置与待备份系统位于同一块物理硬盘的其他分区。一旦该硬盘硬件损坏，系统和这份备份会同时丢失；建议事后另存一份到独立外置硬盘。"));
        }

        string friendlyConfirmOs = Win32OfflineSourceSystemInspector.FormatFriendlyWindowsDisplayName(
            _selectedInstallation.ProductName,
            _selectedInstallation.ProductName,
            _selectedInstallation.WindowsBuild);
        string osName = RePlanningHelper.SanitizePlainUiText(friendlyConfirmOs);
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Text = $"• 待备份系统：{osName}（{_selectedInstallation.WindowsBuild}，原系统盘符 {_selectedInstallation.OfflineRegistryWindowsDriveLetter}）\n" +
                   $"• 备份保存目录：{_targetDirectoryPath}\n" +
                   "• 安全检查：程序将在备份前确认该系统已完全关机（非休眠状态）、无待修复文件系统错误，并在完成后完整读取核对备份校验值。",
            Margin = new Padding(0, 4, 0, 10)
        });

        ConfirmCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = new Font(Font, FontStyle.Bold),
            Text = isSameDisk
                ? "我已知悉同盘保存的单盘故障风险，确认开始离线备份系统(&K)"
                : "我已核对备份来源与保存位置，确认开始离线备份系统(&K)",
            UseMnemonic = true,
            Margin = new Padding(0, 4, 0, 8)
        };
        ConfirmCheckBox.CheckedChanged += (_, _) => Shell.NextButton.Enabled = ConfirmCheckBox.Checked;
        root.Controls.Add(ConfirmCheckBox);

        SwapBody(root);
        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private async Task ExecuteOfflineBackupAsync()
    {
        if (_selectedInstallation is null || string.IsNullOrWhiteSpace(_targetDirectoryPath) || _isBusy)
        {
            return;
        }

        _isBusy = true;
        _activeCts = new CancellationTokenSource();
        CurrentStep = OfflineBackupWizardStep.Executing;
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "取消备份(&C)";

        var prog = new OperationProgressControl { Dock = DockStyle.Top };
        prog.UpdateProgress("正在检查系统关机与分区健康状态…", 2, null, _workspace.Journal.Location is null);
        var col = CreateScrollColumn();
        col.Controls.Add(prog);
        SwapBody(col);

        bool sameDisk = IsTargetOnSamePhysicalDisk(_selectedInstallation.DiskNumber, _targetDirectoryPath);
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? byteWritePhaseStartedUtc = null;
        try
        {
            _backupResult = await _toolsBackend.ExecuteOfflineBackupAsync(
                new OfflineBackupRequest
                {
                    BootSource = _workspace.StartupReport.BootSource,
                    SourceDiskNumber = _selectedInstallation.DiskNumber,
                    SourceWindowsPartitionGuid = _selectedInstallation.WindowsPartitionGuid,
                    TargetRootDirectory = _targetDirectoryPath,
                    IncludeSeparateWinReImage = _includeSeparateRecovery,
                    AcknowledgeSamePhysicalDiskRisk = sameDisk,
                    Engine = _selectedInstallation.IsBitLockerEncryptedUnlocked
                        ? Core.Manifest.BackupEngineKind.Wim
                        : _selectedEngine,
                    Compression = _useMaxCompression
                        ? Core.Manifest.WimCompression.Lzx
                        : Core.Manifest.WimCompression.Xpress,
                    JournalFilePath = _workspace.Journal.Location
                },
                new Progress<OnlineBackupProgress>(p =>
                {
                    DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
                    if (byteWritePhaseStartedUtc is null && p.Percent is >= 16)
                    {
                        byteWritePhaseStartedUtc = nowUtc;
                    }

                    TimeSpan totalElapsed = nowUtc - startedUtc;
                    TimeSpan? writePhaseElapsed = byteWritePhaseStartedUtc.HasValue ? nowUtc - byteWritePhaseStartedUtc.Value : null;
                    string timeInfo = FormatOfflineElapsedAndEta(totalElapsed, writePhaseElapsed, p.Percent);
                    prog.UpdateDetailedProgress(
                        RePlanningHelper.SanitizePlainUiText(FormatOfflineBackupStageTitle(p.Stage)),
                        p.Percent,
                        transferMetricsText: string.IsNullOrWhiteSpace(p.CurrentItem) ? null : RePlanningHelper.SanitizePlainUiText(p.CurrentItem),
                        timeEstimateOrElapsed: timeInfo,
                        bannerMode: ProgressBannerMode.DiskWriteDoNotPowerOff,
                        isDegradedJournal: _workspace.Journal.Location is null);
                }),
                _activeCts.Token);

            RenderCompleted();
        }
        catch (SysBackException sex)
        {
            ShowError(sex.Error);
        }
        catch (OperationCanceledException)
        {
            ShowError(new SysBackError { Id = SysBackErrorId.Canceled, Phase = OperationPhase.WriteStarted });
        }
        catch (Exception ex)
        {
            ShowError(new SysBackError { Id = SysBackErrorId.WimFailed, Phase = OperationPhase.WriteStarted, Detail = ex.Message });
        }
        finally
        {
            _isBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void RenderCompleted()
    {
        CurrentStep = OfflineBackupWizardStep.Completed;
        Shell.HeaderTitle = "离线系统备份已完成并通过完整性校验";
        Shell.StepText = "备份已安全保存，随时可用于系统恢复";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回救援首页(&H)";

        var root = CreateScrollColumn();
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            Text = "[✓] 离线系统备份创建完成并通过完整校验",
            Margin = new Padding(0, 0, 0, 8)
        });

        if (_backupResult is not null)
        {
            root.Controls.Add(new Label
            {
                AutoSize = true,
                Text = $"• 保存文件夹：{_backupResult.BackupDirectoryPath}\n" +
                       $"• 备份文件大小：{RePlanningHelper.FormatCapacity(_backupResult.Manifest.PrimaryPayloadSizeBytes)}\n" +
                       $"• 原系统内盘符：{_backupResult.Manifest.Source.WindowsDriveLetter}\n" +
                       "• 完整性状态：已强制落盘并核对通过。",
                Margin = new Padding(0, 0, 0, 8)
            });
        }

        SwapBody(root);
    }

    private static string FormatOfflineBackupStageTitle(BackupWorkflowStage stage) => stage switch
    {
        BackupWorkflowStage.Preflight or BackupWorkflowStage.ScanningEfs => "第 1 步：检查离线系统状态与可用空间",
        BackupWorkflowStage.CapturingWindows => "第 2 步：纯净环境极速打包系统分区",
        BackupWorkflowStage.CapturingEsp or BackupWorkflowStage.CapturingWinRe => "第 3 步：保存启动分区与恢复功能分区",
        BackupWorkflowStage.HashingWim or BackupWorkflowStage.WritingManifest or BackupWorkflowStage.VerifyingPublishedBackup => "第 4 步：完整读取并核对备份文件完整性",
        BackupWorkflowStage.Completed => "离线系统备份已完成",
        _ => "正在执行离线系统备份"
    };

    private static string FormatOfflineElapsedAndEta(TimeSpan totalElapsed, TimeSpan? writePhaseElapsed, int? percent)
    {
        string elapsedStr = totalElapsed.TotalHours >= 1
            ? $"已耗时 {(int)totalElapsed.TotalHours} 小时 {totalElapsed.Minutes:D2} 分 {totalElapsed.Seconds:D2} 秒"
            : totalElapsed.TotalMinutes >= 1
                ? $"已耗时 {(int)totalElapsed.TotalMinutes:D2} 分 {totalElapsed.Seconds:D2} 秒"
                : $"已耗时 {Math.Max(1, (int)totalElapsed.TotalSeconds)} 秒";

        if (percent is int p and > 16 and < 100 && writePhaseElapsed is TimeSpan wp && wp.TotalSeconds >= 5)
        {
            double progressRatio = (p - 15) / 85.0;
            if (progressRatio > 0.03)
            {
                double remainSec = Math.Max(1, (wp.TotalSeconds / progressRatio) - wp.TotalSeconds);
                string etaStr = remainSec < 60
                    ? $"预计剩余约 {(int)Math.Ceiling(remainSec)} 秒"
                    : $"预计剩余约 {(int)Math.Ceiling(remainSec / 60.0)} 分钟";
                return $"{elapsedStr} · {etaStr}";
            }
        }

        return elapsedStr;
    }

    private void ShowError(SysBackError error)
    {
        CurrentStep = OfflineBackupWizardStep.Error;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回救援首页(&H)";

        UserErrorMessage msg = ErrorMessageCatalog.Format(error, OperationKind.BackupOffline, wasWriteStarted: false);
        var errCtrl = new StructuredErrorControl(msg) { Dock = DockStyle.Top };
        errCtrl.CancelOrReturnButton.Click += (_, _) => _onReturn();
        errCtrl.PrimaryActionButton.Click += (_, _) => LoadStep1SelectSourceAndTarget();

        var col = CreateScrollColumn();
        col.Controls.Add(errCtrl);
        SwapBody(col);
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private bool IsTargetOnSamePhysicalDisk(int sourceDiskNumber, string targetPath)
    {
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: true);
        VolumeInfo? vol = FindVolumeForPath(snap, targetPath);
        if (vol is null)
        {
            return false;
        }

        if (_selectedInstallation is not null)
        {
            DiskInfo? liveSourceDisk = snap.Disks.FirstOrDefault(d =>
                d.Partitions.Any(p => p.UniqueGuid == _selectedInstallation.WindowsPartitionGuid));
            if (liveSourceDisk is not null)
            {
                return vol.DiskExtents.Any(e => e.DiskNumber == liveSourceDisk.DiskNumber);
            }
        }

        return vol.DiskExtents.Any(e => e.DiskNumber == sourceDiskNumber);
    }

    private static bool IsPathOnSourceWindowsVolume(
        DeviceSnapshot snap,
        OfflineWindowsInstallationCandidate sourceInstall,
        string path)
    {
        VolumeInfo? targetVol = FindVolumeForPath(snap, path);
        if (targetVol is null || targetVol.DiskExtents.Count != 1)
        {
            return false;
        }

        DiskInfo? hostDisk = snap.Disks.FirstOrDefault(d => d.DiskNumber == targetVol.DiskExtents[0].DiskNumber);
        return hostDisk is not null && IsVolumeMatchingSourcePartition(targetVol, hostDisk, sourceInstall);
    }

    private static bool IsVolumeMatchingSourcePartition(
        VolumeInfo vol,
        DiskInfo hostDisk,
        OfflineWindowsInstallationCandidate sourceInstall)
    {
        PartitionInfo? winPart = hostDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == sourceInstall.WindowsPartitionGuid);
        if (winPart is null || vol.DiskExtents.Count != 1)
        {
            return false;
        }

        VolumeDiskExtent ext = vol.DiskExtents[0];
        return ext.DiskNumber == hostDisk.DiskNumber &&
               (ext.PartitionNumber == winPart.PartitionNumber || ext.OffsetBytes == winPart.OffsetBytes);
    }

    private static VolumeInfo? FindVolumeForPath(DeviceSnapshot snap, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string normalizedPath = path.Trim();
        string? root = Path.GetPathRoot(normalizedPath);
        if (!string.IsNullOrWhiteSpace(root) && root.Length >= 2 && root[1] == ':')
        {
            char dl = char.ToUpperInvariant(root[0]);
            VolumeInfo? byLetter = snap.Volumes.FirstOrDefault(v =>
                (v.DriveLetter.HasValue && char.ToUpperInvariant(v.DriveLetter.Value) == dl) ||
                v.MountPoints.Any(m => m.Length >= 2 && char.ToUpperInvariant(m[0]) == dl && m[1] == ':'));
            if (byLetter is not null)
            {
                return byLetter;
            }
        }

        return snap.Volumes
            .SelectMany(v => v.MountPoints.Select(mp => (Vol: v, Root: mp.EndsWith('\\') ? mp : mp + "\\")))
            .Where(x => !x.Root.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) &&
                        normalizedPath.StartsWith(x.Root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Root.Length)
            .Select(x => x.Vol)
            .FirstOrDefault();
    }

    private static bool DirectoryRootExistsInSnapshot(DeviceSnapshot snap, string path) =>
        FindVolumeForPath(snap, path) is not null;

    private static string? GetPrimaryRoot(VolumeInfo vol)
    {
        if (vol.DriveLetter is char dl)
        {
            return $"{char.ToUpperInvariant(dl)}:\\";
        }

        string? mp = vol.MountPoints.FirstOrDefault(m =>
            !string.IsNullOrWhiteSpace(m) &&
            !m.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) &&
            !m.StartsWith("X:", StringComparison.OrdinalIgnoreCase));
        if (mp is null)
        {
            return null;
        }

        return mp.EndsWith('\\') ? mp : mp + "\\";
    }

    private void HandleCancel()
    {
        if (_isBusy && _activeCts is not null)
        {
            _activeCts.Cancel();
            return;
        }

        _onReturn();
    }

    private void HandleBack()
    {
        if (!_isBusy && CurrentStep == OfflineBackupWizardStep.ConfirmBackup)
        {
            LoadStep1SelectSourceAndTarget(preserveSelectionIfStillPresent: true);
        }
    }

    private void HandleNext()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == OfflineBackupWizardStep.SelectSourceAndDestination)
        {
            RenderStep2Confirm();
        }
        else if (CurrentStep == OfflineBackupWizardStep.ConfirmBackup)
        {
            _ = ExecuteOfflineBackupAsync();
        }
    }

    private static TableLayoutPanel CreateScrollColumn()
    {
        var col = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        col.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return col;
    }

    private Label CreateBannerLabel(string text) => new()
    {
        AutoSize = true,
        BorderStyle = BorderStyle.None,
        BackColor = UiTheme.WarnBannerBack,
        ForeColor = UiTheme.WarnBannerFore,
        Font = new Font(Font, FontStyle.Bold),
        Padding = new Padding(12, 8, 12, 8),
        Margin = new Padding(0, 0, 0, 8),
        Text = text
    };

    private static Button CreateActionButton(string text) =>
        new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(156, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 6),
            Text = text,
        };

    private void SwapBody(Control content)
    {
        Shell.BodyPanel.SuspendLayout();
        Control[] old = Shell.BodyPanel.Controls.Cast<Control>().ToArray();
        Shell.BodyPanel.Controls.Clear();
        Shell.BodyPanel.Controls.Add(content);
        Shell.BodyPanel.ResumeLayout();
        foreach (Control c in old)
        {
            c.Dispose();
        }

        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private sealed record OfflineTargetVolumeCardModel(
        string RootPath,
        string TitleText,
        string BadgeText,
        StatusPillTone BadgeTone,
        string HoverDetailText,
        bool IsSelectable,
        int SortRank);
}
