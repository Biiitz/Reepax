using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Reepax.Models;
using Reepax.Services.Download;
using Xunit;

namespace Reepax.Tests;

public sealed class DownloadThroughputTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("Transfer_");
    private const int MiB = 1024 * 1024;
    private const string Url = "https://source.invalid/object";
    private DownloadItem Item() => new()
    {
        OriginalUrl = Url, FileName = "payload.bin", IsCustomName = true,
        SaveFilePath = Path.Combine(_directory.FullName, "payload.bin")
    };

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    public async Task ShortReads_LateWakeupsDoNotAccumulateOrExceedTheBudget(int readKiB)
    {
        long now = 0;
        var limiter = new BandwidthThrottler
        {
            Timestamp = () => now,
            DelayAsync = (ms, _) =>
            {
                // A timer that wakes only on the next 16 ms tick.
                now += ((ms + 15) / 16) * 16 * Stopwatch.Frequency / 1000;
                return Task.CompletedTask;
            },
            MaxBytesPerSecond = 16 * MiB
        };
        int requested = limiter.GetOptimalReadChunkSize(256 * 1024);
        int received = readKiB * 1024;
        for (int transferred = 0; transferred < 32 * MiB; transferred += received)
        {
            await limiter.AcquireReadQuotaAsync(requested, CancellationToken.None);
            limiter.RefundUnusedQuota(requested - received);
            Assert.True(transferred <= (double)now * limiter.MaxBytesPerSecond / Stopwatch.Frequency + 1);
        }
        Assert.InRange(Stopwatch.GetElapsedTime(0, now).TotalMilliseconds, 1996, 2016);
    }

    [Fact]
    public async Task LateTimerAndShortDiskWait_RecoverOnlyTheElapsedBudget()
    {
        long now = 0;
        var limiter = new BandwidthThrottler
        {
            Timestamp = () => now,
            DelayAsync = (ms, _) =>
            {
                now += ((ms + 15) / 16) * 16 * Stopwatch.Frequency / 1000;
                return Task.CompletedTask;
            },
            MaxBytesPerSecond = 100 * MiB
        };
        const int block = 64 * 1024;
        for (int transferred = 0; transferred < 200 * MiB; transferred += block)
        {
            // Delays on an otherwise fast destination must not restart the limit every few blocks.
            if (transferred > 0 && transferred % (8 * MiB) == 0)
                now += 35 * Stopwatch.Frequency / 1000;
            await limiter.AcquireReadQuotaAsync(block, default);
            Assert.True(transferred <= (double)now * limiter.MaxBytesPerSecond / Stopwatch.Frequency + 1);
        }
        Assert.InRange(Stopwatch.GetElapsedTime(0, now).TotalMilliseconds, 1999, 2016);

        now += 200 * Stopwatch.Frequency / 1000;
        long restart = now;
        await limiter.AcquireReadQuotaAsync(block, default);
        Assert.Equal(restart, now);
        await limiter.AcquireReadQuotaAsync(block, default);
        Assert.True(now > restart);

        now += 80 * Stopwatch.Frequency / 1000;
        long late = now;
        for (int i = 0; i < 81; i++) await limiter.AcquireReadQuotaAsync(block, default);
        Assert.Equal(late, now);
        await limiter.AcquireReadQuotaAsync(block, default);
        Assert.True(now > late);
    }

    [Fact]
    public async Task IgnoredProbe_UsesFullResponseEvenForSingleUseLinks()
    {
        var data = new byte[128 * 1024 + 17];
        new Random(11).NextBytes(data);
        var item = Item();
        int calls = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone));
            Assert.Equal("bytes=0-0", request.Headers.Range?.ToString());
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            response.Headers.TryAddWithoutValidation("Content-Digest", $"sha-256=:{Convert.ToBase64String(SHA256.HashData(data))}:");
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 4 };
        await engine.StartDownloadAsync(item, Url, null, null, null, null);
        Assert.Equal(1, calls);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), item.ExpectedChecksum);
        AssertCompleted(item, data);
    }

    [Fact]
    public async Task ValidShortRanges_ContinueWithoutConsumingTheFailureBudget()
    {
        var data = new byte[8 * MiB + 37];
        new Random(12).NextBytes(data);
        var starts = new ConcurrentBag<long>();
        const int slice = 512 * 1024;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            var range = Assert.Single(request.Headers.Range!.Ranges);
            int start = (int)range.From!.Value;
            int end = (int)Math.Min(range.To!.Value, start + slice - 1);
            if (end > 0)
            {
                Assert.Equal("\"v1\"", request.Headers.IfRange?.ToString());
                starts.Add(start);
            }
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, start, end - start + 1)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            return Task.FromResult(response);
        }));
        var item = Item();
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 2 };
        await engine.StartDownloadAsync(item, Url, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(15));
        AssertCompleted(item, data);
        Assert.Equal(Enumerable.Range(0, 9).SelectMany(i => new long[] { i * slice, data.Length / 2 + i * slice }).Order(), starts.Order());
    }

    [Fact]
    public async Task EarlierLimit_RefundCannotEraseDebtAtTheNewRate()
    {
        long now = 0;
        var limiter = new BandwidthThrottler
        {
            Timestamp = () => now,
            DelayAsync = (ms, _) =>
            {
                now += ms * Stopwatch.Frequency / 1000;
                return Task.CompletedTask;
            },
            MaxBytesPerSecond = MiB
        };
        var first = await limiter.ReserveAsync(65536, default);
        limiter.MaxBytesPerSecond = MiB / 2;
        await limiter.AcquireReadQuotaAsync(65536, default);
        limiter.RefundUnusedQuota(65536, first);
        await limiter.AcquireReadQuotaAsync(65536, default);
        Assert.Equal(125, Stopwatch.GetElapsedTime(0, now).TotalMilliseconds);
        now += 60 * Stopwatch.Frequency;
        long resumed = now;
        await limiter.AcquireReadQuotaAsync(65536, default);
        await limiter.AcquireReadQuotaAsync(65536, default);
        Assert.Equal(125, Stopwatch.GetElapsedTime(resumed, now).TotalMilliseconds);
    }

    [Fact]
    public async Task SequentialTransfer_ShowsFirstBlockAndClearsSpeedDuringStall()
    {
        byte[] data = new byte[128 * 1024];
        new Random(13).NextBytes(data);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = Item();
        using var client = ClientWithStream(new PausedAfterFirstBlock(data, release.Task));
        var engine = new DownloadEngine(client);
        bool moving = false;
        engine.DownloadProgressUpdated += current =>
        {
            if (current.DownloadedBytes != 65536) return;
            if (current.SpeedBytesPerSecond > 0) moving = true;
            if (moving && current.SpeedBytesPerSecond == 0 && current.RemainingSeconds == 0) stalled.TrySetResult();
        };
        var transfer = engine.StartDownloadAsync(item, Url, null, null, null, null);
        try { await stalled.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
        finally
        {
            release.TrySetResult();
            await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        }
        AssertCompleted(item, data);
    }

    [Fact]
    public async Task SequentialTransfer_CheckpointDoesNotStopReadsOrPublishUncommittedProgress()
    {
        byte[] data = new byte[192 * 1024];
        new Random(14).NextBytes(data);
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = Item();
        var body = new PausedAfterFirstBlock(data, saving.Task);
        using var client = ClientWithStream(body);
        bool overlapped = false;
        long saved = 0;
        var engine = new DownloadEngine(client)
        {
            CheckpointInterval = TimeSpan.Zero,
            ReplaceCheckpointFile = (temp, path) =>
            {
                if (saving.TrySetResult())
                {
                    if (!release.Task.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    using var state = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(temp));
                    saved = state.RootElement.GetProperty("Segments")[0].GetProperty("Done").GetInt64();
                }
                File.Replace(temp, path, null);
            }
        };
        var transfer = engine.StartDownloadAsync(item, Url, null, null, null, null);
        try
        {
            await saving.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await body.ThirdRead.Task.WaitAsync(TimeSpan.FromSeconds(3));
            overlapped = !transfer.IsCompleted && !File.Exists(item.SaveFilePath);
        }
        finally
        {
            release.TrySetResult();
            await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(overlapped);
        Assert.Equal(65536, saved);
        AssertCompleted(item, data);
        Assert.Single(_directory.GetFiles());
    }

    private static HttpClient ClientWithStream(Stream stream) => new(new TestMockHttpMessageHandler((_, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) })));

    [Fact]
    public async Task SingleStream_TransfersSmallFileInLargerBlocksAndKeepsTheTail()
    {
        byte[] data = new byte[2 * MiB + 17];
        new Random(31).NextBytes(data);
        var item = Item();
        using var body = new CountingStream(data);
        using var client = ClientWithStream(body);
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        await engine.StartDownloadAsync(item, Url, null, null, null, null);
        AssertCompleted(item, data);
        Assert.InRange(body.Reads, 1, 10); // Eight full blocks, a short tail and EOF.
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reads++;
            return base.ReadAsync(buffer, token);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5 * MiB + 16)]
    [InlineData(-1)]
    public async Task SingleStream_FinalReadbackRejectsChangedBytesOrExtraData(int offset)
    {
        byte[] data = new byte[5 * MiB + 17];
        using var integrity = new LocalDownloadIntegrity();
        integrity.Append(data);
        using var file = new FileStream(Item().SaveFilePath!, FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read, 65536, FileOptions.Asynchronous);
        await file.WriteAsync(data);
        file.Position = offset < 0 ? data.Length : offset;
        file.WriteByte(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => integrity.FlushAndVerifyAsync(file, data.Length, default));
    }

    private sealed class PausedAfterFirstBlock(byte[] bytes, Task release) : MemoryStream(bytes)
    {
        public TaskCompletionSource ThirdRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == 65536) await release.WaitAsync(token);
            if (Position == 131072) ThirdRead.TrySetResult();
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 65536)], token);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2 * 4194304 + 19)]
    [InlineData(4 * 4194304 + 36)]
    public void Verification_ChecksEveryBlockIncludingTheTailAndRespectsOffsets(int corruptAt)
    {
        const int offset = 33;
        byte[] data = new byte[4 * LocalDownloadIntegrity.BlockSize + 37];
        new Random(15).NextBytes(data);
        using var file = new FileStream(Item().SaveFilePath!, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        file.Position = offset;
        file.Write(data);
        file.Flush();
        using var integrity = new LocalDownloadIntegrity();
        integrity.Append(data);
        integrity.VerifyFile(file.SafeFileHandle, offset, default);
        file.Position = offset + corruptAt;
        file.WriteByte((byte)~data[corruptAt]);
        file.Flush();
        Assert.Throws<InvalidDataException>(() => integrity.VerifyFile(file.SafeFileHandle, offset, default));
        Assert.ThrowsAny<OperationCanceledException>(() => integrity.VerifyFile(file.SafeFileHandle, offset, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_KeepsVerifiedPrefixProtectedAndHandlesServerRename(bool rename)
    {
        byte[] data = new byte[5 * MiB];
        new Random(23).NextBytes(data);
        var item = Item();
        item.IsCustomName = false;
        const int prefix = 4 * MiB + 17;
        string partial = item.SaveFilePath + ".part";
        File.WriteAllBytes(partial, data[..prefix]);
        using var integrity = new LocalDownloadIntegrity();
        integrity.Append(data.AsSpan(0, prefix));
        File.WriteAllText(partial + ".segments", System.Text.Json.JsonSerializer.Serialize(new
        {
            TotalBytes = data.Length, IsSequential = true, EntityTag = "\"v1\"",
            SourceKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Url))),
            Segments = new[] { new { Start = 0, End = data.Length - 1, Done = prefix, LocalHashes = integrity.Snapshot().Hashes } }
        }));
        PartialDownloadFixture.Bind(item);
        bool writeBlocked = false;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            Assert.Equal(prefix, Assert.Single(request.Headers.Range!.Ranges).From);
            try { using var other = File.Open(partial, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) { writeBlocked = true; }
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, prefix, data.Length - prefix)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            if (rename)
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "updated.bin" };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(prefix, data.Length - 1, data.Length);
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client);
        await engine.StartDownloadAsync(item, Url, null, null, null, null);
        AssertCompleted(item, data);
        Assert.Equal(rename ? "updated.bin" : "payload.bin", item.FileName);
        Assert.Single(_directory.GetFiles());
        Assert.True(writeBlocked);
    }

    [Fact]
    public async Task IgnoredProbe_AfterReadTimeoutResumesAtTheVerifiedPosition()
    {
        byte[] data = new byte[128 * 1024];
        new Random(24).NextBytes(data);
        var item = Item();
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            calls.Add(request.Headers.Range?.ToString() ?? "");
            var response = calls.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new PausedAfterFirstBlock(data, never.Task)) }
                : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data, 65536, 65536) };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            if (calls.Count > 1)
            {
                Assert.Equal("\"v1\"", request.Headers.IfRange?.ToString());
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(65536, data.Length - 1, data.Length);
            }
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 4, NetworkReadTimeout = TimeSpan.FromMilliseconds(150) };
        await engine.StartDownloadAsync(item, Url, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal(new[] { "bytes=0-0", "bytes=65536-" }, calls);
        AssertCompleted(item, data);
    }

    private static void AssertCompleted(DownloadItem item, byte[] data)
    {
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(data.Length, item.DownloadedBytes);
        Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
        Assert.False(File.Exists(item.SaveFilePath + ".part"));
        Assert.False(File.Exists(item.SaveFilePath + ".part.segments"));
    }

    public void Dispose()
    {
        if (_directory.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException();
        _directory.Delete(recursive: true);
    }
}
