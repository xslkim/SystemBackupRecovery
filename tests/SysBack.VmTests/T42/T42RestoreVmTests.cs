using Microsoft.Win32;
using SysBack.Core.Devices;
using Xunit;

namespace SysBack.VmTests.T42;

/// <summary>
/// 隔离虚拟机破坏性测试三重安全门卫（TASKS.md 第 2 节、PLAN.md 第 8 节）。
/// 缺任一条件立即拒绝执行，严禁进入产品程序 <c>SysBack.App</c> 或 <c>SysBack.RE</c>。
/// </summary>
public static class DestructiveVmSafetyGuard
{
    public const string DestructiveEnvVarName = "SYSBACK_DESTRUCTIVE_TESTS";
    public const string AllowedIdsEnvVarName = "SYSBACK_ALLOWED_TARGET_UNIQUE_IDS";

    public static void AssertThreeConditionsOrThrow(
        DiskInfo targetDisk,
        IReadOnlyCollection<string>? explicitAllowedUniqueIds = null)
    {
        ArgumentNullException.ThrowIfNull(targetDisk);

        // Condition 1: SYSBACK_DESTRUCTIVE_TESTS=1
        string? flag = Environment.GetEnvironmentVariable(DestructiveEnvVarName);
        if (!string.Equals(flag, "1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Safety gate 1 failed: {DestructiveEnvVarName} is not '1'. Refusing destructive test execution.");
        }

        // Condition 2: Verified isolated virtual machine guest (NOT merely host Hyper-V enabled!)
        if (!IsConfirmedIsolatedVmwareGuest())
        {
            throw new InvalidOperationException(
                "Safety gate 2 failed: current OS is NOT confirmed to be an isolated VMware virtual machine guest.");
        }

        // Condition 3: Target disk UniqueId hits explicit per-test allowlist
        if (string.IsNullOrWhiteSpace(targetDisk.UniqueId))
        {
            throw new InvalidOperationException(
                $"Safety gate 3 failed: target disk #{targetDisk.DiskNumber} has no verifiable hardware UniqueId.");
        }

        HashSet<string> allowlist = BuildAllowlist(explicitAllowedUniqueIds);
        if (allowlist.Count == 0 || !allowlist.Contains(targetDisk.UniqueId.Trim()))
        {
            throw new InvalidOperationException(
                $"Safety gate 3 failed: target disk UniqueId is not in the active test allowlist.");
        }
    }

    public static bool IsConfirmedIsolatedVmwareGuest()
    {
        try
        {
            using RegistryKey? biosKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            string manufacturer = (biosKey?.GetValue("SystemManufacturer") as string) ?? string.Empty;
            string product = (biosKey?.GetValue("SystemProductName") as string) ?? string.Empty;

            return manufacturer.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                   product.Contains("VMware", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string> BuildAllowlist(IReadOnlyCollection<string>? explicitIds)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (explicitIds is not null)
        {
            foreach (string id in explicitIds.Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                set.Add(id.Trim());
            }
        }

        string? envList = Environment.GetEnvironmentVariable(AllowedIdsEnvVarName);
        if (!string.IsNullOrWhiteSpace(envList))
        {
            foreach (string token in envList.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                set.Add(token);
            }
        }

        return set;
    }
}

public sealed class T42RestoreVmTests
{
    [Fact(Explicit = true)]
    [Trait("Category", "Destructive")]
    public void SafetyGuard_BlocksOnHostEvenIfEnvironmentVariableWereSet()
    {
        var dummyHostDisk = new DiskInfo
        {
            DiskNumber = 0,
            UniqueId = "UNLISTED-DISK",
            PartitionStyle = PartitionStyle.Gpt,
            SizeBytes = 100_000_000_000L,
            BusType = StorageBusType.Nvme,
            IsDynamic = false,
            IsStorageSpaces = false,
            IsVirtual = false,
            IsReadOnly = false,
            IsOffline = false,
            IsSystem = true,
            IsBoot = true,
            Partitions = []
        };

        Assert.Throws<InvalidOperationException>(() =>
            DestructiveVmSafetyGuard.AssertThreeConditionsOrThrow(dummyHostDisk, ["SOME-OTHER-ID"]));
    }
}
