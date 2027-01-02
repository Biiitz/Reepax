using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.Services.Verification;
using Xunit;

namespace Reepax.Tests;

public sealed class LocalDownloadIntegrityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("LocalIntegrity_").FullName;

    [Theory]
    [InlineData(32, false)]
    [InlineData(64, false)]
    [InlineData(32, true)]
    [InlineData(64, true)]
    public async Task Metadata_HexEntityTag_DoesNotRejectValidDownloadedBytes(int length, bool weak)
    {
        byte[] data = Data(128 * 1024);
        var headers = new Dictionary<string, string> { ["ETag"] = (weak ? "W/" : "") + "\"" + new string('a', length) + "\"" };
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["payload.bin"] = data }, responseHeaders: headers);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var resolver = new LinkMetadataResolverService(client);
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        var item = Item(Path.Combine(_root, "payload.bin"), 0);
        item.DirectDownloadUrl = null;
        item.OriginalUrl = source.Url("payload.bin");
        int completed = 0;
        engine.DownloadCompleted += _ => Interlocked.Increment(ref completed);

        Assert.True(await resolver.ResolveItemMetadataAsync(item));
        Assert.Equal(data.Length, item.TotalBytes);
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Null(item.ExpectedChecksum);
        var verification = await ChecksumVerificationService.Instance.VerifyFileIntegrityAsync(item);
        Assert.True(verification.IsValid);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), verification.CalculatedChecksum);
        Assert.Equal(1, completed);
        Assert.True(source.Requests["payload.bin"] >= 2);
        Assert.False(File.Exists(item.SaveFilePath + ".part"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Metadata_GzipContentMd5_DoesNotRejectDecodedFile(bool supportsRanges)
    {
        byte[] data = Data(128 * 1024);
        using var encoded = new MemoryStream();
        using (var gzip = new GZipStream(encoded, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
        byte[] wireBytes = encoded.ToArray();
        var headers = new Dictionary<string, string>
        {
            ["Content-Encoding"] = "gzip",
            ["Content-MD5"] = Convert.ToBase64String(MD5.HashData(wireBytes))
        };
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["payload.bin"] = wireBytes },
            responseHeaders: headers, supportsRanges: supportsRanges);
        var item = Item(Path.Combine(_root, "payload.bin"), 0);
        item.DirectDownloadUrl = null;
        item.OriginalUrl = source.Url("payload.bin");
        var engine = new DownloadEngine { MaxConnectionsPerDownload = 1 };
        int completed = 0;
        engine.DownloadCompleted += _ => Interlocked.Increment(ref completed);

        Assert.True(await LinkMetadataResolverService.Instance.ResolveItemMetadataAsync(item).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(item.OriginalUrl, item.DirectDownloadUrl);
        Assert.Equal(2, source.Requests["payload.bin"]);
        long metadataSize = item.TotalBytes;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Null(item.ExpectedChecksum);
        Assert.Equal(0, metadataSize);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(1, completed);
        Assert.False(File.Exists(item.SaveFilePath + ".part"));
    }

    [Theory]
    [InlineData("content-md5", true)]
    [InlineData("content-md5", false)]
    [InlineData("repr-digest", true)]
    [InlineData("repr-digest", false)]
    [InlineData("existing", true)]
    [InlineData("existing", false)]
    public async Task Metadata_ExplicitChecksumsRemainAuthoritativeAndAreEnforced(string checksumSource, bool matching)
    {
        byte[] data = Data(128 * 1024);
        byte[] reference = matching ? data : new byte[] { 0 };
        string expected = Convert.ToHexString(checksumSource == "content-md5" ? MD5.HashData(reference) : SHA256.HashData(reference)).ToLowerInvariant();
        var headers = new Dictionary<string, string> { ["ETag"] = "\"" + new string('a', 64) + "\"" };
        if (checksumSource == "content-md5") headers["Content-MD5"] = Convert.ToBase64String(MD5.HashData(reference));
        else headers["Repr-Digest"] = "sha-256=:" + Convert.ToBase64String(SHA256.HashData(checksumSource == "repr-digest" ? reference : data)) + ":";
        if (checksumSource == "existing") headers["Content-MD5"] = Convert.ToBase64String(MD5.HashData(new byte[] { 9 }));
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["payload.bin"] = data }, responseHeaders: headers);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var resolver = LinkMetadataResolverService.Instance;
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        var item = Item(Path.Combine(_root, "payload.bin"), 0);
        item.DirectDownloadUrl = null;
        item.OriginalUrl = source.Url("payload.bin");
        if (checksumSource == "existing") item.ExpectedChecksum = expected;
        int completed = 0;
        engine.DownloadCompleted += _ => Interlocked.Increment(ref completed);

        Assert.True(await resolver.ResolveItemMetadataAsync(item));
        if (checksumSource != "repr-digest") Assert.Equal(expected, item.ExpectedChecksum);
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(expected, item.ExpectedChecksum, ignoreCase: true);
        Assert.Equal(matching ? DownloadStatus.Completed : DownloadStatus.Failed, item.Status);
        Assert.Equal(matching ? 1 : 0, completed);
        Assert.Equal(matching, File.Exists(item.SaveFilePath));
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath + (matching ? "" : ".part")));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public async Task Metadata_PersistedChecksumWithoutProvenance_IsPreserved(int length)
    {
        byte[] data = Data(4096);
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["payload.bin"] = data });
        var item = Item(Path.Combine(_root, "payload.bin"), 0);
        item.OriginalUrl = source.Url("payload.bin");
        item.DirectDownloadUrl = null;
        item.ExpectedChecksum = new string('b', length);
        var package = new DownloadPackage { Name = "Example collection", IsCustomName = true, SaveDirectory = _root, AutoPar2Repair = false };
        package.Items.Add(item);
        using var storage = new DownloadPersistenceService(Path.Combine(_root, "downloads.json"));
        storage.SaveDownloads(new[] { package }, sync: true);
        var restored = Assert.Single(Assert.Single(storage.LoadDownloads()).Items);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        Assert.True(await new LinkMetadataResolverService(client).ResolveItemMetadataAsync(restored));
        Assert.Equal(item.ExpectedChecksum, restored.ExpectedChecksum);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metadata_GzipMd5RequiresExplicitDiscardOfAnUnattributedChecksum(bool knownSource)
    {
        byte[] data = Data(128 * 1024);
        using var encoded = new MemoryStream();
        using (var gzip = new GZipStream(encoded, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
        byte[] wireBytes = encoded.ToArray();
        byte[] wireHash = MD5.HashData(wireBytes);
        string checksum = Convert.ToHexString(wireHash).ToLowerInvariant();
        var headers = new Dictionary<string, string>
        {
            ["Content-Encoding"] = "gzip",
            ["Content-MD5"] = Convert.ToBase64String(wireHash)
        };
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["payload.bin"] = wireBytes },
            responseHeaders: headers, supportsRanges: false);
        string path = Path.Combine(_root, "payload.bin");
        var item = Item(path, 0);
        item.OriginalUrl = item.DirectDownloadUrl = source.Url("payload.bin");
        item.ExpectedChecksum = checksum;
        if (!knownSource) item.ExpectedChecksumHasKnownSource = false;
        var package = new DownloadPackage { Name = "Sample", IsCustomName = true, SaveDirectory = _root, AutoPar2Repair = false };
        package.Items.Add(item);
        using var storage = new DownloadPersistenceService(Path.Combine(_root, "downloads.json"));
        storage.SaveDownloads(new[] { package }, sync: true);
        package = Assert.Single(storage.LoadDownloads());
        item = Assert.Single(package.Items);
        Assert.Equal(checksum, item.ExpectedChecksum);
        Assert.Equal(knownSource, item.ExpectedChecksumHasKnownSource);

        var queue = new QueueManager(subscribeToDownloadEvents: false);
        var engine = new DownloadEngine { MaxConnectionsPerDownload = 1 };
        int completed = 0;
        engine.DownloadCompleted += _ => completed++;
        try
        {
            queue.RetryItem(item);
            Assert.Equal(checksum, item.ExpectedChecksum);
            Assert.True(await LinkMetadataResolverService.Instance.ResolveItemMetadataAsync(item).WaitAsync(TimeSpan.FromSeconds(10)));
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(DownloadFailureKind.ChecksumMismatch, item.FailureDetails?.Kind);
            Assert.Equal(0, completed);
            Assert.False(File.Exists(path));
            Assert.Equal(data, File.ReadAllBytes(path + ".part"));

            storage.SaveDownloads([package], sync: true);
            package = Assert.Single(storage.LoadDownloads());
            item = Assert.Single(package.Items);
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.Equal(knownSource ? null : checksum, QueueManager.GetRetryableLegacyMd5(item));

            queue.RetryItemWithoutLegacyMd5(item, new string('0', 32));
            Assert.Equal(checksum, item.ExpectedChecksum);
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.Equal(data, File.ReadAllBytes(path + ".part"));

            if (knownSource)
            {
                queue.RetryItemWithoutLegacyMd5(item, checksum);
                Assert.Equal(checksum, item.ExpectedChecksum);
                Assert.Equal(DownloadStatus.Paused, item.Status);
                Assert.Equal(data, File.ReadAllBytes(path + ".part"));
                return;
            }

            using (File.Open(path + ".part", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                queue.RetryItemWithoutLegacyMd5(item, checksum);
                Assert.Equal(checksum, item.ExpectedChecksum);
                Assert.Equal(DownloadStatus.Failed, item.Status);
                Assert.True(item.FailureDetails?.RetryBlocked);
                Assert.Equal(checksum, QueueManager.GetRetryableLegacyMd5(item));
                Assert.Equal(data, File.ReadAllBytes(path + ".part"));
            }

            queue.RetryItemWithoutLegacyMd5(item, checksum);
            Assert.Equal(DownloadStatus.Queued, item.Status);
            Assert.Null(item.ExpectedChecksum);
            Assert.Null(item.RejectedFiles);
            Assert.False(File.Exists(path + ".part"));

            storage.SaveDownloads([package], sync: true);
            item = Assert.Single(Assert.Single(storage.LoadDownloads()).Items);
            Assert.Null(item.ExpectedChecksum);
            Assert.True(await LinkMetadataResolverService.Instance.ResolveItemMetadataAsync(item).WaitAsync(TimeSpan.FromSeconds(10)));
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Null(item.ExpectedChecksum);
            Assert.Equal(data, File.ReadAllBytes(path));
            Assert.Equal(1, completed);
            Assert.False(File.Exists(path + ".part"));
        }
        finally
        {
            queue.StopQueue();
            await engine.PauseAllAsync();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(LocalDownloadIntegrity.BlockSize - 1)]
    [InlineData(LocalDownloadIntegrity.BlockSize)]
    [InlineData(LocalDownloadIntegrity.BlockSize + 37)]
    public void WrittenBytes_RoundTripAcrossBlockBoundaries(int length)
    {
        byte[] data = Data(length);
        using var integrity = new LocalDownloadIntegrity();
        for (int offset = 0; offset < data.Length; offset += 913)
            integrity.Append(data.AsSpan(offset, Math.Min(913, data.Length - offset)));
        string path = Path.Combine(_root, "bytes.bin");
        File.WriteAllBytes(path, data);
        using var file = File.OpenRead(path);
        integrity.VerifyFile(file.SafeFileHandle, 0, CancellationToken.None);
        var snapshot = integrity.Snapshot();
        Assert.Equal(length, snapshot.Length);
        Assert.Equal((length + LocalDownloadIntegrity.BlockSize - 1) / LocalDownloadIntegrity.BlockSize, snapshot.Hashes.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LocalDownloadIntegrity.BlockSize - 1)]
    [InlineData(LocalDownloadIntegrity.BlockSize)]
    [InlineData(LocalDownloadIntegrity.BlockSize + 31)]
    public void ChangedByte_OnlyTrustsBlocksBeforeTheChange(int changedOffset)
    {
        byte[] data = Data(LocalDownloadIntegrity.BlockSize + 64);
        using var expected = new LocalDownloadIntegrity();
        expected.Append(data);
        data[changedOffset] ^= 0x80;
        string path = Path.Combine(_root, "changed.bin");
        File.WriteAllBytes(path, data);
        using var file = File.OpenRead(path);
        using var prefix = LocalDownloadIntegrity.ReadVerifiedPrefix(file.SafeFileHandle, 0, data.Length, expected.Snapshot().Hashes, CancellationToken.None);
        Assert.Equal((long)(changedOffset / LocalDownloadIntegrity.BlockSize) * LocalDownloadIntegrity.BlockSize, prefix.Snapshot().Length);
        Assert.Throws<InvalidDataException>(() => expected.VerifyFile(file.SafeFileHandle, 0, CancellationToken.None));
    }

    [Fact]
    public void VerifiedPartialBlock_CanBeContinuedWithoutChangingItsHash()
    {
        byte[] data = Data(LocalDownloadIntegrity.BlockSize + 137);
        using var first = new LocalDownloadIntegrity();
        first.Append(data.AsSpan(0, 137));
        string path = Path.Combine(_root, "partial.bin");
        File.WriteAllBytes(path, data.AsSpan(0, 137).ToArray());
        using var file = File.OpenRead(path);
        using var resumed = LocalDownloadIntegrity.ReadVerifiedPrefix(file.SafeFileHandle, 0, 137, first.Snapshot().Hashes, CancellationToken.None);
        resumed.Append(data.AsSpan(137));
        using var uninterrupted = new LocalDownloadIntegrity();
        uninterrupted.Append(data);
        Assert.Equal(uninterrupted.Snapshot().Hashes, resumed.Snapshot().Hashes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TruncationAndCancellation_AreNotAccepted(bool cancelled)
    {
        string path = Path.Combine(_root, "short.bin");
        File.WriteAllBytes(path, new byte[] { 1, 2 });
        using var expected = new LocalDownloadIntegrity();
        expected.Append(new byte[] { 1, 2, 3 });
        using var file = File.OpenRead(path);
        using var cancellation = new CancellationTokenSource();
        if (cancelled) cancellation.Cancel();
        if (cancelled)
            Assert.ThrowsAny<OperationCanceledException>(() => expected.VerifyFile(file.SafeFileHandle, 0, cancellation.Token));
        else
            Assert.Throws<InvalidDataException>(() => expected.VerifyFile(file.SafeFileHandle, 0, cancellation.Token));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, LocalDownloadIntegrity.BlockSize + 1)]
    [InlineData(4, 0)]
    [InlineData(4, LocalDownloadIntegrity.BlockSize + 1)]
    public async Task Resume_RepairsChangedLocalBytesAndCompletesExactly(int connections, int changedOffset)
    {
        byte[] data = Data(2 * LocalDownloadIntegrity.BlockSize + 128);
        string path = Path.Combine(_root, "resume.bin");
        int segmentCount = connections == 1 ? 1 : 4;
        var segments = Enumerable.Range(0, segmentCount).Select(index =>
        {
            int start = data.Length / segmentCount * index;
            int end = index == segmentCount - 1 ? data.Length - 1 : data.Length / segmentCount * (index + 1) - 1;
            using var hash = new LocalDownloadIntegrity();
            hash.Append(data.AsSpan(start, end - start + 1));
            return new { Start = (long)start, End = (long)end, Done = (long)(end - start + 1), LocalHashes = hash.Snapshot().Hashes };
        }).ToArray();
        File.WriteAllText(path + ".part.segments", JsonSerializer.Serialize(new { TotalBytes = data.Length, IsSequential = connections == 1, Segments = segments }));
        byte[] changed = data.ToArray();
        changed[changedOffset] ^= 1;
        File.WriteAllBytes(path + ".part", changed);
        int requests = 0;
        using var handler = new TestMockHttpMessageHandler((request, token) =>
        {
            Interlocked.Increment(ref requests);
            var range = request.Headers.Range?.Ranges.Single();
            long start = range?.From ?? 0;
            long end = range?.To ?? data.Length - 1;
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data.AsSpan((int)start, (int)(end - start + 1)).ToArray())
            };
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        var item = Item(path, data.Length);
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data));
        PartialDownloadFixture.Bind(item);
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(1, requests);
        Assert.Equal(data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".part.segments"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task WrongOriginalChecksum_DoesNotReplaceExistingFileOrAnnounceCompletion(int connections)
    {
        string path = Path.Combine(_root, "existing.bin");
        File.WriteAllText(path, "original content");
        byte[] data = Data(128 * 1024);
        if (connections > 1)
        {
            File.WriteAllBytes(path + ".part", new byte[data.Length]);
            File.WriteAllText(path + ".part.segments", JsonSerializer.Serialize(new
            {
                TotalBytes = data.Length,
                Segments = new[] { new { Start = 0, End = data.Length - 1, Done = 0 } }
            }));
        }
        using var handler = new TestMockHttpMessageHandler((request, token) =>
        {
            var response = new HttpResponseMessage(request.Headers.Range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data)
            };
            if (request.Headers.Range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, data.Length - 1, data.Length);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        var item = Item(path, data.Length);
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(new byte[] { 0 }));
        if (connections > 1) PartialDownloadFixture.Bind(item);
        int completed = 0;
        engine.DownloadCompleted += _ => completed++;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(0, completed);
        Assert.Equal("original content", File.ReadAllText(path));
        Assert.Equal(data, File.ReadAllBytes(path + ".part"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Duration_StartsOnFirstBodyBytesInsteadOfWaitingForTheTransfer(bool browserResponse)
    {
        byte[] data = Data(8192);
        using var body = new DurationGatedStream(data);
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.test/payload");
        response.Content.Headers.ContentLength = data.Length;
        using var handler = new TestMockHttpMessageHandler((_, _) => Task.FromResult(response));
        using var client = new HttpClient(handler);
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        var item = Item(Path.Combine(_root, "timed.bin"), data.Length);
        item.OriginalUrl = "https://example.test/payload";
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var package = new DownloadPackage { Name = "Sample" };
        package.Items.Add(item);
        Task transfer = browserResponse ? engine.StartBrowserResponseAsync(item, response) : engine.ResumeDownloadAsync(item);
        try
        {
            await body.WaitingForFirstRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            package.RecalculateAggregates(force: true);
            Assert.Null(item.CurrentSessionStartedAt);
            Assert.Null(item.StartedAt);
            Assert.Equal(TimeSpan.Zero, item.Duration);
            Assert.Null(package.CurrentSessionStartedAt);
            Assert.Equal(TimeSpan.Zero, package.Duration);
            body.ReleaseFirstRead.TrySetResult();
            await body.WaitingForNextRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
            package.RecalculateAggregates(force: true);
            Assert.NotNull(item.CurrentSessionStartedAt);
            Assert.NotNull(package.CurrentSessionStartedAt);
            body.ReleaseRemaining.TrySetResult();
            await transfer.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Equal(item.ExpectedChecksum, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(item.SaveFilePath!))).ToLowerInvariant());
        }
        finally
        {
            body.ReleaseFirstRead.TrySetResult();
            body.ReleaseRemaining.TrySetResult();
            await engine.PauseAllAsync();
            await transfer.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private sealed class DurationGatedStream(byte[] bytes) : MemoryStream(bytes)
    {
        internal TaskCompletionSource WaitingForFirstRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseFirstRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource WaitingForNextRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseRemaining { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                WaitingForFirstRead.TrySetResult();
                await ReleaseFirstRead.Task.WaitAsync(cancellationToken);
                return await base.ReadAsync(buffer[..Math.Min(128, buffer.Length)], cancellationToken);
            }
            WaitingForNextRead.TrySetResult();
            await ReleaseRemaining.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static DownloadItem Item(string path, long total) => new()
    {
        FileName = Path.GetFileName(path), SaveFilePath = path, DirectDownloadUrl = "https://example.test/payload",
        IsCustomName = true, TotalBytes = total, Status = DownloadStatus.Paused
    };

    private static byte[] Data(int length) => Enumerable.Range(0, length).Select(index => (byte)(index % 251 + 1)).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownLength_InterruptionCanResumeWithLocalVerification(bool damage)
    {
        byte[] data = Data(128 * 1024);
        string path = Path.Combine(_root, "unknown.bin");
        int requests = 0;
        using var handler = new TestMockHttpMessageHandler((request, token) =>
        {
            if (++requests == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream(data)) });
            long offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            Assert.Equal(damage ? 0 : 65536, offset);
            var response = new HttpResponseMessage(offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data.AsSpan((int)offset).ToArray())
            };
            if (offset > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, data.Length - 1, data.Length);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var engine = new DownloadEngine(client);
        var item = Item(path, 0);
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data));
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.True(File.Exists(path + ".part.segments"));
        if (damage)
        {
            using var file = File.OpenWrite(path + ".part");
            file.WriteByte(0);
        }
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(2, requests);
        Assert.Equal(data, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void IntegrityRetry_IsBoundedAndPreservesTheOriginalDestination(int attempts)
    {
        var settings = Reepax.Services.Storage.SettingsService.Instance.Settings;
        var audio = Services.Audio.AudioNotificationService.Instance;
        var previous = (settings.MaxAutoRetryOnCorruption, settings.EnableErrorSound, audio.NotificationRequestedForTesting);
        var sounds = new List<string>();
        string path = Path.Combine(_root, "retry.bin");
        File.WriteAllText(path, "original");
        File.WriteAllText(path + ".part", "corrupt");
        File.WriteAllText(path + ".part.segments", "checkpoint");
        try
        {
            settings.MaxAutoRetryOnCorruption = 3;
            settings.EnableErrorSound = true;
            audio.NotificationRequestedForTesting = (category, _) => sounds.Add(category);
            var queue = new QueueManager(subscribeToDownloadEvents: false);
            var item = Item(path, 7);
            item.RetryCount = attempts;
            queue.OnBackgroundDownloadFailed(item, new DownloadIntegrityException("Mismatch", new InvalidDataException()));
            Assert.Equal(attempts < 3 ? Array.Empty<string>() : new[] { "sounds_error" }, sounds);
            Assert.Equal(attempts < 3 ? DownloadStatus.Queued : DownloadStatus.Failed, item.Status);
            Assert.Equal(Math.Min(3, attempts + 1), item.RetryCount);
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Equal(attempts >= 3, File.Exists(path + ".part"));
            Assert.Equal(attempts >= 3, File.Exists(path + ".part.segments"));
        }
        finally
        {
            (settings.MaxAutoRetryOnCorruption, settings.EnableErrorSound, audio.NotificationRequestedForTesting) = previous;
        }
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("de", false)]
    [InlineData("de", true)]
    public void VerificationSummary_DistinguishesLocalHashesFromAnOriginalComparison(string language, bool original)
    {
        var localization = Reepax.Services.Localization.LocalizationService.Instance;
        string previousLanguage = localization.CurrentLanguage;
        try
        {
            localization.CurrentLanguage = language;
            string hash = new string('a', 64);
            var item = new DownloadItem { Status = DownloadStatus.Completed, CalculatedChecksum = hash, ExpectedChecksum = original ? "sha256:" + hash : null };
            string key = original ? "Integrity_OriginalChecksumMatched" : "Integrity_LocalFingerprintOnly";
            Assert.Contains(Reepax.Services.Localization.Loc.Get(key), item.ChecksumVerificationSummary);
            item.Status = DownloadStatus.Downloading;
            Assert.Null(item.CalculatedChecksum);
            Assert.Contains(Reepax.Services.Localization.Loc.Get("Integrity_NotChecked"), item.ChecksumVerificationSummary);
        }
        finally { localization.CurrentLanguage = previousLanguage; }
    }

    private sealed class InterruptedStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position >= 65536) throw new IOException("Transfer interrupted.");
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 65536 - (int)Position)], token);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
