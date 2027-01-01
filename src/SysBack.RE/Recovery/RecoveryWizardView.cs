using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.RE.Services;
using SysBack.RE.Shell;
using SysBack.UI.Controls;
using SysBack.Windows.Restore;

namespace SysBack.RE.Recovery;

/// <summary>
/// R1–R6 系统恢复向导界面（PLAN.md §1.5、§5.1–§5.7；docs/ux/re-flows-and-wireframes.md；TASKS.md T44）。
/// </summary>
public sealed class RecoveryWizardView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IRecoveryWriteBackend _backend;
    private readonly Action _onReturnHome;
    private readonly Action? _onNavigateBootRepair;
    private readonly List<string> _extraBrowsedDirectories = [];
    private readonly List<BackupSummaryCardControl> _backupCards = [];
    private readonly List<CheckBox> _uninspectedCheckBoxes = [];
    private readonly List<int> _selectableManualDiskNumbers = [];

    private ReBackupDiscoverySnapshot _discovery = new([], []);
    private ReDiscoveredBackupItem? _selectedBackup;
    private RecommendedModeAMatch? _uniqueMatch;
    private bool _useManualMode;
    private int? _selectedTargetDiskNumber;
    private RecoveryModeSelection? _selectedRecoveryMode;
    private Guid? _selectedWinPartitionGuid;
    private Guid? _selectedEspPartitionGuid;

    private IReVerifiedBackupLease? _verifiedLease;
    private DeviceSnapshot? _confirmedSnapshot;
    private int _confirmedHardwareEpoch;
    private OperationPlan? _activePlan;
    private RestoreExecutionResult? _restoreResult;
    private CancellationTokenSource? _activeCts;
    private bool _isBusy;
    private bool _wasWriteStarted;
    private Label? _confirmInvalidatedBanner;

    public RecoveryWizardView(
        IReShellWorkspace workspace,
        IRecoveryWriteBackend backend,
        Action onReturnHome,
        Action? onNavigateBootRepair = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(onReturnHome);

        _workspace = workspace;
        _backend = backend;
        _onReturnHome = onReturnHome;
        _onNavigateBootRepair = onNavigateBootRepair;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryRestore
        };

        Shell.CancelButton.Click += (_, _) => HandleCancel();
        Shell.BackButton.Click += (_, _) => HandleBack();
        Shell.NextButton.Click += (_, _) => HandleNext();

        Controls.Add(Shell);

        LoadStep1SelectBackup();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecoveryWizardStep CurrentStep { get; private set; } = RecoveryWizardStep.SelectBackup;

    public IReadOnlyList<BackupSummaryCardControl> BackupCards => _backupCards;

    public IReadOnlyList<CheckBox> UninspectedPartitionCheckBoxes => _uninspectedCheckBoxes;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecommendationCardControl? ActiveRecommendationCard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public CheckBox? ActiveConfirmCheckBox { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FourDigitConfirmControl? ActiveFourDigitConfirm { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public StructuredErrorControl? ActiveErrorControl { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? SelectedTargetDiskNumber => _selectedTargetDiskNumber;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecoveryModeSelection? SelectedRecoveryMode => _selectedRecoveryMode;

    public IReadOnlyList<int> GetSelectableManualDiskNumbers() => _selectableManualDiskNumbers;

    public void SelectManualTargetAndModeForTest(
        int diskNumber,
        RecoveryModeSelection mode,
        Guid? windowsPartitionGuid = null,
        Guid? espPartitionGuid = null)
    {
        if (CurrentStep != RecoveryWizardStep.SelectTargetAndMode)
        {
            throw new InvalidOperationException("Target and mode can only be selected on Step 2.");
        }

        if (!_selectableManualDiskNumbers.Contains(diskNumber))
        {
            throw new InvalidOperationException($"Disk {diskNumber} is protected and not selectable.");
        }

        ActiveRecommendationCard?.ClearSelection();
        _useManualMode = true;
        _selectedTargetDiskNumber = diskNumber;
        _selectedRecoveryMode = mode;
        _selectedWinPartitionGuid = windowsPartitionGuid;
        _selectedEspPartitionGuid = espPartitionGuid;
        UpdateStep2NextButtonState();
    }

    /// <summary>
    /// 当发生 USB 热插拔、加载驱动或重新扫描时，立即作废当前待执行确认并重新核对设备布局（PLAN.md §5.5 第 4 项、TASKS.md T44）。
    /// </summary>
    public void NotifyHardwareEnvironmentChanged()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == RecoveryWizardStep.FinalConfirm)
        {
            _activePlan = null;
            if (ActiveConfirmCheckBox is not null)
            {
                ActiveConfirmCheckBox.Checked = false;
            }

            ActiveFourDigitConfirm?.RegenerateCode();

            DeviceSnapshot refreshed = _workspace.GetLatestDevices(forceRescan: false);
            if (!TryRebuildActivePlanForCurrentSelection(refreshed, out _))
            {
                LoadStep2SelectTargetAndMode();
                return;
            }

            if (_confirmInvalidatedBanner is not null)
            {
                _confirmInvalidatedBanner.Text = "[!] 检测到存储设备或驱动发生变化，刚才的确认已作废！请重新核对下方写入范围并重新完成确认。";
                _confirmInvalidatedBanner.Visible = true;
            }

            UpdateStep4ConfirmButtonState();
            RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
        }
        else if (CurrentStep == RecoveryWizardStep.SelectBackup)
        {
            LoadStep1SelectBackup();
        }
        else if (CurrentStep == RecoveryWizardStep.SelectTargetAndMode)
        {
            LoadStep2SelectTargetAndMode();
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
            _verifiedLease?.Dispose();
            _verifiedLease = null;
        }

        base.Dispose(disposing);
    }

    private void LoadStep1SelectBackup()
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;
        _activePlan = null;
        _selectedBackup = null;
        ActiveRecommendationCard = null;
        ActiveConfirmCheckBox = null;
        ActiveFourDigitConfirm = null;
        ActiveErrorControl = null;

        CurrentStep = RecoveryWizardStep.SelectBackup;
        Shell.HeaderTitle = UiTerminologyCatalog.ReHomeEntryRestore;
        Shell.StepText = "第 1 / 4 步：选择要恢复的系统备份";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        _discovery = _backend.DiscoverBackups(_extraBrowsedDirectories);
        _backupCards.Clear();

        var root = CreateScrollColumn();

        if (_workspace.Journal.Location is null)
        {
            root.Controls.Add(CreateBannerLabel($"[!] {UiTerminologyCatalog.JournalDegradedBanner}"));
        }

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = _discovery.ValidBackups.Count > 0
                ? "请点选一份要恢复的系统备份："
                : "暂未找到备份。若硬盘已加密或看不到内置硬盘，请先点击下方按钮解锁或加载驱动：",
            Margin = new Padding(0, 0, 0, 8)
        });

        foreach (ReDiscoveredBackupItem item in _discovery.ValidBackups)
        {
            BackupSummaryCardControl card = BuildBackupCard(item);
            card.SelectedChanged += (_, _) =>
            {
                if (!card.IsSelected)
                {
                    return;
                }

                foreach (BackupSummaryCardControl other in _backupCards.Where(c => !ReferenceEquals(c, card)))
                {
                    other.IsSelected = false;
                }

                _selectedBackup = item;
                Shell.NextButton.Enabled = true;
            };

            _backupCards.Add(card);
            root.Controls.Add(card);
        }

        IReadOnlyList<VolumeInfo> lockedVols = _workspace.GetLockedBitLockerVolumes();
        if (lockedVols.Count > 0)
        {
            root.Controls.Add(CreateBannerLabel(
                $"[!] 发现 {lockedVols.Count} 个已加密锁定的分区。若备份或要覆盖的原系统分区已加密，请点击下方“解锁加密分区”。"));
        }

        var toolsRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 0)
        };

        var inlineUnlockHint = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.SafeBannerFore,
            Margin = new Padding(0, 4, 0, 4)
        };

        Button unlockBtn = CreateActionButton("🔑 解锁加密(&U)");
        HoverHelp.Bind(unlockBtn, "输入 48 位 BitLocker 恢复密钥或移动硬盘密码解锁加密分区。", includeChildren: false);
        unlockBtn.Click += (_, _) =>
        {
            IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
            if (locked.Count == 0)
            {
                inlineUnlockHint.Text = "[✓] 当前没有发现处于加密锁定状态的分区，无需解锁。";
                inlineUnlockHint.Visible = true;
                return;
            }

            using var dlg = new VolumeUnlockDialog(_workspace, locked);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
            {
                LoadStep1SelectBackup();
            }
        };

        Button browseBtn = CreateActionButton("📁 浏览目录(&B)");
        HoverHelp.Bind(browseBtn, "打开完整中文文件浏览器，手动指定存放系统备份的文件夹。", includeChildren: false);
        browseBtn.Click += (_, _) =>
        {
            using var dlg = new PeDirectoryAndDriverBrowserDialog(_workspace, "选择存放系统备份的文件夹", selectInfFileMode: false, allowFileManagement: false);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                _extraBrowsedDirectories.Add(dlg.SelectedPath);
                LoadStep1SelectBackup();
            }
        };

        Button drvBtn = CreateActionButton("⚙ 加载驱动(&D)");
        HoverHelp.Bind(drvBtn, "如果看不到电脑内置固态硬盘，可选择硬件厂商的 .inf 驱动文件现场加载。", includeChildren: false);
        drvBtn.Click += (_, _) =>
        {
            using var dlg = new PeDirectoryAndDriverBrowserDialog(_workspace, "选择硬盘控制器驱动文件（.inf）", selectInfFileMode: true, allowFileManagement: false);
            if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            {
                _ = _workspace.LoadDriverAndRescan(dlg.SelectedPath);
                LoadStep1SelectBackup();
            }
        };

        Button rescanBtn = CreateActionButton("↻ 重新扫描(&F)");
        HoverHelp.Bind(rescanBtn, "重新枚举所有已连接的硬盘与可用系统备份。", includeChildren: false);
        rescanBtn.Click += (_, _) => LoadStep1SelectBackup();

        toolsRow.Controls.Add(unlockBtn);
        toolsRow.Controls.Add(browseBtn);
        toolsRow.Controls.Add(drvBtn);
        toolsRow.Controls.Add(rescanBtn);
        root.Controls.Add(toolsRow);
        root.Controls.Add(inlineUnlockHint);

        SwapBody(root);
    }

    private void LoadStep2SelectTargetAndMode()
    {
        if (_selectedBackup is null)
        {
            return;
        }

        _verifiedLease?.Dispose();
        _verifiedLease = null;
        _activePlan = null;
        _uninspectedCheckBoxes.Clear();
        ActiveConfirmCheckBox = null;
        ActiveFourDigitConfirm = null;

        CurrentStep = RecoveryWizardStep.SelectTargetAndMode;
        Shell.StepText = "第 2 / 4 步：选择恢复方式与目标硬盘";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        _useManualMode = false;
        _selectedTargetDiskNumber = null;
        _selectedRecoveryMode = null;
        _selectedWinPartitionGuid = null;
        _selectedEspPartitionGuid = null;
        ActiveRecommendationCard = null;
        _selectableManualDiskNumbers.Clear();

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        _uniqueMatch = OperationPlanBuilder.TryFindUniqueRecommendedModeAMatch(
            snap,
            _selectedBackup.Manifest,
            _workspace.StartupReport.BootSource);

        var root = CreateScrollColumn();
        TableLayoutPanel manualPanel = BuildManualSelectionPanel(snap);

        if (_uniqueMatch is not null)
        {
            DiskInfo matchedDisk = snap.Disks.First(d => d.DiskNumber == _uniqueMatch.TargetDiskNumber);
            var recCard = new RecommendationCardControl
            {
                Dock = DockStyle.Top,
                PlanTitle = $"[推荐方案] {UiTerminologyCatalog.ModeADisplayName}",
                MatchExplanation = $"已识别到备份原来的硬盘（{RePlanningHelper.DescribeDiskPlainTitle(matchedDisk)}）",
                ImpactSummary = "• 会重装：原 Windows 系统分区（并更新启动分区）\n• 会保留：同盘其他个人资料分区原封不动"
            };

            var manualRadio = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Font = new Font(Font, FontStyle.Bold),
                Text = "手动改选其他恢复方式，或恢复到另一块新硬盘(&M)",
                UseMnemonic = true,
                Margin = new Padding(0, 4, 0, 8)
            };

            manualPanel.Visible = false;

            recCard.SelectionChanged += (_, _) =>
            {
                if (recCard.IsSelected)
                {
                    _useManualMode = false;
                    manualRadio.Checked = false;
                    manualPanel.Visible = false;
                    _selectedTargetDiskNumber = _uniqueMatch.TargetDiskNumber;
                    _selectedRecoveryMode = RecoveryModeSelection.ModeAOnlyWindows;
                    _selectedWinPartitionGuid = _uniqueMatch.WindowsPartitionGuid;
                    _selectedEspPartitionGuid = _uniqueMatch.EspPartitionGuid;
                    UpdateStep2NextButtonState();
                }
            };

            manualRadio.CheckedChanged += (_, _) =>
            {
                if (manualRadio.Checked)
                {
                    _useManualMode = true;
                    recCard.ClearSelection();
                    _selectedTargetDiskNumber = null;
                    _selectedRecoveryMode = null;
                    _selectedWinPartitionGuid = null;
                    _selectedEspPartitionGuid = null;
                    manualPanel.Visible = true;
                    UpdateStep2NextButtonState();
                }
            };

            ActiveRecommendationCard = recCard;
            root.Controls.Add(recCard);
            root.Controls.Add(manualRadio);
        }
        else
        {
            _useManualMode = true;
            manualPanel.Visible = true;
        }

        root.Controls.Add(manualPanel);
        SwapBody(root);
    }

    private TableLayoutPanel BuildManualSelectionPanel(DeviceSnapshot snap)
    {
        var panel = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            ColumnCount = 1,
            Padding = new Padding(16, 12, 16, 12)
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "1. 恢复到哪块硬盘（救援盘与备份硬盘已自动保护）：",
            Margin = new Padding(0, 0, 0, 6)
        });

        var partitionSubPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Visible = false,
            Margin = new Padding(12, 6, 0, 4)
        };
        partitionSubPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var diskGroupPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            Margin = Padding.Empty
        };
        diskGroupPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        foreach (DiskInfo disk in snap.Disks.OrderBy(d => d.DiskNumber))
        {
            bool isProtected = RePlanningHelper.IsDiskProtectedFromSelection(
                snap,
                disk,
                _workspace.StartupReport.BootSource,
                _discovery.AllDetectedLocations,
                mode: null,
                out string reason);

            if (isProtected)
            {
                diskGroupPanel.Controls.Add(new Label
                {
                    AutoSize = true,
                    ForeColor = SystemColors.GrayText,
                    Text = $"[已保护，不可选] {RePlanningHelper.DescribeDiskPlainTitle(disk)}（{reason}）",
                    Margin = new Padding(0, 2, 0, 4)
                });
                continue;
            }

            _selectableManualDiskNumbers.Add(disk.DiskNumber);
            var diskRadio = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = RePlanningHelper.DescribeDiskPlainTitle(disk),
                Margin = new Padding(0, 2, 0, 4)
            };
            diskRadio.CheckedChanged += (_, _) =>
            {
                if (diskRadio.Checked)
                {
                    _selectedTargetDiskNumber = disk.DiskNumber;
                    _selectedWinPartitionGuid = null;
                    _selectedEspPartitionGuid = null;
                    RebuildManualModeAPartitions(snap, partitionSubPanel);
                    UpdateStep2NextButtonState();
                }
            };
            diskGroupPanel.Controls.Add(diskRadio);
        }

        panel.Controls.Add(diskGroupPanel);

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "2. 选择恢复方式：",
            Margin = new Padding(0, 8, 0, 6)
        });

        var modeGroupPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1,
            Margin = Padding.Empty
        };
        modeGroupPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var modeARadio = new RadioButton
        {
            AutoSize = true,
            Checked = false,
            Text = $"{UiTerminologyCatalog.ModeADisplayName} —— 只重装系统分区，保留其他资料分区",
            Margin = new Padding(0, 2, 0, 4)
        };

        var modeBRadio = new RadioButton
        {
            AutoSize = true,
            Checked = false,
            ForeColor = UiTheme.DangerBannerFore,
            Text = $"{UiTerminologyCatalog.ModeBDisplayName} —— 永久删除目标盘上的全部分区与所有文件",
            Margin = new Padding(0, 2, 0, 4)
        };

        modeARadio.CheckedChanged += (_, _) =>
        {
            if (modeARadio.Checked)
            {
                _selectedRecoveryMode = RecoveryModeSelection.ModeAOnlyWindows;
                RebuildManualModeAPartitions(snap, partitionSubPanel);
                UpdateStep2NextButtonState();
            }
        };

        modeBRadio.CheckedChanged += (_, _) =>
        {
            if (modeBRadio.Checked)
            {
                _selectedRecoveryMode = RecoveryModeSelection.ModeBWholeDisk;
                partitionSubPanel.Visible = false;
                UpdateStep2NextButtonState();
            }
        };

        modeGroupPanel.Controls.Add(modeARadio);
        modeGroupPanel.Controls.Add(modeBRadio);
        panel.Controls.Add(modeGroupPanel);
        panel.Controls.Add(partitionSubPanel);
        return panel;
    }

    private void RebuildManualModeAPartitions(DeviceSnapshot snap, TableLayoutPanel host)
    {
        host.Controls.Clear();
        _selectedWinPartitionGuid = null;
        _selectedEspPartitionGuid = null;

        if (_selectedRecoveryMode != RecoveryModeSelection.ModeAOnlyWindows || _selectedTargetDiskNumber is not int diskNum)
        {
            host.Visible = false;
            return;
        }

        DiskInfo? disk = snap.Disks.FirstOrDefault(d => d.DiskNumber == diskNum);
        if (disk is null)
        {
            host.Visible = false;
            return;
        }

        host.Visible = true;
        List<PartitionInfo> winCandidates = disk.Partitions
            .Where(p => p.TypeGuid == LayoutConstants.GptBasicDataTypeGuid && p.UniqueGuid.HasValue)
            .ToList();
        List<PartitionInfo> espCandidates = disk.Partitions
            .Where(p => p.TypeGuid == LayoutConstants.GptEspTypeGuid && p.UniqueGuid.HasValue)
            .ToList();

        if (disk.PartitionStyle != PartitionStyle.Gpt || winCandidates.Count == 0 || espCandidates.Count == 0)
        {
            host.Controls.Add(CreateBannerLabel(
                "[!] 当前这块硬盘上未找到现成的系统分区或启动分区（原分区可能已被删除或分区表已清空），无法只覆盖单个分区；请改选上方的“清空整块硬盘并恢复”以自动重建标准系统分区。"));
            return;
        }

        host.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "请明确指定要覆盖的 Windows 系统分区与对应的启动分区（均不默认勾选）：",
            Margin = new Padding(0, 0, 0, 4)
        });

        var winGroup = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown };
        foreach (PartitionInfo wp in winCandidates)
        {
            VolumeInfo? vol = RePlanningHelper.FindSingleExtentVolume(snap, diskNum, wp);
            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = $"目标系统分区：{RePlanningHelper.DescribePartitionPlainTitle(wp, vol)}（{RePlanningHelper.FormatCapacity(wp.LengthBytes)}）"
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked)
                {
                    _selectedWinPartitionGuid = wp.UniqueGuid;
                    UpdateStep2NextButtonState();
                }
            };
            winGroup.Controls.Add(rb);
        }

        host.Controls.Add(winGroup);

        var espGroup = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown };
        foreach (PartitionInfo ep in espCandidates)
        {
            VolumeInfo? vol = RePlanningHelper.FindSingleExtentVolume(snap, diskNum, ep);
            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = $"对应启动分区：{RePlanningHelper.DescribePartitionPlainTitle(ep, vol)}（{RePlanningHelper.FormatCapacity(ep.LengthBytes)}）"
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked)
                {
                    _selectedEspPartitionGuid = ep.UniqueGuid;
                    UpdateStep2NextButtonState();
                }
            };
            espGroup.Controls.Add(rb);
        }

        host.Controls.Add(espGroup);
    }

    private void UpdateStep2NextButtonState()
    {
        if (ActiveRecommendationCard is { IsSelected: true })
        {
            Shell.NextButton.Enabled = true;
            return;
        }

        if (!_useManualMode || _selectedTargetDiskNumber is null || _selectedRecoveryMode is null)
        {
            Shell.NextButton.Enabled = false;
            return;
        }

        if (_selectedRecoveryMode == RecoveryModeSelection.ModeAOnlyWindows)
        {
            Shell.NextButton.Enabled = _selectedWinPartitionGuid.HasValue && _selectedEspPartitionGuid.HasValue;
        }
        else
        {
            Shell.NextButton.Enabled = true;
        }
    }

    private async Task VerifyBackupAndRenderStep3Async()
    {
        if (_selectedBackup is null || _isBusy)
        {
            return;
        }

        _isBusy = true;
        Shell.LockNavigationDuringWrite();

        var progressCtrl = new OperationProgressControl { Dock = DockStyle.Top };
        progressCtrl.UpdateProgress(
            "正在以防替换只读方式锁定并完整校验系统备份文件（尚未改动任何硬盘）…",
            0,
            null,
            isDegradedJournal: _workspace.Journal.Location is null);

        var progCol = CreateScrollColumn();
        progCol.Controls.Add(progressCtrl);
        SwapBody(progCol);

        try
        {
            _verifiedLease?.Dispose();
            _verifiedLease = await _backend.VerifyBackupFullAsync(
                _selectedBackup,
                new Progress<int>(p => progressCtrl.UpdateProgress("正在顺序完整读取并核对系统备份文件…", p, null, _workspace.Journal.Location is null)));

            RenderStep3PreviewAndGate();
        }
        catch (SysBackException sex)
        {
            ShowErrorPage(sex.Error, OperationKind.RestoreModeA, wasWriteStarted: false);
        }
        catch (Exception ex)
        {
            ShowErrorPage(
                new SysBackError { Id = SysBackErrorId.BackupInvalid, Phase = OperationPhase.Verified, Detail = ex.Message },
                OperationKind.RestoreModeA,
                wasWriteStarted: false);
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void RenderStep3PreviewAndGate()
    {
        if (_verifiedLease is null || _selectedTargetDiskNumber is not int diskNum || _selectedRecoveryMode is not RecoveryModeSelection mode)
        {
            return;
        }

        CurrentStep = RecoveryWizardStep.VerifyAndPreview;
        Shell.StepText = "第 3 步（共 4 步）：备份完整性校验已通过 · 预览目标硬盘写入范围";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步：进入最终确认(&N)";
        Shell.NextButton.Enabled = false;
        _uninspectedCheckBoxes.Clear();
        _activePlan = null;

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        DiskInfo? targetDisk = snap.Disks.FirstOrDefault(d => d.DiskNumber == diskNum);
        if (targetDisk is null)
        {
            ShowErrorPage(
                new SysBackError { Id = SysBackErrorId.DeviceIdentityChanged, Phase = OperationPhase.Verified, Detail = "Target disk disappeared." },
                OperationKind.RestoreModeA,
                wasWriteStarted: false);
            return;
        }

        var root = CreateScrollColumn();
        root.Controls.Add(CreateBannerLabel("[✓] 系统备份文件已完整读取并通过完整性核对（文件句柄已锁定保护，防止中途替换）。"));

        IReadOnlyList<DiskBarSegmentViewModel> segments = mode == RecoveryModeSelection.ModeAOnlyWindows && _selectedWinPartitionGuid.HasValue
            ? RePlanningHelper.BuildModeAImpactSegments(snap, targetDisk, _selectedWinPartitionGuid.Value, _selectedEspPartitionGuid)
            : RePlanningHelper.BuildModeBImpactSegments(snap, targetDisk);

        var bar = new DiskLayoutBarControl { Dock = DockStyle.Top };
        bar.SetDiskLayout(RePlanningHelper.DescribeDiskPlainTitle(targetDisk), segments);
        root.Controls.Add(bar);

        if (mode == RecoveryModeSelection.ModeAOnlyWindows)
        {
            if (!TryRebuildActivePlanForCurrentSelection(snap, out SysBackError? planErr))
            {
                // PLAN.md §5.1 & T44: When Mode A target is locked/unreadable, stop and prompt unlock or manual switch to Mode B — NEVER auto-switch!
                string guidance = planErr?.Id == SysBackErrorId.RepartitionRequired
                    ? $"[!] 无法读取要覆盖的目标系统分区或启动分区。程序不会自动切换模式；请点击“上一步”返回先输入恢复密钥解锁加密分区，或在确认备份好资料后手动改选“{UiTerminologyCatalog.ModeBDisplayName}”。"
                    : $"[!] 当前无法在此位置执行只恢复 Windows：{ErrorMessageCatalog.Format(planErr!, OperationKind.RestoreModeA, false).WhatHappened}";

                root.Controls.Add(CreateBannerLabel(guidance));

                Button quickUnlockBtn = CreateActionButton("现在解锁加密分区(&U)...");
                quickUnlockBtn.Click += (_, _) =>
                {
                    IReadOnlyList<VolumeInfo> locked = _workspace.GetLockedBitLockerVolumes();
                    if (locked.Count > 0)
                    {
                        using var dlg = new VolumeUnlockDialog(_workspace, locked);
                        if (dlg.ShowDialog(FindForm()) == DialogResult.OK && dlg.AnyVolumeUnlocked)
                        {
                            RenderStep3PreviewAndGate();
                        }
                    }
                };
                root.Controls.Add(quickUnlockBtn);
                Shell.NextButton.Enabled = false;
            }
            else
            {
                root.Controls.Add(new Label
                {
                    AutoSize = true,
                    Text = "• 写入范围核对通过：仅格式化并覆盖所选的 Windows 系统分区、更新对应的启动分区；同盘其他分区保持不变（即使存在未识别分区也不会触碰）。",
                    Margin = new Padding(0, 8, 0, 6)
                });
                Shell.NextButton.Enabled = true;
            }
        }
        else
        {
            // Mode B: First check non-bypassable §5.1 protections (e.g., backup on target disk, boot disk, dynamic, read-only)
            IReadOnlyList<(PartitionInfo Partition, VolumeInfo? Volume, ByteRange Range)> uninspected =
                RePlanningHelper.FindUninspectedNonMsrPartitions(snap, targetDisk);

            // Probe plan assuming all uninspected ranges acknowledged so any non-bypassable §5.1 conflict fails immediately!
            PlanningEvaluationResult<OperationPlan> probeWithAllAck = BuildModeBPlanWithAcks(
                snap,
                targetDisk.DiskNumber,
                uninspected.Select(u => u.Range).ToArray());

            if (!probeWithAllAck.IsSuccess)
            {
                ShowErrorPage(probeWithAllAck.Error!, OperationKind.RestoreModeB, wasWriteStarted: false);
                return;
            }

            if (uninspected.Count > 0)
            {
                root.Controls.Add(CreateBannerLabel(
                    $"[!] 目标硬盘上有 {uninspected.Count} 个无法解锁或无法识别格式的分区。程序无法查看其中是否存有个人文件；您必须逐个勾选确认永久删除，才能进入下一步："));

                foreach ((PartitionInfo part, _, ByteRange range) in uninspected)
                {
                    var cb = new CheckBox
                    {
                        AutoSize = true,
                        Checked = false,
                        Tag = range,
                        Text = $"分区 #{part.PartitionNumber}（{RePlanningHelper.FormatCapacity(part.LengthBytes)}）：无法查看其中内容，可能存有个人文件或备份，我确认继续将永久删除该分区",
                        Margin = new Padding(0, 4, 0, 6)
                    };
                    cb.CheckedChanged += (_, _) => ReevaluateModeBPerPartitionChecks(snap);
                    _uninspectedCheckBoxes.Add(cb);
                    root.Controls.Add(cb);
                }

                Shell.NextButton.Enabled = false;
            }
            else
            {
                _confirmedSnapshot = snap;
                _confirmedHardwareEpoch = _workspace.HardwareEpoch;
                _activePlan = probeWithAllAck.Value!;
                Shell.NextButton.Enabled = true;
            }
        }

        SwapBody(root);
    }

    private void ReevaluateModeBPerPartitionChecks(DeviceSnapshot snap)
    {
        if (_selectedTargetDiskNumber is not int diskNum)
        {
            return;
        }

        if (_uninspectedCheckBoxes.Any(c => !c.Checked))
        {
            _activePlan = null;
            Shell.NextButton.Enabled = false;
            return;
        }

        ByteRange[] ackRanges = _uninspectedCheckBoxes
            .Where(c => c.Checked && c.Tag is ByteRange)
            .Select(c => (ByteRange)c.Tag!)
            .ToArray();

        PlanningEvaluationResult<OperationPlan> res = BuildModeBPlanWithAcks(snap, diskNum, ackRanges);
        if (res.IsSuccess)
        {
            _confirmedSnapshot = snap;
            _confirmedHardwareEpoch = _workspace.HardwareEpoch;
            _activePlan = res.Value!;
            Shell.NextButton.Enabled = true;
        }
        else
        {
            _activePlan = null;
            Shell.NextButton.Enabled = false;
        }
    }

    private bool TryRebuildActivePlanForCurrentSelection(DeviceSnapshot snap, out SysBackError? error)
    {
        error = null;
        if (_verifiedLease is null || _selectedTargetDiskNumber is not int diskNum || _selectedRecoveryMode is not RecoveryModeSelection mode)
        {
            return false;
        }

        DiskInfo? targetDisk = snap.Disks.FirstOrDefault(d => d.DiskNumber == diskNum);
        if (targetDisk is null)
        {
            error = new SysBackError { Id = SysBackErrorId.DeviceIdentityChanged, Phase = OperationPhase.Verified, Detail = "Target disk missing." };
            return false;
        }

        if (mode == RecoveryModeSelection.ModeAOnlyWindows)
        {
            if (!_selectedWinPartitionGuid.HasValue || !_selectedEspPartitionGuid.HasValue)
            {
                error = new SysBackError { Id = SysBackErrorId.RepartitionRequired, Phase = OperationPhase.Verified, Detail = "Missing partition selection." };
                return false;
            }

            PartitionInfo? winPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == _selectedWinPartitionGuid.Value);
            PartitionInfo? espPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == _selectedEspPartitionGuid.Value);
            VolumeInfo? espVol = espPart is null ? null : RePlanningHelper.FindSingleExtentVolume(snap, diskNum, espPart);

            ReusedEspRequest? reusedEsp = (espPart is not null && espVol is not null)
                ? _backend.InspectExistingEspForReuse(diskNum, espPart, espVol)
                : null;

            var winRange = winPart is not null ? new ByteRange(winPart.OffsetBytes, winPart.LengthBytes) : new ByteRange(0, 1);
            var espRange = espPart is not null ? new ByteRange(espPart.OffsetBytes, espPart.LengthBytes) : new ByteRange(0, 1);
            ReAuxiliaryWorkspaceInfo? aux = _backend.ResolveOutOfScopeAuxiliaryWorkspace(snap, diskNum, winRange, espRange);

            if (aux is null)
            {
                error = new SysBackError { Id = SysBackErrorId.SourceConflict, Phase = OperationPhase.Verified, Detail = "No out-of-scope workspace volume." };
                return false;
            }

            SourcePartition? srcWinMeta = _verifiedLease.Manifest.Source.Partitions
                .FirstOrDefault(p => p.Role == SourcePartitionRole.Windows);
            bool matchesOriginalWinPart = winPart is not null &&
                srcWinMeta is not null &&
                winPart.UniqueGuid == srcWinMeta.UniqueGuid &&
                winPart.OffsetBytes == srcWinMeta.OffsetBytes &&
                winPart.LengthBytes == srcWinMeta.LengthBytes;

            PlanningEvaluationResult<OperationPlan> res = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
            {
                Snapshot = snap,
                BootSource = _workspace.StartupReport.BootSource,
                ActiveBackupLocation = _verifiedLease.ActiveLocation,
                AllDetectedBackups = _discovery.AllDetectedLocations,
                TargetDiskNumber = diskNum,
                TargetWindowsPartitionGuid = _selectedWinPartitionGuid.Value,
                TargetEspPartitionGuid = _selectedEspPartitionGuid.Value,
                ReusedEspRequest = reusedEsp,
                WindowsBudget = RePlanningHelper.BuildWindowsSpaceBudget(_verifiedLease.Manifest),
                BackupEngine = _verifiedLease.Manifest.Engine,
                RequiredLogicalSectorSize = _verifiedLease.Manifest.Engine == BackupEngineKind.Block
                    ? _verifiedLease.Manifest.Source.LogicalSectorSize
                    : null,
                RequiredMinimumWindowsPartitionBytes = _verifiedLease.Manifest.BlockImage?.SourcePartitionLengthBytes,
                TargetMatchesSourceWindowsPartitionIdentity = matchesOriginalWinPart,
                EspArchiveDestinationDiskNumber = aux.DiskNumber,
                EspArchiveDestinationRange = aux.VolumeRange
            });

            if (!res.IsSuccess)
            {
                error = res.Error;
                return false;
            }

            _confirmedSnapshot = snap;
            _confirmedHardwareEpoch = _workspace.HardwareEpoch;
            _activePlan = res.Value!;
            return true;
        }
        else
        {
            ByteRange[] ackRanges = _uninspectedCheckBoxes
                .Where(c => c.Checked && c.Tag is ByteRange)
                .Select(c => (ByteRange)c.Tag!)
                .ToArray();

            PlanningEvaluationResult<OperationPlan> res = BuildModeBPlanWithAcks(snap, diskNum, ackRanges);
            if (!res.IsSuccess)
            {
                error = res.Error;
                return false;
            }

            _confirmedSnapshot = snap;
            _confirmedHardwareEpoch = _workspace.HardwareEpoch;
            _activePlan = res.Value!;
            return true;
        }
    }

    private PlanningEvaluationResult<OperationPlan> BuildModeBPlanWithAcks(
        DeviceSnapshot snap,
        int diskNum,
        IReadOnlyList<ByteRange> ackRanges) =>
        OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
        {
            Snapshot = snap,
            BootSource = _workspace.StartupReport.BootSource,
            ActiveBackupLocation = _verifiedLease!.ActiveLocation,
            AllDetectedBackups = _discovery.AllDetectedLocations,
            TargetDiskNumber = diskNum,
            WindowsBudget = RePlanningHelper.BuildWindowsSpaceBudget(_verifiedLease.Manifest),
            BackupEngine = _verifiedLease.Manifest.Engine,
            RequiredLogicalSectorSize = _verifiedLease.Manifest.Engine == BackupEngineKind.Block
                ? _verifiedLease.Manifest.Source.LogicalSectorSize
                : null,
            RequiredMinimumWindowsPartitionBytes = _verifiedLease.Manifest.BlockImage?.SourcePartitionLengthBytes,
            WinReContentSizeBytes = RePlanningHelper.ResolveWinReContentSizeBytes(_verifiedLease.Manifest),
            AcknowledgedUninspectedPartitionRanges = ackRanges
        });

    private void RenderStep4FinalConfirm()
    {
        if (_verifiedLease is null || _activePlan is null || _confirmedSnapshot is null || _selectedTargetDiskNumber is not int diskNum)
        {
            return;
        }

        CurrentStep = RecoveryWizardStep.FinalConfirm;
        bool isModeB = _selectedRecoveryMode == RecoveryModeSelection.ModeBWholeDisk;
        Shell.StepText = isModeB
            ? "第 4 步（共 4 步）：最后确认清空整块硬盘（高危操作 · 默认焦点在“取消”）"
            : "第 4 步（共 4 步）：最后确认写入范围（默认焦点在“取消”）";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = isModeB ? "清空整盘并开始恢复(&S)" : "开始恢复系统(&S)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        DiskInfo targetDisk = _confirmedSnapshot.Disks.First(d => d.DiskNumber == diskNum);
        string diskTitle = RePlanningHelper.DescribeDiskPlainTitle(targetDisk);

        var root = CreateScrollColumn();

        _confirmInvalidatedBanner = CreateBannerLabel(string.Empty);
        _confirmInvalidatedBanner.Visible = false;
        root.Controls.Add(_confirmInvalidatedBanner);

        if (isModeB)
        {
            root.Controls.Add(CreateBannerLabel(
                "[!] 高危警告：目标硬盘上的所有分区（包括其他资料分区、其他系统及厂商工具）都将被永久清空！系统备份不包含独立资料盘的数据。"));
        }

        IReadOnlyList<DiskBarSegmentViewModel> segments = !isModeB && _selectedWinPartitionGuid.HasValue
            ? RePlanningHelper.BuildModeAImpactSegments(_confirmedSnapshot, targetDisk, _selectedWinPartitionGuid.Value, _selectedEspPartitionGuid)
            : RePlanningHelper.BuildModeBImpactSegments(_confirmedSnapshot, targetDisk);

        var bar = new DiskLayoutBarControl { Dock = DockStyle.Top };
        bar.SetDiskLayout(diskTitle, segments);
        root.Controls.Add(bar);

        string impactDetails = string.Join(
            "\n",
            segments.Select(s => $"• {s.Title}（{s.CapacityText}）：{DiskLayoutBarControl.GetVisualBadgeDescriptor(s.Impact).ChineseStatusLabel}"));
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "逐项核对分区变化：\n" + impactDetails,
            Margin = new Padding(0, 8, 0, 8)
        });

        ActiveConfirmCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = new Font(Font, FontStyle.Bold),
            Text = isModeB ? UiTerminologyCatalog.ModeBConfirmCheckboxText : UiTerminologyCatalog.ModeAConfirmCheckboxText,
            UseMnemonic = true,
            Margin = new Padding(0, 6, 0, 8)
        };
        ActiveConfirmCheckBox.CheckedChanged += (_, _) => UpdateStep4ConfirmButtonState();
        root.Controls.Add(ActiveConfirmCheckBox);

        if (isModeB)
        {
            ActiveFourDigitConfirm = new FourDigitConfirmControl(diskTitle)
            {
                Dock = DockStyle.Top,
                Margin = new Padding(0, 4, 0, 8)
            };
            ActiveFourDigitConfirm.MatchStateChanged += (_, _) => UpdateStep4ConfirmButtonState();
            root.Controls.Add(ActiveFourDigitConfirm);
        }
        else
        {
            ActiveFourDigitConfirm = null;
        }

        SwapBody(root);
        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private void UpdateStep4ConfirmButtonState()
    {
        bool checkOk = ActiveConfirmCheckBox is { Checked: true };
        bool codeOk = ActiveFourDigitConfirm is null || ActiveFourDigitConfirm.IsCodeMatched;
        Shell.NextButton.Enabled = _activePlan is not null && checkOk && codeOk;
    }

    private async Task ExecuteRestoreAndShowResultAsync()
    {
        if (_verifiedLease is null || _activePlan is null || _confirmedSnapshot is null || _isBusy)
        {
            return;
        }

        // Re-check for hot-plug or rescan before creating confirmation
        DeviceSnapshot liveSnap = _workspace.GetLatestDevices(forceRescan: false);
        if (_workspace.HardwareEpoch != _confirmedHardwareEpoch || liveSnap.EnumerationId != _confirmedSnapshot.EnumerationId)
        {
            NotifyHardwareEnvironmentChanged();
            return;
        }

        Confirmation confirmation;
        try
        {
            confirmation = ConfirmationManager.CreateConfirmation(
                _activePlan,
                _confirmedSnapshot,
                new ConfirmedSourceIdentity.Backup(_verifiedLease.BackupIdentity));
        }
        catch (SysBackException sex)
        {
            ShowErrorPage(sex.Error, _activePlan.Kind, wasWriteStarted: false);
            return;
        }

        _isBusy = true;
        _wasWriteStarted = false;
        _activeCts = new CancellationTokenSource();

        CurrentStep = RecoveryWizardStep.Executing;
        Shell.StepText = "正在写入并恢复系统（写盘期间已锁定上一步，请勿断电或拔盘）";
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "取消恢复(&C)";

        var progressCtrl = new OperationProgressControl { Dock = DockStyle.Top };
        progressCtrl.UpdateProgress(
            "正在写入前复核设备身份与备份句柄…",
            2,
            null,
            isDegradedJournal: _workspace.Journal.Location is null);

        var progCol = CreateScrollColumn();
        progCol.Controls.Add(progressCtrl);
        SwapBody(progCol);

        OperationKind planKind = _activePlan.Kind;
        try
        {
            _restoreResult = await _backend.ExecuteConfirmedRestoreAsync(
                _verifiedLease,
                _activePlan,
                confirmation,
                _confirmedSnapshot,
                new Progress<RestoreProgress>(p =>
                {
                    if (p.Phase >= OperationPhase.WriteStarted)
                    {
                        _wasWriteStarted = true;
                    }

                    progressCtrl.UpdateProgress(
                        RePlanningHelper.SanitizePlainUiText(p.StageText),
                        p.Percent,
                        null,
                        isDegradedJournal: _workspace.Journal.Location is null);
                }),
                _activeCts.Token);

            RenderStep6Completed();
        }
        catch (RestoreExecutionException rex)
        {
            ShowErrorPage(
                rex.Error,
                planKind,
                wasWriteStarted: rex.ModifiedScopeDescriptions.Count > 0 || rex.InterruptedPhase >= OperationPhase.WriteStarted,
                affectedRangeText: string.Join("；", rex.ModifiedScopeDescriptions));
        }
        catch (SysBackException sex)
        {
            ShowErrorPage(sex.Error, planKind, wasWriteStarted: _wasWriteStarted);
        }
        catch (OperationCanceledException)
        {
            ShowErrorPage(
                new SysBackError { Id = SysBackErrorId.Canceled, Phase = _wasWriteStarted ? OperationPhase.WriteStarted : OperationPhase.Confirmed },
                planKind,
                wasWriteStarted: _wasWriteStarted);
        }
        catch (Exception ex)
        {
            ShowErrorPage(
                new SysBackError { Id = SysBackErrorId.WimFailed, Phase = OperationPhase.WriteStarted, Detail = ex.Message },
                planKind,
                wasWriteStarted: _wasWriteStarted);
        }
        finally
        {
            _isBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void RenderStep6Completed()
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;

        CurrentStep = RecoveryWizardStep.Completed;
        Shell.HeaderTitle = UiTerminologyCatalog.RestoreWriteCompletedPendingFirstBootTitle;
        Shell.StepText = "需拔下救援介质与备份移动硬盘并冷启动正常登录，才算系统恢复彻底完成";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回救援首页(&H)";

        var root = CreateScrollColumn();

        var heroCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 12,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.SafeBannerBorder,
            LeftAccentColor = UiTheme.EmeraldAccent,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 2,
            RowCount = 1
        };
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        heroCard.Controls.Add(new FeatureIconBadge(FeatureIconKind.CheckCircle, size: 42) { Margin = new Padding(0, 0, 12, 0) }, 0, 0);
        heroCard.Controls.Add(new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Font = new Font(Font.FontFamily, Font.Size * 1.18f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = $"[✓] {UiTerminologyCatalog.RestoreWriteCompletedPendingFirstBootTitle}"
        }, 1, 0);
        root.Controls.Add(heroCard);

        // 3 张横向视觉引导图标卡片（对照设计稿 17-re-restore-step6-done.jpg），详细说明放悬停
        var stepsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 10)
        };
        stepsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        stepsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        stepsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));

        stepsGrid.Controls.Add(CreateStepGuideCard(
            FeatureIconKind.PowerOff,
            "1. 关机或重启",
            StatusPillTone.Neutral,
            "点击下方“关闭电脑”或“重启电脑”安全退出救援环境。",
            new Padding(0, 0, 8, 0)), 0, 0);

        stepsGrid.Controls.Add(CreateStepGuideCard(
            FeatureIconKind.UsbDrive,
            "2. 拔下 U 盘与备份盘",
            StatusPillTone.Warning,
            "请拔下当前救援 U 盘和外置备份移动硬盘（换新盘时断开旧系统盘），仅从新恢复的硬盘独立冷启动。",
            new Padding(4, 0, 4, 0)), 1, 0);

        stepsGrid.Controls.Add(CreateStepGuideCard(
            FeatureIconKind.ShieldCheck,
            "3. 独立开机并自检",
            StatusPillTone.Safe,
            "正常登录桌面后，双击“SysBack 恢复后检查”核对 C 盘盘符、Windows 自带的恢复功能与硬盘加密状态。",
            new Padding(8, 0, 0, 0)), 2, 0);

        root.Controls.Add(stepsGrid);

        if (_restoreResult is not null)
        {
            string winReNotice = RePlanningHelper.SanitizePlainUiText(_restoreResult.WinReResult.UserNotice);
            if (!string.IsNullOrWhiteSpace(winReNotice))
            {
                root.Controls.Add(new StatusPillControl(
                    $"• {UiTerminologyCatalog.PartitionWinReDisplayName}状态（悬停查看）",
                    StatusPillTone.Brand,
                    winReNotice)
                {
                    Margin = new Padding(0, 0, 0, 8)
                });
            }

            if (!_restoreResult.PostRestoreDeployed || !string.IsNullOrWhiteSpace(_restoreResult.PostRestoreDeploymentWarning))
            {
                string warn = RePlanningHelper.SanitizePlainUiText(
                    _restoreResult.PostRestoreDeploymentWarning ?? "未能在离线状态下自动投放“恢复后检查”桌面入口。");
                var stepsLines = _restoreResult.PostRestoreManualSteps
                    .Select(s => "  - " + RePlanningHelper.SanitizePlainUiText(s));
                string manualBlock = _restoreResult.PostRestoreManualSteps.Count > 0
                    ? "\n手动检查步骤：\n" + string.Join("\n", stepsLines)
                    : string.Empty;

                root.Controls.Add(CreateBannerLabel($"[!] {warn}{manualBlock}"));
            }
        }

        if (_workspace.Journal.Location is null)
        {
            root.Controls.Add(new StatusPillControl("内存日志模式", StatusPillTone.Warning, UiTerminologyCatalog.JournalDegradedBanner)
            {
                Margin = new Padding(0, 0, 0, 8)
            });
        }

        var powerRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 0)
        };

        Button rebootBtn = CreateActionButton("↻ 重启电脑(&R)");
        rebootBtn.Click += (_, _) => _workspace.RequestSystemPowerAction(reboot: true);

        Button shutdownBtn = CreateActionButton("⏻ 关闭电脑(&S)");
        shutdownBtn.Click += (_, _) => _workspace.RequestSystemPowerAction(reboot: false);

        powerRow.Controls.Add(rebootBtn);
        powerRow.Controls.Add(shutdownBtn);
        root.Controls.Add(powerRow);

        SwapBody(root);
        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private void ShowErrorPage(
        SysBackError error,
        OperationKind kind,
        bool wasWriteStarted,
        string? affectedRangeText = null)
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;

        CurrentStep = RecoveryWizardStep.Error;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回救援首页(&H)";

        UserErrorMessage msg = ErrorMessageCatalog.Format(
            error,
            kind,
            wasWriteStarted: wasWriteStarted,
            affectedRangeText: affectedRangeText);

        var errCtrl = new StructuredErrorControl(msg) { Dock = DockStyle.Top };
        errCtrl.CancelOrReturnButton.Click += (_, _) => ReturnHomeCleanly();
        errCtrl.PrimaryActionButton.Click += (_, _) =>
        {
            if (wasWriteStarted &&
                error.Id is SysBackErrorId.DriveLetterFixFailed or SysBackErrorId.BootRepairRequired &&
                _onNavigateBootRepair is not null)
            {
                _verifiedLease?.Dispose();
                _verifiedLease = null;
                _onNavigateBootRepair();
                return;
            }

            LoadStep1SelectBackup();
        };

        ActiveErrorControl = errCtrl;
        var root = CreateScrollColumn();
        root.Controls.Add(errCtrl);
        SwapBody(root);
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private void HandleCancel()
    {
        if (_isBusy && _activeCts is not null)
        {
            _activeCts.Cancel();
            return;
        }

        ReturnHomeCleanly();
    }

    private void HandleBack()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == RecoveryWizardStep.SelectTargetAndMode)
        {
            LoadStep1SelectBackup();
        }
        else if (CurrentStep == RecoveryWizardStep.VerifyAndPreview)
        {
            LoadStep2SelectTargetAndMode();
        }
        else if (CurrentStep == RecoveryWizardStep.FinalConfirm)
        {
            RenderStep3PreviewAndGate();
        }
    }

    private void HandleNext()
    {
        if (_isBusy)
        {
            return;
        }

        switch (CurrentStep)
        {
            case RecoveryWizardStep.SelectBackup:
                LoadStep2SelectTargetAndMode();
                break;

            case RecoveryWizardStep.SelectTargetAndMode:
                _ = VerifyBackupAndRenderStep3Async();
                break;

            case RecoveryWizardStep.VerifyAndPreview:
                RenderStep4FinalConfirm();
                break;

            case RecoveryWizardStep.FinalConfirm:
                _ = ExecuteRestoreAndShowResultAsync();
                break;
        }
    }

    private void ReturnHomeCleanly()
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;
        _onReturnHome();
    }

    private static BackupSummaryCardControl BuildBackupCard(ReDiscoveredBackupItem item)
    {
        string dateText = item.Manifest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string osName = RePlanningHelper.SanitizePlainUiText($"{item.Manifest.Source.WindowsVersion} {item.Manifest.Source.Edition}");
        string sizeText = RePlanningHelper.FormatCapacity(item.Manifest.PrimaryPayloadSizeBytes);
        string diskName = RePlanningHelper.SanitizePlainUiText(item.HostDiskDisplayModel);
        string engineTag = item.Manifest.Engine == BackupEngineKind.Block ? "极速整分区镜像" : "文件级兼容镜像";
        string captureNote = $"{(item.Manifest.Capture.Method == CaptureMethod.Offline ? "救援环境离线备份" : "系统运行中热备份")} · {engineTag}";

        return new BackupSummaryCardControl
        {
            Dock = DockStyle.Top,
            BackupTitle = $"{dateText} · {osName}（{item.Manifest.Source.WindowsBuild}）· {sizeText}",
            VerificationBadge = "[待完整校验]",
            BackupMeta = $"所在硬盘：{diskName} · 原系统盘符：{item.Manifest.Source.WindowsDriveLetter}",
            UserNote = captureNote
        };
    }

    private static Control CreateStepGuideCard(
        FeatureIconKind iconKind,
        string stepTitle,
        StatusPillTone tone,
        string hoverTooltip,
        Padding margin)
    {
        Color border = tone == StatusPillTone.Warning ? UiTheme.WarnBannerBorder : UiTheme.CardBorder;
        Color fill = tone == StatusPillTone.Warning ? UiTheme.WarnBannerBack : UiTheme.CardBack;
        var card = new ModernCardTable
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(150, 96),
            CornerRadius = 10,
            CardFillColor = fill,
            BorderColor = border,
            Padding = new Padding(12, 12, 12, 12),
            Margin = margin,
            ColumnCount = 1,
            RowCount = 2,
            Cursor = Cursors.Help
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        card.Controls.Add(new FeatureIconBadge(iconKind, size: 36) { Margin = new Padding(0, 0, 0, 8) }, 0, 0);
        card.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Control.DefaultFont, FontStyle.Bold),
            ForeColor = tone == StatusPillTone.Warning ? UiTheme.WarnBannerFore : UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = stepTitle,
            Margin = Padding.Empty
        }, 0, 1);

        HoverHelp.Bind(card, hoverTooltip, includeChildren: true);
        return card;
    }

    private TableLayoutPanel CreateScrollColumn()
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
}
