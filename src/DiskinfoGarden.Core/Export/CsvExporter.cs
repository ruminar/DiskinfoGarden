using System.Globalization;
using System.Text;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Export;

public static class CsvExporter
{
    private static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static async Task ExportDiskAnalysisAsync(
        DiskAnalysisResult result,
        string outputFilePath,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(outputFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, Utf8WithBom);

        await writer.WriteLineAsync("Path,TotalBytes,DirectBytes,ParentRatioPercent,TotalRatioPercent,TotalFileCount,DirectFileCount,SubdirectoryCount,LastWriteTimeUtc").ConfigureAwait(false);

        long rootTotal = result.RootNode.TotalSize;
        var stack = new Stack<DirectoryNode>();
        stack.Push(result.RootNode);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = stack.Pop();

            var line = string.Join(',',
                Escape(node.GetFullPath()),
                node.TotalSize.ToString(CultureInfo.InvariantCulture),
                node.DirectSize.ToString(CultureInfo.InvariantCulture),
                (node.ParentRatio * 100.0).ToString("F2", CultureInfo.InvariantCulture),
                (node.GetTotalRatio(rootTotal) * 100.0).ToString("F2", CultureInfo.InvariantCulture),
                node.TotalFileCount.ToString(CultureInfo.InvariantCulture),
                node.DirectFileCount.ToString(CultureInfo.InvariantCulture),
                node.SubdirectoryCount.ToString(CultureInfo.InvariantCulture),
                node.LastWriteTimeUtc == default ? string.Empty : node.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture));

            await writer.WriteLineAsync(line).ConfigureAwait(false);

            // Push in reverse so largest subdirectories are written first.
            for (int i = node.Subdirectories.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Subdirectories[i]);
            }
        }
    }

    public static async Task ExportDuplicatesAsync(
        DuplicateDetectionResult result,
        string outputFilePath,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(outputFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, Utf8WithBom);

        await writer.WriteLineAsync("GroupId,ComparisonMode,HashHex,FileSizeBytes,GroupFileCount,DistinctPhysicalCount,ReclaimableBytes,MatchKind,SubGroup,MatchedSegments,IsSuspectedCorrupt,ZipIntegrityStatus,FileName,FullPath,LastWriteTimeUtc,StorageType,IsHardLink,HardLinkGroupId").ConfigureAwait(false);

        foreach (var group in result.Groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var file in group.Files)
            {
                string matchedSegs = file.TotalSegmentCount > 0
                    ? $"{file.MatchedSegmentCount}/{file.TotalSegmentCount}"
                    : string.Empty;

                var line = string.Join(',',
                    group.GroupId.ToString(CultureInfo.InvariantCulture),
                    group.ComparisonMode.ToString(),
                    Escape(group.Sha256Hex),
                    group.FileSize.ToString(CultureInfo.InvariantCulture),
                    group.Files.Count.ToString(CultureInfo.InvariantCulture),
                    group.DistinctPhysicalCount.ToString(CultureInfo.InvariantCulture),
                    group.ReclaimableBytes.ToString(CultureInfo.InvariantCulture),
                    file.MatchKind.ToString(),
                    Escape(file.SubGroupLabel),
                    Escape(matchedSegs),
                    file.IsSuspectedCorrupt ? "true" : "false",
                    file.ZipIntegrityStatus.ToString(),
                    Escape(file.FileName),
                    Escape(file.GetFullPath()),
                    file.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    file.StorageType.ToString(),
                    file.IsHardLinkMember ? "true" : "false",
                    file.HardLinkGroupId.ToString(CultureInfo.InvariantCulture));

                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
    }

    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        return value;
    }
}
