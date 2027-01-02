using System.IO;
using Reepax.Models;
using Reepax.Services.Storage;
using Reepax.Services.Verification;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class ClearCompletedTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ClearCompleted_");
    private readonly MainViewModel _model = new();
    private readonly DownloadPackage[] _previous;

    public ClearCompletedTests()
    {
        _previous = _model.Packages.ToArray();
        _model.Packages.Clear();
    }

    public void Dispose()
    {
        _model.Packages.Clear();
        foreach (var package in _previous) _model.Packages.Add(package);
        _root.Delete(true);
    }

    private DownloadPackage AddPackage(params DownloadItem[] items)
    {
        var package = new DownloadPackage { Name = "Example", SaveDirectory = _root.FullName };
        package.AddItems(items);
        _model.Packages.Add(package);
        return package;
    }

    [Theory]
    [InlineData(false, true, DownloadStatus.Paused)]
    [InlineData(true, false, DownloadStatus.Paused)]
    [InlineData(false, true, DownloadStatus.Downloading)]
    [InlineData(true, true, DownloadStatus.Downloading)]
    [InlineData(false, false, DownloadStatus.Paused)]
    public void MixedPackage_KeepsResumeDataAndFiles(bool doneEnabled, bool restEnabled, DownloadStatus status)
    {
        var done = new DownloadItem { FileName = "done.bin", Status = DownloadStatus.Completed,
            SaveFilePath = Path.Combine(_root.FullName, "done.bin") };
        var rest = new DownloadItem { FileName = "rest.bin", SaveFilePath = Path.Combine(_root.FullName, "rest.bin"),
            OriginalUrl = "https://example.test/rest", DirectDownloadUrl = "https://example.test/rest.bin",
            TotalBytes = 10, DownloadedBytes = 3, Status = status, ExpectedChecksum = new string('a', 64) };
        var package = AddPackage(done, rest);
        byte[] full = [1, 2, 3, 4], partial = [5, 6, 7];
        File.WriteAllBytes(done.SaveFilePath, full);
        File.WriteAllBytes(rest.SaveFilePath + ".part", partial);
        PartialDownloadFixture.Bind(rest);
        done.IsEnabled = doneEnabled;
        rest.IsEnabled = restEnabled;
        _model.SelectedItem = done;
        Assert.True(_model.ClearCompletedCommand.CanExecute(null));

        _model.ClearCompletedCommand.Execute(null);

        Assert.Same(package, Assert.Single(_model.Packages));
        Assert.Same(rest, Assert.Single(package.Items));
        Assert.Equal(status, rest.Status);
        Assert.Null(_model.SelectedItem);
        Assert.False(_model.CanClearCompleted);
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads(_model.Packages, sync: true);
        var restored = Assert.Single(storage.LoadDownloads());
        var item = Assert.Single(restored.Items);
        Assert.Equal(package.Id, restored.Id);
        Assert.Equal(rest.Id, item.Id);
        Assert.Equal(package.Id, item.PackageId);
        Assert.Equal(restEnabled, item.IsEnabled);
        Assert.Equal(DownloadStatus.Paused, item.Status);
        Assert.Equal(rest.OriginalUrl, item.OriginalUrl);
        Assert.Equal(rest.DirectDownloadUrl, item.DirectDownloadUrl);
        Assert.Equal(rest.ExpectedChecksum, item.ExpectedChecksum);
        Assert.Equal(rest.SaveFilePath, item.SaveFilePath);
        Assert.Equal(3, item.DownloadedBytes);
        Assert.Equal(full, File.ReadAllBytes(done.SaveFilePath));
        Assert.Equal(partial, File.ReadAllBytes(item.SaveFilePath + ".part"));
    }

    [Theory]
    [InlineData("verification")]
    [InlineData("password")]
    [InlineData("cleanup")]
    [InlineData("extracting")]
    [InlineData("automatic")]
    [InlineData("before-steps")]
    [InlineData("manual-failure")]
    [InlineData("path-change")]
    public void PendingWork_BlocksWholePackageEvenWhenAnotherCanBeCleared(string work)
    {
        var item = new DownloadItem { FileName = "example.zip", Status = DownloadStatus.Completed };
        var package = AddPackage(item, new DownloadItem { FileName = "other.bin", Status = DownloadStatus.Completed });
        switch (work)
        {
            case "verification": item.IsVerifyingIntegrity = true; break;
            case "password": package.RequiresArchivePassword = true; break;
            case "cleanup":
                package.PendingArchiveCleanup = new ArchiveCleanupState(false,
                    [new ArchiveCleanupFile(Path.Combine(_root.FullName, item.FileName), item.Id, "", null, 4, 1, false)]);
                package.EnsureNextTaskSteps();
                Assert.Equal(NextTaskStepState.Failed, Assert.Single(package.NextTaskSteps).State);
                break;
            case "extracting": package.IsExtracting = true; break;
            case "automatic": package.AutoExtractArchives = true; package.EnsureNextTaskSteps(); break;
            case "before-steps": package.AutoExtractArchives = true; break;
            case "manual-failure": package.NextTaskSteps.Add(new() { Key = "Extract", State = NextTaskStepState.Failed }); break;
            case "path-change": item.SetPathChangePending(true); break;
        }
        Assert.Equal(DownloadStatus.Completed, package.Status);
        Assert.False(_model.ClearCompletedCommand.CanExecute(null));
        AddPackage(new DownloadItem { FileName = "done.bin", Status = DownloadStatus.Completed });
        _model.ClearCompleted();
        Assert.Same(package, Assert.Single(_model.Packages));
        Assert.Equal(2, package.Items.Count);
    }

    [Theory]
    [InlineData("part.part01.rar", "part.part02.rar")]
    [InlineData("part.R00", "part.rar")]
    [InlineData("part.zip", "part.z01")]
    [InlineData("part.7z.002", "part.7z.003")]
    public void MixedArchive_KeepsUnfinishedSeriesAndClearsIndependentFile(string first, string second)
    {
        var source = new DownloadItem { FileName = first, Status = DownloadStatus.Completed };
        var pending = new DownloadItem { FileName = second, Status = DownloadStatus.Paused, IsEnabled = false };
        var package = AddPackage(source, pending, new DownloadItem { FileName = "other.bin", Status = DownloadStatus.Completed });
        _model.ClearCompleted();
        Assert.Same(package, Assert.Single(_model.Packages));
        Assert.Equal(new[] { source, pending }, package.Items);
        Assert.False(_model.CanClearCompleted);
        pending.Status = DownloadStatus.Completed;
        Assert.True(_model.CanClearCompleted);
        _model.ClearCompleted();
        Assert.Empty(_model.Packages);
    }

    [Fact]
    public void CompletedParent_ReleasesPausedChildAndKeepsItsSelection()
    {
        var parent = AddPackage(new DownloadItem { FileName = "done.zip", Status = DownloadStatus.Completed });
        var rest = new DownloadItem { FileName = "rest.bin", Status = DownloadStatus.Paused };
        var child = AddPackage(rest);
        _model.ClipPackage(child, parent);
        _model.SelectedItem = rest;
        Assert.DoesNotContain(child, _model.RootPackages);
        _model.ClearCompleted();
        Assert.Same(child, Assert.Single(_model.Packages));
        Assert.Same(child, Assert.Single(_model.RootPackages));
        Assert.Null(child.ParentPackageId);
        Assert.Null(child.ParentPackageName);
        Assert.Empty(parent.ClippedPackages);
        Assert.Same(rest, _model.SelectedItem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MixedRepairSet_KeepsSourcesUntilDownloadFinishes(bool enabled)
    {
        var rest = new DownloadItem { FileName = "remaining.bin", Status = DownloadStatus.Paused };
        var package = AddPackage(new DownloadItem { FileName = "data.bin", Status = DownloadStatus.Completed },
            new DownloadItem { FileName = "check.par2", Status = DownloadStatus.Completed, IsEnabled = enabled }, rest);
        Assert.False(_model.CanClearCompleted);
        _model.ClearCompleted();
        Assert.Equal(3, package.Items.Count);
        rest.Status = DownloadStatus.Completed;
        _model.ClearCompleted();
        Assert.Empty(_model.Packages);
    }

    [Fact]
    public async Task Repair_BlocksRemovalUntilOperationEnds()
    {
        var package = AddPackage(new DownloadItem { Status = DownloadStatus.Completed });
        Assert.True(await Par2RepairService.Instance.RunTrackedPackageOperationAsync(package, () =>
        {
            Assert.False(_model.CanClearCompleted);
            _model.ClearCompleted();
            Assert.Same(package, Assert.Single(_model.Packages));
            return Task.FromResult(true);
        }));
        Assert.True(_model.CanClearCompleted);
    }
}
