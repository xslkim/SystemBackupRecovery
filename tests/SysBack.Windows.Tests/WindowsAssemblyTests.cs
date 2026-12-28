using System.Reflection;
using System.Xml.Linq;
using Xunit;

namespace SysBack.Windows.Tests;

public sealed class WindowsAssemblyTests
{
    [Fact]
    public void WindowsAssembly_Loads()
    {
        var assembly = Assembly.Load("SysBack.Windows");

        Assert.Equal("SysBack.Windows", assembly.GetName().Name);
    }

    [Fact]
    public void WindowsProject_ReferencesCore()
    {
        var projectPath = Path.Combine(FindRepositoryRoot(), "src", "SysBack.Windows", "SysBack.Windows.csproj");
        var document = XDocument.Load(projectPath);
        var references = document.Descendants()
            .Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => element.Attribute("Include")?.Value ?? string.Empty)
            .ToArray();

        Assert.Contains(references, reference =>
            reference.EndsWith("SysBack.Core.csproj", StringComparison.OrdinalIgnoreCase));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SysBack.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("SysBack.slnx not found above the test output directory.");
    }
}
