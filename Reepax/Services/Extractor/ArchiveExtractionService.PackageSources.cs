using System.Buffers.Binary;
using System.IO;
using System.Text.RegularExpressions;
using Reepax.Models;
using Reepax.Services.Download;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace Reepax.Services.Extractor;

internal sealed record PackageArchiveSource(string Path, string[] Files);
internal sealed record ManualPackageExtractionPlan(PackageArchiveSource[] Sources,
    (bool Delete, bool Recycle, bool DeletePar2) Cleanup);

public partial class ArchiveExtractionService
{
    private PackageArchiveSource[] GetPackageArchiveSources(DownloadPackage? package, DownloadPackage[]? packages = null,
        IReadOnlySet<string>? missingVolumes = null)
    {
        if (package == null || package.RequiresRecoveredPathConfirmation) return [];
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in package.ItemsSnapshot)
        {
            if (!item.IsEnabled || item.IsUnavailableForProcessing || !item.IsReadyForPostProcessing ||
                item.SaveFilePath is not { Length: > 0 } path || !IsArchiveFile(path) || !Path.IsPathFullyQualified(path))
                continue;
            try
            {
                var file = new FileInfo(path);
                if (missingVolumes?.Contains(file.FullName) == true || (file.Exists && file.Length > 0))
                    paths.Add(file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unavailable file cannot be used as an archive source.
            }
        }
        if (paths.Count == 0) return [];

        if (packages != null || QueueManager.IsInitialized) paths.ExceptWith(CaptureOtherPackagePaths(package, packages));
        return paths.Where(path => IsPrimaryArchivePart(path, paths)).Select(path =>
            new PackageArchiveSource(path, paths.Where(candidate => ArePartOfSameArchive(path, candidate))
                .OrderBy(candidate => candidate.Equals(path, StringComparison.OrdinalIgnoreCase) ? -1 : GetArchivePartNumber(candidate))
                .ThenBy(candidate => candidate, StringComparer.OrdinalIgnoreCase).ToArray())).ToArray();
    }

    private static int GetArchivePartKind(Match match)
    {
        for (int index = 1; index < match.Groups.Count; index++)
            if (match.Groups[index].Success) return index;
        return 0;
    }

    private static int GetArchivePartNumber(string path)
    {
        var match = _multiPartPattern.Match(Path.GetFileName(path));
        return int.TryParse(match.Groups[GetArchivePartKind(match)].Value, out int number) ? number : int.MaxValue;
    }

    private static bool SamePackageArchiveSources(PackageArchiveSource[] previous, PackageArchiveSource[] current)
    {
        if (previous.Length != current.Length) return false;
        var currentByPath = current.ToDictionary(source => source.Path, StringComparer.OrdinalIgnoreCase);
        return previous.All(source => currentByPath.TryGetValue(source.Path, out var match) &&
            source.Files.SequenceEqual(match.Files, StringComparer.OrdinalIgnoreCase));
    }

    private static IArchive OpenArchiveSource(string path, ReaderOptions options, PackageArchiveSource? source)
    {
        if (source == null) return ArchiveFactory.OpenArchive(path, options);

        // The filename and FileInfo overloads can search the folder for additional volumes.
        var streams = new List<Stream>(source.Files.Length);
        try
        {
            foreach (string file in source.Files)
                streams.Add(File.OpenRead(file));
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ValidateZipDiskCount(streams[0], streams.Count);
                if (streams.Count > 1) return SharpCompress.Archives.Zip.ZipArchive.OpenArchive(streams, options);
            }
            return ArchiveFactory.OpenArchive(streams, options);
        }
        catch
        {
            foreach (var stream in streams) stream.Dispose();
            throw;
        }
    }

    private static void ValidateZipDiskCount(Stream primary, int selectedDisks)
    {
        const int endRecordSize = 22;
        const int zip64LocatorSize = 20;
        int length = (int)Math.Min(primary.Length, endRecordSize + ushort.MaxValue + zip64LocatorSize);
        if (length < endRecordSize) return;

        // A final ZIP disk can expose directory entries even when their data disks are absent.
        var buffer = new byte[length];
        primary.Seek(-length, SeekOrigin.End);
        primary.ReadExactly(buffer);
        primary.Position = 0;
        for (int offset = length - endRecordSize; offset >= 0; offset--)
        {
            var record = buffer.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(record[20..]) != record.Length - endRecordSize)
                continue;

            ushort disk = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
            uint requiredDisks = (uint)disk + 1;
            if (disk == ushort.MaxValue && offset >= zip64LocatorSize)
            {
                var locator = buffer.AsSpan(offset - zip64LocatorSize, zip64LocatorSize);
                if (BinaryPrimitives.ReadUInt32LittleEndian(locator) == 0x07064b50)
                    requiredDisks = BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]);
            }
            if (requiredDisks != selectedDisks)
                throw new EndOfStreamException("The selected ZIP volumes do not match the archive disk count.");
            return;
        }
    }
}
