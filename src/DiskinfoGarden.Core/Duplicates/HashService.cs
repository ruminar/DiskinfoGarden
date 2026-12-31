using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;
using DiskinfoGarden.Core.IO;

namespace DiskinfoGarden.Core.Duplicates;

public sealed class HashService
{
    public const int PartialChunkSize = 4096;
    public const int PartialFullReadThreshold = PartialChunkSize * 2; // 8 KB

    public async Task<UInt128> ComputePartialHashAsync(
        string filePath,
        long knownFileSize,
        CancellationToken cancellationToken = default)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);

        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: PartialFullReadThreshold,
            options: FileOptions.Asynchronous);

        long length = knownFileSize > 0 ? knownFileSize : stream.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PartialFullReadThreshold);
        try
        {
            var hasher = new XxHash128();

            if (length <= PartialFullReadThreshold)
            {
                int totalRead = await ReadExactUpToAsync(stream, buffer.AsMemory(0, (int)length), cancellationToken).ConfigureAwait(false);
                hasher.Append(buffer.AsSpan(0, totalRead));
            }
            else
            {
                // Head 4KB
                int headRead = await ReadExactUpToAsync(stream, buffer.AsMemory(0, PartialChunkSize), cancellationToken).ConfigureAwait(false);
                hasher.Append(buffer.AsSpan(0, headRead));

                // Tail 4KB
                stream.Seek(length - PartialChunkSize, SeekOrigin.Begin);
                int tailRead = await ReadExactUpToAsync(stream, buffer.AsMemory(0, PartialChunkSize), cancellationToken).ConfigureAwait(false);
                hasher.Append(buffer.AsSpan(0, tailRead));
            }

            return hasher.GetCurrentHashAsUInt128();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<string> ComputeFullSha256Async(
        string filePath,
        int bufferSizeBytes = 512 * 1024,
        CancellationToken cancellationToken = default)
    {
        int bufSize = Math.Clamp(bufferSizeBytes, 64 * 1024, 4 * 1024 * 1024);
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);

        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufSize,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, bufSize), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, read);
            }

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async ValueTask<int> ReadExactUpToAsync(
        Stream stream,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = await stream.ReadAsync(destination[totalRead..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            totalRead += read;
        }
        return totalRead;
    }
}
