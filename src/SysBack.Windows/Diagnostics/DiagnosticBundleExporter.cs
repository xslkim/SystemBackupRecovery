using System.Text;
using SysBack.Core.Devices;
using SysBack.Core.Diagnostics;
using SysBack.Core.Planning;

namespace SysBack.Windows.Diagnostics;

/// <summary>
/// 脱敏诊断包与只读演练报告导出器（PLAN.md §1.4、§9.3；TASKS.md T14）。
/// 导出前可生成预览文本，且强制核对目标位置不在计划写入范围内。
/// </summary>
public static class DiagnosticBundleExporter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string CreatePreviewText(DiagnosticBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return DiagnosticBundleBuilder.SerializePreviewJson(bundle);
    }

    public static async Task ExportAsync(
        DiagnosticBundle bundle,
        string destinationFilePath,
        OperationPlan? activePlan,
        IReadOnlyList<VolumeDiskExtent> destinationVolumeExtents,
        bool isDestinationReadOnly,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (string.IsNullOrWhiteSpace(destinationFilePath))
        {
            throw new ArgumentException("Destination path cannot be empty.", nameof(destinationFilePath));
        }

        if (!JournalWriteScopeValidator.IsOutsidePlannedWriteScope(
                activePlan,
                destinationVolumeExtents,
                isDestinationReadOnly,
                out string? reason))
        {
            throw new SysBackException(new SysBackError
            {
                Id = SysBackErrorId.SourceConflict,
                Phase = OperationPhase.Verified,
                Detail = $"Diagnostic export path conflicts with planned write scope ({reason}).",
            });
        }

        string previewJson = DiagnosticBundleBuilder.SerializePreviewJson(bundle);
        byte[] utf8 = Utf8NoBom.GetBytes(previewJson);

        string fullPath = Path.GetFullPath(destinationFilePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        await fs.WriteAsync(utf8, cancellationToken).ConfigureAwait(false);
        fs.Flush(flushToDisk: true);
    }
}
