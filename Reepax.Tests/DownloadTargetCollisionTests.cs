using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

public sealed class DownloadTargetCollisionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("TargetCollision_");
    private readonly string _previousLanguage = LocalizationService.Instance.CurrentLanguage;

    [Theory]
    [InlineData(1, false, "de")]
    [InlineData(1, true, "en")]
    [InlineData(4, false, "en")]
    [InlineData(4, true, "de")]
    public async Task ExistingTarget_IsNeverOverwrittenAndCompletePartCanBeRecovered(int connections, bool appearsDuringRequest, string language)
    {
        DownloadPersistenceService.IsTestEnvironment = true;
        LocalizationService.Instance.CurrentLanguage = language;
        string path = Path.Combine(_root.FullName, "payload.bin");
        byte[] original = { 9, 8, 7, 6 };
        byte[] data = Enumerable.Range(0, connections == 1 ? 65536 : 8 * 1024 * 1024).Select(index => (byte)(index % 251)).ToArray();
        if (!appearsDuringRequest) File.WriteAllBytes(path, original);
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1 && appearsDuringRequest) File.WriteAllBytes(path, original);
            var range = request.Headers.Range?.Ranges.Single();
            int start = (int)(range?.From ?? 0), end = (int)(range?.To ?? data.Length - 1);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data, start, end - start + 1)
            };
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, data.Length);
            return Task.FromResult(response);
        }));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        var item = new DownloadItem
        {
            FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://example.invalid/payload.bin",
            IsCustomName = true, Status = DownloadStatus.Paused
        };
        int completed = 0, failed = 0;
        engine.DownloadCompleted += _ => completed++;
        engine.DownloadFailed += (_, _) => failed++;
        await engine.ResumeDownloadAsync(item);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(Loc.Get("Error_DownloadDestinationExists"), item.ErrorMessage);
        Assert.Equal(0, completed);
        Assert.Equal(1, failed);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(data, File.ReadAllBytes(path + ".part"));
        Assert.False(engine.IsDownloading(item.Id));
        int requestsBeforeRetry = requests;
        File.Move(path, Path.Combine(_root.FullName, "preserved.bin"));
        await engine.ResumeDownloadAsync(item);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(1, completed);
        Assert.Equal(requestsBeforeRetry, requests);
        Assert.Equal(data, File.ReadAllBytes(path));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_root.FullName, "preserved.bin")));
        Assert.False(File.Exists(path + ".part"));
        Assert.False(File.Exists(path + ".part.segments"));
    }

    [Theory]
    [InlineData(1, ".part")]
    [InlineData(1, ".part.segments")]
    [InlineData(4, ".part")]
    [InlineData(4, ".part.segments")]
    public async Task FreshTransfer_DoesNotAdoptALatePartialOnRetry(int connections, string suffix)
    {
        string path = Path.Combine(_root.FullName, "payload.bin");
        string occupied = path + suffix;
        byte[] foreign = [7, 9, 3];
        byte[] payload = new byte[8 * 1024 * 1024];
        new Random(29).NextBytes(payload);
        int requests = 0;
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1) File.WriteAllBytes(occupied, foreign);
            var range = request.Headers.Range?.Ranges.Single();
            int start = (int)(range?.From ?? 0), end = (int)(range?.To ?? payload.Length - 1);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload, start, end - start + 1)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, payload.Length);
            return Task.FromResult(response);
        }));
        var item = new DownloadItem
        {
            FileName = "payload.bin", SaveFilePath = path, DirectDownloadUrl = "https://source.invalid/object",
            OriginalUrl = "https://source.invalid/object", IsCustomName = true, IsMetadataResolved = true, TotalBytes = payload.Length
        };
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        await engine.ResumeDownloadAsync(item);
        Assert.Equal(DownloadFailureKind.DestinationExists, item.FailureDetails?.Kind);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(foreign, File.ReadAllBytes(occupied));
        Assert.Single(_root.GetFiles());

        var package = new DownloadPackage { Name = "Payload", SaveDirectory = _root.FullName };
        package.AddItems([item]);
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "queue.json"));
        storage.SaveDownloads([package], sync: true);
        var restored = Assert.Single(storage.LoadDownloads());
        item = Assert.Single(restored.Items);
        Assert.True(item.RejectedFiles?.PartialCollision);
        Assert.Equal(0, item.DownloadedBytes);
        var snapshotItem = Assert.Single(restored.CreateDiskCleanupSnapshot().Items);
        Assert.Empty(Reepax.ViewModels.MainViewModel.GetItemFilesOnDisk(snapshotItem));
        Assert.True(snapshotItem.Rename("alternate.bin"));
        Assert.Equal(foreign, File.ReadAllBytes(occupied));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "alternate.bin") + suffix));
        item.DirectDownloadUrl = "https://source.invalid/object";
        var retry = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        await retry.ResumeDownloadAsync(item);
        Assert.Equal(1, requests);
        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(foreign, File.ReadAllBytes(occupied));
        Assert.False(File.Exists(path));
        File.Move(occupied, occupied + ".saved");
        await retry.ResumeDownloadAsync(item);
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, File.ReadAllBytes(path));
        Assert.Equal(foreign, File.ReadAllBytes(occupied + ".saved"));
        Assert.False(File.Exists(path + ".part"));
        Assert.False(File.Exists(path + ".part.segments"));
    }

    [Fact]
    public async Task LaterDownload_CannotReplaceAnAlreadyCompletedFile()
    {
        string path = Path.Combine(_root.FullName, "archive.part1.rar");
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri!.AbsolutePath == "/first" ? new byte[] { 1, 2, 3, 4 } : new byte[] { 5, 6, 7, 8 })
            })));
        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = 1 };
        var first = new DownloadItem { FileName = Path.GetFileName(path), SaveFilePath = path, DirectDownloadUrl = "https://example.invalid/first", IsCustomName = true };
        var second = new DownloadItem { FileName = Path.GetFileName(path), SaveFilePath = path, DirectDownloadUrl = "https://example.invalid/second", IsCustomName = true };
        await engine.ResumeDownloadAsync(first);
        await engine.ResumeDownloadAsync(second);
        Assert.Equal(DownloadStatus.Completed, first.Status);
        Assert.Equal(DownloadStatus.Failed, second.Status);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
        Assert.Equal(new byte[] { 5, 6, 7, 8 }, File.ReadAllBytes(path + ".part"));
    }

    public void Dispose()
    {
        LocalizationService.Instance.CurrentLanguage = _previousLanguage;
        string temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(_root.Parent?.FullName, temporaryRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected temporary directory.");
        _root.Delete(recursive: true);
    }
}
