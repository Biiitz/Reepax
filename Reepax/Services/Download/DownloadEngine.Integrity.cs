using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.Services.Download;

public partial class DownloadEngine
{
    internal static Action<string>? CheckpointPublished { get; set; }
    internal Action<string, string> ReplaceCheckpointFile { get; init; } =
        static (staging, path) => File.Replace(staging, path, null);

    private sealed class RepresentationChangedException : IOException
    {
        internal RepresentationChangedException() : base("The remote file version changed.") { }
    }

    private static string GetSourceKey(DownloadItem item) => GetSourceKey(item.DirectDownloadUrl!);

    private static string GetSourceKey(string url) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(new Uri(url, UriKind.Absolute)
            .GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped))));

    private static string GetResponseSourceKey(HttpResponseMessage response, string requestSourceKey) =>
        response.RequestMessage?.RequestUri is { IsAbsoluteUri: true, Scheme: "http" or "https" } address
            ? GetSourceKey(address.AbsoluteUri)
            : requestSourceKey;

    internal static bool HasMatchingSourceCheckpoint(string filePath, string? directUrl)
    {
        if (!Uri.TryCreate(directUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        var checkpoint = LoadSegmentState(filePath + ".part.segments");
        return checkpoint?.SourceKey != null && string.Equals(checkpoint.SourceKey, GetSourceKey(directUrl!), StringComparison.Ordinal);
    }

    private static string? GetStrongEntityTag(HttpResponseMessage response) =>
        response.Headers.ETag is { IsWeak: false } tag ? tag.ToString() : null;

    private static bool CanCombineResponses(DownloadItem item, string? entityTag) =>
        entityTag != null || !string.IsNullOrWhiteSpace(item.ExpectedChecksum);

    private static bool MatchesSource(DownloadItem item, SegmentFileState state) =>
        state.SourceKey == null || string.Equals(state.SourceKey, GetSourceKey(item), StringComparison.Ordinal);

    private static void ApplyRangeValidator(HttpRequestMessage request, SegmentFileState? state)
    {
        if (state?.EntityTag != null)
            request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(state.EntityTag));
    }

    private static bool MatchesRepresentation(HttpResponseMessage response, SegmentFileState state, DownloadItem item) =>
        state.EntityTag == null ||
        (string.Equals(state.EntityTag, GetStrongEntityTag(response), StringComparison.Ordinal) &&
         (!string.IsNullOrWhiteSpace(item.ExpectedChecksum) ||
          string.Equals(GetResponseSourceKey(response, state.SourceKey!),
              state.ResponseSourceKey ?? state.SourceKey, StringComparison.Ordinal)));

    private static bool HasEncodedContent(HttpResponseMessage response) =>
        response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static async Task<Stream> DecodeContentAsync(Stream stream, HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            foreach (var encoding in response.Content.Headers.ContentEncoding.Reverse())
            {
                if (encoding.Equals("deflate", StringComparison.OrdinalIgnoreCase))
                {
                    var prefix = new byte[2];
                    int count = 0;
                    while (count < prefix.Length)
                    {
                        int read = await stream.ReadAsync(prefix.AsMemory(count), token);
                        if (read == 0) break;
                        count += read;
                    }
                    bool wrapped = count == 2 && (prefix[0] & 15) == 8 && ((prefix[0] << 8) + prefix[1]) % 31 == 0;
                    var input = new PrefixReadStream(prefix.AsMemory(0, count), stream);
                    stream = wrapped ? new ZLibStream(input, CompressionMode.Decompress) : new DeflateStream(input, CompressionMode.Decompress);
                    continue;
                }
                stream = encoding.ToLowerInvariant() switch
                {
                    "gzip" => new GZipStream(stream, CompressionMode.Decompress),
                    "br" => new BrotliStream(stream, CompressionMode.Decompress),
                    "identity" => stream,
                    _ => throw new InvalidDataException("Unsupported download content encoding.")
                };
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class PrefixReadStream(ReadOnlyMemory<byte> prefix, Stream remainder) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_position >= prefix.Length) return remainder.Read(buffer);
            int count = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _position < prefix.Length ? ValueTask.FromResult(Read(buffer.Span)) : remainder.ReadAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) remainder.Dispose();
            base.Dispose(disposing);
        }
    }

    private static readonly Regex Sha256DigestMember = new(
        @"^sha-256\s*=\s*:([A-Za-z0-9+/]+={0,2}):(?:\s*;.*)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static void ApplyResponseDigest(HttpResponseMessage response, DownloadItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.ExpectedChecksum) || HasEncodedContent(response)) return;
        string? digest = ReadSha256Digest(response, "Repr-Digest");
        if (digest == null && response.StatusCode == HttpStatusCode.OK)
            digest = ReadSha256Digest(response, "Content-Digest");
        if (digest == null) return;
        SafeInvoke(() =>
        {
            if (string.IsNullOrWhiteSpace(item.ExpectedChecksum)) item.ExpectedChecksum = digest;
        });
    }

    private static string? ReadSha256Digest(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues(name, out var values) &&
            !response.Content.Headers.TryGetValues(name, out values)) return null;
        string? result = null;
        foreach (var member in values.SelectMany(value => value.Split(',')))
        {
            var match = Sha256DigestMember.Match(member.Trim());
            if (!match.Success) continue;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(match.Groups[1].Value); }
            catch (FormatException) { continue; }
            if (bytes.Length != 32) continue;
            string candidate = Convert.ToHexString(bytes);
            if (result != null && !string.Equals(result, candidate, StringComparison.Ordinal))
                throw new InvalidDataException("Conflicting SHA-256 response digests.");
            result = candidate;
        }
        return result;
    }

    private sealed class SegmentIntegrityLifetime(System.Collections.Generic.List<SegmentState> segments) : IDisposable
    {
        public void Dispose()
        {
            foreach (var segment in segments) segment.Integrity?.Dispose();
        }
    }

    private static SegmentFileState SnapshotState(SegmentFileState state)
    {
        var segments = state.Segments.Select(segment =>
        {
            var local = segment.Integrity?.Snapshot();
            long committed = local?.Length ?? segment.Done;
            return new SegmentState
            {
                Start = segment.Start, End = state.IsUnknownLength ? Math.Max(1, committed) - 1 : segment.End,
                Done = committed, LocalHashes = local?.Hashes ?? segment.LocalHashes,
                ResponseCompleted = segment.ResponseCompleted && committed == segment.End - segment.Start + 1
            };
        }).ToList();
        return new SegmentFileState
        {
            TotalBytes = state.IsUnknownLength ? Math.Max(1, segments[0].Done) : state.TotalBytes,
            IsUnknownLength = state.IsUnknownLength,
            IsSequential = state.IsSequential,
            ResponseCompleted = state.ResponseCompleted,
            EntityTag = state.EntityTag,
            SourceKey = state.SourceKey,
            ResponseSourceKey = state.ResponseSourceKey,
            Segments = segments
        };
    }

    private static void PreparePartial(DownloadItem item, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(item.SaveFilePath)) return;
        var path = item.SaveFilePath + ".part";
        if (item.PartialFiles == null || (!Path.Exists(path) && !Path.Exists(path + ".segments")))
            item.PartialFiles = new(item.Id, null, null);
        NeedsNewPartial(item, path, token);
    }

    private static bool NeedsNewPartial(DownloadItem item, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.PartialFiles is { Data: not null } files)
        {
            if (!files.Matches(item, path)) throw RejectPartialCollision(item);
            return false;
        }
        if (Path.Exists(path) || Path.Exists(path + ".segments")) throw RejectPartialCollision(item);
        return true;
    }

    private static void CheckPartialHandle(DownloadItem item, FileStream file)
    {
        if (item.PartialFiles?.Data != PartialFileId.Read(file.SafeFileHandle))
            throw RejectPartialCollision(item);
    }

    private static DownloadDestinationExistsException RejectPartialCollision(DownloadItem item)
    {
        // A replaced file does not invalidate the identity of its untouched sibling.
        item.PartFileLength = null;
        item.DownloadedBytes = 0;
        item.ProgressPercentage = 0;
        item.RejectedFiles = new RejectedDownloadFiles { PartialCollision = true };
        return new DownloadDestinationExistsException();
    }

    private FileStream CreatePartial(DownloadItem item, string path, FileStreamOptions options,
        SegmentFileState? checkpoint, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Path.Exists(path + ".segments")) throw RejectPartialCollision(item);
        options.Mode = FileMode.CreateNew;
        FileStream file;
        try { file = new FileStream(path, options); }
        catch (IOException) when (Path.Exists(path)) { throw RejectPartialCollision(item); }
        try
        {
            item.PartialFiles = new(item.Id, PartialFileId.Read(file.SafeFileHandle), null);
            if (checkpoint != null)
                SaveSegmentState(item, path + ".segments", checkpoint, required: true, createNew: true);
            return file;
        }
        catch
        {
            using (file)
            {
                bool collision = Path.Exists(path + ".segments");
                item.RejectedFiles = new RejectedDownloadFiles
                {
                    Data = RejectedDownloadFiles.ReadIdentity(file.SafeFileHandle), PartialCollision = collision
                };
                if (collision) throw new DownloadDestinationExistsException();
            }
            throw;
        }
    }

    private void SaveSegmentState(DownloadItem item, string path, SegmentFileState state, bool required = false,
        FileStream? dataFile = null, bool createNew = false)
    {
        // A metadata replacement can be optional. Failing to persist the payload is never optional.
        if (dataFile != null)
        {
            dataFile.Flush();
            FlushDataToDisk(dataFile.SafeFileHandle);
        }
        WriteCheckpoint(item, path, SnapshotState(state), required, createNew);
    }

    private void WriteCheckpoint(DownloadItem item, string path, SegmentFileState snapshot, bool required, bool createNew = false)
    {
        string stagingPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var files = item.PartialFiles ?? throw RejectPartialCollision(item);
            using (var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // A crash can leave the queue one or more checkpoint replacements behind.
                snapshot.Files = files with { Checkpoint = PartialFileId.Read(staging.SafeFileHandle) };
                JsonSerializer.Serialize(staging, snapshot);
                staging.Flush(flushToDisk: true);
            }
            if (!createNew && File.Exists(path))
                ReplaceCheckpointWithRetry(item, stagingPath, path);
            else File.Move(stagingPath, path);
            item.PartialFiles = snapshot.Files;
            CheckpointPublished?.Invoke(path);
        }
        catch (DownloadDestinationExistsException) { throw; }
        catch when (!required) { }
        finally { try { File.Delete(stagingPath); } catch when (!required) { } }
    }

    private void ReplaceCheckpointWithRetry(DownloadItem item, string stagingPath, string path)
    {
        // ERROR_UNABLE_TO_REMOVE_REPLACED leaves both names intact. Reuse the flushed snapshot.
        const int unableToRemoveReplaced = unchecked((int)0x80070497);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (item.PartialFiles?.Checkpoint?.Matches(path) != true) throw RejectPartialCollision(item);
                ReplaceCheckpointFile(stagingPath, path);
                return;
            }
            catch (IOException ex) when (ex.HResult == unableToRemoveReplaced && attempt < 4)
            {
                Thread.Sleep(10 * attempt);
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
            if (item.PartialFiles?.Matches(item, tempFilePath) != true) throw RejectPartialCollision(item);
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
            // Creation time can change on rename. Read the original handle after publication.
            using var source = SettingsService.Instance.Settings.EnableChecksumVerification
                ? File.OpenHandle(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                : null;
            // Publication must never replace a file created by another download or application.
            if (item.PartialFiles?.Matches(item, tempFilePath) != true) throw RejectPartialCollision(item);
            File.Move(tempFilePath, actualFinalPath, overwrite: false);
            item.PartFileLength = null;
            item.PendingVerification = source == null ? null
                : new PendingDownloadVerification(RejectedDownloadFiles.ReadIdentity(source), item.RetryCount);
        }
        catch (IOException ex) when (ex is not DownloadDestinationExistsException && Path.Exists(actualFinalPath))
        {
            throw new DownloadDestinationExistsException();
        }
        string checkpointPath = tempFilePath + ".segments";
        if (item.PartialFiles.Checkpoint?.Matches(checkpointPath) == true)
            Extractor.ArchiveExtractionService.DeleteOrMoveToTemp(checkpointPath);
        item.PartialFiles = null;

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
}
