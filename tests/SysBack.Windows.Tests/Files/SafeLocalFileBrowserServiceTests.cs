using SysBack.Windows.Files;
using Xunit;

namespace SysBack.Windows.Tests.Files;

public sealed class SafeLocalFileBrowserServiceTests
{
    [Fact]
    public void ListCreateRenameDelete_WorksForNormalFilesAndFolders_RespectsHiddenToggle_AndBlocksUnsafeTargets()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "SysBackFileBrowserTest_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(sandbox);

        try
        {
            string visibleDir = Path.Combine(sandbox, "中文目录");
            string hiddenDir = Path.Combine(sandbox, "隐藏目录");
            string visibleFile = Path.Combine(sandbox, "说明.txt");
            string hiddenFile = Path.Combine(sandbox, "secret.dat");

            Directory.CreateDirectory(visibleDir);
            Directory.CreateDirectory(hiddenDir);
            File.SetAttributes(hiddenDir, FileAttributes.Directory | FileAttributes.Hidden);
            File.WriteAllText(visibleFile, "hello sysback");
            File.WriteAllText(hiddenFile, "hidden");
            File.SetAttributes(hiddenFile, FileAttributes.Hidden);

            // 1. Default listing hides hidden items and includes both directories and files
            IReadOnlyList<LocalFileBrowserEntry> normalList = SafeLocalFileBrowserService.ListEntriesSafe(sandbox, includeHiddenAndSystem: false);
            Assert.Equal(2, normalList.Count);
            Assert.True(normalList[0].IsDirectory);
            Assert.Equal("中文目录", normalList[0].Name);
            Assert.False(normalList[1].IsDirectory);
            Assert.Equal("说明.txt", normalList[1].Name);
            Assert.True(normalList[1].SizeBytes > 0);

            // 2. Include hidden toggle exposes hidden directory and file
            IReadOnlyList<LocalFileBrowserEntry> allList = SafeLocalFileBrowserService.ListEntriesSafe(sandbox, includeHiddenAndSystem: true);
            Assert.Equal(4, allList.Count);
            Assert.Contains(allList, e => e.Name == "隐藏目录" && e.IsHiddenOrSystem);
            Assert.Contains(allList, e => e.Name == "secret.dat" && e.IsHiddenOrSystem);

            // 3. Create new directory
            LocalFileBrowserResult created = SafeLocalFileBrowserService.CreateDirectorySafe(sandbox, "新建备份目录");
            Assert.True(created.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(sandbox, "新建备份目录")));

            // Invalid name rejected
            Assert.False(SafeLocalFileBrowserService.CreateDirectorySafe(sandbox, @"bad\name").Succeeded);
            Assert.False(SafeLocalFileBrowserService.CreateDirectorySafe(sandbox, "..").Succeeded);

            // 4. Rename file and directory
            LocalFileBrowserResult renamedFile = SafeLocalFileBrowserService.RenameEntrySafe(visibleFile, "说明-已改名.txt");
            Assert.True(renamedFile.Succeeded);
            Assert.True(File.Exists(Path.Combine(sandbox, "说明-已改名.txt")));
            Assert.False(File.Exists(visibleFile));

            LocalFileBrowserResult renamedDir = SafeLocalFileBrowserService.RenameEntrySafe(created.ResultPath!, "备份归档");
            Assert.True(renamedDir.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(sandbox, "备份归档")));

            // 5. Delete file and directory
            LocalFileBrowserResult delFile = SafeLocalFileBrowserService.DeleteEntrySafe(renamedFile.ResultPath!, isDirectory: false);
            Assert.True(delFile.Succeeded);
            Assert.False(File.Exists(renamedFile.ResultPath!));

            File.WriteAllText(Path.Combine(renamedDir.ResultPath!, "child.txt"), "nested");
            LocalFileBrowserResult delDir = SafeLocalFileBrowserService.DeleteEntrySafe(renamedDir.ResultPath!, isDirectory: true);
            Assert.True(delDir.Succeeded);
            Assert.False(Directory.Exists(renamedDir.ResultPath!));

            // 6. Safety guards: refuse drive roots and protected OS root directories
            Assert.False(SafeLocalFileBrowserService.DeleteEntrySafe(@"C:\", isDirectory: true).Succeeded);
            Assert.False(SafeLocalFileBrowserService.DeleteEntrySafe(@"C:\Windows", isDirectory: true).Succeeded);
            Assert.False(SafeLocalFileBrowserService.RenameEntrySafe(@"C:\Windows", "WindowsOld").Succeeded);
            Assert.False(SafeLocalFileBrowserService.DeleteEntrySafe(@"C:\EFI", isDirectory: true).Succeeded);
        }
        finally
        {
            if (Directory.Exists(sandbox))
            {
                foreach (string f in Directory.EnumerateFiles(sandbox, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                foreach (string d in Directory.EnumerateDirectories(sandbox, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(d, FileAttributes.Normal);
                }

                Directory.Delete(sandbox, recursive: true);
            }
        }
    }
}
