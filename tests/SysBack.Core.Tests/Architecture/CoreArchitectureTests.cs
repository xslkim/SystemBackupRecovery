using System.Reflection;
using SysBack.Core.Diagnostics;
using Xunit;

namespace SysBack.Core.Tests.Architecture;

public sealed class CoreArchitectureTests
{
    private static readonly string[] ForbiddenAssemblyPrefixes =
    [
        "System.Windows.Forms",
        "System.Drawing",
        "PresentationCore",
        "PresentationFramework",
        "WindowsBase",
        "System.Management",
        "Microsoft.Management.Infrastructure",
        "Microsoft.Win32.Registry",
        "Microsoft.Win32.SystemEvents",
        "System.ServiceProcess",
        "System.DirectoryServices",
        "System.Runtime.WindowsRuntime",
        "SysBack.Windows",
        "SysBack.UI",
        "SysBack.Vss",
        "SysBack.App",
        "SysBack.RE",
    ];

    private static Assembly CoreAssembly => typeof(SysBackError).Assembly;

    [Fact]
    public void Core_DoesNotReferenceWindowsSpecificOrAppAssemblies()
    {
        var violations = CoreAssembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => ForbiddenAssemblyPrefixes.Any(
                prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void Core_ContainsNoPInvokeDeclarations()
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                   BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var violations = new List<string>();

        foreach (var type in CoreAssembly.GetTypes())
        {
            foreach (var method in type.GetMethods(flags))
            {
                if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                {
                    violations.Add($"{type.FullName}.{method.Name}");
                }

                if (method.GetCustomAttributesData().Any(attribute =>
                        attribute.AttributeType.FullName is "System.Runtime.InteropServices.DllImportAttribute"
                            or "System.Runtime.InteropServices.LibraryImportAttribute"))
                {
                    violations.Add($"{type.FullName}.{method.Name}");
                }
            }
        }

        Assert.Empty(violations);
    }
}
