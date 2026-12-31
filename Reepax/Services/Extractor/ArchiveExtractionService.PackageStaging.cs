using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.Extractor;

public partial class ArchiveExtractionService
{
    private static HashSet<string> CaptureOtherPackagePaths(DownloadPackage package, DownloadPackage[]? packages = null)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (packages != null) AddPaths(packages);
        else SafeInvoke(() => AddPaths(Download.QueueManager.Instance.Packages));
        return paths;

        void AddPaths(IEnumerable<DownloadPackage> otherPackages)
        {
            foreach (var other in otherPackages)
            {
                if (other.Id == package.Id) continue;
                foreach (var item in other.ItemsSnapshot)
                    paths.UnionWith(ViewModels.MainViewModel.GetItemCandidatePaths(item, other.SaveDirectory));
                foreach (var file in other.ExtractedFiles)
                    paths.Add(file.Path);
            }
        }
    }

    private static string GetPackageExtractionTarget(DownloadPackage package, string archivePath)
    {
        string target = package.SaveDirectory;
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
            target = Path.GetDirectoryName(archivePath) ?? target;
        if (UpdateDetector.IsUpdatePackage(package) || UpdateDetector.IsUpdate(Path.GetFileName(archivePath)))
        {
            string subfolder = UpdateDetector.GetExtractionSubfolder(archivePath);
            if (!string.IsNullOrWhiteSpace(subfolder) && !string.Equals(
                Path.GetFileName(Path.TrimEndingDirectorySeparator(target)), subfolder, StringComparison.OrdinalIgnoreCase))
                target = Path.Combine(target, subfolder);
        }
        return target;
    }

    private bool PackageArchiveSourcesUnchanged(DownloadPackage package, PackageArchiveSource[] sources)
    {
        foreach (var source in sources)
        {
            string stamp = BuildArchiveSourceStamp(source);
            lock (package.ArchivePasswordState.Sync)
                if (!package.ArchivePasswordState.Archives.TryGetValue(GetPackageArchiveKey(package, source.Path), out var check) || check.SourceStamp != stamp)
                    return false;
        }
        return true;
    }

    private async Task<PreparedPackageArchive?> ExtractPreparedPackageArchiveAsync(
        DownloadPackage package, PreparedPackageArchive prepared, PackageExtractionWorkspace batch,
        string destination,
        Action<string> status, Action<double> progress, CancellationToken token, ManualResetEventSlim pauseEvent,
        SystemIntegration.PowerManagementService.KeepAwakeScope keepAwake)
    {
        void Checkpoint()
        {
            token.ThrowIfCancellationRequested();
            if (pauseEvent.IsSet) return;
            keepAwake.Suspend();
            SafeInvoke(() => package.IsExtractionPaused = true);
            pauseEvent.Wait(token);
            keepAwake.Resume();
            SafeInvoke(() => package.IsExtractionPaused = false);
        }
        while (true)
        {
            Checkpoint();
            var staging = batch.GetWorkspace(destination);
            using var attempt = batch.RequiresMerge
                ? new ArchiveExtractionWorkspace(batch.GetStagingDirectory(destination), staging.Throttle != null)
                : null;
            Exception? failure = null;
            string? failureStatus = null;
            bool success = await ExtractArchiveCoreAsync(prepared.Path, attempt ?? staging,
                message =>
                {
                    if (ExtractionErrorClassifier.IsExtractionErrorStatus(message)) failureStatus = message;
                    else status(message);
                }, value => progress(Math.Min(value, 99.0)), prepared.Password,
                token, pauseEvent, value => SafeInvoke(() => package.IsExtractionPaused = value),
                isArchiveEncrypted: prepared.Check.IsEncrypted, failureCallback: error => failure = error,
                keepAwakeScope: keepAwake, source: prepared.Source).ConfigureAwait(false);
            Checkpoint();
            if (success)
            {
                if (attempt == null) return prepared;
                using (await PackagePathOperationGate.Instance.EnterAsync(token).ConfigureAwait(false))
                {
                    token.ThrowIfCancellationRequested();
                    attempt.Publish(retainRollback: false, token);
                }
                foreach (var (file, digest) in attempt.VerifiedHashes)
                    staging.VerifiedHashes[Path.GetFullPath(Path.GetRelativePath(attempt.OutputDirectory, file), attempt.TargetDirectory)] = digest;
                return prepared;
            }
            if (!prepared.Check.IsEncrypted || failure is UnsupportedEncryptedVolumesException ||
                failure == null || ExtractionErrorClassifier.Classify(failure) is not
                    (ExtractionErrorKind.WrongPassword or ExtractionErrorKind.CorruptArchive))
            {
                status(failureStatus ?? BuildPasswordCheckFailure(prepared.Source, failure));
                return null;
            }
            lock (package.ArchivePasswordState.Sync)
            {
                prepared.Check.Trials[prepared.Password!].Outcome = ArchivePasswordOutcome.NotConfirmed;
                prepared.Check.Password = null;
                prepared.Check.Failure = failure;
            }
            var retry = await Task.Run(() => PreparePackagePasswords(package, new[] { prepared.Source }, Checkpoint), token).ConfigureAwait(false);
            if (!retry.Ready)
            {
                if (retry.FailureStatus != null) status(retry.FailureStatus);
                else SetPackagePasswordWaiting(package, unconfirmed: ExtractionErrorClassifier.Classify(failure) == ExtractionErrorKind.CorruptArchive);
                return null;
            }
            if (attempt == null) batch.DiscardFailedAttempt(staging);
            prepared = retry.Archives.Single();
        }
    }
}
