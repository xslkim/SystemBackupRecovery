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

namespace SysBack.RE.DryRun;

/// <summary>
/// D1–D4 只读恢复演练向导（“先检查，不改动硬盘”，PLAN.md §1.4 第 3 项、§1.5、§6.3；TASKS.md T44）。
/// 编译期与运行期硬性保证：绝不注入 <c>IStorageExecutor</c>、<c>RestoreCoordinator</c> 或任何引导写盘服务；
/// 日志目录不可写（<c>Journal.Location == null</c>）时不在目标卷保存任何文件，仍完整展示预检结果，且绝不显示“恢复成功”。
/// </summary>
public sealed class DryRunWizardView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IRecoveryReadOnlyBackend _readOnlyBackend;
    private readonly Action _onReturnHome;
    private readonly List<string> _extraBrowsedDirectories = [];
    private readonly List<BackupSummaryCardControl> _backupCards = [];

    private ReBackupDiscoverySnapshot _discovery = new([], []);
    private ReDiscoveredBackupItem? _selectedBackup;
    private RecommendedModeAMatch? _uniqueMatch;
    private bool _useManualMode;
    private int? _manualDiskNumber;
    private RecoveryModeSelection? _manualMode;
    private Guid? _manualWinPartGuid;
    private Guid? _manualEspPartGuid;

    private IReVerifiedBackupLease? _verifiedLease;
    private string _previewSummaryText = string.Empty;
    private bool _isVerifying;

    public DryRunWizardView(
        IReShellWorkspace workspace,
        IRecoveryReadOnlyBackend readOnlyBackend,
        Action onReturnHome)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(readOnlyBackend);
        ArgumentNullException.ThrowIfNull(onReturnHome);

        _workspace = workspace;
        _readOnlyBackend = readOnlyBackend;
        _onReturnHome = onReturnHome;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.ReHomeEntryDryRun
        };

        Shell.CancelButton.Click += (_, _) => ReturnHomeCleanly();
        Shell.BackButton.Click += (_, _) => HandleBack();
        Shell.NextButton.Click += (_, _) => HandleNext();

        Controls.Add(Shell);

        LoadStep1SelectBackup();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public DryRunWizardStep CurrentStep { get; private set; } = DryRunWizardStep.SelectBackup;

    public IReadOnlyList<BackupSummaryCardControl> BackupCards => _backupCards;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecommendationCardControl? ActiveRecommendationCard { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public StructuredErrorControl? ActiveErrorControl { get; private set; }

    public void NotifyHardwareEnvironmentChanged()
    {
        if (_isVerifying)
        {
            return;
        }

        if (CurrentStep == DryRunWizardStep.SelectBackup)
        {
            LoadStep1SelectBackup();
        }
        else if (CurrentStep == DryRunWizardStep.SelectTargetAndMode)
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
            _verifiedLease?.Dispose();
            _verifiedLease = null;
        }

        base.Dispose(disposing);
    }

    private void LoadStep1SelectBackup()
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;
        _selectedBackup = null;
        ActiveRecommendationCard = null;
        ActiveErrorControl = null;

        CurrentStep = DryRunWizardStep.SelectBackup;
        Shell.StepText = "第 1 / 3 步：选择要测试读取的备份（不会改动任何硬盘）";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        _discovery = _readOnlyBackend.DiscoverBackups(_extraBrowsedDirectories);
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
                ? "请点选一份要演练检查的系统备份："
                : "暂未找到备份。若硬盘已加密或看不到内置硬盘，请先点击下方按钮解锁或加载驱动：",
            Margin = new Padding(0, 0, 0, 8)
        });

        foreach (ReDiscoveredBackupItem item in _discovery.ValidBackups)
        {
            var card = BuildBackupCard(item);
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
                $"[!] 发现 {lockedVols.Count} 个处于加密锁定状态的分区。如果您的备份保存在加密移动硬盘上，请点击下方按钮输入恢复密钥或密码解锁。"));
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
        HoverHelp.Bind(unlockBtn, "测试解锁加密的移动硬盘或内置系统分区。", includeChildren: false);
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
        HoverHelp.Bind(browseBtn, "只读浏览本地分区与中文文件夹（演练模式禁用任何删除或新建操作）。", includeChildren: false);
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
        HoverHelp.Bind(drvBtn, "选择硬件厂商 .inf 驱动文件测试加载，验证能否识别内置硬盘。", includeChildren: false);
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
        HoverHelp.Bind(rescanBtn, "重新枚举所有已连接硬盘与备份。", includeChildren: false);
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

        CurrentStep = DryRunWizardStep.SelectTargetAndMode;
        Shell.StepText = "第 2 步（共 3 步）：选择要模拟预览的目标硬盘与恢复方式（均不默认选中）";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "开始完整校验并预览(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        _useManualMode = false;
        _manualDiskNumber = null;
        _manualMode = null;
        _manualWinPartGuid = null;
        _manualEspPartGuid = null;
        ActiveRecommendationCard = null;

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        _uniqueMatch = OperationPlanBuilder.TryFindUniqueRecommendedModeAMatch(
            snap,
            _selectedBackup.Manifest,
            _workspace.StartupReport.BootSource);

        var root = CreateScrollColumn();
        var manualPanel = BuildManualSelectionPanel(snap);

        if (_uniqueMatch is not null)
        {
            DiskInfo matchedDisk = snap.Disks.First(d => d.DiskNumber == _uniqueMatch.TargetDiskNumber);
            var recCard = new RecommendationCardControl
            {
                Dock = DockStyle.Top,
                PlanTitle = $"[推荐方案] {UiTerminologyCatalog.ModeADisplayName}",
                MatchExplanation = $"已确认这是备份原来的那块硬盘（{RePlanningHelper.DescribeDiskPlainTitle(matchedDisk)}）。",
                ImpactSummary = "演练预览：将模拟覆盖原 Windows 系统分区并更新启动分区，同盘其他资料分区保持原样不动。"
            };

            var manualToggleRadio = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Font = new Font(Font, FontStyle.Bold),
                Text = "手动选择其他恢复方式或换到另一块硬盘预览(&M)",
                UseMnemonic = true,
                Margin = new Padding(0, 4, 0, 8)
            };

            manualPanel.Visible = false;

            recCard.SelectionChanged += (_, _) =>
            {
                if (recCard.IsSelected)
                {
                    _useManualMode = false;
                    manualToggleRadio.Checked = false;
                    manualPanel.Visible = false;
                    UpdateStep2NextEnabled();
                }
            };

            manualToggleRadio.CheckedChanged += (_, _) =>
            {
                if (manualToggleRadio.Checked)
                {
                    _useManualMode = true;
                    recCard.ClearSelection();
                    manualPanel.Visible = true;
                    UpdateStep2NextEnabled();
                }
            };

            ActiveRecommendationCard = recCard;
            root.Controls.Add(recCard);
            root.Controls.Add(manualToggleRadio);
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
            Text = "1. 选择要模拟恢复的目标硬盘（均不预先选中）：",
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
                    _manualDiskNumber = disk.DiskNumber;
                    _manualWinPartGuid = null;
                    _manualEspPartGuid = null;
                    RebuildManualModeAPartitionSelectors(snap, partitionSubPanel);
                    UpdateStep2NextEnabled();
                }
            };
            diskGroupPanel.Controls.Add(diskRadio);
        }

        panel.Controls.Add(diskGroupPanel);

        panel.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "2. 选择要演练预览的恢复方式（均不预先选中）：",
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
            Text = UiTerminologyCatalog.ModeADisplayName,
            Margin = new Padding(0, 2, 0, 4)
        };
        var modeBRadio = new RadioButton
        {
            AutoSize = true,
            Checked = false,
            Text = UiTerminologyCatalog.ModeBDisplayName,
            Margin = new Padding(0, 2, 0, 4)
        };

        modeARadio.CheckedChanged += (_, _) =>
        {
            if (modeARadio.Checked)
            {
                _manualMode = RecoveryModeSelection.ModeAOnlyWindows;
                RebuildManualModeAPartitionSelectors(snap, partitionSubPanel);
                UpdateStep2NextEnabled();
            }
        };

        modeBRadio.CheckedChanged += (_, _) =>
        {
            if (modeBRadio.Checked)
            {
                _manualMode = RecoveryModeSelection.ModeBWholeDisk;
                partitionSubPanel.Visible = false;
                UpdateStep2NextEnabled();
            }
        };

        modeGroupPanel.Controls.Add(modeARadio);
        modeGroupPanel.Controls.Add(modeBRadio);
        panel.Controls.Add(modeGroupPanel);
        panel.Controls.Add(partitionSubPanel);
        return panel;
    }

    private void RebuildManualModeAPartitionSelectors(DeviceSnapshot snap, TableLayoutPanel host)
    {
        host.Controls.Clear();
        _manualWinPartGuid = null;
        _manualEspPartGuid = null;

        if (_manualMode != RecoveryModeSelection.ModeAOnlyWindows || _manualDiskNumber is not int diskNum)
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
                "[!] 当前这块硬盘上未找到现成的系统分区或启动分区（原分区可能已被删除或分区表已清空），无法模拟仅覆盖单个分区；请改选上方的“清空整块硬盘并恢复”进行预览。"));
            return;
        }

        host.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "请明确指定要模拟覆盖的 Windows 系统分区与对应的启动分区（不自动猜测）：",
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
                    _manualWinPartGuid = wp.UniqueGuid;
                    UpdateStep2NextEnabled();
                }
            };
            winGroup.Controls.Add(rb);
        }

        host.Controls.Add(winGroup);

        if (espCandidates.Count > 0)
        {
            var espGroup = new Panel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            var espFlow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown };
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
                        _manualEspPartGuid = ep.UniqueGuid;
                        UpdateStep2NextEnabled();
                    }
                };
                espFlow.Controls.Add(rb);
            }

            espGroup.Controls.Add(espFlow);
            host.Controls.Add(espGroup);
        }
    }

    private void UpdateStep2NextEnabled()
    {
        if (ActiveRecommendationCard is { IsSelected: true })
        {
            Shell.NextButton.Enabled = true;
            return;
        }

        if (!_useManualMode || _manualDiskNumber is null || _manualMode is null)
        {
            Shell.NextButton.Enabled = false;
            return;
        }

        if (_manualMode == RecoveryModeSelection.ModeAOnlyWindows)
        {
            Shell.NextButton.Enabled = _manualWinPartGuid.HasValue && _manualEspPartGuid.HasValue;
        }
        else
        {
            Shell.NextButton.Enabled = true;
        }
    }

    private async Task RunVerificationAndLoadStep3Async()
    {
        if (_selectedBackup is null || _isVerifying)
        {
            return;
        }

        _isVerifying = true;
        Shell.LockNavigationDuringWrite();

        var progressCtrl = new OperationProgressControl { Dock = DockStyle.Top };
        progressCtrl.UpdateProgress(
            "正在顺序完整读取并校验系统备份文件（只读检查，不改动硬盘）…",
            0,
            null,
            isDegradedJournal: _workspace.Journal.Location is null);

        var progRoot = CreateScrollColumn();
        progRoot.Controls.Add(progressCtrl);
        SwapBody(progRoot);

        try
        {
            _verifiedLease?.Dispose();
            _verifiedLease = await _readOnlyBackend.VerifyBackupFullAsync(
                _selectedBackup,
                new Progress<int>(p => progressCtrl.UpdateProgress("正在顺序完整读取并校验系统备份文件…", p, null, _workspace.Journal.Location is null)));

            RenderStep3PreviewLayout();
        }
        catch (SysBackException sex)
        {
            ShowStructuredError(sex.Error);
        }
        catch (Exception ex)
        {
            ShowStructuredError(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            });
        }
        finally
        {
            _isVerifying = false;
        }
    }

    private void RenderStep3PreviewLayout()
    {
        if (_verifiedLease is null)
        {
            return;
        }

        CurrentStep = DryRunWizardStep.PreviewLayout;
        Shell.StepText = "第 3 步（共 3 步）：备份完整性校验已通过 · 查看模拟恢复范围预览";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "完成只读演练(&F)";
        Shell.NextButton.Enabled = true;

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        int targetDiskNum;
        RecoveryModeSelection mode;
        Guid? winGuid = null;
        Guid? espGuid = null;

        if (ActiveRecommendationCard is { IsSelected: true } && _uniqueMatch is not null)
        {
            targetDiskNum = _uniqueMatch.TargetDiskNumber;
            mode = RecoveryModeSelection.ModeAOnlyWindows;
            winGuid = _uniqueMatch.WindowsPartitionGuid;
            espGuid = _uniqueMatch.EspPartitionGuid;
        }
        else
        {
            targetDiskNum = _manualDiskNumber!.Value;
            mode = _manualMode!.Value;
            winGuid = _manualWinPartGuid;
            espGuid = _manualEspPartGuid;
        }

        DiskInfo targetDisk = snap.Disks.First(d => d.DiskNumber == targetDiskNum);
        IReadOnlyList<DiskBarSegmentViewModel> segments = mode == RecoveryModeSelection.ModeAOnlyWindows && winGuid.HasValue
            ? RePlanningHelper.BuildModeAImpactSegments(snap, targetDisk, winGuid.Value, espGuid)
            : RePlanningHelper.BuildModeBImpactSegments(snap, targetDisk);

        // Evaluate actual planning rules without executing any write
        string planStatusNotice = EvaluateReadOnlyPlanSummary(snap, targetDisk, mode, winGuid, espGuid);
        _previewSummaryText =
            $"• 硬盘驱动与设备识别：已识别 {snap.Disks.Count} 块物理硬盘，目标为 {RePlanningHelper.DescribeDiskPlainTitle(targetDisk)}。\n" +
            $"• 备份文件完整性校验：已完整顺序读取并核对通过（备份时间：{_verifiedLease.Manifest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}）。\n" +
            $"• 模拟恢复方式：{(mode == RecoveryModeSelection.ModeAOnlyWindows ? UiTerminologyCatalog.ModeADisplayName : UiTerminologyCatalog.ModeBDisplayName)}。\n" +
            $"• 写入前置规则核对：{planStatusNotice}";

        var root = CreateScrollColumn();
        if (_workspace.Journal.Location is null)
        {
            root.Controls.Add(CreateBannerLabel($"[!] {UiTerminologyCatalog.JournalDegradedBanner}"));
        }

        root.Controls.Add(CreateBannerLabel("[✓] 备份文件完整读取与完整性校验已通过！以下仅为模拟预览，不会对任何硬盘执行写入。"));

        var bar = new DiskLayoutBarControl { Dock = DockStyle.Top };
        bar.SetDiskLayout(RePlanningHelper.DescribeDiskPlainTitle(targetDisk), segments);
        root.Controls.Add(bar);

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Text = _previewSummaryText,
            Margin = new Padding(0, 10, 0, 6)
        });

        SwapBody(root);
    }

    private string EvaluateReadOnlyPlanSummary(
        DeviceSnapshot snap,
        DiskInfo targetDisk,
        RecoveryModeSelection mode,
        Guid? winGuid,
        Guid? espGuid)
    {
        if (_verifiedLease is null)
        {
            return "未加载备份";
        }

        WindowsSpaceBudgetRequest budget = RePlanningHelper.BuildWindowsSpaceBudget(_verifiedLease.Manifest);
        if (mode == RecoveryModeSelection.ModeAOnlyWindows && winGuid.HasValue && espGuid.HasValue)
        {
            PartitionInfo? winPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == winGuid.Value);
            PartitionInfo? espPart = targetDisk.Partitions.FirstOrDefault(p => p.UniqueGuid == espGuid.Value);
            VolumeInfo? espVol = espPart is null ? null : RePlanningHelper.FindSingleExtentVolume(snap, targetDisk.DiskNumber, espPart);

            if (winPart is null || espPart is null || espVol is null)
            {
                return "目标系统分区或启动分区当前处于加密锁定或不可读状态；正式恢复前需先解锁或手动改选清空整块硬盘。";
            }

            var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
            var espRange = new ByteRange(espPart.OffsetBytes, espPart.LengthBytes);
            ReAuxiliaryWorkspaceInfo? aux = _readOnlyBackend.ResolveOutOfScopeAuxiliaryWorkspace(snap, targetDisk.DiskNumber, winRange, espRange);
            ReusedEspRequest? espReq = _readOnlyBackend.InspectExistingEspForReuse(targetDisk.DiskNumber, espPart, espVol);

            if (aux is null || espReq is null)
            {
                return "未找到位于目标分区范围外的可写暂存盘用于留档原启动分区。";
            }

            SourcePartition? srcWinMeta = _verifiedLease.Manifest.Source.Partitions
                .FirstOrDefault(p => p.Role == SourcePartitionRole.Windows);
            bool matchesOriginalWinPart = srcWinMeta is not null &&
                winPart.UniqueGuid == srcWinMeta.UniqueGuid &&
                winPart.OffsetBytes == srcWinMeta.OffsetBytes &&
                winPart.LengthBytes == srcWinMeta.LengthBytes;

            PlanningEvaluationResult<OperationPlan> eval = OperationPlanBuilder.BuildRestoreModeAPlan(new RestoreModeAPlanRequest
            {
                Snapshot = snap,
                BootSource = _workspace.StartupReport.BootSource,
                ActiveBackupLocation = _verifiedLease.ActiveLocation,
                AllDetectedBackups = _discovery.AllDetectedLocations,
                TargetDiskNumber = targetDisk.DiskNumber,
                TargetWindowsPartitionGuid = winGuid.Value,
                TargetEspPartitionGuid = espGuid.Value,
                ReusedEspRequest = espReq,
                WindowsBudget = budget,
                BackupEngine = _verifiedLease.Manifest.Engine,
                RequiredLogicalSectorSize = _verifiedLease.Manifest.Engine == BackupEngineKind.Block
                    ? _verifiedLease.Manifest.Source.LogicalSectorSize
                    : null,
                RequiredMinimumWindowsPartitionBytes = _verifiedLease.Manifest.BlockImage?.SourcePartitionLengthBytes,
                TargetMatchesSourceWindowsPartitionIdentity = matchesOriginalWinPart,
                EspArchiveDestinationDiskNumber = aux.DiskNumber,
                EspArchiveDestinationRange = aux.VolumeRange
            });

            return eval.IsSuccess
                ? "所有容量预算、启动分区剩余空间与冲突保护检查均已通过，满足正式恢复条件。"
                : $"当前条件在正式恢复时会被安全拦截（原因：{ErrorMessageCatalog.Format(eval.Error!, OperationKind.RestoreModeA, false).Title}）。";
        }
        else
        {
            var ackAll = RePlanningHelper.FindUninspectedNonMsrPartitions(snap, targetDisk)
                .Select(x => x.Range)
                .ToArray();

            PlanningEvaluationResult<OperationPlan> eval = OperationPlanBuilder.BuildRestoreModeBPlan(new RestoreModeBPlanRequest
            {
                Snapshot = snap,
                BootSource = _workspace.StartupReport.BootSource,
                ActiveBackupLocation = _verifiedLease.ActiveLocation,
                AllDetectedBackups = _discovery.AllDetectedLocations,
                TargetDiskNumber = targetDisk.DiskNumber,
                WindowsBudget = budget,
                BackupEngine = _verifiedLease.Manifest.Engine,
                RequiredLogicalSectorSize = _verifiedLease.Manifest.Engine == BackupEngineKind.Block
                    ? _verifiedLease.Manifest.Source.LogicalSectorSize
                    : null,
                RequiredMinimumWindowsPartitionBytes = _verifiedLease.Manifest.BlockImage?.SourcePartitionLengthBytes,
                WinReContentSizeBytes = RePlanningHelper.ResolveWinReContentSizeBytes(_verifiedLease.Manifest),
                AcknowledgedUninspectedPartitionRanges = ackAll
            });

            return eval.IsSuccess
                ? "整盘容量预算与冲突保护检查已通过（正式恢复时须额外勾选并输入 4 位随机数字确认）。"
                : $"当前条件在正式恢复时会被安全拦截（原因：{ErrorMessageCatalog.Format(eval.Error!, OperationKind.RestoreModeB, false).Title}）。";
        }
    }

    private void RenderStep4Completed()
    {
        _verifiedLease?.Dispose();
        _verifiedLease = null;

        CurrentStep = DryRunWizardStep.Completed;
        Shell.HeaderTitle = UiTerminologyCatalog.DryRunCompletedTitle;
        Shell.StepText = "本次演练全程仅做只读检查，未在目标卷保存报告，未对任何硬盘做任何修改";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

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
            Padding = new Padding(16, 14, 16, 14),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 2,
            RowCount = 2
        };
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var okIcon = new FeatureIconBadge(FeatureIconKind.SafeInspect, size: 48)
        {
            Margin = new Padding(0, 2, 14, 0),
            Anchor = AnchorStyles.Left
        };
        heroCard.Controls.Add(okIcon, 0, 0);
        heroCard.SetRowSpan(okIcon, 2);

        heroCard.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.18f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = $"[✓] {UiTerminologyCatalog.DryRunCompletedTitle}",
            Margin = new Padding(0, 0, 0, 6)
        }, 1, 0);

        heroCard.Controls.Add(new StatusPillControl(
            "✓ 全程只读 · 零硬盘写入",
            StatusPillTone.Safe,
            _previewSummaryText)
        {
            Margin = Padding.Empty
        }, 1, 1);
        root.Controls.Add(heroCard);

        // 2x2 只读检查结果图标卡（对照设计稿 18-re-dryrun-done.jpg）
        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            Margin = new Padding(0, 0, 0, 8)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

        grid.Controls.Add(CreateDryRunTile(
            FeatureIconKind.DriverChip,
            "硬盘与驱动",
            $"✓ 已识别 {snap.Disks.Count} 盘",
            StatusPillTone.Safe,
            _previewSummaryText,
            new Padding(0, 0, 8, 10)), 0, 0);

        grid.Controls.Add(CreateDryRunTile(
            FeatureIconKind.CheckCircle,
            "备份完整性",
            "✓ 校验通过",
            StatusPillTone.Safe,
            "已顺序完整读取并核对系统备份文件完整性。",
            new Padding(8, 0, 0, 10)), 1, 0);

        grid.Controls.Add(CreateDryRunTile(
            FeatureIconKind.ShieldCheck,
            "恢复方案",
            "✓ 布局已核对",
            StatusPillTone.Safe,
            _previewSummaryText,
            new Padding(0, 0, 8, 4)), 0, 1);

        bool degradedLog = _workspace.Journal.Location is null;
        grid.Controls.Add(CreateDryRunTile(
            FeatureIconKind.DiagnosticsDoc,
            "只读日志",
            degradedLog ? "✓ 内存记录 · 未写目标盘" : "✓ 未改动硬盘",
            degradedLog ? StatusPillTone.Warning : StatusPillTone.Safe,
            degradedLog
                ? $"{UiTerminologyCatalog.JournalDegradedBanner} 程序未向任何硬盘写入演练报告。"
                : "本次演练未注入任何写盘组件，未对任何硬盘执行修改，现在可安全重启回原系统。",
            new Padding(8, 0, 0, 4)), 1, 1);

        root.Controls.Add(grid);

        SwapBody(root);
    }

    private void ShowStructuredError(SysBackError error)
    {
        CurrentStep = DryRunWizardStep.Error;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

        UserErrorMessage msg = ErrorMessageCatalog.Format(error, OperationKind.RestoreModeA, wasWriteStarted: false);
        var errCtrl = new StructuredErrorControl(msg) { Dock = DockStyle.Top };
        errCtrl.CancelOrReturnButton.Click += (_, _) => ReturnHomeCleanly();
        errCtrl.PrimaryActionButton.Click += (_, _) => LoadStep1SelectBackup();

        ActiveErrorControl = errCtrl;
        var root = CreateScrollColumn();
        root.Controls.Add(errCtrl);
        SwapBody(root);
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private void HandleBack()
    {
        if (CurrentStep == DryRunWizardStep.SelectTargetAndMode)
        {
            LoadStep1SelectBackup();
        }
        else if (CurrentStep == DryRunWizardStep.PreviewLayout)
        {
            _verifiedLease?.Dispose();
            _verifiedLease = null;
            LoadStep2SelectTargetAndMode();
        }
    }

    private void HandleNext()
    {
        if (CurrentStep == DryRunWizardStep.SelectBackup)
        {
            LoadStep2SelectTargetAndMode();
        }
        else if (CurrentStep == DryRunWizardStep.SelectTargetAndMode)
        {
            _ = RunVerificationAndLoadStep3Async();
        }
        else if (CurrentStep == DryRunWizardStep.PreviewLayout)
        {
            RenderStep4Completed();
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

    private static Control CreateDryRunTile(
        FeatureIconKind iconKind,
        string title,
        string badgeText,
        StatusPillTone tone,
        string hoverTooltip,
        Padding margin)
    {
        var card = new ModernCardTable
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(190, 96),
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            LeftAccentColor = tone == StatusPillTone.Warning ? UiTheme.AmberAccent : UiTheme.EmeraldAccent,
            Padding = new Padding(14, 12, 14, 12),
            Margin = margin,
            ColumnCount = 2,
            RowCount = 2,
            Cursor = Cursors.Help
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var icon = new FeatureIconBadge(iconKind, size: 38) { Margin = new Padding(0, 2, 10, 0) };
        card.Controls.Add(icon, 0, 0);
        card.SetRowSpan(icon, 2);

        card.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Control.DefaultFont, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = title,
            Margin = new Padding(0, 0, 0, 6)
        }, 1, 0);

        card.Controls.Add(new StatusPillControl(badgeText, tone) { Margin = Padding.Empty }, 1, 1);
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
