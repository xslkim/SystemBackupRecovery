using System.ComponentModel;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using SysBack.App.Views;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Manifest;
using SysBack.Core.Planning;
using SysBack.Core.Planning.Layout;
using SysBack.Core.Text;
using SysBack.UI.Controls;
using SysBack.Windows.Media;

namespace SysBack.App.Media;

/// <summary>
/// M1–M5 救援 U 盘制作向导界面（PLAN.md §1.4、§1.5、§4.1、§4.4；docs/ux/app-flows-and-wireframes.md；TASKS.md T33）。
/// </summary>
public sealed class MediaMakerWizardView : UserControl
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDevnodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;

    private readonly IMediaMakerBackend _backend;
    private readonly Action _onReturnHome;

    private AdkDetectionResult _adkState;
    private bool _useImportPayloadMode;
    private bool _licenseConsentChecked;
    private string _importDirectoryPath = string.Empty;
    private string _importManifestDigest = string.Empty;

    private VerifiedMediaPayload? _activeVerifiedPayload;
    private string? _activeIndependentManifestDigest;
    private string? _builtPayloadDriversKey;
    private bool? _builtPayload2023Key;

    private MediaUsbScanSnapshot? _currentUsbScan;
    private int? _selectedUsbDiskNumber;
    private bool _advancedExpanded;
    private string _optionalDriversDirectory = string.Empty;
    private bool _createRemainingDataPartition = true;
    private UsbDataFileSystem _dataPartitionFileSystem = UsbDataFileSystem.Ntfs;
    private bool _use2023BootSignature;

    private OperationPlan? _activeUsbPlan;
    private UsbMediaLayoutPlan? _activeUsbLayout;
    private CancellationTokenSource? _activeCts;

    private RadioButton? _localBuildModeRadio;
    private RadioButton? _importPayloadModeRadio;
    private CheckBox? _consentCheckBox;
    private TableLayoutPanel? _importFieldsContainer;
    private TextBox? _importDirBox;
    private TextBox? _importDigestBox;
    private Label? _step1StatusNoticeLabel;
    private Label? _step2NoticeLabel;

    public MediaMakerWizardView(
        IMediaMakerBackend backend,
        Action onReturnHome)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(onReturnHome);

        _backend = backend;
        _onReturnHome = onReturnHome;

        AutoScaleMode = AutoScaleMode.Dpi;
        Dock = DockStyle.Fill;

        Shell = new WizardShellControl
        {
            Dock = DockStyle.Fill,
            HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia
        };

        Shell.CancelButton.Click += (_, _) => HandleCancelClicked();
        Shell.BackButton.Click += (_, _) => HandleBackClicked();
        Shell.NextButton.Click += (_, _) => HandleNextClicked();

        Controls.Add(Shell);

        _adkState = _backend.DetectAdk();
        RenderStep1PrepareSource();
    }

    public WizardShellControl Shell { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public MediaMakerWizardStep CurrentStep { get; private set; } = MediaMakerWizardStep.PrepareSource;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool IsBusy { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? SelectedUsbDiskNumber => _selectedUsbDiskNumber;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FourDigitConfirmControl? ActiveFourDigitConfirm { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public StructuredErrorControl? ActiveErrorControl { get; private set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<string, bool>? ConfirmTrialRebootPromptOverride { get; set; }

    public void SelectImportExistingPayloadMode()
    {
        _useImportPayloadMode = true;
        if (_importPayloadModeRadio is not null)
        {
            _importPayloadModeRadio.Checked = true;
        }

        if (_importFieldsContainer is not null)
        {
            _importFieldsContainer.Visible = true;
        }

        UpdateStep1NextButtonState();
    }

    public void SetImportPayloadInputs(string directoryPath, string independentManifestSha256)
    {
        _importDirectoryPath = directoryPath ?? string.Empty;
        _importManifestDigest = independentManifestSha256 ?? string.Empty;

        if (_importDirBox is not null)
        {
            _importDirBox.Text = _importDirectoryPath;
        }

        if (_importDigestBox is not null)
        {
            _importDigestBox.Text = _importManifestDigest;
        }

        UpdateStep1NextButtonState();
    }

    public void SetLicenseConsentChecked(bool accepted)
    {
        _licenseConsentChecked = accepted;
        if (_consentCheckBox is not null && _consentCheckBox.Checked != accepted)
        {
            _consentCheckBox.Checked = accepted;
        }

        UpdateStep1NextButtonState();
    }

    public bool TrySelectUsbCandidate(int diskNumber)
    {
        if (CurrentStep != MediaMakerWizardStep.SelectUsbDevice || _currentUsbScan is null || IsBusy)
        {
            return false;
        }

        MediaUsbCandidateViewModel? candidate = _currentUsbScan.Candidates.FirstOrDefault(c => c.DiskNumber == diskNumber);
        if (candidate is null || !candidate.IsEligible)
        {
            return false;
        }

        _selectedUsbDiskNumber = diskNumber;
        RenderStep2SelectUsb();
        return true;
    }

    public void RefreshUsbCandidates(string? bannerNotice = null)
    {
        if (IsBusy)
        {
            return;
        }

        _selectedUsbDiskNumber = null;
        _activeUsbPlan = null;
        _activeUsbLayout = null;
        ActiveFourDigitConfirm = null;
        _currentUsbScan = _backend.ScanUsbCandidates(_activeVerifiedPayload?.PayloadRootDirectory);
        RenderStep2SelectUsb(bannerNotice);
    }

    public void NotifyDeviceChanged()
    {
        if (IsBusy)
        {
            return;
        }

        if (CurrentStep == MediaMakerWizardStep.ConfirmWipe)
        {
            RefreshUsbCandidates("检测到外接存储设备列表发生变化，原有的清空确认已自动失效，请重新核对并点选目标 U 盘。");
        }
        else if (CurrentStep == MediaMakerWizardStep.SelectUsbDevice)
        {
            RefreshUsbCandidates("设备列表已随插拔自动刷新，请重新点选目标 U 盘。");
        }
    }

    public void AdvanceStepSynchronouslyForTest()
    {
        if (!Shell.NextButton.Enabled || IsBusy)
        {
            return;
        }

        switch (CurrentStep)
        {
            case MediaMakerWizardStep.PrepareSource:
                CompleteStep1Async().GetAwaiter().GetResult();
                break;
            case MediaMakerWizardStep.SelectUsbDevice:
                CompleteStep2AndEnterConfirmationAsync().GetAwaiter().GetResult();
                break;
            case MediaMakerWizardStep.ConfirmWipe:
                ExecuteUsbMediaWriteAsync().GetAwaiter().GetResult();
                break;
        }
    }

    public void RequestTrialReboot()
    {
        string reminderText =
            "即将重启电脑并进入 Windows 高级启动蓝色菜单，用于验证刚刚制作的救援 U 盘能否正常启动。\n\n" +
            "重启前请务必确认以下两件事：\n" +
            "1. 请先保存并关闭所有正在编辑的文档、表格和工作程序；\n" +
            "2. 若电脑开启了硬盘加密，请务必先把 48 位 BitLocker 恢复密钥抄写在纸上或保存到手机里（可在 https://aka.ms/myrecoverykey 查看）。\n\n" +
            "进入蓝色菜单后请选择“使用设备”启动 U 盘：进入救援界面后可直接点击主界面的“备份这台电脑”执行纯净离线备份，或在“更多工具”中点击“先检查，不改动硬盘”完成一次安全试启动。是否确认已保存工作并立即重启？";

        bool confirmed = ConfirmTrialRebootPromptOverride is not null
            ? ConfirmTrialRebootPromptOverride(reminderText)
            : MessageBox.Show(
                this,
                reminderText,
                "重启试启动前请先保存工作与恢复密钥",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.OK;

        if (!confirmed)
        {
            return;
        }

        try
        {
            _backend.RestartToAdvancedBootMenu();
        }
        catch (SysBackException sbEx)
        {
            RenderErrorScreen(sbEx.Error, completedDestructiveSteps: []);
        }
        catch (Exception ex)
        {
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.BootRepairRequired,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            }, completedDestructiveSteps: []);
        }
    }

    public string BuildOnePageRecoveryGuideText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine("             SysBack 一页离线救援与系统恢复说明");
        sb.AppendLine("============================================================");
        sb.AppendLine();
        sb.AppendLine("一、平时请妥善保管三样东西（建议分开存放）：");
        sb.AppendLine("  1. 存有系统备份文件的外置移动硬盘；");
        sb.AppendLine("  2. 本次制作并通过完整性核对的救援 U 盘；");
        sb.AppendLine("  3. 如果电脑开启了硬盘加密，请把 48 位 BitLocker 恢复密钥抄在纸上或存到手机");
        sb.AppendLine("     （登录 https://aka.ms/myrecoverykey 即可查询）。");
        sb.AppendLine();
        sb.AppendLine("二、如何从救援 U 盘启动电脑：");
        sb.AppendLine("  1. 将电脑彻底关机（笔记本请插上电源适配器），插入救援 U 盘与备份移动硬盘。");
        sb.AppendLine("  2. 按下开机键后立即连续轻按开机启动菜单键（常见品牌按键参考）：");
        sb.AppendLine("     • 联想 / 戴尔 / 技嘉 / 东芝：F12");
        sb.AppendLine("     • 华硕：F8 或 Esc");
        sb.AppendLine("     • 惠普：F9 或 Esc");
        sb.AppendLine("     • 微星 / 华擎：F11");
        sb.AppendLine("     • 笔记本若直接按无效，请尝试同时按住 Fn + 上述功能键。");
        sb.AppendLine("  3. 在启动菜单中选择带有“UEFI”字样的 U 盘名称并按回车进入救援界面。");
        sb.AppendLine("     （若列表里看不到 U 盘，请换一个机身直连的 USB 接口，不要经过扩展坞。）");
        sb.AppendLine();
        sb.AppendLine("三、推荐用法：纯净离线备份与试启动检测：");
        sb.AppendLine("  1. 【离线备份】进入救援界面首页后，直接点击“备份这台电脑”（启动后可拔出 U 盘再插移动硬盘），");
        sb.AppendLine("     在系统未运行的纯净状态下把当前电脑备份到移动硬盘、本机其他硬盘或同盘其他分区。");
        sb.AppendLine("  2. 【只读检测】如需验证已有备份与硬盘识别，可进入“更多工具”点击“演练检测（先检查，不改动硬盘）”，");
        sb.AppendLine("     看到“演练检查已完成（未对任何硬盘做改动）”后，退出关机并拔下 U 盘即可。");
        sb.AppendLine();
        sb.AppendLine("四、电脑损坏无法开机时的正式恢复步骤：");
        sb.AppendLine("  1. 从救援 U 盘启动后，点击首页“恢复这台电脑”。");
        sb.AppendLine("  2. 选择经过完整性核对的备份与目标电脑硬盘：");
        sb.AppendLine("     • 原硬盘完好、只想重装系统并保留其他资料分区：选择“只恢复 Windows（保留其他分区）”；");
        sb.AppendLine("     • 换上了全新的空白硬盘：选择“清空整块硬盘并恢复”。");
        sb.AppendLine("  3. 仔细核对确认页列出的清空与保留分区范围，按屏幕提示完成确认并等待恢复结束。");
        sb.AppendLine("  4. 屏幕显示“恢复写入完成，待首次启动确认”后，先关机并拔掉救援 U 盘与备份移动硬盘，");
        sb.AppendLine("     再单独按下开机键启动恢复后的系统，并双击桌面上的“恢复后检查”确认各项状态。");
        return sb.ToString();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (m.Msg == WmDeviceChange)
        {
            int eventCode = m.WParam.ToInt32();
            if (eventCode is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevnodesChanged)
            {
                NotifyDeviceChanged();
            }
        }
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        if (CurrentStep is MediaMakerWizardStep.PrepareSource or MediaMakerWizardStep.SelectUsbDevice or MediaMakerWizardStep.ConfirmWipe or MediaMakerWizardStep.Completed)
        {
            FocusSafeCancelButton();
        }
    }

    private static readonly string[] MediaWizardSteps = ["准备启动文件", "选择 U 盘", "确认制作"];

    private void RenderStep1PrepareSource(string? inlineNotice = null)
    {
        CurrentStep = MediaMakerWizardStep.PrepareSource;
        ActiveFourDigitConfirm = null;
        ActiveErrorControl = null;

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia;
        Shell.StepText = "第 1 / 3 步：准备救援启动文件";
        Shell.SetStepDefinitions(MediaWizardSteps, activeStepOneBased: 1);
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消(&C)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.BackButton.Text = "返回首页(&B)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        body.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "请选择救援启动文件的准备方式：",
            Margin = new Padding(0, 0, 0, 10)
        });

        // Card 1: Local Microsoft Startup Tools
        var localCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CardFillColor = !_useImportPayloadMode ? UiTheme.CardSelectedBack : UiTheme.CardBack,
            BorderColor = !_useImportPayloadMode ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
            LeftAccentColor = !_useImportPayloadMode ? UiTheme.BrandAccent : null,
            Padding = new Padding(18, 14, 16, 14),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 1
        };
        localCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var importCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CardFillColor = _useImportPayloadMode ? UiTheme.CardSelectedBack : UiTheme.CardBack,
            BorderColor = _useImportPayloadMode ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
            LeftAccentColor = _useImportPayloadMode ? UiTheme.BrandAccent : null,
            Padding = new Padding(18, 14, 16, 14),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 1
        };
        importCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _localBuildModeRadio = new RadioButton
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = _adkState.IsReady
                ? "使用本机已就绪的微软启动工具（推荐）"
                : "从微软官方地址自动下载并安装启动工具（推荐）",
            Checked = !_useImportPayloadMode,
            Margin = new Padding(0, 0, 0, 6)
        };
        _localBuildModeRadio.CheckedChanged += (_, _) =>
        {
            if (_localBuildModeRadio.Checked)
            {
                _useImportPayloadMode = false;
                localCard.CardFillColor = UiTheme.CardSelectedBack;
                localCard.BorderColor = UiTheme.CardSelectedBorder;
                localCard.LeftAccentColor = UiTheme.BrandAccent;
                importCard.CardFillColor = UiTheme.CardBack;
                importCard.BorderColor = UiTheme.CardBorder;
                importCard.LeftAccentColor = null;
                if (_importFieldsContainer is not null)
                {
                    _importFieldsContainer.Visible = false;
                }

                UpdateStep1NextButtonState();
            }
        };
        localCard.Controls.Add(_localBuildModeRadio);

        if (_adkState.IsReady)
        {
            localCard.Controls.Add(new StatusPillControl(
                "✓ 启动工具已就绪",
                StatusPillTone.Safe,
                "本机启动工具已就绪（升级软件新版本也无需重新下载），点击“下一步”选择 U 盘即可。")
            {
                Margin = new Padding(22, 2, 0, 2)
            });
        }
        else
        {
            HoverHelp.Bind(
                localCard,
                "约需下载 1.8 GB 并核对微软官方数字签名，统一保存在本机缓存目录（升级软件不重下，不会重启电脑）。",
                includeChildren: false);

            _consentCheckBox = new CheckBox
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                Text = "同意微软启动工具许可条款(&L)",
                Checked = _licenseConsentChecked,
                Margin = new Padding(22, 2, 0, 6)
            };
            HoverHelp.Bind(_consentCheckBox, "勾选即同意从微软官方地址下载并安装配套启动组件（约 1.8 GB，不重启电脑）。");
            _consentCheckBox.CheckedChanged += (_, _) =>
            {
                _licenseConsentChecked = _consentCheckBox.Checked;
                UpdateStep1NextButtonState();
            };
            localCard.Controls.Add(_consentCheckBox);

            var manualStepsBtn = new ModernButton(ModernButtonKind.Subtle)
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(104, 30),
                Padding = new Padding(10, 3, 10, 3),
                Margin = new Padding(22, 0, 0, 2),
                Text = "? 手动说明(&G)",
            };
            HoverHelp.Bind(manualStepsBtn, "查看无法联网时的离线准备与手动下载步骤。", includeChildren: false);
            manualStepsBtn.Click += (_, _) => ShowManualAdkInstructionsDialog();
            localCard.Controls.Add(manualStepsBtn);
        }

        body.Controls.Add(localCard);

        // Card 2: Import pre-built verified payload directory (fields collapsed until chosen so beginners aren't overwhelmed!)
        _importPayloadModeRadio = new RadioButton
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "导入另一台电脑已生成的救援文件目录（本机免下载）",
            Checked = _useImportPayloadMode,
            Margin = new Padding(0, 0, 0, 4)
        };

        _importFieldsContainer = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Visible = _useImportPayloadMode,
            Margin = new Padding(0, 4, 0, 0)
        };
        _importFieldsContainer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        _importPayloadModeRadio.CheckedChanged += (_, _) =>
        {
            if (_importPayloadModeRadio.Checked)
            {
                _useImportPayloadMode = true;
                localCard.CardFillColor = UiTheme.CardBack;
                localCard.BorderColor = UiTheme.CardBorder;
                localCard.LeftAccentColor = null;
                importCard.CardFillColor = UiTheme.CardSelectedBack;
                importCard.BorderColor = UiTheme.CardSelectedBorder;
                importCard.LeftAccentColor = UiTheme.BrandAccent;
                _importFieldsContainer.Visible = true;
                Shell.BodyPanel.PerformLayout();
                UpdateStep1NextButtonState();
            }
        };
        importCard.Controls.Add(_importPayloadModeRadio);

        var dirRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            Margin = new Padding(20, 2, 0, 6)
        };
        dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        dirRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        dirRow.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "启动文件目录：",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 6, 0)
        }, 0, 0);

        _importDirBox = new TextBox
        {
            Dock = DockStyle.Top,
            Text = _importDirectoryPath,
            AccessibleName = "救援启动文件目录路径",
            Margin = new Padding(0, 3, 6, 3)
        };
        _importDirBox.TextChanged += (_, _) =>
        {
            _importDirectoryPath = _importDirBox.Text.Trim();
            _useImportPayloadMode = true;
            if (_importPayloadModeRadio is { Checked: false })
            {
                _importPayloadModeRadio.Checked = true;
            }

            UpdateStep1NextButtonState();
        };
        dirRow.Controls.Add(_importDirBox, 1, 0);

        var browsePayloadBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(88, 30),
            Padding = new Padding(10, 3, 10, 3),
            Text = "浏览(&F)...",
        };
        browsePayloadBtn.Click += (_, _) => BrowseForImportPayloadDirectory();
        dirRow.Controls.Add(browsePayloadBtn, 2, 0);
        _importFieldsContainer.Controls.Add(dirRow);

        var digestRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Margin = new Padding(20, 0, 0, 2)
        };
        digestRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        digestRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        digestRow.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "64 位校验码：",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 6, 0)
        }, 0, 0);

        _importDigestBox = new TextBox
        {
            Dock = DockStyle.Top,
            MaxLength = 64,
            ImeMode = ImeMode.Disable,
            Text = _importManifestDigest,
            AccessibleName = "粘贴 64 位独立校验码",
            Margin = new Padding(0, 3, 0, 3)
        };
        _importDigestBox.TextChanged += (_, _) =>
        {
            _importManifestDigest = _importDigestBox.Text.Trim();
            _useImportPayloadMode = true;
            if (_importPayloadModeRadio is { Checked: false })
            {
                _importPayloadModeRadio.Checked = true;
            }

            UpdateStep1NextButtonState();
        };
        digestRow.Controls.Add(_importDigestBox, 1, 0);
        _importFieldsContainer.Controls.Add(digestRow);
        importCard.Controls.Add(_importFieldsContainer);

        body.Controls.Add(importCard);

        _step1StatusNoticeLabel = new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Visible = !string.IsNullOrWhiteSpace(inlineNotice),
            Text = inlineNotice ?? string.Empty,
            Margin = new Padding(0, 4, 0, 4)
        };
        body.Controls.Add(_step1StatusNoticeLabel);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();

        UpdateStep1NextButtonState();
        FocusSafeCancelButton();
    }

    private void RenderStep2SelectUsb(string? bannerNotice = null)
    {
        CurrentStep = MediaMakerWizardStep.SelectUsbDevice;
        ActiveFourDigitConfirm = null;
        ActiveErrorControl = null;

        _currentUsbScan ??= _backend.ScanUsbCandidates(_activeVerifiedPayload?.PayloadRootDirectory);

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia;
        Shell.StepText = "第 2 / 3 步：选择要制作成救援盘的 U 盘";
        Shell.SetStepDefinitions(MediaWizardSteps, activeStepOneBased: 2);
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消(&C)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.BackButton.Text = "上一步(&B)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "下一步(&N)";
        Shell.NextButton.Enabled = !IsBusy && IsSelectedUsbStillEligible();

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        if (!string.IsNullOrWhiteSpace(bannerNotice))
        {
            var noticeCard = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 8,
                CardFillColor = UiTheme.WarnBannerBack,
                BorderColor = UiTheme.WarnBannerBorder,
                LeftAccentColor = UiTheme.AmberAccent,
                Padding = new Padding(14, 8, 14, 8),
                Margin = new Padding(0, 0, 0, 10)
            };
            _step2NoticeLabel = new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.WarnBannerFore,
                BackColor = Color.Transparent,
                Text = $"[!] {bannerNotice}",
            };
            noticeCard.Controls.Add(_step2NoticeLabel);
            body.Controls.Add(noticeCard);
        }

        body.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            Text = "请点选一只空闲 U 盘（8 GB 以上，盘内原有文件将被清空）：",
            Margin = new Padding(0, 0, 0, 8)
        });

        if (_currentUsbScan.Candidates.Count == 0)
        {
            var emptyCard = new ModernCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                CardFillColor = UiTheme.CardBack,
                BorderColor = UiTheme.CardBorder,
                Padding = new Padding(16, 12, 16, 12),
                Margin = new Padding(0, 0, 0, 10)
            };
            emptyCard.Controls.Add(new Label
            {
                AutoSize = true,
                ForeColor = UiTheme.TextSecondary,
                BackColor = Color.Transparent,
                Text = "[!] 未检测到外接 U 盘。请插入一只空闲 U 盘后点击“刷新设备列表”。"
            });
            body.Controls.Add(emptyCard);
        }
        else
        {
            foreach (MediaUsbCandidateViewModel candidate in _currentUsbScan.Candidates)
            {
                body.Controls.Add(CreateUsbCandidateCard(candidate));
            }
        }

        var toolbar = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 8)
        };

        var refreshBtn = new ModernButton(ModernButtonKind.Secondary)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(132, 34),
            Padding = new Padding(12, 4, 12, 4),
            Margin = new Padding(0, 0, 8, 0),
            Text = "刷新设备列表(&R)",
        };
        refreshBtn.Click += (_, _) => RefreshUsbCandidates();
        toolbar.Controls.Add(refreshBtn);

        var toggleAdvBtn = new ModernButton(ModernButtonKind.Subtle)
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(132, 34),
            Padding = new Padding(12, 4, 12, 4),
            Text = _advancedExpanded ? "▼ 收起高级设置(&A)" : "▶ 高级设置(&A)",
        };
        toolbar.Controls.Add(toggleAdvBtn);
        body.Controls.Add(toolbar);

        var advPanel = CreateStep2AdvancedPanel();
        advPanel.Visible = _advancedExpanded;
        toggleAdvBtn.Click += (_, _) =>
        {
            _advancedExpanded = !_advancedExpanded;
            advPanel.Visible = _advancedExpanded;
            toggleAdvBtn.Text = _advancedExpanded ? "▼ 收起高级设置(&A)" : "▶ 高级设置(&A)";
        };
        body.Controls.Add(advPanel);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        FocusSafeCancelButton();
    }

    private void RenderStep3ConfirmWipe(MediaUsbCandidateViewModel candidate, UsbMediaLayoutPlan layout)
    {
        CurrentStep = MediaMakerWizardStep.ConfirmWipe;
        ActiveErrorControl = null;

        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia;
        Shell.StepText = "第 3 / 3 步：确认清空所选 U 盘";
        Shell.SetStepDefinitions(MediaWizardSteps, activeStepOneBased: 3);
        Shell.FooterPanel.Visible = true;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "取消(&C)";
        Shell.BackButton.Visible = true;
        Shell.BackButton.Enabled = true;
        Shell.BackButton.Text = "上一步(&B)";
        Shell.NextButton.Visible = true;
        Shell.NextButton.Text = "清空并制作(&W)";
        Shell.NextButton.Enabled = false;

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        // 1. Full-width soft rose rounded warning banner (Prototype 2)
        var warnBanner = new ModernCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 8,
            CardFillColor = UiTheme.DangerBannerBack,
            BorderColor = UiTheme.DangerBannerBorder,
            LeftAccentColor = UiTheme.DangerAccent,
            Padding = new Padding(18, 10, 16, 10),
            Margin = new Padding(0, 0, 0, 12)
        };
        warnBanner.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            ForeColor = UiTheme.DangerBannerFore,
            BackColor = Color.Transparent,
            Text = "[!] 所选 U 盘将被整盘清空，请先确认盘内没有重要照片、文档等个人资料。"
        });
        body.Controls.Add(warnBanner);

        // 2. Unified White Rounded Disk Layout Comparison Card (Prototype 2)
        var compareCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 1,
            RowCount = 3
        };
        compareCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        compareCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        compareCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        compareCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var beforeBar = new DiskLayoutBarControl
        {
            Dock = DockStyle.Top,
            BackColor = UiTheme.CardBack,
            Margin = new Padding(0, 0, 0, 8)
        };
        beforeBar.SetDiskLayout(
            $"写入前 · {candidate.DisplayTitle}",
            candidate.ExistingSegments);

        var divider = new Panel
        {
            Dock = DockStyle.Top,
            Height = 1,
            BackColor = UiTheme.DividerLine,
            Margin = new Padding(2, 2, 2, 10)
        };

        var afterSegments = new List<DiskBarSegmentViewModel>
        {
            new(
                "救援启动区（隐藏保护）",
                WindowsMediaMakerBackend.FormatBytes(layout.BootPartition.LengthBytes),
                Math.Max(1, layout.BootPartition.LengthBytes),
                DiskSegmentImpactKind.Updated)
        };
        if (layout.DataPartition is UsbPlannedPartition dataPart)
        {
            afterSegments.Add(new DiskBarSegmentViewModel(
                $"日常资料区 ({dataPart.FileSystem})",
                WindowsMediaMakerBackend.FormatBytes(dataPart.LengthBytes),
                Math.Max(1, dataPart.LengthBytes),
                DiskSegmentImpactKind.Updated));
        }

        var afterBar = new DiskLayoutBarControl
        {
            Dock = DockStyle.Top,
            BackColor = UiTheme.CardBack,
            Margin = Padding.Empty
        };
        afterBar.SetDiskLayout(
            layout.DataPartition.HasValue ? "写入后 · 新建双分区布局" : "写入后 · 新建救援启动布局",
            afterSegments);

        compareCard.Controls.Add(beforeBar, 0, 0);
        compareCard.Controls.Add(divider, 0, 1);
        compareCard.Controls.Add(afterBar, 0, 2);
        body.Controls.Add(compareCard);

        // 3. Keycap 4-Digit Confirmation Card (Prototype 2)
        var confirmControl = new FourDigitConfirmControl($"{candidate.DisplayTitle} · 序列号 {candidate.SerialSummary}")
        {
            Dock = DockStyle.Top,
            Margin = Padding.Empty
        };
        confirmControl.MatchStateChanged += (_, _) =>
        {
            Shell.NextButton.Enabled = !IsBusy && confirmControl.IsCodeMatched;
        };
        ActiveFourDigitConfirm = confirmControl;
        body.Controls.Add(confirmControl);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        FocusSafeCancelButton();
    }

    private OperationProgressControl RenderExecutingScreen(
        string headerStepText,
        string initialStageText,
        bool allowCancel,
        bool showUsbFormatPopupWarning = false)
    {
        CurrentStep = MediaMakerWizardStep.Executing;
        ActiveFourDigitConfirm = null;
        ActiveErrorControl = null;

        Shell.SetStepDefinitions(null, 0);
        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia;
        Shell.StepText = headerStepText;
        Shell.LockNavigationDuringWrite();
        Shell.NextButton.Enabled = false;
        Shell.NextButton.Visible = false;
        Shell.FooterPanel.Visible = allowCancel;
        Shell.CancelButton.Visible = allowCancel;
        Shell.CancelButton.Enabled = allowCancel;
        Shell.CancelButton.Text = "取消(&C)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var host = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            ColumnCount = 1
        };
        host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var progressControl = new OperationProgressControl
        {
            Dock = DockStyle.Top
        };
        progressControl.UpdateProgress(initialStageText, percent: 5, remainingEstimateText: null);
        host.Controls.Add(progressControl);

        if (showUsbFormatPopupWarning)
        {
            var popupGuardCard = new ModernCardTable
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                CardFillColor = UiTheme.DangerBannerBack,
                BorderColor = UiTheme.DangerBannerBorder,
                LeftAccentColor = UiTheme.DangerAccent,
                BorderWidth = 1.4f,
                Padding = new Padding(18, 14, 18, 14),
                Margin = new Padding(0, 6, 0, 0),
                ColumnCount = 1,
                RowCount = 2
            };
            popupGuardCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            popupGuardCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            popupGuardCard.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            popupGuardCard.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                Font = new Font(Font.FontFamily, Font.Size * 1.08f, FontStyle.Bold),
                ForeColor = UiTheme.DangerBannerFore,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 6),
                Text = "[!] 醒目提醒：若 Windows 弹出“使用驱动器中的光盘之前需要将其格式化”，请直接点【取消】！"
            }, 0, 0);

            popupGuardCard.Controls.Add(new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                ForeColor = UiTheme.DangerBannerFore,
                BackColor = Color.Transparent,
                Text = "重新划分 U 盘分区的那一瞬间，系统资源管理器偶尔会抢先弹出自带的格式化小窗口——千万不要点“格式化磁盘”，直接点【取消】或右上角【×】关掉它，等待上方进度走到 100% 即可。"
            }, 0, 1);

            host.Controls.Add(popupGuardCard);
        }

        Shell.BodyPanel.Controls.Add(host);
        Shell.BodyPanel.ResumeLayout();
        FocusSafeCancelButton();
        return progressControl;
    }

    private void RenderStep5Completed(MediaUsbCandidateViewModel usbSummary)
    {
        CurrentStep = MediaMakerWizardStep.Completed;
        ActiveFourDigitConfirm = null;
        ActiveErrorControl = null;

        Shell.SetStepDefinitions(null, 0);
        Shell.HeaderTitle = "[✓] 救援 U 盘制作完成";
        Shell.StepText = "已写入并完成整盘读回核对";
        Shell.FooterPanel.Visible = true;
        Shell.BackButton.Visible = false;
        Shell.NextButton.Visible = false;
        Shell.CancelButton.Visible = true;
        Shell.CancelButton.Enabled = true;
        Shell.CancelButton.Text = "返回首页(&H)";

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var heroCard = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 12,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.SafeBannerBorder,
            LeftAccentColor = UiTheme.EmeraldAccent,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0, 0, 0, 12),
            ColumnCount = 2,
            RowCount = 2
        };
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heroCard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var usbOkIcon = new FeatureIconBadge(FeatureIconKind.UsbDrive, size: 48)
        {
            Margin = new Padding(0, 2, 14, 0),
            Anchor = AnchorStyles.Left
        };
        heroCard.Controls.Add(usbOkIcon, 0, 0);
        heroCard.SetRowSpan(usbOkIcon, 2);

        heroCard.Controls.Add(new Label
        {
            AutoSize = true,
            Font = new Font(Font.FontFamily, Font.Size * 1.2f, FontStyle.Bold),
            ForeColor = UiTheme.TextPrimary,
            BackColor = Color.Transparent,
            Text = "救援 U 盘制作完成",
            Margin = new Padding(0, 0, 0, 6)
        }, 1, 0);

        var okPills = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            WrapContents = true,
            Margin = Padding.Empty
        };
        okPills.Controls.Add(new StatusPillControl("✓ 整盘读回校验通过", StatusPillTone.Safe, $"{usbSummary.DisplayTitle}（序列号 {usbSummary.SerialSummary}）") { Margin = new Padding(0, 0, 6, 4) });
        okPills.Controls.Add(new StatusPillControl(
            "💡 启动区隐藏保护 · 日常资料区可用",
            StatusPillTone.Brand,
            "1.0 GB 救援启动区已隐藏保护（防误删防病毒），此电脑中显示的盘符为平时可存普通文件的“日常资料区”。")
        {
            Margin = new Padding(0, 0, 0, 4)
        });
        heroCard.Controls.Add(okPills, 1, 1);
        body.Controls.Add(heroCard);

        var tileGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 4, 0, 8)
        };
        tileGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        tileGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

        var guideTile = new IconActionTileButton(
            FeatureIconKind.GuidePrint,
            "一页恢复说明(&P)",
            "预览、保存或打印一页纯中文离线救机说明（含各品牌电脑开机启动菜单键与试启动步骤）。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(180, 134),
            Margin = new Padding(0, 0, 8, 0)
        };
        guideTile.Click += (_, _) => OpenOnePageGuideDialog();

        var trialTile = new IconActionTileButton(
            FeatureIconKind.PowerRestart,
            "重启离线备份 / 试启动(&T)",
            "先提醒保存文档与 48 位 BitLocker 密钥，重启从救援 U 盘启动后，可在主界面直接点击“备份这台电脑”执行纯净离线备份，或在“更多工具”运行只读演练检测。")
        {
            Dock = DockStyle.Fill,
            MinimumSize = new Size(180, 134),
            IsRecommended = true,
            BadgeText = "推荐：立即离线备份",
            BadgeTone = StatusPillTone.Brand,
            Margin = new Padding(8, 0, 0, 0)
        };
        trialTile.Click += (_, _) => RequestTrialReboot();

        tileGrid.Controls.Add(guideTile, 0, 0);
        tileGrid.Controls.Add(trialTile, 1, 0);
        body.Controls.Add(tileGrid);

        Shell.BodyPanel.Controls.Add(body);
        Shell.BodyPanel.ResumeLayout();
        FocusSafeCancelButton();
    }

    private void RenderErrorScreen(SysBackError error, IReadOnlyList<string> completedDestructiveSteps)
    {
        CurrentStep = MediaMakerWizardStep.Failed;
        ActiveFourDigitConfirm = null;

        bool wasWriteStarted = completedDestructiveSteps.Count > 0 ||
                               error.Phase is OperationPhase.WriteStarted or OperationPhase.PartitionsReady or OperationPhase.FilesReadBack;

        UserErrorMessage formatted = ErrorMessageCatalog.Format(
            error,
            OperationKind.UsbMedia,
            wasWriteStarted: wasWriteStarted);

        if (completedDestructiveSteps.Count > 0)
        {
            IEnumerable<string> cleanSteps = completedDestructiveSteps.Select(s => SanitizeUiText(s) ?? s);
            string scopeSummary =
                $"该 U 盘原有分区已被破坏，不可直接用于启动恢复！已执行的改动范围：{string.Join("；", cleanSteps)}。" +
                "（您的电脑内置系统盘与外置备份硬盘均未受影响。）";
            formatted = formatted with { DiskModificationStatus = scopeSummary };
        }
        else if (!wasWriteStarted)
        {
            formatted = formatted with
            {
                DiskModificationStatus = "未对任何 U 盘或电脑硬盘执行清空或写入，盘内原有分区和文件均保持原样。"
            };
        }

        Shell.SetStepDefinitions(null, 0);
        Shell.HeaderTitle = UiTerminologyCatalog.AppHomeEntryMedia;
        Shell.StepText = "操作未能完成";
        Shell.FooterPanel.Visible = false;

        Shell.BodyPanel.SuspendLayout();
        Shell.BodyPanel.Controls.Clear();

        var errCtrl = new StructuredErrorControl(formatted)
        {
            Dock = DockStyle.Top
        };
        errCtrl.CancelOrReturnButton.Text = "返回首页(&H)";
        errCtrl.CancelOrReturnButton.Click += (_, _) => _onReturnHome();

        errCtrl.PrimaryActionButton.Text = "返回重新准备(&R)";
        errCtrl.PrimaryActionButton.Click += (_, _) =>
        {
            _adkState = _backend.DetectAdk();
            _selectedUsbDiskNumber = null;
            RenderStep1PrepareSource();
        };

        ActiveErrorControl = errCtrl;
        Shell.BodyPanel.Controls.Add(errCtrl);
        Shell.BodyPanel.ResumeLayout();
        errCtrl.FocusSafeDefaultButton(FindForm());
    }

    private Control CreateUsbCandidateCard(MediaUsbCandidateViewModel candidate)
    {
        bool isSelected = _selectedUsbDiskNumber == candidate.DiskNumber;
        var card = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = !candidate.IsEligible
                ? UiTheme.CardDisabledBack
                : isSelected
                    ? UiTheme.CardSelectedBack
                    : UiTheme.CardBack,
            BorderColor = isSelected ? UiTheme.CardSelectedBorder : UiTheme.CardBorder,
            LeftAccentColor = isSelected ? UiTheme.BrandAccent : null,
            BorderWidth = isSelected ? 1.6f : 1f,
            Padding = new Padding(18, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10),
            ColumnCount = 1,
            Cursor = candidate.IsEligible ? Cursors.Hand : Cursors.Default
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        if (candidate.IsEligible)
        {
            var radio = new RadioButton
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.TextPrimary,
                BackColor = Color.Transparent,
                Text = $"{candidate.DisplayTitle}（序列号 {candidate.SerialSummary}）",
                Checked = isSelected,
                Cursor = Cursors.Hand
            };
            radio.CheckedChanged += (_, _) =>
            {
                if (radio.Checked && _selectedUsbDiskNumber != candidate.DiskNumber)
                {
                    _selectedUsbDiskNumber = candidate.DiskNumber;
                    RenderStep2SelectUsb();
                }
            };
            card.Controls.Add(radio);
            var sub = new Label
            {
                AutoSize = true,
                ForeColor = UiTheme.TextSecondary,
                BackColor = Color.Transparent,
                Text = $"当前分区：{candidate.ExistingPartitionsSummary}",
                Margin = new Padding(22, 2, 0, 0),
                Cursor = Cursors.Hand
            };
            sub.Click += (_, _) => radio.Checked = true;
            card.Click += (_, _) => radio.Checked = true;
            card.Controls.Add(sub);
        }
        else
        {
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

            row.Controls.Add(new Label
            {
                AutoSize = true,
                Font = new Font(Font, FontStyle.Bold),
                ForeColor = UiTheme.TextSecondary,
                BackColor = Color.Transparent,
                Text = $"{candidate.DisplayTitle}（序列号 {candidate.SerialSummary}）",
                Margin = new Padding(0, 4, 8, 2)
            }, 0, 0);

            string reason = SanitizeUiText(candidate.RejectionReason) ?? "该设备包含受保护内容，已自动拦截清空。";
            row.Controls.Add(new StatusPillControl("🔒 已保护", StatusPillTone.Warning, $"拦截原因：{reason}")
            {
                Anchor = AnchorStyles.Right
            }, 1, 0);

            HoverHelp.Bind(card, $"已锁定保护（不可选）：{reason}", includeChildren: true);
            card.Controls.Add(row);
        }

        return card;
    }

    private Control CreateStep2AdvancedPanel()
    {
        var panel = new ModernCardTable
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardFillColor = UiTheme.CardBack,
            BorderColor = UiTheme.CardBorder,
            Padding = new Padding(16, 12, 16, 12),
            ColumnCount = 1
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        var dataPartCheck = new CheckBox
        {
            AutoSize = true,
            Text = "将 U 盘剩余空间创建为日常可用的资料分区（推荐，平时仍可存普通文件，但切勿把系统备份存到同一个 U 盘）",
            Checked = _createRemainingDataPartition,
            Margin = new Padding(0, 0, 0, 6)
        };
        dataPartCheck.CheckedChanged += (_, _) =>
        {
            _createRemainingDataPartition = dataPartCheck.Checked;
        };
        panel.Controls.Add(dataPartCheck);

        if (!_useImportPayloadMode)
        {
            var drvRow = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = true,
                Margin = new Padding(0, 2, 0, 6)
            };

            var drvLabel = new Label
            {
                AutoSize = true,
                Text = string.IsNullOrWhiteSpace(_optionalDriversDirectory)
                    ? "可选额外硬盘驱动：（默认不添加当前制作机的本地驱动，保持跨电脑通用）"
                    : $"已选额外硬盘驱动目录：{_optionalDriversDirectory}",
                Margin = new Padding(0, 6, 8, 0)
            };

            var pickDrvBtn = new ModernButton(ModernButtonKind.Secondary)
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(164, 30),
                Padding = new Padding(10, 3, 10, 3),
                Text = "选择已签名的驱动文件夹(&D)...",
            };
            pickDrvBtn.Click += (_, _) =>
            {
                using var picker = new DirectoryPickerDialog(
                    "选择包含硬件厂商已签名驱动的文件夹",
                    _backend.GetBrowsableLocalVolumes(),
                    _backend.CreateFileBrowserCallbacks(allowManagement: true),
                    initialRoot: null,
                    allowAppendSubfolderName: false);

                if (picker.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(picker.SelectedDirectoryPath))
                {
                    _optionalDriversDirectory = picker.SelectedDirectoryPath;
                    drvLabel.Text = $"已选额外硬盘驱动目录：{_optionalDriversDirectory}";
                }
            };

            drvRow.Controls.Add(drvLabel);
            drvRow.Controls.Add(pickDrvBtn);
            panel.Controls.Add(drvRow);

            var bootExCheck = new CheckBox
            {
                AutoSize = true,
                Text = "使用 2023 新版安全启动证书签名链（仅当目标电脑固件已撤销旧版 2011 证书时勾选）",
                Checked = _use2023BootSignature
            };
            bootExCheck.CheckedChanged += (_, _) => _use2023BootSignature = bootExCheck.Checked;
            panel.Controls.Add(bootExCheck);
        }
        else
        {
            panel.Controls.Add(new Label
            {
                AutoSize = true,
                Text = "说明：当前使用外部导入的救援启动文件目录，启动签名与内置驱动以生成该目录时的配置为准。"
            });
        }

        return panel;
    }

    private void UpdateStep1NextButtonState()
    {
        if (IsBusy)
        {
            Shell.NextButton.Enabled = false;
            return;
        }

        if (_useImportPayloadMode)
        {
            Shell.NextButton.Enabled =
                !string.IsNullOrWhiteSpace(_importDirectoryPath) &&
                BackupManifestSerializer.IsValidSha256Hex(_importManifestDigest.Trim().ToLowerInvariant());
        }
        else
        {
            Shell.NextButton.Enabled = _adkState.IsReady || _licenseConsentChecked;
        }
    }

    private bool IsSelectedUsbStillEligible() =>
        _selectedUsbDiskNumber is int sel &&
        _currentUsbScan is not null &&
        _currentUsbScan.Candidates.Any(c => c.DiskNumber == sel && c.IsEligible);

    private void HandleCancelClicked()
    {
        if (IsBusy)
        {
            _activeCts?.Cancel();
            return;
        }

        _onReturnHome();
    }

    private void HandleBackClicked()
    {
        if (IsBusy)
        {
            return;
        }

        switch (CurrentStep)
        {
            case MediaMakerWizardStep.PrepareSource:
                _onReturnHome();
                break;
            case MediaMakerWizardStep.SelectUsbDevice:
                _selectedUsbDiskNumber = null;
                _adkState = _backend.DetectAdk();
                RenderStep1PrepareSource();
                break;
            case MediaMakerWizardStep.ConfirmWipe:
                _selectedUsbDiskNumber = null;
                _activeUsbPlan = null;
                _activeUsbLayout = null;
                RenderStep2SelectUsb();
                break;
        }
    }

    private void HandleNextClicked()
    {
        if (IsBusy)
        {
            return;
        }

        switch (CurrentStep)
        {
            case MediaMakerWizardStep.PrepareSource:
                _ = CompleteStep1Async();
                break;
            case MediaMakerWizardStep.SelectUsbDevice:
                _ = CompleteStep2AndEnterConfirmationAsync();
                break;
            case MediaMakerWizardStep.ConfirmWipe:
                _ = ExecuteUsbMediaWriteAsync();
                break;
        }
    }

    private async Task CompleteStep1Async()
    {
        IsBusy = true;
        _activeCts = new CancellationTokenSource();

        try
        {
            if (_useImportPayloadMode)
            {
                OperationProgressControl progCtrl = RenderExecutingScreen(
                    "正在核对导入的救援启动文件",
                    "正在按 64 位校验码逐个核对文件完整性…",
                    allowCancel: true);
                progCtrl.UpdateDetailedProgress(
                    "正在逐个核对导入的救援启动文件…",
                    percent: 35,
                    bannerMode: ProgressBannerMode.ReadOnlyVerification);

                string cleanDigest = _importManifestDigest.Trim().ToLowerInvariant();
                _activeVerifiedPayload = await _backend
                    .ImportAndVerifyPayloadAsync(_importDirectoryPath, cleanDigest, _activeCts.Token)
                    .ConfigureAwait(true);
                _activeIndependentManifestDigest = cleanDigest;
            }
            else if (!_adkState.IsReady)
            {
                OperationProgressControl progCtrl = RenderExecutingScreen(
                    "正在下载并安装微软启动工具",
                    "正在连接微软官方地址（0%）…",
                    allowCancel: true);
                progCtrl.UpdateDetailedProgress(
                    "正在连接微软官方地址（0%）…",
                    percent: 0,
                    transferMetricsText: "准备建立加密连接",
                    bannerMode: ProgressBannerMode.NetworkDownload);

                var progress = new Progress<MediaPreparationProgress>(p =>
                    progCtrl.UpdateDetailedProgress(
                        p.StageText,
                        p.Percent,
                        transferMetricsText: p.TransferMetricsText,
                        timeEstimateOrElapsed: p.ElapsedOrEtaText,
                        stages: p.Stages,
                        bannerMode: p.IsNetworkDownload
                            ? ProgressBannerMode.NetworkDownload
                            : ProgressBannerMode.ReadOnlyVerification));

                _adkState = await _backend
                    .ProvisionAdkAsync(_licenseConsentChecked, progress, _activeCts.Token)
                    .ConfigureAwait(true);
                _activeVerifiedPayload = null;
                _activeIndependentManifestDigest = null;
            }

            IsBusy = false;
            _selectedUsbDiskNumber = null;
            _currentUsbScan = _backend.ScanUsbCandidates(_activeVerifiedPayload?.PayloadRootDirectory);
            RenderStep2SelectUsb();
        }
        catch (OperationCanceledException)
        {
            IsBusy = false;
            RenderStep1PrepareSource("[!] 已取消当前准备步骤，未运行后续操作。");
        }
        catch (SysBackException sbEx)
        {
            IsBusy = false;
            RenderErrorScreen(sbEx.Error, completedDestructiveSteps: []);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            }, completedDestructiveSteps: []);
        }
        finally
        {
            IsBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private async Task CompleteStep2AndEnterConfirmationAsync()
    {
        if (_selectedUsbDiskNumber is not int targetUsbDisk || _currentUsbScan is null)
        {
            return;
        }

        IsBusy = true;
        _activeCts = new CancellationTokenSource();

        try
        {
            if (!_useImportPayloadMode)
            {
                bool needsBuild = _activeVerifiedPayload is null ||
                                  !string.Equals(_builtPayloadDriversKey, _optionalDriversDirectory, StringComparison.OrdinalIgnoreCase) ||
                                  _builtPayload2023Key != _use2023BootSignature;

                if (needsBuild)
                {
                    OperationProgressControl progCtrl = RenderExecutingScreen(
                        "正在生成本机救援启动文件",
                        "正在打包救援启动环境（15%）…",
                        allowCancel: true);

                    var progress = new Progress<MediaPreparationProgress>(p =>
                        progCtrl.UpdateDetailedProgress(
                            p.StageText,
                            p.Percent,
                            transferMetricsText: p.TransferMetricsText,
                            timeEstimateOrElapsed: p.ElapsedOrEtaText,
                            stages: p.Stages,
                            bannerMode: ProgressBannerMode.ReadOnlyVerification));

                    _activeVerifiedPayload = await _backend
                        .BuildLocalPayloadAsync(
                            string.IsNullOrWhiteSpace(_optionalDriversDirectory) ? null : _optionalDriversDirectory,
                            _use2023BootSignature,
                            progress,
                            _activeCts.Token)
                        .ConfigureAwait(true);
                    _activeIndependentManifestDigest = _activeVerifiedPayload.Identity.PayloadManifestSha256;
                    _builtPayloadDriversKey = _optionalDriversDirectory;
                    _builtPayload2023Key = _use2023BootSignature;
                }
            }

            if (_activeVerifiedPayload is null)
            {
                throw new SysBackException(new SysBackError
                {
                    Id = SysBackErrorId.BackupInvalid,
                    Phase = OperationPhase.Verified,
                    Detail = "救援启动文件尚未就绪。"
                });
            }

            // Re-scan USB candidates right before building plan so payload source disk exclusion & fresh EnumerationId are bound!
            _currentUsbScan = _backend.ScanUsbCandidates(_activeVerifiedPayload.PayloadRootDirectory);
            MediaUsbCandidateViewModel? candidateVm = _currentUsbScan.Candidates.FirstOrDefault(c => c.DiskNumber == targetUsbDisk);
            DiskInfo? diskInfo = _currentUsbScan.Snapshot.Disks.FirstOrDefault(d => d.DiskNumber == targetUsbDisk);

            if (candidateVm is null || !candidateVm.IsEligible || diskInfo is null)
            {
                IsBusy = false;
                _selectedUsbDiskNumber = null;
                RenderStep2SelectUsb("所选 U 盘状态已发生变化或不再满足安全条件，请重新核对选择。");
                return;
            }

            var layoutReq = new UsbMediaLayoutRequest
            {
                DiskSizeBytes = diskInfo.SizeBytes,
                LogicalSectorSize = diskInfo.LogicalSectorSize ?? 512,
                PhysicalSectorSize = diskInfo.PhysicalSectorSize ?? 512,
                Fat32ClusterSizeBytes = 8192,
                PayloadFileSizes = _activeVerifiedPayload.Files.Select(f => f.SizeBytes).ToArray(),
                DataPartitionFileSystem = _createRemainingDataPartition ? _dataPartitionFileSystem : UsbDataFileSystem.None
            };

            LayoutResult<UsbMediaLayoutPlan> layoutEval = PartitionLayoutCalculator.CalculateUsbLayout(layoutReq);
            if (!layoutEval.IsSuccess)
            {
                throw new SysBackException(layoutEval.Error!);
            }

            PlanningEvaluationResult<OperationPlan> planEval = OperationPlanBuilder.BuildUsbMediaPlan(new UsbMediaPlanRequest
            {
                Snapshot = _currentUsbScan.Snapshot,
                CandidateUsbDiskNumber = targetUsbDisk,
                RunningProgramDiskNumbers = _currentUsbScan.RunningProgramDiskNumbers,
                TemporaryWorkingDiskNumbers = _currentUsbScan.TemporaryWorkingDiskNumbers,
                PayloadSourceDiskNumbers = _currentUsbScan.PayloadSourceDiskNumbers,
                AllDetectedBackups = _currentUsbScan.AllDetectedBackups,
                LayoutRequest = layoutReq
            });

            if (!planEval.IsSuccess)
            {
                throw new SysBackException(planEval.Error!);
            }

            _activeUsbLayout = layoutEval.Value!;
            _activeUsbPlan = planEval.Value!;
            IsBusy = false;
            RenderStep3ConfirmWipe(candidateVm, _activeUsbLayout);
        }
        catch (OperationCanceledException)
        {
            IsBusy = false;
            _selectedUsbDiskNumber = null;
            RenderStep2SelectUsb("已取消救援启动文件生成。");
        }
        catch (SysBackException sbEx)
        {
            IsBusy = false;
            RenderErrorScreen(sbEx.Error, completedDestructiveSteps: []);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.Verified,
                Detail = ex.Message
            }, completedDestructiveSteps: []);
        }
        finally
        {
            IsBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private async Task ExecuteUsbMediaWriteAsync()
    {
        if (_activeVerifiedPayload is null ||
            _activeUsbPlan is null ||
            _currentUsbScan is null ||
            _selectedUsbDiskNumber is not int targetUsbDisk ||
            ActiveFourDigitConfirm is not { IsCodeMatched: true })
        {
            return;
        }

        MediaUsbCandidateViewModel? usbSummary = _currentUsbScan.Candidates.FirstOrDefault(c => c.DiskNumber == targetUsbDisk);
        if (usbSummary is null)
        {
            return;
        }

        Confirmation confirmation;
        try
        {
            confirmation = ConfirmationManager.CreateConfirmation(
                _activeUsbPlan,
                _currentUsbScan.Snapshot,
                new ConfirmedSourceIdentity.MediaPayload(_activeVerifiedPayload.Identity));
        }
        catch (SysBackException sbEx)
        {
            RenderErrorScreen(sbEx.Error, completedDestructiveSteps: []);
            return;
        }

        IsBusy = true;
        _activeCts = new CancellationTokenSource();
        OperationProgressControl progCtrl = RenderExecutingScreen(
            "正在制作救援 U 盘并回读核对完整性",
            "正在清空前再次核对全部救援启动文件…",
            allowCancel: false,
            showUsbFormatPopupWarning: true);

        try
        {
            var writeProg = new Progress<UsbWriteProgress>(p =>
            {
                int pct = Math.Clamp((int)Math.Round(p.Fraction * 100.0), 0, 100);
                progCtrl.UpdateProgress(SanitizeUiText(p.StageText) ?? "正在写入并核对 U 盘…", pct, remainingEstimateText: null);
            });

            UsbMediaWriteResult result = await _backend.ExecuteUsbWriteAsync(
                _currentUsbScan.Snapshot,
                _activeVerifiedPayload,
                _activeIndependentManifestDigest,
                _activeUsbPlan,
                confirmation,
                writeProg,
                _activeCts.Token).ConfigureAwait(true);

            IsBusy = false;
            if (!result.Succeeded)
            {
                RenderErrorScreen(
                    result.Error ?? new SysBackError { Id = SysBackErrorId.BackupInvalid, Phase = result.FinalPhase, Detail = "U 盘制作未通过回读核对。" },
                    result.CompletedDestructiveSteps);
                return;
            }

            RenderStep5Completed(usbSummary);
        }
        catch (UsbMediaWriteException writeEx)
        {
            IsBusy = false;
            RenderErrorScreen(writeEx.Error, writeEx.CompletedDestructiveSteps);
        }
        catch (SysBackException sbEx)
        {
            IsBusy = false;
            RenderErrorScreen(sbEx.Error, completedDestructiveSteps: []);
        }
        catch (Exception ex)
        {
            IsBusy = false;
            RenderErrorScreen(new SysBackError
            {
                Id = SysBackErrorId.BackupInvalid,
                Phase = OperationPhase.WriteStarted,
                Detail = ex.Message
            }, completedDestructiveSteps: ["U 盘写入过程中发生未预期中断，原有分区可能已被改动"]);
        }
        finally
        {
            IsBusy = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private void BrowseForImportPayloadDirectory()
    {
        using var picker = new DirectoryPickerDialog(
            "选择另一台电脑已生成的救援启动文件目录",
            _backend.GetBrowsableLocalVolumes(),
            _backend.CreateFileBrowserCallbacks(allowManagement: true),
            initialRoot: _importDirectoryPath,
            allowAppendSubfolderName: false);

        if (picker.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(picker.SelectedDirectoryPath))
        {
            SetImportPayloadInputs(picker.SelectedDirectoryPath, _importManifestDigest);
            SelectImportExistingPayloadMode();
        }
    }

    private void ShowManualAdkInstructionsDialog()
    {
        string msg =
            "如果当前电脑无法联网，或自动下载遇到网络波动，您可以按以下任一方式准备：\n\n" +
            "方式一（推荐，本机完全免安装）：\n" +
            "• 在另一台装有微软启动工具的电脑上运行本软件生成“救援启动文件目录”及 64 位独立校验码，\n" +
            "  拷贝到本机后，在第 1 步选择“导入另一台电脑已经生成的救援启动文件目录”即可离线制作 U 盘。\n\n" +
            "方式二（手动从微软官网下载安装）：\n" +
            $"• 在有网电脑浏览器访问微软官方说明页：\n  {AdkProvisioningService.OfficialManualGuideUrl}\n" +
            "• 下载配套的 Windows 11 部署工具与启动环境附加组件安装包，安装时仅需勾选部署工具与启动环境两项，无需重启电脑。";

        MessageBox.Show(
            this,
            msg,
            "微软启动工具官方下载说明与离线准备方式",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void OpenOnePageGuideDialog()
    {
        using var dlg = new OnePageRecoveryGuideDialog(
            BuildOnePageRecoveryGuideText(),
            _backend.GetBrowsableLocalVolumes,
            () => _backend.CreateFileBrowserCallbacks(allowManagement: true));
        dlg.ShowDialog(this);
    }

    private void FocusSafeCancelButton()
    {
        Form? hostForm = FindForm();
        Shell.ApplyConfirmationPageSafety(hostForm);

        Control child = Shell.CancelButton;
        Control? parent = child.Parent;
        while (parent is not null)
        {
            if (parent is ContainerControl container)
            {
                container.ActiveControl = child;
                child = container;
            }

            parent = parent.Parent;
        }

        Shell.CancelButton.Select();
    }

    private static string? SanitizeUiText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        string text = raw;
        foreach (string term in UiTerminologyCatalog.ForbiddenMainUiTerms)
        {
            text = text.Replace(term, "启动配置", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }
}
