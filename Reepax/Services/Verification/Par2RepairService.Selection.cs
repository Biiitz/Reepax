using System.IO;
using System.Security.Cryptography;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.ViewModels;

namespace Reepax.Services.Verification;

public partial class Par2RepairService
{
    internal Action<string>? LooseIndexReading { get; set; }

    private sealed record PackagePar2Selection(string Path, FileStream? VerifiedIndex = null,
        IReadOnlyDictionary<string, (ulong Length, byte[] Md5)>? LooseTargets = null) : IDisposable
    {
        public void Dispose() => VerifiedIndex?.Dispose();
    }

    private (string Path, bool IsEnabled)[] GetListedPar2(DownloadPackage package) => package.ItemsSnapshot
        .Where(item => IsPar2File(item.FileName) || IsPar2File(item.SaveFilePath))
        .Select(item => (GetConfirmedPath(item, package.SaveDirectory) ?? item.FileName, IsCurrentInput(package, item)))
        .ToArray();

    internal bool HasListedPar2(DownloadPackage package) => package.ItemsSnapshot.Any(item =>
        IsCurrentInput(package, item) && (IsPar2File(item.FileName) || IsPar2File(item.SaveFilePath)));

    private static bool IsCurrentInput(DownloadPackage package, DownloadItem item) =>
        item.IsEnabled && (!package.IsAdditionalExtraction || package.PreviousExtractionItems?.Contains(item.Id) != true);

    private PackagePar2Selection? SelectPackagePar2(DownloadPackage package, CancellationToken token,
        IReadOnlyList<IReadOnlyDictionary<string, (ulong Length, byte[] Md5)>> skippedLooseSets)
    {
        token.ThrowIfCancellationRequested();
        var listed = GetListedPar2(package);
        var enabled = listed.Where(item => item.IsEnabled)
            .OrderBy(item => _volPar2Pattern.IsMatch(item.Path))
            .Select(item => item.Path)
            .ToArray();
        string? existing = enabled.FirstOrDefault(path => IsPar2File(path) && File.Exists(path) && Path.IsPathFullyQualified(path));
        if (existing != null) return new(existing);

        var listedPaths = listed.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = FindArchivePar2(package, listedPaths, skippedLooseSets, token);
        if (loose != null) return loose;

        // A listed file still advertises an expected repair step while its download is pending.
        return enabled.Length > 0 ? new(enabled[0]) : null;
    }

    private PackagePar2Selection? FindArchivePar2(DownloadPackage package, HashSet<string> listedPaths,
        IReadOnlyList<IReadOnlyDictionary<string, (ulong Length, byte[] Md5)>>? skippedLooseSets, CancellationToken token,
        LooseIndexCache? preview = null)
    {
        string saveDirectory = package.SaveDirectory;
        if (package.RequiresRecoveredPathConfirmation || string.IsNullOrWhiteSpace(saveDirectory))
            return null;
        var extractor = ArchiveExtractionService.Instance;
        try
        {
            string directory = Path.GetFullPath(saveDirectory);
            var candidates = Directory.Exists(directory) && !HasReparsePoint(directory)
                ? Directory.GetFiles(directory, "*.par2", SearchOption.TopDirectoryOnly) : [];
            preview?.KeepCandidates(candidates);
            if (candidates.Length == 0) return null;
            var (packages, clippedIds) = CapturePar2Scope(package, token);
            if (!MainViewModel.IsCleanupDirectory(package, directory, packages, protectOtherPaths: true, clippedIds))
                return null;
            var archives = extractor.GetPrimaryArchives(package, packages);
            if (archives.Length == 0) return null;

            foreach (string candidate in candidates.OrderBy(path => _volPar2Pattern.IsMatch(path))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (listedPaths.Contains(candidate)) continue;
                FileStream? stream = null;
                try
                {
                    if (HasReparsePoint(candidate)) continue;
                    var targetFiles = preview != null ? preview.ReadTargets(this, candidate, directory, token)
                        : ReadLooseTargets(candidate, directory, stream = File.OpenRead(candidate), token);
                    if (targetFiles == null) continue;
                    if (skippedLooseSets?.Any(skipped => DescribesSameFiles(skipped, targetFiles)) == true) continue;
                    var targets = targetFiles.Keys;
                    if (!targets.All(target => extractor.IsArchiveFile(target) && archives.Any(archive =>
                        string.Equals(Path.GetDirectoryName(archive), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase) &&
                        extractor.ArePartOfSameArchive(archive, target))))
                        continue;

                    // A long read can overlap queue changes while the window remains responsive.
                    if (preview == null)
                    {
                        (packages, clippedIds) = CapturePar2Scope(package, token);
                        if (package.RequiresRecoveredPathConfirmation || !string.Equals(saveDirectory, package.SaveDirectory, StringComparison.OrdinalIgnoreCase) ||
                            !MainViewModel.IsCleanupDirectory(package, directory, packages, protectOtherPaths: true, clippedIds))
                            return null;
                    }
                    if (ConfirmRepairTargets(package, directory, targets, packages, clippedIds) == null)
                        continue;

                    // Pin the associated index until native verification and any repair have finished.
                    var result = new PackagePar2Selection(candidate, stream, targetFiles);
                    stream = null;
                    return result;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    // A loose file that cannot establish its targets does not gate extraction.
                }
                finally
                {
                    stream?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Directory discovery is optional when no PAR2 file is registered.
        }
        return null;
    }

    private Dictionary<string, (ulong Length, byte[] Md5)>? ReadLooseTargets(string path, string directory,
        FileStream stream, CancellationToken token)
    {
        var metadata = new RepairMetadata();
        LooseIndexReading?.Invoke(path);
        metadata.Read(stream, token, requireValidPackets: true);
        return metadata.IsComplete ? metadata.GetTargetFiles(directory) : null;
    }

    private static (DownloadPackage[] Packages, HashSet<Guid> ClippedIds) CapturePar2Scope(DownloadPackage package,
        CancellationToken token)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher != null && !dispatcher.CheckAccess()
            ? dispatcher.Invoke(Capture, System.Windows.Threading.DispatcherPriority.Normal, token)
            : Capture();

        (DownloadPackage[], HashSet<Guid>) Capture() =>
            (QueueManager.IsInitialized ? QueueManager.Instance.Packages.ToArray() : [],
                package.ClippedPackages.Select(child => child.Id).ToHashSet());
    }

    private static bool DescribesSameFiles(IReadOnlyDictionary<string, (ulong Length, byte[] Md5)> first,
        IReadOnlyDictionary<string, (ulong Length, byte[] Md5)> second) =>
        first.Count == second.Count && first.All(file => second.TryGetValue(file.Key, out var other) &&
            file.Value.Length == other.Length && file.Value.Md5.AsSpan().SequenceEqual(other.Md5));

    private enum LooseSetEvidence { None, NoExpectedChecksum, Stale }

    private static async Task<LooseSetEvidence> InspectLooseSetAsync(DownloadPackage package, string directory,
        IReadOnlyDictionary<string, (ulong Length, byte[] Md5)> targets, CancellationToken token)
    {
        (string Path, string Checksum)[] expectedChecksums;
        using (await PackagePathOperationGate.Instance.EnterAsync(token))
        {
            var affected = await ConfirmRepairTargetsAsync(package, directory, targets.Keys.ToArray(), token);
            if (affected == null) return LooseSetEvidence.None;
            expectedChecksums = GetExpectedChecksums(affected);
        }

        if (expectedChecksums.Length == 0) return LooseSetEvidence.NoExpectedChecksum;

        // Only skip the set if none of its targets with a supplied checksum need repair.
        bool conflicts = false;
        foreach (var (path, checksum) in expectedChecksums)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (!await ChecksumVerificationService.Instance.MatchesExpectedChecksumAsync(path, checksum, token))
                    return LooseSetEvidence.None;
                if (!conflicts)
                {
                    var target = targets[path];
                    VerificationFileIo.LowerPriority(file);
                    conflicts = (ulong)file.Length != target.Length ||
                        !(await MD5.HashDataAsync(file, token)).AsSpan().SequenceEqual(target.Md5);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return LooseSetEvidence.None;
            }
        }
        return conflicts ? LooseSetEvidence.Stale : LooseSetEvidence.None;
    }
}
