using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32.SafeHandles;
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
    internal TimeSpan SequentialProgressInterval { get; init; } = TimeSpan.FromMilliseconds(300);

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
        _httpClient = httpClient ?? HttpUserAgentService.CreateHttpClient(TimeSpan.FromHours(6), HttpContentType.BinaryOrAny,
            automaticDecompression: false, scopedCookies: true);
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

            long existingBytes = 0;
            if (File.Exists(tempFilePath))
            {
                existingBytes = new FileInfo(tempFilePath).Length;
            }

            item.PartFileLength = existingBytes;

            // === Multi-Connection Download (Chunking) ===
            var segMetaPath = tempFilePath + ".segments";

            // 1. Resume an earlier chunked download (sidecar file exists),
            //    even if MaxConnectionsPerDownload was subsequently reduced to 1,
            //    so already-downloaded chunks in the preallocated .part file are never lost.
            var segState = LoadSegmentState(segMetaPath);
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
                try
                {
                    await ExecuteChunkedDownloadAsync(item, segState, tempFilePath, segMetaPath, cancellationToken);
                    return;
                }
                catch (Exception ex) when (IsRangeNotSupported(ex))
                {
                    await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
                    return;
                }
                catch (RepresentationChangedException)
                {
                    await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
                    return;
                }
            }
            else if (File.Exists(segMetaPath))
            {
                // Corrupt segment state: discard pre-allocated .part file so uninitialized bytes are never treated as complete.
                try { File.Delete(segMetaPath); } catch { }
                if (File.Exists(tempFilePath))
                {
                    Extractor.ArchiveExtractionService.DeleteOrMoveToTemp(tempFilePath);
                }
                existingBytes = 0;
                item.PartFileLength = 0;
            }

            if (MaxConnectionsPerDownload > 1)
            {
                // 2. Fresh download: probe server for range support and chunk if supported
                if (existingBytes == 0)
                {
                    var probe = await ProbeRangeSupportAsync(item, cancellationToken);
                    if (probe.IsSupported && probe.TotalBytes >= MinBytesForChunking && CanCombineResponses(item, probe.EntityTag))
                    {
                        int segmentCount = (int)Math.Clamp(
                            Math.Min(MaxConnectionsPerDownload, probe.TotalBytes / MinSegmentBytes),
                            2, 20);

                        segState = CreateSegments(probe.TotalBytes, segmentCount);
                        segState.EntityTag = probe.EntityTag;
                        segState.SourceKey = GetSourceKey(item);
                        segState.ResponseSourceKey = probe.ResponseSourceKey;

                        // Adopt filename from Content-Disposition of probe response
                        if (!item.IsCustomName &&
                            !string.IsNullOrWhiteSpace(probe.FileName) &&
                            !string.Equals(item.FileName, probe.FileName, StringComparison.OrdinalIgnoreCase))
                        {
                            using var pathLease = await PackagePathOperationGate.Instance.EnterAsync(cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            SafeInvoke(() =>
                            {
                                var pkg = QueueManager.Instance.Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
                                if (item.Rename(probe.FileName, isUserAction: false) && pkg is { IsCustomName: false })
                                {
                                    Extractor.LinkMetadataResolverService.TryUpdatePackageNameUnderLease(pkg);
                                }
                            });

                            var newDestDir = Path.GetDirectoryName(item.SaveFilePath);
                            if (!string.IsNullOrWhiteSpace(newDestDir) && !Directory.Exists(newDestDir))
                            {
                                Directory.CreateDirectory(newDestDir);
                            }

                            tempFilePath = item.SaveFilePath + ".part";
                            segMetaPath = tempFilePath + ".segments";
                        }

                        SaveSegmentState(segMetaPath, segState, required: true);
                        try
                        {
                            await ExecuteChunkedDownloadAsync(item, segState, tempFilePath, segMetaPath, cancellationToken);
                            return;
                        }
                        catch (Exception ex) when (IsRangeNotSupported(ex))
                        {
                            await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
                            return;
                        }
                        catch (RepresentationChangedException)
                        {
                            await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
                            return;
                        }
                    }
                }
            }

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

    internal async Task ExecuteSingleConnectionDownloadAsync(
        DownloadItem item, 
        string tempFilePath, 
        CancellationToken cancellationToken, 
        byte[]? buffer = null)
        => await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, buffer, null);

    private async Task ExecuteSingleConnectionCoreAsync(
        DownloadItem item, string tempFilePath, CancellationToken cancellationToken,
        byte[]? buffer, SegmentFileState? checkpoint, bool restart = false)
    {
        var destinationPath = item.SaveFilePath;
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new InvalidOperationException("Destination path is not defined.");
        }

        long existingBytes = 0;
        if (File.Exists(tempFilePath))
        {
            existingBytes = new FileInfo(tempFilePath).Length;
        }

        if (restart) existingBytes = 0;
        if (checkpoint != null)
        {
            long committed = checkpoint.Segments[0].Done;
            if (!MatchesSource(item, checkpoint) || existingBytes < committed || (!checkpoint.IsUnknownLength && existingBytes > checkpoint.TotalBytes))
            {
                checkpoint = null;
                existingBytes = 0;
            }
            else existingBytes = committed;
        }

        long expectedTotal = checkpoint?.IsUnknownLength == true ? 0 : checkpoint?.TotalBytes ?? item.TotalBytes;
        bool canCombine = CanCombineResponses(item, checkpoint?.EntityTag);
        bool mayFinalizeFromDisk = checkpoint == null ? canCombine : checkpoint.ResponseCompleted;
        if (!canCombine && !mayFinalizeFromDisk) existingBytes = 0;

        using var checkpointLifetime = new SegmentIntegrityLifetime(checkpoint?.Segments ?? new());
        if (checkpoint != null && existingBytes > 0)
        {
            using var existing = new FileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var segment = checkpoint.Segments[0];
            segment.Integrity = LocalDownloadIntegrity.ReadVerifiedPrefix(existing.SafeFileHandle, 0, existingBytes, segment.LocalHashes, cancellationToken);
            segment.Done = existingBytes = segment.Integrity.Snapshot().Length;
        }

        // Finalize a fully committed transfer after a transient final move failure.
        if (mayFinalizeFromDisk && existingBytes > 0 && existingBytes == expectedTotal)
        {
            await FinalizeCompletedPartFileAsync(item, tempFilePath, destinationPath, existingBytes, expectedTotal, cancellationToken);
            return;
        }
        if (!canCombine) existingBytes = 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
        ApplyRequestHeaders(request, item);

        // Resume support with HTTP Range header
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
            ApplyRangeValidator(request, checkpoint);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (existingBytes > 0 &&
            (HasEncodedContent(response) || (checkpoint != null &&
                (response.StatusCode == HttpStatusCode.PreconditionFailed ||
                 (response.StatusCode == HttpStatusCode.PartialContent && !MatchesRepresentation(response, checkpoint, item))))))
        {
            response.Dispose();
            await ExecuteSingleConnectionCoreAsync(item, tempFilePath, cancellationToken, buffer, null, restart: true);
            return;
        }

        if (existingBytes > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var range = response.Content.Headers.ContentRange;
            if (expectedTotal == 0 && range is { HasRange: false } && range.Length == existingBytes &&
                string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
                (!string.IsNullOrWhiteSpace(item.ExpectedChecksum) ||
                 (checkpoint?.EntityTag != null && MatchesRepresentation(response, checkpoint, item))))
            {
                await FinalizeCompletedPartFileAsync(item, tempFilePath, destinationPath, existingBytes, existingBytes, cancellationToken);
                return;
            }

            response.Dispose();
            await ExecuteSingleConnectionCoreAsync(item, tempFilePath, cancellationToken, buffer, null, restart: true);
            return;
        }

        response.EnsureSuccessStatusCode();

        // If server returned 200 OK instead of 206 Partial Content, the server does not support ranges
        // and sent the full file from byte 0. In that case, reset existingBytes to 0 and overwrite .part file.
        bool isPartial = response.StatusCode == HttpStatusCode.PartialContent;
        long effectiveInitialBytes = isPartial ? existingBytes : 0;

        await ProcessResponseStreamAsync(item, response, tempFilePath, destinationPath, cancellationToken, effectiveInitialBytes, buffer,
            isPartial ? checkpoint : null);
    }

    private async Task FallbackToSingleConnectionDownloadAsync(
        DownloadItem item, 
        string tempFilePath, 
        string segMetaPath, 
        CancellationToken cancellationToken,
        byte[]? buffer = null)
    {
        Services.Storage.AppLogger.Warn("[DownloadEngine] Restarting the transfer using a clean single-connection stream.");

        try
        {
            if (File.Exists(segMetaPath))
            {
                File.Delete(segMetaPath);
            }
        }
        catch { }

        try
        {
            if (File.Exists(tempFilePath))
            {
                using var fs = new FileStream(tempFilePath, FileMode.Truncate, FileAccess.Write, FileShare.None);
            }
        }
        catch
        {
            try { File.Delete(tempFilePath); } catch { }
        }

        UiState(item).Clear(cancellationToken);
        item.PartFileLength = null;
        item.DownloadedBytes = 0;
        item.ProgressPercentage = 0;
        PublishDownloadState(item, cancellationToken, () =>
        {
            item.DownloadedBytes = 0;
            item.ProgressPercentage = 0;
        });

        await ExecuteSingleConnectionDownloadAsync(item, tempFilePath, cancellationToken, buffer);
    }

    private static readonly Regex Range416Regex = new(
        @"\b(?:(?:416\s*\(?\s*(?:Requested\s+)?Range\s+Not\s+Satisfiable)|(?:(?:HTTP(?:\s+(?:status(?:\s+code)?|error))?|status\s*code|statuscode|returned)\s*:?\s*416))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool IsRangeNotSupported(Exception? ex)
    {
        if (ex == null)
            return false;

        if (ex is RangeNotSupportedException)
            return true;

        if (ex is HttpRequestException hre && hre.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return true;

        if (ex is AggregateException agg)
        {
            return agg.InnerExceptions.Any(IsRangeNotSupported);
        }

        if (ex.InnerException != null && IsRangeNotSupported(ex.InnerException))
        {
            return true;
        }

        var msg = ex.Message;
        if (string.IsNullOrWhiteSpace(msg))
            return false;

        if (msg.Contains("Range requests not supported", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Server did not accept the range request", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("no 206 Partial Content", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Range not supported", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Range Not Satisfiable", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Range416Regex.IsMatch(msg);
    }


    // ==================== Multi-Connection Chunking ====================

    private sealed class SegmentState
    {
        public long Start { get; set; }
        public long End { get; set; }
        public long Done { get; set; }
        public bool ResponseCompleted { get; set; }
        public List<string>? LocalHashes { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public LocalDownloadIntegrity? Integrity { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        private long _receivedBytes;

        [System.Text.Json.Serialization.JsonIgnore]
        public long ReceivedBytes => Volatile.Read(ref _receivedBytes);

        public void InitializeReceivedBytes()
        {
            Volatile.Write(ref _receivedBytes, Done);
        }

        public void AddReceivedBytes(long count)
        {
            Interlocked.Add(ref _receivedBytes, count);
        }
    }

    private sealed class SegmentFileState
    {
        public long TotalBytes { get; set; }
        public bool IsSequential { get; set; }
        public bool ResponseCompleted { get; set; }
        public bool IsUnknownLength { get; set; }
        public string? EntityTag { get; set; }
        public string? SourceKey { get; set; }
        public string? ResponseSourceKey { get; set; }
        public List<SegmentState> Segments { get; set; } = new();
    }

    private static SegmentFileState CreateSegments(long totalBytes, int segmentCount)
    {
        var list = new List<SegmentState>(segmentCount);
        long segSize = totalBytes / segmentCount;
        for (int i = 0; i < segmentCount; i++)
        {
            long start = i * segSize;
            long end = (i == segmentCount - 1) ? totalBytes - 1 : start + segSize - 1;
            list.Add(new SegmentState { Start = start, End = end, Done = 0 });
        }
        return new SegmentFileState { TotalBytes = totalBytes, Segments = list };
    }

    private static SegmentFileState? LoadSegmentState(string segMetaPath)
    {
        try
        {
            if (!File.Exists(segMetaPath))
                return null;

            using var input = new FileStream(segMetaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var state = JsonSerializer.Deserialize<SegmentFileState>(input);
            if (state == null || state.TotalBytes <= 0 || state.Segments.Count == 0)
                return null;
            if (state.IsSequential && state.Segments.Count != 1) return null;
            if (state.IsUnknownLength && !state.IsSequential) return null;
            if (state.EntityTag != null &&
                (!EntityTagHeaderValue.TryParse(state.EntityTag, out var tag) || tag.IsWeak || state.SourceKey == null)) return null;
            if (state.IsSequential && state.EntityTag == null && state.Segments[0].LocalHashes == null) return null;

            // Validation: segments must cover the range 0..TotalBytes-1 without gaps
            long expectedStart = 0;
            foreach (var seg in state.Segments)
            {
                if (seg.Start != expectedStart || seg.End < seg.Start || seg.End >= state.TotalBytes ||
                    seg.Done < 0 || seg.Done > seg.End - seg.Start + 1 ||
                    (seg.LocalHashes != null && (seg.LocalHashes.Count != (seg.Done + LocalDownloadIntegrity.BlockSize - 1) / LocalDownloadIntegrity.BlockSize ||
                        seg.LocalHashes.Any(hash => hash == null || hash.Length != 64 || !hash.All(Uri.IsHexDigit)))))
                    return null;
                expectedStart = seg.End + 1;
            }
            if (expectedStart != state.TotalBytes)
                return null;

            return state;
        }
        catch
        {
            return null;
        }
    }

    private static ContentRangeHeaderValue ValidateContentRange(HttpResponseMessage response, long expectedStart, long? expectedTotal = null)
    {
        var range = response.Content.Headers.ContentRange;
        if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) ||
            range.From is not long from || range.To is not long to ||
            from != expectedStart || to < from || (range.Length is long total && total <= to) ||
            (expectedTotal.HasValue && range.Length != expectedTotal.Value) ||
            (response.Content.Headers.ContentLength is long length && length != to - from + 1))
            throw new InvalidDataException("Server returned an inconsistent Content-Range header.");
        return range;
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
    /// Probes via HTTP range (bytes=0-0) if the server supports partial content,
    /// retrieving total size and filename.
    /// </summary>
    private async Task<(bool IsSupported, long TotalBytes, string? FileName, string? EntityTag, string? ResponseSourceKey)>
        ProbeRangeSupportAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        try
        {
            // Only HTTP(S) is probeable (not blob: etc.)
            if (string.IsNullOrWhiteSpace(item.DirectDownloadUrl) ||
                !item.DirectDownloadUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return (false, 0, null, null, null);

            using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            ApplyRequestHeaders(request, item);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.PartialContent && !HasEncodedContent(response))
            {
                var range = ValidateContentRange(response, 0);
                ApplyResponseDigest(response, item);
                if (range.Length is > 0)
                {
                    string? entityTag = GetStrongEntityTag(response);
                    return (true, range.Length.Value, ExtractContentDispositionFileName(response), entityTag,
                        entityTag == null ? null : GetResponseSourceKey(response, GetSourceKey(item)));
                }
            }
        }
        catch (Exception ex)
        {
            Services.Storage.AppLogger.Warn($"[DownloadEngine] Range probe for '{item.FileName}' failed", ex);
        }

        return (false, 0, null, null, null);
    }

    /// <summary>
    /// Downloads a file using multiple parallel connections (HTTP range chunks).
    /// Segment progress is persisted in a sidecar file for crash-resilient resumes.
    /// </summary>
    private async Task ExecuteChunkedDownloadAsync(
        DownloadItem item,
        SegmentFileState state,
        string tempFilePath,
        string segMetaPath,
        CancellationToken cancellationToken)
    {
        var totalBytes = state.TotalBytes;
        var segments = state.Segments;
        using var integrityLifetime = new SegmentIntegrityLifetime(segments);
        if (!MatchesSource(item, state)) throw new RepresentationChangedException();
        using var fs = new FileStream(tempFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous);
        if (fs.Length != totalBytes)
        {
            if (segments.Any(segment => segment.Done > 0))
            {
                foreach (var segment in segments)
                {
                    segment.Done = 0;
                    segment.ResponseCompleted = false;
                    segment.LocalHashes = null;
                }
                // Publish the reset before preallocating the file.
                SaveSegmentState(segMetaPath, state, required: true);
            }
            fs.SetLength(totalBytes);
        }
        item.PartFileLength = totalBytes;

        foreach (var segment in segments)
        {
            long segmentLength = segment.End - segment.Start + 1;
            // Legacy checkpoints could mark a range complete before checking its HTTP ending.
            if (segment.Done == segmentLength && !segment.ResponseCompleted && string.IsNullOrWhiteSpace(item.ExpectedChecksum))
                segment.Done = 0;
            segment.Integrity = LocalDownloadIntegrity.ReadVerifiedPrefix(fs.SafeFileHandle, segment.Start, segment.Done, segment.LocalHashes, cancellationToken);
            segment.Done = segment.Integrity.Snapshot().Length;
            segment.ResponseCompleted &= segment.Done == segmentLength;
            segment.InitializeReceivedBytes();
        }
        long initialDownloaded = segments.Sum(segment => segment.ReceivedBytes);

        var speedTracker = new RollingSpeedTracker(initialDownloaded);
        // Shared trickle throttler across ALL segments -> 500 KB/s in paused mode
        var trickleThrottler = new BandwidthThrottler { MaxBytesPerSecond = 500 * 1024 };
        using var watcherCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        UiState(item).Clear(cancellationToken);
        PublishDownloadState(item, cancellationToken, () =>
        {
            item.TotalBytes = totalBytes;
            item.DownloadedBytes = initialDownloaded;
            item.Status = DownloadStatus.Downloading;
            item.StatusMessage = Loc.Get("Status_Downloading");
        });

        // Keep the progress cadence independent of transfer completion.
        var watcher = Task.Run(async () =>
        {
            long lastSaveTs = Stopwatch.GetTimestamp();
            while (!watcherCancellation.IsCancellationRequested)
            {
                try { await WaitForSegmentProgressTickAsync(watcherCancellation.Token); }
                catch (OperationCanceledException) { break; }

                long aggregated = segments.Sum(s => s.ReceivedBytes);
                var speed = speedTracker.CalculateSpeed(aggregated);
                UiState(item).Report(cancellationToken, aggregated, totalBytes, speed);

                var now = Stopwatch.GetTimestamp();
                if ((double)(now - lastSaveTs) / Stopwatch.Frequency >= 2.0)
                {
                    SaveSegmentState(segMetaPath, state, dataFile: fs);
                    lastSaveTs = now;
                }
            }
        });

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            int maxConcurrentSegments = Math.Clamp(MaxConnectionsPerDownload, 1, segments.Count);
            using var segmentSemaphore = new SemaphoreSlim(maxConcurrentSegments, maxConcurrentSegments);
            var tasks = segments.Select(async seg =>
            {
                if (seg.Done >= seg.End - seg.Start + 1)
                    return;

                await segmentSemaphore.WaitAsync(linkedCts.Token);
                try
                {
                    await DownloadSegmentAsync(item, seg, state, fs.SafeFileHandle, trickleThrottler, linkedCts.Token, maxConcurrentSegments);
                }
                catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    try { linkedCts.Cancel(); } catch { }
                    throw;
                }
                finally
                {
                    segmentSemaphore.Release();
                }
            }).ToArray();
            var allTask = Task.WhenAll(tasks);
            try
            {
                await allTask;
            }
            catch
            {
                if (allTask.Exception != null)
                {
                    var flatExceptions = allTask.Exception.Flatten().InnerExceptions;
                    var rangeEx = flatExceptions.FirstOrDefault(IsRangeNotSupported);
                    if (rangeEx != null)
                    {
                        throw rangeEx;
                    }

                    if (!cancellationToken.IsCancellationRequested)
                    {
                        var actualEx = flatExceptions.FirstOrDefault(e => e is not OperationCanceledException);
                        if (actualEx != null)
                        {
                            throw actualEx;
                        }
                    }
                }
                throw;
            }
        }
        finally
        {
            watcherCancellation.Cancel();
            try { await watcher; } catch { }
            SaveSegmentState(segMetaPath, state, dataFile: fs);
            long doneBytes = segments.Sum(s => s.Done);
            item.DownloadedBytes = doneBytes;
            item.TotalBytes = totalBytes;
            PublishDownloadState(item, cancellationToken, () =>
            {
                item.DownloadedBytes = doneBytes;
                if (totalBytes > 0)
                {
                    item.ProgressPercentage = Math.Clamp((double)doneBytes / totalBytes * 100.0, 0, 100);
                }
                item.SpeedBytesPerSecond = 0;
                item.RemainingSeconds = 0;
            }, allowEnded: true);
        }

        foreach (var segment in segments)
            segment.Integrity!.VerifyFile(fs.SafeFileHandle, segment.Start, cancellationToken);
        // Verify completeness
        long written = segments.Sum(s => s.Done);
        if (written < totalBytes)
        {
            throw new IOException($"Download was interrupted: Only {written} of {totalBytes} bytes were transferred.");
        }

        fs.Flush(flushToDisk: true);
        fs.Close();
        await FinalizeCompletedPartFileAsync(item, tempFilePath, item.SaveFilePath ?? tempFilePath[..^5], written, totalBytes, cancellationToken);
    }

    private async Task DownloadSegmentAsync(
        DownloadItem item,
        SegmentState segment,
        SegmentFileState state,
        SafeFileHandle fileHandle,
        BandwidthThrottler trickleThrottler,
        CancellationToken cancellationToken,
        int activeSegmentsCount = 1)
    {
        const int maxSegmentRetries = 3;
        long segmentLength = segment.End - segment.Start + 1;
        int bufferSize = DetermineBufferSize(segmentLength);
        byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (segment.Done >= segmentLength)
                        return;

                    segment.InitializeReceivedBytes();
                    long rangeStart = segment.Start + segment.Done;

                    using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
                    request.Headers.Range = new RangeHeaderValue(rangeStart, segment.End);
                    ApplyRequestHeaders(request, item);
                    ApplyRangeValidator(request, state);

                    using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                    if (response.StatusCode == HttpStatusCode.PreconditionFailed && state.EntityTag != null)
                        throw new RepresentationChangedException();

                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        throw new RangeNotSupportedException($"Server returned 416 Range Not Satisfiable for range {rangeStart}-{segment.End}.");
                    }

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        throw new RangeNotSupportedException("Server returned 200 OK instead of 206 Partial Content: Range requests not supported.");
                    }

                    response.EnsureSuccessStatusCode();

                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new RangeNotSupportedException("Server did not accept the range request (no 206 Partial Content).");
                    }

                    if (HasEncodedContent(response))
                        throw new RangeNotSupportedException("Encoded responses cannot be assembled as byte ranges.");
                    if (!MatchesRepresentation(response, state, item)) throw new RepresentationChangedException();
                    long responseEnd = ValidateContentRange(response, rangeStart, state.TotalBytes).To!.Value;
                    if (responseEnd > segment.End)
                        throw new RangeNotSupportedException("Server returned a range beyond the requested end.");
                    ApplyResponseDigest(response, item);
                    using var stream = new NetworkReadTimeoutStream(await response.Content.ReadAsStreamAsync(cancellationToken), NetworkReadTimeout, cancellationToken);
                    long offset = rangeStart;
                    int bufferedBytes = 0;
                    long lastFlushTimestamp = Stopwatch.GetTimestamp();
                    long flushIntervalTicks = Stopwatch.Frequency / 4; // ~250ms watchdog for smooth UI progress updates

                    async Task FlushBufferedAsync()
                    {
                        await RandomAccess.WriteAsync(fileHandle, rentedBuffer.AsMemory(0, bufferedBytes), offset, cancellationToken);
                        segment.Integrity!.Append(rentedBuffer.AsSpan(0, bufferedBytes));
                        offset += bufferedBytes;
                        segment.Done += bufferedBytes;
                        bufferedBytes = 0;
                        lastFlushTimestamp = Stopwatch.GetTimestamp();
                    }

                    while (offset + bufferedBytes <= responseEnd)
                    {
                        int spaceInBuffer = bufferSize - bufferedBytes;
                        long remainingInResponse = responseEnd - offset - bufferedBytes + 1;
                        int toRead = (int)Math.Min(spaceInBuffer, remainingInResponse);
                        bool applyTrickle = item.IsTrickling;
                        toRead = _throttler.GetOptimalReadChunkSize(toRead, applyTrickle ? 500 * 1024 : 0, activeSegmentsCount);

                        await _throttler.AcquireReadQuotaAsync(toRead, cancellationToken);
                        int bytesRead = 0;
                        bool trickleAcquired = false;
                        try
                        {
                            if (applyTrickle)
                            {
                                await trickleThrottler.AcquireReadQuotaAsync(toRead, cancellationToken);
                                trickleAcquired = true;
                            }

                            bytesRead = await stream.ReadAsync(rentedBuffer.AsMemory(bufferedBytes, toRead), cancellationToken);
                        }
                        finally
                        {
                            // Refund unused quota on EOF, partial reads, or socket/cancellation exceptions.
                            int unusedBytes = toRead - Math.Max(0, bytesRead);
                            if (unusedBytes > 0)
                            {
                                _throttler.RefundUnusedQuota(unusedBytes);
                                if (trickleAcquired)
                                {
                                    trickleThrottler.RefundUnusedQuota(unusedBytes);
                                }
                            }
                        }

                        if (bytesRead <= 0)
                        {
                            break;
                        }

                        if (!cancellationToken.IsCancellationRequested && item.Status == DownloadStatus.Downloading)
                            item.StartDownloadSession();
                        bufferedBytes += bytesRead;
                        segment.AddReceivedBytes(bytesRead);

                        bool isWatchdogElapsed = Stopwatch.GetTimestamp() - lastFlushTimestamp >= flushIntervalTicks;
                        if (bytesRead < remainingInResponse && (bufferedBytes >= bufferSize || isWatchdogElapsed))
                            await FlushBufferedAsync();
                    }

                    // Keep the last batch out of the file and checkpoints until the HTTP stream confirms EOF.
                    if (offset + bufferedBytes > responseEnd &&
                        await stream.ReadAsync(rentedBuffer.AsMemory(0, 1), cancellationToken) != 0)
                        throw new InvalidDataException("Server sent more bytes than the declared range.");

                    if (bufferedBytes > 0) await FlushBufferedAsync();

                    if (segment.Done < segmentLength)
                    {
                        throw new IOException("Segment stream was prematurely closed by the server.");
                    }

                    segment.ResponseCompleted = true;
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (RepresentationChangedException)
                {
                    throw;
                }
                catch (Exception ex) when (IsRangeNotSupported(ex))
                {
                    throw;
                }
                catch (Exception) when (attempt < maxSegmentRetries - 1)
                {
                    // Brief jitter backoff before segment retry
                    await Task.Delay(Random.Shared.Next(400, 1200), cancellationToken);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
        }
    }

    private async Task ProcessResponseStreamAsync(
        DownloadItem item, 
        HttpResponseMessage response, 
        string tempFilePath, 
        string finalFilePath, 
        CancellationToken cancellationToken,
        long initialDownloadedBytes = 0,
        byte[]? buffer = null,
        SegmentFileState? checkpoint = null,
        string? sourceKey = null,
        bool requireNewPartial = false,
        BrowserPauseState? browserPause = null)
    {
        bool encoded = HasEncodedContent(response);
        ContentRangeHeaderValue? contentRange = null;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (encoded) throw new InvalidDataException("Encoded responses cannot be assembled as byte ranges.");
            long? resumeTotal = initialDownloadedBytes > 0 && checkpoint is { IsUnknownLength: false }
                ? checkpoint.TotalBytes : null;
            contentRange = ValidateContentRange(response, initialDownloadedBytes, resumeTotal);
        }

        // File sizes from link analysis do not describe the current response.
        long? expectedEnd = encoded ? null : response.Content.Headers.ContentLength;
        if (contentRange?.To is long lastByte) expectedEnd = checked(lastByte + 1);
        long totalBytes = (contentRange != null ? contentRange.Length : expectedEnd) ?? 0;
        ApplyResponseDigest(response, item);
        if (contentRange is { Length: null } && string.IsNullOrWhiteSpace(item.ExpectedChecksum))
            throw new InvalidDataException("The partial response does not establish the total file size.");

        // Try extracting Content-Disposition filename with sanitization & fallback
        string? extractedFileName = ExtractContentDispositionFileName(response);

        if (!item.IsCustomName && !string.IsNullOrWhiteSpace(extractedFileName) && !string.Equals(item.FileName, extractedFileName, StringComparison.OrdinalIgnoreCase))
        {
            using var pathLease = await PackagePathOperationGate.Instance.EnterAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            SafeInvoke(() =>
            {
                if (!item.Rename(extractedFileName, isUserAction: false)) return;
                var pkg = QueueManager.Instance.Packages.FirstOrDefault(p => p.Id == item.PackageId || p.Items.Contains(item));
                if (pkg is { IsCustomName: false })
                    Extractor.LinkMetadataResolverService.TryUpdatePackageNameUnderLease(pkg);
            });
            if (!string.IsNullOrWhiteSpace(item.SaveFilePath))
            {
                finalFilePath = item.SaveFilePath;
                tempFilePath = finalFilePath + ".part";
            }
        }

        UiState(item).Clear(cancellationToken);

        int bufferSize = DetermineBufferSize(totalBytes);
        byte[] rentedBuffer = buffer ?? ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            using var networkStream = new NetworkReadTimeoutStream(await response.Content.ReadAsStreamAsync(cancellationToken), NetworkReadTimeout, cancellationToken, browserPause);
            using var contentStream = await DecodeContentAsync(networkStream, response, cancellationToken);
            string checkpointPath = tempFilePath + ".segments";
            if (initialDownloadedBytes == 0)
            {
                checkpoint = null;
                string? entityTag = encoded ? null : GetStrongEntityTag(response);
                if (!encoded)
                {
                    checkpoint = CreateSegments(Math.Max(1, totalBytes), 1);
                    checkpoint.IsUnknownLength = totalBytes <= 0;
                    checkpoint.Segments[0].LocalHashes = new();
                    checkpoint.IsSequential = true;
                    checkpoint.EntityTag = entityTag;
                    checkpoint.SourceKey = sourceKey ?? GetSourceKey(item);
                    if (entityTag != null)
                        checkpoint.ResponseSourceKey = GetResponseSourceKey(response, checkpoint.SourceKey);
                    SaveSegmentState(checkpointPath, checkpoint, required: true);
                }
            }

            // Keep the previous progress if the new checkpoint cannot be committed.
            item.TotalBytes = totalBytes;
            item.DownloadedBytes = initialDownloadedBytes;
            PublishDownloadState(item, cancellationToken, () =>
            {
                item.TotalBytes = totalBytes;
                item.DownloadedBytes = initialDownloadedBytes;
                item.ProgressPercentage = totalBytes > 0 ? Math.Clamp((double)initialDownloadedBytes / totalBytes * 100.0, 0, 100) : 0;
                item.Status = DownloadStatus.Downloading;
                item.StatusMessage = Loc.Get("Status_Downloading");
            });

            if (checkpoint != null)
            {
                checkpoint.ResponseCompleted = false;
                checkpoint.IsUnknownLength = totalBytes <= 0;
                if (!checkpoint.IsUnknownLength)
                {
                    checkpoint.TotalBytes = totalBytes;
                    checkpoint.Segments[0].End = totalBytes - 1;
                }
            }
            var fileStreamOptions = new FileStreamOptions
            {
                Mode = requireNewPartial ? FileMode.CreateNew : initialDownloadedBytes > 0 ? FileMode.Open : FileMode.Create,
                Access = FileAccess.ReadWrite,
                Share = browserPause == null ? FileShare.Read : FileShare.Read | FileShare.Delete,
                BufferSize = bufferSize,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            using var fileStream = new FileStream(tempFilePath, fileStreamOptions);
            if (fileStream.Length < initialDownloadedBytes)
                throw new IOException("Partial file was shortened before resuming.");
            fileStream.SetLength(initialDownloadedBytes);
            item.PartFileLength = null;
            fileStream.Position = initialDownloadedBytes;
            if (checkpoint == null && File.Exists(checkpointPath)) File.Delete(checkpointPath);

            using var transferIntegrity = LocalDownloadIntegrity.ReadVerifiedPrefix(fileStream.SafeFileHandle, 0,
                initialDownloadedBytes, checkpoint?.Segments[0].LocalHashes, cancellationToken);
            if (transferIntegrity.Snapshot().Length != initialDownloadedBytes)
                throw new InvalidDataException("Partial file changed before resuming.");
            if (checkpoint != null)
            {
                checkpoint.Segments[0].Integrity?.Dispose();
                checkpoint.Segments[0].Integrity = transferIntegrity;
            }

            long currentDownloaded = initialDownloadedBytes;
            bool responseComplete = false;
            var speedTracker = new RollingSpeedTracker(initialDownloadedBytes);
            var lastUiUpdateTime = Stopwatch.GetTimestamp();
            var lastCheckpoint = lastUiUpdateTime;

            async Task WaitForResumeAsync()
            {
                if (browserPause == null) return;
                bool wasPaused = browserPause.IsPaused;
                string previousPath = tempFilePath;
                await browserPause.WaitAsync(cancellationToken, () =>
                {
                    item.RecordSessionDuration();
                    item.UpdateProgress(currentDownloaded, totalBytes, 0);
                    if (checkpoint != null)
                    {
                        checkpoint.Segments[0].Done = currentDownloaded;
                        SaveSegmentState(checkpointPath, checkpoint, dataFile: fileStream);
                    }
                });
                if (!string.IsNullOrWhiteSpace(item.SaveFilePath))
                {
                    finalFilePath = item.SaveFilePath;
                    tempFilePath = finalFilePath + ".part";
                    checkpointPath = tempFilePath + ".segments";
                }
                if ((wasPaused || previousPath != tempFilePath) && !RejectedDownloadFiles.MatchesOpenFile(tempFilePath, fileStream.SafeFileHandle))
                    throw new IOException("The partial download was replaced while its transfer was paused.");
                if (wasPaused) speedTracker = new RollingSpeedTracker(currentDownloaded);
            }

            // Dedicated throttler for "Paused" trickle mode (500 KB/s per download)
            var trickleThrottler = new BandwidthThrottler { MaxBytesPerSecond = 500 * 1024 };

            try
            {
                int effectiveReadSize = buffer != null ? buffer.Length : bufferSize;
                while (true)
                {
                    await WaitForResumeAsync();
                    bool applyTrickle = item.IsTrickling;
                    int toRead = _throttler.GetOptimalReadChunkSize(effectiveReadSize, applyTrickle ? 500 * 1024 : 0, 1);
                    await _throttler.AcquireReadQuotaAsync(toRead, cancellationToken);
                    int bytesRead = 0;
                    bool trickleAcquired = false;
                    try
                    {
                        if (applyTrickle)
                        {
                            await trickleThrottler.AcquireReadQuotaAsync(toRead, cancellationToken);
                            trickleAcquired = true;
                        }

                        bytesRead = await contentStream.ReadAsync(rentedBuffer.AsMemory(0, toRead), cancellationToken);
                    }
                    finally
                    {
                        // Refund unused quota on EOF, partial reads, or socket/cancellation exceptions.
                        int unusedBytes = toRead - Math.Max(0, bytesRead);
                        if (unusedBytes > 0)
                        {
                            _throttler.RefundUnusedQuota(unusedBytes);
                            if (trickleAcquired)
                            {
                                trickleThrottler.RefundUnusedQuota(unusedBytes);
                            }
                        }
                    }

                    await WaitForResumeAsync();
                    if (bytesRead <= 0)
                    {
                        break;
                    }
                    if (!cancellationToken.IsCancellationRequested && item.Status == DownloadStatus.Downloading)
                        item.StartDownloadSession();
                    if (expectedEnd is long end && bytesRead > end - currentDownloaded)
                        throw new InvalidDataException("Server sent more bytes than the declared file size.");

                    await fileStream.WriteAsync(rentedBuffer.AsMemory(0, bytesRead), cancellationToken);
                    transferIntegrity.Append(rentedBuffer.AsSpan(0, bytesRead));
                    currentDownloaded += bytesRead;

                    var now = Stopwatch.GetTimestamp();
                    if (checkpoint != null && Stopwatch.GetElapsedTime(lastCheckpoint).TotalSeconds >= 2)
                    {
                        checkpoint.Segments[0].Done = currentDownloaded;
                        SaveSegmentState(checkpointPath, checkpoint, dataFile: fileStream);
                        lastCheckpoint = now;
                    }
                    if (Stopwatch.GetElapsedTime(lastUiUpdateTime, now) >= SequentialProgressInterval)
                    {
                        var currentSpeed = speedTracker.CalculateSpeed(currentDownloaded);
                        UiState(item).Report(cancellationToken, currentDownloaded, totalBytes, currentSpeed);
                        lastUiUpdateTime = now;
                    }
                }

                await fileStream.FlushAsync(cancellationToken);
                fileStream.Flush(flushToDisk: true);
                if (fileStream.Length != currentDownloaded) throw new InvalidDataException("Downloaded file length changed.");
                transferIntegrity.VerifyFile(fileStream.SafeFileHandle, 0, cancellationToken);
                if (expectedEnd is long endOfResponse && currentDownloaded != endOfResponse)
                    throw new IOException($"Download was interrupted: Only {currentDownloaded} of {endOfResponse} bytes were transferred.");
                if (totalBytes > 0 && currentDownloaded != totalBytes)
                    throw new IOException($"Download was interrupted: Only {currentDownloaded} of {totalBytes} bytes were transferred.");
                responseComplete = true;
            }
            finally
            {
                if (browserPause != null && !string.IsNullOrWhiteSpace(item.SaveFilePath))
                {
                    finalFilePath = item.SaveFilePath;
                    tempFilePath = finalFilePath + ".part";
                    checkpointPath = tempFilePath + ".segments";
                }
                if (checkpoint != null)
                {
                    if (browserPause != null && !RejectedDownloadFiles.MatchesOpenFile(tempFilePath, fileStream.SafeFileHandle))
                        throw new IOException("The partial download no longer belongs to this transfer.");
                    checkpoint.Segments[0].Done = currentDownloaded;
                    if (!responseComplete) SaveSegmentState(checkpointPath, checkpoint, dataFile: fileStream);
                }
                try { await fileStream.FlushAsync(); } catch { }
                try { fileStream.Close(); } catch { }
                item.DownloadedBytes = currentDownloaded;
                if (totalBytes > 0) item.TotalBytes = totalBytes;
                PublishDownloadState(item, cancellationToken, () =>
                {
                    item.DownloadedBytes = currentDownloaded;
                    if (totalBytes > 0)
                    {
                        item.TotalBytes = totalBytes;
                        item.ProgressPercentage = Math.Clamp((double)currentDownloaded / totalBytes * 100.0, 0, 100);
                    }
                    item.SpeedBytesPerSecond = 0;
                    item.RemainingSeconds = 0;
                }, allowEnded: true);
            }

            if (sourceKey != null && (currentDownloaded == 0 ||
                Verification.ChecksumVerificationService.Instance.IsHtmlErrorPage(tempFilePath, finalFilePath)))
            {
                item.RejectedFiles = RejectedDownloadFiles.Capture(item.SaveFilePath ?? finalFilePath, published: false);
                var failure = new DownloadFailure { Kind = currentDownloaded == 0 ? DownloadFailureKind.EmptyFile : DownloadFailureKind.HtmlResponse };
                throw new DownloadIntegrityException(failure.Message, new InvalidDataException("The browser response is not the requested payload."), failure.Kind);
            }

            if (checkpoint != null && currentDownloaded > 0)
            {
                // Only a verified end of response permits publication after a restart without another GET.
                checkpoint.ResponseCompleted = true;
                checkpoint.IsUnknownLength = false;
                checkpoint.TotalBytes = currentDownloaded;
                checkpoint.Segments[0].End = currentDownloaded - 1;
                SaveSegmentState(checkpointPath, checkpoint);
            }

            if (browserPause != null) await browserPause.WaitAsync(cancellationToken);
            // Download completed, atomically rename temp file to final destination
            await FinalizeCompletedPartFileAsync(item, tempFilePath, finalFilePath, currentDownloaded, totalBytes, cancellationToken, browserPause);
        }
        finally
        {
            if (buffer == null)
            {
                ArrayPool<byte>.Shared.Return(rentedBuffer);
            }
        }
    }

    private async Task FinalizeCompletedPartFileAsync(
        DownloadItem item,
        string tempFilePath,
        string finalFilePath,
        long currentDownloaded,
        long totalBytes,
        CancellationToken cancellationToken,
        BrowserPauseState? browserPause = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (browserPause != null)
        {
            await browserPause.WaitAsync(cancellationToken);
            tempFilePath = (item.SaveFilePath ?? finalFilePath) + ".part";
        }
        if (!string.IsNullOrWhiteSpace(item.ExpectedChecksum))
        {
            var rejectedFiles = RejectedDownloadFiles.Capture(item.SaveFilePath ?? finalFilePath, published: false);
            try
            {
                await Reepax.Services.Verification.ChecksumVerificationService.Instance.VerifyExpectedChecksumAsync(
                    tempFilePath, item.ExpectedChecksum, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                item.RejectedFiles = rejectedFiles;
                throw new DownloadIntegrityException(ex.Message, ex);
            }
        }
        if (browserPause != null) await browserPause.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var actualFinalPath = !string.IsNullOrWhiteSpace(item.SaveFilePath) ? item.SaveFilePath : finalFilePath;
        var targetDir = Path.GetDirectoryName(actualFinalPath);
        if (!string.IsNullOrWhiteSpace(targetDir) && !Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        try
        {
            // Windows can change creation time on rename. Read the original handle after publication.
            using var source = SettingsService.Instance.Settings.EnableChecksumVerification
                ? File.OpenHandle(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                : null;
            // Publication must never replace a file created by another download or application.
            File.Move(tempFilePath, actualFinalPath, overwrite: false);
            item.PartFileLength = null;
            item.PendingVerification = source == null ? null
                : new PendingDownloadVerification(RejectedDownloadFiles.ReadIdentity(source), item.RetryCount);
        }
        catch (IOException) when (Path.Exists(actualFinalPath))
        {
            throw new DownloadDestinationExistsException();
        }
        string checkpointPath = tempFilePath + ".segments";
        if (File.Exists(checkpointPath)) Extractor.ArchiveExtractionService.DeleteOrMoveToTemp(checkpointPath);

        item.IsVerifyingIntegrity = true;
        item.RecordSessionDuration();
        UiState(item).Stop(cancellationToken);
        var completedAt = DateTime.Now;
        void ApplyCompletedState()
        {
            item.DownloadedBytes = currentDownloaded;
            item.TotalBytes = totalBytes > 0 ? totalBytes : currentDownloaded;
            item.ProgressPercentage = 100;
            item.SpeedBytesPerSecond = 0;
            item.RemainingSeconds = 0;
            item.Status = DownloadStatus.Completed;
            item.StatusMessage = item.GetCompletedStatusMessage();
            item.CompletedAt = completedAt;
        }
        ApplyCompletedState();
        PublishDownloadState(item, cancellationToken, ApplyCompletedState, allowEnded: true);
        if (item.ElapsedDurationMs <= 0 && item.StartedAt.HasValue && completedAt >= item.StartedAt.Value)
        {
            item.ElapsedDurationMs = (long)(completedAt - item.StartedAt.Value).TotalMilliseconds;
        }

        CompleteAndRemoveActiveDownload(item, cancellationToken);
        DownloadCompleted?.Invoke(item);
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

    internal sealed class RollingSpeedTracker
    {
        private const double WindowSeconds = 4.0;
        private const double EmaAlpha = 0.28;
        private readonly Queue<(long Timestamp, long CumulativeBytes)> _samples = new();
        private readonly object _lock = new();
        private double _smoothedSpeed;

        public RollingSpeedTracker(long initialCumulativeBytes = 0, long? initialTimestamp = null)
        {
            _samples.Enqueue((initialTimestamp ?? Stopwatch.GetTimestamp(), initialCumulativeBytes));
        }

        public double CalculateSpeed(long currentCumulativeBytes)
            => CalculateSpeed(currentCumulativeBytes, Stopwatch.GetTimestamp());

        internal double CalculateSpeed(long currentCumulativeBytes, long nowTimestamp)
        {
            lock (_lock)
            {
                _samples.Enqueue((nowTimestamp, currentCumulativeBytes));
                PruneOldSamples(nowTimestamp);

                if (_samples.Count < 2)
                    return _smoothedSpeed;

                var earliest = _samples.Peek();
                var duration = (double)(nowTimestamp - earliest.Timestamp) / Stopwatch.Frequency;

                if (duration <= 0.05)
                    return _smoothedSpeed;

                long bytesDiff = currentCumulativeBytes - earliest.CumulativeBytes;
                if (bytesDiff <= 0)
                {
                    _smoothedSpeed = 0;
                    return 0;
                }

                double windowSpeed = bytesDiff / duration;
                _smoothedSpeed = _smoothedSpeed <= 0
                    ? windowSpeed
                    : (EmaAlpha * windowSpeed) + ((1.0 - EmaAlpha) * _smoothedSpeed);

                return _smoothedSpeed;
            }
        }

        private void PruneOldSamples(long now)
        {
            // Keep a 4-second sliding window while always retaining at least one prior sample
            while (_samples.Count > 2 && (((double)(now - _samples.Peek().Timestamp) / Stopwatch.Frequency) > WindowSeconds))
            {
                _samples.Dequeue();
            }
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
