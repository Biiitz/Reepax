using System.IO;
using Reepax.Models;
using Reepax.Services.Download;

namespace Reepax.Services.Verification;

public partial class Par2RepairService
{
    private readonly SemaphoreSlim _availabilityReaders = new(2);

    internal async Task<bool> FindLoosePar2AvailabilityAsync(DownloadPackage package, LooseIndexCache cache)
    {
        var token = _sessionExitCancellation.Token;
        await _availabilityReaders.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var listedPaths = GetListedPar2(package).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                using var selection = FindArchivePar2(package, listedPaths, skippedLooseSets: null, token, cache);
                return selection != null;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _availabilityReaders.Release();
        }
    }

    // The preview retains descriptions only. Repair never uses these cached results or file handles.
    internal sealed class LooseIndexCache
    {
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

        private sealed record Entry(RejectedDownloadFiles.Identity Identity, Dictionary<string, (ulong Length, byte[] Md5)>? Targets);

        internal void KeepCandidates(string[] candidates)
        {
            if (_entries.Count == 0) return;
            var present = candidates.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in _entries.Keys.Where(path => !present.Contains(path)).ToArray())
                _entries.Remove(path);
        }

        internal Dictionary<string, (ulong Length, byte[] Md5)>? ReadTargets(Par2RepairService service, string path,
            string directory, CancellationToken token)
        {
            var identity = RejectedDownloadFiles.CaptureIdentity(path);
            if (identity != null && _entries.TryGetValue(path, out var cached) && cached.Identity == identity)
                return cached.Targets;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (identity != null && RejectedDownloadFiles.ReadIdentity(stream.SafeFileHandle) != identity) return null;
            Dictionary<string, (ulong Length, byte[] Md5)>? targets;
            try { targets = service.ReadLooseTargets(path, directory, stream, token); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { targets = null; }
            if (identity == null) return targets;
            if (RejectedDownloadFiles.CaptureIdentity(path) != identity) return null;

            _entries[path] = new Entry(identity, targets);
            return targets;
        }
    }
}
