using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

public sealed class DownloadWritebackTests : IDisposable
{
    private const int MiB = 1024 * 1024;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Writeback_");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] Data = Payload();

    private static byte[] Payload()
    {
        byte[] bytes = new byte[40 * MiB + 17];
        new Random(91).NextBytes(bytes);
        return bytes;
    }

    private DownloadItem Item() => new()
    {
        OriginalUrl = "https://example.invalid/data.bin", DirectDownloadUrl = "https://example.invalid/data.bin",
        FileName = "data.bin", IsCustomName = true, SaveFilePath = Path.Combine(_root.FullName, "data.bin"),
        IsMetadataResolved = true, TotalBytes = Data.Length
    };

    private static HttpResponseMessage Reply(HttpRequestMessage request, HttpContent? body = null)
    {
        var range = request.Headers.Range?.Ranges.Single();
        int start = (int)(range?.From ?? 0), end = (int)(range?.To ?? Data.Length - 1);
        var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            RequestMessage = request,
            Content = body ?? new ByteArrayContent(Data, start, end - start + 1)
        };
        response.Headers.ETag = new EntityTagHeaderValue("\"one\"");
        if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, Data.Length);
        return response;
    }

    private static long Saved(DownloadItem item)
    {
        using var state = JsonDocument.Parse(File.ReadAllBytes(item.SaveFilePath + ".part.segments"));
        return state.RootElement.GetProperty("Segments").EnumerateArray().Sum(s => s.GetProperty("Done").GetInt64());
    }

    [Fact]
    public async Task LargeRanges_DiskFullAndMissingCheckpointCannotPublishOrAdoptAnEmptyExtent()
    {
        var drive = new DriveInfo(Path.GetPathRoot(_root.FullName)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" ||
            drive.AvailableFreeSpace < 6L * 1024 * MiB ||
            (_root.Attributes & (FileAttributes.Compressed | FileAttributes.Encrypted)) != 0) return;

        const int length = 65 * MiB;
        var item = Item();
        item.TotalBytes = length;
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) =>
        {
            Interlocked.Increment(ref requests);
            var range = r.Headers.Range!.Ranges.Single();
            int start = (int)range.From!.Value, end = (int)range.To!.Value;
            var reply = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = r, Content = new ByteArrayContent(Data, 0, end - start + 1)
            };
            reply.Headers.ETag = new EntityTagHeaderValue("\"one\"");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, length);
            return Task.FromResult(reply);
        }));
        var engine = new DownloadEngine(client)
        {
            MaxConnectionsPerDownload = 4,
            CheckpointInterval = TimeSpan.FromMinutes(1),
            FlushDataToDisk = _ => throw new IOException("Disk full", unchecked((int)0x80070070))
        };
        await engine.ResumeDownloadAsync(item).WaitAsync(Timeout);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.False(File.Exists(item.SaveFilePath));
        Assert.Equal(0, Saved(item));
        string part = item.SaveFilePath + ".part";
        Assert.Equal(DownloadFailureKind.DiskFull, item.FailureDetails?.Kind);
        Assert.Equal(0, item.DownloadedBytes);
        Assert.Equal(0, item.ProgressPercentage);
        Assert.True(File.GetAttributes(part).HasFlag(FileAttributes.SparseFile));
        Assert.Null(item.PartFileLength);
        Assert.InRange(requests, 1, 4);
        int before = requests;
        var bytes = File.ReadAllBytes(part);
        Assert.Equal(length, bytes.Length);
        Assert.Contains(bytes, b => b != 0);
        foreach (bool missing in new[] { false, true })
        {
            if (missing) File.Delete(part + ".segments");
            else File.WriteAllText(part + ".segments", "{");
            item.DownloadedBytes = length;
            Assert.True(DownloadPersistenceService.RestorePartialFileProgress(item));
            Assert.Equal(0, item.DownloadedBytes);
            Assert.Null(item.PartFileLength);
            await engine.ResumeDownloadAsync(item).WaitAsync(Timeout);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(DownloadFailureKind.InvalidCheckpoint, item.FailureDetails?.Kind);
            Assert.Equal(before, requests);
            Assert.Equal(bytes, File.ReadAllBytes(part));
            Assert.False(File.Exists(item.SaveFilePath));
        }
    }

    [Fact]
    public void LiveSpeed_StopsWhenPayloadStallsAndRecoversFromNewBytes()
    {
        var tracker = new DownloadEngine.RollingSpeedTracker(0, 0);
        long tick = Stopwatch.Frequency * 3 / 10;
        for (int i = 1; i <= 8; i++)
            Assert.Equal(10 * MiB, tracker.CalculateSpeed(i * 3 * MiB, i * tick));
        for (int i = 9; i <= 11; i++)
            Assert.InRange(tracker.CalculateSpeed(24 * MiB, i * tick), 0, 10 * MiB);
        Assert.Equal(0, tracker.CalculateSpeed(24 * MiB, 12 * tick));
        Assert.Equal(0, tracker.CalculateSpeed(24 * MiB, 13 * tick));
        Assert.Equal(5 * MiB, tracker.CalculateSpeed(24 * MiB + 3 * MiB / 2, 14 * tick));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task IncrementalFlushFailure_PreventsPublicationAndLeavesLastSafeCheckpoint(int connections)
    {
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) => Task.FromResult(Reply(r))));
        var item = Item();
        var engine = new DownloadEngine(client)
        {
            MaxConnectionsPerDownload = connections,
            CheckpointInterval = TimeSpan.FromMinutes(1),
            FlushDataToDisk = _ => throw new IOException("Storage unavailable")
        };
        int published = 0;
        engine.DownloadCompleted += _ => published++;
        await engine.ResumeDownloadAsync(item).WaitAsync(Timeout);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(0, published);
        Assert.False(File.Exists(item.SaveFilePath));
        Assert.Equal(0, Saved(item));
        Assert.Equal(0, item.DownloadedBytes);
        Assert.Equal(0, item.ProgressPercentage);
        Assert.Empty(_root.GetFiles("*.tmp"));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = connections }.ResumeDownloadAsync(item).WaitAsync(Timeout);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(Data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowFlush_CoalescesWritesAndCannotPublishBeforeDurability(bool browser)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = Item();
        using var body = new ControlledStream(started.Task);
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) =>
            Task.FromResult(Reply(r, new StreamContent(body)))));
        int calls = 0;
        var engine = new DownloadEngine(client)
        {
            CheckpointInterval = TimeSpan.FromMinutes(1),
            FlushDataToDisk = handle =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult();
                if (!release.Task.Wait(Timeout)) throw new TimeoutException();
                RandomAccess.FlushToDisk(handle);
            }
        };
        using var response = browser ? Reply(new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl), new StreamContent(body)) : null;
        var transfer = browser ? engine.StartBrowserResponseAsync(item, response!) : engine.ResumeDownloadAsync(item);
        try
        {
            await body.ReachedGate.Task.WaitAsync(Timeout);
            await body.End.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal(0, Saved(item));
            Assert.False(transfer.IsCompleted);
            Assert.False(File.Exists(item.SaveFilePath));
        }
        finally
        {
            started.TrySetResult();
            release.TrySetResult();
            await transfer.WaitAsync(Timeout);
        }
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(Data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_root.GetFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pause_WaitsForInFlightDiskWorkAndRestoresOnlyTheSavedPrefix(bool browser)
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = Item();
        using var body = new ControlledStream(releaseRead.Task);
        long? range = null;
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) =>
        {
            range = r.Headers.Range?.Ranges.Single().From;
            return Task.FromResult(Reply(r, range.HasValue ? null : new StreamContent(body)));
        }));
        var engine = new DownloadEngine(client)
        {
            FlushDataToDisk = handle =>
            {
                writing.TrySetResult();
                if (!releaseFlush.Task.Wait(Timeout)) throw new TimeoutException();
                RandomAccess.FlushToDisk(handle);
            }
        };
        using var response = browser ? Reply(new HttpRequestMessage(HttpMethod.Get, item.DirectDownloadUrl), new StreamContent(body)) : null;
        var transfer = browser ? engine.StartBrowserResponseAsync(item, response!) : engine.ResumeDownloadAsync(item);
        try
        {
            await Task.WhenAll(writing.Task, body.ReachedGate.Task).WaitAsync(Timeout);
            var paused = browser ? engine.PauseBrowserResponseAsync(item)! : engine.CancelOrPauseDownload(item.Id)!;
            releaseRead.TrySetResult();
            Assert.False(paused.IsCompleted);
            Assert.Equal(0, Saved(item));
            releaseFlush.TrySetResult();
            await paused.WaitAsync(Timeout);
            Assert.Equal(4 * MiB, Saved(item));
            Assert.Equal(4 * MiB, item.DownloadedBytes);
            using (var file = new FileStream(item.SaveFilePath + ".part", FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                byte[] prefix = new byte[4 * MiB];
                file.ReadExactly(prefix);
                Assert.Equal(Data[..prefix.Length], prefix);
            }
            if (browser)
            {
                Assert.True(engine.IsBrowserResponsePaused(item.Id));
                Assert.True(engine.ResumeBrowserResponse(item));
            }
            else
            {
                await transfer.WaitAsync(Timeout);
                transfer = new DownloadEngine(client).ResumeDownloadAsync(item);
            }
            await transfer.WaitAsync(Timeout);
            if (!browser) Assert.Equal(4 * MiB, range);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(Data, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Single(_root.GetFiles());
        }
        finally
        {
            releaseRead.TrySetResult();
            releaseFlush.TrySetResult();
            await engine.PauseAllAsync();
            await transfer.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task EndOfPayload_ClearsTheLiveRateWhileTheFileIsStillBeingSaved()
    {
        var item = Item();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var body = new ControlledStream(Task.CompletedTask);
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) =>
            Task.FromResult(Reply(r, new StreamContent(body)))));
        var engine = new DownloadEngine(client)
        {
            SequentialProgressInterval = TimeSpan.FromMilliseconds(100),
            FlushDataToDisk = handle =>
            {
                if (!release.Task.Wait(Timeout)) throw new TimeoutException();
                RandomAccess.FlushToDisk(handle);
            }
        };
        engine.SetSpeedLimit(80 * MiB);
        bool observedPayload = false;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(item.SpeedBytesPerSecond) && body.End.Task.IsCompleted && item.SpeedBytesPerSecond == 0)
                stopped.TrySetResult();
        };
        engine.DownloadProgressUpdated += current => observedPayload |= current.SpeedBytesPerSecond > 0;
        var transfer = engine.ResumeDownloadAsync(item);
        try
        {
            await body.End.Task.WaitAsync(Timeout);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(observedPayload);
            Assert.False(transfer.IsCompleted);
            Assert.False(File.Exists(item.SaveFilePath));
            Assert.Equal(0, item.SpeedBytesPerSecond);
        }
        finally
        {
            release.TrySetResult();
            await transfer.WaitAsync(Timeout);
        }
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(Data, File.ReadAllBytes(item.SaveFilePath!));
    }

    [Fact]
    public async Task Segments_KeepReportingWhileAnOlderSnapshotIsBeingPublished()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = Item();
        await using var server = new PipelineHttpSource(new Dictionary<string, byte[]> { ["data.bin"] = Data },
            async (_, _, stream, bytes, token) =>
            {
                await saving.Task.WaitAsync(token);
                await stream.WriteAsync(bytes[..MiB], token);
                await release.Task.WaitAsync(token);
                await stream.WriteAsync(bytes[MiB..], token);
            }, new Dictionary<string, string> { ["ETag"] = "\"one\"" });
        item.OriginalUrl = item.DirectDownloadUrl = server.Url("data.bin");
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        int replacements = 0;
        var engine = new DownloadEngine(client)
        {
            MaxConnectionsPerDownload = 4,
            CheckpointInterval = TimeSpan.Zero,
            ReplaceCheckpointFile = (staging, path) =>
            {
                Interlocked.Increment(ref replacements);
                saving.TrySetResult();
                if (!release.Task.Wait(Timeout)) throw new TimeoutException();
                File.Replace(staging, path, null);
            }
        };
        engine.DownloadProgressUpdated += current =>
        {
            if (current.DownloadedBytes > 0) progress.TrySetResult(current.DownloadedBytes);
        };
        var transfer = engine.ResumeDownloadAsync(item);
        try
        {
            Assert.InRange(await progress.Task.WaitAsync(Timeout), 1, 4 * MiB);
            Assert.Equal(0, Saved(item));
            Assert.Equal(1, Volatile.Read(ref replacements));
            Assert.False(File.Exists(item.SaveFilePath));
        }
        finally
        {
            release.TrySetResult();
            await transfer.WaitAsync(Timeout);
        }
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(Data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Single(_root.GetFiles());
    }

    [Fact]
    public async Task FinalRangeFlushFailure_NeverPublishesOrAdvancesTheCheckpoint()
    {
        var item = Item();
        item.TotalBytes = 8 * MiB;
        using var client = new HttpClient(new TestMockHttpMessageHandler((r, _) =>
        {
            var reply = Reply(r);
            var range = reply.Content.Headers.ContentRange!;
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, item.TotalBytes);
            return Task.FromResult(reply);
        }));
        var engine = new DownloadEngine(client)
        {
            MaxConnectionsPerDownload = 2,
            FlushDataToDisk = _ => throw new IOException("Storage unavailable")
        };
        await engine.ResumeDownloadAsync(item).WaitAsync(Timeout);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.False(File.Exists(item.SaveFilePath));
        Assert.Equal(0, Saved(item));
    }

    private sealed class ControlledStream(Task gate) : MemoryStream(Data)
    {
        public TaskCompletionSource ReachedGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position >= 4 * MiB)
            {
                ReachedGate.TrySetResult();
                await gate.WaitAsync(token);
            }
            int read = await base.ReadAsync(buffer, token);
            if (read == 0) End.TrySetResult();
            return read;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
