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

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    internal TimeSpan SequentialProgressInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    internal async Task ExecuteSingleConnectionDownloadAsync(
        DownloadItem item,
        string tempFilePath,
        CancellationToken cancellationToken,
        byte[]? buffer = null)
        => await ExecuteSingleConnectionWithRetriesAsync(item, tempFilePath, cancellationToken, buffer, null);

    // Batch small network reads into larger writes without changing the quota or the network buffer.
    private static int SequentialFileBuffer(long size, int buffer) =>
        size >= 100L * 1024 * 1024 ? 1024 * 1024 : buffer;

    private async Task ExecuteSingleConnectionCoreAsync(
        DownloadItem item, string tempFilePath, CancellationToken cancellationToken,
        byte[]? buffer, SegmentFileState? checkpoint, bool restart = false)
    {
        var destinationPath = item.SaveFilePath;
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new InvalidOperationException("Destination path is not defined.");
        }

        bool fresh = NeedsNewPartial(item, tempFilePath, cancellationToken);
        long existingBytes = 0;
        if (!fresh && File.Exists(tempFilePath))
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
        // Keep the verified bytes protected from replacement until the resumed write takes over.
        bool completeCandidate = mayFinalizeFromDisk && existingBytes == expectedTotal;
        using var prefix = checkpoint != null && existingBytes > 0
            ? new FileStream(tempFilePath, FileMode.Open, completeCandidate ? FileAccess.Read : FileAccess.ReadWrite,
                FileShare.Read, SequentialFileBuffer(expectedTotal, DetermineBufferSize(expectedTotal)),
                FileOptions.Asynchronous | FileOptions.SequentialScan)
            : null;
        if (prefix != null)
        {
            var segment = checkpoint!.Segments[0];
            segment.Integrity = LocalDownloadIntegrity.ReadVerifiedPrefix(prefix.SafeFileHandle, 0, existingBytes, segment.LocalHashes, cancellationToken);
            segment.Done = existingBytes = segment.Integrity.Length;
        }

        // Finalize a fully committed transfer after a transient final move failure.
        if (mayFinalizeFromDisk && existingBytes > 0 && existingBytes == expectedTotal)
        {
            prefix?.Dispose();
            await FinalizeCompletedPartFileAsync(item, tempFilePath, destinationPath, existingBytes, expectedTotal, cancellationToken);
            return;
        }
        if (!canCombine) existingBytes = 0;
        if (existingBytes == 0 || completeCandidate) prefix?.Dispose();

        using var request = new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl);
        ApplyRequestHeaders(request, item);

        // Resume support with HTTP Range header
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
            ApplyRangeValidator(request, checkpoint);
        }

        using var response = await SendForHeadersAsync(request, cancellationToken);

        if (existingBytes > 0 &&
            ((response.IsSuccessStatusCode && HasEncodedContent(response)) || (checkpoint != null &&
                (response.StatusCode == HttpStatusCode.PreconditionFailed ||
                 (response.StatusCode == HttpStatusCode.PartialContent && !MatchesRepresentation(response, checkpoint, item))))))
        {
            response.Dispose();
            prefix?.Dispose();
            await ExecuteSingleConnectionCoreAsync(item, tempFilePath, cancellationToken, buffer, null, restart: true);
            return;
        }

        if (existingBytes > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            prefix?.Dispose();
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
        bool keepPrefix = effectiveInitialBytes > 0 && !completeCandidate && prefix != null;
        if (!keepPrefix) prefix?.Dispose();

        await ProcessResponseStreamAsync(item, response, tempFilePath, destinationPath, cancellationToken, effectiveInitialBytes, buffer,
            isPartial ? checkpoint : null, verifiedPrefix: keepPrefix ? prefix : null);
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
        BrowserPauseState? browserPause = null,
        FileStream? verifiedPrefix = null)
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
        requireNewPartial |= NeedsNewPartial(item, tempFilePath, cancellationToken);
        string? extractedFileName = ExtractContentDispositionFileName(response);

        if (!item.IsCustomName && !string.IsNullOrWhiteSpace(extractedFileName) && !string.Equals(item.FileName, extractedFileName, StringComparison.OrdinalIgnoreCase))
        {
            // Renaming releases the protected handle. Revalidate the prefix at the new path.
            verifiedPrefix?.Dispose();
            verifiedPrefix = null;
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
        // A single stream can use the regular transfer block even for a small file.
        if (browserPause == null && totalBytes >= 1024 * 1024)
            bufferSize = Math.Max(bufferSize, 256 * 1024);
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
                }
            }

            var fileStreamOptions = new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = browserPause == null ? FileShare.Read : FileShare.Read | FileShare.Delete,
                BufferSize = SequentialFileBuffer(totalBytes, bufferSize),
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };
            using var fileStream = verifiedPrefix ?? (requireNewPartial
                ? CreatePartial(item, tempFilePath, fileStreamOptions, checkpoint, cancellationToken)
                : new FileStream(tempFilePath, fileStreamOptions));
            if (!requireNewPartial)
            {
                CheckPartialHandle(item, fileStream);
                if (initialDownloadedBytes == 0 && checkpoint != null)
                    SaveSegmentState(item, checkpointPath, checkpoint, required: true);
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
            if (fileStream.Length < initialDownloadedBytes)
                throw new IOException("Partial file was shortened before resuming.");
            fileStream.SetLength(initialDownloadedBytes);
            item.PartFileLength = null;
            fileStream.Position = initialDownloadedBytes;
            if (!requireNewPartial && checkpoint == null && File.Exists(checkpointPath))
            {
                if (item.PartialFiles?.Checkpoint?.Matches(checkpointPath) != true) throw RejectPartialCollision(item);
                File.Delete(checkpointPath);
                item.PartialFiles = item.PartialFiles with { Checkpoint = null };
            }

            using var transferIntegrity = verifiedPrefix != null
                ? checkpoint!.Segments[0].Integrity!
                : LocalDownloadIntegrity.ReadVerifiedPrefix(fileStream.SafeFileHandle, 0,
                    initialDownloadedBytes, checkpoint?.Segments[0].LocalHashes, cancellationToken);
            if (transferIntegrity.Length != initialDownloadedBytes)
                throw new InvalidDataException("Partial file changed before resuming.");
            if (checkpoint != null && verifiedPrefix == null)
            {
                checkpoint.Segments[0].Integrity?.Dispose();
                checkpoint.Segments[0].Integrity = transferIntegrity;
            }

            long currentDownloaded = initialDownloadedBytes;
            bool responseComplete = false;
            long lastCheckpoint = Stopwatch.GetTimestamp();
            var writeback = new TransferWriteback(this, item, fileStream.SafeFileHandle, totalBytes - initialDownloadedBytes);
            var progress = new SequentialProgress(UiState(item), cancellationToken, initialDownloadedBytes,
                totalBytes, SequentialProgressInterval);

            async Task WaitForResumeAsync()
            {
                if (browserPause == null) return;
                bool wasPaused = browserPause.IsPaused;
                string previousPath = tempFilePath;
                await browserPause.WaitAsync(cancellationToken, async () =>
                {
                    // Acknowledging a pause permits moving the partial file and its sidecar.
                    await writeback.Pending;
                    item.RecordSessionDuration();
                    item.UpdateProgress(currentDownloaded, totalBytes, 0);
                    if (checkpoint != null)
                    {
                        checkpoint.Segments[0].Done = currentDownloaded;
                        SaveSegmentState(item, checkpointPath, checkpoint, dataFile: fileStream);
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
                if (wasPaused) progress.Reset(currentDownloaded);
            }

            // Dedicated throttler for "Paused" trickle mode (500 KB/s per download)
            var trickleThrottler = new BandwidthThrottler { MaxBytesPerSecond = 500 * 1024 };

            async Task CopyBodyAsync(Stream input, long? responseEnd)
            {
                int effectiveReadSize = buffer != null ? buffer.Length : bufferSize;
                while (true)
                {
                    if (browserPause != null) await WaitForResumeAsync();
                    int bytesRead = await ReadWithLimitAsync(item, input, rentedBuffer.AsMemory(0, effectiveReadSize),
                        trickleThrottler, 1, cancellationToken);

                    if (browserPause != null) await WaitForResumeAsync();
                    if (bytesRead <= 0)
                    {
                        break;
                    }
                    if (!cancellationToken.IsCancellationRequested && item.Status == DownloadStatus.Downloading)
                        item.StartDownloadSession();
                    if (responseEnd is long end && bytesRead > end - currentDownloaded)
                        throw new InvalidDataException("Server sent more bytes than the declared file size.");

                    await fileStream.WriteAsync(rentedBuffer.AsMemory(0, bytesRead), cancellationToken);
                    transferIntegrity.Append(rentedBuffer.AsSpan(0, bytesRead));
                    currentDownloaded += bytesRead;
                    long now = Stopwatch.GetTimestamp();
                    progress.Advance(currentDownloaded, now);

                    if (checkpoint != null && Stopwatch.GetElapsedTime(lastCheckpoint, now) >= CheckpointInterval &&
                        !writeback.CheckpointPending)
                    {
                        checkpoint.Segments[0].Done = currentDownloaded;
                        await fileStream.FlushAsync(cancellationToken);
                        if (writeback.TryCheckpoint(checkpointPath, checkpoint)) lastCheckpoint = now;
                    }
                    else writeback.Written(bytesRead);
                }
                if (responseEnd is long expected && currentDownloaded != expected)
                    throw new IOException($"Download was interrupted: Only {currentDownloaded} of {expected} bytes were transferred.");
            }

            try
            {
                await CopyBodyAsync(contentStream, expectedEnd);

                // A server can cap an open-ended range. Continue only after a clean EOF,
                // keeping the verified prefix locked and hashing each byte just once.
                while (initialDownloadedBytes > 0 && currentDownloaded < totalBytes && contentRange != null &&
                       browserPause == null && CanCombineResponses(item, checkpoint?.EntityTag))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var next = await RequestRangeAsync(item, checkpoint, currentDownloaded, null, cancellationToken);
                    if (next.StatusCode is HttpStatusCode.OK or HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable)
                        throw new RepresentationChangedException();
                    next.EnsureSuccessStatusCode();
                    if (next.StatusCode != HttpStatusCode.PartialContent || HasEncodedContent(next))
                        throw new InvalidDataException("Expected an unencoded byte range.");
                    if (checkpoint != null && !MatchesRepresentation(next, checkpoint, item))
                        throw new RepresentationChangedException();
                    var range = ValidateContentRange(next, currentDownloaded, totalBytes);
                    ApplyResponseDigest(next, item);
                    using var input = new NetworkReadTimeoutStream(await next.Content.ReadAsStreamAsync(cancellationToken),
                        NetworkReadTimeout, cancellationToken);
                    await CopyBodyAsync(input, checked(range.To!.Value + 1));
                }

                if (totalBytes > 0 && currentDownloaded != totalBytes)
                    throw new IOException($"Download was interrupted: Only {currentDownloaded} of {totalBytes} bytes were transferred.");
                await progress.StopAsync();
                EndPayload(item, cancellationToken);
                await writeback.Pending;
                await transferIntegrity.FlushAndVerifyAsync(fileStream, currentDownloaded, cancellationToken);
                if (!requireNewPartial) SegmentAllocation.Finish(fileStream.SafeFileHandle, currentDownloaded);
                responseComplete = true;
            }
            finally
            {
                await progress.StopAsync();
                if (browserPause != null && !string.IsNullOrWhiteSpace(item.SaveFilePath))
                {
                    finalFilePath = item.SaveFilePath;
                    tempFilePath = finalFilePath + ".part";
                    checkpointPath = tempFilePath + ".segments";
                }
                if (checkpoint != null) checkpoint.Segments[0].Done = currentDownloaded;
                await writeback.FinishAsync(tempFilePath, fileStream, checkpoint,
                    checkOwnership: browserPause != null, verified: responseComplete);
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
                if (item.PartialFiles?.Matches(item, tempFilePath) != true) throw RejectPartialCollision(item);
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
                SaveSegmentState(item, checkpointPath, checkpoint);
            }

            if (browserPause != null) await browserPause.WaitAsync(cancellationToken);
            try
            {
                await FinalizeCompletedPartFileAsync(item, tempFilePath, finalFilePath, currentDownloaded, totalBytes, cancellationToken, browserPause);
            }
            catch (DownloadDestinationExistsException) when (checkpoint == null && currentDownloaded > 0 &&
                item.PartialFiles?.Matches(item, tempFilePath) == true)
            {
                // Decoded bytes cannot resume by range, but a verified complete response can be published locally.
                var complete = CreateSegments(currentDownloaded, 1);
                complete.IsSequential = true;
                complete.ResponseCompleted = true;
                complete.SourceKey = sourceKey ?? GetSourceKey(item);
                complete.Segments[0].Integrity = transferIntegrity;
                SaveSegmentState(item, checkpointPath, complete, createNew: true);
                throw;
            }
        }
        finally
        {
            if (buffer == null)
            {
                ArrayPool<byte>.Shared.Return(rentedBuffer);
            }
        }
    }
}
