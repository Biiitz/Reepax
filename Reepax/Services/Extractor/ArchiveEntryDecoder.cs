using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Reepax.Services.Verification;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Providers;
using SharpCompress.Providers.System;
using SharpCompress.Readers;

namespace Reepax.Services.Extractor;

internal static class ArchiveEntryDecoder
{
    internal const int BufferSize = 256 * 1024;
    internal static readonly CompressionProviderRegistry ZipProviders =
        CompressionProviderRegistry.Default.With(new SystemDeflateCompressionProvider());

    internal static IReader? OpenSolidReader(IArchive archive, List<IArchiveEntry> files)
    {
        // Opening each file separately would decode the same solid block from its start each time.
        if (archive.Type != ArchiveType.SevenZip || !archive.IsSolid || !files.All(CanVerifySevenZip))
            return null;
        return archive.ExtractAllEntries();
    }

    private static bool CanVerifySevenZip(IArchiveEntry entry) =>
        entry is SevenZipArchiveEntry { IsEncrypted: false, IsAnti: false, LinkTarget: null } &&
        (entry.Crc != 0 || entry.Size == 0);

    internal static IEnumerable<IArchiveEntry> ReadSolidFiles(IReader reader, List<IArchiveEntry> files)
    {
        var remaining = new HashSet<IArchiveEntry>(files, ReferenceEqualityComparer.Instance);
        while (reader.MoveToNextEntry())
        {
            if (reader.Entry.IsDirectory) continue;
            if (reader.Entry is not IArchiveEntry entry || !remaining.Remove(entry))
                throw new InvalidDataException("Unexpected file in solid archive.");
            yield return entry;
        }
        if (remaining.Count != 0) throw new EndOfStreamException("Incomplete solid archive.");
    }

    internal static bool CanDecodeWithCrc(IArchiveEntry entry) =>
        CanVerifySevenZip(entry) ||
        (entry.Archive.Type == ArchiveType.Zip && entry.CompressionType is CompressionType.Deflate or CompressionType.None &&
         !entry.IsEncrypted && entry.LinkTarget == null && !entry.IsSplitAfter && entry.VolumeIndexFirst == entry.VolumeIndexLast);

    internal static void WriteWithCrc(IArchiveEntry entry, Stream destination, IReader? solidReader)
    {
        using var input = solidReader?.OpenEntryStream() ?? entry.OpenEntryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            uint crc = uint.MaxValue;
            // Deflate can return short reads even when more input is available.
            int filled = 0;
            while (true)
            {
                int read = input.Read(buffer, filled, BufferSize - filled);
                filled += read;
                if (read != 0 && filled < BufferSize) continue;
                if (filled > 0)
                {
                    destination.Write(buffer, 0, filled);
                    crc = Crc32.Update(crc, buffer.AsSpan(0, filled));
                }
                if (read == 0) break;
                filled = 0;
            }
            if (~crc != (uint)entry.Crc) throw new InvalidDataException("Archive entry CRC mismatch.");
        }
        catch
        {
            // Disposing an active reader stream can otherwise drain the rest of a cancelled entry.
            solidReader?.Cancel();
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
