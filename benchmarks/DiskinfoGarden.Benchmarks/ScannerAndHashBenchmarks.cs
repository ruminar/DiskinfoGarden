using BenchmarkDotNet.Attributes;
using DiskinfoGarden.Core.Duplicates;
using DiskinfoGarden.Core.IO;

namespace DiskinfoGarden.Benchmarks;

[MemoryDiagnoser]
public class ScannerAndHashBenchmarks
{
    private string _tempRoot = string.Empty;
    private string _sampleFilePath = string.Empty;
    private readonly HashService _hashService = new();

    [Params(64 * 1024, 4 * 1024 * 1024)]
    public int FileSizeBytes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DiskinfoGarden_Bench_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);

        // Create 500 files for enumeration benchmark
        for (int i = 0; i < 500; i++)
        {
            File.WriteAllBytes(Path.Combine(_tempRoot, $"item_{i:D4}.dat"), new byte[128]);
        }

        _sampleFilePath = Path.Combine(_tempRoot, "payload.bin");
        var data = new byte[FileSizeBytes];
        new Random(42).NextBytes(data);
        File.WriteAllBytes(_sampleFilePath, data);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Benchmark(Description = "FileSystemEnumerable immediate scan (500 files)")]
    public int EnumerateWithFileSystemScanner()
    {
        var entries = FileSystemScanner.EnumerateDirectoryImmediate(_tempRoot, out _);
        return entries.Count;
    }

    [Benchmark(Description = "DirectoryInfo baseline scan (500 files)")]
    public int EnumerateWithDirectoryInfo()
    {
        var di = new DirectoryInfo(_tempRoot);
        int count = 0;
        foreach (var f in di.EnumerateFileSystemInfos())
        {
            _ = f.Attributes;
            count++;
        }
        return count;
    }

    [Benchmark(Description = "XxHash128 partial hash (Head 4KB + Tail 4KB)")]
    public Task<UInt128> PartialXxHash128() =>
        _hashService.ComputePartialHashAsync(_sampleFilePath, FileSizeBytes);

    [Benchmark(Description = "SHA-256 full hash (512KB ArrayPool buffer)")]
    public Task<string> FullSha256_512KB() =>
        _hashService.ComputeFullSha256Async(_sampleFilePath, 512 * 1024);

    [Benchmark(Description = "SHA-256 full hash (1MB ArrayPool buffer)")]
    public Task<string> FullSha256_1MB() =>
        _hashService.ComputeFullSha256Async(_sampleFilePath, 1024 * 1024);
}
