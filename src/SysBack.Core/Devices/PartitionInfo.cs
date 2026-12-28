namespace SysBack.Core.Devices;

/// <summary>分区信息（§5.1）。</summary>
public sealed record PartitionInfo
{
    /// <summary>运行时分区序号，仅用于定位提示，不能单独作为身份。</summary>
    public required int PartitionNumber { get; init; }

    /// <summary>分区类型 GUID；不可得时为 null 并填写原因。</summary>
    public Guid? TypeGuid { get; init; }

    public string? TypeGuidUnavailableReason { get; init; }

    /// <summary>分区唯一 GUID；不可得时为 null 并填写原因。</summary>
    public Guid? UniqueGuid { get; init; }

    public string? UniqueGuidUnavailableReason { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }

    /// <summary>GPT 分区属性；不可得或非 GPT 时为 null。</summary>
    public long? GptAttributes { get; init; }

    public string? Name { get; init; }

    public required bool IsReadOnly { get; init; }
}
