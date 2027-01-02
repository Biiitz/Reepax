using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Storage;
using Reepax.Services.Verification;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

[Collection("SharedQueue")]
public sealed class DownloadCollisionActionTests : IDisposable
{
    private const string Url = "https://source.invalid/object";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CollisionActions_");
    private readonly MainViewModel _model = new();
    private readonly DownloadPackage[] _previous;
    private readonly string _original;
    private readonly byte[] _foreign = [31, 29, 17, 7];
    private readonly HttpClient _client;
    private DownloadPackage _package;
    private DownloadItem Item => Assert.Single(_package.Items);
    private string Target => Item.SaveFilePath!;
    private byte[] _data = [3, 5, 7, 11];
    private int _requests;

    public DownloadCollisionActionTests()
    {
        _previous = _model.Packages.ToArray();
        _model.Packages.Clear();
        _model.RenameFailureNotification = _ => { };
        _package = new DownloadPackage
        {
            Name = "Payload", SaveDirectory = _root.CreateSubdirectory("Payload").FullName,
            IsCustomName = true, AutoExtractArchives = false, AutoPar2Repair = false
        };
        _original = Path.Combine(_package.SaveDirectory, "payload.bin");
        _package.AddItems([new DownloadItem
        {
            OriginalUrl = Url, DirectDownloadUrl = Url, FileName = Path.GetFileName(_original),
            SaveFilePath = _original, IsCustomName = true, Status = DownloadStatus.Paused
        }]);
        _model.Packages.Add(_package);
        _client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            if (Interlocked.Increment(ref _requests) == 1 && Target == _original)
                File.WriteAllBytes(_original, _foreign);
            var range = request.Headers.Range?.Ranges.Single();
            int start = (int)(range?.From ?? 0), end = (int)(range?.To ?? _data.Length - 1);
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(_data, start, end - start + 1)
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            if (range != null) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, _data.Length);
            return Task.FromResult(response);
        }));
    }

    private async Task<byte[]> CollideAsync(int connections = 1)
    {
        if (connections > 1)
        {
            _data = new byte[8 * 1024 * 1024];
            new Random(79).NextBytes(_data);
            Item.TotalBytes = _data.Length;
            Item.IsMetadataResolved = true;
        }
        await new DownloadEngine(_client) { MaxConnectionsPerDownload = connections }.ResumeDownloadAsync(Item);
        Assert.Equal(DownloadFailureKind.DestinationExists, Item.FailureDetails?.Kind);
        Assert.Equal(DownloadStatus.Failed, Item.Status);
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.Equal(_data, File.ReadAllBytes(_original + ".part"));
        if (connections > 1) Assert.True(_requests > 1);
        return File.ReadAllBytes(_original + ".part.segments");
    }

    private void Reload()
    {
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "queue.json"));
        storage.SaveDownloads([_package], sync: true);
        _model.Packages.Remove(_package);
        _package = Assert.Single(storage.LoadDownloads());
        _model.Packages.Add(_package);
        Item.DirectDownloadUrl = Url;
    }

    [Theory]
    [InlineData("rename", 1, false)]
    [InlineData("rename", 4, true)]
    [InlineData("move", 1, true)]
    [InlineData("copy", 4, false)]
    [InlineData("release", 1, true)]
    [InlineData("release", 4, true)]
    public async Task FinalCollision_OnlyRelocatesTheWorkingPairAndCompletesWithoutNewRequests(
        string action, int connections, bool reload)
    {
        byte[] checkpoint = await CollideAsync(connections);
        int requests = _requests;
        if (reload) Reload();
        string preserved = _original;
        if (action == "release")
        {
            await new DownloadEngine(_client).ResumeDownloadAsync(Item);
            Assert.Equal(DownloadStatus.Failed, Item.Status);
            Assert.Equal(_foreign, File.ReadAllBytes(_original));
            preserved = Path.Combine(_root.FullName, "retained.bin");
            File.Move(_original, preserved);
        }
        else
        {
            if (action == "rename")
                Assert.True(Item.Rename("alternate.bin"));
            else if (action == "move")
                Assert.True(await _model.ChangeDownloadPathsAsync([_package], Path.Combine(_root.FullName, "New")));
            else
            {
                var plan = Assert.Single(PackageDirectoryMoveService.Prepare([_package], [_package], Path.Combine(_root.FullName, "Copy")));
                Assert.True(await new PackageDirectoryMoveService(allowHardLinks: false).ExecuteAsync(plan));
                plan.ApplyPaths();
            }
            Assert.NotEqual(_original, Target);
            Assert.True(File.Exists(_original));
            Assert.False(File.Exists(_original + ".part"));
            Assert.False(File.Exists(_original + ".part.segments"));
            Assert.False(File.Exists(Target));
            Assert.Equal(checkpoint, File.ReadAllBytes(Target + ".part.segments"));
        }
        Assert.Equal(_data, File.ReadAllBytes(Target + ".part"));
        Reload();
        await new DownloadEngine(_client) { MaxConnectionsPerDownload = connections }.ResumeDownloadAsync(Item);
        Assert.Equal(requests, _requests);
        Assert.Equal(DownloadStatus.Completed, Item.Status);
        Assert.Equal(_data, File.ReadAllBytes(Target));
        Assert.Equal(_foreign, File.ReadAllBytes(preserved));
        Assert.False(File.Exists(Target + ".part"));
        Assert.False(File.Exists(Target + ".part.segments"));
        Assert.Equal(Target, Assert.Single(MainViewModel.GetItemFilesOnDisk(Item)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FinalCollision_RemovalOnlyDeletesOrRecyclesOwnedBytes(bool package, bool recycle)
    {
        byte[] checkpoint = await CollideAsync();
        if (recycle) Reload();
        var item = Item;
        var bin = _root.CreateSubdirectory("Bin");
        _model.CleanupConfirmationOverride = _ => (true, true, recycle);
        _model.RecyclePaths = paths =>
        {
            foreach (var path in paths) File.Move(path, Path.Combine(bin.FullName, Path.GetFileName(path)));
        };
        if (package) await _model.RemovePackage(_package);
        else await _model.RemoveItem(item);
        Assert.True(File.Exists(_original));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.DoesNotContain(_model.Packages, p => p.Items.Contains(item));
        Assert.False(File.Exists(_original + ".part"));
        Assert.False(File.Exists(_original + ".part.segments"));
        Assert.Equal(recycle ? 2 : 0, bin.GetFiles().Length);
        if (recycle)
        {
            Assert.Equal(_data, File.ReadAllBytes(Path.Combine(bin.FullName, "payload.bin.part")));
            Assert.Equal(checkpoint, File.ReadAllBytes(Path.Combine(bin.FullName, "payload.bin.part.segments")));
        }
    }

    [Theory]
    [InlineData(".part", false)]
    [InlineData(".part.segments", true)]
    public async Task PartialCollision_FolderChangeLeavesUnclaimedFilesAtSource(string suffix, bool reload)
    {
        string foreign = _original + suffix;
        File.WriteAllBytes(foreign, _foreign);
        await new DownloadEngine(_client).ResumeDownloadAsync(Item);
        Assert.True(Item.RejectedFiles?.PartialCollision);
        Assert.Equal(0, _requests);
        if (reload) Reload();
        Assert.True(await _model.ChangeDownloadPathsAsync([_package], Path.Combine(_root.FullName, "New")));
        Assert.NotEqual(_original, Target);
        Assert.True(File.Exists(foreign));
        Assert.Equal(_foreign, File.ReadAllBytes(foreign));
        Assert.False(File.Exists(Target + suffix));
        Reload();
        await new DownloadEngine(_client) { MaxConnectionsPerDownload = 1 }.ResumeDownloadAsync(Item);
        Assert.Equal(DownloadStatus.Completed, Item.Status);
        Assert.Equal(_data, File.ReadAllBytes(Target));
        Assert.Equal(_foreign, File.ReadAllBytes(foreign));
    }

    [Theory]
    [InlineData(".part")]
    [InlineData(".part.segments")]
    public async Task ReplacedWorkingFile_RemainsUntouchedAndOriginalPairCanBeRestored(string suffix)
    {
        byte[] checkpoint = await CollideAsync();
        int requests = _requests;
        string replaced = Target + suffix;
        string retained = replaced + ".saved";
        File.Move(replaced, retained);
        byte[] replacement = File.ReadAllBytes(retained).Select(b => (byte)(b ^ 1)).ToArray();
        File.WriteAllBytes(replaced, replacement);
        File.SetLastWriteTimeUtc(replaced, File.GetLastWriteTimeUtc(retained));
        Reload();
        var engine = new DownloadEngine(_client);
        await engine.ResumeDownloadAsync(Item);
        Assert.True(Item.RejectedFiles?.PartialCollision);
        Reload();
        string untouched = Target + (suffix == ".part" ? ".part.segments" : ".part");
        Assert.Equal(untouched, Assert.Single(MainViewModel.GetPackageFilesOnDisk(_package)));
        var plan = Assert.Single(PackageDirectoryMoveService.Prepare([_package], [_package], Path.Combine(_root.FullName, "New")));
        Assert.Equal(untouched, Assert.Single(plan.Files).Source);
        Assert.Equal(replacement, File.ReadAllBytes(replaced));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));

        File.Move(replaced, replaced + ".other");
        File.Move(retained, replaced);
        File.Move(_original, _original + ".other");
        Assert.Equal(checkpoint, File.ReadAllBytes(Target + ".part.segments"));
        await engine.ResumeDownloadAsync(Item);
        Assert.Equal(DownloadStatus.Completed, Item.Status);
        Assert.Equal(requests, _requests);
        Assert.Equal(_data, File.ReadAllBytes(Target));
        Assert.Equal(replacement, File.ReadAllBytes(replaced + ".other"));
        Assert.Equal(_foreign, File.ReadAllBytes(_original + ".other"));
    }

    [Fact]
    public async Task AnotherPackageReservingThePartial_BlocksRenameRelocationAndCleanup()
    {
        byte[] checkpoint = await CollideAsync();
        Reload();
        string shared = Target + ".part";
        var other = new DownloadPackage { Name = "Other", SaveDirectory = _package.SaveDirectory, IsCustomName = true };
        var reference = new DownloadItem { FileName = Path.GetFileName(shared), SaveFilePath = shared, Status = DownloadStatus.Paused };
        other.AddItems([reference]);
        _model.Packages.Add(other);
        Assert.False(Item.Rename("alternate.bin"));
        Assert.False(await _model.ChangeDownloadPathsAsync([_package], Path.Combine(_root.FullName, "New")));
        Assert.Equal(_original, Target);
        Assert.Equal(_data, File.ReadAllBytes(shared));
        Assert.Equal(checkpoint, File.ReadAllBytes(Target + ".part.segments"));
        await _model.RemovePackage(_package, deleteFilesFromDisk: true);
        Assert.DoesNotContain(_package, _model.Packages);
        Assert.Same(reference, Assert.Single(Assert.Single(_model.Packages).Items));
        Assert.Equal(shared, reference.SaveFilePath);
        Assert.Equal(_data, File.ReadAllBytes(shared));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
    }

    [Fact]
    public async Task AnotherPackageRecordingThePartialAsOutput_KeepsItsFileAndReference()
    {
        await CollideAsync();
        string shared = Target + ".part";
        var other = new DownloadPackage { Name = "Other", SaveDirectory = _package.SaveDirectory, IsCustomName = true };
        other.RecordExtractedFiles([ExtractedPackageFile.Capture(shared)]);
        _model.Packages.Add(other);
        Assert.False(Item.Rename("alternate.bin"));
        Assert.False(await _model.ChangeDownloadPathsAsync([_package], Path.Combine(_root.FullName, "New")));
        await _model.RemovePackage(_package, deleteFilesFromDisk: true);
        Assert.Same(other, Assert.Single(_model.Packages));
        Assert.Equal(shared, Assert.Single(other.ExtractedFiles).Path);
        Assert.Equal(_data, File.ReadAllBytes(shared));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
    }

    [Fact]
    public void SavedCollisionWithoutFileIdentities_DoesNotAdoptFilesWhenTheMessageIsCleared()
    {
        File.WriteAllBytes(Target, _foreign);
        File.WriteAllBytes(Target + ".part", _data);
        Item.SetDownloadFailure(new DownloadFailure { Kind = DownloadFailureKind.DestinationExists });
        Item.PartialFiles = null;
        Reload();
        Assert.Equal(DownloadFailureKind.DestinationExists, Item.FailureDetails?.Kind);
        Item.ClearDownloadFailure();
        Reload();
        Assert.Empty(MainViewModel.GetItemFilesOnDisk(Item));
        Assert.True(Item.Rename("alternate.bin"));
        Assert.False(File.Exists(Target));
        Assert.False(File.Exists(Target + ".part"));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.Equal(_data, File.ReadAllBytes(_original + ".part"));
    }

    [Fact]
    public async Task FinalCollision_PackageRenameDoesNotMoveTheDirectoryAroundForeignFiles()
    {
        byte[] checkpoint = await CollideAsync();
        Assert.True(_package.Rename("Alternate"));
        Assert.Equal(_original, Target);
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.Equal(_data, File.ReadAllBytes(Target + ".part"));
        Assert.Equal(checkpoint, File.ReadAllBytes(Target + ".part.segments"));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "Alternate")));
    }

    [Fact]
    public async Task FinalCollision_DecodedResponseCanBePublishedAfterRestartWithoutAnotherRequest()
    {
        using var buffer = new MemoryStream();
        using (var encoder = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            encoder.Write(_data);
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
        {
            if (++_requests == 1) File.WriteAllBytes(_original, _foreign);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
            response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        }));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 1 }.ResumeDownloadAsync(Item);
        Assert.Equal(DownloadFailureKind.DestinationExists, Item.FailureDetails?.Kind);
        Assert.Equal(_data, File.ReadAllBytes(Target + ".part"));
        Reload();
        Assert.True(Item.Rename("alternate.bin"));
        await new DownloadEngine(client) { MaxConnectionsPerDownload = 1 }.ResumeDownloadAsync(Item);
        Assert.Equal(1, _requests);
        Assert.Equal(DownloadStatus.Completed, Item.Status);
        Assert.Equal(_data, File.ReadAllBytes(Target));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
    }

    [Fact]
    public async Task Rename_RechecksCheckpointAfterMovingThePartial()
    {
        byte[] checkpoint = await CollideAsync();
        string path = Target + ".part.segments";
        Item.RenameFile = (from, to) =>
        {
            File.Move(from, to);
            if (from != _original + ".part") return;
            File.Move(path, path + ".saved");
            File.WriteAllBytes(path, _foreign);
        };
        Assert.False(Item.Rename("alternate.bin"));
        Assert.Equal(_original, Target);
        Assert.Equal(_data, File.ReadAllBytes(Target + ".part"));
        Assert.Equal(_foreign, File.ReadAllBytes(path));
        Assert.Equal(checkpoint, File.ReadAllBytes(path + ".saved"));
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_RechecksWorkingFileAfterScan(bool recycle)
    {
        byte[] checkpoint = await CollideAsync();
        string path = Target + ".part";
        int calls = 0;
        _model.CleanupConfirmationOverride = _ => (true, true, recycle);
        _model.RecyclePaths = paths =>
        {
            foreach (var file in paths) File.Move(file, file + ".recycled");
        };
        _model.DiskCleanupRunner = action =>
        {
            if (++calls == 3)
            {
                File.Move(path, path + ".saved");
                File.WriteAllBytes(path, _foreign);
            }
            action();
            return Task.CompletedTask;
        };
        await _model.RemovePackage(_package);
        Assert.Equal(3, calls);
        Assert.Equal(Reepax.Services.Localization.Loc.Get("Status_CleanupChanged"), _model.StatusSummary);
        Assert.Contains(_package, _model.Packages);
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.Equal(_foreign, File.ReadAllBytes(path));
        Assert.Equal(_data, File.ReadAllBytes(path + ".saved"));
        Assert.Equal(checkpoint, File.ReadAllBytes(path + ".segments"));
    }

    private async Task RejectPublishedFileAsync()
    {
        File.WriteAllBytes(Target, _data);
        Item.RetryCount = SettingsService.Instance.Settings.MaxAutoRetryOnCorruption;
        Item.PendingVerification = new(RejectedDownloadFiles.CaptureIdentity(Target), Item.RetryCount);
        Item.Status = DownloadStatus.Completed;
        var queue = new QueueManager(false, (_, _) =>
            Task.FromResult(ChecksumVerificationResult.Failure("Invalid data")));
        await queue.HandleDownloadCompleted(Item, isNewTransfer: false).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Failed, Item.Status);
        Assert.Null(Item.PendingVerification);
        var rejected = Assert.IsType<RejectedDownloadFiles>(Item.RejectedFiles);
        Assert.True(rejected.Published);
        Assert.Equal(RejectedDownloadFiles.CaptureIdentity(Target), rejected.Data);
    }

    public static IEnumerable<object[]> RejectedFileActions()
    {
        foreach (string action in new[] { "rename", "move", "delete", "recycle" })
        foreach (bool replace in new[] { false, true })
        foreach (bool reload in new[] { false, true })
            yield return [action, replace, reload];
    }

    [Theory]
    [MemberData(nameof(RejectedFileActions))]
    public async Task RejectedPublishedFile_OnlyActsOnTheOriginal(string action, bool replace, bool reload)
    {
        await RejectPublishedFileAsync();
        string retained = Path.Combine(_root.FullName, "retained.bin");
        if (replace)
        {
            File.Move(Target, retained);
            File.WriteAllBytes(Target, _foreign);
            File.SetLastWriteTimeUtc(Target, File.GetLastWriteTimeUtc(retained));
        }
        var originalIdentity = RejectedDownloadFiles.CaptureIdentity(Target);
        if (reload) Reload();
        Assert.True(Item.RejectedFiles?.Published);
        string bin = Path.Combine(_root.FullName, "recycled.bin");
        if (action is "rename" or "move")
        {
            if (action == "rename") Assert.True(Item.Rename("alternate.bin"));
            else Assert.True(await _model.ChangeDownloadPathsAsync([_package], Path.Combine(_root.FullName, "Moved")));
            Assert.NotEqual(_original, Target);
            Assert.Equal(!replace, File.Exists(Target));
            if (!replace) Assert.Equal(_data, File.ReadAllBytes(Target));
        }
        else
        {
            var item = Item;
            _model.CleanupConfirmationOverride = _ => (true, true, action == "recycle");
            _model.RecyclePaths = paths => File.Move(Assert.Single(paths), bin);
            if (action == "delete") await _model.RemoveItem(item);
            else await _model.RemovePackage(_package);
            Assert.DoesNotContain(_model.Packages, p => p.Items.Contains(item));
            Assert.Equal(!replace && action == "recycle", File.Exists(bin));
            if (File.Exists(bin)) Assert.Equal(_data, File.ReadAllBytes(bin));
        }
        Assert.Equal(replace, File.Exists(_original));
        if (replace)
        {
            Assert.Equal(originalIdentity, RejectedDownloadFiles.CaptureIdentity(_original));
            Assert.Equal(_foreign, File.ReadAllBytes(_original));
            Assert.Equal(_data, File.ReadAllBytes(retained));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedPublishedFile_RechecksIdentityAfterCleanupScan(bool recycle)
    {
        await RejectPublishedFileAsync();
        int calls = 0;
        _model.CleanupConfirmationOverride = _ => (true, true, recycle);
        _model.RecyclePaths = paths => File.Move(Assert.Single(paths), _original + ".recycled");
        _model.DiskCleanupRunner = action =>
        {
            if (++calls == 3)
            {
                File.Move(_original, _original + ".saved");
                File.WriteAllBytes(_original, _foreign);
            }
            action();
            return Task.CompletedTask;
        };
        await _model.RemovePackage(_package);
        Assert.Equal(3, calls);
        Assert.Equal(Reepax.Services.Localization.Loc.Get("Status_CleanupChanged"), _model.StatusSummary);
        Assert.Contains(_package, _model.Packages);
        Assert.Equal(_foreign, File.ReadAllBytes(_original));
        Assert.Equal(_data, File.ReadAllBytes(_original + ".saved"));
        Assert.False(File.Exists(_original + ".recycled"));
    }

    public void Dispose()
    {
        _client.Dispose();
        _model.Packages.Clear();
        foreach (var package in _previous) _model.Packages.Add(package);
        _root.Delete(recursive: true);
    }
}
