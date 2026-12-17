using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Browser;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Verification;

namespace Reepax.Services.Download;

public partial class QueueManager
{
    private static readonly Lazy<QueueManager> _instance = new(CreateInstance);
    public static QueueManager Instance => _instance.Value;
    public static bool IsInitialized => _instance.IsValueCreated;

    private static QueueManager CreateInstance()
    {
        var queue = new QueueManager();
        SettingsService.Instance.ArchivePasswordsChanged += (_, _) => queue.RetryWaitingArchivePasswords();
        return queue;
    }

    private void RetryWaitingArchivePasswords()
    {
        if (IsRunning && Packages.Any(package => package.RequiresArchivePassword &&
            ArchiveExtractionService.Instance.CanRetryPackagePasswords(package)))
            ProcessQueue();
    }

    private readonly object _lock = new();
    private bool _isRunning;

    /// <summary>windowId -> item currently assigned to this browser window.</summary>
    private readonly Dictionary<int, DownloadItem> _windowItems = new();

    private IBrowserWindowHost? _browserHost;

    /// <summary>Prevents stacked cooldown resumptions of the queue.</summary>
    private bool _continuationScheduled;

    /// <summary>Guards against concurrent execution of ProcessQueue passes (0 = idle, 1 = processing).</summary>
    private int _isProcessingQueue;

    /// <summary>Tracks whether another queue pass was requested while processing was already underway (0 = none, 1 = requested).</summary>
    private int _reprocessRequested;

    private int _maxConcurrentDownloads = 2;
    public int MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set
        {
            var clamped = Math.Clamp(value, 1, 10);
            int previous = _maxConcurrentDownloads;
            _maxConcurrentDownloads = clamped;
            if (previous != clamped)
            {
                OnMaxConcurrentDownloadsChanged(clamped, previous);
            }
        }
    }

    private void OnMaxConcurrentDownloadsChanged(int newLimit, int previousLimit)
    {
        if (newLimit < previousLimit)
        {
            EnforceMaxConcurrentDownloads();
        }
        else if (newLimit > previousLimit)
        {
            lock (_lock)
            {
                if (!IsRunning) return;
            }
            ProcessQueue();
        }
    }

    /// <summary>Test hook: overrides the count of active downloads in DownloadEngine.</summary>
    public Func<int>? ActiveDownloadsCountOverride { get; set; }

    internal Func<DownloadPackage, Task<bool>> ExtractPackageAsync { get; set; } =
        package => Extractor.ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package);

    internal Action PlayPackageCompletionSound { get; set; } =
        () => Audio.AudioNotificationService.Instance.PlayCompletionSound();

    private int GetActiveDownloadsCount()
    {
        return ActiveDownloadsCountOverride?.Invoke() ?? DownloadEngine.Instance.ActiveDownloadsCount;
    }

    public event Action<bool>? QueueStateChanged;

    /// <summary>
    /// Pool of external browser windows (Scenario C). In production, an instance of
    /// <see cref="BrowserWindowManager"/>; in tests, a fake implementation or null.
    /// </summary>
    public IBrowserWindowHost? BrowserHost
    {
        get => _browserHost;
        set
        {
            if (_browserHost != null)
            {
                _browserHost.WindowCapacityChanged -= OnBrowserWindowCapacityChanged;
            }
            _browserHost = value;
            if (_browserHost != null)
            {
                _browserHost.WindowCapacityChanged += OnBrowserWindowCapacityChanged;
            }
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning != value)
            {
                _isRunning = value;
                SafeInvoke(() => QueueStateChanged?.Invoke(_isRunning));
            }
        }
    }

    public ObservableCollection<DownloadPackage> Packages { get; set; } = new();

    public QueueManager() : this(subscribeToDownloadEvents: true)
    {
    }

    internal QueueManager(bool subscribeToDownloadEvents)
        : this(subscribeToDownloadEvents, static (item, token) => ChecksumVerificationService.Instance.VerifyFileIntegrityAsync(item, token))
    {
    }

    internal QueueManager(bool subscribeToDownloadEvents, Func<DownloadItem, CancellationToken, Task<ChecksumVerificationResult>> verifyCompletion)
    {
        _verifyCompletion = verifyCompletion ?? throw new ArgumentNullException(nameof(verifyCompletion));
        if (subscribeToDownloadEvents)
        {
            DownloadEngine.Instance.DownloadCompleted += OnBackgroundDownloadCompleted;
            DownloadEngine.Instance.DownloadFailed += OnBackgroundDownloadFailed;
            DownloadEngine.Instance.DownloadCancelled += OnBackgroundDownloadCancelled;
        }

        // Restore saved download packages, items, progress, and selection states from AppData
        try
        {
            var saved = Storage.DownloadPersistenceService.Instance.LoadDownloads();
            foreach (var pkg in saved)
            {
                Packages.Add(pkg);
            }
        }
        catch (Exception ex)
        {
            Storage.AppLogger.Error("Failed to restore downloads", ex);
        }

        Storage.DownloadPersistenceService.Instance.TrackPackages(Packages);
    }

    private void OnBrowserWindowCapacityChanged()
    {
        ProcessQueue();
    }

    public void StartQueue()
    {
        lock (_lock)
        {
            IsRunning = true;
            var packageSnapshot = Packages.ToArray();
            foreach (var pkg in packageSnapshot)
            {
                if (!pkg.IsEnabled)
                    continue;

                var itemSnapshot = pkg.Items.ToArray();
                foreach (var item in itemSnapshot)
                {
                    if (!item.IsEnabled || item.IsUnavailableForProcessing)
                        continue;

                    if (item.Status == DownloadStatus.Paused)
                    {
                        SafeInvoke(() =>
                        {
                            item.Status = DownloadStatus.Queued;
                            item.StatusMessage = Loc.Get("Status_Queued");
                        });
                    }

                    // Remove trickle mode when starting the queue
                    if (item.IsTrickling)
                    {
                        SafeInvoke(() =>
                        {
                            item.IsTrickling = false;
                            if (item.Status == DownloadStatus.Downloading)
                            {
                                item.StatusMessage = Loc.Get("Status_Downloading");
                            }
                        });
                    }
                }
                SafeInvoke(() => pkg.RecalculateAggregates());
            }
        }
        ProcessQueue();
        SystemIntegration.PostDownloadActionService.Instance.NotifyWorkStarted();
    }

    private static int _shutdownState = 0;

    internal static void ResetShutdownStateForTesting()
    {
        Interlocked.Exchange(ref _shutdownState, 0);
    }

    private static int _powerLockAcquired = 0;

    private void UpdatePowerState()
    {
        bool hasActive = GetCurrentlyActiveItems().Count > 0;
        if (hasActive)
        {
            if (Interlocked.CompareExchange(ref _powerLockAcquired, 1, 0) == 0)
            {
                SystemIntegration.PowerManagementService.Instance.AcquireKeepAwake("Active Downloads");
            }
        }
        else
        {
            if (Interlocked.CompareExchange(ref _powerLockAcquired, 0, 1) == 1)
            {
                SystemIntegration.PowerManagementService.Instance.ReleaseKeepAwake("No Active Downloads");
            }
        }
    }

    public static void PerformSafeShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownState, 1) != 0)
            return;

        try
        {
            Extractor.ArchiveExtractionService.Instance.CancelAllExtractions();
        }
        catch { }

        try
        {
            SystemIntegration.PowerManagementService.Instance.ReleaseAll();
        }
        catch { }

        try
        {
            Instance.StopQueue(isExiting: true);
        }
        catch (Exception ex)
        {
            Storage.AppLogger.Error("[QueueManager] Error during StopQueue in SafeShutdown", ex);
        }

        try
        {
            Storage.SettingsService.Instance.SaveSettings();
        }
        catch { }

        try
        {
            SystemIntegration.TrayIconService.Instance.Dispose();
        }
        catch { }
    }

    public void StopQueue(bool isExiting = false)
    {
        lock (_lock)
        {
            IsRunning = false;
        }

        if (Interlocked.CompareExchange(ref _powerLockAcquired, 0, 1) == 1)
        {
            SystemIntegration.PowerManagementService.Instance.ReleaseKeepAwake("Queue Stopped");
        }

        if (isExiting)
        {
            try
            {
                Extractor.ArchiveExtractionService.Instance.CancelAllExtractions();
            }
            catch { }
        }

        if (!isExiting)
        {
            foreach (var item in Packages.ToArray().SelectMany(package => package.ItemsSnapshot))
                _ = DownloadEngine.Instance.PauseBrowserResponseAsync(item);
        }
        CloseAllBrowserWindows(preserveBrowserResponses: !isExiting);
        DownloadEngine.Instance.PauseAll(waitForCompletion: isExiting, timeoutMs: 3000, preserveBrowserResponses: !isExiting);

        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            var itemSnapshot = pkg.Items.ToArray();
            foreach (var item in itemSnapshot)
            {
                if (item.Status is DownloadStatus.Downloading or 
                    DownloadStatus.InBrowser or 
                    DownloadStatus.InBrowserSlot1 or 
                    DownloadStatus.InBrowserSlot2 or 
                    DownloadStatus.SolvingCaptcha or 
                    DownloadStatus.WaitingForBrowser or
                    DownloadStatus.Queued)
                {
                    item.IsTrickling = false;
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = !item.IsEnabled ? Loc.Get("Status_Skipped") : Loc.Get("Status_Paused");
                    item.SpeedBytesPerSecond = 0;
                    item.RemainingSeconds = 0;
                    item.CurrentSlot = null;

                    if (!string.IsNullOrWhiteSpace(item.SaveFilePath))
                    {
                        var partFile = item.SaveFilePath + ".part";
                        if (File.Exists(partFile))
                        {
                            try
                            {
                                // For chunked downloads, the .part file is pre-allocated to full size;
                                // actual progress resides in the .segments sidecar (sum of Done values).
                                var segmentedBytes = Storage.DownloadPersistenceService.GetSegmentedDownloadedBytes(item.SaveFilePath);
                                if (segmentedBytes.HasValue)
                                {
                                    item.DownloadedBytes = segmentedBytes.Value;
                                }
                                else
                                {
                                    var len = new FileInfo(partFile).Length;
                                    if (len > item.DownloadedBytes)
                                    {
                                        item.DownloadedBytes = len;
                                    }
                                }

                                if (item.TotalBytes > 0)
                                {
                                    item.ProgressPercentage = Math.Clamp((double)item.DownloadedBytes / item.TotalBytes * 100.0, 0, 100);
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            pkg.RecalculateAggregates();
        }

        Storage.DownloadPersistenceService.Instance.SaveDownloads(Packages, sync: isExiting);
    }

    public void ProcessQueue()
    {
        lock (_lock)
        {
            if (!IsRunning)
            {
                UpdatePowerState();
                return;
            }
        }

        // Signal that a queue processing pass is required
        Interlocked.Exchange(ref _reprocessRequested, 1);

        // If another thread is currently processing the queue, it will observe _reprocessRequested == 1
        // and run another iteration. Non-blocking reentry prevents deadlocks with the UI thread.
        if (Interlocked.CompareExchange(ref _isProcessingQueue, 1, 0) != 0)
        {
            return;
        }

        bool lockReleased = false;
        try
        {
            while (true)
            {
                // Reset request flag prior to executing the pass. Any concurrent event during the pass will set it to 1.
                Interlocked.Exchange(ref _reprocessRequested, 0);

                // 1. Ensure active downloads do not exceed limit (e.g. after reducing the limit)
                EnforceMaxConcurrentDownloads();

                PrepareQueuedIntegrityChecks();
                ResumeWaitingBrowserResponses();

                // 2. Scenario A: start waiting direct downloads
                StartWaitingDirectDownloads();

                // 3. Scenario B + C: browser windows (FastHost -> hidden/auto-resolving,
                //    other hosters -> visible with captcha)
                AssignBrowserWindows();

                // 4. Check for completed packages that have pending auto-extractions
                CheckPendingExtractions();

                // 5. Update power management keep-awake state
                UpdatePowerState();

                lock (_lock)
                {
                    if (!IsRunning)
                    {
                        break;
                    }
                }

                // Check if another request arrived while this pass was executing
                if (Volatile.Read(ref _reprocessRequested) == 0)
                {
                    lockReleased = true;
                    Interlocked.Exchange(ref _isProcessingQueue, 0);

                    // Recheck whether another request arrived just before or during releasing
                    if (Volatile.Read(ref _reprocessRequested) != 0 &&
                        Interlocked.CompareExchange(ref _isProcessingQueue, 1, 0) == 0)
                    {
                        lockReleased = false;
                        continue;
                    }

                    return;
                }
            }
        }
        finally
        {
            if (!lockReleased)
            {
                Interlocked.Exchange(ref _isProcessingQueue, 0);
            }
        }
    }

    /// <summary>
    /// Checks for packages where all downloads are finished and auto-extraction is pending.
    /// Ensures extraction starts automatically even after app restarts or if the last file was not an archive.
    /// </summary>
    private void CheckPendingExtractions()
    {
        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            if (!pkg.ItemsSnapshot.Any(item => item.IsUnavailableForProcessing) &&
                pkg.AutoExtractArchives &&
                !pkg.IsExtracted &&
                pkg.AreDownloadsCompleted &&
                !pkg.NextTaskSteps.Any(s => s.Key == "Extract" && s.State != NextTaskStepState.Pending) &&
                !Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id) &&
                Extractor.ArchiveExtractionService.Instance.CanExtractPackage(pkg))
            {
                _ = ExtractPackageAsync(pkg);
            }
        }
    }

    /// <summary>
    /// Ensures that the number of concurrent active downloads (including browser windows)
    /// does not exceed the configured limit (MaxConcurrentDownloads).
    /// If the limit is decreased (e.g. from 4 to 2), excess recently started downloads
    /// are cleanly stopped and returned to "Queued" status.
    /// </summary>
    public void EnforceMaxConcurrentDownloads()
    {
        var activeItems = GetCurrentlyActiveItems();
        int max = _maxConcurrentDownloads;

        if (activeItems.Count <= max)
            return;

        int excessCount = activeItems.Count - max;

        // Excess active items at the tail of the queue (most recently started) are placed back into queued state
        var itemsToDemote = activeItems.TakeLast(excessCount).ToList();

        foreach (var item in itemsToDemote)
        {
            DemoteActiveItemToQueued(item);
        }

        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            pkg.RecalculateAggregates();
        }

        Storage.DownloadPersistenceService.Instance.RequestSave();
    }

    public List<DownloadItem> GetCurrentlyActiveItems()
    {
        var result = new List<DownloadItem>();
        var seenIds = new HashSet<Guid>();

        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            var itemsSnapshot = pkg.Items.ToArray();
            foreach (var item in itemsSnapshot)
            {
                if (IsItemActive(item) && seenIds.Add(item.Id))
                {
                    result.Add(item);
                }
            }
        }

        lock (_lock)
        {
            foreach (var item in _windowItems.Values)
            {
                if (IsItemActive(item) && seenIds.Add(item.Id))
                {
                    result.Add(item);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Checks whether any download is currently actively streaming, waiting in a browser slot,
    /// solving captcha, or waiting in the active queue, or if archive extraction or PAR2 work is in progress.
    /// </summary>
    public bool HasActiveDownloads()
    {
        if (GetActiveDownloadsCount() > 0)
            return true;

        if (GetCurrentlyActiveItems().Count > 0)
            return true;

        if (Extractor.ArchiveExtractionService.Instance.IsAnyExtracting || Verification.Par2RepairService.Instance.HasActiveRepairs)
            return true;

        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            if (!pkg.IsEnabled)
                continue;

            if (pkg.IsExtracting || Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id))
                return true;

            if (pkg.Status == DownloadStatus.Downloading)
                return true;

            var itemsSnapshot = pkg.Items.ToArray();
            foreach (var item in itemsSnapshot)
            {
                if (!item.IsEnabled)
                    continue;

                if (item.IsVerifyingIntegrity || IsItemActive(item))
                    return true;

                if (IsRunning && (item.Status == DownloadStatus.Queued || item.Status == DownloadStatus.WaitingForBrowser))
                    return true;
            }
        }

        return false;
    }

    internal bool IsItemActive(DownloadItem item)
    {
        if (item.IsVerifyingIntegrity ||
            item.Status == DownloadStatus.Queued ||
            item.Status == DownloadStatus.Paused ||
            item.Status == DownloadStatus.Completed ||
            item.Status == DownloadStatus.Failed ||
            item.Status == DownloadStatus.Aborted)
        {
            return false;
        }

        return item.Status is DownloadStatus.Downloading or
                              DownloadStatus.InBrowser or
                              DownloadStatus.InBrowserSlot1 or
                              DownloadStatus.InBrowserSlot2 or
                              DownloadStatus.SolvingCaptcha or
                              DownloadStatus.WaitingForBrowser ||
               DownloadEngine.Instance.IsDownloading(item.Id);
    }

    public void DemoteActiveItemToQueued(DownloadItem item)
    {
        item.Status = DownloadStatus.Queued;
        item.StatusMessage = Loc.Get("Status_Queued");
        item.IsTrickling = false;
        item.SpeedBytesPerSecond = 0;
        item.RemainingSeconds = 0;
        item.CurrentSlot = null;

        SafeInvoke(() =>
        {
            item.IsTrickling = false;
            item.Status = DownloadStatus.Queued;
            item.StatusMessage = Loc.Get("Status_Queued");
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
            item.CurrentSlot = null;
        });

        if (DownloadEngine.Instance.PauseBrowserResponseAsync(item) != null) return;
        if (DownloadEngine.Instance.IsDownloading(item.Id))
        {
            var pauseTask = DownloadEngine.Instance.CancelOrPauseDownload(item.Id, waitForCompletion: false, demotingToQueued: true);
            if (pauseTask != null && !pauseTask.IsCompleted)
            {
                _ = pauseTask.ContinueWith(_ => ProcessQueue(), TaskScheduler.Default);
            }
        }

        int? windowIdToClose = null;
        lock (_lock)
        {
            foreach (var kvp in _windowItems)
            {
                if (kvp.Value.Id == item.Id)
                {
                    windowIdToClose = kvp.Key;
                    break;
                }
            }
            if (windowIdToClose.HasValue)
            {
                _windowItems.Remove(windowIdToClose.Value);
            }
        }

        if (windowIdToClose.HasValue)
        {
            CloseBrowserWindow(windowIdToClose.Value);
        }
    }

    // ==================== Scenario A: Direct downloads ====================

    private void StartWaitingDirectDownloads()
    {
        bool startedOne = false;

        while (GetActiveDownloadsCount() < MaxConcurrentDownloads)
        {
            var nextDirectItem = FindNextWaitingDirectItem();
            if (nextDirectItem == null)
                break;

            SafeInvoke(() =>
            {
                if (nextDirectItem.IsUnavailableForProcessing)
                    return;
                nextDirectItem.Status = DownloadStatus.Downloading;
                nextDirectItem.StatusMessage = Loc.Get("Status_Starting");
            });

            if (nextDirectItem.IsUnavailableForProcessing)
                continue;
            _ = DownloadEngine.Instance.ResumeDownloadAsync(nextDirectItem);
            startedOne = true;

            // Brief cooldown between download starts to prevent hoster rate limits
            break;
        }

        if (startedOne)
        {
            var moreWaiting = FindNextWaitingDirectItem() != null &&
                              GetActiveDownloadsCount() < MaxConcurrentDownloads;
            if (moreWaiting)
            {
                ScheduleProcessQueueContinuation(150, 400);
            }
        }
    }

    private DownloadItem? FindNextWaitingDirectItem()
    {
        var packageSnapshot = Packages.ToArray();
        foreach (var package in packageSnapshot)
        {
            if (!package.IsEnabled)
                continue;

            var itemsSnapshot = package.Items.ToArray();
            foreach (var item in itemsSnapshot)
            {
                if (!item.IsEnabled || item.IsUnavailableForProcessing)
                    continue;

                if (item.Status == DownloadStatus.Queued && item.PendingVerification == null &&
                    !string.IsNullOrWhiteSpace(item.DirectDownloadUrl) &&
                    !item.DirectDownloadUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) &&
                    !DownloadEngine.Instance.IsDownloading(item.Id))
                {
                    return item;
                }
            }
        }
        return null;
    }

    // ==================== Scenario B + C: Browser Windows (hidden & visible) ====================

    private void AssignBrowserWindows()
    {
        var host = BrowserHost;
        if (host == null)
            return;

        // Browser windows share the same concurrency budget as active downloads:
        // "Concurrent Downloads" applies to running downloads + waiting browser windows combined.
        // Otherwise windows would open for links whose downloads would have to wait anyway.
        while (GetBrowserSlotCount() + GetActiveDownloadsCount() < MaxConcurrentDownloads)
        {
            var next = FindNextBrowserItem();
            if (next == null)
                return;

            var (nextItem, hidden) = next.Value;

            int openedWindowId = 0;
            var opened = UiInvoke(() => !nextItem.IsUnavailableForProcessing && host.TryOpenWindow(nextItem, hidden, out openedWindowId));
            if (!opened)
            {
                // Opening cooldown active — host will notify via WindowCapacityChanged
                return;
            }
            var windowId = openedWindowId;

            bool removalPending;
            lock (_lock)
            {
                removalPending = nextItem.IsUnavailableForProcessing;
                if (!removalPending)
                    _windowItems[windowId] = nextItem;
            }

            if (removalPending)
            {
                CloseBrowserWindow(windowId);
                continue;
            }

            // Set status synchronously so FindNextBrowserItem won't pick the item again
            nextItem.Status = DownloadStatus.InBrowser;
            nextItem.CurrentSlot = windowId;
            nextItem.StatusMessage = hidden
                ? Loc.Get("Status_ResolvingDirectLink")
                : Loc.Format("Status_BrowserWindowWaiting", windowId);
        }
    }

    /// <summary>
    /// Finds the next item that requires a browser window.
    /// hidden = true for FastHost links with active auto-resolve: window stays hidden,
    /// automatically resolves direct link, and closes (runs in a full browser to pass challenges).
    /// </summary>
    private (DownloadItem Item, bool Hidden)? FindNextBrowserItem()
    {
        var packageSnapshot = Packages.ToArray();
        foreach (var package in packageSnapshot)
        {
            if (!package.IsEnabled)
                continue;

            var itemsSnapshot = package.Items.ToArray();
            foreach (var item in itemsSnapshot)
            {
                if (!item.IsEnabled || item.IsUnavailableForProcessing)
                    continue;

                // Item needs browser loading if it is queued and has no direct download URL yet,
                // or if its direct URL is a blob: URL (which only exists in browser memory and cannot be fetched via HttpClient).
                bool isBlob = item.DirectDownloadUrl?.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) == true;
                if (item.Status == DownloadStatus.Queued && item.PendingVerification == null &&
                    !DownloadEngine.Instance.IsDownloading(item.Id) &&
                    (string.IsNullOrWhiteSpace(item.DirectDownloadUrl) || isBlob))
                {
                    if (isBlob)
                    {
                        // Invalidate stale in-memory blob URL so the browser worker re-resolves the original page cleanly
                        item.DirectDownloadUrl = null;
                    }

                    item.IsNormalized = true;
                    bool hidden = package.AutoResolveHostLinks &&
                                  item.IsFastHost &&
                                  !item.FastHostResolveFailed;
                    return (item, hidden);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Called by browser window once download stream starts (interception).
    /// Download continues inside the app (DownloadEngine), and the window is closed.
    /// </summary>
    public async Task OnDownloadInterceptedAsync(
        int windowId, 
        string directUrl, 
        string? cookies, 
        string? userAgent, 
        string? referer, 
        string? suggestedFileName,
        DownloadCookieContext? cookieContext = null)
    {
        DownloadItem? item;
        TaskCompletionSource<bool>? pathOperation;

        lock (_lock)
        {
            if (!_windowItems.TryGetValue(windowId, out item))
                return;
            _windowItems.Remove(windowId);
            pathOperation = item.IsUnavailableForProcessing ? null : RegisterPathOperation(item);
        }

        if (pathOperation == null)
        {
            CloseBrowserWindow(windowId);
            return;
        }

        try
        {
            if (!Packages.Any(p => p.Items.Contains(item)))
                return;

            bool isBlob = directUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
            using (await PackagePathOperationGate.Instance.EnterAsync())
            {
                SafeInvoke(() =>
                {
                    if (item.IsUnavailableForProcessing)
                        return;
                    item.DirectDownloadUrl = isBlob ? null : directUrl;
                    item.Cookies = cookies;
                    item.CookieContext = cookieContext ?? DownloadCookieContext.FromHeader(directUrl, cookies);
                    item.UserAgent = userAgent;
                    item.Referer = referer;
                    if (!item.IsCustomName && !string.IsNullOrWhiteSpace(suggestedFileName) && !suggestedFileName.Equals("download", StringComparison.OrdinalIgnoreCase))
                    {
                        item.Rename(suggestedFileName, isUserAction: false);
                        var pkg = Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
                        if (pkg != null && !pkg.IsCustomName)
                            Extractor.LinkMetadataResolverService.TryUpdatePackageNameUnderLease(pkg);
                    }
                });
            }

            if (item.IsUnavailableForProcessing)
                return;
            if (!isBlob && GetActiveDownloadsCount() < MaxConcurrentDownloads)
            {
                _ = DownloadEngine.Instance.StartDownloadAsync(item, directUrl, cookies, userAgent, referer,
                    suggestedFileName, item.CookieContext);
            }
            else
            {
                SafeInvoke(() =>
                {
                    if (item.IsUnavailableForProcessing)
                        return;
                    item.Status = DownloadStatus.Queued;
                    item.StatusMessage = Loc.Get("Status_Waiting");
                    item.CurrentSlot = null;
                });
            }
        }
        finally
        {
            CloseBrowserWindow(windowId);
            SafeInvoke(() =>
            {
                if (item.IsUnavailableForProcessing && item.Status is DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha)
                {
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = Loc.Get("Status_BrowserWindowClosed");
                    item.CurrentSlot = null;
                }
            });
            CompletePathOperation(item, pathOperation);
            ProcessQueue();
        }
    }

    /// <summary>
    /// Pauses all active and queued downloads immediately.
    /// </summary>
    public void PauseAll() => PauseAllTrickle();

    /// <summary>
    /// Pauses browser responses in place and stops other transfers with resumable partial files.
    /// Queue will not start new downloads; open browser windows (captchas) remain untouched.
    /// </summary>
    public void PauseAllTrickle()
    {
        lock (_lock)
        {
            IsRunning = false;
        }

        var packageSnapshot = Packages.ToArray();
        foreach (var pkg in packageSnapshot)
        {
            var itemSnapshot = pkg.Items.ToArray();
            foreach (var item in itemSnapshot)
            {
                if (item.Status == DownloadStatus.Downloading)
                {
                    item.IsTrickling = false;
                    _ = DownloadEngine.Instance.PauseBrowserResponseAsync(item) ?? DownloadEngine.Instance.CancelOrPauseDownload(item.Id);
                    SafeInvoke(() =>
                    {
                        item.Status = DownloadStatus.Paused;
                        item.StatusMessage = Loc.Get("Status_Paused");
                        item.SpeedBytesPerSecond = 0;
                        item.RemainingSeconds = 0;
                    });
                }
                else if (item.Status == DownloadStatus.Queued)
                {
                    SafeInvoke(() =>
                    {
                        item.Status = DownloadStatus.Paused;
                        item.StatusMessage = Loc.Get("Status_Paused");
                        item.SpeedBytesPerSecond = 0;
                        item.CurrentSlot = null;
                    });
                }
            }
            SafeInvoke(() => pkg.RecalculateAggregates());
        }

        Storage.DownloadPersistenceService.Instance.SaveDownloads(Packages);
    }

    /// <summary>
    /// Called when user manually closes a browser window.
    /// The item is paused (not reopened immediately) and can be resumed later.
    /// </summary>
    public void OnBrowserWindowClosed(int windowId)
    {
        DownloadItem? item;
        lock (_lock)
        {
            if (!_windowItems.TryGetValue(windowId, out item))
                return;
            _windowItems.Remove(windowId);
        }

        SafeInvoke(() =>
        {
            if (item.Status is DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.Downloading)
            {
                item.Status = DownloadStatus.Paused;
                item.RecordSessionDuration();
                item.StatusMessage = Loc.Get("Status_BrowserWindowClosed");
                item.CurrentSlot = null;
            }
        });

        ProcessQueue();
    }

    /// <summary>
    /// Called when a browser window failed to initialize or navigate.
    /// </summary>
    public void OnWindowNavigationFailed(int windowId, string errorMessage)
    {
        DownloadItem? item;
        lock (_lock)
        {
            _windowItems.TryGetValue(windowId, out item);
            _windowItems.Remove(windowId);
        }

        if (item != null)
        {
            SafeInvoke(() =>
            {
                item.Status = DownloadStatus.Failed;
                item.SetDownloadFailure(new DownloadFailure { Kind = DownloadFailureKind.Http });
                item.CurrentSlot = null;
            });
        }

        CloseBrowserWindow(windowId);
        ProcessQueue();
    }

    private void CloseBrowserWindow(int windowId)
    {
        var host = BrowserHost;
        if (host == null)
            return;

        SafeInvoke(() => host.CloseWindow(windowId));
    }

    /// <summary>
    /// Detaches and closes any active browser window associated with the specified item.
    /// </summary>
    public void CloseBrowserWindowForItem(DownloadItem? item)
    {
        if (item == null)
            return;

        List<int> windowIdsToClose = new();
        lock (_lock)
        {
            foreach (var kv in _windowItems)
            {
                if (ReferenceEquals(kv.Value, item) || kv.Value.Id == item.Id)
                {
                    windowIdsToClose.Add(kv.Key);
                }
            }

            foreach (var id in windowIdsToClose)
            {
                _windowItems.Remove(id);
            }
        }

        item.CurrentSlot = null;

        foreach (var id in windowIdsToClose)
        {
            CloseBrowserWindow(id);
        }
    }

    /// <summary>
    /// Detaches and closes any active browser windows associated with the specified items.
    /// </summary>
    public void CloseBrowserWindowsForItems(IEnumerable<DownloadItem>? items)
    {
        if (items == null)
            return;

        var itemList = items.ToList();
        if (itemList.Count == 0)
            return;

        var itemIds = new HashSet<Guid>(itemList.Select(i => i.Id));
        List<int> windowIdsToClose = new();
        lock (_lock)
        {
            foreach (var kv in _windowItems)
            {
                if (itemIds.Contains(kv.Value.Id) || itemList.Any(i => ReferenceEquals(kv.Value, i)))
                {
                    windowIdsToClose.Add(kv.Key);
                }
            }

            foreach (var id in windowIdsToClose)
            {
                _windowItems.Remove(id);
            }
        }

        foreach (var item in itemList)
        {
            item.CurrentSlot = null;
        }

        foreach (var id in windowIdsToClose)
        {
            CloseBrowserWindow(id);
        }
    }

    private void CloseAllBrowserWindows(bool preserveBrowserResponses = false)
    {
        if (preserveBrowserResponses)
        {
            int[] close;
            lock (_lock)
            {
                close = _windowItems.Where(pair => !DownloadEngine.Instance.HasBrowserResponse(pair.Value.Id)).Select(pair => pair.Key).ToArray();
                foreach (int id in close) _windowItems.Remove(id);
            }
            foreach (int id in close) CloseBrowserWindow(id);
            return;
        }
        lock (_lock)
        {
            _windowItems.Clear();
        }

        var host = BrowserHost;
        if (host == null)
            return;

        SafeInvoke(host.CloseAllWindows);
    }

    // ==================== Pause / Resume ====================

    /// <summary>
    /// Pauses browser responses in place; other downloads retain their resumable partial files.
    /// A hard stop also closes the original browser response.
    /// </summary>
    public void PauseItem(DownloadItem? item, bool hardStop = false)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        item.IsTrickling = false;
        if (!hardStop && DownloadEngine.Instance.PauseBrowserResponseAsync(item) != null)
        {
            SafeInvoke(() =>
            {
                item.Status = DownloadStatus.Paused;
                item.StatusMessage = Loc.Get("Status_Paused");
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
                item.CurrentSlot = null;
                Packages.FirstOrDefault(package => package.Id == item.PackageId || package.Items.Contains(item))?.RecalculateAggregates();
            });
            ProcessQueue();
            return;
        }
        var pauseTask = DownloadEngine.Instance.CancelOrPauseDownload(item.Id);

        int? windowIdToClose = null;
        lock (_lock)
        {
            var entry = _windowItems.FirstOrDefault(kv => ReferenceEquals(kv.Value, item));
            if (entry.Value != null)
            {
                _windowItems.Remove(entry.Key);
                windowIdToClose = entry.Key;
            }
        }

        // Set status and update package aggregates before closing the window so any close-handlers see Paused status
        SafeInvoke(() =>
        {
            item.Status = DownloadStatus.Paused;
            item.StatusMessage = Loc.Get("Status_Paused");
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
            item.CurrentSlot = null;

            var pkg = Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
            pkg?.RecalculateAggregates();
        });

        if (windowIdToClose.HasValue)
        {
            CloseBrowserWindow(windowIdToClose.Value);
        }

        if (pauseTask == null || pauseTask.IsCompleted)
        {
            ProcessQueue();
        }
    }

    public void ResumeItem(DownloadItem? item) => ResumeItemCore(item, triggerProcessQueue: true);

    private bool ResumeItemCore(DownloadItem? item, bool triggerProcessQueue)
    {
        if (item == null || item.IsUnavailableForProcessing || !item.IsEnabled || item.Status == DownloadStatus.Completed)
            return false;

        if (item.IsVerifyingIntegrity || !PrepareRejectedDownload(item))
            return false;

        item.ClearDownloadFailure();
        item.IsTrickling = false;

        if (IsBrowserWindowClosedMessage(item.StatusMessage))
        {
            item.DirectDownloadUrl = null;
            item.ClearDownloadFailure();
        }

        // Ensure queue is running so resuming an item actually processes
        lock (_lock)
        {
            if (!IsRunning)
            {
                IsRunning = true;
            }
        }

        if (item.PendingVerification != null || DownloadEngine.Instance.HasBrowserResponse(item.Id))
        {
            item.Status = DownloadStatus.Queued;
            item.StatusMessage = Loc.Get("Status_Queued");
            if (triggerProcessQueue) ProcessQueue();
            return true;
        }

        if (!string.IsNullOrWhiteSpace(item.DirectDownloadUrl) &&
            !item.DirectDownloadUrl.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            if (GetActiveDownloadsCount() < MaxConcurrentDownloads)
            {
                _ = DownloadEngine.Instance.ResumeDownloadAsync(item);
            }
            else
            {
                SafeInvoke(() =>
                {
                    item.Status = DownloadStatus.Queued;
                    item.StatusMessage = Loc.Get("Status_Waiting");
                    item.CurrentSlot = null;
                });
            }
            return false;
        }
        else
        {
            SafeInvoke(() =>
            {
                if (item.DirectDownloadUrl?.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) == true)
                {
                    item.DirectDownloadUrl = null;
                }
                item.Status = DownloadStatus.Queued;
                item.StatusMessage = Loc.Get("Status_Queued");
                item.CurrentSlot = null;
            });
            if (triggerProcessQueue)
            {
                ProcessQueue();
            }
            return true;
        }
    }

    public void RetryItem(DownloadItem? item) => RetryItemCore(item, null);

    internal void RetryItemWithoutLegacyMd5(DownloadItem item, string confirmedChecksum) =>
        RetryItemCore(item, confirmedChecksum);

    private void RetryItemCore(DownloadItem? item, string? confirmedChecksum)
    {
        if (item == null || item.IsUnavailableForProcessing || item.IsVerifyingIntegrity ||
            item.Status == DownloadStatus.Completed || IsItemActive(item) || DownloadEngine.Instance.IsDownloading(item.Id))
            return;

        if (confirmedChecksum != null &&
            !string.Equals(confirmedChecksum, GetRetryableLegacyMd5(item), StringComparison.Ordinal))
            return;

        if (!PrepareRejectedDownload(item))
            return;

        if (confirmedChecksum != null)
            item.ExpectedChecksum = null;

        // Ensure item and parent package are enabled
        item.IsEnabled = true;
        var pkg = Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
        if (pkg != null && !pkg.IsEnabled)
        {
            pkg.IsEnabled = true;
        }

        // Clear any stale direct URL or error state
        item.DirectDownloadUrl = null;
        item.ClearDownloadFailure();
        item.IsTrickling = false;
        item.RetryCount = 0;
        item.LastVerificationError = null;
        item.FastHostResolveFailed = false;

        SafeInvoke(() =>
        {
            item.Status = DownloadStatus.Queued;
            item.StatusMessage = Loc.Get("Status_Queued");
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
            item.CurrentSlot = null;
        });

        // Ensure queue is running
        lock (_lock)
        {
            if (!IsRunning)
            {
                IsRunning = true;
            }
        }

        if (confirmedChecksum != null) DownloadPersistenceService.Instance.RequestSave();
        ProcessQueue();
        SafeInvoke(() => pkg?.RecalculateAggregates());
    }

    internal enum ItemAction { None, Pause, Resume, Retry }

    private static bool IsBrowserWindowClosedMessage(string? message) =>
        message == Loc.Get("Status_BrowserWindowClosed") ||
        message?.Contains("Browser window closed", StringComparison.OrdinalIgnoreCase) == true ||
        message?.Contains("Browser-Fenster geschlossen", StringComparison.OrdinalIgnoreCase) == true;

    internal static ItemAction GetItemAction(DownloadStatus status, string? message) => status switch
    {
        DownloadStatus.Completed => ItemAction.None,
        DownloadStatus.Downloading or DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
            DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha => ItemAction.Pause,
        DownloadStatus.Failed => ItemAction.Retry,
        _ => IsBrowserWindowClosedMessage(message) ? ItemAction.Retry : ItemAction.Resume
    };

    public void ToggleItemPause(DownloadItem? item)
    {
        if (item == null)
            return;

        switch (GetItemAction(item.Status, item.StatusMessage))
        {
            case ItemAction.Pause:
                PauseItem(item);
                break;
            case ItemAction.Resume:
                ResumeItem(item);
                break;
            case ItemAction.Retry:
                RetryItem(item);
                break;
        }
    }

    public void PausePackage(DownloadPackage? package)
    {
        if (package == null || package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        var itemsSnapshot = package.Items.ToArray();
        var itemsToPause = itemsSnapshot
            .Where(item => item.Status != DownloadStatus.Completed &&
                           (item.Status is DownloadStatus.Downloading or
                                           DownloadStatus.InBrowser or
                                           DownloadStatus.InBrowserSlot1 or
                                           DownloadStatus.InBrowserSlot2 or
                                           DownloadStatus.SolvingCaptcha or
                                           DownloadStatus.WaitingForBrowser or
                                           DownloadStatus.Queued))
            .ToList();

        if (itemsToPause.Count == 0)
            return;

        List<int> windowIdsToClose = new();
        lock (_lock)
        {
            foreach (var item in itemsToPause)
            {
                var entry = _windowItems.FirstOrDefault(kv => ReferenceEquals(kv.Value, item));
                if (entry.Value != null && !DownloadEngine.Instance.HasBrowserResponse(item.Id))
                {
                    _windowItems.Remove(entry.Key);
                    windowIdsToClose.Add(entry.Key);
                }
            }
        }

        // Atomically set all items to Paused FIRST before closing windows or triggering engine cancellation.
        // This ensures that any intermediate ProcessQueue() invocations (from window close events or cancellations)
        // will never see any subsequent items in this package as Queued and will never open/flash browser windows.
        SafeInvoke(() =>
        {
            foreach (var item in itemsToPause)
            {
                item.IsTrickling = false;
                item.Status = DownloadStatus.Paused;
                item.StatusMessage = Loc.Get("Status_Paused");
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
                item.CurrentSlot = null;
            }
            package.RecalculateAggregates();
        });

        foreach (var winId in windowIdsToClose)
        {
            CloseBrowserWindow(winId);
        }

        foreach (var item in itemsToPause)
        {
            _ = DownloadEngine.Instance.PauseBrowserResponseAsync(item) ?? DownloadEngine.Instance.CancelOrPauseDownload(item.Id);
        }

        Storage.DownloadPersistenceService.Instance.SaveDownloads(Packages);

        ProcessQueue();
    }

    public void ResumePackage(DownloadPackage? package) => ResumePackage(package, processQueue: true);

    public void ResumePackage(DownloadPackage? package, bool processQueue)
    {
        if (package == null)
            return;
        var dispatcher = Application.Current?.Dispatcher;
        if (!Storage.DownloadPersistenceService.IsTestEnvironment && dispatcher?.Thread.IsAlive == true &&
            !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => ResumePackage(package, processQueue)));
            return;
        }
        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        var itemsSnapshot = package.Items.ToArray();
        bool needsProcessQueue = false;
        package.UpdateItems(() =>
        {
            foreach (var item in itemsSnapshot)
            {
                if (!item.IsEnabled || item.Status == DownloadStatus.Completed)
                    continue;

                if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed)
                {
                    if (ResumeItemCore(item, triggerProcessQueue: false))
                        needsProcessQueue = true;
                }
            }
        });

        if (processQueue && needsProcessQueue)
        {
            ProcessQueue();
        }
    }

    public void TogglePackagePause(DownloadPackage? package)
    {
        if (package == null || package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        var itemsSnapshot = package.Items.ToArray();
        bool hasActive = itemsSnapshot.Any(i => i.Status is DownloadStatus.Downloading or
                                                            DownloadStatus.InBrowser or
                                                            DownloadStatus.InBrowserSlot1 or
                                                            DownloadStatus.InBrowserSlot2 or
                                                            DownloadStatus.SolvingCaptcha or
                                                            DownloadStatus.WaitingForBrowser);
        if (hasActive)
        {
            PausePackage(package);
        }
        else
        {
            ResumePackage(package);
        }
    }

    // ==================== Download Completion / Failure ====================

    /// <summary>Returns the item currently assigned to a browser window (null if none).</summary>
    public DownloadItem? GetWindowItem(int windowId)
    {
        lock (_lock)
        {
            return _windowItems.TryGetValue(windowId, out var item) ? item : null;
        }
    }

    /// <summary>
    /// Completion of a native browser download (blob: files that only WebView2 can save).
    /// </summary>
    public void OnBrowserNativeDownloadCompleted(int windowId, bool success, string? error, string? filePath)
    {
        _ = OnBrowserNativeDownloadCompletedAsync(windowId, success, error, filePath);
    }

    internal async Task OnBrowserNativeDownloadCompletedAsync(int windowId, bool success, string? error, string? filePath,
        DownloadFailure? failure = null, (long Received, long Total)? finalProgress = null)
    {
        DownloadItem? item;
        TaskCompletionSource<bool>? pathOperation;
        lock (_lock)
        {
            if (!_windowItems.TryGetValue(windowId, out item))
                return;
            _windowItems.Remove(windowId);
            pathOperation = success && !item.IsUnavailableForProcessing ? RegisterPathOperation(item) : null;
        }

        CloseBrowserWindow(windowId);

        if (item.IsUnavailableForProcessing)
        {
            if (pathOperation != null)
                CompletePathOperation(item, pathOperation);
            return;
        }

        if (success && pathOperation != null)
        {
            try
            {
                var path = filePath ?? item.SaveFilePath;
                item.PendingVerification = PendingDownloadVerification.Capture(path, item);
                long? received = finalProgress?.Received;
                if (received == null)
                {
                    var identity = item.PendingVerification?.FileIdentity ?? RejectedDownloadFiles.CaptureIdentity(path);
                    received = (long?)identity?.Length;
                }
                // A progress sample is never an expected length.
                long expected = item.TotalBytes > 0 ? item.TotalBytes : finalProgress?.Total ?? 0;
                if (expected <= 0) expected = received ?? 0;
                item.UpdateProgress(received ?? item.DownloadedBytes, expected, 0);
                item.IsVerifyingIntegrity = true;
                item.Status = DownloadStatus.Completed;
                using (await PackagePathOperationGate.Instance.EnterAsync())
                {
                    SafeInvoke(() =>
                    {
                        if (item.IsUnavailableForProcessing)
                            return;
                        if (!string.IsNullOrWhiteSpace(filePath))
                        {
                            if (!item.IsCustomName)
                                item.Rename(Path.GetFileName(filePath), isUserAction: false);
                            var pkg = Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
                            if (pkg != null && !pkg.IsCustomName)
                                Extractor.LinkMetadataResolverService.TryUpdatePackageNameUnderLease(pkg);
                        }
                        item.ProgressPercentage = 100;
                        item.RecordSessionDuration();
                        item.CompletedAt = DateTime.Now;
                        if (item.ElapsedDurationMs <= 0 && item.StartedAt.HasValue && item.CompletedAt.Value >= item.StartedAt.Value)
                        {
                            item.ElapsedDurationMs = (long)(item.CompletedAt.Value - item.StartedAt.Value).TotalMilliseconds;
                        }
                    });
                }

                if (!item.IsUnavailableForProcessing)
                    _ = HandleDownloadCompleted(item);
            }
            finally
            {
                CompletePathOperation(item, pathOperation);
            }
        }
        else
        {
            SafeInvoke(() =>
            {
                if (item.IsUnavailableForProcessing)
                    return;
                item.Status = DownloadStatus.Failed;
                item.SetDownloadFailure(failure ?? new DownloadFailure());
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
                item.CurrentSlot = null;
            });
            ProcessQueue();
        }
    }

    private void OnBackgroundDownloadCompleted(DownloadItem item)
    {
        _ = HandleDownloadCompleted(item);
    }

    internal Task HandleDownloadCompleted(DownloadItem item)
    {
        var run = RegisterCompletion(item);
        if (run == null)
            return Task.CompletedTask;

        try
        {
            item.IsVerifyingIntegrity = true;
        }
        catch
        {
            _ = CompleteCompletionAsync(item, run);
            throw;
        }

        return Task.Run(async () =>
        {
            var cancellationToken = run.Cancellation.Token;
            IDisposable? verifiedFile = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ChecksumVerificationResult? verification = null;
                var pending = item.PendingVerification;
                // Background Checksum and File Integrity Verification
                if (pending != null || SettingsService.Instance.Settings.EnableChecksumVerification)
                {
                    await ApplyCompletionUpdateAsync(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        item.StatusMessage = Loc.Get("Status_VerifyingChecksum");
                    });

                    ProcessQueue();
                    if (pending != null)
                        verifiedFile = await OpenPendingVerificationAsync(item, pending, cancellationToken);
                    var rejectedFiles = pending == null
                        ? RejectedDownloadFiles.Capture(item.SaveFilePath, published: true)
                        : new RejectedDownloadFiles { Published = true, Data = pending.FileIdentity };
                    verification = await _verifyCompletion(item, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!verification.IsValid)
                    {
                        verifiedFile?.Dispose();
                        item.RejectedFiles = rejectedFiles;
                        item.PendingVerification = null;
                        var maxRetries = SettingsService.Instance.Settings.MaxAutoRetryOnCorruption;
                        if (item.RetryCount < maxRetries && PrepareRejectedDownload(item))
                        {
                            AppLogger.Warn("[QueueManager] Rejected download data was reset for an automatic retry.");

                            await ApplyCompletionUpdateAsync(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                item.LastVerificationError = verification.ErrorMessage;
                                item.RetryCount++;
                                item.DownloadedBytes = 0;
                                item.ProgressPercentage = 0;
                                item.SpeedBytesPerSecond = 0;
                                item.RemainingSeconds = 0;
                                item.DirectDownloadUrl = null;
                                item.FastHostResolveFailed = false;
                                item.Status = DownloadStatus.Queued;
                                item.SetDownloadFailure(new DownloadFailure
                                {
                                    Kind = verification.FailureDetails?.Kind ?? DownloadFailureKind.Unknown,
                                    ExpectedBytes = verification.FailureDetails?.ExpectedBytes ?? 0,
                                    ActualBytes = verification.FailureDetails?.ActualBytes ?? 0,
                                    RetryAttempt = item.RetryCount, RetryLimit = maxRetries
                                });
                                item.CurrentSlot = null;
                                item.IsVerifyingIntegrity = false;
                            });

                            ProcessQueue();
                            return;
                        }
                        else
                        {
                            AppLogger.Error($"[QueueManager] Checksum verification failed after {maxRetries} attempts: {verification.ErrorMessage}");
                            await ApplyCompletionUpdateAsync(() =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                item.LastVerificationError = verification.ErrorMessage;
                                item.Status = DownloadStatus.Failed;
                                var failure = verification.FailureDetails ?? new DownloadFailure();
                                failure.RetryBlocked = item.RetryCount < maxRetries;
                                item.SetDownloadFailure(failure);
                                item.CurrentSlot = null;
                                item.IsVerifyingIntegrity = false;
                            });

                            ProcessQueue();
                            return;
                        }
                    }

                    AppLogger.Info($"[QueueManager] File verification succeeded ({verification.Algorithm}: {verification.CalculatedChecksum}).");
                }

                // Mark Item as Completed
                await ApplyCompletionUpdateAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(verification?.CalculatedChecksum))
                    {
                        item.CalculatedChecksum = verification.CalculatedChecksum;
                    }
                    item.Status = DownloadStatus.Completed;
                    item.StatusMessage = item.GetCompletedStatusMessage();
                    item.SpeedBytesPerSecond = 0;
                    item.RemainingSeconds = 0;
                    item.CurrentSlot = null;
                    item.IsVerifyingIntegrity = false;
                    item.PendingVerification = null;
                });

                // Trigger Auto-Extract if enabled in settings and package contains extractable archives
                verifiedFile?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                var packagesSnapshot = Packages.ToArray();
                var package = packagesSnapshot.FirstOrDefault(p => p.Id == item.PackageId || p.Items.ToArray().Contains(item));
                if (package != null)
                {
                    bool canExtract = Extractor.ArchiveExtractionService.Instance.CanExtractPackage(package, allowReextract: false);
                    if (package.AutoExtractArchives && canExtract)
                    {
                        _ = ExtractPackageAsync(package);
                    }
                    else
                    {
                        NotifyPackageCompletionIfEligible(package);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                AppLogger.Error("[QueueManager] Download completion verification failed", ex);
                if (item.IsVerifyingIntegrity)
                {
                    await ApplyCompletionUpdateAsync(() =>
                    {
                        if (cancellationToken.IsCancellationRequested)
                            return;
                        item.Status = DownloadStatus.Failed;
                        item.SetDownloadFailure(DownloadFailure.FromException(ex));
                        item.CurrentSlot = null;
                        item.IsVerifyingIntegrity = false;
                    });
                }
            }
            finally
            {
                verifiedFile?.Dispose();
                try { ProcessQueue(); }
                finally { await CompleteCompletionAsync(item, run).ConfigureAwait(false); }
            }
        });
    }

    private static Task ApplyCompletionUpdateAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (!DownloadPersistenceService.IsTestEnvironment &&
            dispatcher?.Thread?.IsAlive == true &&
            !dispatcher.HasShutdownStarted &&
            !dispatcher.HasShutdownFinished &&
            !dispatcher.CheckAccess())
        {
            return dispatcher.InvokeAsync(action).Task;
        }

        action();
        return Task.CompletedTask;
    }

    internal void OnBackgroundDownloadFailed(DownloadItem item, Exception ex)
    {
        if (item.IsUnavailableForProcessing)
            return;
        AppLogger.Error($"[QueueManager] Download failed. Item={item.Id}; retry={item.RetryCount}.", ex);
        if (ex is DownloadIntegrityException)
        {
            item.RejectedFiles ??= RejectedDownloadFiles.Capture(item.SaveFilePath, published: false);
            int maxRetries = SettingsService.Instance.Settings.MaxAutoRetryOnCorruption;
            bool retry = item.RetryCount < maxRetries && PrepareRejectedDownload(item);
            SafeInvoke(() =>
            {
                if (item.IsUnavailableForProcessing) return;
                item.Status = retry ? DownloadStatus.Queued : DownloadStatus.Failed;
                item.CurrentSlot = null;
                item.IsVerifyingIntegrity = false;
                if (retry)
                {
                    item.RetryCount++;
                    item.DownloadedBytes = 0;
                    item.ProgressPercentage = 0;
                    var failure = DownloadFailure.FromException(ex);
                    failure.RetryAttempt = item.RetryCount;
                    failure.RetryLimit = maxRetries;
                    item.SetDownloadFailure(failure);
                }
                else
                {
                    var failure = DownloadFailure.FromException(ex);
                    failure.RetryBlocked = item.RetryCount < maxRetries;
                    item.SetDownloadFailure(failure);
                }
            });
            ProcessQueue();
            return;
        }
        // Expired/dead direct link (404/410/403)? -> Re-resolve original page
        // (e.g. direct host links whose /dl/ token expires after several hours)
        if (IsExpiredLinkError(ex) && CanReResolve(item))
        {
            var maxRetries = SettingsService.Instance.Settings.MaxAutoRetryOnCorruption;
            if (item.RetryCount < maxRetries)
            {
                AppLogger.Warn($"[QueueManager] Direct link for '{item.FileName}' has expired ({ex.Message}). Re-resolving original page (attempt {item.RetryCount + 1}/{maxRetries}).");

                SafeInvoke(() =>
                {
                    if (item.IsUnavailableForProcessing)
                        return;
                    item.RetryCount++;
                    item.DirectDownloadUrl = null;
                    item.FastHostResolveFailed = false;
                    item.Status = DownloadStatus.Queued;
                    item.StatusMessage = Loc.Get("Status_LinkExpiredReResolving");
                    item.SpeedBytesPerSecond = 0;
                    item.RemainingSeconds = 0;
                    item.CurrentSlot = null;
                });

                ProcessQueue();
                return;
            }
        }

        SafeInvoke(() =>
        {
            if (item.IsUnavailableForProcessing)
                return;
            item.Status = DownloadStatus.Failed;
            item.SetDownloadFailure(DownloadFailure.FromException(ex));
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
            item.CurrentSlot = null;
        });

        ProcessQueue();
    }

    private void OnBackgroundDownloadCancelled(DownloadItem item)
    {
        ProcessQueue();
    }

    private static readonly Regex ExpiredLinkRegex = new(
        @"\b(?:(?:404\s*\(?\s*Not\s+Found|410\s*\(?\s*Gone|403\s*\(?\s*Forbidden|401\s*\(?\s*Unauthorized)|(?:(?:HTTP(?:\s+(?:status(?:\s+code)?|error))?|status\s*code|statuscode|returned)\s*:?\s*(?:404|410|403|401)))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Detects expired/dead direct links based on HTTP status code (404/410/403/401).
    /// </summary>
    internal static bool IsExpiredLinkError(Exception? ex)
    {
        if (ex == null)
            return false;

        if (ex is HttpRequestException hre &&
            hre.StatusCode is System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.Gone
                or System.Net.HttpStatusCode.Forbidden
                or System.Net.HttpStatusCode.Unauthorized)
        {
            return true;
        }

        if (ex is AggregateException agg)
        {
            return agg.InnerExceptions.Any(IsExpiredLinkError);
        }

        if (ex.InnerException != null && IsExpiredLinkError(ex.InnerException))
        {
            return true;
        }

        // Fallback by parsing error message with explicit HTTP status context.
        // Never do plain substring matching on "404" or "410", which would falsely trigger
        // on byte counts (e.g. "Only 4104000 of ... bytes"), ports (dl404.host:443), or paths.
        var msg = ex.Message;
        if (string.IsNullOrWhiteSpace(msg))
            return false;

        return ExpiredLinkRegex.IsMatch(msg);
    }

    /// <summary>
    /// A link can only be re-resolved if the original page URL is known
    /// and differs from the expired direct URL.
    /// </summary>
    private static bool CanReResolve(DownloadItem item)
    {
        return !string.IsNullOrWhiteSpace(item.OriginalUrl) &&
               !string.Equals(item.OriginalUrl, item.DirectDownloadUrl, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== Helpers ====================

    /// <summary>
    /// Schedules a delayed queue continuation (cooldown between starts),
    /// without stacking concurrent delays.
    /// </summary>
    private void ScheduleProcessQueueContinuation(int minMs, int maxMs)
    {
        if (_continuationScheduled)
            return;

        _continuationScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await HttpJitterHelper.DelayJitterAsync(minMs, maxMs);
            }
            catch { }
            finally
            {
                _continuationScheduled = false;
            }
            ProcessQueue();
        });
    }

    internal static T UiInvoke<T>(Func<T> func, int timeoutMs = 2000)
    {
        if (!Storage.DownloadPersistenceService.IsTestEnvironment)
        {
            var app = Application.Current;
            if (app?.Dispatcher != null)
            {
                return InvokeOnDispatcherWithTimeout(app.Dispatcher, func, timeoutMs);
            }
        }

        return func();
    }

    internal static T InvokeOnDispatcherWithTimeout<T>(System.Windows.Threading.Dispatcher dispatcher, Func<T> func, int timeoutMs = 2000)
    {
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || dispatcher.Thread?.IsAlive != true)
        {
            return default!;
        }

        if (dispatcher.CheckAccess())
        {
            return func();
        }

        try
        {
            var op = dispatcher.InvokeAsync(func, System.Windows.Threading.DispatcherPriority.Normal);
            if (op.Wait(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs))) == System.Windows.Threading.DispatcherOperationStatus.Completed)
            {
                return op.Result;
            }

            _ = op.Abort();
        }
        catch
        {
        }

        return default!;
    }

    /// <summary>
    /// Notifies package completion (Windows notification & shine animation),
    /// if the package is fully completed and hasn't notified yet.
    /// </summary>
    public void NotifyPackageCompletionIfEligible(DownloadPackage package)
    {
        if (package == null || package.HasCompletedNotified)
            return;

        if (!package.CheckIsFullyCompleted())
            return;

        if (!package.TryClaimCompletionNotification()) return;

        // 1. Trigger visual shine animation in app & collapse package (if open and setting enabled)
        SafeInvoke(() =>
        {
            if (SettingsService.Instance.Settings.AutoCollapseCompletedPackages && package.IsExpanded)
            {
                package.IsExpanded = false;
            }
            package.IsNewlyCompleted = true;
            _ = Task.Delay(2500).ContinueWith(_ => SafeInvoke(() => package.IsNewlyCompleted = false));
        });

        // 1a. Post-download action evaluation (auto-shutdown/sleep/exit)
        SystemIntegration.PostDownloadActionService.Instance.Evaluate(Packages);

        // 1b. Play Completion Sound if configured for entire package completion
        if (SettingsService.Instance.Settings.CompletionSoundTrigger == CompletionSoundTrigger.EntirePackage)
        {
            PlayPackageCompletionSound();
        }

        // 2. Windows notification: Disabled in settings?
        if (!SettingsService.Instance.Settings.EnableCompletionNotifications)
            return;

        // 3. User focused? If app is currently active in foreground, suppress Windows notification
        if (SystemIntegration.TrayIconService.Instance.IsAppInForeground())
            return;

        // 4. Dispatch Windows notification
        try
        {
            var title = Loc.Get("Notification_PackageCompleted_Title");
            var body = Loc.Format("Notification_PackageCompleted_Body", package.Name);
            SystemIntegration.TrayIconService.Instance.ShowNotification(title, body);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[QueueManager] Could not display the completion notification", ex);
        }
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            var app = Application.Current;
            if (!Storage.DownloadPersistenceService.IsTestEnvironment &&
                app?.Dispatcher != null &&
                app.Dispatcher.Thread?.IsAlive == true &&
                !app.Dispatcher.HasShutdownStarted &&
                !app.Dispatcher.HasShutdownFinished)
            {
                if (!app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            else
            {
                action();
            }
        }
        catch (Exception)
        {
            try { action(); } catch { }
        }
    }
}
