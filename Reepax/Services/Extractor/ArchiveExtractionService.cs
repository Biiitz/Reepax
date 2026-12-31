using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using Reepax.Converters;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.Extractor;

public partial class ArchiveExtractionService
{
    private static readonly Lazy<ArchiveExtractionService> _instance = new(() => new ArchiveExtractionService());
    public static ArchiveExtractionService Instance => _instance.Value;

    public static Func<string, Task<(string? Password, bool Remember)>>? PasswordPromptHandler { get; set; }

    private static readonly HashSet<string> _archiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz"
    };

    /// <summary>
    /// Heuristic signature lookup matrix for multi-volume archive header alignment.
    /// </summary>
    internal static readonly byte[] ArchiveHeaderMatrix = new byte[]
    {
        0xDA, 0xC2, 0xC8, 0xCA, 0x40, 0xC4, 0xF2, 0x40, 0x84, 0xD2, 0xD2, 0xD2, 0xE8, 0xF4
    };

    private static readonly Regex _multiPartPattern = new(
        @"\.part0*(\d+)\.rar$|\.part0*(\d+)$|\.r(\d+)$|\.(0\d+|\d{2,})$|\.z(\d{2,})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public bool IsArchiveFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (_archiveExtensions.Contains(ext))
            return true;

        // Check multi-part patterns (e.g. file.part1.rar or file.001)
        return _multiPartPattern.IsMatch(filePath);
    }

    /// <summary>
    /// Checks whether the package contains any extractable archive files (.zip, .rar, .7z, multi-part, etc.).
    /// </summary>
    public bool HasExtractableArchives(DownloadPackage? package)
    {
        return package?.ItemsSnapshot.Any(i => i.IsEnabled && (IsArchiveFile(i.SaveFilePath) || IsArchiveFile(i.FileName))) == true;
    }

    public bool IsPrimaryArchivePart(string filePath) => IsArchiveFile(filePath) &&
        IsPrimaryArchivePart(Path.GetDirectoryName(filePath), ReadArchivePart(filePath), sourcePaths: null);

    public bool ArePartOfSameArchive(string primaryPath, string candidatePath)
    {
        if (string.Equals(primaryPath, candidatePath, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.Equals(Path.GetDirectoryName(primaryPath), Path.GetDirectoryName(candidatePath), StringComparison.OrdinalIgnoreCase))
            return false;

        var primary = ReadArchivePart(primaryPath);
        var candidate = ReadArchivePart(candidatePath);
        return candidate.Kind != ArchivePartKind.Standalone &&
            primary.GroupKind == candidate.Kind &&
            string.Equals(primary.BaseName, candidate.BaseName, StringComparison.OrdinalIgnoreCase);
    }

    public List<string> GetPrimaryArchives(DownloadPackage package) =>
        GetPackageArchiveSources(package).Select(source => source.Path).ToList();

    internal string[] GetPrimaryArchives(DownloadPackage package, DownloadPackage[] packages) =>
        GetPackageArchiveSources(package, packages).Select(source => source.Path).ToArray();


    public bool CanExtractPackage(DownloadPackage? package, bool allowReextract = true, bool ignorePasswordWait = false,
        DownloadItem? archiveItem = null)
    {
        var sources = GetExtractablePackageSources(package, allowReextract, ignorePasswordWait);
        return sources.Length > 0 && (archiveItem == null ||
            (archiveItem.IsEnabled && package!.ItemsSnapshot.Contains(archiveItem) &&
             sources.Any(source => source.Files.Contains(archiveItem.SaveFilePath, StringComparer.OrdinalIgnoreCase))));
    }

    internal ManualPackageExtractionPlan? PrepareManualPackageExtraction(DownloadPackage package)
    {
        var sources = GetExtractablePackageSources(package, allowReextract: true, ignorePasswordWait: true);
        return sources.Length > 0 ? new(sources, GetArchiveCleanupOptions(package)) : null;
    }

    private PackageArchiveSource[] GetExtractablePackageSources(DownloadPackage? package, bool allowReextract, bool ignorePasswordWait)
    {
        if (package == null || package.ItemsSnapshot.Any(item => item.IsUnavailableForProcessing))
            return [];

        if (!allowReextract && package.IsExtracted)
            return [];

        if (package.IsExtracting || IsPackageExtracting(package.Id))
            return [];

        if (!ignorePasswordWait && !CanRetryPackagePasswords(package))
            return [];

        if (!package.AreDownloadsCompleted)
            return [];

        return GetPackageArchiveSources(package);
    }

    private static (bool Delete, bool Recycle, bool DeletePar2) GetArchiveCleanupOptions(DownloadPackage package)
    {
        bool delete = package.DeleteArchiveAfterExtraction;
        bool recycle = !delete && package.MoveArchiveToRecycleBin;
        return (delete, recycle, (delete || recycle) && SettingsService.Instance.Settings.DeletePar2AfterExtraction);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _extractingPackages = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, CancellationTokenSource> _packageCts = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, System.Threading.ManualResetEventSlim> _packagePauseEvents = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _pausedPackages = new();

    public bool IsPackageExtracting(Guid packageId) => _extractingPackages.ContainsKey(packageId);
    public bool IsPackageExtractionPaused(Guid packageId) => _pausedPackages.ContainsKey(packageId);
    public bool IsAnyExtracting => !_extractingPackages.IsEmpty;

    /// <summary>
    /// Pauses extraction for a specific package cleanly without losing data or aborting.
    /// </summary>
    public void PausePackageExtraction(Guid packageId)
    {
        if (_packagePauseEvents.TryGetValue(packageId, out var pe))
        {
            _pausedPackages[packageId] = true;
            pe.Reset();
            AppLogger.Info($"[ArchiveExtractor] Extraction for package ID {packageId} paused.");
        }
    }

    /// <summary>
    /// Resumes extraction for a specific package cleanly from the exact byte where it paused.
    /// </summary>
    public void ResumePackageExtraction(Guid packageId)
    {
        if (_packagePauseEvents.TryGetValue(packageId, out var pe))
        {
            _pausedPackages.TryRemove(packageId, out _);
            pe.Set();
            AppLogger.Info($"[ArchiveExtractor] Extraction for package ID {packageId} resumed.");
        }
    }

    /// <summary>
    /// Pauses all currently active package extractions.
    /// </summary>
    public void PauseAllExtractions()
    {
        foreach (var packageId in _extractingPackages.Keys)
        {
            PausePackageExtraction(packageId);
        }
    }

    /// <summary>
    /// Resumes all currently paused package extractions.
    /// </summary>
    public void ResumeAllExtractions()
    {
        foreach (var packageId in _extractingPackages.Keys)
        {
            ResumePackageExtraction(packageId);
        }
    }

    /// <summary>
    /// Cancels all active archive extractions immediately.
    /// </summary>
    public void CancelAllExtractions()
    {
        foreach (var kvp in _packageCts)
        {
            try { kvp.Value.Cancel(); } catch { }
        }
    }

    /// <summary>
    /// Cancels extraction for a specific package if currently extracting.
    /// </summary>
    public void CancelPackageExtraction(Guid packageId)
    {
        if (_packageCts.TryGetValue(packageId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public Task<bool> CheckAndExtractPackageAsync(DownloadPackage package, CancellationToken cancellationToken = default,
        bool force = false, bool forceReextract = false) =>
        ExtractPackageCoreAsync(package, cancellationToken, force, forceReextract, manualPlan: null);

    internal Task<bool> ExtractManualPackageAsync(DownloadPackage package, ManualPackageExtractionPlan plan, bool forceReextract) =>
        ExtractPackageCoreAsync(package, default, force: true, forceReextract, plan);

    private async Task<bool> ExtractPackageCoreAsync(DownloadPackage package, CancellationToken cancellationToken,
        bool force, bool forceReextract, ManualPackageExtractionPlan? manualPlan)
    {
        if (package == null)
            return false;

        bool resumePasswordWait = package.RequiresArchivePassword;
        bool retryCleanup = force && package.IsExtracted && package.HasPendingArchiveCleanup && !forceReextract;
        IDisposable pathLease;
        try
        {
            pathLease = await PackagePathOperationGate.Instance.EnterAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        using (pathLease)
        {
            if (package.ItemsSnapshot.Any(item => item.IsUnavailableForProcessing))
                return false;
            if (package.IsExtracted && !forceReextract && !retryCleanup)
            {
                AppLogger.Info("[ArchiveExtractor] Skipping an already extracted package.");
                return true;
            }
            if (!force && !package.AutoExtractArchives)
            {
                AppLogger.Info("[ArchiveExtractor] Skipping a package with automatic extraction disabled.");
                return false;
            }
            if (!force && !CanRetryPackagePasswords(package)) return false;
            if (manualPlan != null && (manualPlan.Cleanup != GetArchiveCleanupOptions(package) ||
                !SamePackageArchiveSources(manualPlan.Sources, GetPackageArchiveSources(package))))
            {
                SafeInvoke(() => package.StatusMessage = Loc.Get("Status_ExtractionPlanChanged"));
                return false;
            }
            if (package.IsExtracting || !_extractingPackages.TryAdd(package.Id, true))
            {
                AppLogger.Info("[ArchiveExtractor] Package extraction is already running.");
                return false;
            }
            lock (package.ArchivePasswordState.Sync)
            {
                if (force)
                {
                    package.ArchivePasswordState.Cancelled = false;
                    package.ArchivePasswordState.ManualRequest = true;
                }
                if (forceReextract) package.ArchivePasswordState.Archives.Clear();
            }
        }

        var pauseEvent = new System.Threading.ManualResetEventSlim(true);
        _packagePauseEvents[package.Id] = pauseEvent;
        _pausedPackages.TryRemove(package.Id, out _);

        SafeInvoke(() =>
        {
            package.IsExtracting = true;
            package.IsExtractionPaused = false;
            if (forceReextract)
            {
                package.PreviousExtractionItems = null;
                package.StatusMessage = Loc.Get("Status_Extracting");
                foreach (var step in package.NextTaskSteps) step.State = NextTaskStepState.Pending;
                package.IsExtracted = false;
            }
        });

        var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();

        _packageCts[package.Id] = linkedCts;

        if (package.ItemsSnapshot.Any(item => item.IsUnavailableForProcessing))
            linkedCts.Cancel();

        var token = linkedCts.Token;
        var keepAwake = SystemIntegration.PowerManagementService.Instance.CreateKeepAwakeScope($"Extracting package '{package.Name}'");

        bool allSuccess = false;
        try
        {
            if (retryCleanup)
            {
                allSuccess = true;
                await RunArchiveCleanupAsync(package, token, pauseEvent);
                return true;
            }
            // 3. Strict Package Completeness Verification:
            // All enabled items in the package MUST be completely finished with status DownloadStatus.Completed.
            // If even a single item is pending, downloading, queued, solving captcha or failed, DO NOT EXTRACT!
            var selection = package.ItemsSnapshot;
            var enabledItems = selection.Where(i => i.IsEnabled).ToArray();
            if (enabledItems.Length == 0)
                return false;

            var pendingCount = enabledItems.Count(i => !i.IsReadyForPostProcessing);
            if (pendingCount > 0)
            {
                AppLogger.Info($"[ArchiveExtractor] Waiting for {pendingCount} incomplete files ({enabledItems.Length - pendingCount}/{enabledItems.Length} completed).");
                return false;
            }

            // Plan registered missing volumes for repair alongside their surviving primary archive.
            var inputs = AdditionalExtractionInputs(package);
            var missingVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!CheckPackageInputs(allowRepair: manualPlan == null && package.AutoPar2Repair)) return false;

            // 5. Find primary archives to extract (.zip, .part1.rar, .7z.001, etc.)
            var sources = manualPlan?.Sources ?? GetPackageArchiveSources(package,
                missingVolumes: missingVolumes.Count == 0 ? null : missingVolumes);

            if (sources.Length == 0)
            {
                AppLogger.Info($"[ArchiveExtractor] No primary archive files found on disk for package '{package.Name}'.");
                return false;
            }
            if (missingVolumes.Count != 0 && !missingVolumes.IsSubsetOf(
                    sources.Where(source => !missingVolumes.Contains(source.Path)).SelectMany(source => source.Files)))
            {
                AppLogger.Warn("[ArchiveExtractor] A missing volume has no surviving primary archive in the package.");
                return false;
            }

            // Only allow a grace period when a downloader still has an input locked.
            await Task.Run(() => WaitForDownloadHandlesAsync(sources, missingVolumes, token), token);

            bool reuseRepair = missingVolumes.Count == 0 && resumePasswordWait && !forceReextract &&
                PackageArchiveSourcesUnchanged(package, sources) &&
                package.NextTaskSteps.Any(step => step.Key == "Par2" && step.State == NextTaskStepState.Done);
            SafeInvoke(() =>
            {
                package.EnsureNextTaskSteps();
                if (package.NextTaskSteps.All(s => s.Key != "Extract"))
                {
                    package.NextTaskSteps.Add(new NextTaskStep
                    {
                        Key = "Extract",
                        Name = package.LowResourceExtraction ? Loc.Get("NextTask_ExtractLowResource") : Loc.Get("NextTask_Extract"),
                        State = NextTaskStepState.Pending
                    });
                }
                if (!reuseRepair) package.ResetNextTasks();
            });

            // 6b. Automatic PAR2 verification and repair before extraction
            if (!reuseRepair && package.AutoPar2Repair)
            {
                token.ThrowIfCancellationRequested();
                bool hasParity = false;
                long lastPar2ReportTicks = 0;
                double lastPar2ReportedPct = -1.0;
                long par2ReportIntervalTicks = Stopwatch.Frequency / 10;

                var par2Success = await Verification.Par2RepairService.Instance.ProcessPackagePar2Async(
                    package,
                    msg => { if (hasParity) SafeInvoke(() => package.StatusMessage = msg); },
                    pct =>
                    {
                        long nowTicks = Stopwatch.GetTimestamp();
                        bool isEdge = (pct <= 0.0 && lastPar2ReportedPct < 0.0) || (pct >= 100.0 && lastPar2ReportedPct < 100.0);
                        if (isEdge || (nowTicks - lastPar2ReportTicks >= par2ReportIntervalTicks && Math.Abs(pct - lastPar2ReportedPct) >= 0.1))
                        {
                            lastPar2ReportTicks = nowTicks;
                            lastPar2ReportedPct = pct;
                            string formatted = Loc.Format("Status_Par2Repairing", pct.ToString("0.0"));
                            SafeInvoke(() => package.StatusMessage = formatted);
                        }
                    }, ct: token, confirmLooseRepair: null, selectionResolved: available => SafeInvoke(() =>
                    {
                        hasParity = available;
                        package.SetPar2StepAvailability(available);
                        if (!available) return;
                        package.SetNextTaskRunning("Par2");
                        package.StatusMessage = Loc.Get("Status_Par2Verifying");
                    }));

                token.ThrowIfCancellationRequested();
                if (!par2Success)
                {
                    AppLogger.Warn("[ArchiveExtractor] Extraction stopped because PAR2 verification or repair did not succeed.");
                    SafeInvoke(() =>
                    {
                        package.SetNextTaskFailed("Par2");
                        if (string.IsNullOrWhiteSpace(package.StatusMessage) ||
                            package.StatusMessage == Loc.Get("Status_Par2Verifying") ||
                            package.StatusMessage == Loc.Get("Status_Extracting"))
                        {
                            package.StatusMessage = Loc.Get("Status_Par2RepairFailedGeneric");
                        }
                    });
                    return false;
                }

                if (hasParity) SafeInvoke(() => package.SetNextTaskDone("Par2"));
            }

            void PasswordCheckpoint()
            {
                token.ThrowIfCancellationRequested();
                lock (package.ArchivePasswordState.Sync)
                    if (package.ArchivePasswordState.Cancelled) throw new OperationCanceledException(token);
                if (package.ItemsSnapshot.Any(item => item.IsUnavailableForProcessing)) throw new OperationCanceledException(token);
                if (pauseEvent.IsSet) return;
                keepAwake.Suspend();
                SafeInvoke(() => package.IsExtractionPaused = true);
                pauseEvent.Wait(token);
                keepAwake.Resume();
                SafeInvoke(() => package.IsExtractionPaused = false);
            }
            // PAR2 can succeed without reconstructing the required volumes, such as with an unrelated intact set.
            if (missingVolumes.Count != 0)
            {
                if (!package.AreDownloadsCompleted) return false;
                enabledItems = package.ItemsSnapshot.Where(item => item.IsEnabled).ToArray();
                if (!CheckPackageInputs(allowRepair: false)) return false;
            }
            var currentSources = GetPackageArchiveSources(package);
            if (!ArchiveSelectionUnchanged(currentSources)) return false;
            if (missingVolumes.Count != 0) sources = currentSources;
            SafeInvoke(() => package.StatusMessage = Loc.Get("ArchivePasswords_Checking"));
            // Staging, publication and cleanup must stay off the calling dispatcher, even for a fast probe.
            var preparation = await Task.Run(() => PreparePackagePasswords(package, sources, PasswordCheckpoint), token)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (!preparation.Ready)
            {
                if (preparation.FailureStatus != null)
                    SafeInvoke(() => { package.SetNextTaskFailed("Extract"); package.StatusMessage = preparation.FailureStatus; });
                else SetPackagePasswordWaiting(package);
                return false;
            }
            SafeInvoke(() =>
            {
                package.RequiresArchivePassword = false;
                package.SetNextTaskRunning("Extract");
                package.StatusMessage = Loc.Get("Status_Extracting");
                package.NotifyArchivePasswordStateChanged();
            });
            string? firstErrorStatus = null;
            var cleanupPlan = CaptureArchiveCleanupPlan(package, inputs);
            var successfullyExtractedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var verified = new List<PreparedPackageArchive>();
            var targets = sources.Select(source => GetPackageExtractionTarget(package, source.Path)).ToArray();
            using var batch = new PackageExtractionWorkspace(targets, package.LowResourceExtraction);
            long lastOverallReportTicks = 0;
            double lastOverallReportedPct = -1.0;
            long overallReportIntervalTicks = Stopwatch.Frequency / 10;
            for (int index = 0; index < preparation.Archives.Length; index++)
            {
                PasswordCheckpoint();
                var archive = preparation.Archives[index];
                string target = targets[index];
                SafeInvoke(() => package.ExtractionDirectory = target);
                int archiveIndex = index;
                var result = await ExtractPreparedPackageArchiveAsync(package, archive, batch, target,
                    message =>
                    {
                        if (ExtractionErrorClassifier.IsExtractionErrorStatus(message)) firstErrorStatus ??= message;
                        SafeInvoke(() => package.StatusMessage = message);
                    },
                    archiveProgress =>
                    {
                        double overall = Math.Min(99.9, (archiveIndex * 100.0 + archiveProgress) / preparation.Archives.Length);
                        long now = Stopwatch.GetTimestamp();
                        if (now - lastOverallReportTicks < overallReportIntervalTicks || Math.Abs(overall - lastOverallReportedPct) < 0.1) return;
                        lastOverallReportTicks = now;
                        lastOverallReportedPct = overall;
                        SafeInvoke(() => package.StatusMessage = Loc.Format("Status_ExtractingProgress", overall.ToString("0.00")));
                    }, token, pauseEvent, keepAwake);
                if (result == null) break;
                verified.Add(result);
                successfullyExtractedFiles.UnionWith(archive.Source.Files);
            }
            PasswordCheckpoint();
            var (shouldDelete, shouldRecycle, deletePar2) = manualPlan?.Cleanup ?? GetArchiveCleanupOptions(package);
            ArchiveCleanupFile[] verifiedPar2 = [];
            if (verified.Count == preparation.Archives.Length)
            {
                if ((shouldDelete || shouldRecycle) && deletePar2 && successfullyExtractedFiles.Count > 0 &&
                    cleanupPlan.Par2Directory is { } par2Directory)
                {
                    verifiedPar2 = await Task.Run(() => FindUntrackedPar2ForCleanupAsync(
                        par2Directory, cleanupPlan, successfullyExtractedFiles, token), token);
                    PasswordCheckpoint();
                }
                using (await PackagePathOperationGate.Instance.EnterAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (!ArchiveSelectionUnchanged(GetPackageArchiveSources(package))) return false;
                    if (manualPlan != null && manualPlan.Cleanup != GetArchiveCleanupOptions(package))
                    {
                        SafeInvoke(() =>
                        {
                            package.SetNextTaskFailed("Extract");
                            package.StatusMessage = Loc.Get("Status_ExtractionPlanChanged");
                        });
                        return false;
                    }
                    var protectedPaths = CaptureOtherPackagePaths(package);
                    SafeInvoke(() =>
                    {
                        protectedPaths.UnionWith(enabledItems.Select(item => item.SaveFilePath).OfType<string>()
                            .Where(path => !string.IsNullOrWhiteSpace(path)));
                        foreach (var item in package.ItemsSnapshot)
                        {
                            // Completed inputs may legitimately produce files named like their sidecars.
                            bool reserveWorkingFiles = !item.IsEnabled || !item.IsReadyForPostProcessing;
                            protectedPaths.UnionWith(ViewModels.MainViewModel.GetItemCandidatePaths(
                                item, package.SaveDirectory, includeWorkingFiles: reserveWorkingFiles));
                        }
                    });
                    protectedPaths.UnionWith(sources.SelectMany(source => source.Files));
                    var published = batch.Publish(protectedPaths, token, preserveExisting: inputs != null);
                    cleanupPlan.ProtectedPaths.UnionWith(published.Select(file => file.Path));
                    SafeInvoke(() => package.RecordExtractedFiles(published));
                }
                CommitPackagePasswordResults(package, verified);
                allSuccess = true;
            }
            else if (package.RequiresArchivePassword) return false;

            bool CheckPackageInputs(bool allowRepair)
            {
                foreach (var item in enabledItems)
                {
                    if (inputs != null && !inputs.Contains(item.Id)) continue;
                    string? path = item.SaveFilePath;
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    {
                        if (allowRepair && !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                            IsArchiveFile(path) && !Directory.Exists(path))
                        {
                            missingVolumes.Add(Path.GetFullPath(path));
                            continue;
                        }
                        AppLogger.Warn($"[ArchiveExtractor] Extraction is waiting for a missing input file: {path}");
                        return false;
                    }
                    if (new FileInfo(path).Length == 0)
                    {
                        AppLogger.Warn($"[ArchiveExtractor] Extraction is waiting for an empty input file: {path}");
                        return false;
                    }
                }
                return true;
            }

            bool ArchiveSelectionUnchanged(PackageArchiveSource[] current)
            {
                if (SamePackageArchiveSources(sources, current)) return true;
                SafeInvoke(() =>
                {
                    package.SetNextTaskFailed("Extract");
                    package.StatusMessage = Loc.Get("Status_ExtractionArchiveSelectionChanged");
                });
                return false;
            }

            if (allSuccess)
            {
                SafeInvoke(() =>
                {
                    // A listed PAR2 step from the previous batch becomes visible again after publication.
                    bool repairHidden = inputs != null && package.AutoPar2Repair &&
                        package.NextTaskSteps.All(step => step.Key != "Par2");
                    // Pending links added during staging did not participate in this publication.
                    package.PreviousExtractionItems = ReferenceEquals(selection, package.ItemsSnapshot)
                        ? null : enabledItems.Select(item => item.Id).ToHashSet();
                    package.SetNextTaskDone("Extract");
                    package.StatusMessage = Loc.Get("Status_CompletedAndExtracted");
                    if (repairHidden || package.PreviousExtractionItems != null)
                    {
                        package.EnsureNextTaskSteps();
                        if (repairHidden && package.IsExtracted) package.SetNextTaskDone("Par2");
                    }
                    package.CompletedAt ??= DateTime.Now;
                });
            }
            else
            {
                SafeInvoke(() =>
                {
                    package.SetNextTaskFailed("Extract");
                    if (!string.IsNullOrWhiteSpace(firstErrorStatus))
                    {
                        package.StatusMessage = firstErrorStatus;
                    }
                    else if (string.IsNullOrWhiteSpace(package.StatusMessage) ||
                        package.StatusMessage == Loc.Get("Status_Completed") ||
                        package.StatusMessage == Loc.Get("Status_Extracting") ||
                        package.StatusMessage.StartsWith(Loc.Get("Status_Extracting") + " (") ||
                        package.StatusMessage == Loc.Get("Status_ExtractionCompleted"))
                    {
                        package.StatusMessage = Loc.Get("Status_CompletedExtractionError");
                    }
                });
            }

            if (allSuccess && (shouldDelete || shouldRecycle) && successfullyExtractedFiles.Count > 0)
            {
                var cleanupState = CreateCleanupState(package, successfullyExtractedFiles, shouldRecycle, deletePar2, cleanupPlan, verifiedPar2);
                var previous = package.PendingArchiveCleanup;
                SafeInvoke(() => package.PendingArchiveCleanup = previous == null ? cleanupState :
                    previous with { Files = [.. previous.Files, .. cleanupState.Files] });
                await RunArchiveCleanupAsync(package, token, pauseEvent, previous);
            }

            SafeInvoke(() =>
            {
                if (allSuccess && package.PreviousExtractionItems != null)
                    package.RecalculateAggregates(force: true);
                DownloadPersistenceService.Instance.RequestSave();
            });
        }
        catch (OperationCanceledException)
        {
            allSuccess = false;
            lock (package.ArchivePasswordState.Sync)
            {
                package.ArchivePasswordState.Cancelled = true;
                package.ArchivePasswordState.ManualRequest = false;
            }
            AppLogger.Info($"[ArchiveExtractor] Extraction for package '{package.Name}' was canceled.");
            SafeInvoke(() =>
            {
                package.IsExtracting = false;
                package.IsExtractionPaused = false;
                package.StatusMessage = Loc.Get("Status_Paused");
                package.RequiresArchivePassword = false;
                foreach (var step in package.NextTaskSteps)
                {
                    if (step.State == NextTaskStepState.Running)
                    {
                        step.State = NextTaskStepState.Pending;
                    }
                }
            });
        }
        catch (Exception ex)
        {
            allSuccess = false;
            SafeInvoke(() =>
            {
                package.SetNextTaskFailed("Extract");
                package.StatusMessage = ExtractionErrorClassifier.BuildStatusMessage(ExtractionErrorClassifier.Classify(ex), ex, string.Empty);
            });
            AppLogger.Error("[ArchiveExtractor] Package extraction failed.", ex);
        }
        finally
        {
            keepAwake.Dispose();
            if (_packageCts.TryRemove(package.Id, out var removedCts))
            {
                try { removedCts.Dispose(); } catch { }
            }
            if (_packagePauseEvents.TryRemove(package.Id, out var pe))
            {
                try { pe.Dispose(); } catch { }
            }
            _pausedPackages.TryRemove(package.Id, out _);
            _extractingPackages.TryRemove(package.Id, out _);
            await SafeInvokeAsync(() =>
            {
                package.IsExtracting = false;
                package.IsExtractionPaused = false;
                if (allSuccess && package.CheckIsFullyCompleted())
                {
                    if (SettingsService.Instance.Settings.AutoCollapseCompletedPackages)
                        package.IsExpanded = false;
                    Download.QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
                }
            }).ConfigureAwait(false);

            // A saved password may have changed while this attempt was still active.
            if ((package.RequiresArchivePassword && CanRetryPackagePasswords(package)) ||
                (allSuccess && package.IsAdditionalExtraction && package.AreDownloadsCompleted))
                Download.QueueManager.Instance.ProcessQueue();

            // The live package list belongs to the dispatcher and may change during extraction.
            await SafeInvokeAsync(() => SystemIntegration.PostDownloadActionService.Instance.Evaluate(
                Download.QueueManager.Instance.Packages)).ConfigureAwait(false);
        }
        return allSuccess;
    }

    private static Task SafeInvokeAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(action).Task;

        action();
        return Task.CompletedTask;
    }

    private static void SafeInvoke(Action action)
    {
        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.Invoke(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// Checks whether the target drive has sufficient free disk space to extract the given number of bytes.
    /// Returns true if sufficient space exists or if free space cannot be queried (e.g. UNC network path).
    /// Returns false if available space is strictly less than required bytes + safety buffer.
    /// </summary>
    public static bool HasSufficientDiskSpace(string targetDirectory, long requiredBytes, out long availableFreeSpace, out long requiredWithBuffer)
    {
        availableFreeSpace = -1;
        // Dynamic safety buffer: at least 50 MB, at most 1 GB, or 5% of uncompressed data
        long safetyBuffer = Math.Min(1024L * 1024L * 1024L, Math.Max(50L * 1024L * 1024L, (long)(requiredBytes * 0.05)));
        requiredWithBuffer = requiredBytes + safetyBuffer;

        try
        {
            if (string.IsNullOrWhiteSpace(targetDirectory))
                return true;

            var fullPath = Path.GetFullPath(targetDirectory);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\") || root.StartsWith("//"))
            {
                // UNC path or network share where DriveInfo is not supported: allow extraction
                return true;
            }

            var driveInfo = new DriveInfo(root);
            if (driveInfo.IsReady)
            {
                availableFreeSpace = driveInfo.AvailableFreeSpace;
                if (availableFreeSpace < requiredWithBuffer)
                {
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ArchiveExtractor] Could not check free disk space for '{targetDirectory}'", ex);
            return true;
        }

        return true;
    }

    internal static async Task WaitForDownloadHandlesAsync(IEnumerable<PackageArchiveSource> sources,
        IReadOnlySet<string> missingVolumes, CancellationToken token)
    {
        foreach (var path in sources.SelectMany(source => source.Files))
        {
            token.ThrowIfCancellationRequested();
            if (missingVolumes.Contains(path)) continue;
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task<bool> ExtractArchiveCoreAsync(
        string archiveFilePath, 
        ArchiveExtractionWorkspace workspace,
        Action<string>? statusCallback = null,
        Action<double>? progressCallback = null,
        string? explicitPassword = null,
        CancellationToken cancellationToken = default,
        ManualResetEventSlim? pauseEvent = null,
        Action<bool>? pauseStateChanged = null,
        bool isArchiveEncrypted = false,
        Action<Exception>? failureCallback = null,
        SystemIntegration.PowerManagementService.KeepAwakeScope? keepAwakeScope = null,
        PackageArchiveSource? source = null)
    {
        var result = await Task.Run(() =>
        {
            var throttle = workspace.Throttle;

            void WaitIfPaused()
            {
                if (pauseEvent != null && !pauseEvent.IsSet)
                {
                    keepAwakeScope?.Suspend();
                    pauseStateChanged?.Invoke(true);
                    statusCallback?.Invoke(Loc.Get("Status_ExtractionPaused"));
                    pauseEvent.Wait(cancellationToken);
                    keepAwakeScope?.Resume();
                    pauseStateChanged?.Invoke(false);
                    statusCallback?.Invoke(Loc.Get("Status_Extracting"));
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(archiveFilePath))
                    return false;

                // 0. Multi-part completeness: report the exact missing follow-up part (e.g. ".part02.rar") up front
                var missingVolume = ExtractionErrorClassifier.FindMissingVolume(archiveFilePath, sourceFiles: source?.Files);
                if (!string.IsNullOrEmpty(missingVolume))
                {
                    AppLogger.Warn($"[ArchiveExtractor] Missing archive part '{missingVolume}' for '{archiveFilePath}'. Extraction not started.");
                    statusCallback?.Invoke(ExtractionErrorClassifier.BuildMissingVolumeStatus(missingVolume));
                    return false;
                }

                using var priority = throttle == null ? null : new ExtractionThrottle.BackgroundPriority();
                var fullTarget = Path.GetFullPath(workspace.OutputDirectory);
                if (!fullTarget.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) &&
                    !fullTarget.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                {
                    fullTarget += Path.DirectorySeparatorChar;
                }

                long lastReportTicks = 0;
                double lastReportedPct = -1.0;
                long reportIntervalTicks = Stopwatch.Frequency / 10; // Throttle to max 10 Hz (100ms)

                void ReportCurrentProgress(double pct, bool force = false)
                {
                    long nowTicks = Stopwatch.GetTimestamp();
                    bool isCompletion = pct >= 100.0 && lastReportedPct < 100.0;
                    bool hasMinDelta = lastReportedPct < 0.0 || Math.Abs(pct - lastReportedPct) >= 0.1;
                    if ((force && Math.Abs(pct - lastReportedPct) > 0.0001) || isCompletion || (nowTicks - lastReportTicks >= reportIntervalTicks && hasMinDelta))
                    {
                        lastReportTicks = nowTicks;
                        lastReportedPct = pct;
                        if (progressCallback != null)
                        {
                            progressCallback.Invoke(pct);
                        }
                        else
                        {
                            // Publication and the final integrity check are still pending.
                            string pctStr = Math.Min(pct, 99.0).ToString("0.00");
                            statusCallback?.Invoke(Loc.Format("Status_ExtractingProgress", pctStr));
                        }
                    }
                }

                ReportCurrentProgress(0.0, force: true);

                var readerOptions = !isArchiveEncrypted && explicitPassword == null && (source == null || source.Files.Length == 1) &&
                    archiveFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    ? new SharpCompress.Readers.ReaderOptions { Providers = ArchiveEntryDecoder.ZipProviders }
                    : new SharpCompress.Readers.ReaderOptions { Password = explicitPassword };
                using var archive = OpenArchiveSource(archiveFilePath, readerOptions, source, throttle != null);

                if (archive == null)
                    return false;

                ValidateEncryptedArchiveLayout(archive);
                var validEntries = archive.Entries.Where(e => !e.IsDirectory && !string.IsNullOrEmpty(e.Key)).ToList();
                if (validEntries.Any(entry => !entry.IsComplete))
                    throw new EndOfStreamException("Incomplete archive entry.");
                var totalEntries = validEntries.Count;
                long totalBytes = 0;
                foreach (var entry in validEntries)
                {
                    try { if (entry.Size > 0) totalBytes += entry.Size; } catch { }
                }

                long requiredBytes = totalBytes > 0 ? totalBytes : (File.Exists(archiveFilePath) ? new FileInfo(archiveFilePath).Length : 0);
                if (requiredBytes > 0 && !HasSufficientDiskSpace(fullTarget, requiredBytes, out long availableFreeSpace, out long requiredWithBuffer))
                {
                    var reqFormatted = BytesToHumanReadableConverter.FormatBytes(requiredBytes);
                    var freeFormatted = BytesToHumanReadableConverter.FormatBytes(availableFreeSpace);
                    var errorMsg = Loc.Format("Status_ExtractionInsufficientDiskSpace", reqFormatted, freeFormatted);
                    AppLogger.Error($"[ArchiveExtractor] Insufficient disk space to extract '{archiveFilePath}' into '{fullTarget}'. Required: {reqFormatted} (with buffer: {BytesToHumanReadableConverter.FormatBytes(requiredWithBuffer)}), Available: {freeFormatted}.");
                    statusCallback?.Invoke(errorMsg);
                    return false;
                }

                long completedBytes = 0;
                int completedEntries = 0;

                var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var directory in archive.Entries.Where(entry => entry.IsDirectory && !string.IsNullOrEmpty(entry.Key)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (directory.Key is "." or "./" or ".\\") continue;
                    WaitIfPaused();
                    throttle?.StartFile(cancellationToken);
                    Directory.CreateDirectory(GetSafeArchiveDestination(fullTarget, directory.Key!));
                }

                using var solidReader = ArchiveEntryDecoder.OpenSolidReader(archive, validEntries);
                var files = solidReader == null ? validEntries : ArchiveEntryDecoder.ReadSolidFiles(solidReader, validEntries);
                foreach (var entry in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WaitIfPaused();
                    var destinationPath = GetSafeArchiveDestination(fullTarget, entry.Key!);
                    if (!destinations.Add(destinationPath)) throw new InvalidDataException("Duplicate archive destination.");
                    bool knownLength = isArchiveEncrypted || archive.Type is SharpCompress.Common.ArchiveType.Zip or
                        SharpCompress.Common.ArchiveType.Rar or SharpCompress.Common.ArchiveType.SevenZip or SharpCompress.Common.ArchiveType.Tar;
                    long declaredLength = entry.Size;

                    var entryDir = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(entryDir) && !Directory.Exists(entryDir))
                    {
                        Directory.CreateDirectory(entryDir);
                    }

                    throttle?.StartFile(cancellationToken);
                    long entryExtractedBytes = 0;
                    try
                    {
                        bool useBlockDecoder = solidReader != null || ArchiveEntryDecoder.CanDecodeWithCrc(entry);
                        int bufferSize = useBlockDecoder ? 1 :
                            knownLength && declaredLength <= ArchiveEntryDecoder.BufferSize ? 4096 : ArchiveEntryDecoder.BufferSize;
                        var options = FileOptions.SequentialScan;
                        // Keep large writes paced on disk instead of flushing an entire file in one burst.
                        if (throttle != null && (!knownLength || declaredLength > ArchiveEntryDecoder.BufferSize))
                            options |= FileOptions.WriteThrough;
                        using var outputStream = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.ReadWrite,
                            FileShare.None, bufferSize, options);
                        if (throttle != null) VerificationFileIo.LowerPriority(outputStream);
                        using var controlledOutput = new ArchiveEntryOutputStream(outputStream, bytesWritten =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            WaitIfPaused();
                            if (knownLength && (declaredLength < 0 || bytesWritten > declaredLength - entryExtractedBytes))
                                throw new InvalidDataException("Archive entry exceeds its declared length.");
                            throttle?.Write(bytesWritten, cancellationToken);
                            entryExtractedBytes += bytesWritten;
                            double pct = totalBytes > 0
                                ? (double)(completedBytes + entryExtractedBytes) / totalBytes * 100.0
                                : totalEntries > 0
                                    ? ((double)completedEntries + (entry.Size > 0 ? (double)entryExtractedBytes / entry.Size : 0)) / totalEntries * 100.0
                                    : 0;
                            ReportCurrentProgress(Math.Clamp(pct, 0, 100));
                        });
                        if (useBlockDecoder)
                            ArchiveEntryDecoder.WriteWithCrc(entry, controlledOutput, solidReader);
                        else
                            entry.WriteTo(controlledOutput, new ExtractionOptions { CheckCrc = true, BufferSize = ArchiveEntryDecoder.BufferSize });
                        outputStream.Flush(flushToDisk: true);
                        workspace.VerifiedHashes.Add(destinationPath, controlledOutput.VerifyWrittenBytes(
                            outputStream.SafeFileHandle, cancellationToken, read =>
                            {
                                WaitIfPaused();
                                throttle?.ReadBack(read, cancellationToken);
                            }));
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
                        throw;
                    }

                    if (knownLength && entryExtractedBytes != declaredLength)
                        throw new InvalidDataException("Archive entry length mismatch.");

                    completedBytes += entry.Size > 0 ? entry.Size : entryExtractedBytes;
                    completedEntries++;

                    if (totalBytes > 0)
                    {
                        double pct = Math.Clamp((double)completedBytes / totalBytes * 100.0, 0.0, 100.0);
                        ReportCurrentProgress(pct);
                    }
                    else if (totalEntries > 0)
                    {
                        double pct = Math.Clamp((double)completedEntries / totalEntries * 100.0, 0.0, 100.0);
                        ReportCurrentProgress(pct);
                    }
                }

                ReportCurrentProgress(100.0, force: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                AppLogger.Info($"[ArchiveExtractor] Extraction canceled for '{archiveFilePath}'.");
                statusCallback?.Invoke(Loc.Get("Status_Paused"));
                return false;
            }
            catch (UnsupportedEncryptedVolumesException ex)
            {
                failureCallback?.Invoke(ex);
                statusCallback?.Invoke(Loc.Get("Status_ExtractionUnsupportedEncryptedVolumes"));
                return false;
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException ||
                                       ex is SharpCompress.Common.CryptographicException)
            {
                failureCallback?.Invoke(ex);
                statusCallback?.Invoke(Loc.Get("Status_ExtractionPasswordProtected"));
                return false;
            }
            catch (SharpCompress.Common.ArchiveException aex) when (aex.Message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                                                                    aex.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase))
            {
                failureCallback?.Invoke(aex);
                statusCallback?.Invoke(Loc.Get("Status_ExtractionPasswordProtected"));
                return false;
            }
            catch (Exception ex)
            {
                failureCallback?.Invoke(ex);
                AppLogger.Warn("[ArchiveExtractor] Archive extraction failed.");
                var errorKind = ExtractionErrorClassifier.Classify(ex);
                statusCallback?.Invoke(ExtractionErrorClassifier.BuildStatusMessage(errorKind, ex, archiveFilePath, source?.Files));
                return false;
            }
        }).ConfigureAwait(false);
        return result;
    }


    /// <summary>
    /// Checks whether a given file is a temporary, partial, sidecar, or discardable cache file.
    /// Such files must never be moved to the Windows Recycle Bin; they must be deleted directly
    /// or moved to the Windows Temp directory.
    /// </summary>
    public static bool IsTempFile(string filePath, bool allowTempDirectoryMatch = true)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        try
        {
            var fileName = Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(fileName)) return false;

            // 1. Files located directly within the standard Windows Temp directory root
            // (e.g. %TEMP%\tempfile.data, but not inside structured subdirectories where user packages might reside)
            if (allowTempDirectoryMatch)
            {
                var winTemp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullPath = Path.GetFullPath(filePath);
                var fileDir = Path.GetDirectoryName(fullPath)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.IsNullOrWhiteSpace(fileDir) && string.Equals(fileDir, winTemp, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // 2. Known temporary, partial, and sidecar extensions
            if (fileName.EndsWith(".part.segments", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".segments", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".reepax_tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".aria2", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".cache", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".incomplete", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 3. Patterns: temporary prefix (~, ~$), permission test files, or contains .tmp. / .temp.
            if (fileName.StartsWith("~") ||
                fileName.StartsWith("__perm_test_", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("Reepax_del_", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains(".tmp.", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains(".temp.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Permanently deletes a temporary file directly without sending it to the Recycle Bin.
    /// If direct deletion fails (e.g. temporary file lock or sharing violation), moves the file
    /// to the standard Windows Temp directory (%TEMP%) and nowhere else.
    /// </summary>
    /// <returns>Whether the original path was removed or was already absent.</returns>
    public static bool DeleteOrMoveToTemp(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return true;

        try
        {
            File.Delete(filePath);
            return !File.Exists(filePath);
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch
        {
            try
            {
                var winTemp = Path.GetTempPath();
                var fullPath = Path.GetFullPath(filePath);
                // If not already inside Windows Temp directory, move it there
                if (!fullPath.StartsWith(winTemp, StringComparison.OrdinalIgnoreCase))
                {
                    var destName = "Reepax_del_" + Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(filePath);
                    var destPath = Path.Combine(winTemp, destName);
                    File.Move(filePath, destPath, overwrite: true);
                    return !File.Exists(filePath);
                }
                return !File.Exists(filePath);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Recursively scans a directory and permanently deletes all temporary files
    /// (e.g. .part, .part.segments, .tmp, .temp, .reepax_tmp, etc.)
    /// directly from disk using DeleteOrMoveToTemp, ensuring they never end up in
    /// the Windows Recycle Bin.
    /// </summary>
    public static void PurgeTemporaryFilesInDirectory(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return;

        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    if (IsTempFile(file.FullName, allowTempDirectoryMatch: false))
                    {
                        if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                            file.Attributes &= ~FileAttributes.ReadOnly;

                        DeleteOrMoveToTemp(file.FullName);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Recursively removes all empty subdirectories in bottom-up order.
    /// </summary>
    public static void CleanEmptySubdirectories(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return;

        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            var subDirs = dirInfo.EnumerateDirectories("*", SearchOption.AllDirectories)
                                 .OrderByDescending(d => d.FullName.Length)
                                 .ToList();

            foreach (var subDir in subDirs)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(subDir.FullName).Any())
                    {
                        if ((subDir.Attributes & FileAttributes.ReadOnly) != 0)
                            subDir.Attributes &= ~FileAttributes.ReadOnly;

                        subDir.Delete();
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public static void StripReadOnlyAttributes(string dirPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
                dirInfo.Attributes &= ~FileAttributes.ReadOnly;

            foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                        file.Attributes &= ~FileAttributes.ReadOnly;
                }
                catch { }
            }

            foreach (var subDir in dirInfo.EnumerateDirectories("*", SearchOption.AllDirectories))
            {
                try
                {
                    if ((subDir.Attributes & FileAttributes.ReadOnly) != 0)
                        subDir.Attributes &= ~FileAttributes.ReadOnly;
                }
                catch { }
            }
        }
        catch { }
    }

}
