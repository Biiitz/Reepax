using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    private async Task<bool> TryStartRangedDownloadAsync(DownloadItem item, string tempFilePath, string segMetaPath,
        CancellationToken cancellationToken)
    {
        var response = await SendRangeProbeAsync(item, cancellationToken);
        if (response?.StatusCode == HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range"))
        {
            // A server ignoring Range has already sent the whole representation.
            using (response)
                await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, null,
                    initialResponse: response);
            return true;
        }
        var probe = InspectProbe(response, item);
        if (probe.TotalBytes < MinBytesForChunking || !CanCombineResponses(item, probe.EntityTag)) return false;

        int segmentCount = (int)Math.Clamp(
            Math.Min(MaxConnectionsPerDownload, probe.TotalBytes / MinSegmentBytes),
            2, 20);

        var segState = CreateSegments(probe.TotalBytes, segmentCount);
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
        await DownloadWithRangeFallbackAsync(item, segState, tempFilePath, segMetaPath, cancellationToken);
        return true;
    }

    private async Task DownloadWithRangeFallbackAsync(DownloadItem item, SegmentFileState state, string tempFilePath,
        string segMetaPath, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteChunkedDownloadAsync(item, state, tempFilePath, segMetaPath, cancellationToken);
        }
        catch (Exception ex) when (IsRangeNotSupported(ex))
        {
            await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
        }
        catch (RepresentationChangedException)
        {
            await FallbackToSingleConnectionDownloadAsync(item, tempFilePath, segMetaPath, cancellationToken);
        }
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

    private async Task<HttpResponseMessage?> SendRangeProbeAsync(DownloadItem item, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        ApplyRequestHeaders(request, item);
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            AppLogger.Warn($"[DownloadEngine] Range probe for '{item.FileName}' failed", ex);
            return null;
        }
    }

    private static (long TotalBytes, string? FileName, string? EntityTag, string? ResponseSourceKey)
        InspectProbe(HttpResponseMessage? response, DownloadItem item)
    {
        using (response)
        {
            if (response?.StatusCode != HttpStatusCode.PartialContent || HasEncodedContent(response))
                return default;
            try
            {
                var range = ValidateContentRange(response, 0);
                ApplyResponseDigest(response, item);
                string? tag = GetStrongEntityTag(response);
                return (range.Length ?? 0, ExtractContentDispositionFileName(response), tag,
                    tag == null ? null : GetResponseSourceKey(response, GetSourceKey(item)));
            }
            catch (InvalidDataException ex)
            {
                AppLogger.Warn($"[DownloadEngine] Invalid range probe for '{item.FileName}'", ex);
                return default;
            }
        }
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
            segment.Done = segment.Integrity.Length;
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
            int failures = 0;
            while (true)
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
                        int bytesRead = await ReadWithLimitAsync(item, stream, rentedBuffer.AsMemory(bufferedBytes, toRead),
                            trickleThrottler, activeSegmentsCount, cancellationToken);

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

                    if (offset <= responseEnd)
                        throw new IOException("Segment stream was prematurely closed by the server.");

                    // A complete, shorter range is progress. Continue with the same validator.
                    if (segment.Done < segmentLength) continue;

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
                catch (Exception) when (failures < maxSegmentRetries - 1)
                {
                    failures++;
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
}
