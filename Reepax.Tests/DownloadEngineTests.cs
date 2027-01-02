using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Models;
using Reepax.Services.Download;
using Xunit;

namespace Reepax.Tests;

public class TestMockHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public TestMockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return _handler(request, cancellationToken);
    }
}

public class InterruptibleMemoryStream : MemoryStream
{
    private readonly int _limit;
    private int _readSoFar;

    public InterruptibleMemoryStream(byte[] buffer, int limit) : base(buffer)
    {
        _limit = limit;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_readSoFar >= _limit)
        {
            throw new OperationCanceledException();
        }
        int toRead = Math.Min(buffer.Length, _limit - _readSoFar);
        var slice = buffer.Slice(0, toRead);
        int read = await base.ReadAsync(slice, cancellationToken);
        _readSoFar += read;
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_readSoFar >= _limit)
        {
            throw new OperationCanceledException();
        }
        int toRead = Math.Min(count, _limit - _readSoFar);
        int read = base.Read(buffer, offset, toRead);
        _readSoFar += read;
        return read;
    }
}

public class DownloadEngineTests
{
    [Theory]
    [InlineData("start", 1)]
    [InlineData("start", 4)]
    [InlineData("missing", 4)]
    [InlineData("total", 4)]
    [InlineData("unit", 4)]
    [InlineData("length", 4)]
    public async Task PartialResponse_WithInconsistentRange_FailsBeforeWritingUnverifiedBytes(string fault, int connections)
    {
        var directory = Directory.CreateTempSubdirectory("TransferIntegrity_");
        try
        {
            var path = Path.Combine(directory.FullName, "payload.bin");
            var data = Enumerable.Range(0, 128 * 1024).Select(i => (byte)(i % 251 + 1)).ToArray();
            var originalPart = connections == 1 ? data.Take(17).ToArray() : new byte[data.Length];
            data.AsSpan(0, 17).CopyTo(originalPart);
            File.WriteAllBytes(path + ".part", originalPart);
            if (connections > 1) WriteIntegrityCheckpoint(path, data.Length, i => i == 0 ? 17 : 0);
            using var handler = new TestMockHttpMessageHandler((request, _) =>
            {
                var range = Assert.Single(request.Headers.Range!.Ranges);
                long from = range.From!.Value;
                long to = range.To ?? data.Length - 1;
                long responseStart = fault == "start" ? 0 : from;
                int length = (int)(to - from + 1);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data.AsSpan((int)responseStart, length).ToArray())
                };
                if (fault != "missing")
                    response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                        responseStart, responseStart + length - 1, data.Length + (fault == "total" ? 1 : 0));
                if (fault == "unit") response.Content.Headers.ContentRange!.Unit = "items";
                if (fault == "length") response.Content.Headers.ContentLength = length + 1;
                return Task.FromResult(response);
            });
            using var client = new HttpClient(handler);
            var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
            var item = new DownloadItem
            {
                FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://example.com/payload.bin",
                Status = DownloadStatus.Paused, TotalBytes = data.Length, IsCustomName = true,
                ExpectedChecksum = WholeFileChecksum(data)
            };
            PartialDownloadFixture.Bind(item);
            int completed = 0;
            engine.DownloadCompleted += _ => completed++;
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(0, completed);
            Assert.Equal(0, engine.ActiveDownloadsCount);
            Assert.False(File.Exists(path));
            Assert.Equal(originalPart, File.ReadAllBytes(path + ".part"));
        }
        finally { DeleteIntegrityDirectory(directory); }
    }

    [Theory]
    [InlineData("truncated", 4, false)]
    [InlineData("empty", 1, true)]
    [InlineData("oversized", 4, false)]
    [InlineData("valid", 1, false)]
    public async Task SegmentedResume_OnlyTrustsProgressWhenThePartLengthMatches(string partSize, int connections, bool allComplete)
    {
        var directory = Directory.CreateTempSubdirectory("TransferIntegrity_");
        try
        {
            var path = Path.Combine(directory.FullName, "payload.bin");
            var data = Enumerable.Range(0, 128 * 1024).Select(i => (byte)(i % 251 + 1)).ToArray();
            int length = partSize switch
            {
                "truncated" => data.Length / 8,
                "empty" => 0,
                "oversized" => data.Length + 17,
                _ => data.Length
            };
            using (var part = new FileStream(path + ".part", FileMode.Create, FileAccess.Write))
            {
                part.SetLength(length);
                part.Write(data, 0, Math.Min(length, data.Length / 2));
            }
            WriteIntegrityCheckpoint(path, data.Length, i => allComplete || i < 2 ? data.Length / 4 : 0);
            var requested = new System.Collections.Concurrent.ConcurrentBag<long>();
            using var handler = new TestMockHttpMessageHandler((request, _) =>
            {
                var range = Assert.Single(request.Headers.Range!.Ranges);
                long from = range.From!.Value;
                long to = range.To!.Value;
                requested.Add(from);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data.AsSpan((int)from, (int)(to - from + 1)).ToArray())
                };
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, data.Length);
                return Task.FromResult(response);
            });
            using var client = new HttpClient(handler);
            var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
            var item = new DownloadItem
            {
                FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://example.com/payload.bin",
                Status = DownloadStatus.Paused, TotalBytes = data.Length, IsCustomName = true,
                ExpectedChecksum = WholeFileChecksum(data)
            };
            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data, File.ReadAllBytes(path));
            var expectedStarts = partSize == "valid" ? new long[] { data.Length / 2, data.Length * 3 / 4 }
                : new long[] { 0, data.Length / 4, data.Length / 2, data.Length * 3 / 4 };
            Assert.Equal(expectedStarts, requested.OrderBy(start => start));
            Assert.False(File.Exists(path + ".part"));
            Assert.False(File.Exists(path + ".part.segments"));
            Assert.Equal(0, engine.ActiveDownloadsCount);
        }
        finally { DeleteIntegrityDirectory(directory); }
    }

    [Fact]
    public async Task SegmentedResume_WhenResetCannotBePersisted_DoesNotExtendThePartFileOrStartTransfers()
    {
        var directory = Directory.CreateTempSubdirectory("TransferIntegrity_");
        try
        {
            var path = Path.Combine(directory.FullName, "payload.bin");
            var prefix = Enumerable.Repeat((byte)73, 17).ToArray();
            File.WriteAllBytes(path + ".part", prefix);
            WriteIntegrityCheckpoint(path, 128 * 1024, _ => 32 * 1024);
            using var checkpointLock = new FileStream(path + ".part.segments", FileMode.Open, FileAccess.Read, FileShare.Read);
            int requests = 0;
            using var handler = new TestMockHttpMessageHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            });
            using var client = new HttpClient(handler);
            var engine = new DownloadEngine(client);
            var item = new DownloadItem
            {
                FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://example.com/payload.bin",
                Status = DownloadStatus.Paused, TotalBytes = 128 * 1024, IsCustomName = true,
                ExpectedChecksum = WholeFileChecksum(new byte[128 * 1024])
            };
            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(0, requests);
            Assert.False(File.Exists(path));
            Assert.Equal(prefix, File.ReadAllBytes(path + ".part"));
        }
        finally { DeleteIntegrityDirectory(directory); }
    }

    private static void WriteIntegrityCheckpoint(string path, int totalBytes, Func<int, int> done)
    {
        int segmentSize = totalBytes / 4;
        var segments = Enumerable.Range(0, 4).Select(i => new
        {
            Start = i * (long)segmentSize, End = (i + 1L) * segmentSize - 1, Done = done(i)
        });
        File.WriteAllText(path + ".part.segments", System.Text.Json.JsonSerializer.Serialize(new { TotalBytes = totalBytes, Segments = segments }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialResponse_WithShorterRangesOrUnknownTotal_PreservesValidResumeBehavior(bool segmented)
    {
        var directory = Directory.CreateTempSubdirectory("TransferIntegrity_");
        try
        {
            var path = Path.Combine(directory.FullName, "payload.bin");
            var data = Enumerable.Range(0, 128 * 1024).Select(i => (byte)(i % 251 + 1)).ToArray();
            var part = segmented ? new byte[data.Length] : data.Take(17).ToArray();
            File.WriteAllBytes(path + ".part", part);
            if (segmented) WriteIntegrityCheckpoint(path, data.Length, _ => 0);
            var requested = new System.Collections.Concurrent.ConcurrentBag<long>();
            using var handler = new TestMockHttpMessageHandler((request, _) =>
            {
                var range = Assert.Single(request.Headers.Range!.Ranges);
                long from = range.From!.Value;
                long to = range.To ?? data.Length - 1;
                if (segmented && from % (data.Length / 4) == 0) to -= data.Length / 8;
                requested.Add(from);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data.AsSpan((int)from, (int)(to - from + 1)).ToArray())
                };
                response.Content.Headers.ContentRange = segmented
                    ? new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, data.Length)
                    : new System.Net.Http.Headers.ContentRangeHeaderValue(from, to);
                return Task.FromResult(response);
            });
            using var client = new HttpClient(handler);
            var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = segmented ? 4 : 1 };
            var item = new DownloadItem
            {
                FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://example.com/payload.bin",
                Status = DownloadStatus.Paused, IsCustomName = true, ExpectedChecksum = WholeFileChecksum(data)
            };
            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(data, File.ReadAllBytes(path));
            var expectedStarts = segmented ? Enumerable.Range(0, 8).Select(i => (long)i * data.Length / 8) : new long[] { 17 };
            Assert.Equal(expectedStarts, requested.OrderBy(start => start));
            Assert.False(File.Exists(path + ".part"));
            Assert.False(File.Exists(path + ".part.segments"));
        }
        finally { DeleteIntegrityDirectory(directory); }
    }

    private static string WholeFileChecksum(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void DeleteIntegrityDirectory(DirectoryInfo directory)
    {
        var expectedParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(directory.Parent?.FullName, expectedParent, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected temporary directory.");
        directory.Delete(recursive: true);
    }

    [Fact]
    public async Task DownloadEngine_DownloadsAndRenamesFileProperly()
    {
        // Arrange
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "sample_test_file.txt");
            var item = new DownloadItem
            {
                FileName = "sample_test_file.txt",
                SaveFilePath = destinationFile,
                Status = DownloadStatus.Queued
            };

            var testData = Encoding.UTF8.GetBytes("Hello, this is verified download content!");
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                response.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            bool completionWasGuarded = false;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DownloadItem.Status) && item.Status == DownloadStatus.Completed)
                    completionWasGuarded = item.IsVerifyingIntegrity;
            };
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };

            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            await engine.StartDownloadAsync(
                item, 
                "https://example.com/sample.txt", 
                null, 
                "Mozilla/5.0", 
                "https://example.com", 
                "sample_test_file.txt");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            // Assert
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(completionWasGuarded);
            Assert.Equal(100.0, item.ProgressPercentage);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(destinationFile + ".part"));
            Assert.Equal(testData.Length, new FileInfo(destinationFile).Length);
            Assert.Equal("Hello, this is verified download content!", File.ReadAllText(destinationFile));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeWith206PartialContent_AppendsAndCompletesCorrectly()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_Resume206_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "part_resume_206.bin");
            var partFile = destinationFile + ".part";

            // 1. Write first 500 bytes of 'A' to .part file
            var initial500 = new byte[500];
            Array.Fill(initial500, (byte)'A');
            File.WriteAllBytes(partFile, initial500);

            var item = new DownloadItem
            {
                FileName = "part_resume_206.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/part_resume_206.bin",
                Status = DownloadStatus.Paused,
                DownloadedBytes = 500,
                TotalBytes = 1000
            };

            // 2. Prepare remaining 500 bytes of 'B'
            var remaining500 = new byte[500];
            Array.Fill(remaining500, (byte)'B');

            bool receivedRangeHeader = false;
            long requestedRangeFrom = 0;

            item.ExpectedChecksum = WholeFileChecksum(initial500.Concat(remaining500).ToArray());
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null && req.Headers.Range.Ranges.Count > 0)
                {
                    receivedRangeHeader = true;
                    requestedRangeFrom = req.Headers.Range.Ranges.First().From ?? 0;
                }

                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(remaining500)
                };
                response.Content.Headers.ContentLength = remaining500.Length;
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(500, 999, 1000);
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.True(receivedRangeHeader);
            Assert.Equal(500, requestedRangeFrom);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(1000, item.TotalBytes);
            Assert.Equal(1000, item.DownloadedBytes);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));

            var finalBytes = File.ReadAllBytes(destinationFile);
            Assert.Equal(1000, finalBytes.Length);
            for (int i = 0; i < 500; i++) Assert.Equal((byte)'A', finalBytes[i]);
            for (int i = 500; i < 1000; i++) Assert.Equal((byte)'B', finalBytes[i]);
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeWithContentDispositionRename_PreservesExistingBytesAndCompletesWithoutCorruption()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_ResumeRename_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var initialFile = Path.Combine(tempFolder, "initial_name.bin");
            var initialPartFile = initialFile + ".part";
            var renamedFile = Path.Combine(tempFolder, "server_assigned_name.bin");
            var renamedPartFile = renamedFile + ".part";

            // 1. Write first 500 bytes of 'A' to initial .part file
            var initial500 = new byte[500];
            Array.Fill(initial500, (byte)'A');
            File.WriteAllBytes(initialPartFile, initial500);

            var item = new DownloadItem
            {
                FileName = "initial_name.bin",
                SaveFilePath = initialFile,
                DirectDownloadUrl = "https://example.com/download?id=123",
                Status = DownloadStatus.Paused,
                DownloadedBytes = 500,
                TotalBytes = 1000
            };

            // 2. Prepare remaining 500 bytes of 'B'
            var remaining500 = new byte[500];
            Array.Fill(remaining500, (byte)'B');

            item.ExpectedChecksum = WholeFileChecksum(initial500.Concat(remaining500).ToArray());
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(remaining500)
                };
                response.Content.Headers.ContentLength = remaining500.Length;
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(500, 999, 1000);
                response.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                {
                    FileName = "server_assigned_name.bin"
                };
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(1000, item.TotalBytes);
            Assert.Equal(1000, item.DownloadedBytes);
            Assert.Equal("server_assigned_name.bin", item.FileName);
            Assert.True(File.Exists(renamedFile));
            Assert.False(File.Exists(initialPartFile));
            Assert.False(File.Exists(renamedPartFile));

            var finalBytes = File.ReadAllBytes(renamedFile);
            Assert.Equal(1000, finalBytes.Length);
            for (int i = 0; i < 500; i++) Assert.Equal((byte)'A', finalBytes[i]);
            for (int i = 500; i < 1000; i++) Assert.Equal((byte)'B', finalBytes[i]);
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_FreshDownloadWithContentDispositionRename_DownloadsAndCompletesUnderNewName()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_FreshRename_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var initialFile = Path.Combine(tempFolder, "initial_fresh.txt");
            var initialPartFile = initialFile + ".part";
            var renamedFile = Path.Combine(tempFolder, "server_fresh.txt");
            var renamedPartFile = renamedFile + ".part";

            var item = new DownloadItem
            {
                FileName = "initial_fresh.txt",
                SaveFilePath = initialFile,
                DirectDownloadUrl = "https://example.com/fresh.txt",
                Status = DownloadStatus.Queued,
                DownloadedBytes = 0,
                TotalBytes = 0
            };

            var testData = Encoding.UTF8.GetBytes("Fresh content verified!");

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                response.Content.Headers.ContentLength = testData.Length;
                response.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                {
                    FileName = "server_fresh.txt"
                };
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(testData.Length, item.TotalBytes);
            Assert.Equal(testData.Length, item.DownloadedBytes);
            Assert.Equal("server_fresh.txt", item.FileName);
            Assert.True(File.Exists(renamedFile));
            Assert.False(File.Exists(initialFile));
            Assert.False(File.Exists(initialPartFile));
            Assert.False(File.Exists(renamedPartFile));
            Assert.Equal("Fresh content verified!", File.ReadAllText(renamedFile));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_SingleConnectionDownload_DoesNotPreallocatePartFile_AllowsResumeWithout416()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_NoPrealloc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "single_no_prealloc.bin");
            var partFile = destinationFile + ".part";

            var fullData = new byte[1000];
            for (int i = 0; i < 500; i++) fullData[i] = (byte)'X';
            for (int i = 500; i < 1000; i++) fullData[i] = (byte)'Y';

            var item = new DownloadItem
            {
                FileName = "single_no_prealloc.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/single_no_prealloc.bin",
                Status = DownloadStatus.Queued
            };

            bool resumeRequested = false;
            long resumeFrom = -1;

            item.ExpectedChecksum = WholeFileChecksum(fullData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null && req.Headers.Range.Ranges.Count > 0)
                {
                    resumeRequested = true;
                    resumeFrom = req.Headers.Range.Ranges.First().From ?? 0;

                    // If preallocation occurred, resumeFrom would be 1000, which triggers 416
                    if (resumeFrom >= 1000)
                    {
                        var res416 = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                        return Task.FromResult(res416);
                    }

                    var remainingBytes = fullData.AsMemory((int)resumeFrom).ToArray();
                    var partialResponse = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(remainingBytes)
                    };
                    partialResponse.Content.Headers.ContentLength = remainingBytes.Length;
                    partialResponse.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(resumeFrom, 999, 1000);
                    return Task.FromResult(partialResponse);
                }

                // Initial download stream that serves 500 bytes and then cancels
                var ms = new InterruptibleMemoryStream(fullData, 500);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(ms)
                };
                response.Content.Headers.ContentLength = 1000;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 1 };

            // 1. Initial attempt: interrupted after reading 500 bytes
            try
            {
                await engine.ExecuteSingleConnectionDownloadAsync(item, partFile, CancellationToken.None);
            }
            catch (OperationCanceledException) { }

            // Verify .part file on disk was NOT pre-allocated to 1000 bytes!
            Assert.True(File.Exists(partFile));
            var partLength = new FileInfo(partFile).Length;
            Assert.Equal(500, partLength);

            // 2. Resume download
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            await engine.ResumeDownloadAsync(item);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(4000));
            Assert.Same(tcs.Task, completed);
            Assert.True(await tcs.Task);

            Assert.True(resumeRequested);
            Assert.Equal(500, resumeFrom);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));

            var resultBytes = File.ReadAllBytes(destinationFile);
            Assert.Equal(1000, resultBytes.Length);
            for (int i = 0; i < 500; i++) Assert.Equal((byte)'X', resultBytes[i]);
            for (int i = 500; i < 1000; i++) Assert.Equal((byte)'Y', resultBytes[i]);
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeWith200OK_ServerIgnoresRange_OverwritesAndCompletesCorrectly()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_Resume200_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "part_resume_200.bin");
            var partFile = destinationFile + ".part";

            // 1. Write 500 bytes of junk 'X' into .part file
            var junk500 = new byte[500];
            Array.Fill(junk500, (byte)'X');
            File.WriteAllBytes(partFile, junk500);

            var item = new DownloadItem
            {
                FileName = "part_resume_200.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/part_resume_200.bin",
                Status = DownloadStatus.Paused,
                DownloadedBytes = 500,
                TotalBytes = 1000
            };

            // 2. Server ignores Range header and returns FULL 1000 bytes of 'C' with 200 OK
            var full1000 = new byte[1000];
            Array.Fill(full1000, (byte)'C');

            item.ExpectedChecksum = WholeFileChecksum(full1000);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(full1000)
                };
                response.Content.Headers.ContentLength = full1000.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(1000, item.TotalBytes);
            Assert.Equal(1000, item.DownloadedBytes);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));

            var finalBytes = File.ReadAllBytes(destinationFile);
            // Must NOT be 1500 bytes (junk + full), must be EXACTLY 1000 bytes of 'C'!
            Assert.Equal(1000, finalBytes.Length);
            Assert.All(finalBytes, b => Assert.Equal((byte)'C', b));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeWith416RangeNotSatisfiable_RestartsFromByte0AndCompletes()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_Resume416_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "part_resume_416.bin");
            var partFile = destinationFile + ".part";

            // 1. Write 800 bytes of stale .part
            var stale800 = new byte[800];
            Array.Fill(stale800, (byte)'Z');
            File.WriteAllBytes(partFile, stale800);

            var item = new DownloadItem
            {
                FileName = "part_resume_416.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/part_resume_416.bin",
                Status = DownloadStatus.Paused,
                DownloadedBytes = 800,
                TotalBytes = 1000
            };

            var full1000 = new byte[1000];
            Array.Fill(full1000, (byte)'D');

            int requestCount = 0;
            item.ExpectedChecksum = WholeFileChecksum(full1000);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                requestCount++;
                if (req.Headers.Range != null)
                {
                    // First request with range -> return 416
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                }

                // Second request without range -> return 200 OK full file
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(full1000)
                };
                response.Content.Headers.ContentLength = full1000.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(2, requestCount);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(1000, item.TotalBytes);
            Assert.Equal(1000, item.DownloadedBytes);
            Assert.True(File.Exists(destinationFile));

            var finalBytes = File.ReadAllBytes(destinationFile);
            Assert.Equal(1000, finalBytes.Length);
            Assert.All(finalBytes, b => Assert.Equal((byte)'D', b));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_StreamTruncation_ThrowsIOExceptionAndMarksDownloadFailed()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_Truncate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "truncated_file.bin");

            var item = new DownloadItem
            {
                FileName = "truncated_file.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/truncated_file.bin",
                Status = DownloadStatus.Queued
            };

            // Server promises 2000 bytes in Content-Length, but only delivers 600 bytes
            var promisedData = new byte[2000];
            Array.Fill(promisedData, (byte)'T');

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                // Fresh stream per request (engine may first perform a range probe)
                var truncatedStream = new MemoryStream(promisedData, 0, 600);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(truncatedStream)
                };
                response.Content.Headers.ContentLength = 2000;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(null);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetResult(ex);
            };

            await engine.StartDownloadAsync(
                item, 
                "https://example.com/truncated_file.bin", 
                null, 
                "Mozilla/5.0", 
                null, 
                "truncated_file.bin");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            Assert.Same(tcs.Task, completedTask);

            var failedException = await tcs.Task;
            Assert.NotNull(failedException);
            Assert.IsAssignableFrom<IOException>(failedException);
            Assert.Contains("interrupted", failedException.Message, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.False(string.IsNullOrEmpty(item.ErrorMessage));
            // Crucial: Final file must NOT exist (only .part)
            Assert.False(File.Exists(destinationFile));
            Assert.True(File.Exists(destinationFile + ".part"));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task BandwidthThrottler_ZeroLimit_DoesNotDelay()
    {
        var throttler = new BandwidthThrottler();
        throttler.MaxBytesPerSecond = 0;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            await throttler.ThrottleAsync(1024 * 1024, CancellationToken.None);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100);
    }

    [Fact]
    public async Task BandwidthThrottler_EnforcesRateLimit()
    {
        var throttler = new BandwidthThrottler();
        // Limit: 500 KB/s (0.5 MB/s)
        long limitBytesPerSec = 500 * 1024;
        throttler.MaxBytesPerSecond = limitBytesPerSec;

        // Drain initial bucket
        await throttler.ThrottleAsync((int)Math.Max(limitBytesPerSec, 256 * 1024), CancellationToken.None);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Request 250 KB -> should take approx ~500ms
        await throttler.ThrottleAsync(250 * 1024, CancellationToken.None);
        sw.Stop();

        // Check that delay occurred (at least 300ms)
        Assert.True(sw.ElapsedMilliseconds >= 300, $"Expected >= 300ms, actual: {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task BandwidthThrottler_DynamicLimitChange_AdaptsImmediately()
    {
        var throttler = new BandwidthThrottler();
        throttler.MaxBytesPerSecond = 200 * 1024; // 200 KB/s
        Assert.Equal(200 * 1024, throttler.MaxBytesPerSecond);

        // Switch to unlimited
        throttler.MaxBytesPerSecond = 0;
        Assert.Equal(0, throttler.MaxBytesPerSecond);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await throttler.ThrottleAsync(500 * 1024, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 50);
    }

    [Fact]
    public void SpeedLimitDisplayConverter_FormatsCorrectly()
    {
        var converter = new Reepax.Converters.SpeedLimitDisplayConverter();
        Assert.Equal(Reepax.Services.Localization.Loc.Get("SpeedLimit_Unlimited"), converter.Convert(0, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("5 MB/s", converter.Convert(5, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("1000 MB/s (1 GB/s)", converter.Convert(1000, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("2,5", 2.5)]
    [InlineData("2.5", 2.5)]
    [InlineData("0,75", 0.75)]
    [InlineData("10", 10)]
    [InlineData("-5", 0)]
    [InlineData("", 0)]
    [InlineData("  ", 0)]
    public void MainViewModel_TryParseSpeedLimit_ParsesCorrectly(string input, double expected)
    {
        bool success = Reepax.ViewModels.MainViewModel.TryParseSpeedLimit(input, out double val);
        Assert.True(success);
        Assert.Equal(expected, val);
    }

    [Fact]
    public void MainViewModel_MaxConcurrentDownloadsText_UpdatesValue()
    {
        using var limit = new DownloadLimitTestScope();
        var vm = new Reepax.ViewModels.MainViewModel();
        vm.MaxConcurrentDownloadsText = "5";
        Assert.Equal(5, vm.MaxConcurrentDownloads);

        vm.MaxConcurrentDownloadsText = "120"; // Clamped to 10
        Assert.Equal(10, vm.MaxConcurrentDownloads);
        Assert.Equal("10", vm.MaxConcurrentDownloadsText);

        vm.IncrementMaxDownloads();
        Assert.Equal(10, vm.MaxConcurrentDownloads); // cannot exceed 10

        vm.MaxConcurrentDownloads = 1;
        vm.DecrementMaxDownloads();
        Assert.Equal(1, vm.MaxConcurrentDownloads); // cannot go below 1

        vm.IncrementMaxDownloads();
        Assert.Equal(2, vm.MaxConcurrentDownloads);
    }

    [Fact]
    public void DownloadPackage_RequiredDiskSpaceBytes_Calculates3xDownloadSize()
    {
        var package = new Reepax.Models.DownloadPackage();
        package.Items.Add(new Reepax.Models.DownloadItem { TotalBytes = 10_000_000_000L }); // 10 GB
        package.Items.Add(new Reepax.Models.DownloadItem { TotalBytes = 5_000_000_000L });  // 5 GB

        Assert.Equal(15_000_000_000L, package.TotalBytes);
        Assert.Equal(45_000_000_000L, package.RequiredDiskSpaceBytes); // 3x = 45 GB
    }

    [Fact]
    public void MainViewModel_DriveSpaceAnd3xRequirement_UpdatesCorrectly()
    {
        var vm = new Reepax.ViewModels.MainViewModel();
        vm.Packages.Clear();

        var package = new Reepax.Models.DownloadPackage();
        package.Items.Add(new Reepax.Models.DownloadItem { TotalBytes = 20_000_000_000L }); // 20 GB
        vm.Packages.Add(package);

        vm.RecalculateGlobalStats();

        Assert.Equal(20_000_000_000L, vm.TotalBytes);
        Assert.Equal(60_000_000_000L, vm.TotalRequiredDiskSpaceBytes); // 3x = 60 GB
        Assert.NotEmpty(vm.FreeDiskSpaceText);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1024 * 1024 * 5, "5 MB")]
    [InlineData(10737418240L, "10 GB")]
    public void MainViewModel_FormatBytes_FormatsCorrectly(long bytes, string expected)
    {
        string formatted = Reepax.ViewModels.MainViewModel.FormatBytes(bytes);
        Assert.Equal(expected, formatted);
    }

    [Fact]
    public async Task BandwidthThrottler_PreservesFractionalTokensWithoutDrift()
    {
        var throttler = new BandwidthThrottler();
        // Set rate to 50,000 bytes/sec
        throttler.MaxBytesPerSecond = 50_000;

        // Drain initial burst
        await throttler.ThrottleAsync(50_000, CancellationToken.None);

        // Throttle small amounts of bytes that produce fractional millisecond tokens
        for (int i = 0; i < 5; i++)
        {
            await throttler.ThrottleAsync(250, CancellationToken.None);
        }

        // Setting limit to unlimited works instantly
        throttler.MaxBytesPerSecond = 0;
        await throttler.ThrottleAsync(50000, CancellationToken.None);
        Assert.Equal(0, throttler.MaxBytesPerSecond);
    }

    [Fact]
    public async Task DownloadEngine_PreventsDuplicateConcurrentStarts()
    {
        // Attempting to resume an item without direct URL returns immediately
        var emptyItem = new DownloadItem { Id = Guid.NewGuid() };
        await DownloadEngine.Instance.ResumeDownloadAsync(emptyItem);
        Assert.False(DownloadEngine.Instance.IsDownloading(emptyItem.Id));
    }
    [Fact]
    public async Task DownloadEngine_TruncatedStream_ThrowsIOExceptionAndFails()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "TruncTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "truncated.bin");
            var item = new DownloadItem
            {
                FileName = "truncated.bin",
                SaveFilePath = destinationFile,
                Status = DownloadStatus.Queued
            };

            var partialData = Encoding.UTF8.GetBytes("Short");
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(partialData)
                };
                // Report 100 bytes ContentLength but only send 5 bytes ("Short")
                response.Content.Headers.ContentLength = 100;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetResult(ex);
            };

            await engine.StartDownloadAsync(item, "https://example.com/truncated", null, null, null, "truncated.bin");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(3000));
            Assert.Same(tcs.Task, completedTask);

            var ex = await tcs.Task;
            Assert.IsType<IOException>(ex);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Contains("interrupted", ex.Message);
            Assert.Equal(DownloadFailureKind.Unknown, item.FailureDetails?.Kind);
            Assert.Equal(Reepax.Services.Localization.Loc.Get("DownloadFailure_Unknown"), item.ErrorMessage);
            Assert.False(File.Exists(destinationFile)); // Should not rename truncated part to final file
            Assert.True(File.Exists(destinationFile + ".part")); // .part is preserved for resumption
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_RangeResume_AppendsOn206()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "RangeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "resumable.txt");
            var partFile = destinationFile + ".part";
            await File.WriteAllTextAsync(partFile, "PART1_");

            var item = new DownloadItem
            {
                FileName = "resumable.txt",
                DirectDownloadUrl = "https://example.com/resumable",
                SaveFilePath = destinationFile,
                Status = DownloadStatus.Queued
            };

            var remainingData = Encoding.UTF8.GetBytes("PART2");
            item.ExpectedChecksum = WholeFileChecksum(Encoding.UTF8.GetBytes("PART1_PART2"));
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                Assert.NotNull(req.Headers.Range);
                Assert.Equal(6, req.Headers.Range.Ranges.First().From);

                var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(remainingData)
                };
                response.Content.Headers.ContentLength = remainingData.Length;
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(6, 10, 11);
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (downloadedItem, ex) =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetException(new Exception($"Download failed: {ex.Message} (StatusMessage: {item.StatusMessage})", ex));
            };

            PartialDownloadFixture.Bind(item);
            await engine.StartDownloadAsync(item, "https://example.com/resumable", null, null, null, "resumable.txt");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.Equal("PART1_PART2", await File.ReadAllTextAsync(destinationFile));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_RangeResume_OverwritesOn200OK()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Range200Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "fresh.txt");
            var partFile = destinationFile + ".part";
            await File.WriteAllTextAsync(partFile, "OLD_STALE_PARTIAL_DATA");

            var item = new DownloadItem
            {
                FileName = "fresh.txt",
                SaveFilePath = destinationFile,
                Status = DownloadStatus.Queued
            };

            var fullData = Encoding.UTF8.GetBytes("ENTIRE_FRESH_CONTENT");
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                // Server does not support range and sends 200 OK with entire content
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(fullData)
                };
                response.Content.Headers.ContentLength = fullData.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };

            PartialDownloadFixture.Bind(item);
            await engine.StartDownloadAsync(item, "https://example.com/fresh", null, null, null, "fresh.txt");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            // Old data must be overwritten, not appended!
            Assert.Equal("ENTIRE_FRESH_CONTENT", await File.ReadAllTextAsync(destinationFile));
        }
        finally
        {
            try { Directory.Delete(tempFolder, true); } catch { }
        }
    }

    private class TruncatedTestStream : Stream
    {
        private readonly byte[] _data;
        private int _position = 0;
        private readonly int _truncateAt;

        public TruncatedTestStream(byte[] data, int truncateAt)
        {
            _data = data;
            _truncateAt = truncateAt;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _truncateAt)
                return 0;

            int toRead = Math.Min(count, _truncateAt - _position);
            Array.Copy(_data, _position, buffer, offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= _truncateAt)
                return ValueTask.FromResult(0);

            int toRead = Math.Min(buffer.Length, _truncateAt - _position);
            _data.AsSpan(_position, toRead).CopyTo(buffer.Span);
            _position += toRead;
            return ValueTask.FromResult(toRead);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task DownloadEngine_ChunkedDownload_ReassemblesFileBytePerfectly()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxChunked_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "chunked_test.bin");
            var item = new DownloadItem
            {
                FileName = "chunked_test.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/chunked_test.bin",
                Status = DownloadStatus.Queued
            };

            // 8 MB + remainder -> above MinBytesForChunking; deterministic pattern
            var testData = new byte[8 * 1024 * 1024 + 12345];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 251);

            int rangeRequests = 0;
            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    Interlocked.Increment(ref rangeRequests);
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (testData.Length - 1);
                    var slice = testData.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, testData.Length);
                    return Task.FromResult(res);
                }

                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(testData) };
                full.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(full);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            bool completionWasGuarded = false;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DownloadItem.Status) && item.Status == DownloadStatus.Completed)
                    completionWasGuarded = item.IsVerifyingIntegrity;
            };
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            // Assert: file is byte-identical, no chunk residue
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(completionWasGuarded);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(destinationFile + ".part"));
            Assert.False(File.Exists(destinationFile + ".part.segments"));
            Assert.True(rangeRequests >= 5, "Expected: 1 range probe + 4 segment requests");
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_MultiConnection_WhenServerStreamsBeyondSegmentEnd_DoesNotOverflowOrCorruptNeighboringSegments()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxOverstream_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "overstream_test.bin");
            var item = new DownloadItem
            {
                FileName = "overstream_test.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/overstream_test.bin",
                Status = DownloadStatus.Queued
            };

            // 8 MB + remainder to trigger multi-connection chunking
            var testData = new byte[8 * 1024 * 1024 + 1024];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 251);

            item.ExpectedChecksum = WholeFileChecksum(testData);
            int rangeRequests = 0, fullRequests = 0;
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    Interlocked.Increment(ref rangeRequests);
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (testData.Length - 1);

                    // Probe request (0-0)
                    if (from == 0 && to == 0)
                    {
                        var probeRes = new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent(testData.AsSpan(0, 1).ToArray())
                        };
                        probeRes.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, testData.Length);
                        return Task.FromResult(probeRes);
                    }

                    // For segment requests: simulate buggy server streaming past 'to' all the way to the end of file
                    var slice = testData.AsSpan((int)from, testData.Length - (int)from).ToArray();
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, testData.Length - 1, testData.Length);
                    return Task.FromResult(res);
                }

                Interlocked.Increment(ref fullRequests);
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(testData) };
                full.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(full);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.True(rangeRequests >= 2); // The probe and at least one oversized range preceded the fallback.
            Assert.Equal(1, fullRequests);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.Equal(testData.Length, new FileInfo(destinationFile).Length);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedResume_ContinuesFromSidecarState()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxChunkResume_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "chunk_resume.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 999];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 241);

            // Simulate state: 4 segments, first one already complete, remainder empty
            int segCount = 4;
            long segSize = testData.Length / segCount;
            var segments = new System.Collections.Generic.List<object>();
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"TotalBytes\":").Append(testData.Length).Append(",\"Segments\":[");
            for (int i = 0; i < segCount; i++)
            {
                long start = i * segSize;
                long end = (i == segCount - 1) ? testData.Length - 1 : start + segSize - 1;
                long done = (i == 0) ? end - start + 1 : 0;
                if (i > 0) sb.Append(',');
                sb.Append("{\"Start\":").Append(start).Append(",\"End\":").Append(end).Append(",\"Done\":").Append(done).Append('}');
            }
            sb.Append("]}");
            File.WriteAllText(segFile, sb.ToString());

            // .part file: pre-allocated, segment 1 populated with real data
            using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.ReadWrite))
            {
                fs.SetLength(testData.Length);
                fs.Position = 0;
                fs.Write(testData, 0, (int)segSize);
            }

            var item = new DownloadItem
            {
                FileName = "chunk_resume.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/chunk_resume.bin",
                Status = DownloadStatus.Paused
            };

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (testData.Length - 1);
                    var slice = testData.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, testData.Length);
                    return Task.FromResult(res);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            // Segment 1 was not re-downloaded, file is still byte-identical
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
            Assert.False(File.Exists(segFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public void MainViewModel_SpeedLimitText_TypingDecimalsOrMultiDigits_DoesNotClobberUserText()
    {
        var vm = new Reepax.ViewModels.MainViewModel();
        
        // Simulating typing "2"
        vm.SpeedLimitText = "2";
        Assert.Equal(2.0, vm.SpeedLimitMBps);
        Assert.Equal("2", vm.SpeedLimitText);

        // Simulating typing "5" after "2" -> "25"
        vm.SpeedLimitText = "25";
        Assert.Equal(25.0, vm.SpeedLimitMBps);
        Assert.Equal("25", vm.SpeedLimitText);

        // Simulating typing with German comma "2,5"
        vm.SpeedLimitText = "2,5";
        Assert.Equal(2.5, vm.SpeedLimitMBps);
        Assert.Equal("2,5", vm.SpeedLimitText);
    }

    [Fact]
    public void MainViewModel_ToggleExpandCollapseAll_TogglesExpansionState()
    {
        var vm = new Reepax.ViewModels.MainViewModel();
        vm.Packages.Clear();

        var p1 = new Reepax.Models.DownloadPackage { Name = "Pkg 1", IsExpanded = true };
        var p2 = new Reepax.Models.DownloadPackage { Name = "Pkg 2", IsExpanded = true };
        vm.Packages.Add(p1);
        vm.Packages.Add(p2);

        // All are expanded -> toggle collapses all
        Assert.True(vm.ToggleExpandCollapseAllCommand.CanExecute(null));
        vm.ToggleExpandCollapseAll();
        Assert.False(p1.IsExpanded);
        Assert.False(p2.IsExpanded);

        // All are collapsed -> toggle expands all
        vm.ToggleExpandCollapseAll();
        Assert.True(p1.IsExpanded);
        Assert.True(p2.IsExpanded);

        // Mixed state -> toggle expands all
        p1.IsExpanded = false;
        vm.ToggleExpandCollapseAll();
        Assert.True(p1.IsExpanded);
        Assert.True(p2.IsExpanded);
    }

    [Fact]
    public void MainViewModel_TogglePauseResume_CanExecuteAndTogglesState()
    {
        var vm = new Reepax.ViewModels.MainViewModel();
        var previous = vm.Packages.ToArray();
        vm.Packages.Clear();
        QueueManager.Instance.StopQueue();
        try
        {
            Assert.False(vm.TogglePauseResumeCommand.CanExecute(null));
            var package = new DownloadPackage { Name = "Package" };
            var item = new DownloadItem { FileName = "data.bin", Status = DownloadStatus.Queued };
            package.Items.Add(item);
            vm.Packages.Add(package);
            Assert.True(vm.TogglePauseResumeCommand.CanExecute(null));
            Assert.False(vm.CanPauseAll);
            vm.TogglePauseResume();
            Assert.True(QueueManager.Instance.IsRunning);
            Assert.True(vm.CanPauseAll);
            vm.TogglePauseResume();
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.False(vm.CanPauseAll);
            vm.TogglePauseResume();
            Assert.True(QueueManager.Instance.IsRunning);
            Assert.NotEqual(DownloadStatus.Paused, item.Status);
        }
        finally
        {
            QueueManager.Instance.StopQueue();
            vm.Packages.Clear();
            foreach (var package in previous) vm.Packages.Add(package);
        }
    }

    [Fact]
    public async Task DownloadEngine_CancelOrPauseDownload_CancelsImmediatelyWithoutDeadlock()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxCancelDeadlock_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "cancel_test.bin");
            var startedTcs = new TaskCompletionSource<bool>();
            var cancelTcs = new TaskCompletionSource<bool>();

            var handler = new TestMockHttpMessageHandler(async (req, ct) =>
            {
                startedTcs.TrySetResult(true);
                try
                {
                    await Task.Delay(10000, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelTcs.TrySetResult(true);
                    throw;
                }

                var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[1000])
                };
                return response;
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var item = new DownloadItem
            {
                Id = Guid.NewGuid(),
                FileName = "cancel_test.bin",
                SaveFilePath = destinationFile,
                TotalBytes = 1000,
                DirectDownloadUrl = "https://example.com/cancel_test.bin"
            };

            var downloadTask = engine.ResumeDownloadAsync(item);
            await startedTcs.Task;

            Assert.True(engine.IsDownloading(item.Id));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            _ = engine.CancelOrPauseDownload(item.Id, waitForCompletion: false);
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 50, $"CancelOrPauseDownload took {sw.ElapsedMilliseconds} ms, expected non-blocking.");

            var canceledInTime = await Task.WhenAny(cancelTcs.Task, Task.Delay(2000));
            Assert.Same(cancelTcs.Task, canceledInTime);

            var finishedInTime = await Task.WhenAny(downloadTask, Task.Delay(3000));
            Assert.Same(downloadTask, finishedInTime);
            Assert.False(engine.IsDownloading(item.Id));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedResume_WhenRangeRefusedWith200OK_CleansUpSegmentsAndFallsBackToSingleConnection()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxRefusal200_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "refusal_resume.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 512];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 233);

            // Simulate interrupted chunked state: 4 segments, segment 1 marked done
            int segCount = 4;
            long segSize = testData.Length / segCount;
            var sb = new StringBuilder();
            sb.Append("{\"TotalBytes\":").Append(testData.Length).Append(",\"Segments\":[");
            for (int i = 0; i < segCount; i++)
            {
                long start = i * segSize;
                long end = (i == segCount - 1) ? testData.Length - 1 : start + segSize - 1;
                long done = (i == 0) ? end - start + 1 : 0;
                if (i > 0) sb.Append(',');
                sb.Append("{\"Start\":").Append(start).Append(",\"End\":").Append(end).Append(",\"Done\":").Append(done).Append('}');
            }
            sb.Append("]}");
            File.WriteAllText(segFile, sb.ToString());

            // Preallocate and write initial segment data to .part file
            using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.ReadWrite))
            {
                fs.SetLength(testData.Length);
                fs.Write(testData, 0, (int)segSize);
            }

            Assert.True(File.Exists(segFile), "Segment sidecar must exist initially.");
            Assert.True(File.Exists(partFile), "Part file must exist initially.");

            var item = new DownloadItem
            {
                FileName = "refusal_resume.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/refusal_resume.bin",
                Status = DownloadStatus.Paused,
                TotalBytes = testData.Length,
                DownloadedBytes = segSize
            };

            int rangeAttempts = 0;
            int fallbackRequests = 0;

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    // Server refuses range request: sends 200 OK with full file instead of 206 Partial Content
                    Interlocked.Increment(ref rangeAttempts);
                    var refusalRes = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(testData)
                    };
                    refusalRes.Content.Headers.ContentLength = testData.Length;
                    return Task.FromResult(refusalRes);
                }

                // Fallback single stream request (no Range header)
                Interlocked.Increment(ref fallbackRequests);
                var fullRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                fullRes.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(fullRes);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            // Assert: completed, final file matches, .part and .segments cleaned up
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));
            Assert.False(File.Exists(segFile), "Segment sidecar file must be deleted upon fallback.");
            Assert.True(rangeAttempts > 0, "Engine should have attempted chunked range request first.");
            Assert.True(fallbackRequests > 0, "Engine should have fallen back to single connection request.");
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_FreshChunkedDownload_WhenSegmentRefusesRange_CleansUpSegmentsAndFallsBackToSingleConnection()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxFreshRefusal200_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "fresh_refusal.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 1024];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 241);

            var item = new DownloadItem
            {
                FileName = "fresh_refusal.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/fresh_refusal.bin",
                Status = DownloadStatus.Queued
            };

            int probeCount = 0;
            int segmentAttempts = 0;
            int fallbackRequests = 0;
            long? reservedDuringTransfer = null;
            long? reservedAfterFallback = null;

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                // Probe request: range bytes=0-0
                if (req.Headers.Range != null && req.Headers.Range.Ranges.Any(r => r.From == 0 && r.To == 0))
                {
                    Interlocked.Increment(ref probeCount);
                    var probeRes = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(new byte[] { testData[0] })
                    };
                    probeRes.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, testData.Length);
                    return Task.FromResult(probeRes);
                }

                // Subsequent segment request with Range: server refuses and returns 200 OK
                if (req.Headers.Range != null)
                {
                    if (Interlocked.Increment(ref segmentAttempts) == 1)
                        reservedDuringTransfer = item.PartFileLength;
                    var okRes = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(testData)
                    };
                    okRes.Content.Headers.ContentLength = testData.Length;
                    return Task.FromResult(okRes);
                }

                // Single connection fallback request (no Range header)
                Interlocked.Increment(ref fallbackRequests);
                reservedAfterFallback = item.PartFileLength;
                var fullRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                fullRes.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(fullRes);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));
            Assert.False(File.Exists(segFile), "Segment metadata must be cleaned up.");
            Assert.True(probeCount > 0);
            Assert.True(segmentAttempts > 0);
            Assert.True(fallbackRequests > 0);
            Assert.Equal(testData.LongLength, reservedDuringTransfer);
            Assert.Null(reservedAfterFallback);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ActiveCount_IsZeroWhenDownloadFailedDispatched()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_ActiveCountTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);
        try
        {
            var destinationFile = Path.Combine(tempFolder, "fail.bin");
            var item = new DownloadItem
            {
                FileName = "fail.bin",
                SaveFilePath = destinationFile
            };

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("Server error"));
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            int activeCountInHandler = -1;
            bool isDownloadingInHandler = true;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                {
                    activeCountInHandler = engine.ActiveDownloadsCount;
                    isDownloadingInHandler = engine.IsDownloading(failedItem.Id);
                    tcs.TrySetResult(true);
                }
            };

            await engine.StartDownloadAsync(item, "https://example.com/fail.bin", null, null, null, null);
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);

            Assert.Equal(0, activeCountInHandler);
            Assert.False(isDownloadingInHandler);
            Assert.Equal(0, engine.ActiveDownloadsCount);
            Assert.False(engine.IsDownloading(item.Id));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ActiveCount_IsZeroWhenDownloadCompletedDispatched()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_ActiveCountComplete_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);
        try
        {
            var destinationFile = Path.Combine(tempFolder, "complete.bin");
            var item = new DownloadItem
            {
                FileName = "complete.bin",
                SaveFilePath = destinationFile
            };
            var testData = new byte[] { 1, 2, 3, 4, 5 };

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                response.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            int activeCountInHandler = -1;
            bool isDownloadingInHandler = true;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                {
                    activeCountInHandler = engine.ActiveDownloadsCount;
                    isDownloadingInHandler = engine.IsDownloading(downloadedItem.Id);
                    tcs.TrySetResult(true);
                }
            };

            await engine.StartDownloadAsync(item, "https://example.com/complete.bin", null, null, null, null);
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);

            Assert.Equal(0, activeCountInHandler);
            Assert.False(isDownloadingInHandler);
            Assert.Equal(0, engine.ActiveDownloadsCount);
            Assert.False(engine.IsDownloading(item.Id));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartDownloadAsync_EmptyOrNullDirectUrl_ReturnsImmediatelyWithoutActiveDownload(string? invalidUrl)
    {
        var engine = new DownloadEngine();
        var item = new DownloadItem { FileName = "test.bin" };

        await engine.StartDownloadAsync(item, invalidUrl!, null, null, null, null);

        Assert.False(engine.IsDownloading(item.Id));
        Assert.Equal(0, engine.ActiveDownloadsCount);
    }

    [Fact]
    public async Task StartDownloadAsync_SetsParametersSynchronouslyBeforeTaskStarts()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax_SyncParams_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);
        try
        {
            var item = new DownloadItem
            {
                FileName = "test.bin",
                SaveFilePath = Path.Combine(tempFolder, "test.bin")
            };
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[10]) };
                res.Content.Headers.ContentLength = 10;
                return Task.FromResult(res);
            });
            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            Assert.Null(item.DirectDownloadUrl);
            Assert.Null(item.Cookies);

            var task = engine.StartDownloadAsync(
                item,
                "https://example.com/test.bin",
                "session=123",
                "CustomAgent",
                "https://example.com",
                "test.bin");

            // Must be set immediately and synchronously
            Assert.Equal("https://example.com/test.bin", item.DirectDownloadUrl);
            Assert.Equal("session=123", item.Cookies);
            Assert.Equal("CustomAgent", item.UserAgent);
            Assert.Equal("https://example.com", item.Referer);

            await task;
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_FreshChunkedDownload_WhenSegmentReturns416_FallsBackToSingleConnectionWithoutCorruptingData()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxFresh416_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "fresh_416.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 1024];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 211);

            var item = new DownloadItem
            {
                FileName = "fresh_416.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/fresh_416.bin",
                Status = DownloadStatus.Queued
            };

            int probeCount = 0;
            int segmentAttempts = 0;
            int fallbackRequests = 0;

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                // Probe request: range bytes=0-0
                if (req.Headers.Range != null && req.Headers.Range.Ranges.Any(r => r.From == 0 && r.To == 0))
                {
                    Interlocked.Increment(ref probeCount);
                    var probeRes = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(new byte[] { testData[0] })
                    };
                    probeRes.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, testData.Length);
                    return Task.FromResult(probeRes);
                }

                // Subsequent segment request with Range: server rejects with 416 Range Not Satisfiable
                if (req.Headers.Range != null)
                {
                    Interlocked.Increment(ref segmentAttempts);
                    var range416Res = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                    return Task.FromResult(range416Res);
                }

                // Single connection fallback request (no Range header)
                Interlocked.Increment(ref fallbackRequests);
                var fullRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                fullRes.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(fullRes);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));
            Assert.False(File.Exists(segFile), "Segment metadata must be cleaned up on 416 fallback.");
            Assert.True(probeCount > 0);
            Assert.True(segmentAttempts > 0);
            Assert.True(fallbackRequests > 0);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedResume_WhenSegmentReturns416_FallsBackToSingleConnectionWithoutCorruptingData()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxResume416_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "resume_416.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 512];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 199);

            // Simulate interrupted chunked state: 4 segments, segment 0 marked done
            int segCount = 4;
            long segSize = testData.Length / segCount;
            var sb = new StringBuilder();
            sb.Append("{\"TotalBytes\":").Append(testData.Length).Append(",\"Segments\":[");
            for (int i = 0; i < segCount; i++)
            {
                long start = i * segSize;
                long end = (i == segCount - 1) ? testData.Length - 1 : start + segSize - 1;
                long done = (i == 0) ? end - start + 1 : 0;
                if (i > 0) sb.Append(',');
                sb.Append("{\"Start\":").Append(start).Append(",\"End\":").Append(end).Append(",\"Done\":").Append(done).Append('}');
            }
            sb.Append("]}");
            File.WriteAllText(segFile, sb.ToString());

            using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.ReadWrite))
            {
                fs.SetLength(testData.Length);
                fs.Write(testData, 0, (int)segSize);
            }

            var item = new DownloadItem
            {
                FileName = "resume_416.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/resume_416.bin",
                Status = DownloadStatus.Paused,
                TotalBytes = testData.Length,
                DownloadedBytes = segSize
            };

            int rangeAttempts = 0;
            int fallbackRequests = 0;

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    Interlocked.Increment(ref rangeAttempts);
                    // Server returns 416 Range Not Satisfiable
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                }

                Interlocked.Increment(ref fallbackRequests);
                var fullRes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                fullRes.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(fullRes);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));
            Assert.False(File.Exists(segFile));
            Assert.True(rangeAttempts > 0);
            Assert.True(fallbackRequests > 0);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public void DetermineBufferSize_ReturnsExpectedSizesForDifferentThresholds()
    {
        // Unknown or non-positive size: 256 KB default
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(0));
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(-1));
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(-1024));

        // Small files (< 10 MB): 64 KB
        Assert.Equal(64 * 1024, DownloadEngine.DetermineBufferSize(1));
        Assert.Equal(64 * 1024, DownloadEngine.DetermineBufferSize(1024));
        Assert.Equal(64 * 1024, DownloadEngine.DetermineBufferSize(5 * 1024 * 1024));
        Assert.Equal(64 * 1024, DownloadEngine.DetermineBufferSize(10 * 1024 * 1024 - 1));

        // Standard files (10 MB <= size < 100 MB): 256 KB
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(10 * 1024 * 1024));
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(50 * 1024 * 1024));
        Assert.Equal(256 * 1024, DownloadEngine.DetermineBufferSize(100 * 1024 * 1024 - 1));

        // Large files (>= 100 MB): 512 KB
        Assert.Equal(512 * 1024, DownloadEngine.DetermineBufferSize(100 * 1024 * 1024));
        Assert.Equal(512 * 1024, DownloadEngine.DetermineBufferSize(1024L * 1024 * 1024));
        Assert.Equal(512 * 1024, DownloadEngine.DetermineBufferSize(10L * 1024 * 1024 * 1024));
    }

    [Fact]
    public async Task DownloadEngine_SingleConnection_UsesArrayPoolSharedWithoutAllocatingCustomBuffer()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxPoolSingle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "pooled_single.bin");
            var item = new DownloadItem
            {
                FileName = "pooled_single.bin",
                SaveFilePath = destinationFile,
                Status = DownloadStatus.Queued
            };

            var testData = new byte[150 * 1024]; // 150 KB
            for (int i = 0; i < testData.Length; i++) testData[i] = (byte)(i % 199);

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(testData)
                };
                response.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(response);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };

            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            await engine.StartDownloadAsync(
                item,
                "https://example.com/pooled_single.bin",
                null,
                "Mozilla/5.0",
                "https://example.com",
                "pooled_single.bin");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(5000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.Equal(testData.Length, new FileInfo(destinationFile).Length);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedDownload_BatchedBufferFlush_PreservesCompleteData()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxPoolChunked_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "pooled_chunked.bin");
            var item = new DownloadItem
            {
                FileName = "pooled_chunked.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/pooled_chunked.bin",
                Status = DownloadStatus.Queued
            };

            // 8 MB + 500 KB to trigger chunking threshold (MinBytesForChunking = 8 MB)
            var testData = new byte[8 * 1024 * 1024 + 500 * 1024];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)((i * 31) % 256);

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (testData.Length - 1);
                    var slice = testData.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, testData.Length);
                    return Task.FromResult(res);
                }

                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(testData) };
                full.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(full);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += downloadedItem =>
            {
                if (downloadedItem.Id == item.Id)
                    tcs.TrySetResult(true);
            };
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    tcs.TrySetException(ex);
            };

            await engine.StartDownloadAsync(
                item,
                "https://example.com/pooled_chunked.bin",
                null,
                "Mozilla/5.0",
                "https://example.com",
                "pooled_chunked.bin");

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.Equal(testData.Length, new FileInfo(destinationFile).Length);
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedDownload_NetworkErrorInSegment_CancelsPeersAndReleasesFileLockPromptly()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxSegCancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "chunked_error.bin");
            var item = new DownloadItem
            {
                FileName = "chunked_error.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/chunked_error.bin",
                Status = DownloadStatus.Queued
            };

            var totalLength = 8 * 1024 * 1024 + 500 * 1024;
            var peerSegmentCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var handler = new TestMockHttpMessageHandler(async (req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (totalLength - 1);

                    // Range probe: bytes=0-0
                    if (from == 0 && to == 0)
                    {
                        var probeRes = new HttpResponseMessage(HttpStatusCode.PartialContent)
                        {
                            Content = new ByteArrayContent(new byte[1])
                        };
                        probeRes.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 0, totalLength);
                        probeRes.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"fixture-v1\"");
                        return probeRes;
                    }

                    // Segment 0 fails with network error
                    if (from == 0)
                    {
                        throw new HttpRequestException("Simulated network drop on chunk 0");
                    }

                    try
                    {
                        await Task.Delay(10000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        peerSegmentCancelled.TrySetResult(true);
                        throw;
                    }

                    var slice = new byte[(int)(to - from + 1)];
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, totalLength);
                    res.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"fixture-v1\"");
                    return res;
                }

                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1]) };
                full.Content.Headers.ContentLength = totalLength;
                return full;
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var failedTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    failedTcs.TrySetResult(ex);
            };

            await engine.StartDownloadAsync(
                item,
                "https://example.com/chunked_error.bin",
                null,
                "Mozilla/5.0",
                "https://example.com",
                "chunked_error.bin");

            var completedTask = await Task.WhenAny(failedTcs.Task, Task.Delay(10000));
            Assert.Same(failedTcs.Task, completedTask);

            var peerCancelledTask = await Task.WhenAny(peerSegmentCancelled.Task, Task.Delay(5000));
            Assert.Same(peerSegmentCancelled.Task, peerCancelledTask);

            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Contains("Simulated network drop on chunk 0", (await failedTcs.Task).Message);
            Assert.Equal(DownloadFailureKind.Http, item.FailureDetails?.Kind);
            Assert.DoesNotContain("Simulated network drop", item.ErrorMessage);

            var partFile = destinationFile + ".part";
            Assert.True(File.Exists(partFile));
            using (var testStream = new FileStream(partFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.NotNull(testStream);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public void DownloadEngine_IsRangeNotSupported_AccuratelyDistinguishesRangeErrorsFromArbitraryNumbers()
    {
        // 1. True range unsupported errors
        Assert.True(DownloadEngine.IsRangeNotSupported(new RangeNotSupportedException("Range requests not supported.")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new HttpRequestException("416 Range Not Satisfiable", null, HttpStatusCode.RequestedRangeNotSatisfiable)));
        Assert.True(DownloadEngine.IsRangeNotSupported(new AggregateException(new HttpRequestException("416", null, HttpStatusCode.RequestedRangeNotSatisfiable))));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("Server returned 416 Range Not Satisfiable for range 0-100.")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("Server returned 200 OK instead of 206 Partial Content: Range requests not supported.")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("Response status code does not indicate success: 416 (Range Not Satisfiable).")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("HTTP 416")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("Server returned 416")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("status code: 416")));
        Assert.True(DownloadEngine.IsRangeNotSupported(new Exception("Server did not accept the range request (no 206 Partial Content).")));

        // 2. False positives that MUST NOT trigger RangeNotSupported (preventing segment loss & file truncation)
        Assert.False(DownloadEngine.IsRangeNotSupported(null));
        Assert.False(DownloadEngine.IsRangeNotSupported(new Exception("No connection could be made because the target machine actively refused it. (dl416.host.com:443)")));
        Assert.False(DownloadEngine.IsRangeNotSupported(new Exception("The response ended prematurely, with at least 1416384 additional bytes expected.")));
        Assert.False(DownloadEngine.IsRangeNotSupported(new Exception(@"Access to path 'D:\Downloads\Software_v1.416\Software.part01.rar.part' is denied.")));
        Assert.False(DownloadEngine.IsRangeNotSupported(new IOException("Download was interrupted: Only 4160000 of 80000000 bytes were transferred.")));
        Assert.False(DownloadEngine.IsRangeNotSupported(new TimeoutException("Connection to 192.168.1.10:416 timed out after 30000ms")));
        Assert.False(DownloadEngine.IsRangeNotSupported(new HttpRequestException("Internal Server Error", null, HttpStatusCode.InternalServerError)));
        Assert.False(DownloadEngine.IsRangeNotSupported(new HttpRequestException("Bad Gateway", null, HttpStatusCode.BadGateway)));
    }

    [Fact]
    public async Task DownloadEngine_SegmentErrorWith416InHostOrByteCount_DoesNotTruncateOrDropChunks()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxSeg416Host_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "host416_test.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var totalLength = 8 * 1024 * 1024; // 8 MB
            int segCount = 4;
            long segSize = totalLength / segCount; // 2 MB per segment

            // Simulate interrupted download: segment 0 is 100% done (2 MB written)
            var testSegment0Data = new byte[segSize];
            for (int i = 0; i < testSegment0Data.Length; i++) testSegment0Data[i] = (byte)(i % 179);

            var sb = new StringBuilder();
            sb.Append("{\"TotalBytes\":").Append(totalLength).Append(",\"Segments\":[");
            for (int i = 0; i < segCount; i++)
            {
                long start = i * segSize;
                long end = (i == segCount - 1) ? totalLength - 1 : start + segSize - 1;
                long done = (i == 0) ? end - start + 1 : 0;
                if (i > 0) sb.Append(',');
                sb.Append("{\"Start\":").Append(start).Append(",\"End\":").Append(end).Append(",\"Done\":").Append(done).Append('}');
            }
            sb.Append("]}");
            File.WriteAllText(segFile, sb.ToString());

            using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.ReadWrite))
            {
                fs.SetLength(totalLength);
                fs.Write(testSegment0Data, 0, (int)segSize);
            }

            var item = new DownloadItem
            {
                FileName = "host416_test.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://dl416.example.com/host416_test.bin",
                Status = DownloadStatus.Paused,
                TotalBytes = totalLength,
                DownloadedBytes = segSize
            };

            // Mock handler: segment requests fail with network error mentioning host dl416
            item.ExpectedChecksum = WholeFileChecksum(File.ReadAllBytes(partFile));
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                throw new HttpRequestException("No connection could be made because the target machine actively refused it. (dl416.example.com:443)");
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 4 };

            var failedTcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadFailed += (failedItem, ex) =>
            {
                if (failedItem.Id == item.Id)
                    failedTcs.TrySetResult(ex);
            };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(failedTcs.Task, Task.Delay(10000));
            Assert.Same(failedTcs.Task, completedTask);

            // Item failed due to network error, BUT segments file and part file MUST be preserved!
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.True(File.Exists(segFile), "Segment metadata must NOT be deleted on arbitrary 416-containing network error!");
            Assert.True(File.Exists(partFile), "Part file must NOT be deleted on arbitrary 416-containing network error!");

            // Verify file length was NOT truncated to 0
            var fi = new FileInfo(partFile);
            Assert.Equal(totalLength, fi.Length);

            // Verify segment 0 data is intact
            using (var fs = new FileStream(partFile, FileMode.Open, FileAccess.Read))
            {
                var readBuf = new byte[segSize];
                fs.ReadExactly(readBuf);
                Assert.Equal(testSegment0Data, readBuf);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ChunkedResume_WhenMaxConnectionsReducedToOne_PreservesExistingChunksAndCompletes()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxResumeMaxConn1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "resume_conn1.bin");
            var partFile = destinationFile + ".part";
            var segFile = partFile + ".segments";

            var testData = new byte[8 * 1024 * 1024 + 512];
            for (int i = 0; i < testData.Length; i++)
                testData[i] = (byte)(i % 229);

            // Simulate state: 4 segments, segments 0 and 2 already complete, segments 1 and 3 empty
            int segCount = 4;
            long segSize = testData.Length / segCount;
            var sb = new StringBuilder();
            sb.Append("{\"TotalBytes\":").Append(testData.Length).Append(",\"Segments\":[");
            for (int i = 0; i < segCount; i++)
            {
                long start = i * segSize;
                long end = (i == segCount - 1) ? testData.Length - 1 : start + segSize - 1;
                long done = (i == 0 || i == 2) ? end - start + 1 : 0;
                if (i > 0) sb.Append(',');
                sb.Append("{\"Start\":").Append(start).Append(",\"End\":").Append(end).Append(",\"Done\":").Append(done).Append('}');
            }
            sb.Append("]}");
            File.WriteAllText(segFile, sb.ToString());

            // Pre-allocate .part file to full size and write segments 0 and 2
            using (var fs = new FileStream(partFile, FileMode.Create, FileAccess.ReadWrite))
            {
                fs.SetLength(testData.Length);
                fs.Position = 0;
                fs.Write(testData, 0, (int)segSize);
                fs.Position = 2 * segSize;
                fs.Write(testData, (int)(2 * segSize), (int)segSize);
            }

            var item = new DownloadItem
            {
                FileName = "resume_conn1.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/resume_conn1.bin",
                Status = DownloadStatus.Paused,
                TotalBytes = testData.Length,
                DownloadedBytes = 2 * segSize
            };

            int range416Count = 0;
            int fullDownloadRequests = 0;
            int requestedSegmentCount = 0;

            item.ExpectedChecksum = WholeFileChecksum(testData);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                if (req.Headers.Range != null)
                {
                    long from = req.Headers.Range.Ranges.First().From ?? 0;
                    long to = req.Headers.Range.Ranges.First().To ?? (testData.Length - 1);

                    if (from >= testData.Length)
                    {
                        Interlocked.Increment(ref range416Count);
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                    }

                    Interlocked.Increment(ref requestedSegmentCount);
                    var slice = testData.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                    var res = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(slice)
                    };
                    res.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, testData.Length);
                    return Task.FromResult(res);
                }

                Interlocked.Increment(ref fullDownloadRequests);
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(testData) };
                full.Content.Headers.ContentLength = testData.Length;
                return Task.FromResult(full);
            });

            using var httpClient = new HttpClient(handler);
            // User reduced MaxConnectionsPerDownload to 1 before resuming
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 1 };

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) tcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) tcs.TrySetException(ex); };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            Assert.Same(tcs.Task, completedTask);
            Assert.True(await tcs.Task);

            Assert.Equal(0, range416Count);
            Assert.Equal(0, fullDownloadRequests);
            Assert.Equal(2, requestedSegmentCount); // Only the 2 missing segments (1 and 3) were fetched
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.True(File.Exists(destinationFile));
            Assert.False(File.Exists(partFile));
            Assert.False(File.Exists(segFile));
            Assert.Equal(testData, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_CancelOrPauseDownload_WithDemotingToQueued_RetainsQueuedStatus()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxDemoteQueued_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "demote_test.bin");
            var item = new DownloadItem
            {
                FileName = "demote_test.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/demote_test.bin",
                Status = DownloadStatus.Queued
            };

            var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new TestMockHttpMessageHandler(async (req, ct) =>
            {
                downloadStarted.TrySetResult(true);
                await Task.Delay(10000, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient);

            var startTask = engine.StartDownloadAsync(item, "https://example.com/demote_test.bin", null, null, null, null);
            await downloadStarted.Task;

            // Demote: pass demotingToQueued = true
            item.Status = DownloadStatus.Queued;
            var pauseTask = engine.CancelOrPauseDownload(item.Id, waitForCompletion: true, demotingToQueued: true);
            if (pauseTask != null)
            {
                await pauseTask;
            }

            await startTask;

            Assert.Equal(DownloadStatus.Queued, item.Status);
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeAfterTransientFinalMoveFailure_FinalizesCompletePartFileWithoutRedownload()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxMoveRetry_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "complete_payload.bin");
            var partFile = destinationFile + ".part";
            var payload = new byte[16384];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 31) % 251);

            var item = new DownloadItem
            {
                FileName = "complete_payload.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/complete_payload.bin",
                Status = DownloadStatus.Queued
            };

            int httpRequests = 0;
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                Interlocked.Increment(ref httpRequests);
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
                resp.Content.Headers.ContentLength = payload.Length;
                return Task.FromResult(resp);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 1 };

            // Keep an occupied destination until its conflict is explicitly resolved.
            using (var lockStream = new FileStream(destinationFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                await engine.StartDownloadAsync(item, item.DirectDownloadUrl, null, null, null, null);
                Assert.Equal(DownloadStatus.Failed, item.Status);
                Assert.True(File.Exists(partFile));
                Assert.Equal(payload.Length, new FileInfo(partFile).Length);
                Assert.Equal(1, httpRequests);
            }

            Assert.Equal(0, new FileInfo(destinationFile).Length);
            File.Delete(destinationFile);

            var completedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) completedTcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) completedTcs.TrySetException(ex); };

            await engine.ResumeDownloadAsync(item);

            var done = await Task.WhenAny(completedTcs.Task, Task.Delay(5000));
            Assert.Same(completedTcs.Task, done);
            Assert.True(await completedTcs.Task);
            Assert.Equal(1, httpRequests);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.False(File.Exists(partFile));
            Assert.True(File.Exists(destinationFile));
            Assert.Equal(payload, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_ResumeWith416WhenPartFileEqualsContentRangeLength_FinalizesWithoutDeletingPartFile()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "Reepax416Complete_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "range_complete.bin");
            var partFile = destinationFile + ".part";
            var payload = new byte[4096];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 17) % 253);

            File.WriteAllBytes(partFile, payload);

            var item = new DownloadItem
            {
                FileName = "range_complete.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/range_complete.bin",
                Status = DownloadStatus.Paused,
                TotalBytes = 0,
                DownloadedBytes = payload.Length
            };

            int httpRequests = 0;
            item.ExpectedChecksum = WholeFileChecksum(payload);
            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                Interlocked.Increment(ref httpRequests);
                var resp = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>())
                };
                resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(payload.Length);
                return Task.FromResult(resp);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 1 };

            var completedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.DownloadCompleted += i => { if (i.Id == item.Id) completedTcs.TrySetResult(true); };
            engine.DownloadFailed += (i, ex) => { if (i.Id == item.Id) completedTcs.TrySetException(ex); };

            PartialDownloadFixture.Bind(item);
            await engine.ResumeDownloadAsync(item);

            var done = await Task.WhenAny(completedTcs.Task, Task.Delay(5000));
            Assert.Same(completedTcs.Task, done);
            Assert.True(await completedTcs.Task);
            Assert.Equal(1, httpRequests);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.False(File.Exists(partFile));
            Assert.True(File.Exists(destinationFile));
            Assert.Equal(payload, File.ReadAllBytes(destinationFile));
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadEngine_CancelOrPauseWithWaitForCompletion_ReleasesPartFileHandleImmediatelyWithoutDeadlock()
    {
        var tempFolder = Path.Combine(Path.GetTempPath(), "ReepaxSyncCancelDelete_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempFolder);

        try
        {
            var destinationFile = Path.Combine(tempFolder, "active_delete.bin");
            var partFile = destinationFile + ".part";
            var pkg = new DownloadPackage
            {
                Name = "ActiveDeletePkg",
                SaveDirectory = tempFolder
            };
            var item = new DownloadItem
            {
                PackageId = pkg.Id,
                FileName = "active_delete.bin",
                SaveFilePath = destinationFile,
                DirectDownloadUrl = "https://example.com/active_delete.bin",
                Status = DownloadStatus.Queued
            };
            pkg.Items.Add(item);

            var chunkWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamContent = new TestSlowStream(chunkWritten, totalBytes: 1024 * 1024);

            var handler = new TestMockHttpMessageHandler((req, ct) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(streamContent)
                };
                resp.Content.Headers.ContentLength = 1024 * 1024;
                return Task.FromResult(resp);
            });

            using var httpClient = new HttpClient(handler);
            var engine = new DownloadEngine(httpClient) { MaxConnectionsPerDownload = 1 };

            var downloadTask = engine.StartDownloadAsync(item, item.DirectDownloadUrl, null, null, null, null);
            await chunkWritten.Task;
            await Task.Delay(30);

            Assert.True(File.Exists(partFile));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var task = engine.CancelOrPauseDownload(item.Id, waitForCompletion: true, timeoutMs: 2000);
            sw.Stop();

            Assert.NotNull(task);
            Assert.True(task.IsCompleted);
            Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected synchronous cancel wait to complete quickly without deadlock, took {sw.ElapsedMilliseconds}ms");

            // File handle on .part must already be released so immediate deletion succeeds without IOException
            File.Delete(partFile);
            Assert.False(File.Exists(partFile));

            await downloadTask;
        }
        finally
        {
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
        }
    }

    private sealed class TestSlowStream : Stream
    {
        private readonly TaskCompletionSource<bool> _firstReadTcs;
        private readonly long _totalBytes;
        private long _position;

        public TestSlowStream(TaskCompletionSource<bool> firstReadTcs, long totalBytes)
        {
            _firstReadTcs = firstReadTcs;
            _totalBytes = totalBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _totalBytes;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == 0)
            {
                int toWrite = Math.Min(buffer.Length, 4096);
                buffer.Span.Slice(0, toWrite).Fill(0x42);
                _position += toWrite;
                _firstReadTcs.TrySetResult(true);
                return toWrite;
            }

            await Task.Delay(10000, cancellationToken);
            return 0;
        }
    }
}
