using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Xunit;

namespace SysBack.UI.Tests.Architecture;

public sealed class ReArchitectureTests
{
    [Fact]
    public void Re_AssemblyDoesNotReferenceVssAssemblies()
    {
        var violations = Assembly.Load("SysBack.RE")
            .GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.Contains("Vss", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void Re_ContainsNoPInvokeIntoVssNativeModule()
    {
        var location = Assembly.Load("SysBack.RE").Location;
        Assert.False(string.IsNullOrEmpty(location));

        using var stream = File.OpenRead(location);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var violations = new List<string>();

        foreach (var handle in reader.MethodDefinitions)
        {
            var definition = reader.GetMethodDefinition(handle);
            if ((definition.Attributes & MethodAttributes.PinvokeImpl) == 0)
            {
                continue;
            }

            var import = definition.GetImport();
            var moduleName = reader.GetString(reader.GetModuleReference(import.Module).Name);
            if (moduleName.Contains("vss", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"{reader.GetString(definition.Name)} -> {moduleName}");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Re_ProjectFileDoesNotReferenceVssComponents()
    {
        var projectPath = Path.Combine(FindRepositoryRoot(), "src", "SysBack.RE", "SysBack.RE.csproj");
        var document = XDocument.Load(projectPath);
        var violations = new List<string>();

        foreach (var element in document.Descendants().Where(element =>
                     element.Name.LocalName is "ProjectReference" or "Reference" or "PackageReference"
                         or "FrameworkReference" or "Content" or "None" or "NativeReference"))
        {
            foreach (var attribute in element.Attributes().Where(attribute =>
                         attribute.Name.LocalName is "Include" or "HintPath"))
            {
                if (attribute.Value.Contains("vss", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{element.Name.LocalName} {attribute.Name.LocalName}={attribute.Value}");
                }
            }
        }

        Assert.Empty(violations);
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
