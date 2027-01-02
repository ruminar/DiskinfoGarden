using System.Buffers;
using System.IO.Hashing;
using System.Security.Cryptography;
using DiskinfoGarden.Core.IO;

namespace DiskinfoGarden.Core.Duplicates;

public sealed class FileChangedDuringScanException : IOException
{
    public FileChangedDuringScanException(string message) : base(message) { }
}

public readonly record struct TailHashResult(string TailHashHex, bool IsAllZero);

public readonly record struct SegmentHashResult(string HashHex, bool IsAllZero);

public sealed class HashService
{
    public const int PartialChunkSize = 4096;
    public const int PartialFullReadThreshold = PartialChunkSize * 2; // 8 KB
    public const int StreamingSampleBufferSize = 1024 * 1024; // 1 MiB fixed pool buffer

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
                int headRead = await ReadExactUpToAsync(stream, buffer.AsMemory(0, PartialChunkSize), cancellationToken).ConfigureAwait(false);
                hasher.Append(buffer.AsSpan(0, headRead));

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

    /// <summary>
    /// Streams exactly <paramref name="sampleBytes"/> from the start of the file into SHA-256 using a fixed pooled buffer.
    /// Verifies file length and last-write time before and after reading so modified files are invalidated.
    /// </summary>
    public async Task<string> ComputeHeadHashAsync(
        string filePath,
        long knownFileSize,
        long sampleBytes,
        DateTime? expectedLastWriteTimeUtc = null,
        int bufferSizeBytes = StreamingSampleBufferSize,
        CancellationToken cancellationToken = default)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);
        ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

        int bufSize = Math.Clamp(bufferSizeBytes, 64 * 1024, 4 * 1024 * 1024);
        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufSize,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length != knownFileSize)
        {
            throw new FileChangedDuringScanException("File size changed before head read.");
        }

        long remaining = Math.Min(sampleBytes, knownFileSize);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(bufSize, remaining);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new FileChangedDuringScanException("Unexpected EOF while reading file head.");
                }

                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }

            ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Streams exactly <paramref name="sampleBytes"/> from the end of the file into SHA-256 and checks whether every byte is 0x00.
    /// Never treats short reads, EOF, or metadata changes as all-zero.
    /// </summary>
    public async Task<TailHashResult> ComputeTailHashAndZeroCheckAsync(
        string filePath,
        long knownFileSize,
        long sampleBytes,
        DateTime? expectedLastWriteTimeUtc = null,
        int bufferSizeBytes = StreamingSampleBufferSize,
        CancellationToken cancellationToken = default)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);
        ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

        int bufSize = Math.Clamp(bufferSizeBytes, 64 * 1024, 4 * 1024 * 1024);
        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufSize,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length != knownFileSize)
        {
            throw new FileChangedDuringScanException("File size changed before tail read.");
        }

        long toHash = Math.Min(sampleBytes, knownFileSize);
        long startOffset = knownFileSize - toHash;
        stream.Seek(startOffset, SeekOrigin.Begin);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = toHash;
            bool isAllZero = toHash > 0;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(bufSize, remaining);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new FileChangedDuringScanException("Unexpected EOF while reading file tail.");
                }

                var slice = buffer.AsSpan(0, read);
                if (isAllZero && slice.IndexOfAnyExcept((byte)0) >= 0)
                {
                    isAllZero = false;
                }

                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }

            ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return new TailHashResult(Convert.ToHexStringLower(hash), isAllZero);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Streams exactly <paramref name="segmentBytes"/> starting at <paramref name="offset"/> into XxHash128
    /// and checks whether every byte in that segment is 0x00.
    /// Verifies file size and last-write time before and after reading so modified files are invalidated.
    /// </summary>
    public async Task<SegmentHashResult> ComputeSegmentHashAndZeroCheckAsync(
        string filePath,
        long knownFileSize,
        long offset,
        long segmentBytes,
        DateTime? expectedLastWriteTimeUtc = null,
        int bufferSizeBytes = StreamingSampleBufferSize,
        CancellationToken cancellationToken = default)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);
        ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

        if (offset < 0 || segmentBytes <= 0 || offset + segmentBytes > knownFileSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Segment range exceeds file size.");
        }

        int bufSize = (int)Math.Min(Math.Clamp(bufferSizeBytes, 64 * 1024, 4 * 1024 * 1024), segmentBytes);
        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufSize,
            options: FileOptions.Asynchronous);

        if (stream.Length != knownFileSize)
        {
            throw new FileChangedDuringScanException("File size changed before segment read.");
        }

        if (offset > 0)
        {
            stream.Seek(offset, SeekOrigin.Begin);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            var hasher = new XxHash128();
            long remaining = segmentBytes;
            bool isAllZero = true;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(bufSize, remaining);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new FileChangedDuringScanException("Unexpected EOF while reading file segment.");
                }

                var slice = buffer.AsSpan(0, read);
                if (isAllZero && slice.IndexOfAnyExcept((byte)0) >= 0)
                {
                    isAllZero = false;
                }

                hasher.Append(slice);
                remaining -= read;
            }

            ValidateUnchangedMetadata(ioPath, knownFileSize, expectedLastWriteTimeUtc);

            Span<byte> hashBytes = stackalloc byte[16];
            hasher.GetCurrentHash(hashBytes);
            return new SegmentHashResult(Convert.ToHexStringLower(hashBytes), isAllZero);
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
        return await ComputeFullSha256VerifiedAsync(filePath, null, null, bufferSizeBytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ComputeFullSha256VerifiedAsync(
        string filePath,
        long? expectedFileSize,
        DateTime? expectedLastWriteTimeUtc,
        int bufferSizeBytes = 512 * 1024,
        CancellationToken cancellationToken = default)
    {
        int bufSize = Math.Clamp(bufferSizeBytes, 64 * 1024, 4 * 1024 * 1024);
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);

        if (expectedFileSize.HasValue)
        {
            ValidateUnchangedMetadata(ioPath, expectedFileSize.Value, expectedLastWriteTimeUtc);
        }

        using var stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufSize,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (expectedFileSize.HasValue && stream.Length != expectedFileSize.Value)
        {
            throw new FileChangedDuringScanException("File size changed before full SHA-256 read.");
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalRead = 0;
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, bufSize), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                hasher.AppendData(buffer, 0, read);
            }

            if (expectedFileSize.HasValue)
            {
                if (totalRead != expectedFileSize.Value)
                {
                    throw new FileChangedDuringScanException("File length changed during full SHA-256 read.");
                }
                ValidateUnchangedMetadata(ioPath, expectedFileSize.Value, expectedLastWriteTimeUtc);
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

    private static void ValidateUnchangedMetadata(string ioPath, long expectedSize, DateTime? expectedLastWriteTimeUtc)
    {
        var fi = new FileInfo(ioPath);
        if (!fi.Exists)
        {
            throw new FileNotFoundException("File disappeared during scan.", ioPath);
        }

        if (fi.Length != expectedSize)
        {
            throw new FileChangedDuringScanException($"File size changed during scan (expected {expectedSize}, actual {fi.Length}).");
        }

        if (expectedLastWriteTimeUtc.HasValue)
        {
            var diffMs = Math.Abs((fi.LastWriteTimeUtc - expectedLastWriteTimeUtc.Value).TotalMilliseconds);
            if (diffMs > 10.0)
            {
                throw new FileChangedDuringScanException("File timestamp changed during scan.");
            }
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
