using Xunit;

namespace SysBack.VmTests;

public sealed class DestructiveTestPlaceholder
{
    // 破坏性测试必须同时满足：SYSBACK_DESTRUCTIVE_TESTS=1、检测到隔离虚拟机、
    // 目标盘唯一标识在允许列表中（TASKS.md 第 2 节）。T50 实现完整条件；
    // T00 用 [Trait] 标记并以 Explicit 默认排除。
    [Fact(Explicit = true, Skip = "T50 将实现隔离虚拟机端到端用例；T00 仅建立默认不运行的骨架。")]
    [Trait("Category", "Destructive")]
    public void DestructiveTestsRequireIsolatedVirtualMachine()
    {
        Assert.Fail("破坏性测试必须在隔离虚拟机中显式启用。");
    }
}
