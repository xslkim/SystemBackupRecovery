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

namespace SysBack.RE.Tools;

/// <summary>
/// 独立电脑启动配置修复向导（“修复无法启动的 Windows”，PLAN.md §1.5、§5.4、§5.7；TASKS.md T44）。
/// 磁盘、Windows 系统分区与启动分区均无默认选择；独立执行预检、影响范围预览与勾选确认（默认焦点在取消）。
/// </summary>
public sealed class BootRepairWizardView : UserControl
{
    private readonly IReShellWorkspace _workspace;
    private readonly IReToolsBackend _toolsBackend;
    private readonly Action _onReturn;

    private int? _selectedDiskNumber;
    private Guid? _selectedWinPartitionGuid;
    private Guid? _selectedEspPartitionGuid;

    private DeviceSnapshot? _confirmedSnapshot;
    private int _confirmedHardwareEpoch;
    private OperationPlan? _activePlan;
    private BootRepairExecutionSummary? _repairSummary;
    private bool _isBusy;

    public BootRepairWizardView(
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
            HeaderTitle = "修复无法启动的 Windows"
        };

        Shell.CancelButton.Click += (_, _) =>
        {
            if (!_isBusy)
            {
                _onReturn();
            }
        };
        Shell.BackButton.Click += (_, _) => HandleBack();
        Shell.NextButton.Click += (_, _) => HandleNext();

        Controls.Add(Shell);

        LoadStep1SelectTarget();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BootRepairWizardStep CurrentStep { get; private set; } = BootRepairWizardStep.SelectTarget;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? SelectedDiskNumber => _selectedDiskNumber;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Guid? SelectedWindowsPartitionGuid => _selectedWinPartitionGuid;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Guid? SelectedEspPartitionGuid => _selectedEspPartitionGuid;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public CheckBox? ConfirmCheckBox { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public SysBackError? LastError { get; private set; }

    public void SelectTargetForTest(int diskNumber, Guid windowsPartitionGuid, Guid espPartitionGuid)
    {
        _selectedDiskNumber = diskNumber;
        _selectedWinPartitionGuid = windowsPartitionGuid;
        _selectedEspPartitionGuid = espPartitionGuid;
        UpdateStep1NextEnabled();
    }

    public void NotifyHardwareEnvironmentChanged()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == BootRepairWizardStep.ConfirmRepair)
        {
            _activePlan = null;
            if (ConfirmCheckBox is not null)
            {
                ConfirmCheckBox.Checked = false;
            }

            LoadStep1SelectTarget();
        }
        else if (CurrentStep == BootRepairWizardStep.SelectTarget)
        {
            LoadStep1SelectTarget();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke(() => RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm()));
    }

    private void LoadStep1SelectTarget()
    {
        _selectedDiskNumber = null;
        _selectedWinPartitionGuid = null;
        _selectedEspPartitionGuid = null;
        _activePlan = null;
        ConfirmCheckBox = null;

        CurrentStep = BootRepairWizardStep.SelectTarget;
        Shell.HeaderTitle = "修复无法启动的 Windows";
        Shell.StepText = "第 1 步（共 2 步）：选择要修复启动配置的目标硬盘、Windows 系统分区与对应的启动分区（均不默认勾选）";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步：检查并预览(&N)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: true);
        var root = CreateScrollColumn();

        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "1. 选择目标系统所在的硬盘（不会删除您原有的系统与资料文件）：",
            Margin = new Padding(0, 0, 0, 6)
        });

        var partitionsPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Visible = false,
            Margin = new Padding(12, 8, 0, 4)
        };
        partitionsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        foreach (DiskInfo disk in snap.Disks.OrderBy(d => d.DiskNumber))
        {
            if (_workspace.StartupReport.BootSource.IsDiskProtectedBootMedia(disk))
            {
                root.Controls.Add(new Label
                {
                    AutoSize = true,
                    ForeColor = SystemColors.GrayText,
                    Text = $"[已保护，不可选] {RePlanningHelper.DescribeDiskPlainTitle(disk)}（当前救援启动盘）",
                    Margin = new Padding(0, 2, 0, 4)
                });
                continue;
            }

            if (disk.PartitionStyle != PartitionStyle.Gpt || disk.IsReadOnly || disk.IsOffline)
            {
                root.Controls.Add(new Label
                {
                    AutoSize = true,
                    ForeColor = SystemColors.GrayText,
                    Text = $"[不支持] {RePlanningHelper.DescribeDiskPlainTitle(disk)}（缺少新版系统分区结构或处于只读状态）",
                    Margin = new Padding(0, 2, 0, 4)
                });
                continue;
            }

            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = RePlanningHelper.DescribeDiskPlainTitle(disk),
                Margin = new Padding(0, 2, 0, 4)
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked)
                {
                    _selectedDiskNumber = disk.DiskNumber;
                    _selectedWinPartitionGuid = null;
                    _selectedEspPartitionGuid = null;
                    PopulatePartitionsForDisk(snap, disk, partitionsPanel);
                    UpdateStep1NextEnabled();
                }
            };
            root.Controls.Add(rb);
        }

        root.Controls.Add(partitionsPanel);

        var toolsRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 8, 0, 0)
        };

        var inlineUnlockHint = new Label
        {
            AutoSize = true,
            Visible = false,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.SafeBannerFore,
            Margin = new Padding(0, 4, 0, 4)
        };

        Button unlockBtn = CreateActionButton("解锁加密分区(&U)...");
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
                LoadStep1SelectTarget();
            }
        };

        Button rescanBtn = CreateActionButton("重新扫描(&R)");
        rescanBtn.Click += (_, _) =>
        {
            _ = _workspace.GetLatestDevices(forceRescan: true);
            LoadStep1SelectTarget();
        };

        toolsRow.Controls.Add(unlockBtn);
        toolsRow.Controls.Add(rescanBtn);
        root.Controls.Add(toolsRow);
        root.Controls.Add(inlineUnlockHint);

        SwapBody(root);
    }

    private void PopulatePartitionsForDisk(DeviceSnapshot snap, DiskInfo disk, TableLayoutPanel host)
    {
        host.Controls.Clear();
        host.Visible = true;

        host.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "2. 明确指定要修复的 Windows 系统分区：",
            Margin = new Padding(0, 0, 0, 4)
        });

        var winGroup = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown };
        foreach (PartitionInfo wp in disk.Partitions.Where(p => p.TypeGuid == LayoutConstants.GptBasicDataTypeGuid && p.UniqueGuid.HasValue))
        {
            VolumeInfo? vol = RePlanningHelper.FindSingleExtentVolume(snap, disk.DiskNumber, wp);
            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = $"{RePlanningHelper.DescribePartitionPlainTitle(wp, vol)}（{RePlanningHelper.FormatCapacity(wp.LengthBytes)}）"
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked)
                {
                    _selectedWinPartitionGuid = wp.UniqueGuid;
                    UpdateStep1NextEnabled();
                }
            };
            winGroup.Controls.Add(rb);
        }

        host.Controls.Add(winGroup);

        host.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Text = "3. 明确指定对应的启动分区：",
            Margin = new Padding(0, 8, 0, 4)
        });

        var espGroup = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown };
        foreach (PartitionInfo ep in disk.Partitions.Where(p => p.TypeGuid == LayoutConstants.GptEspTypeGuid && p.UniqueGuid.HasValue))
        {
            VolumeInfo? vol = RePlanningHelper.FindSingleExtentVolume(snap, disk.DiskNumber, ep);
            var rb = new RadioButton
            {
                AutoSize = true,
                Checked = false,
                Text = $"{RePlanningHelper.DescribePartitionPlainTitle(ep, vol)}（{RePlanningHelper.FormatCapacity(ep.LengthBytes)}）"
            };
            rb.CheckedChanged += (_, _) =>
            {
                if (rb.Checked)
                {
                    _selectedEspPartitionGuid = ep.UniqueGuid;
                    UpdateStep1NextEnabled();
                }
            };
            espGroup.Controls.Add(rb);
        }

        host.Controls.Add(espGroup);
    }

    private void UpdateStep1NextEnabled()
    {
        Shell.NextButton.Enabled = _selectedDiskNumber.HasValue
            && _selectedWinPartitionGuid.HasValue
            && _selectedEspPartitionGuid.HasValue;
    }

    private void ValidateAndRenderStep2Confirm()
    {
        if (_selectedDiskNumber is not int diskNum ||
            _selectedWinPartitionGuid is not Guid winGuid ||
            _selectedEspPartitionGuid is not Guid espGuid)
        {
            return;
        }

        DeviceSnapshot snap = _workspace.GetLatestDevices(forceRescan: false);
        DiskInfo? disk = snap.Disks.FirstOrDefault(d => d.DiskNumber == diskNum);
        PartitionInfo? winPart = disk?.Partitions.FirstOrDefault(p => p.UniqueGuid == winGuid);
        PartitionInfo? espPart = disk?.Partitions.FirstOrDefault(p => p.UniqueGuid == espGuid);
        VolumeInfo? espVol = (disk is not null && espPart is not null)
            ? RePlanningHelper.FindSingleExtentVolume(snap, diskNum, espPart)
            : null;

        if (disk is null || winPart is null || espPart is null || espVol is null)
        {
            ShowError(new SysBackError
            {
                Id = SysBackErrorId.BootRepairRequired,
                Phase = OperationPhase.Verified,
                Detail = "Selected Windows or ESP partition is missing or locked."
            }, wasWriteStarted: false);
            return;
        }

        var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
        var espRange = new ByteRange(espPart.OffsetBytes, espPart.LengthBytes);
        ReAuxiliaryWorkspaceInfo? aux = _toolsBackend.ResolveOutOfScopeAuxiliaryWorkspace(snap, diskNum, winRange, espRange);
        ReusedEspRequest? espReq = _toolsBackend.InspectExistingEspForReuse(diskNum, espPart, espVol);

        if (aux is null || espReq is null)
        {
            ShowError(new SysBackError
            {
                Id = SysBackErrorId.SourceConflict,
                Phase = OperationPhase.Verified,
                Detail = "No out-of-scope workspace volume is available to archive existing ESP files."
            }, wasWriteStarted: false);
            return;
        }

        PlanningEvaluationResult<OperationPlan> planRes = OperationPlanBuilder.BuildBootRepairPlan(new BootRepairPlanRequest
        {
            Snapshot = snap,
            BootSource = _workspace.StartupReport.BootSource,
            TargetDiskNumber = diskNum,
            TargetWindowsPartitionGuid = winGuid,
            TargetEspPartitionGuid = espGuid,
            ReusedEspRequest = espReq,
            EspArchiveDestinationDiskNumber = aux.DiskNumber,
            EspArchiveDestinationRange = aux.VolumeRange
        });

        if (!planRes.IsSuccess)
        {
            ShowError(planRes.Error!, wasWriteStarted: false);
            return;
        }

        _confirmedSnapshot = snap;
        _confirmedHardwareEpoch = _workspace.HardwareEpoch;
        _activePlan = planRes.Value!;

        CurrentStep = BootRepairWizardStep.ConfirmRepair;
        Shell.StepText = "第 2 步（共 2 步）：核对启动修复影响范围并确认（默认焦点在“取消”）";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "开始修复启动配置(&S)";
        Shell.NextButton.Enabled = false;
        Shell.CancelButton.Text = "取消(&C)";

        var root = CreateScrollColumn();
        var bar = new DiskLayoutBarControl { Dock = DockStyle.Top };
        bar.SetDiskLayout(
            RePlanningHelper.DescribeDiskPlainTitle(disk),
            RePlanningHelper.BuildBootRepairImpactSegments(snap, disk, winGuid, espGuid));
        root.Controls.Add(bar);

        root.Controls.Add(new StatusPillControl(
            "✓ 仅更新启动分区 · 绝不格式化系统与资料盘（悬停查看步骤）",
            StatusPillTone.Safe,
            "1. 先将目标启动分区中的现有启动文件完整备份到独立暂存盘并校验；\n2. 核对并修正目标系统的 C 盘盘符位置记录；\n3. 重建并核对电脑开机启动文件与启动菜单配置。")
        {
            Margin = new Padding(0, 8, 0, 8)
        });

        ConfirmCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = new Font(Font, FontStyle.Bold),
            Text = "我已核对目标系统分区与启动分区，确认备份原启动文件并修复电脑启动配置(&K)",
            UseMnemonic = true,
            Margin = new Padding(0, 4, 0, 8)
        };
        ConfirmCheckBox.CheckedChanged += (_, _) =>
        {
            Shell.NextButton.Enabled = ConfirmCheckBox.Checked && _activePlan is not null;
        };
        root.Controls.Add(ConfirmCheckBox);

        SwapBody(root);
        RePlanningHelper.ApplySafeFocusToButton(Shell.CancelButton, FindForm());
    }

    private async Task ExecuteBootRepairAsync()
    {
        if (_activePlan is null || _confirmedSnapshot is null ||
            _selectedDiskNumber is not int diskNum ||
            _selectedWinPartitionGuid is not Guid winGuid ||
            _selectedEspPartitionGuid is not Guid espGuid ||
            _isBusy)
        {
            return;
        }

        DeviceSnapshot live = _workspace.GetLatestDevices(forceRescan: false);
        if (_workspace.HardwareEpoch != _confirmedHardwareEpoch || live.EnumerationId != _confirmedSnapshot.EnumerationId)
        {
            NotifyHardwareEnvironmentChanged();
            return;
        }

        DiskInfo disk = _confirmedSnapshot.Disks.First(d => d.DiskNumber == diskNum);
        PartitionInfo winPart = disk.Partitions.First(p => p.UniqueGuid == winGuid);
        var winRange = new ByteRange(winPart.OffsetBytes, winPart.LengthBytes);
        VolumeInfo? winVol = RePlanningHelper.FindSingleExtentVolume(_confirmedSnapshot, diskNum, winPart);

        Confirmation confirmation;
        try
        {
            confirmation = ConfirmationManager.CreateConfirmation(
                _activePlan,
                _confirmedSnapshot,
                new ConfirmedSourceIdentity.ExistingWindowsInstallation(diskNum, winRange, winGuid, winVol?.VolumeGuid));
        }
        catch (SysBackException sex)
        {
            ShowError(sex.Error, wasWriteStarted: false);
            return;
        }

        _isBusy = true;
        CurrentStep = BootRepairWizardStep.Executing;
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Enabled = false;

        var progressCtrl = new OperationProgressControl { Dock = DockStyle.Top };
        progressCtrl.UpdateProgress("正在备份原启动分区文件并修复启动配置…", null, null, _workspace.Journal.Location is null);
        var col = CreateScrollColumn();
        col.Controls.Add(progressCtrl);
        SwapBody(col);

        try
        {
            _repairSummary = await _toolsBackend.ExecuteConfirmedBootRepairAsync(
                _activePlan,
                confirmation,
                _confirmedSnapshot,
                diskNum,
                winGuid,
                espGuid,
                new Progress<string>(msg => progressCtrl.UpdateProgress(RePlanningHelper.SanitizePlainUiText(msg), null, null, _workspace.Journal.Location is null)));

            RenderCompleted();
        }
        catch (SysBackException sex)
        {
            ShowError(sex.Error, wasWriteStarted: true);
        }
        catch (Exception ex)
        {
            ShowError(new SysBackError
            {
                Id = SysBackErrorId.BootRepairRequired,
                Phase = OperationPhase.DriveMappingVerified,
                Detail = ex.Message
            }, wasWriteStarted: true);
        }
        finally
        {
            _isBusy = false;
            Shell.CancelButton.Enabled = true;
        }
    }

    private void RenderCompleted()
    {
        CurrentStep = BootRepairWizardStep.Completed;
        Shell.HeaderTitle = "启动配置已写入并核对完成，待重启确认";
        Shell.StepText = "请拔下救援介质后重启电脑，验证能否正常进入 Windows";
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

        var root = CreateScrollColumn();
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.15f, FontStyle.Bold),
            Text = "[✓] 启动配置修复已完成，待首次冷启动确认",
            Margin = new Padding(0, 0, 0, 8)
        });

        if (_repairSummary is not null)
        {
            root.Controls.Add(new Label
            {
                AutoSize = true,
                Text = $"• 目标系统盘符记录已核对为：{_repairSummary.TargetWindowsDriveLetter}:\n" +
                       $"• 原启动分区已独立备份文件数：{_repairSummary.ArchivedEspFilesCount} 个\n" +
                       "• 开机启动菜单与默认启动路径文件均已重建并核对一致。\n\n" +
                       "请拔掉救援 U 盘后重启电脑确认能否正常进入桌面。",
                Margin = new Padding(0, 0, 0, 8)
            });
        }

        SwapBody(root);
    }

    private void ShowError(SysBackError error, bool wasWriteStarted)
    {
        LastError = error;
        CurrentStep = BootRepairWizardStep.Error;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Text = "返回更多工具(&H)";

        UserErrorMessage msg = ErrorMessageCatalog.Format(error, OperationKind.BootRepair, wasWriteStarted);
        var errCtrl = new StructuredErrorControl(msg) { Dock = DockStyle.Top };
        errCtrl.CancelOrReturnButton.Click += (_, _) => _onReturn();
        errCtrl.PrimaryActionButton.Click += (_, _) => LoadStep1SelectTarget();

        var col = CreateScrollColumn();
        col.Controls.Add(errCtrl);
        SwapBody(col);
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private void HandleBack()
    {
        if (!_isBusy && CurrentStep == BootRepairWizardStep.ConfirmRepair)
        {
            LoadStep1SelectTarget();
        }
    }

    private void HandleNext()
    {
        if (_isBusy)
        {
            return;
        }

        if (CurrentStep == BootRepairWizardStep.SelectTarget)
        {
            ValidateAndRenderStep2Confirm();
        }
        else if (CurrentStep == BootRepairWizardStep.ConfirmRepair)
        {
            _ = ExecuteBootRepairAsync();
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

    private static Button CreateActionButton(string text) =>
        new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(138, 34),
            Padding = new Padding(10, 4, 10, 4),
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
