using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Verification;
using Xunit;

namespace Reepax.Tests;

public class DownloadReliabilityTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("TransferReliability_");
    private static byte[] Payload(int seed, int count = 128 * 1024) =>
        Enumerable.Range(0, count).Select(i => (byte)((i * 17L + seed) % 251)).ToArray();

    private DownloadItem CreateItem() => new()
    {
        FileName = "payload.bin", SaveFilePath = Path.Combine(_directory.FullName, "payload.bin"),
        DirectDownloadUrl = "https://example.com/payload.bin", IsCustomName = true, Status = DownloadStatus.Paused
    };

    private static HttpResponseMessage Response(byte[] data, long? from = null, long? to = null, string? tag = null)
    {
        long start = from ?? 0;
        long end = to ?? data.Length - 1;
        var response = new HttpResponseMessage(from.HasValue ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data.AsSpan((int)start, (int)(end - start + 1)).ToArray())
        };
        if (from.HasValue) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
        if (tag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(tag);
        return response;
    }

    private static string Digest(byte[] data) => "sha-256=:" + Convert.ToBase64String(SHA256.HashData(data)) + ":";

    [Theory]
    [InlineData("same")]
    [InlineData("changed-full")]
    [InlineData("changed-partial")]
    [InlineData("missing-tag")]
    [InlineData("different-source")]
    [InlineData("same-redirect")]
    [InlineData("different-redirect")]
    [InlineData("uncommitted-tail")]
    public async Task SequentialResume_UsesPersistedVersionAndNeverMixesRepresentations(string scenario)
    {
        var oldData = Payload(3);
        var newData = Payload(71);
        var item = CreateItem();
        bool redirect = scenario is "same-redirect" or "different-redirect";
        using var pausedStream = new PausingStream(oldData);
        using (var firstClient = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            if (redirect && request.RequestUri!.AbsolutePath == "/payload.bin")
                return Task.FromResult(RedirectTo("/first.bin"));
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pausedStream) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        }))))
        {
            var firstEngine = new DownloadEngine(firstClient);
            Task first = firstEngine.ResumeDownloadAsync(item);
            try { await pausedStream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { await firstEngine.PauseAllAsync(); await first.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        Assert.Equal(DownloadStatus.Paused, item.Status);
        string partPath = item.SaveFilePath + ".part";
        using var checkpoint = JsonDocument.Parse(File.ReadAllText(partPath + ".segments"));
        Assert.True(checkpoint.RootElement.GetProperty("IsSequential").GetBoolean());
        long committed = checkpoint.RootElement.GetProperty("Segments")[0].GetProperty("Done").GetInt64();
        Assert.Equal(new FileInfo(partPath).Length, committed);
        Assert.Equal(committed, DownloadPersistenceService.GetSegmentedDownloadedBytes(item.SaveFilePath));
        Assert.DoesNotContain("example.com", checkpoint.RootElement.GetRawText());
        if (scenario == "different-source") item.DirectDownloadUrl = "https://example.com/other.bin";
        if (scenario == "uncommitted-tail")
        {
            using var tail = new FileStream(partPath, FileMode.Append, FileAccess.Write);
            tail.Write(new byte[] { 255, 255, 255 });
        }
        bool changed = scenario is not ("same" or "same-redirect" or "uncommitted-tail");
        byte[] expected = changed ? newData : oldData;
        int requests = 0;
        using var client = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            if (redirect && request.RequestUri!.AbsolutePath == "/payload.bin")
                return Task.FromResult(RedirectTo(changed ? "/second.bin" : "/first.bin"));
            Interlocked.Increment(ref requests);
            var range = request.Headers.Range?.Ranges.Single();
            if (range != null)
            {
                Assert.Equal(committed, range.From);
                Assert.Equal("\"v1\"", request.Headers.IfRange?.EntityTag?.ToString());
                Assert.NotEqual("different-source", scenario);
                if (scenario == "changed-full") return Task.FromResult(Response(expected, tag: "\"v2\""));
                return Task.FromResult(Response(expected, range.From,
                    tag: scenario == "missing-tag" ? null : changed && scenario != "different-redirect" ? "\"v2\"" : "\"v1\""));
            }
            Assert.Null(request.Headers.IfRange);
            return Task.FromResult(Response(expected, tag: "\"v2\""));
        })));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(expected, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(scenario is "changed-partial" or "missing-tag" or "different-redirect" ? 2 : 1, requests);
        Assert.False(File.Exists(partPath));
        Assert.False(File.Exists(partPath + ".segments"));
        Assert.Empty(_directory.GetFiles("*.tmp"));
    }

    private static HttpResponseMessage RedirectTo(string path)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
        response.Headers.Location = new Uri(path, UriKind.Relative);
        return response;
    }

    [Fact]
    public async Task SegmentedTransfer_DoesNotShareAnETagAcrossRedirectTargets()
    {
        byte[] original = Payload(3, 8 * 1024 * 1024);
        byte[] current = Payload(71, original.Length);
        var item = CreateItem();
        int fullRequests = 0;
        using var client = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/payload.bin") return Task.FromResult(RedirectTo(range?.From == 0 ? "/first.bin" : "/second.bin"));
            if (range == null) Interlocked.Increment(ref fullRequests);
            return Task.FromResult(Response(path == "/first.bin" ? original : current, range?.From, range?.To, "\"v1\""));
        })));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 4 };
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(current, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(1, fullRequests);
        Assert.False(File.Exists(item.SaveFilePath + ".part"));
        Assert.False(File.Exists(item.SaveFilePath + ".part.segments"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequentialResume_WithoutETagRequiresAWholeFileChecksum(bool hasChecksum)
    {
        var original = Payload(3);
        var current = hasChecksum ? original : Payload(71);
        var item = CreateItem();
        if (hasChecksum) item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(current));
        using var stream = new PausingStream(original);
        using (var firstClient = new HttpClient(new TestMockHttpMessageHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }))))
        {
            var firstEngine = new DownloadEngine(firstClient);
            Task transfer = firstEngine.ResumeDownloadAsync(item);
            try { await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { await firstEngine.PauseAllAsync(); await transfer.WaitAsync(TimeSpan.FromSeconds(10)); }
        }

        string part = item.SaveFilePath + ".part";
        long committed = DownloadPersistenceService.GetSegmentedDownloadedBytes(item.SaveFilePath)!.Value;
        Assert.InRange(committed, 1, original.Length - 1);
        Assert.Equal(original[..(int)committed], File.ReadAllBytes(part));
        var ranges = new List<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            ranges.Add(range?.From);
            return Task.FromResult(Response(current, range?.From, range?.To));
        }));
        var engine = new DownloadEngine(client);
        int completions = 0;
        engine.DownloadCompleted += _ => completions++;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(current, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(hasChecksum ? committed : null, Assert.Single(ranges));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(1, completions);
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part + ".segments"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SegmentedTransfer_WithoutETagRequiresAWholeFileChecksum(bool saved, bool hasChecksum)
    {
        var original = Payload(3, 8 * 1024 * 1024);
        var current = hasChecksum ? original : Payload(71, original.Length);
        var item = CreateItem();
        if (hasChecksum) item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(current));
        string part = item.SaveFilePath + ".part";
        int half = original.Length / 2;
        if (saved)
        {
            var bytes = new byte[original.Length];
            original.AsSpan(0, half).CopyTo(bytes);
            File.WriteAllBytes(part, bytes);
            File.WriteAllText(part + ".segments", JsonSerializer.Serialize(new
            {
                TotalBytes = original.Length,
                Segments = new[]
                {
                    new { Start = 0, End = half - 1, Done = half },
                    new { Start = half, End = original.Length - 1, Done = 0 }
                }
            }));
            PartialDownloadFixture.Bind(item);
        }

        var ranges = new System.Collections.Concurrent.ConcurrentBag<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            ranges.Add(range?.From);
            var bytes = range?.From == 0 ? original : current;
            return Task.FromResult(Response(bytes, range?.From, range?.To));
        }));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 4 };
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(current, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(saved ? new long?[] { hasChecksum ? half : null } : [null, 0], ranges.OrderBy(value => value).ToArray());
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part + ".segments"));
    }

    [Fact]
    public async Task SequentialResume_When416ReportsAShorterRepresentation_RestartsFromZero()
    {
        var original = Payload(3);
        var current = Payload(71, 8192);
        var item = CreateItem();
        using var stream = new PausingStream(original);
        using (var firstClient = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Headers.ETag = EntityTagHeaderValue.Parse("\"v1\"");
            return Task.FromResult(response);
        })))
        {
            var firstEngine = new DownloadEngine(firstClient);
            Task transfer = firstEngine.ResumeDownloadAsync(item);
            try { await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { await firstEngine.PauseAllAsync(); await transfer.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        Assert.Equal(current.Length, DownloadPersistenceService.GetSegmentedDownloadedBytes(item.SaveFilePath));
        var ranges = new List<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            ranges.Add(range?.From);
            if (range == null) return Task.FromResult(Response(current, tag: "\"v2\""));
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(current.Length);
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(current, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(new long?[] { current.Length, null }, ranges);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.False(File.Exists(item.SaveFilePath + ".part.segments"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SegmentedTransfer_WhenVersionChanges_CancelsPeersAndRestartsCleanly(bool preconditionFailure)
    {
        var data = Payload(91, 8 * 1024 * 1024 + 123);
        var item = CreateItem();
        int fullRequests = 0;
        int conditionalRequests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            if (range?.From == 0 && range.To == 0) return Task.FromResult(Response(data, 0, 0, "\"v1\""));
            if (range != null)
            {
                Assert.Equal("\"v1\"", request.Headers.IfRange?.EntityTag?.ToString());
                Interlocked.Increment(ref conditionalRequests);
                return Task.FromResult(preconditionFailure ? new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
                    : Response(data, range.From, range.To, "\"v2\""));
            }
            Interlocked.Increment(ref fullRequests);
            return Task.FromResult(Response(data, tag: "\"v2\""));
        }));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 4 };
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(1, fullRequests);
        Assert.InRange(conditionalRequests, 1, 4);
        Assert.Equal(0, engine.ActiveDownloadsCount);
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task FailedCheckpointReplacement_PreservesThePreviousSnapshotAndCleansStagingFiles()
    {
        var data = Payload(13);
        var item = CreateItem();
        using var stream = new PausingStream(data);
        using var firstClient = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(firstClient);
        Task download = engine.ResumeDownloadAsync(item);
        string statePath = item.SaveFilePath + ".part.segments";
        byte[] before;
        try
        {
            await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            before = File.ReadAllBytes(statePath);
            using var replacementLock = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await engine.PauseAllAsync();
            await download.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(before, File.ReadAllBytes(statePath));
            Assert.Empty(_directory.GetFiles("*.tmp"));
        }
        finally { await engine.PauseAllAsync(); await download.WaitAsync(TimeSpan.FromSeconds(10)); }
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            return Task.FromResult(Response(data, range?.From, range?.To, "\"v1\""));
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData("Repr-Digest", false)]
    [InlineData("Content-Digest", false)]
    [InlineData("Repr-Digest", true)]
    [InlineData("Content-Digest", true)]
    public async Task ResponseDigests_UseWholeFileHashesAndNeverTreatPartialContentHashesAsWholeFileHashes(string header, bool partial)
    {
        var data = Payload(29);
        var item = CreateItem();
        if (partial) await SaveVersionedPrefixAsync(item, data, 17);
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = request.Headers.Range?.Ranges.Single();
            Assert.Equal(partial ? 17L : null, range?.From);
            var response = Response(data, range?.From, tag: "\"v1\"");
            response.Headers.TryAddWithoutValidation(header, Digest(header == "Content-Digest" && partial ? data.Skip(17).ToArray() : data));
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(header == "Content-Digest" && partial ? null : Convert.ToHexString(SHA256.HashData(data)), item.ExpectedChecksum);
        Assert.True((await ChecksumVerificationService.Instance.VerifyFileIntegrityAsync(item)).IsValid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerDigest_IntegratesWithCompletionVerificationAndPreservesExplicitChecksums(bool explicitChecksum)
    {
        var data = Payload(43);
        var item = CreateItem();
        string correctHash = Convert.ToHexString(SHA256.HashData(data));
        if (explicitChecksum) item.ExpectedChecksum = correctHash;
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = Response(data);
            response.Headers.TryAddWithoutValidation("Repr-Digest", Digest(Payload(44)));
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item);
        if (!explicitChecksum)
        {
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.False(item.IsReadyForPostProcessing);
            Assert.False(File.Exists(item.SaveFilePath));
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath + ".part"));
            return;
        }
        var settings = SettingsService.Instance.Settings;
        bool previousVerification = settings.EnableChecksumVerification;
        int previousRetries = settings.MaxAutoRetryOnCorruption;
        var queue = new QueueManager(subscribeToDownloadEvents: false);
        var package = new DownloadPackage { AutoPar2Repair = false, IsCustomName = true };
        package.Items.Add(item);
        queue.Packages.Add(package);
        try
        {
            settings.EnableChecksumVerification = true;
            settings.MaxAutoRetryOnCorruption = 0;
            await queue.HandleDownloadCompleted(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(explicitChecksum ? DownloadStatus.Completed : DownloadStatus.Failed, item.Status);
            Assert.Equal(explicitChecksum, item.IsReadyForPostProcessing);
            Assert.Equal(explicitChecksum, package.AreDownloadsCompleted);
            if (explicitChecksum) Assert.Equal(correctHash, item.ExpectedChecksum);
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        }
        finally
        {
            settings.EnableChecksumVerification = previousVerification;
            settings.MaxAutoRetryOnCorruption = previousRetries;
        }
    }

    [Theory]
    [InlineData(false, "gzip")]
    [InlineData(true, "gzip")]
    [InlineData(false, "deflate")]
    [InlineData(true, "raw-deflate")]
    [InlineData(false, "br")]
    public async Task EncodedResponses_AreDecodedAsWholeFilesAndNeverAppendedToDecodedPrefixes(bool resume, string encoding)
    {
        var data = Payload(67);
        var item = CreateItem();
        if (resume) await SaveVersionedPrefixAsync(item, data, 17);
        using var encoded = new MemoryStream();
        using (Stream compressor = encoding switch
        {
            "deflate" => new ZLibStream(encoded, CompressionLevel.Fastest, leaveOpen: true),
            "raw-deflate" => new DeflateStream(encoded, CompressionLevel.Fastest, leaveOpen: true),
            "br" => new BrotliStream(encoded, CompressionLevel.Fastest, leaveOpen: true),
            _ => new GZipStream(encoded, CompressionLevel.Fastest, leaveOpen: true)
        }) compressor.Write(data);
        byte[] compressed = encoded.ToArray();
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            Interlocked.Increment(ref requests);
            Assert.Equal("identity", Assert.Single(request.Headers.AcceptEncoding).Value);
            var response = new HttpResponseMessage(request.Headers.Range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(compressed)
            };
            response.Content.Headers.ContentEncoding.Add(encoding == "raw-deflate" ? "deflate" : encoding);
            response.Headers.TryAddWithoutValidation("Repr-Digest", Digest(compressed));
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Null(item.ExpectedChecksum);
        Assert.Equal(resume ? 2 : 1, requests);
    }

    [Fact]
    public async Task DefaultHttpClient_RequestsIdentityAndPreservesVisibleEncodingForIntegrityDecisions()
    {
        var data = Payload(83);
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
        byte[] body = compressed.ToArray();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<string?> server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellation.Token);
            using var network = connection.GetStream();
            using var reader = new StreamReader(network, Encoding.ASCII, false, 1024, leaveOpen: true);
            string? encoding = null;
            for (int i = 0; i < 128; i++)
            {
                string? line = await reader.ReadLineAsync(cancellation.Token);
                if (string.IsNullOrEmpty(line)) break;
                if (line.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase)) encoding = line.Split(':', 2)[1].Trim();
            }
            string headers = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Encoding: gzip\r\nRepr-Digest: {Digest(body)}\r\nConnection: close\r\n\r\n";
            await network.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellation.Token);
            await network.WriteAsync(body, cancellation.Token);
            await network.FlushAsync(cancellation.Token);
            return encoding;
        });
        var item = CreateItem();
        item.DirectDownloadUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/payload.bin";
        var engine = new DownloadEngine();
        try
        {
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("identity", await server.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Null(item.ExpectedChecksum);
            Assert.Equal(0, engine.ActiveDownloadsCount);
        }
        finally
        {
            await engine.PauseAllAsync();
            cancellation.Cancel();
            listener.Stop();
            try { await server.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Theory]
    [InlineData("complete", 3, true)]
    [InlineData("complete", 5, true)]
    [InlineData("zero-length", 0, true)]
    [InlineData("truncated-chunks", 4, false)]
    [InlineData("legacy-checkpoint", 4, false)]
    [InlineData("truncated-content-length", 4, false)]
    [InlineData("partial", 4, false)]
    [InlineData("short-range", 4, false)]
    [InlineData("full-range", 4, true)]
    [InlineData("checksum-matches", 5, true)]
    [InlineData("checksum-mismatch", 5, false)]
    [InlineData("occupied", 5, false)]
    public async Task DirectGet_UsesCurrentResponseForCompleteness(string scenario, int length, bool completed)
    {
        const int headLength = 4;
        byte[] data = Payload(61, length);
        byte[] retryData = Payload(72, 5);
        byte[] occupant = [12, 13, 14];
        var item = CreateItem();
        string destination = item.SaveFilePath!;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        item.OriginalUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/payload.bin";
        item.DirectDownloadUrl = null;
        if (scenario == "checksum-matches") item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data));
        if (scenario == "checksum-mismatch") item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(Payload(35, length)));
        int completions = 0;
        Exception? failure = null;
        engine.DownloadCompleted += _ => completions++;
        engine.DownloadFailed += (_, error) => failure = error;

        var server = ServeAsync();
        try
        {
            Assert.True(await new LinkMetadataResolverService(client).ResolveItemMetadataAsync(item, cancellation.Token));
            Assert.Equal(headLength, item.TotalBytes);
            Assert.Equal(item.OriginalUrl, item.DirectDownloadUrl);

            await engine.ResumeDownloadAsync(item).WaitAsync(cancellation.Token);
            Assert.Equal(completed ? DownloadStatus.Completed : DownloadStatus.Failed, item.Status);
            Assert.Equal(completed ? 1 : 0, completions);
            if (completed)
            {
                Assert.Equal(data, File.ReadAllBytes(destination));
                Assert.Equal(length, item.TotalBytes);
                Assert.Equal(length, item.DownloadedBytes);
                Assert.Equal(100, item.ProgressPercentage);
                Assert.False(File.Exists(destination + ".part"));
                Assert.False(File.Exists(destination + ".part.segments"));
            }
            else if (scenario == "occupied")
            {
                Assert.IsType<DownloadDestinationExistsException>(failure);
                Assert.Equal(occupant, File.ReadAllBytes(destination));
                Assert.Equal(data, File.ReadAllBytes(destination + ".part"));
                File.Move(destination, Path.Combine(_directory.FullName, "occupant.bin"));
                await engine.ResumeDownloadAsync(item).WaitAsync(cancellation.Token);
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Equal(1, completions);
                Assert.Equal(data, File.ReadAllBytes(destination));
                Assert.Equal(occupant, File.ReadAllBytes(Path.Combine(_directory.FullName, "occupant.bin")));
            }
            else
            {
                Assert.False(File.Exists(destination));
                if (scenario == "checksum-mismatch") Assert.IsType<DownloadIntegrityException>(failure);
            }

            if (scenario is "truncated-chunks" or "legacy-checkpoint")
            {
                string part = destination + ".part";
                Assert.Equal(data, File.ReadAllBytes(part));
                if (scenario == "legacy-checkpoint")
                {
                    // Older versions saved the HEAD length as a known total on this incomplete transfer.
                    string checkpointPath = part + ".segments";
                    var checkpoint = JsonNode.Parse(File.ReadAllText(checkpointPath))!.AsObject();
                    checkpoint.Remove("ResponseCompleted");
                    checkpoint["IsUnknownLength"] = false;
                    checkpoint["IsSingleResponse"] = true;
                    File.WriteAllText(checkpointPath, checkpoint.ToJsonString());
                }
                await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Equal(1, completions);
                Assert.Equal(retryData, File.ReadAllBytes(destination));
                Assert.False(File.Exists(part + ".segments"));
            }
            await server.WaitAsync(cancellation.Token);
        }
        finally
        {
            await engine.PauseAllAsync();
            cancellation.Cancel();
            listener.Stop();
            try { await server; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        async Task ServeAsync()
        {
            await ReplyAsync("HEAD", "200 OK", $"Content-Length: {headLength}\r\n", []);
            string status = scenario is "partial" or "short-range" or "full-range" ? "206 Partial Content" : "200 OK";
            string framing = scenario switch
            {
                "zero-length" => "Content-Length: 0\r\n",
                "truncated-content-length" => "Content-Length: 5\r\n",
                "partial" => "Content-Range: bytes 0-3/*\r\nTransfer-Encoding: chunked\r\n",
                "short-range" => "Content-Range: bytes 0-2/4\r\nTransfer-Encoding: chunked\r\n",
                "full-range" => "Content-Range: bytes 0-3/4\r\nTransfer-Encoding: chunked\r\n",
                _ => "Transfer-Encoding: chunked\r\n"
            };
            bool truncatedChunks = scenario is "truncated-chunks" or "legacy-checkpoint";
            await ReplyAsync("GET", status, framing, data, terminateChunks: !truncatedChunks);
            if (truncatedChunks)
                await ReplyAsync("GET", "200 OK", "Transfer-Encoding: chunked\r\n", retryData);
        }

        async Task ReplyAsync(string method, string status, string framing, byte[] body, bool terminateChunks = true)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellation.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            Assert.Equal($"{method} /payload.bin HTTP/1.1", await reader.ReadLineAsync(cancellation.Token));
            while (await reader.ReadLineAsync(cancellation.Token) is { Length: > 0 } line)
                Assert.False(line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
            if (method == "GET" && scenario == "occupied") File.WriteAllBytes(destination, occupant);
            string headers = $"HTTP/1.1 {status}\r\nContent-Type: application/octet-stream\r\n{framing}Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellation.Token);
            if (body.Length == 0) return;
            bool chunked = framing.Contains("Transfer-Encoding:", StringComparison.Ordinal);
            if (chunked) await stream.WriteAsync(Encoding.ASCII.GetBytes($"{body.Length:X}\r\n"), cancellation.Token);
            await stream.WriteAsync(body, cancellation.Token);
            if (chunked) await stream.WriteAsync(terminateChunks ? "\r\n0\r\n\r\n"u8.ToArray() : "\r\n"u8.ToArray(), cancellation.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalDigestMetadata_IsIgnoredWhenMalformedAndRejectedWhenConflicting(bool conflicting)
    {
        var item = CreateItem();
        var data = Payload(47);
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = Response(data);
            response.Headers.TryAddWithoutValidation("Repr-Digest", conflicting
                ? Digest(data) + ", " + Digest(Payload(48)) : "sha-256=:not-valid-base64:");
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(conflicting ? DownloadStatus.Failed : DownloadStatus.Completed, item.Status);
        Assert.Null(item.ExpectedChecksum);
        Assert.Equal(!conflicting, File.Exists(item.SaveFilePath));
        if (!conflicting) Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialResponse_WithUnknownTotalRequiresWholeFileChecksum(bool hasDigest)
    {
        var item = CreateItem();
        byte[] data = Payload(5, 8192);
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            Assert.Null(request.Headers.Range);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data)
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, data.Length - 1);
            if (hasDigest) response.Headers.TryAddWithoutValidation("Repr-Digest", Digest(data));
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client);
        int completions = 0;
        engine.DownloadCompleted += _ => completions++;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(hasDigest ? DownloadStatus.Completed : DownloadStatus.Failed, item.Status);
        Assert.Equal(hasDigest ? 1 : 0, completions);
        if (hasDigest) Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        else Assert.False(File.Exists(item.SaveFilePath));
    }

    [Fact]
    public async Task SingleConnection_WhenBodyExceedsDeclaredLength_DoesNotPublishACompletedFile()
    {
        var item = CreateItem();
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = Response(Payload(5));
            response.Content.Headers.ContentLength = 16;
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.False(File.Exists(item.SaveFilePath));
    }

    public void Dispose()
    {
        string expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(_directory.Parent?.FullName, expectedParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected temporary directory.");
        _directory.Delete(recursive: true);
    }

    private static async Task SaveVersionedPrefixAsync(DownloadItem item, byte[] data, int length)
    {
        using var stream = new PausingStream(data, length);
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Headers.ETag = EntityTagHeaderValue.Parse("\"v1\"");
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client);
        Task transfer = engine.ResumeDownloadAsync(item);
        try { await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await engine.PauseAllAsync(); await transfer.WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal(length, DownloadPersistenceService.GetSegmentedDownloadedBytes(item.SaveFilePath));
    }

    private sealed class PausingStream(byte[] bytes, int prefixLength = 8192) : MemoryStream(bytes, writable: false)
    {
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _sentPrefix;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, prefixLength)], cancellationToken);
            }
            Blocked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
