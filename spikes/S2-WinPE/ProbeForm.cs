using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;

namespace S2WinPeProbe;

internal sealed class ProbeForm : Form
{
    private readonly bool _autoRunInWinPe;
    private readonly Label _statusLabel;
    private readonly ListBox _logBox;
    private readonly Button _cancelButton;
    private readonly Button _nextButton;
    private readonly System.Windows.Forms.Timer _startupTimer;

    public ProbeForm(bool autoRunInWinPe)
    {
        _autoRunInWinPe = autoRunInWinPe;

        Text = "SysBack 救援环境验证（S2）— 简体中文与高分屏核验";
        Size = new Size(980, 680);
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = Color.FromArgb(248, 250, 252);

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(24)
        };
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var titleLabel = new Label
        {
            Text = "欢迎使用系统恢复环境（S2 运行环境技术验证）",
            Font = new Font(Font.FontFamily, 16f, FontStyle.Bold, GraphicsUnit.Point),
            ForeColor = Color.FromArgb(15, 23, 42),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8)
        };

        _statusLabel = new Label
        {
            Text = "正在准备检查窗口渲染、中文字体、存储管理接口、加密卷解锁与镜像引擎……",
            ForeColor = Color.FromArgb(51, 65, 85),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 12)
        };

        var previewPanel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Padding = new Padding(16),
            BorderStyle = BorderStyle.FixedSingle
        };

        _logBox = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            IntegralHeight = false
        };
        _logBox.Items.Add("中文排版样本：只恢复 Windows（保留其他分区） | 清空整块硬盘并恢复 | 先检查，不改动硬盘");
        _logBox.Items.Add("磁盘图例样本：[将被清空]  [将被更新]  [保持不变] —— 不只依靠颜色区分状态");
        previewPanel.Controls.Add(_logBox);

        var footerFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Margin = new Padding(0, 16, 0, 0)
        };

        _cancelButton = new Button
        {
            Text = "取消并返回（默认焦点）",
            AutoSize = true,
            Padding = new Padding(14, 6, 14, 6),
            BackColor = Color.White
        };
        _cancelButton.Click += (_, _) => Close();

        _nextButton = new Button
        {
            Text = "下一步",
            AutoSize = true,
            Enabled = false,
            Padding = new Padding(14, 6, 14, 6),
            Margin = new Padding(0, 0, 12, 0)
        };

        footerFlow.Controls.Add(_cancelButton);
        footerFlow.Controls.Add(_nextButton);

        rootLayout.Controls.Add(titleLabel, 0, 0);
        rootLayout.Controls.Add(_statusLabel, 0, 1);
        rootLayout.Controls.Add(previewPanel, 0, 2);
        rootLayout.Controls.Add(footerFlow, 0, 3);
        Controls.Add(rootLayout);

        CancelButton = _cancelButton;
        ActiveControl = _cancelButton;

        _startupTimer = new System.Windows.Forms.Timer { Interval = 450 };
        _startupTimer.Tick += OnStartupTimerTick;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _cancelButton.Focus();
        if (_autoRunInWinPe)
        {
            _startupTimer.Start();
        }
    }

    private async void OnStartupTimerTick(object? sender, EventArgs e)
    {
        _startupTimer.Stop();
        string? outDir = null;
        try
        {
            string backupRoot = ProbeRunner.FindBackupStoreRoot();
            outDir = Path.Combine(backupRoot, "S2Out");
            Directory.CreateDirectory(outDir);

            Application.DoEvents();
            SaveScreenshots(outDir, "initial");

            Dictionary<string, object?> report = await Task.Run(() =>
                ProbeRunner.ExecuteAllChecks(this, msg =>
                {
                    if (IsHandleCreated)
                    {
                        BeginInvoke(() =>
                        {
                            _statusLabel.Text = msg;
                            _logBox.Items.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
                            _logBox.TopIndex = Math.Max(0, _logBox.Items.Count - 1);
                        });
                    }
                }));

            _statusLabel.Text = "S2 全部八项检查已完成，正在保存截图与脱敏报告……";
            _logBox.Items.Add("全部检查已完成，即将安全退出测试程序。");
            Application.DoEvents();

            SaveScreenshots(outDir, "finished");

            string jsonPath = Path.Combine(outDir, "s2-report.json");
            string json = JsonSerializer.Serialize(
                report,
                new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
            await File.WriteAllTextAsync(jsonPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Program.ExitCode = 0;
        }
        catch (Exception ex)
        {
            Program.ExitCode = 1;
            if (outDir != null)
            {
                try
                {
                    File.WriteAllText(Path.Combine(outDir, "s2-error.txt"), ex.ToString(), Encoding.UTF8);
                }
                catch
                {
                    // Ignore
                }
            }
        }
        finally
        {
            Close();
        }
    }

    private void SaveScreenshots(string outDir, string tag)
    {
        using (var formBmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
        {
            DrawToBitmap(formBmp, new Rectangle(0, 0, Width, Height));
            formBmp.Save(Path.Combine(outDir, $"window-drawtobitmap-{tag}.png"), ImageFormat.Png);
        }

        Rectangle bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1024, 768);
        using var screenBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(screenBmp))
        {
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }

        screenBmp.Save(Path.Combine(outDir, $"screen-capture-{tag}.png"), ImageFormat.Png);
    }
}
