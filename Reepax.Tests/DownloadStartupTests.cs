using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Download;
using Xunit;

namespace Reepax.Tests;

public sealed class DownloadStartupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("TransferStart_");
    private const int MiB = 1024 * 1024;

    private DownloadItem Item(string name, string url = "https://source.invalid/object") => new()
    {
        OriginalUrl = url, DirectDownloadUrl = url, FileName = name, IsCustomName = true,
        SaveFilePath = Path.Combine(_root.FullName, name), Status = DownloadStatus.Queued
    };

    [Fact]
    public void LiveSpeed_TracksThePayloadAfterASlowStartAndAfterAStall()
    {
        long initial = 100 * MiB;
        var tracker = new DownloadEngine.RollingSpeedTracker(initial, 0);
        long now = 0;
        double Tick(int mebibytes)
        {
            now += Stopwatch.Frequency * 3 / 10;
            return tracker.CalculateSpeed(initial += mebibytes * MiB, now) / MiB;
        }

        Assert.Equal(0, Tick(0));
        Assert.InRange(Tick(3), 9.99, 10.01);
        Tick(6);
        Tick(6);
        Assert.InRange(Tick(6), 19.9, 20.1);
        for (int i = 0; i < 15; i++) Tick(0);
        Assert.Equal(0, Tick(0));
        Assert.InRange(Tick(3), 9.99, 10.01);
        Tick(1);
        Tick(1);
        Assert.InRange(Tick(1), 3.32, 3.35);
    }

    [Fact]
    public void LiveSpeed_ExcludesHeaderDelayAndTheFirstBlockFromTheSameSample()
    {
        var tracker = new DownloadEngine.RollingSpeedTracker(8 * MiB, 0);
        tracker.ObserveFirstBlock(MiB, Stopwatch.Frequency * 9 / 10);
        Assert.Equal(10 * MiB, tracker.CalculateSpeed(10 * MiB, Stopwatch.Frequency));
        Assert.Equal(10 * MiB, tracker.CalculateSpeed(13 * MiB, Stopwatch.Frequency * 13 / 10));
        Assert.Equal(0, tracker.CalculateSpeed(0, Stopwatch.Frequency * 16 / 10));
    }

    [Fact]
    public void LiveSpeed_FirstBlockAfterTheFirstTick_DoesNotDepressTheNextMeasurement()
    {
        var tracker = new DownloadEngine.RollingSpeedTracker(0, 0);
        long start = Stopwatch.Frequency;
        tracker.ObserveFirstBlock(65536, start);
        Assert.True(tracker.CalculateSpeed(65536, start) > 0);
        Assert.Equal(8 * MiB, tracker.CalculateSpeed(65536 + 2 * MiB, start + Stopwatch.Frequency / 4));
    }

    [Theory]
    [InlineData(2, 2, 1)]
    [InlineData(8, 2, 1)]
    [InlineData(8, 8, 4)]
    [InlineData(16, 8, 5)]
    [InlineData(2, 8, 1)]
    public async Task ResolvedSize_UsesFirstResponseAndValidatesActualLength(int hint, int actual, int requests)
    {
        var data = new byte[actual * MiB];
        new Random(21).NextBytes(data);
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["file.bin"] = data });
        var item = Item("file.bin", source.Url("file.bin"));
        item.IsMetadataResolved = true;
        item.TotalBytes = hint * MiB;
        var engine = new DownloadEngine { MaxConnectionsPerDownload = 4 };
        using var client = engine.HttpClient;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data.Length, item.TotalBytes);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(requests, source.Requests["file.bin"]);
        if (hint == 2) Assert.Null(Assert.Single(source.Ranges).Start);
        else if (hint == actual)
            Assert.Equal(new long?[] { 0, 2 * MiB, 4 * MiB, 6 * MiB }, source.Ranges.Select(r => r.Start).Order());
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public async Task ResolvedSize_FullFileInsideFirstRange_RequiresExactBody(int count, bool complete)
    {
        var item = Item("small.bin");
        item.IsMetadataResolved = true;
        item.TotalBytes = 8 * MiB;
        byte[] data = [1, 2, 3, 4];
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            requests++;
            if (request.Headers.Range == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new MemoryStream(data[..count]))
            };
            response.Content.Headers.ContentLength = null;
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 2, 3);
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 4 }.ResumeDownloadAsync(item);
        Assert.Equal(1, requests);
        if (complete)
        {
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data[..3], File.ReadAllBytes(item.SaveFilePath!));
            Assert.Single(_root.GetFiles());
        }
        else
        {
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.False(File.Exists(item.SaveFilePath));
        }
    }

    [Fact]
    public async Task ResolvedSize_WithoutAVersionOrChecksum_RestartsUsingOnlyTheFullResponse()
    {
        var item = Item("changed.bin");
        item.IsMetadataResolved = true;
        item.TotalBytes = 8 * MiB;
        byte[] replacement = [9, 8, 7];
        var calls = new List<string?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            calls.Add(request.Headers.Range?.ToString());
            if (request.Headers.Range == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(replacement) });
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 1, 8 * MiB);
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 4 }.ResumeDownloadAsync(item);
        Assert.Equal(new string?[] { "bytes=0-2097151", null }, calls);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(replacement, File.ReadAllBytes(item.SaveFilePath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimit_DoesNotTriggerAnotherProbeOrSegmentRetry(bool acceptProbe)
    {
        var item = Item("busy.bin");
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1 && acceptProbe)
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 8 * MiB);
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return Task.FromResult(response);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 2 }.ResumeDownloadAsync(item);
        Assert.Equal(acceptProbe ? 2 : 1, requests);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(429, item.FailureDetails?.HttpStatusCode);
        Assert.False(File.Exists(item.SaveFilePath));
        Assert.Equal(0, item.DownloadedBytes);
    }

    [Fact]
    public async Task RateLimit_EncodedErrorOnResume_DoesNotStartAnotherRequest()
    {
        byte[] data = [1, 2, 3, 4];
        var item = Item("limited.bin");
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data));
        item.TotalBytes = data.Length;
        string part = item.SaveFilePath + ".part";
        File.WriteAllBytes(part, data[..2]);
        PartialDownloadFixture.Bind(item);
        var starts = new List<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            starts.Add(request.Headers.Range?.Ranges.Single().From);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item);
        Assert.Equal(new long?[] { 2 }, starts);
        Assert.Equal(429, item.FailureDetails?.HttpStatusCode);
        Assert.Equal(data[..2], File.ReadAllBytes(part));
        Assert.False(File.Exists(item.SaveFilePath));
    }

    [Fact]
    public async Task RateLimit_ConcurrentRangeRefusal_DoesNotStartAFullDownload()
    {
        var item = Item("parallel.bin");
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler(async (request, _) =>
        {
            int current = Interlocked.Increment(ref requests);
            if (current == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 8 * MiB);
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return response;
            }
            if (current == 2)
            {
                await otherStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            }
            otherStarted.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        }));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 2 }.ResumeDownloadAsync(item);
        Assert.Equal(3, requests);
        Assert.Equal(429, item.FailureDetails?.HttpStatusCode);
        Assert.Equal(0, item.DownloadedBytes);
        Assert.False(File.Exists(item.SaveFilePath));
    }

    [Fact]
    public async Task RefusedRange_ReplacementUnavailable_PreservesProgressForANewSession()
    {
        byte[] data = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] saved = [1, 2, 3, 4, 0, 0, 0, 0];
        var item = Item("retry.bin");
        string part = item.SaveFilePath + ".part";
        File.WriteAllBytes(part, saved);
        File.WriteAllText(part + ".segments", JsonSerializer.Serialize(new
        {
            TotalBytes = 8, EntityTag = "\"v1\"",
            SourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.DirectDownloadUrl!))),
            Segments = new[]
            {
                new { Start = 0, End = 3, Done = 4, ResponseCompleted = true },
                new { Start = 4, End = 7, Done = 0, ResponseCompleted = false }
            }
        }));
        PartialDownloadFixture.Bind(item);
        var starts = new List<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            starts.Add(request.Headers.Range?.Ranges.Single().From);
            if (starts.Count == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
            if (starts.Count == 2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[4..]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, 7, 8);
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(saved, File.ReadAllBytes(part));
        Assert.Equal(4, item.DownloadedBytes);
        Assert.True(File.Exists(part + ".segments"));
        Assert.False(File.Exists(item.SaveFilePath));
        await new DownloadEngine(client).ResumeDownloadAsync(item);
        Assert.Equal(new long?[] { 4, null, 4 }, starts);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public async Task Queue_FillsFreeSlotsInOnePassAndLeavesTheNextItemWaiting()
    {
        var data = new Dictionary<string, byte[]> { ["a.bin"] = [1, 2], ["b.bin"] = [3], ["c.bin"] = [4] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        await using var source = new PipelineHttpSource(data, async (_, _, _, _, token) =>
        {
            if (Interlocked.Increment(ref requests) == 2) started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var package = new DownloadPackage { Name = "Payload", IsCustomName = true, AutoExtractArchives = false };
        var queue = new QueueManager(subscribeToDownloadEvents: false) { MaxConcurrentDownloads = 2 };
        queue.Packages.Clear();
        queue.Packages.Add(package);
        var items = data.Keys.Select(name => Item(name, source.Url(name))).ToArray();
        foreach (var item in items) package.Items.Add(item);
        try
        {
            queue.StartQueue();
            var downloads = items.Select(item => DownloadEngine.Instance.GetDownloadTask(item.Id)).ToArray();
            Assert.NotNull(downloads[0]);
            Assert.NotNull(downloads[1]);
            Assert.Null(downloads[2]);
            Assert.Equal(DownloadStatus.Queued, items[2].Status);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { "a.bin", "b.bin" }, source.Requests.Keys.Order());
            queue.StopQueue();
            await Task.WhenAll(downloads[0]!, downloads[1]!).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(items, item =>
            {
                Assert.False(File.Exists(item.SaveFilePath));
                Assert.False(DownloadEngine.Instance.IsDownloading(item.Id));
            });
        }
        finally
        {
            if (queue.IsRunning) queue.StopQueue();
            foreach (var item in items)
                if (DownloadEngine.Instance.GetDownloadTask(item.Id) is { } pending)
                    await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task CancelDuringHeaders_DoesNotRetryOrFail()
    {
        var item = Item("cancel.bin");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler(async (_, token) =>
        {
            calls++;
            pending.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }));
        var engine = new DownloadEngine(client);
        var transfer = engine.ResumeDownloadAsync(item);
        await pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await engine.CancelOrPauseDownload(item.Id)!.WaitAsync(TimeSpan.FromSeconds(5));
        await transfer;
        Assert.Equal(1, calls);
        Assert.Equal(DownloadStatus.Paused, item.Status);
        Assert.Empty(_root.GetFiles());
    }

    [Fact]
    public async Task HeaderTimeout_RetriesInsteadOfPausingTheDownload()
    {
        var item = Item("headers.bin");
        int calls = 0;
        byte[] data = [1, 2, 3];
        using var client = new HttpClient(new TestMockHttpMessageHandler(async (_, token) =>
        {
            if (++calls == 1) await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        })) { Timeout = TimeSpan.FromSeconds(2) };
        var engine = new DownloadEngine(client) { NetworkReadTimeout = TimeSpan.FromMilliseconds(100) };
        int cancellations = 0;
        engine.DownloadCancelled += _ => cancellations++;
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(0, cancellations);
        Assert.Equal(2, calls);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequentialContinuation_ValidatesEachVersionAndRestartsWhenItChanges(bool changed)
    {
        byte[] data = [1, 2, 3, 4, 5, 6];
        byte[] replacement = [9, 9, 9];
        var item = Item("capped.bin");
        string part = item.SaveFilePath + ".part";
        File.WriteAllBytes(part, data[..2]);
        using var integrity = new LocalDownloadIntegrity();
        integrity.Append(data.AsSpan(0, 2));
        File.WriteAllText(part + ".segments", JsonSerializer.Serialize(new
        {
            TotalBytes = 6, IsSequential = true, EntityTag = "\"v1\"",
            SourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.DirectDownloadUrl!))),
            Segments = new[] { new { Start = 0, End = 5, Done = 2, LocalHashes = integrity.Snapshot().Hashes } }
        }));
        var starts = new List<long?>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var start = request.Headers.Range?.Ranges.Single().From;
            starts.Add(start);
            if (start == null)
            {
                Assert.Null(request.Headers.IfRange);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(replacement) });
            }
            Assert.Equal("\"v1\"", request.Headers.IfRange?.ToString());
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, (int)start.Value, 2)
            };
            response.Headers.ETag = new EntityTagHeaderValue(changed && start == 4 ? "\"v2\"" : "\"v1\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start.Value, start.Value + 1, 6);
            return Task.FromResult(response);
        }));
        PartialDownloadFixture.Bind(item);
        await new DownloadEngine(client).ResumeDownloadAsync(item);
        Assert.Equal(changed ? new long?[] { 2, 4, null } : [2, 4], starts);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(changed ? replacement : data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequentialResume_ContinuesCompleteShortResponsesButRejectsWrongOffsets(bool invalid)
    {
        byte[] data = new byte[512 * 1024 + 97];
        new Random(17).NextBytes(data);
        var item = Item("resume.bin");
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(data));
        string part = item.SaveFilePath + ".part";
        File.WriteAllBytes(part, data[..97]);
        PartialDownloadFixture.Bind(item);
        var starts = new List<long>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = Assert.Single(request.Headers.Range!.Ranges);
            int start = (int)range.From!.Value;
            starts.Add(start);
            if (invalid && starts.Count == 2) start--;
            int length = Math.Min(65536, data.Length - start);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, start, length)
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + length - 1, data.Length);
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client);
        await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        if (invalid)
        {
            Assert.Equal(2, starts.Count);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.False(File.Exists(item.SaveFilePath));
            Assert.Equal(data[..(97 + 65536)], File.ReadAllBytes(part));
            return;
        }
        Assert.Equal(Enumerable.Range(0, 8).Select(i => 97L + i * 65536), starts);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part + ".segments"));
    }

    public void Dispose()
    {
        if (_root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException();
        _root.Delete(recursive: true);
    }
}
