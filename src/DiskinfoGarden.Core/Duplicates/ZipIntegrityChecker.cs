using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using DiskinfoGarden.Core.IO;
using DiskinfoGarden.Core.Models;

namespace DiskinfoGarden.Core.Duplicates;

public sealed record ZipIntegrityResult(ZipIntegrityStatus Status, string Message);

/// <summary>
/// Stream-based ZIP archive integrity checker built on .NET 11 System.IO.Compression.ZipArchive.
/// - Never extracts files to disk or executes archive contents.
/// - Pre-inspects central directory / local headers to distinguish Encrypted, Unsupported compression,
///   or Split/Multi-disk ZIPs (CannotInspect) from actual CRC/stream corruption (Corrupted).
/// - Reads every entry stream completely so .NET 11 automatically verifies CRC-32 and deflate streams.
/// </summary>
public sealed class ZipIntegrityChecker
{
    private const uint LocalFileHeaderSignature = 0x04034B50;
    private const uint SplitArchiveSignature = 0x08074B50;
    private const uint CentralDirEntrySignature = 0x02014B50;
    private const uint EndOfCentralDirSignature = 0x06054B50;
    private const uint Zip64EndOfCentralDirLocatorSignature = 0x07064B50;
    private const uint Zip64EndOfCentralDirSignature = 0x06064B50;

    public static bool IsZipFilePath(string path) =>
        string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

    public async Task<ZipIntegrityResult> CheckAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var ioPath = LongPathHelper.ToSafeIoPath(filePath);
        if (!File.Exists(ioPath))
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, "File not found.");
        }

        try
        {
            using var stream = new FileStream(
                ioPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 128 * 1024,
                options: FileOptions.Asynchronous);

            if (stream.Length < 22)
            {
                return new ZipIntegrityResult(ZipIntegrityStatus.Corrupted, "File is too small to be a valid ZIP archive.");
            }

            // Pre-inspect header & central directory to accurately separate CannotInspect vs Corrupted.
            var preCheck = InspectZipCapabilities(stream);
            if (preCheck is not null)
            {
                return preCheck;
            }

            stream.Position = 0;

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var entries = archive.Entries;
            long totalUncompressed = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                totalUncompressed += Math.Max(0, entries[i].Length);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            long processedBytes = 0;
            try
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[i];

                    // Directory entry (0 bytes, ends with '/')
                    if (entry.FullName.EndsWith('/') && entry.Length == 0)
                    {
                        continue;
                    }

                    await using var entryStream = entry.Open();
                    while (true)
                    {
                        int read = await entryStream.ReadAsync(buffer.AsMemory(0, 64 * 1024), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        processedBytes += read;
                        if (progress is not null && totalUncompressed > 0)
                        {
                            progress.Report(Math.Clamp((double)processedBytes / totalUncompressed, 0.0, 0.99));
                        }
                    }

                    if (progress is not null && totalUncompressed == 0 && entries.Count > 0)
                    {
                        progress.Report((double)(i + 1) / entries.Count);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            progress?.Report(1.0);
            return new ZipIntegrityResult(ZipIntegrityStatus.Valid, $"Verified {entries.Count:N0} entries.");
        }
        catch (OperationCanceledException)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.Cancelled, "Integrity check cancelled.");
        }
        catch (InvalidDataException ex)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.Corrupted, ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, ex.Message);
        }
        catch (IOException ex)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, ex.Message);
        }
    }

    /// <summary>
    /// Inspects raw ZIP signatures and central directory headers to distinguish:
    /// - Split/multi-volume ZIPs -> CannotInspect
    /// - Encrypted entries (general purpose bit 0 = 1) -> CannotInspect
    /// - Unsupported compression methods (not Stored=0 or Deflate=8) -> CannotInspect
    /// Returns null when the archive can proceed to full .NET 11 ZipArchive stream verification.
    /// </summary>
    private static ZipIntegrityResult? InspectZipCapabilities(Stream stream)
    {
        Span<byte> sigBuf = stackalloc byte[4];
        stream.Position = 0;
        if (stream.Read(sigBuf) < 4)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.Corrupted, "Unable to read ZIP header.");
        }

        uint firstSig = BinaryPrimitives.ReadUInt32LittleEndian(sigBuf);
        if (firstSig == SplitArchiveSignature)
        {
            return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, "Split/multi-part ZIP archives are not supported.");
        }

        // Locate EOCD within the last 65,557 bytes
        int tailLen = (int)Math.Min(stream.Length, 65557);
        long tailStart = stream.Length - tailLen;
        byte[] tail = ArrayPool<byte>.Shared.Rent(tailLen);
        try
        {
            stream.Position = tailStart;
            int read = 0;
            while (read < tailLen)
            {
                int r = stream.Read(tail, read, tailLen - read);
                if (r == 0) break;
                read += r;
            }

            int eocdOffset = -1;
            for (int i = read - 22; i >= 0; i--)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i, 4)) == EndOfCentralDirSignature)
                {
                    ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                    if (i + 22 + commentLen == read)
                    {
                        eocdOffset = i;
                        break;
                    }
                }
            }

            if (eocdOffset < 0)
            {
                // Could be truncated/corrupted; let ZipArchive classify as Corrupted.
                return null;
            }

            ushort diskNum = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOffset + 4, 2));
            ushort cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOffset + 6, 2));
            if (diskNum != 0 && diskNum != 0xFFFF || cdDisk != 0 && cdDisk != 0xFFFF)
            {
                return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, "Multi-disk ZIP archives are not supported.");
            }

            long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdOffset + 16, 4));
            long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdOffset + 12, 4));
            long entryCount = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdOffset + 10, 2));

            // Check ZIP64 locator right before EOCD
            if ((cdOffset == 0xFFFFFFFF || cdSize == 0xFFFFFFFF || entryCount == 0xFFFF) && eocdOffset >= 20)
            {
                int locOffset = eocdOffset - 20;
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(locOffset, 4)) == Zip64EndOfCentralDirLocatorSignature)
                {
                    long zip64EocdPos = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(locOffset + 8, 8));
                    if (zip64EocdPos >= 0 && zip64EocdPos + 56 <= stream.Length)
                    {
                        Span<byte> z64 = stackalloc byte[56];
                        stream.Position = zip64EocdPos;
                        if (stream.Read(z64) == 56 &&
                            BinaryPrimitives.ReadUInt32LittleEndian(z64[..4]) == Zip64EndOfCentralDirSignature)
                        {
                            entryCount = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(32, 8));
                            cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(40, 8));
                            cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(48, 8));
                        }
                    }
                }
            }

            if (cdOffset < 0 || cdOffset >= stream.Length)
            {
                return null; // Corrupted offset, let ZipArchive report Corrupted
            }

            // Walk Central Directory headers to check encryption & compression method
            stream.Position = cdOffset;
            Span<byte> cdHeader = stackalloc byte[46];
            long scannedEntries = 0;
            long cdEnd = Math.Min(stream.Length, cdOffset + cdSize);

            while (stream.Position + 46 <= cdEnd && scannedEntries < entryCount)
            {
                if (stream.Read(cdHeader) < 46)
                {
                    break;
                }

                uint sig = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader[..4]);
                if (sig != CentralDirEntrySignature)
                {
                    break;
                }

                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(8, 2));
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(10, 2));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(28, 2));
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(30, 2));
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(32, 2));

                if ((flags & 0x0001) != 0)
                {
                    return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, "Encrypted ZIP entries cannot be verified.");
                }

                if (method != 0 && method != 8)
                {
                    return new ZipIntegrityResult(ZipIntegrityStatus.CannotInspect, $"Unsupported ZIP compression method ({method}).");
                }

                long nextPos = stream.Position + nameLen + extraLen + commentLen;
                if (nextPos > stream.Length)
                {
                    break;
                }
                stream.Position = nextPos;
                scannedEntries++;
            }

            // Also verify local header signature if archive has entries
            if (entryCount > 0 && firstSig != LocalFileHeaderSignature)
            {
                return null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tail);
        }

        return null;
    }
}
