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
        // Metadata is only a sizing hint. The response still determines the actual layout.
        long hint = item.IsMetadataResolved ? item.TotalBytes : 0;
        if (hint is > 0 and < MinBytesForChunking) return false;
        long requestedEnd = hint >= MinBytesForChunking ? hint / SegmentCount(hint) - 1 : 0;
        using var response = await SendRangeProbeAsync(item, requestedEnd, cancellationToken);
        // A rate limit is not a range refusal. Do not follow it with another immediate GET.
        if (response?.StatusCode == HttpStatusCode.TooManyRequests) response.EnsureSuccessStatusCode();
        var probe = InspectProbe(response, item);
        // A stale size hint can make the first range cover the entire current file.
        bool completeRange = requestedEnd > 0 && probe.TotalBytes > 0 && probe.TotalBytes - 1 <= requestedEnd &&
            response?.Content.Headers.ContentRange?.To == probe.TotalBytes - 1;
        if (completeRange || (response?.StatusCode == HttpStatusCode.OK && !response.Content.Headers.Contains("Content-Range")))
        {
            await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, null,
                initialResponse: response);
            return true;
        }
        if (probe.TotalBytes < MinBytesForChunking || !CanCombineResponses(item, probe.EntityTag)) return false;

        var segState = CreateSegments(probe.TotalBytes, SegmentCount(probe.TotalBytes));
        bool reuseFirstRange = requestedEnd > 0 &&
            response?.Content.Headers.ContentRange?.To <= segState.Segments[0].End;
        if (!reuseFirstRange) response?.Dispose();
        segState.EntityTag = probe.EntityTag;
        segState.SourceKey = GetSourceKey(item);
        segState.ResponseSourceKey = probe.ResponseSourceKey;

        bool fresh = NeedsNewPartial(item, tempFilePath, cancellationToken);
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

        if (!fresh) SaveSegmentState(item, segMetaPath, segState, required: true);
        await DownloadWithRangeFallbackAsync(item, segState, tempFilePath, segMetaPath, cancellationToken,
            reuseFirstRange ? response : null);
        return true;
    }

    private int SegmentCount(long length) =>
        (int)Math.Clamp(Math.Min(MaxConnectionsPerDownload, length / MinSegmentBytes), 2, 20);

    private async Task DownloadWithRangeFallbackAsync(DownloadItem item, SegmentFileState state, string tempFilePath,
        string segMetaPath, CancellationToken cancellationToken, HttpResponseMessage? firstRange = null)
    {
        try
        {
            await ExecuteChunkedDownloadAsync(item, state, tempFilePath, segMetaPath, cancellationToken, firstRange);
        }
        catch (Exception ex) when (ex is RepresentationChangedException || IsRangeNotSupported(ex))
        {
            // Keep the checkpoint and the existing bytes until a valid replacement response arrives.
            cancellationToken.ThrowIfCancellationRequested();
            AppLogger.Warn("[DownloadEngine] Restarting the transfer using a clean single-connection stream.");
            UiState(item).Clear(cancellationToken);
            item.PartFileLength = null;
            await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, null, null, restart: true);
        }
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

        if (ex is HttpRequestException { StatusCode: { } status })
            return status == HttpStatusCode.RequestedRangeNotSatisfiable;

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
        public PartialDownloadFiles? Files { get; set; }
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

    private static SegmentFileState? LoadSegmentState(string segMetaPath, long? regularProgressLength = null)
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
            if (state.IsSequential && state.EntityTag == null && state.Segments[0].LocalHashes == null)
            {
                // Only the progress display accepts an exact legacy prefix. Transfer callers always restart.
                var prefix = state.Segments[0];
                if (regularProgressLength != prefix.Done || prefix.Done >= state.TotalBytes ||
                    state.IsUnknownLength || state.ResponseCompleted || prefix.ResponseCompleted ||
                    state.SourceKey != null || state.ResponseSourceKey != null) return null;
            }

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

    internal sealed class InvalidCheckpointException() : IOException("Invalid checkpoint for sparse partial file.");

    private static bool ValidSparseCheckpoint(SegmentFileState? state, long length) =>
        state != null && (state.IsSequential ? state.Segments[0].Done <= length : state.TotalBytes == length) &&
        state.Segments.All(segment => segment.Done == 0 || segment.LocalHashes != null);

    internal static long? CheckpointBytes(FileInfo partial, DownloadItem? item = null, bool restore = false)
    {
        bool sparse = partial.Exists && (partial.Attributes & FileAttributes.SparseFile) != 0;
        string path = partial.FullName + ".segments";
        bool hasCheckpoint = Path.Exists(path);
        if (!partial.Exists) return hasCheckpoint ? 0 : null;
        var state = hasCheckpoint ? LoadSegmentState(path, regularProgressLength: sparse ? null : partial.Length) : null;
        if (item != null && item.RejectedFiles == null && item.PartialFiles?.Matches(item, partial.FullName) != true)
        {
            // Recover only the exact pair published for this item, never a same-name or copied pair.
            if (state?.Files is not { } files || !files.Matches(item, partial.FullName)) return 0;
            if (restore) item.PartialFiles = files;
        }
        if (!hasCheckpoint) return sparse ? 0 : null;
        if (state == null || (sparse && !ValidSparseCheckpoint(state, partial.Length))) return 0;
        if (!state.IsSequential && state.TotalBytes != partial.Length) return 0;
        long done = state.Segments.Sum(segment => segment.Done);
        return done <= partial.Length ? done : 0;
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

    private async Task<HttpResponseMessage> RequestRangeAsync(DownloadItem item, SegmentFileState? state,
        long start, long? end, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
        request.Headers.Range = new RangeHeaderValue(start, end);
        ApplyRequestHeaders(request, item);
        ApplyRangeValidator(request, state);
        return await SendForHeadersAsync(request, token);
    }

    private async Task<HttpResponseMessage?> SendRangeProbeAsync(DownloadItem item, long requestedEnd, CancellationToken token)
    {
        try
        {
            return await RequestRangeAsync(item, null, 0, requestedEnd, token);
        }
        catch (Exception ex) when (ex is HttpRequestException or DownloadReadTimeoutException)
        {
            AppLogger.Warn($"[DownloadEngine] Range probe for '{item.FileName}' failed", ex);
            return null;
        }
    }

    private static (long TotalBytes, string? FileName, string? EntityTag, string? ResponseSourceKey)
        InspectProbe(HttpResponseMessage? response, DownloadItem item)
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

    /// <summary>
    /// Downloads a file using multiple parallel connections (HTTP range chunks).
    /// Segment progress is persisted in a sidecar file for crash-resilient resumes.
    /// </summary>
    private async Task ExecuteChunkedDownloadAsync(
        DownloadItem item,
        SegmentFileState state,
        string tempFilePath,
        string segMetaPath,
        CancellationToken cancellationToken,
        HttpResponseMessage? firstRange)
    {
        var totalBytes = state.TotalBytes;
        var segments = state.Segments;
        using var integrityLifetime = new SegmentIntegrityLifetime(segments);
        if (!MatchesSource(item, state)) throw new RepresentationChangedException();
        bool fresh = NeedsNewPartial(item, tempFilePath, cancellationToken);
        using var fs = fresh
            ? CreatePartial(item, tempFilePath, new FileStreamOptions
            {
                Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.Asynchronous
            }, state, cancellationToken)
            : new FileStream(tempFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.Asynchronous);
        if (!fresh) CheckPartialHandle(item, fs);
        if (fresh) SegmentAllocation.InitializeNew(fs, totalBytes);
        bool sparse = (File.GetAttributes(fs.SafeFileHandle) & FileAttributes.SparseFile) != 0;
        if (sparse && !ValidSparseCheckpoint(state, fs.Length))
            throw new InvalidCheckpointException();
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
                SaveSegmentState(item, segMetaPath, state, required: true);
            }
            fs.SetLength(totalBytes);
        }
        item.PartFileLength = sparse ? null : totalBytes;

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
        var writeback = new TransferWriteback(this, item, fs.SafeFileHandle, totalBytes - initialDownloaded);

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
                if (Stopwatch.GetElapsedTime(lastSaveTs, now) >= CheckpointInterval &&
                    writeback.TryCheckpoint(segMetaPath, state))
                    lastSaveTs = now;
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
                    await DownloadSegmentAsync(item, seg, state, fs.SafeFileHandle, writeback, trickleThrottler, speedTracker,
                        linkedCts.Token, maxConcurrentSegments, seg.Start == 0 ? firstRange : null);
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
                    var storageFailure = flatExceptions.OfType<IOException>().FirstOrDefault(IsOutOfSpace);
                    if (storageFailure != null) throw storageFailure;
                    // A concurrent range refusal must not trigger a new GET after a rate limit.
                    var limited = flatExceptions.OfType<HttpRequestException>()
                        .FirstOrDefault(e => e.StatusCode == HttpStatusCode.TooManyRequests);
                    if (limited != null) throw limited;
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
            EndPayload(item, cancellationToken);
            await writeback.FinishAsync(tempFilePath, fs, state);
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

        // The final checkpoint flushed all data before readback.
        if (fs.Length != totalBytes) throw new InvalidDataException("Downloaded file length changed.");
        if (sparse) SegmentAllocation.Finish(fs.SafeFileHandle, totalBytes);
        fs.Close();
        await FinalizeCompletedPartFileAsync(item, tempFilePath, item.SaveFilePath ?? tempFilePath[..^5], written, totalBytes, cancellationToken);
    }

    internal static bool IsOutOfSpace(IOException error) => (error.HResult & 0xFFFF) is 39 or 112;

    private async Task DownloadSegmentAsync(
        DownloadItem item,
        SegmentState segment,
        SegmentFileState state,
        SafeFileHandle fileHandle,
        TransferWriteback writeback,
        BandwidthThrottler trickleThrottler,
        RollingSpeedTracker speedTracker,
        CancellationToken cancellationToken,
        int activeSegmentsCount,
        HttpResponseMessage? firstRange)
    {
        const int maxSegmentRetries = 3;
        long segmentLength = segment.End - segment.Start + 1;
        int bufferSize = DetermineBufferSize(segmentLength);
        byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);

        try
        {
            int failures = 0;
            bool receivedPayload = false;
            while (true)
            {
                try
                {
                    if (segment.Done >= segmentLength)
                        return;

                    segment.InitializeReceivedBytes();
                    long rangeStart = segment.Start + segment.Done;

                    using var response = firstRange ?? await RequestRangeAsync(item, state, rangeStart, segment.End, cancellationToken);
                    firstRange = null;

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
                        writeback.Written(bufferedBytes);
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

                        if (!receivedPayload)
                        {
                            speedTracker.ObserveFirstBlock(bytesRead, Stopwatch.GetTimestamp());
                            receivedPayload = true;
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
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw;
                }
                catch (Exception ex) when (IsRangeNotSupported(ex))
                {
                    throw;
                }
                catch (IOException ex) when (IsOutOfSpace(ex))
                {
                    throw;
                }
                catch (Exception) when (failures < maxSegmentRetries - 1 && !writeback.Pending.IsFaulted)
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
