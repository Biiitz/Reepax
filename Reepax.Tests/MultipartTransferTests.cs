using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Verification;
using Xunit;

namespace Reepax.Tests;

public sealed class MultipartTransferTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Multipart_");
    private const long PartSize = 3L * 1024 * 1024 * 1024;

    private DownloadItem Part(int index)
    {
        string name = $"payload.part{index:D3}.bin";
        return new DownloadItem
        {
            OriginalUrl = "https://example.invalid/" + name, FileName = name,
            SaveFilePath = Path.Combine(_root.FullName, name), TotalBytes = PartSize,
            Status = DownloadStatus.Paused, IsCustomName = true
        };
    }

    [Fact]
    public async Task CorruptPart_BlocksPackageCompletionAndOnlyThatPartNeedsAnotherRequest()
    {
        var files = Enumerable.Range(1, 120).ToDictionary(n => $"payload.part{n:D3}.bin", n =>
        {
            var data = new byte[16384 + n];
            new Random(n).NextBytes(data);
            return data;
        });
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(files);
        PostDownloadActionService.Instance.CurrentAction = PostDownloadAction.None;
        fixture.Package.AutoExtractArchives = false;
        fixture.Package.AutoPar2Repair = false;
        var parts = fixture.Package.Items.ToArray();
        var bad = parts[61];
        byte[] expected = files[bad.FileName];
        files[bad.FileName] = expected.ToArray();
        files[bad.FileName][^1] ^= 1;
        await fixture.Engine.ResumeDownloadAsync(bad).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(DownloadStatus.Failed, bad.Status);
        Assert.Equal(DownloadFailureKind.ChecksumMismatch, bad.FailureDetails?.Kind);
        Assert.False(File.Exists(bad.SaveFilePath));
        Assert.Equal(files[bad.FileName], File.ReadAllBytes(bad.SaveFilePath + ".part"));
        foreach (var batch in parts.Where(p => p != bad).Chunk(4))
            await Task.WhenAll(batch.Select(fixture.DownloadFileAsync));
        fixture.Package.RecalculateAggregates(force: true);
        Assert.Equal(119, fixture.Package.CompletedItemsCount);
        Assert.False(fixture.Package.CheckIsFullyCompleted());
        Assert.False(fixture.Package.HasCompletedNotified);
        Assert.Equal(0, fixture.NotificationCount);
        Assert.False(fixture.HasPendingExtraction);
        fixture.AssertUnaffectedFiles(bad);

        files[bad.FileName] = expected;
        await fixture.DownloadFileAsync(bad);
        Assert.True(fixture.Package.CheckIsFullyCompleted());
        Assert.Equal(1, fixture.NotificationCount);
        Assert.Empty(fixture.EarlyCompletion);
        Assert.Equal(120, fixture.Source.Requests.Count);
        foreach (var part in parts)
        {
            Assert.Equal(part == bad ? 2 : 1, fixture.Source.Requests[part.FileName]);
            Assert.Equal(files[part.FileName], File.ReadAllBytes(part.SaveFilePath!));
            Assert.False(File.Exists(part.SaveFilePath + ".part"));
            Assert.False(File.Exists(part.SaveFilePath + ".part.segments"));
        }
        fixture.AssertUnaffectedFiles();
    }

    [Fact]
    public void TargetChecks_MatchEveryReservedNameIncludingRelativePathsAndFallbacks()
    {
        var package = new DownloadPackage { SaveDirectory = _root.FullName, AutoExtractArchives = false };
        var parts = Enumerable.Range(1, 120).Select(Part).ToArray();
        parts[25].SaveFilePath = Path.Combine("nested", "..", "relative.bin");
        parts[42].SaveFilePath = Path.Combine(_root.FullName, "other.bin.part.segments");
        package.AddItems(parts);
        var self = parts[0];
        var occupied = PackageImportTargets.GetOccupiedPaths([package]);
        occupied.ExceptWith(PackageImportTargets.ReservedPaths(self.SaveFilePath!));
        var candidates = occupied.Concat([self.SaveFilePath!, Path.Combine(_root.FullName, "other.bin"),
            Path.Combine(_root.FullName, "relative.bin"), Path.Combine(_root.FullName, "relative.bin.parts"),
            Path.Combine(_root.FullName, "relative.bin.part.segment"), Path.Combine(_root.FullName, "relative.bin.part.part")]);
        foreach (string candidate in candidates)
        {
            string path = candidate.ToUpperInvariant();
            bool expected = PackageImportTargets.ReservedPaths(path).Any(occupied.Contains);
            Assert.Equal(expected, PackageImportTargets.HasOtherOwner(path, self, [package]));
        }
        Assert.False(PackageImportTargets.HasOtherOwner(self.SaveFilePath!, self, [package]));
        parts[^1].SaveFilePath = self.SaveFilePath + ".part";
        Assert.True(PackageImportTargets.HasOtherOwner(self.SaveFilePath!, self, [package]));
    }

    [Fact]
    public void PausedPackage_SnapshotAndReloadCountOnlyRecoverableBytes()
    {
        var package = new DownloadPackage { Name = "Multipart", SaveDirectory = _root.FullName, AutoExtractArchives = false };
        var parts = Enumerable.Range(1, 120).Select(Part).ToArray();
        byte[] bytes = [1, 2, 0, 0, 5, 0, 0, 0];
        const string valid = """{"TotalBytes":8,"Segments":[{"Start":0,"End":3,"Done":2},{"Start":4,"End":7,"Done":1}]}""";
        string[] sidecars =
        [
            valid, "{", "", valid.Replace("\"Done\":1", "\"Done\":8"),
            valid.Replace("\"Done\":1", "\"Done\":1,\"LocalHashes\":[\"bad\"]"),
            valid.Replace("\"Start\":4", "\"Start\":3")
        ];
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i].TotalBytes = 8;
            parts[i].DownloadedBytes = 8;
            File.WriteAllBytes(parts[i].SaveFilePath + ".part", bytes);
            File.WriteAllText(parts[i].SaveFilePath + ".part.segments", sidecars[i % sidecars.Length]);
            PartialDownloadFixture.Bind(parts[i]);
        }
        package.AddItems(parts);
        var snapshot = Assert.Single(DownloadPersistenceService.CreateDtos([package]));
        Assert.Equal(120, snapshot.Items.Count);
        Assert.Equal(60, snapshot.Items.Sum(i => i.DownloadedBytes));
        using var store = new DownloadPersistenceService(Path.Combine(_root.FullName, "queue.json"));
        store.SaveDownloads([package], sync: true);
        var restored = Assert.Single(store.LoadDownloads());
        restored.RecalculateAggregates(force: true);
        Assert.False(restored.CheckIsFullyCompleted());
        Assert.Equal(60, restored.DownloadedBytes);
        Assert.Equal(960, restored.TotalBytes);
        Assert.Equal(6.25, restored.ProgressPercentage);
        Assert.Equal(parts.Length, restored.Items.Count);
        for (int i = 0; i < parts.Length; i++)
        {
            var item = restored.Items.Single(it => it.Id == parts[i].Id);
            Assert.Equal(i % sidecars.Length == 0 ? 3 : 0, item.DownloadedBytes);
            Assert.Equal(8, item.PartFileLength);
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.Equal(bytes, File.ReadAllBytes(item.SaveFilePath + ".part"));
            Assert.Equal(sidecars[i % sidecars.Length], File.ReadAllText(item.SaveFilePath + ".part.segments"));
        }
    }

    [Theory]
    [InlineData(3, 3, 3)]
    [InlineData(2, 3, 0)]
    [InlineData(10, 3, 0)]
    [InlineData(10, 10, 0)]
    public async Task LegacySequentialProgress_OnlyDisplaysAnExactPrefixAndAlwaysRestarts(
        int length, int reported, long displayed)
    {
        var item = Part(1);
        item.DirectDownloadUrl = item.OriginalUrl;
        byte[] fresh = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        item.TotalBytes = fresh.Length;
        item.ExpectedChecksum = Convert.ToHexString(SHA256.HashData(fresh));
        string part = item.SaveFilePath + ".part";
        var stale = Enumerable.Repeat((byte)99, length).ToArray();
        File.WriteAllBytes(part, stale);
        File.WriteAllText(part + ".segments",
            $$"""{"TotalBytes":10,"IsSequential":true,"Segments":[{"Start":0,"End":9,"Done":{{reported}}}]}""");
        PartialDownloadFixture.Bind(item);
        Assert.True(DownloadPersistenceService.RestorePartialFileProgress(item));
        Assert.Equal(displayed, item.DownloadedBytes);
        Assert.Equal(stale, File.ReadAllBytes(part));

        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            Interlocked.Increment(ref requests);
            Assert.Null(request.Headers.Range);
            Assert.Null(request.Headers.IfRange);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(fresh) });
        }));
        await new DownloadEngine(client).ResumeDownloadAsync(item).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, requests);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(fresh, File.ReadAllBytes(item.SaveFilePath!));
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(part + ".segments"));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(120)]
    public void MultiGigabyteParts_RetainExactTotalsAndBlockPrematureCompletion(int count)
    {
        var package = new DownloadPackage { Name = "Multipart", SaveDirectory = _root.FullName, AutoExtractArchives = false };
        var parts = Enumerable.Range(1, count).Select(Part).ToArray();
        for (int i = 0; i < count; i++)
        {
            parts[i].DownloadedBytes = PartSize - (i == count - 1 ? 17 : 0);
            if (i < count - 1) parts[i].Status = DownloadStatus.Completed;
        }
        package.AddItems(parts);
        package.RecalculateAggregates(force: true);
        Assert.Equal(count * PartSize, package.TotalBytes);
        Assert.Equal(count * PartSize - 17, package.DownloadedBytes);
        Assert.Equal(count - 1, package.CompletedItemsCount);
        Assert.True(package.ProgressPercentage < 100);
        Assert.False(package.CheckIsFullyCompleted());
        parts[^1].DownloadedBytes = PartSize;
        parts[^1].IsVerifyingIntegrity = true;
        parts[^1].Status = DownloadStatus.Completed;
        package.RecalculateAggregates(force: true);
        Assert.False(package.CheckIsFullyCompleted());
        parts[^1].IsVerifyingIntegrity = false;
        package.RecalculateAggregates(force: true);
        Assert.True(package.CheckIsFullyCompleted());
        Assert.Equal(count * PartSize, package.DownloadedBytes);
        Assert.Equal(100, package.ProgressPercentage);
    }

    [Theory]
    [InlineData("SHA256")]
    [InlineData("SHA1")]
    [InlineData("MD5")]
    [InlineData("local")]
    public async Task LargeFileHash_UsesBoundedReadsAndIncludesAnUnevenLastBlock(string mode)
    {
        var item = Part(1);
        var data = new byte[4 * 1024 * 1024 + 17];
        new Random(23).NextBytes(data);
        item.TotalBytes = data.Length;
        string expected = Convert.ToHexString(mode switch
        {
            "SHA1" => SHA1.HashData(data),
            "MD5" => MD5.HashData(data),
            _ => SHA256.HashData(data)
        });
        if (mode != "local") item.ExpectedChecksum = expected;
        await File.WriteAllBytesAsync(item.SaveFilePath!, data);
        using var stream = new CountingFile(item.SaveFilePath!);
        var service = new ChecksumVerificationService(_ => stream);
        var result = await service.VerifyFileIntegrityAsync(item);
        Assert.True(result.IsValid);
        Assert.Equal(expected, result.CalculatedChecksum, ignoreCase: true);
        Assert.Equal(data.Length, stream.Bytes);
        Assert.InRange(stream.Reads, 2, 40);
        data[^1] ^= 1;
        await File.WriteAllBytesAsync(item.SaveFilePath!, data);
        item.ExpectedChecksum = expected;
        var mismatch = await ChecksumVerificationService.Instance.VerifyFileIntegrityAsync(item);
        Assert.Equal(DownloadFailureKind.ChecksumMismatch, mismatch.FailureDetails?.Kind);
    }

    [Fact]
    public async Task CancellationDuringLargeRead_StopsBeforeNextBlockAndClosesFile()
    {
        var item = Part(1);
        var bytes = new byte[2 * 1024 * 1024 + 7];
        item.TotalBytes = bytes.Length;
        await File.WriteAllBytesAsync(item.SaveFilePath!, bytes);
        using var stop = new CancellationTokenSource();
        using var stream = new CountingFile(item.SaveFilePath!, stop);
        var service = new ChecksumVerificationService(_ => stream);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.VerifyFileIntegrityAsync(item, stop.Token));
        Assert.False(stream.CanRead);
        Assert.Equal(1, stream.Reads);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(item.SaveFilePath!));
    }

    private sealed class CountingFile(string path, CancellationTokenSource? cancel = null)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous)
    {
        internal int Reads, Bytes;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            int n = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 192 * 1024 + 11)], cancellationToken);
            Bytes += n;
            cancel?.Cancel();
            return n;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
