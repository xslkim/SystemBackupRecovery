using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysBack.Core.Devices;
using SysBack.Core.Planning;

namespace SysBack.Core.Diagnostics;

/// <summary>
/// 面向用户预览和导出的脱敏诊断包模型（PLAN.md §9.3、TASKS.md T14）。
/// 不含任何密钥、密码、用户名、路径、主机名、卷标、序列号、GUID、备份内容、原始清单或内存转储。
/// </summary>
public sealed record DiagnosticBundle
{
    public int BundleSchemaVersion { get; init; } = 1;

    public required string ProducerVersion { get; init; }

    public required DateTimeOffset GeneratedUtc { get; init; }

    public required OperationKind TaskKind { get; init; }

    public required OperationPhase CurrentPhase { get; init; }

    public SysBackErrorId? ErrorId { get; init; }

    public int? NativeErrorCode { get; init; }

    public string? SanitizedErrorDetail { get; init; }

    public required AnonymizedDeviceTopology Topology { get; init; }

    public required IReadOnlyList<SanitizedTimelineStep> StepTimeline { get; init; }
}

public sealed record AnonymizedDeviceTopology
{
    public required IReadOnlyList<AnonymizedDiskSummary> Disks { get; init; }

    public required IReadOnlyList<AnonymizedVolumeSummary> Volumes { get; init; }
}

public sealed record AnonymizedDiskSummary
{
    public required int DiskSlot { get; init; }

    public required StorageBusType BusType { get; init; }

    public required PartitionStyle PartitionStyle { get; init; }

    public required long SizeBytes { get; init; }

    public int? LogicalSectorSize { get; init; }

    public int? PhysicalSectorSize { get; init; }

    public required bool HasUniqueHardwareId { get; init; }

    public string? UniqueIdUnavailableReason { get; init; }

    public required bool IsDynamic { get; init; }

    public required bool IsStorageSpaces { get; init; }

    public required bool IsVirtual { get; init; }

    public required bool IsReadOnly { get; init; }

    public required bool IsOffline { get; init; }

    public required bool IsSystem { get; init; }

    public required bool IsBoot { get; init; }

    public required IReadOnlyList<AnonymizedPartitionSummary> Partitions { get; init; }
}

public sealed record AnonymizedPartitionSummary
{
    public required int PartitionIndex { get; init; }

    public required long OffsetBytes { get; init; }

    public required long LengthBytes { get; init; }

    public required string RoleCategory { get; init; }

    public required bool IsReadOnly { get; init; }
}

public sealed record AnonymizedVolumeSummary
{
    public required int VolumeSlot { get; init; }

    public required bool HasDriveLetter { get; init; }

    public required int MountPointCount { get; init; }

    public string? FileSystem { get; init; }

    public long? SizeBytes { get; init; }

    public long? FreeBytes { get; init; }

    public required bool IsReadOnly { get; init; }

    public required bool IsOffline { get; init; }

    public required BitLockerState BitLockerState { get; init; }

    public required IReadOnlyList<int> DiskSlots { get; init; }
}

public sealed record SanitizedTimelineStep
{
    public required DateTimeOffset TimestampUtc { get; init; }

    public required JournalEntryKind Kind { get; init; }

    public required OperationPhase Phase { get; init; }

    public int? StepOrder { get; init; }

    public string? StepKey { get; init; }

    public SysBackErrorId? ErrorId { get; init; }

    public int? NativeErrorCode { get; init; }

    public string? SanitizedSummary { get; init; }
}

public static class DiagnosticBundleBuilder
{
    private static readonly Guid GptEspTypeGuid = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    private static readonly Guid GptMsrTypeGuid = Guid.Parse("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    private static readonly Guid GptBasicDataTypeGuid = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    private static readonly Guid GptWinReTypeGuid = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
    private static readonly Guid GptLdmMetadataGuid = Guid.Parse("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
    private static readonly Guid GptLdmDataGuid = Guid.Parse("af9b60a0-1431-4f62-bc68-3311714a69ad");

    private static readonly JsonSerializerOptions PreviewJsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static DiagnosticBundle Build(
        string producerVersion,
        OperationKind taskKind,
        OperationPhase currentPhase,
        DeviceSnapshot? snapshot,
        IReadOnlyList<OperationJournalEntry>? journalEntries = null,
        SysBackError? lastError = null,
        RedactionContext? redactionContext = null,
        DateTimeOffset? generatedUtc = null)
    {
        if (string.IsNullOrWhiteSpace(producerVersion))
        {
            throw new ArgumentException("producerVersion cannot be empty.", nameof(producerVersion));
        }

        RedactionContext effectiveContext = redactionContext ?? RedactionContext.FromDeviceSnapshot(snapshot);
        AnonymizedDeviceTopology topology = BuildAnonymizedTopology(snapshot);

        var timeline = new List<SanitizedTimelineStep>();
        if (journalEntries is not null)
        {
            foreach (OperationJournalEntry entry in journalEntries)
            {
                timeline.Add(new SanitizedTimelineStep
                {
                    TimestampUtc = entry.TimestampUtc.ToUniversalTime(),
                    Kind = entry.Kind,
                    Phase = entry.Phase,
                    StepOrder = entry.StepOrder,
                    StepKey = DiagnosticRedactor.Redact(entry.StepKey, effectiveContext),
                    ErrorId = entry.Error?.Id,
                    NativeErrorCode = entry.Error?.NativeErrorCode,
                    SanitizedSummary = DiagnosticRedactor.Redact(entry.Message, effectiveContext),
                });
            }
        }

        return new DiagnosticBundle
        {
            BundleSchemaVersion = 1,
            ProducerVersion = producerVersion.Trim(),
            GeneratedUtc = (generatedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            TaskKind = taskKind,
            CurrentPhase = currentPhase,
            ErrorId = lastError?.Id,
            NativeErrorCode = lastError?.NativeErrorCode,
            SanitizedErrorDetail = DiagnosticRedactor.Redact(lastError?.Detail, effectiveContext),
            Topology = topology,
            StepTimeline = timeline,
        };
    }

    public static string SerializePreviewJson(DiagnosticBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return JsonSerializer.Serialize(bundle, PreviewJsonOptions);
    }

    public static byte[] SerializePreviewUtf8Bytes(DiagnosticBundle bundle) =>
        Encoding.UTF8.GetBytes(SerializePreviewJson(bundle));

    private static AnonymizedDeviceTopology BuildAnonymizedTopology(DeviceSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return new AnonymizedDeviceTopology { Disks = [], Volumes = [] };
        }

        var diskSlotByNumber = new Dictionary<int, int>();
        var anonymizedDisks = new List<AnonymizedDiskSummary>(snapshot.Disks.Count);

        int diskSlot = 0;
        foreach (DiskInfo disk in snapshot.Disks.OrderBy(d => d.DiskNumber))
        {
            diskSlotByNumber[disk.DiskNumber] = diskSlot;

            var parts = new List<AnonymizedPartitionSummary>(disk.Partitions.Count);
            int pIdx = 1;
            foreach (PartitionInfo part in disk.Partitions.OrderBy(p => p.OffsetBytes))
            {
                parts.Add(new AnonymizedPartitionSummary
                {
                    PartitionIndex = pIdx++,
                    OffsetBytes = part.OffsetBytes,
                    LengthBytes = part.LengthBytes,
                    RoleCategory = ClassifyPartitionTypeGuid(part.TypeGuid),
                    IsReadOnly = part.IsReadOnly,
                });
            }

            anonymizedDisks.Add(new AnonymizedDiskSummary
            {
                DiskSlot = diskSlot,
                BusType = disk.BusType,
                PartitionStyle = disk.PartitionStyle,
                SizeBytes = disk.SizeBytes,
                LogicalSectorSize = disk.LogicalSectorSize,
                PhysicalSectorSize = disk.PhysicalSectorSize,
                HasUniqueHardwareId = !string.IsNullOrWhiteSpace(disk.UniqueId),
                UniqueIdUnavailableReason = disk.UniqueIdUnavailableReason,
                IsDynamic = disk.IsDynamic,
                IsStorageSpaces = disk.IsStorageSpaces,
                IsVirtual = disk.IsVirtual,
                IsReadOnly = disk.IsReadOnly,
                IsOffline = disk.IsOffline,
                IsSystem = disk.IsSystem,
                IsBoot = disk.IsBoot,
                Partitions = parts,
            });

            diskSlot++;
        }

        var anonymizedVolumes = new List<AnonymizedVolumeSummary>(snapshot.Volumes.Count);
        int volSlot = 0;
        foreach (VolumeInfo vol in snapshot.Volumes)
        {
            List<int> mappedDiskSlots = vol.DiskExtents
                .Select(e => diskSlotByNumber.TryGetValue(e.DiskNumber, out int slot) ? slot : -1)
                .Where(slot => slot >= 0)
                .Distinct()
                .OrderBy(slot => slot)
                .ToList();

            anonymizedVolumes.Add(new AnonymizedVolumeSummary
            {
                VolumeSlot = volSlot++,
                HasDriveLetter = vol.DriveLetter is not null,
                MountPointCount = vol.MountPoints.Count,
                FileSystem = vol.FileSystem,
                SizeBytes = vol.SizeBytes,
                FreeBytes = vol.FreeBytes,
                IsReadOnly = vol.IsReadOnly,
                IsOffline = vol.IsOffline,
                BitLockerState = vol.BitLockerState,
                DiskSlots = mappedDiskSlots,
            });
        }

        return new AnonymizedDeviceTopology
        {
            Disks = anonymizedDisks,
            Volumes = anonymizedVolumes,
        };
    }

    private static string ClassifyPartitionTypeGuid(Guid? typeGuid)
    {
        if (typeGuid is null)
        {
            return "unknown";
        }

        Guid g = typeGuid.Value;
        if (g == GptEspTypeGuid)
        {
            return "esp";
        }

        if (g == GptMsrTypeGuid)
        {
            return "msr";
        }

        if (g == GptWinReTypeGuid)
        {
            return "winre";
        }

        if (g == GptBasicDataTypeGuid)
        {
            return "basic-data";
        }

        if (g == GptLdmMetadataGuid || g == GptLdmDataGuid)
        {
            return "ldm";
        }

        return "other";
    }
}
