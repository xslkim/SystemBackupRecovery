namespace SysBack.Core.Devices;

public interface IDeviceEnumerator
{
    /// <summary>只读枚举一次完整的物理盘、分区与卷集合。</summary>
    DeviceSnapshot Enumerate(CancellationToken cancellationToken = default);
}
