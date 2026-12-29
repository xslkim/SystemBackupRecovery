using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using SysBack.App;
using SysBack.App.PostRestore;
using SysBack.Core.Devices;
using SysBack.Core.Text;
using SysBack.RE.Shell;
using SysBack.Windows.Boot;
using Xunit;

namespace SysBack.UI.Tests.PostRestore;

public sealed class PostRestoreCheckTests
{
    [Fact]
    public void Architecture_WindowsAndReAssemblies_NeverReferenceApp_AndPostRestoreHasNoOneDriveLogic()
    {
        Assembly windowsAsm = typeof(WinReProvisioningState).Assembly;
        Assembly reAsm = typeof(ReMainForm).Assembly;

        Assert.DoesNotContain(
            windowsAsm.GetReferencedAssemblies(),
            r => string.Equals(r.Name, "SysBack.App", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(
            reAsm.GetReferencedAssemblies(),
            r => string.Equals(r.Name, "SysBack.App", StringComparison.OrdinalIgnoreCase));

        Assembly appAsm = typeof(MainForm).Assembly;
        Type[] postRestoreTypes = appAsm.GetTypes()
            .Where(t => t.Namespace is not null && t.Namespace.StartsWith("SysBack.App.PostRestore", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(postRestoreTypes);
        foreach (Type t in postRestoreTypes)
        {
            Assert.DoesNotContain("OneDrive", t.FullName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CloudSync", t.FullName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            foreach (MemberInfo m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                Assert.DoesNotContain("OneDrive", m.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("CloudSync", m.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void AppStartupArguments_AcceptsPostRestoreTask_AndRejectsAutoConfirmFlags()
    {
        Assert.True(AppStartupArguments.TryParse(["--task", "post-restore"], out AppLaunchTask task1, out string? err1));
        Assert.Equal(AppLaunchTask.PostRestore, task1);
        Assert.Null(err1);

        Assert.True(AppStartupArguments.TryParse(["--task=post-restore"], out AppLaunchTask task2, out _));
        Assert.Equal(AppLaunchTask.PostRestore, task2);

        Assert.False(AppStartupArguments.TryParse(["--yes"], out _, out string? badErr));
        Assert.NotNull(badErr);
    }

    [Theory]
    [InlineData(WinReProvisioningState.Configured, "[✓]", false)]
    [InlineData(WinReProvisioningState.PendingEnable, "[!]", true)]
    [InlineData(WinReProvisioningState.Missing, "[!]", false)]
    [InlineData(WinReProvisioningState.Failed, "[✕]", true)]
    public void PostRestoreInspectorAndForm_CoverAllFourWinReStates_NoForbiddenJargon_AndScale100And200(
        WinReProvisioningState sampleWinReState,
        string expectedBadgePrefix,
        bool expectEnableButtonVisible)
    {
        RunOnSta(() =>
        {
            foreach (float scale in new[] { 1.0f, 2.0f })
            {
                var probe = new FakePostRestoreProbe
                {
                    Observation = new PostRestoreRawObservation(
                        IsNormalWindowsNotWinPe: true,
                        IsUefiBoot: true,
                        IsSecureBootEnabled: true,
                        ActualWindowsDriveLetter: "C:",
                        WinReState: sampleWinReState,
                        WinReRawNote: $"Sample state {sampleWinReState}",
                        SystemVolumeBitLockerState: BitLockerState.NotEncrypted),
                    Context = new PostRestoreContext
                    {
                        ExpectedWindowsDriveLetter = "C:",
                        RestoreMode = "ModeB",
                        RestoredUtc = new DateTimeOffset(2026, 12, 30, 2, 0, 0, TimeSpan.Zero),
                        OfflineWinReState = sampleWinReState,
                        SourceWasBitLockerEncrypted = true
                    }
                };

                var inspector = new PostRestoreInspector(probe);
                PostRestoreInspectionReport report = inspector.Inspect();

                Assert.Equal(sampleWinReState, report.WinReState);
                Assert.StartsWith(expectedBadgePrefix, report.WinReCard.BadgeText, StringComparison.Ordinal);
                Assert.True(report.IsDriveLetterMatched);
                Assert.Contains("BitLocker", report.BitLockerCard.SummaryText + report.BitLockerCard.NextStepAdvice, StringComparison.Ordinal);
                Assert.DoesNotContain("OneDrive", report.BootCard.SummaryText + report.WinReCard.SummaryText + report.BitLockerCard.SummaryText, StringComparison.OrdinalIgnoreCase);

                using var form = new PostRestoreCheckForm(inspector);
                form.Size = new Size(1024, 768);
                if (scale > 1.0f)
                {
                    form.Font = new Font(form.Font.FontFamily, form.Font.Size * scale);
                }

                form.Show();
                Application.DoEvents();

                // Default focus MUST be on Close button, AcceptButton null
                Assert.Null(form.AcceptButton);
                Assert.Same(form.CloseButton, GetLeafActiveControl(form));
                Assert.Equal(expectEnableButtonVisible, form.EnableWinReButton.Visible);

                AssertNoForbiddenTermsInVisibleControls(form);
            }
        });
    }

    [Fact]
    public void PostRestoreInspector_DetectsDriveLetterMismatch_AndPendingEnableCanTransitionToConfigured()
    {
        RunOnSta(() =>
        {
            var probe = new FakePostRestoreProbe
            {
                Observation = new PostRestoreRawObservation(
                    IsNormalWindowsNotWinPe: true,
                    IsUefiBoot: true,
                    IsSecureBootEnabled: false,
                    ActualWindowsDriveLetter: "D:",
                    WinReState: WinReProvisioningState.PendingEnable,
                    WinReRawNote: "Staged winre.wim awaiting enable",
                    SystemVolumeBitLockerState: BitLockerState.Unlocked),
                Context = new PostRestoreContext
                {
                    ExpectedWindowsDriveLetter = "C:",
                    RestoreMode = "ModeB",
                    RestoredUtc = DateTimeOffset.UtcNow,
                    OfflineWinReState = WinReProvisioningState.PendingEnable,
                    SourceWasBitLockerEncrypted = false
                }
            };

            var inspector = new PostRestoreInspector(probe);
            PostRestoreInspectionReport mismatchReport = inspector.Inspect();
            Assert.False(mismatchReport.IsDriveLetterMatched);
            Assert.Equal(PostRestoreCardSeverity.ActionNeeded, mismatchReport.DriveLetterCard.Severity);
            Assert.Contains("D:", mismatchReport.DriveLetterCard.SummaryText, StringComparison.Ordinal);
            Assert.Contains("C:", mismatchReport.DriveLetterCard.SummaryText, StringComparison.Ordinal);

            using var form = new PostRestoreCheckForm(inspector);
            form.Show();
            Application.DoEvents();

            Assert.True(form.EnableWinReButton.Visible);
            form.TriggerEnableWinReForTest();
            Application.DoEvents();

            Assert.Equal(1, probe.EnableWinReCallCount);
            Assert.Equal(WinReProvisioningState.Configured, form.LatestReport.WinReState);
            Assert.False(form.EnableWinReButton.Visible);
        });
    }

    [Fact]
    public void ReAgentXmlParser_ClassifiesConfiguredPendingMissingAndMalformedSamplesWithoutLocalizedText()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SysBackT45Xml_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Configured (InstallState="1" and non-zero WinreBCD)
            string xmlConfigured = Path.Combine(tempDir, "ReAgent_Configured.xml");
            File.WriteAllText(xmlConfigured, """
                <?xml version='1.0' encoding='utf-8'?>
                <WindowsRE version="2.0">
                  <WinreBCD id="{11111111-2222-3333-4444-555555555555}"/>
                  <ImageLocation path="\Recovery\WindowsRE" id="0" offset="1048576" guid="{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}"/>
                  <InstallState state="1"/>
                </WindowsRE>
                """);
            Assert.Equal(
                WinReProvisioningState.Configured,
                WindowsPostRestoreProbe.EvaluateWinReStateFromFiles(xmlConfigured, stagedWinReWimExists: false, contextHint: null));

            // 2. PendingEnable (InstallState="0" with staged Winre.wim or non-zero ImageLocation guid)
            string xmlPending = Path.Combine(tempDir, "ReAgent_Pending.xml");
            File.WriteAllText(xmlPending, """
                <?xml version='1.0' encoding='utf-8'?>
                <WindowsRE version="2.0">
                  <WinreBCD id="{00000000-0000-0000-0000-000000000000}"/>
                  <ImageLocation path="" id="0" offset="0" guid="{00000000-0000-0000-0000-000000000000}"/>
                  <InstallState state="0"/>
                </WindowsRE>
                """);
            Assert.Equal(
                WinReProvisioningState.PendingEnable,
                WindowsPostRestoreProbe.EvaluateWinReStateFromFiles(xmlPending, stagedWinReWimExists: true, contextHint: null));

            // 3. Missing (InstallState="0", zero GUIDs, no staged Winre.wim)
            Assert.Equal(
                WinReProvisioningState.Missing,
                WindowsPostRestoreProbe.EvaluateWinReStateFromFiles(xmlPending, stagedWinReWimExists: false, contextHint: null));

            // 4. Failed (malformed XML or explicit Failed contextHint)
            string xmlCorrupt = Path.Combine(tempDir, "ReAgent_Corrupt.xml");
            File.WriteAllText(xmlCorrupt, "<WindowsRE><broken");
            Assert.Equal(
                WinReProvisioningState.Failed,
                WindowsPostRestoreProbe.EvaluateWinReStateFromFiles(xmlCorrupt, stagedWinReWimExists: false, contextHint: null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void AssertNoForbiddenTermsInVisibleControls(Control root)
    {
        var stack = new Stack<Control>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Control current = stack.Pop();
            if (!current.Visible)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(current.Text))
            {
                IReadOnlyList<string> bad = UiTerminologyCatalog.FindForbiddenMainUiTerms(current.Text);
                Assert.True(
                    bad.Count == 0,
                    $"Control '{current.GetType().Name}' contains forbidden technical term(s) [{string.Join(", ", bad)}] in text: '{current.Text}'");
            }

            foreach (Control child in current.Controls)
            {
                stack.Push(child);
            }
        }
    }

    private static Control? GetLeafActiveControl(ContainerControl container)
    {
        Control? active = container.ActiveControl;
        while (active is ContainerControl nested && nested.ActiveControl is not null)
        {
            active = nested.ActiveControl;
        }

        return active;
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new InvalidOperationException("STA UI test execution failed.", failure);
        }
    }

    private sealed class FakePostRestoreProbe : IPostRestoreProbe
    {
        public required PostRestoreRawObservation Observation { get; set; }

        public PostRestoreContext? Context { get; set; }

        public int EnableWinReCallCount { get; private set; }

        public PostRestoreContext? TryLoadDeployedContext() => Context;

        public PostRestoreRawObservation ObserveCurrentSystem() => Observation;

        public (bool Succeeded, int ExitCode, string Message) TryEnableWinRe()
        {
            EnableWinReCallCount++;
            Observation = Observation with { WinReState = WinReProvisioningState.Configured };
            if (Context is not null)
            {
                Context = Context with { OfflineWinReState = WinReProvisioningState.Configured };
            }

            return (true, 0, "已成功启用 Windows 自带的恢复功能。");
        }
    }
}
