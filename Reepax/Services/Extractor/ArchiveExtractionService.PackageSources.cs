using System.Buffers.Binary;
using System.IO;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Storage;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace Reepax.Services.Extractor;

internal sealed record PackageArchiveSource(string Path, string[] Files);
internal sealed record ManualPackageExtractionPlan(PackageArchiveSource[] Sources,
    (bool Delete, bool Recycle, bool DeletePar2) Cleanup);

public partial class ArchiveExtractionService
{
    // Numbered kinds match the capture groups in _multiPartPattern.
    private enum ArchivePartKind { Standalone, PartRar, Part, LegacyRar, Numbered, SplitZip }

    private readonly record struct ArchivePart(string BaseName, ArchivePartKind Kind, ArchivePartKind GroupKind, int? Number);
    private readonly record struct ArchiveVolumeGroup(string? Directory, string BaseName, ArchivePartKind Kind);

    private sealed class ArchiveVolumeGroupComparer : IEqualityComparer<ArchiveVolumeGroup>
    {
        internal static readonly ArchiveVolumeGroupComparer Instance = new();

        public bool Equals(ArchiveVolumeGroup left, ArchiveVolumeGroup right) => left.Kind == right.Kind &&
            StringComparer.OrdinalIgnoreCase.Equals(left.Directory, right.Directory) &&
            StringComparer.OrdinalIgnoreCase.Equals(left.BaseName, right.BaseName);

        public int GetHashCode(ArchiveVolumeGroup group) => HashCode.Combine(group.Kind,
            group.Directory == null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(group.Directory),
            StringComparer.OrdinalIgnoreCase.GetHashCode(group.BaseName));
    }

    internal Func<string, bool> CreateArchiveMatcher(IEnumerable<string> primaryPaths)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new HashSet<ArchiveVolumeGroup>(ArchiveVolumeGroupComparer.Instance);
        foreach (string path in primaryPaths)
        {
            paths.Add(path);
            var part = ReadArchivePart(path);
            if (part.GroupKind != ArchivePartKind.Standalone)
                groups.Add(new(Path.GetDirectoryName(path), part.BaseName, part.GroupKind));
        }

        return target =>
        {
            if (!IsArchiveFile(target)) return false;
            if (paths.Contains(target)) return true;

            // Only numbered volumes may match without an exact primary path.
            var part = ReadArchivePart(target);
            return part.Kind != ArchivePartKind.Standalone &&
                groups.Contains(new(Path.GetDirectoryName(target), part.BaseName, part.Kind));
        };
    }

    private HashSet<Guid>? AdditionalExtractionInputs(DownloadPackage package)
    {
        if (!package.IsAdditionalExtraction || package.PreviousExtractionItems is not { } processed)
            return null;

        var inputs = new HashSet<Guid>();
        var groups = new HashSet<ArchiveVolumeGroup>(ArchiveVolumeGroupComparer.Instance);
        foreach (var item in package.ItemsSnapshot)
        {
            if (!item.IsEnabled || processed.Contains(item.Id)) continue;
            inputs.Add(item.Id);
            if (VolumeGroup(item) is { } group) groups.Add(group);
        }
        // A newly added volume needs the entire series, including its original primary.
        if (groups.Count != 0)
            foreach (var item in package.ItemsSnapshot)
                if (item.IsEnabled && VolumeGroup(item) is { } group && groups.Contains(group))
                    inputs.Add(item.Id);
        return inputs;

        ArchiveVolumeGroup? VolumeGroup(DownloadItem item)
        {
            if (item.SaveFilePath is not { Length: > 0 } path || !IsArchiveFile(path)) return null;
            var part = ReadArchivePart(path);
            return part.GroupKind == ArchivePartKind.Standalone ? null :
                new(Path.GetDirectoryName(path), part.BaseName, part.GroupKind);
        }
    }

    private PackageArchiveSource[] GetPackageArchiveSources(DownloadPackage? package, DownloadPackage[]? packages = null,
        IReadOnlySet<string>? missingVolumes = null)
    {
        if (package == null || package.RequiresRecoveredPathConfirmation) return [];
        var inputs = AdditionalExtractionInputs(package);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in package.ItemsSnapshot)
        {
            if (inputs != null && !inputs.Contains(item.Id)) continue;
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
        return GroupPackageArchiveSources(paths);
    }

    internal PackageArchiveSource[] GroupPackageArchiveSources(IReadOnlySet<string> paths)
    {
        var groups = new Dictionary<ArchiveVolumeGroup, List<(string Path, int Number)>>(ArchiveVolumeGroupComparer.Instance);
        var primaries = new List<(string Path, ArchiveVolumeGroup Group)>();
        foreach (var path in paths)
        {
            var part = ReadArchivePart(path);
            if (part.GroupKind == ArchivePartKind.Standalone && !_archiveExtensions.Contains(Path.GetExtension(path)))
                continue;

            string? directory = Path.GetDirectoryName(path);
            var group = new ArchiveVolumeGroup(directory, part.BaseName, part.GroupKind);
            if (IsPrimaryArchivePart(directory, part, paths))
                primaries.Add((path, group));

            if (part.Kind == ArchivePartKind.Standalone) continue;
            if (!groups.TryGetValue(group, out var volumes))
                groups.Add(group, volumes = []);
            volumes.Add((path, part.Number ?? int.MaxValue));
        }

        foreach (var volumes in groups.Values)
        {
            volumes.Sort(static (left, right) =>
            {
                int order = left.Number.CompareTo(right.Number);
                return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
            });
        }

        return primaries.Select(primary =>
        {
            if (!groups.TryGetValue(primary.Group, out var volumes))
                return new PackageArchiveSource(primary.Path, [primary.Path]);

            return new PackageArchiveSource(primary.Path, [primary.Path, .. volumes
                .Where(volume => !StringComparer.OrdinalIgnoreCase.Equals(volume.Path, primary.Path))
                .Select(volume => volume.Path)]);
        }).ToArray();
    }

    // Include disabled and unfinished volumes, even when the primary is not available yet.
    internal IEnumerable<DownloadItem> GetCompletedItemsOutsideIncompleteSeries(DownloadPackage package)
    {
        HashSet<ArchiveVolumeGroup>? incomplete = null;
        foreach (var item in package.Items)
            if (!item.IsReadyForPostProcessing && Group(item) is { } group)
                (incomplete ??= new(ArchiveVolumeGroupComparer.Instance)).Add(group);

        foreach (var item in package.Items)
        {
            if (!item.IsReadyForPostProcessing) continue;
            if (incomplete != null && Group(item) is { } group && incomplete.Contains(group)) continue;
            yield return item;
        }

        ArchiveVolumeGroup? Group(DownloadItem item)
        {
            string path = string.IsNullOrWhiteSpace(item.SaveFilePath) ? item.FileName : item.SaveFilePath;
            var part = ReadArchivePart(path);
            if (part.GroupKind == ArchivePartKind.Standalone) return null;
            string? directory = Path.GetDirectoryName(path);
            return new(string.IsNullOrEmpty(directory) ? package.SaveDirectory : directory, part.BaseName, part.GroupKind);
        }
    }

    private static ArchivePart ReadArchivePart(string path)
    {
        string fileName = Path.GetFileName(path);
        var match = _multiPartPattern.Match(fileName);
        for (int index = 1; index < match.Groups.Count; index++)
        {
            var capture = match.Groups[index];
            if (!capture.Success) continue;
            var kind = (ArchivePartKind)index;
            return new(fileName[..match.Index], kind, kind, int.TryParse(capture.ValueSpan, out int number) ? number : null);
        }

        var groupKind = ArchivePartKind.Standalone;
        if (fileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) groupKind = ArchivePartKind.LegacyRar;
        else if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) groupKind = ArchivePartKind.SplitZip;
        return new(Path.GetFileNameWithoutExtension(fileName), ArchivePartKind.Standalone, groupKind, null);
    }

    private static bool IsPrimaryArchivePart(string? directory, ArchivePart part, IReadOnlySet<string>? sourcePaths) =>
        part.Kind switch
        {
            ArchivePartKind.Standalone => true,
            ArchivePartKind.PartRar or ArchivePartKind.Part or ArchivePartKind.Numbered => part.Number is 0 or 1,
            ArchivePartKind.LegacyRar => part.Number == 0 && !HasLegacyRarPrimary(directory, part.BaseName, sourcePaths),
            _ => false
        };

    private static bool HasLegacyRarPrimary(string? directory, string baseName, IReadOnlySet<string>? sourcePaths)
    {
        try
        {
            string rarPath = Path.Combine(directory ?? string.Empty, baseName + ".rar");
            return sourcePaths?.Contains(rarPath) ?? File.Exists(rarPath);
        }
        catch { return false; }
    }

    private static bool SamePackageArchiveSources(PackageArchiveSource[] previous, PackageArchiveSource[] current)
    {
        if (previous.Length != current.Length) return false;
        var currentByPath = current.ToDictionary(source => source.Path, StringComparer.OrdinalIgnoreCase);
        return previous.All(source => currentByPath.TryGetValue(source.Path, out var match) &&
            source.Files.SequenceEqual(match.Files, StringComparer.OrdinalIgnoreCase));
    }

    private static IArchive OpenArchiveSource(string path, ReaderOptions options, PackageArchiveSource? source,
        bool lowResource = false)
    {
        if (source == null) return ArchiveFactory.OpenArchive(path, options);

        // The filename and FileInfo overloads can search the folder for additional volumes.
        var streams = new List<Stream>(source.Files.Length);
        try
        {
            foreach (string file in source.Files)
            {
                streams.Add(File.OpenRead(file));
                if (lowResource) VerificationFileIo.LowerPriority(streams[^1]);
            }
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
