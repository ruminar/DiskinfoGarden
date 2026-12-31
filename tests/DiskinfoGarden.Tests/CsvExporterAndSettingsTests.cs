using System.Text;
using DiskinfoGarden.Core.Analysis;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.Export;
using DiskinfoGarden.Core.Settings;
using Xunit;

namespace DiskinfoGarden.Tests;

public sealed class CsvExporterAndSettingsTests : IDisposable
{
    private readonly string _tempRoot;

    public CsvExporterAndSettingsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_ExportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task CsvExporter_WritesUtf8WithBomAndEscapesSpecialCharacters()
    {
        var specialDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "Folder, With Comma")).FullName;
        var data = new byte[2048];
        new Random(1).NextBytes(data);
        await File.WriteAllBytesAsync(Path.Combine(specialDir, "file,1.bin"), data);
        await File.WriteAllBytesAsync(Path.Combine(specialDir, "file,2.bin"), data);

        var analysisResult = await new DiskUsageAnalyzer().AnalyzeAsync(_tempRoot);
        var analysisCsv = Path.Combine(_tempRoot, "analysis.csv");
        await CsvExporter.ExportDiskAnalysisAsync(analysisResult, analysisCsv);

        var analysisBytes = await File.ReadAllBytesAsync(analysisCsv);
        Assert.True(analysisBytes.Length >= 3 && analysisBytes[0] == 0xEF && analysisBytes[1] == 0xBB && analysisBytes[2] == 0xBF);
        var analysisText = Encoding.UTF8.GetString(analysisBytes, 3, analysisBytes.Length - 3);
        Assert.Contains($"\"{specialDir}\"", analysisText);

        var dupResult = await new DuplicateDetectionPipeline().DetectAsync([_tempRoot]);
        var dupCsv = Path.Combine(_tempRoot, "dups.csv");
        await CsvExporter.ExportDuplicatesAsync(dupResult, dupCsv);

        var dupBytes = await File.ReadAllBytesAsync(dupCsv);
        Assert.True(dupBytes.Length >= 3 && dupBytes[0] == 0xEF && dupBytes[1] == 0xBB && dupBytes[2] == 0xBF);
        var dupText = Encoding.UTF8.GetString(dupBytes, 3, dupBytes.Length - 3);
        Assert.Contains("\"file,1.bin\"", dupText);
    }

    [Fact]
    public void SettingsStore_RecoversGracefullyFromCorruptJsonWithBackup()
    {
        var store = new SettingsStore(_tempRoot);
        File.WriteAllText(store.SettingsFilePath, "{ corrupt json !!!");

        var loaded = store.Load(out bool recovered);

        Assert.True(recovered);
        Assert.Equal(1024, loaded.MinDuplicateFileSizeBytes);
        Assert.Contains(Directory.EnumerateFiles(_tempRoot), f => f.Contains(".corrupt-") && f.EndsWith(".bak"));
    }
}
