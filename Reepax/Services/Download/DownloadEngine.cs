using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    private static readonly Lazy<DownloadEngine> _instance = new(() => new DownloadEngine());
    public static DownloadEngine Instance => _instance.Value;

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<Guid, ActiveDownload> _activeDownloads = new();
    private readonly ConcurrentDictionary<Guid, bool> _demotedToQueuedItems = new();
    private readonly BandwidthThrottler _throttler = new();

    public int ActiveDownloadsCount => _activeDownloads.Values.Count(active => active.BrowserPause?.IsPaused != true);
    public bool IsDownloading(Guid itemId) => _activeDownloads.ContainsKey(itemId);
    public long CurrentSpeedLimit => _throttler.MaxBytesPerSecond;

    private void CompleteAndRemoveActiveDownload(DownloadItem item, CancellationToken token)
    {
        // Completion callbacks can start a new session before the old worker exits.
        if (_activeDownloads.TryGetValue(item.Id, out var entry) && entry.Token == token &&
            ((ICollection<KeyValuePair<Guid, ActiveDownload>>)_activeDownloads)
                .Remove(new(item.Id, entry)))
        {
            UiState(item).Stop(token);
            entry.BrowserPause?.Resume();
            _demotedToQueuedItems.TryRemove(item.Id, out _);
            try { entry.Cts.Dispose(); } catch { }
            entry.Tcs.TrySetResult(true);
        }
    }

    public Task? GetDownloadTask(Guid itemId)
    {
        if (_activeDownloads.TryGetValue(itemId, out var entry))
        {
            return entry.Tcs.Task;
        }
        return null;
    }

    /// <summary>
    /// Number of parallel connections (chunks) per download (1-20, default 1).
    /// Synchronized from settings. Servers without range support
    /// automatically fall back to a single stream.
    /// </summary>
    public int MaxConnectionsPerDownload { get; set; } = 1;

    /// <summary>
    /// Adaptive buffer sizing based on file or segment length:
    /// - Unknown or non-positive length: 256 KB (standard)
    /// - Files/segments &lt; 10 MB: 64 KB (low overhead for many small files)
    /// - Files/segments &lt; 100 MB: 256 KB (standard throughput)
    /// - Files/segments &gt;= 100 MB: 512 KB (high throughput for large files / Gigabit lines)
    /// </summary>
    public static int DetermineBufferSize(long totalBytesOrSegmentLength)
    {
        if (totalBytesOrSegmentLength > 0 && totalBytesOrSegmentLength < 10L * 1024 * 1024)
        {
            return 64 * 1024;
        }
        if (totalBytesOrSegmentLength >= 100L * 1024 * 1024)
        {
            return 512 * 1024;
        }
        return 256 * 1024;
    }

    private const long MinBytesForChunking = 8L * 1024 * 1024;   // Chunking threshold: at least 8 MB file size
    private const long MinSegmentBytes = 2L * 1024 * 1024;       // Minimum size per segment

    public void SetSpeedLimit(long maxBytesPerSecond)
    {
        _throttler.MaxBytesPerSecond = maxBytesPerSecond;
    }

    public event Action<DownloadItem>? DownloadCompleted;
    public event Action<DownloadItem, Exception>? DownloadFailed;
    public event Action<DownloadItem>? DownloadCancelled;
    public event Action<DownloadItem>? DownloadProgressUpdated;

    /// <summary>
    /// For unit tests: triggers DownloadCompleted event directly.
    /// </summary>
    internal void TriggerDownloadCompletedForTesting(DownloadItem item)
    {
        DownloadCompleted?.Invoke(item);
    }

    /// <summary>
    /// For unit tests: triggers DownloadFailed event directly.
    /// </summary>
    internal void TriggerDownloadFailedForTesting(DownloadItem item, Exception ex)
    {
        DownloadFailed?.Invoke(item, ex);
    }

    /// <summary>
    /// For unit tests: triggers DownloadCancelled event directly.
    /// </summary>
    internal void TriggerDownloadCancelledForTesting(DownloadItem item)
    {
        DownloadCancelled?.Invoke(item);
    }

    internal HttpClient HttpClient => _httpClient;

    public DownloadEngine(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? HttpUserAgentService.CreateFileClient(TimeSpan.FromHours(6));
    }

    public async Task StartDownloadAsync(
        DownloadItem item, 
        string directUrl, 
        string? cookieHeader, 
        string? userAgent, 
        string? referer,
        string? suggestedFileName,
        DownloadCookieContext? cookieContext = null)
    {
        if (item.IsUnavailableForProcessing || string.IsNullOrWhiteSpace(directUrl))
            return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_activeDownloads.TryAdd(item.Id, new ActiveDownload(cts, tcs)))
        {
            cts.Dispose();
            return;
        }

        UiState(item).Begin(token);

        if (item.IsUnavailableForProcessing)
        {
            CompleteAndRemoveActiveDownload(item, token);
            return;
        }

        // Synchronously assign network request parameters before launching the download loop
        // to prevent an asynchronous race condition with ExecuteDownloadLoopAsync on the ThreadPool.
        item.DirectDownloadUrl = directUrl;
        item.Cookies = cookieHeader;
        item.CookieContext = cookieContext ?? DownloadCookieContext.FromHeader(directUrl, cookieHeader);
        item.UserAgent = userAgent;
        item.Referer = referer;

        PublishDownloadState(item, token, () =>
        {
            if (item.IsUnavailableForProcessing)
                return;
            item.Status = DownloadStatus.Downloading;
            item.StatusMessage = Loc.Get("Status_Connecting");
            item.ClearDownloadFailure();
        });

        var downloadTask = Task.Run(async () =>
        {
            try
            {
                await ExecuteDownloadLoopAsync(item, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                UiState(item).Stop(token);
                item.RecordSessionDuration();
                item.Status = DownloadStatus.Failed;
                item.SetDownloadFailure(DownloadFailure.FromException(ex));
                PublishDownloadState(item, token, () =>
                {
                    item.Status = DownloadStatus.Failed;
                    item.StatusMessage = Loc.Get("Status_ErrorStarting");
                    item.SetDownloadFailure(DownloadFailure.FromException(ex));
                }, allowEnded: true);
                CompleteAndRemoveActiveDownload(item, token);
                DownloadFailed?.Invoke(item, ex);
            }
            finally
            {
                if (UiState(item).IsCurrent(token, requireRunning: false)) item.RecordSessionDuration();
                CompleteAndRemoveActiveDownload(item, token);
            }
        });

        await downloadTask;
    }

    public async Task ResumeDownloadAsync(DownloadItem item)
    {
        if (item.IsUnavailableForProcessing || string.IsNullOrWhiteSpace(item.DirectDownloadUrl))
            return;

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_activeDownloads.TryAdd(item.Id, new ActiveDownload(cts, tcs)))
        {
            cts.Dispose();
            return;
        }

        UiState(item).Begin(token);

        if (item.IsUnavailableForProcessing)
        {
            CompleteAndRemoveActiveDownload(item, token);
            return;
        }

        PublishDownloadState(item, token, () =>
        {
            if (item.IsUnavailableForProcessing)
                return;
            item.Status = DownloadStatus.Downloading;
            item.StatusMessage = Loc.Get("Status_ResumingDownload");
            item.ClearDownloadFailure();
        });

        var downloadTask = Task.Run(async () =>
        {
            try
            {
                await ExecuteDownloadLoopAsync(item, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                UiState(item).Stop(token);
                item.RecordSessionDuration();
                item.Status = DownloadStatus.Failed;
                item.SetDownloadFailure(DownloadFailure.FromException(ex));
                PublishDownloadState(item, token, () =>
                {
                    item.Status = DownloadStatus.Failed;
                    item.StatusMessage = Loc.Get("Status_ErrorResuming");
                    item.SetDownloadFailure(DownloadFailure.FromException(ex));
                }, allowEnded: true);
                CompleteAndRemoveActiveDownload(item, token);
                DownloadFailed?.Invoke(item, ex);
            }
            finally
            {
                if (UiState(item).IsCurrent(token, requireRunning: false)) item.RecordSessionDuration();
                CompleteAndRemoveActiveDownload(item, token);
            }
        });

        await downloadTask;
    }

    private async Task ExecuteDownloadLoopAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        string? tempFilePath = null;

        try
        {
            if (string.IsNullOrWhiteSpace(item.DirectDownloadUrl))
            {
                throw new InvalidOperationException("Direct download URL is empty.");
            }

            if (!item.DirectDownloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Unsupported URL scheme for download: {item.DirectDownloadUrl[..Math.Min(30, item.DirectDownloadUrl.Length)]}");
            }

            // Ensure package name is updated if item already has a meaningful name
            using (await PackagePathOperationGate.Instance.EnterAsync(cancellationToken))
            {
                EnsureDownloadTargetIsExclusive(item);
                if (item.RejectedFiles != null && !item.RejectedFiles.TryReset(item))
                    throw new DownloadRetryBlockedException();
                SafeInvoke(() =>
                {
                    var pkg = QueueManager.Instance.Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
                    if (pkg != null && !pkg.IsCustomName && (Extractor.PackageGrouper.IsGenericOrCrypticName(pkg.Name) || Extractor.UpdateDetector.IsUpdate(item.FileName)))
                    {
                        Extractor.LinkMetadataResolverService.TryUpdatePackageNameUnderLease(pkg);
                    }
                });
            }

            // Ensure destination folder exists physically
            var destinationPath = item.SaveFilePath;
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                throw new InvalidOperationException("Destination path is not defined.");
            }

            var destinationDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(destinationDir) && !Directory.Exists(destinationDir))
            {
                Directory.CreateDirectory(destinationDir);
            }

            tempFilePath = destinationPath + ".part";

            var partial = new FileInfo(tempFilePath);
            bool hadPartial = partial.Exists;
            long existingBytes = hadPartial ? partial.Length : 0;
            bool sparse = hadPartial && (partial.Attributes & FileAttributes.SparseFile) != 0;
            item.PartFileLength = sparse ? null : existingBytes;

            // === Multi-Connection Download (Chunking) ===
            var segMetaPath = tempFilePath + ".segments";

            // 1. Resume an earlier chunked download (sidecar file exists),
            //    even if MaxConnectionsPerDownload was subsequently reduced to 1,
            //    so already-downloaded chunks in the preallocated .part file are never lost.
            var segState = LoadSegmentState(segMetaPath);
            if (sparse && !ValidSparseCheckpoint(segState, existingBytes))
            {
                item.DownloadedBytes = 0;
                item.ProgressPercentage = 0;
                throw new InvalidCheckpointException();
            }
            if (segState != null && File.Exists(tempFilePath))
            {
                if (segState.IsSequential)
                {
                    await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, segState);
                    return;
                }
                if (!CanCombineResponses(item, segState.EntityTag))
                {
                    await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, null, restart: true);
                    return;
                }
                await DownloadWithRangeFallbackAsync(item, segState, tempFilePath, segMetaPath, cancellationToken);
                return;
            }
            else if (File.Exists(segMetaPath))
            {
                // Never infer progress from a preallocated file with an unreadable checkpoint.
                await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, null, restart: true);
                return;
            }

            if (!hadPartial && _activeDownloads.TryGetValue(item.Id, out var transfer))
                transfer.NeedsNewPartial = true;

            if (existingBytes == 0 && MaxConnectionsPerDownload > 1 &&
                await TryStartRangedDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken)) return;

            await ExecuteSingleConnectionDownloadAsync(item, tempFilePath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            UiState(item).Stop(cancellationToken);
            item.RecordSessionDuration();
            bool isDemoted = _demotedToQueuedItems.ContainsKey(item.Id) || item.Status == DownloadStatus.Queued;
            if (!isDemoted)
            {
                item.Status = DownloadStatus.Paused;
            }
            PublishDownloadState(item, cancellationToken, () =>
            {
                if (!isDemoted && item.Status != DownloadStatus.Queued)
                {
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = !item.IsEnabled ? Loc.Get("Status_Skipped") : Loc.Get("Status_Paused");
                }
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
                if (item.TotalBytes > 0)
                {
                    item.ProgressPercentage = Math.Clamp((double)item.DownloadedBytes / item.TotalBytes * 100.0, 0, 100);
                }
            }, allowEnded: true);

            CompleteAndRemoveActiveDownload(item, cancellationToken);
            DownloadCancelled?.Invoke(item);
        }
        catch (Exception ex)
        {
            UiState(item).Stop(cancellationToken);
            item.RecordSessionDuration();
            item.Status = DownloadStatus.Failed;
            item.SetDownloadFailure(DownloadFailure.FromException(ex));
            PublishDownloadState(item, cancellationToken, () =>
            {
                item.Status = DownloadStatus.Failed;
                item.StatusMessage = Loc.Get("Status_Failed");
                item.SetDownloadFailure(DownloadFailure.FromException(ex));
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
            }, allowEnded: true);

            CompleteAndRemoveActiveDownload(item, cancellationToken);
            DownloadFailed?.Invoke(item, ex);
        }
    }

    private ValueTask<int> ReadWithLimitAsync(DownloadItem item, Stream stream, Memory<byte> buffer,
        BandwidthThrottler trickle, int activeStreams, CancellationToken token)
    {
        bool slow = item.IsTrickling;
        if (!slow && _throttler.MaxBytesPerSecond == 0)
            return stream.ReadAsync(buffer, token);

        int length = _throttler.GetOptimalReadChunkSize(buffer.Length, slow ? trickle.MaxBytesPerSecond : 0, activeStreams);
        return ReadLimitedAsync(stream, buffer[..length], slow ? trickle : null, token);
    }

    private async ValueTask<int> ReadLimitedAsync(Stream stream, Memory<byte> buffer,
        BandwidthThrottler? trickle, CancellationToken token)
    {
        var globalSlot = await _throttler.ReserveAsync(buffer.Length, token);
        CancellationToken slowSlot = default;
        int received = 0;
        try
        {
            if (trickle != null) slowSlot = await trickle.ReserveAsync(buffer.Length, token);
            received = await stream.ReadAsync(buffer, token);
            return received;
        }
        finally
        {
            int unused = buffer.Length - received;
            _throttler.RefundUnusedQuota(unused, globalSlot);
            trickle?.RefundUnusedQuota(unused, slowSlot);
        }
    }

    private static void ApplyRequestHeaders(HttpRequestMessage request, DownloadItem item)
    {
        request.Headers.AcceptEncoding.Clear();
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        CookieRedirectHandler.ApplyCookies(request, item);

        // Apply item's custom User-Agent if set, otherwise apply the latest live User-Agent
        // per-request so that DefaultRequestHeaders is never mutated while downloads are running.
        var userAgent = !string.IsNullOrWhiteSpace(item.UserAgent)
            ? item.UserAgent
            : HttpUserAgentService.CurrentUserAgent;
        if (!string.IsNullOrWhiteSpace(userAgent))
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        var chromiumVersion = HttpUserAgentService.ChromiumMajorVersion;
        if (!string.IsNullOrWhiteSpace(chromiumVersion))
            request.Headers.TryAddWithoutValidation("Sec-Ch-Ua", $"\"Chromium\";v=\"{chromiumVersion}\", \"Microsoft Edge\";v=\"{chromiumVersion}\", \"Not=A?Brand\";v=\"99\"");

        if (!string.IsNullOrWhiteSpace(item.Referer))
            request.Headers.TryAddWithoutValidation("Referer", item.Referer);
    }

    /// <summary>
    /// Extracts and sanitizes the filename from the Content-Disposition header
    /// of an HTTP response (including fallback for non-RFC compliant headers).
    /// </summary>
    private static string? ExtractContentDispositionFileName(HttpResponseMessage response)
    {
        string? extractedFileName = null;
        try
        {
            var contentDisposition = response.Content.Headers.ContentDisposition;
            if (contentDisposition?.FileNameStar != null)
            {
                var name = contentDisposition.FileNameStar.Trim('\"').Trim();
                if (!string.IsNullOrWhiteSpace(name)) extractedFileName = Uri.UnescapeDataString(name);
            }
            else if (contentDisposition?.FileName != null)
            {
                var name = contentDisposition.FileName.Trim('\"').Trim();
                if (!string.IsNullOrWhiteSpace(name)) extractedFileName = Uri.UnescapeDataString(name);
            }
        }
        catch (FormatException)
        {
            // Fallback for non-RFC compliant Content-Disposition headers
            if (response.Content.Headers.TryGetValues("Content-Disposition", out var values))
            {
                var raw = string.Join(";", values);
                var match = System.Text.RegularExpressions.Regex.Match(raw, @"filename\*?=(?:UTF-8''|""?)([^"";]+)""?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    extractedFileName = Uri.UnescapeDataString(match.Groups[1].Value.Trim('\"', '\'').Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(extractedFileName))
        {
            var cleanName = Path.GetFileName(extractedFileName).Trim('\"', ' ', '\t');
            foreach (var c in Path.GetInvalidFileNameChars())
            {
                cleanName = cleanName.Replace(c, '_');
            }
            if (!string.IsNullOrWhiteSpace(cleanName))
            {
                extractedFileName = cleanName;
            }
        }

        return extractedFileName;
    }

    public Task? CancelOrPauseDownload(Guid itemId, bool waitForCompletion = false, int timeoutMs = 2000, bool demotingToQueued = false)
    {
        if (demotingToQueued)
        {
            _demotedToQueuedItems[itemId] = true;
        }

        if (_activeDownloads.TryGetValue(itemId, out var entry))
        {
            try { entry.Cts.Cancel(); } catch { }
            if (waitForCompletion)
            {
                try { entry.Tcs.Task.Wait(TimeSpan.FromMilliseconds(timeoutMs)); } catch { }
            }
            return entry.Tcs.Task;
        }
        return null;
    }

    public void PauseAll(bool waitForCompletion = false, int timeoutMs = 3000, bool preserveBrowserResponses = false)
    {
        var entries = _activeDownloads.Values.Where(active => !preserveBrowserResponses || active.BrowserPause == null).ToArray();
        foreach (var entry in entries)
        {
            try { entry.Cts.Cancel(); } catch { }
        }

        if (waitForCompletion && entries.Length > 0)
        {
            try
            {
                var tasks = entries.Select(e => e.Tcs.Task).ToArray();
                Task.WaitAll(tasks, TimeSpan.FromMilliseconds(timeoutMs));
            }
            catch { }
        }
    }

    public async Task PauseAllAsync(int timeoutMs = 3000)
    {
        var entries = _activeDownloads.Values.ToArray();
        foreach (var entry in entries)
        {
            try { entry.Cts.Cancel(); } catch { }
        }

        if (entries.Length > 0)
        {
            try
            {
                var tasks = entries.Select(e => e.Tcs.Task).ToArray();
                await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(timeoutMs));
            }
            catch { }
        }
    }

    private static void EnsureDownloadTargetIsExclusive(DownloadItem item)
    {
        if (item.PendingVerification != null) throw new DownloadDestinationExistsException();
        if (string.IsNullOrWhiteSpace(item.SaveFilePath)) return;
        bool exclusive = false;
        SafeInvoke(() => exclusive = !PackageImportTargets.HasOtherOwner(item.SaveFilePath, item, QueueManager.Instance.Packages));
        if (!exclusive) throw new DownloadDestinationExistsException();
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            var app = Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            {
                if (!app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.Invoke(action);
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

public class RangeNotSupportedException : Exception
{
    public RangeNotSupportedException() : base("Range requests not supported.") { }
    public RangeNotSupportedException(string message) : base(message) { }
    public RangeNotSupportedException(string message, Exception innerException) : base(message, innerException) { }
}
