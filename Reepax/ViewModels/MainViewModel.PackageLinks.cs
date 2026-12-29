using System.IO;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    internal IEqualityComparer<string> PackageUrlComparer { get; init; } = DownloadUrlComparer.Instance;

    private HashSet<string> IndexUrls(IEnumerable<string?> urls)
    {
        var index = new HashSet<string>(PackageUrlComparer);
        foreach (var url in urls)
            if (!string.IsNullOrWhiteSpace(url))
                index.Add(url);
        return index;
    }

    public void AddLinksFromText(
        string rawText,
        string? customPackageName = null,
        bool autoExtractArchives = false,
        bool? lowResourceExtraction = null,
        string? customDownloadDir = null,
        bool deleteArchiveAfterExtraction = false,
        bool moveArchiveToRecycleBin = false,
        bool autoResolveHostLinks = false)
    {
        RunWhenCleanupPathsAvailable(() => AddLinksFromTextCore(rawText, customPackageName, autoExtractArchives,
            lowResourceExtraction, customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks));
    }

    private void AddLinksFromTextCore(
        string rawText,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return;

        // Web page link crawler
        var webPageUrl = WebPageLinkExtractor.FindExtractablePageUrl(rawText);
        if (webPageUrl != null)
        {
            _ = AddWebPagePackageAsync(webPageUrl, customPackageName, autoExtractArchives, lowResourceExtraction,
                customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks);
            return;
        }

        var extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: true);
        if (extracted.Count == 0)
        {
            extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: false);
        }
        if (extracted.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        var packages = AddLinkPackages(extracted, customPackageName, autoExtractArchives, lowResourceExtraction,
            customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks);
        if (packages.Count > 0)
            _ = ResolvePackageSizesAsync(packages);
    }

    private List<DownloadPackage> AddLinkPackages(
        List<ExtractedLink> extracted,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks,
        WebPageExtractionResult? page = null)
    {
        List<DownloadPackage> newPackages;
        try
        {
            string directory = PackageImportTargets.ResolveDownloadDirectory(customDownloadDir,
                _settingsService.Settings.DefaultDownloadDirectory);
            newPackages = PackageGrouper.GroupLinksIntoPackages(extracted, directory, customPackageName,
                autoExtractArchives, lowResourceExtraction, deleteArchiveAfterExtraction, moveArchiveToRecycleBin,
                autoResolveHostLinks);
            if (newPackages.Any(package => !PackageImportTargets.CanReservePackageDirectory(package.SaveDirectory)))
                throw new IOException("Package directory unavailable.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusSummary = Loc.Get("Status_DownloadTargetCannotBeReserved");
            RenameFailureNotification(StatusSummary);
            return [];
        }

        if (!TryAssignNewDownloadTargets(newPackages.SelectMany(package => package.ItemsSnapshot)))
        {
            RenameFailureNotification(StatusSummary);
            return [];
        }

        if (page?.DirectDownload != null)
        {
            var item = newPackages.Single().Items.Single();
            item.TotalBytes = page.TotalSizeBytes.GetValueOrDefault();
            item.ExpectedChecksum = page.DirectDownloadChecksum;
            item.IsMetadataResolved = true;
            newPackages[0].RecalculateAggregates();
        }

        foreach (var package in newPackages)
        {
            package.EnsureNextTaskSteps();
            Packages.Add(package);
        }

        RecalculateGlobalStats();
        StatusSummary = page == null
            ? Loc.Format("Status_LinksAddedResolvingSizes", extracted.Count)
            : Loc.Format("Status_PackageUpdated", newPackages[0].Name);
        return newPackages;
    }

    /// <summary>
    /// Adds more links to an existing package (running or completed).
    /// Files are stored directly in the package directory; if the queue is running, they start immediately.
    /// </summary>
    public void AddLinksToPackage(DownloadPackage? package, string rawText, bool? autoResolveHostLinks = null)
    {
        RunWhenCleanupPathsAvailable(() => AddLinksToPackageCore(package, rawText, autoResolveHostLinks));
    }

    private void AddLinksToPackageCore(DownloadPackage? package, string rawText, bool? autoResolveHostLinks)
    {
        if (package == null || !Packages.Contains(package) || string.IsNullOrWhiteSpace(rawText))
            return;

        var extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: true);
        if (extracted.Count == 0)
        {
            extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: false);
        }
        if (extracted.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        bool isUpdate = UpdateDetector.IsUpdatePackage(package) ||
                        UpdateDetector.IsUpdate(rawText) ||
                        extracted.Any(UpdateDetector.IsUpdateLink);

        if (isUpdate)
        {
            LinkMetadataResolverService.TryUpdatePackageNameUnderLease(package);
        }

        bool autoQueue = _queueManager.IsRunning && package.IsEnabled;
        int crypticIndex = package.Items.Count;
        int added = 0;
        var newlyAddedItems = new List<DownloadItem>();
        var originals = IndexUrls(package.Items.Select(item => item.OriginalUrl));

        foreach (var link in extracted)
        {
            if (originals.Contains(link.Url))
                continue;

            var cleanFileName = PackageGrouper.MakeSafeFileName(link.RawFileName);
            if (string.IsNullOrWhiteSpace(cleanFileName) ||
                cleanFileName == "download_file" ||
                LinkExtractor.IsPureNumericOrHash(cleanFileName))
            {
                cleanFileName = $"{package.Name}.part{++crypticIndex:D2}.rar";
            }

            var effectiveSaveDir = !string.IsNullOrWhiteSpace(package.SaveDirectory)
                ? package.SaveDirectory
                : SettingsService.Instance.Settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(effectiveSaveDir))
            {
                effectiveSaveDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            var item = new DownloadItem
            {
                PackageId = package.Id,
                // OriginalUrl remains the page URL (allows re-resolve for expired links)
                OriginalUrl = link.Url,
                DirectDownloadUrl = link.DirectDownloadUrl,
                FileName = cleanFileName,
                HosterName = link.Hoster.DisplayName,
                HosterIconKey = link.Hoster.IconKey,
                SaveFilePath = Path.Combine(effectiveSaveDir, cleanFileName),
                Status = autoQueue ? DownloadStatus.Queued : DownloadStatus.Paused,
                StatusMessage = autoQueue ? Loc.Get("Status_Queued") : Loc.Get("Status_Paused")
            };

            newlyAddedItems.Add(item);
            added++;
        }

        if (added == 0)
        {
            StatusSummary = Loc.Get("Status_AllLinksAlreadyInPackage");
            return;
        }

        if (!TryAssignNewDownloadTargets(newlyAddedItems))
            return;
        package.AutoResolveHostLinks = !isUpdate && (autoResolveHostLinks ?? package.AutoResolveHostLinks);
        package.AppendLinks(newlyAddedItems);
        SortChangedItemLists([package]);
        if (autoQueue) PostDownloadActionService.Instance.NotifyWorkStarted();
        RecalculateGlobalStats();
        StatusSummary = Loc.Format("Status_LinksAddedToPackage", added, package.Name);

        DownloadPersistenceService.Instance.SaveDownloads(Packages);

        if (autoQueue)
        {
            _queueManager.ProcessQueue();
        }

        _ = ResolvePackageSizesAsync(new[] { package }, newlyAddedItems);
    }

    /// <summary>
    /// Edits an existing package: updates options (extraction, directory, name),
    /// removes deleted links, and adds new links. Existing links preserve status &amp; progress.
    /// </summary>
    public async Task EditPackageAsync(
        DownloadPackage? package,
        string newRawText,
        string? newPackageName,
        string? newDownloadDirectory,
        bool autoExtractArchives,
        bool lowResourceExtraction,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        string? originalDownloadDirectory = null)
    {
        if (package == null || !Packages.Contains(package) || string.IsNullOrWhiteSpace(newRawText))
            return;

        var directoryBeforeEdit = originalDownloadDirectory ?? package.SaveDirectory;

        var newExtractedLinks = LinkExtractor.ExtractPackageEditLinks(newRawText, package.ItemsSnapshot);
        if (newExtractedLinks.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        if (IsBusy || _isChangingDownloadPaths)
        {
            StatusSummary = Loc.Get("Status_DownloadPathBusy");
            RenameFailureNotification(StatusSummary);
            return;
        }

        _isChangingDownloadPaths = true;
        IsBusy = true;
        BusyMessage = Loc.Get("Status_ChangingDownloadPath");
        IReadOnlyList<DownloadItem> reservedItems = Array.Empty<DownloadItem>();
        bool renamingDirectory = false;
        bool extractAfterEdit = false;
        List<DownloadItem>? addedItems = null;
        try
        {
            using var lease = await PackagePathOperationGate.Instance.EnterAsync();
            if (!Packages.Contains(package)) return;

            var name = string.IsNullOrWhiteSpace(newPackageName) ? package.Name : newPackageName.Trim();
            bool rename = !string.Equals(package.Name, name, StringComparison.Ordinal);
            var directory = string.IsNullOrWhiteSpace(newDownloadDirectory) ? package.SaveDirectory : newDownloadDirectory.Trim();
            bool relocate = !string.IsNullOrWhiteSpace(newDownloadDirectory) &&
                (string.IsNullOrWhiteSpace(directoryBeforeEdit) ||
                 !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                     Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryBeforeEdit)), StringComparison.OrdinalIgnoreCase));
            renamingDirectory = rename && !relocate;
            var plan = renamingDirectory ? package.PrepareDirectoryRename(name) : null;
            if (relocate || plan != null)
            {
                var items = package.ItemsSnapshot;
                if (items.Any(item => item.IsUnavailableForProcessing) || IsPackageBusyForPathChange(package))
                {
                    StatusSummary = Loc.Get("Status_DownloadPathBusy");
                    RenameFailureNotification(StatusSummary);
                    return;
                }
                reservedItems = items;
                foreach (var item in reservedItems) item.SetPathChangePending(true);
                if (IsPackageBusyForPathChange(package))
                    throw new InvalidOperationException("The package is being processed.");
                if (relocate)
                {
                    if (!ConfirmRecoveredPathsForMove([package], out var confirmedPaths)) return;
                    var allPackages = Packages.ToArray();
                    var plans = await Task.Run(() => PackageDirectoryMoveService.Prepare([package], allPackages,
                        directory, useExactDestination: true, confirmedPaths: confirmedPaths));
                    plan = plans.Single();
                }
            }

            var (removed, added) = PreparePackageLinks(package, newExtractedLinks, name, plan?.Target ?? package.SaveDirectory);
            if (!TryAssignNewDownloadTargets(added, plan))
            {
                RenameFailureNotification(StatusSummary);
                return;
            }

            bool cleaned = true;
            if (relocate) cleaned = await ExecuteDownloadPathPlanAsync(plan!);
            else if (plan != null) package.ApplyDirectoryRename(plan);
            if (rename) package.RenameAfterRelocation(name);
            renamingDirectory = false;

            extractAfterEdit = EditPackageCore(package, newExtractedLinks, removed, added, autoExtractArchives, lowResourceExtraction,
                deleteArchiveAfterExtraction, moveArchiveToRecycleBin);
            addedItems = added;
            if (!cleaned)
            {
                StatusSummary = Loc.Format("Status_DownloadPathsCleanupIncomplete", 1);
                RenameFailureNotification(StatusSummary);
            }
        }
        catch (Exception)
        {
            AppLogger.Warn("[MainViewModel] Could not apply package changes.");
            StatusSummary = renamingDirectory ? Loc.Get("Status_PackageRenameFailed") : Loc.Format("Status_DownloadPathFailed", 0, 1);
            RenameFailureNotification(StatusSummary);
        }
        finally
        {
            foreach (var item in reservedItems) item.SetPathChangePending(false);
            _isChangingDownloadPaths = false;
            IsBusy = false;
            BusyMessage = string.Empty;
            _queueManager.ProcessQueue();
        }
        if (addedItems?.Count > 0)
            _ = ResolvePackageSizesAsync(new[] { package }, addedItems);
        if (extractAfterEdit)
            _ = Services.Extractor.ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package);
    }

    internal (List<DownloadItem> Removed, List<DownloadItem> Added) PreparePackageLinks(
        DownloadPackage package, List<ExtractedLink> newExtractedLinks, string name, string directory)
    {
        // An entered URL can match either stored URL. A resolved URL can only match a stored direct URL.
        var entered = IndexUrls(newExtractedLinks.Select(link => link.Url));
        var resolved = IndexUrls(newExtractedLinks.Select(link => link.DirectDownloadUrl));
        var originals = IndexUrls(package.Items.Select(item => item.OriginalUrl));
        var direct = IndexUrls(package.Items.Select(item => item.DirectDownloadUrl));

        var itemsToRemove = new List<DownloadItem>();
        foreach (var item in package.Items)
        {
            if (entered.Contains(item.OriginalUrl) ||
                (item.DirectDownloadUrl is { } url && (entered.Contains(url) || resolved.Contains(url))))
                continue;

            itemsToRemove.Add(item);
        }

        int crypticIndex = package.Items.Count - itemsToRemove.Count;
        var newlyAddedItems = new List<DownloadItem>();
        if (string.IsNullOrWhiteSpace(directory))
            directory = SettingsService.Instance.Settings.DefaultDownloadDirectory;
        if (string.IsNullOrWhiteSpace(directory))
            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (var link in newExtractedLinks)
        {
            if (originals.Contains(link.Url) || direct.Contains(link.Url) ||
                (link.DirectDownloadUrl is { } url && direct.Contains(url)))
                continue;

            var cleanFileName = PackageGrouper.MakeSafeFileName(link.RawFileName);
            if (string.IsNullOrWhiteSpace(cleanFileName) ||
                cleanFileName == "download_file" ||
                LinkExtractor.IsPureNumericOrHash(cleanFileName))
            {
                cleanFileName = $"{name}.part{++crypticIndex:D2}.rar";
            }

            var item = new DownloadItem
            {
                PackageId = package.Id,
                OriginalUrl = link.Url,
                DirectDownloadUrl = link.DirectDownloadUrl,
                FileName = cleanFileName,
                HosterName = link.Hoster.DisplayName,
                HosterIconKey = link.Hoster.IconKey,
                SaveFilePath = Path.Combine(directory, cleanFileName)
            };

            newlyAddedItems.Add(item);
        }
        return (itemsToRemove, newlyAddedItems);
    }

    private bool EditPackageCore(DownloadPackage package, List<ExtractedLink> newExtractedLinks,
        List<DownloadItem> itemsToRemove, List<DownloadItem> newlyAddedItems,
        bool autoExtractArchives, bool lowResourceExtraction, bool deleteArchiveAfterExtraction, bool moveArchiveToRecycleBin)
    {
        bool autoExtractChangedToTrue = !package.AutoExtractArchives && autoExtractArchives;
        bool autoQueue = _queueManager.IsRunning && package.IsEnabled;
        foreach (var item in newlyAddedItems)
        {
            item.Status = autoQueue ? DownloadStatus.Queued : DownloadStatus.Paused;
            item.StatusMessage = autoQueue ? Loc.Get("Status_Queued") : Loc.Get("Status_Paused");
        }

        package.AutoExtractArchives = autoExtractArchives;
        package.LowResourceExtraction = lowResourceExtraction;
        package.DeleteArchiveAfterExtraction = deleteArchiveAfterExtraction;
        package.MoveArchiveToRecycleBin = moveArchiveToRecycleBin;
        package.EnsureNextTaskSteps();
        foreach (var item in itemsToRemove)
        {
            _queueManager.CloseBrowserWindowForItem(item);
            _ = DownloadEngine.Instance.CancelOrPauseDownload(item.Id);
            package.Items.Remove(item);
        }
        package.AppendLinks(newlyAddedItems);
        SortChangedItemLists([package]);
        if (autoQueue && newlyAddedItems.Count > 0) PostDownloadActionService.Instance.NotifyWorkStarted();

        if (package.AutoResolveHostLinks &&
            (UpdateDetector.IsUpdatePackage(package) || newExtractedLinks.Any(UpdateDetector.IsUpdateLink)))
            package.AutoResolveHostLinks = false;

        package.RecalculateAggregates();
        RecalculateGlobalStats();
        StatusSummary = Loc.Format("Status_PackageUpdated", package.Name);

        DownloadPersistenceService.Instance.SaveDownloads(Packages);

        if (autoQueue && newlyAddedItems.Count > 0)
        {
            _queueManager.ProcessQueue();
        }

        // Start retroactive extraction only after path reservations have been released.
        return autoExtractChangedToTrue && package.Items.Count > 0 &&
            package.Items.Where(i => i.IsEnabled).All(i => i.Status == DownloadStatus.Completed);
    }

    /// <summary>
    /// Loads a web page and uses its title as the fallback package name.
    /// The UI is locked via <see cref="IsBusy"/> during the process.
    /// </summary>
    private async Task AddWebPagePackageAsync(
        string pageUrl,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks)
    {
        if (IsBusy)
        {
            StatusSummary = Loc.Get("Status_ExtractionAlreadyRunning");
            return;
        }

        IsBusy = true;
        List<DownloadPackage>? packagesToAnalyze = null;
        try
        {
            var progress = new SynchronousProgress<WebPageExtractionProgress>(update =>
            {
                _webPageExtractionProgress = update;
                BusyMessage = update.GetLocalizedText();
            });
            var result = await WebPageLinkExtractor.ExtractAsync(pageUrl, progress);

            if (result.DirectDownload == null && result.Links.Count == 0)
            {
                StatusSummary = Loc.Get("Status_NoValidLinksFound");
                return;
            }

            if (result.DirectDownload == null)
            {
                if (string.IsNullOrWhiteSpace(customPackageName))
                    customPackageName = result.PageTitle;
                else if (UpdateDetector.IsUpdate(result.PageTitle))
                {
                    // Keep title-only update detection when the user supplies a different name.
                    foreach (var link in result.Links)
                        link.ContextTitle ??= result.PageTitle;
                }
            }

            using var pathLease = await PackagePathOperationGate.Instance.EnterAsync();
            packagesToAnalyze = AddLinkPackages(result.DirectDownload is { } direct ? [direct] : result.Links,
                customPackageName, autoExtractArchives,
                lowResourceExtraction, customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin,
                autoResolveHostLinks, result);
        }
        catch (Exception ex)
        {
            StatusSummary = ex.Message;
        }
        finally
        {
            _webPageExtractionProgress = null;
            IsBusy = false;
            BusyMessage = string.Empty;
        }

        if (packagesToAnalyze != null && packagesToAnalyze.Count > 0)
        {
            _ = ResolvePackageSizesAsync(packagesToAnalyze);
        }
    }

    public async Task ResolvePackageSizesAsync(
        IEnumerable<DownloadPackage> packages,
        IEnumerable<DownloadItem>? specificItems = null)
    {
        var specificList = specificItems?.ToList();
        var candidates = packages.Distinct().ToArray();
        await _metadataAnalysisGate.WaitAsync();
        bool started = false;
        try
        {
            var jobs = candidates.Select(package => (Package: package,
                Items: LinkMetadataResolverService.GetPendingMetadataItems(package, specificList)))
                .Where(job => job.Items.Length > 0).ToArray();
            if (jobs.Length == 0) return;
            started = true;
            int version = ++_metadataAnalysisVersion;
            MetadataAnalysisTotal = jobs.Sum(job => job.Items.Length);
            MetadataAnalysisCompleted = 0;
            IsAnalyzingMetadata = true;
            IsBusy = true;
            BusyMessage = Loc.Format("Busy_AnalyzingMetadata", 0, MetadataAnalysisTotal);
            int completed = 0;
            foreach (var job in jobs)
            {
                int offset = completed;
                var progress = new SynchronousProgress<MetadataAnalysisProgress>(state =>
                {
                    if (IsAnalyzingMetadata && version == _metadataAnalysisVersion)
                    {
                        MetadataAnalysisCompleted = Math.Clamp(Math.Max(MetadataAnalysisCompleted, offset + state.Completed), 0, MetadataAnalysisTotal);
                        BusyMessage = Loc.Format("Busy_AnalyzingMetadata", MetadataAnalysisCompleted, MetadataAnalysisTotal);
                    }
                });
                await MetadataResolver.ResolvePackageMetadataAsync(job.Package, targetItems: job.Items, analysisProgress: progress);
                completed += job.Items.Length;
                MetadataAnalysisCompleted = completed;
                BusyMessage = Loc.Format("Busy_AnalyzingMetadata", completed, MetadataAnalysisTotal);
                job.Package.RecalculateAggregates();
                RecalculateGlobalStats();
            }

            RecalculateGlobalStats();

            DownloadPersistenceService.Instance.SaveDownloads(Packages);
        }
        catch (Exception)
        {
            AppLogger.Warn("[MainViewModel] Could not finish metadata analysis.");
        }
        finally
        {
            try
            {
                if (started)
                {
                    IsAnalyzingMetadata = false;
                    IsBusy = false;
                    BusyMessage = string.Empty;
                    RecalculateGlobalStats();
                }
            }
            finally { _metadataAnalysisGate.Release(); }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        // Finish progress updates before analysis returns and clears its status.
        public void Report(T value) => SafeInvoke(() => report(value));
    }
}
