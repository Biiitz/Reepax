using System.IO;
using System.IO.Compression;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class ArchiveCleanupRetryTests : IDisposable
{
    private readonly ArchiveRecycleTestScope _recycle = new();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ArchiveCleanupRetry_");
    private readonly DownloadPackage[] _previousPackages = QueueManager.Instance.Packages.ToArray();
    private readonly bool _deleteArchives = SettingsService.Instance.Settings.DeleteArchiveAfterExtraction;
    private readonly bool _recycleArchives = SettingsService.Instance.Settings.MoveArchiveToRecycleBin;
    private readonly bool _deletePar2 = SettingsService.Instance.Settings.DeletePar2AfterExtraction;
    private readonly string _language = LocalizationService.Instance.CurrentLanguage;

    public ArchiveCleanupRetryTests()
    {
        DownloadPersistenceService.IsTestEnvironment = true;
        QueueManager.Instance.Packages.Clear();
        var settings = SettingsService.Instance.Settings;
        settings.DeleteArchiveAfterExtraction = false;
        settings.MoveArchiveToRecycleBin = false;
        settings.DeletePar2AfterExtraction = true;
    }

    [Theory]
    [InlineData("archive")]
    [InlineData("part")]
    [InlineData("checkpoint")]
    [InlineData("par2")]
    public async Task FailedDeletion_RemainsVisibleAndRetriesWithoutExtractingAgain(string lockedKind)
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        string lockedPath = lockedKind switch
        {
            "part" => archive + ".part",
            "checkpoint" => archive + ".part.segments",
            "par2" => package.Items[1].SaveFilePath!,
            _ => archive
        };
        byte[] original = File.ReadAllBytes(lockedPath);
        using (var handle = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
            Assert.True(package.IsExtracted);
            Assert.Equal(NextTaskStepState.Done, package.NextTaskSteps.Single(step => step.Key == "Extract").State);
            Assert.Equal(NextTaskStepState.Failed, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
            Assert.False(package.CheckIsFullyCompleted());
            Assert.Equal(original, File.ReadAllBytes(lockedPath));
        }
        string output = Path.Combine(package.SaveDirectory, "payload.txt");
        File.WriteAllText(output, "user changed extracted content");
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(File.Exists(lockedPath));
        Assert.Equal("user changed extracted content", File.ReadAllText(output));
        Assert.Equal(NextTaskStepState.Done, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        Assert.True(package.CheckIsFullyCompleted());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RemovingCleanupOwners_CompletesRemainingPackage(bool multiple, bool deleteFiles)
    {
        var model = new MainViewModel { CleanupConfirmationOverride = _ => (true, deleteFiles, false) };
        var package = CreatePackage();
        var archive = package.Items[0];
        var parity = package.Items[1];
        var keep = multiple ? AddRemainingFile(package) : parity;
        SettingsService.Instance.Settings.DeletePar2AfterExtraction = multiple;
        string path = archive.SaveFilePath!;
        string part = path + ".part";
        var files = new[] { path, part, parity.SaveFilePath!, keep.SaveFilePath! }.Distinct().ToDictionary(p => p, File.ReadAllBytes);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(part, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(parity.SaveFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        Assert.Equal(multiple ? 3 : 2, package.PendingArchiveCleanup!.Files.Length);
        Assert.False(package.IsFullyCompleted);
        package.HasCompletedNotified = false;
        string output = Path.Combine(package.SaveDirectory, "payload.txt");
        byte[] edited = [9, 8, 7];
        File.WriteAllBytes(output, edited);
        package.IsExpanded = true;
        if (multiple)
        {
            archive.IsSelected = parity.IsSelected = true;
            await model.DeleteSelected();
        }
        else await model.DeleteFromDownloadListAsync(contextItem: archive);

        Assert.Same(keep, Assert.Single(package.Items));
        Assert.Contains(package, model.Packages);
        foreach (var (file, bytes) in files)
        {
            if (deleteFiles && file != keep.SaveFilePath) Assert.False(File.Exists(file), file);
            else Assert.Equal(bytes, File.ReadAllBytes(file));
        }
        AssertCleanupFinished(package);
        Assert.True(package.HasCompletedNotified);
        await model.RetryArchiveCleanupAsync(package);
        Assert.Equal(edited, File.ReadAllBytes(output));
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        AssertCleanupFinished(Assert.Single(storage.LoadDownloads()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerChangeDuringRetry_ProtectsTheNextFileEvenAfterItsPathWasResolved(bool remove)
    {
        var model = new MainViewModel();
        var package = CreatePackage();
        package.DeleteArchiveAfterExtraction = false;
        package.MoveArchiveToRecycleBin = true;
        var archive = package.Items[0];
        var parity = package.Items[1];
        var original = File.ReadAllBytes(parity.SaveFilePath!);
        var service = ArchiveExtractionService.Instance;
        using (File.Open(archive.SaveFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(parity.SaveFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await service.CheckAndExtractPackageAsync(package));
        Assert.Equal(new Guid?[] { archive.Id, parity.Id }, package.PendingArchiveCleanup!.Files.Select(file => file.ItemId));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var recycle = service.RecyclePaths;
        service.RecyclePaths = paths =>
        {
            started.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            recycle(paths);
        };
        var retry = model.RetryArchiveCleanupAsync(package);
        Task removal = Task.CompletedTask;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (remove)
            {
                removal = model.RemoveItem(parity, deleteFilesFromDisk: false);
                Assert.True(parity.IsRemovalPending || parity.IsRemoved);
            }
            else parity.IsEnabled = false;
        }
        finally
        {
            resume.Set();
            await retry;
        }
        await removal;
        Assert.Equal(original, File.ReadAllBytes(parity.SaveFilePath!));
        Assert.Single(_recycle.RecycledPaths);
        if (remove) Assert.DoesNotContain(parity, package.Items);
        else
        {
            Assert.Equal(parity.Id, Assert.Single(package.PendingArchiveCleanup!.Files).ItemId);
            parity.IsEnabled = true;
            await model.RetryArchiveCleanupAsync(package);
            Assert.False(File.Exists(parity.SaveFilePath));
        }
        AssertCleanupFinished(package);
    }

    [Fact]
    public async Task CancelledAndFailedRemoval_KeepCleanupRetryable()
    {
        var package = CreatePackage();
        var archive = package.Items[0];
        string path = archive.SaveFilePath!;
        byte[] original = File.ReadAllBytes(path);
        var model = new MainViewModel { CleanupConfirmationOverride = _ => (false, true, false) };
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
            var state = package.PendingArchiveCleanup!;
            Assert.Equal(archive.Id, Assert.Single(state.Files).ItemId);
            await model.RemoveItem(archive);
            Assert.Same(state, package.PendingArchiveCleanup);
            Assert.Contains(archive, package.Items);
            await model.RemoveItem(archive, deleteFilesFromDisk: true);
            Assert.Same(state, package.PendingArchiveCleanup);
            Assert.Contains(archive, package.Items);
            Assert.False(package.IsFullyCompleted);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        await model.RetryArchiveCleanupAsync(package);
        Assert.False(File.Exists(path));
        AssertCleanupFinished(package);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrphanedCleanupAfterReload_FinishesWithoutUsingTheOldPath(bool replace)
    {
        var package = CreatePackage();
        var archive = package.Items[0];
        string path = archive.SaveFilePath!;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        var stale = package.PendingArchiveCleanup!;
        var entry = Assert.Single(stale.Files);
        byte[] replacement = File.ReadAllBytes(path);
        replacement[^1] ^= 1;
        File.Delete(path);
        package.Items.Remove(archive);
        // Recreate a profile saved by an older version after removing the owner.
        package.PendingArchiveCleanup = stale;
        package.SetNextTaskFailed("Cleanup");
        string output = Path.Combine(package.SaveDirectory, "payload.txt");
        byte[] edited = [4, 5, 6];
        File.WriteAllBytes(output, edited);
        if (replace)
        {
            File.WriteAllBytes(path, replacement);
            File.SetLastWriteTimeUtc(path, new DateTime(entry.LastWriteTicks, DateTimeKind.Utc));
            Assert.Equal(entry.LastWriteTicks, File.GetLastWriteTimeUtc(path).Ticks);
            package.Items.Add(new DownloadItem { FileName = archive.FileName, SaveFilePath = path, Status = DownloadStatus.Completed });
        }

        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        QueueManager.Instance.Packages.Clear();
        var restored = Assert.Single(storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        Assert.Equal(entry, Assert.Single(restored.PendingArchiveCleanup!.Files));
        Assert.DoesNotContain(restored.Items, item => item.Id == entry.ItemId);
        var model = new MainViewModel();
        await model.RetryArchiveCleanupAsync(restored);
        AssertCleanupFinished(restored);
        Assert.Equal(restored.StatusMessage, model.StatusSummary);
        Assert.Equal(edited, File.ReadAllBytes(output));
        if (replace) Assert.Equal(replacement, File.ReadAllBytes(path));
        else Assert.False(File.Exists(path));
        storage.SaveDownloads([restored], sync: true);
        AssertCleanupFinished(Assert.Single(storage.LoadDownloads()));
    }

    [Fact]
    public async Task RemovingOneOwner_RetainsDisabledOwnerAndVerifiedParityAcrossReload()
    {
        var package = CreatePackage();
        var archive = package.Items[0];
        var tracked = package.Items[1];
        var keep = AddRemainingFile(package);
        var parity = await Par2RepairServiceTests.CreateParityAsync(package.SaveDirectory, archive.SaveFilePath!);
        var original = File.ReadAllBytes(archive.SaveFilePath!);
        var trackedBytes = File.ReadAllBytes(tracked.SaveFilePath!);
        using (File.Open(archive.SaveFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(tracked.SaveFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(parity, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        Assert.Equal(3, package.PendingArchiveCleanup!.Files.Length);
        var plan = package.PendingArchiveCleanup;
        package.Items.Move(0, 1);
        Assert.Same(plan, package.PendingArchiveCleanup);
        var output = Path.Combine(package.SaveDirectory, "payload.txt");
        byte[] edited = [10, 11, 12];
        File.WriteAllBytes(output, edited);
        tracked.IsEnabled = false;
        var model = new MainViewModel();
        await model.RemoveItem(archive, deleteFilesFromDisk: false);
        Assert.DoesNotContain(archive, package.Items);
        Assert.Contains(keep, package.Items);
        Assert.Equal(2, package.PendingArchiveCleanup!.Files.Length);
        Assert.Contains(package.PendingArchiveCleanup.Files, f => f.ItemId == null && f.Path == parity && f.Par2Sha256 != null);
        Assert.Equal(Loc.Format("Status_ArchiveCleanupFailed", 2), package.StatusMessage);
        Assert.False(package.IsFullyCompleted);

        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        QueueManager.Instance.Packages.Clear();
        var restored = Assert.Single(storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        await model.RetryArchiveCleanupAsync(restored);
        Assert.False(File.Exists(parity));
        Assert.Equal(tracked.Id, Assert.Single(restored.PendingArchiveCleanup!.Files).ItemId);
        Assert.Equal(Loc.Format("Status_ArchiveCleanupFailed", 1), restored.StatusMessage);
        Assert.Equal(trackedBytes, File.ReadAllBytes(tracked.SaveFilePath!));
        restored.Items.Single(item => item.Id == tracked.Id).IsEnabled = true;
        await model.RetryArchiveCleanupAsync(restored);
        AssertCleanupFinished(restored);
        Assert.False(File.Exists(tracked.SaveFilePath));
        Assert.Equal(original, File.ReadAllBytes(archive.SaveFilePath!));
        Assert.Equal(edited, File.ReadAllBytes(output));
    }

    private static DownloadItem AddRemainingFile(DownloadPackage package)
    {
        string path = Path.Combine(package.SaveDirectory, "keep.txt");
        File.WriteAllText(path, "keep");
        var item = new DownloadItem { FileName = "keep.txt", SaveFilePath = path, Status = DownloadStatus.Completed };
        package.Items.Add(item);
        return item;
    }

    private static void AssertCleanupFinished(DownloadPackage package)
    {
        Assert.Null(package.PendingArchiveCleanup);
        Assert.True(package.IsExtracted);
        Assert.Equal(NextTaskStepState.Done, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        Assert.Equal(Loc.Get("Status_CompletedAndExtracted"), package.StatusMessage);
        Assert.True(package.IsFullyCompleted);
    }

    [Theory]
    [InlineData("de", false)]
    [InlineData("en", true)]
    public async Task PendingCleanup_SurvivesReloadAndPreservesExtraction(string language, bool history)
    {
        LocalizationService.Instance.CurrentLanguage = language;
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        if (history) storage.SaveHistory(new[] { package }, sync: true);
        else storage.SaveDownloads(new[] { package }, sync: true);
        QueueManager.Instance.Packages.Clear();
        var restored = Assert.Single(history ? storage.LoadHistory() : storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        Assert.True(restored.IsExtracted);
        Assert.True(restored.HasPendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Failed, restored.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        Assert.Equal(Loc.Format("Status_ArchiveCleanupFailed", restored.PendingArchiveCleanup!.Files.Length), restored.StatusMessage);
        string output = Path.Combine(restored.SaveDirectory, "payload.txt");
        File.WriteAllText(output, "preserved after reload");
        restored.DeleteArchiveAfterExtraction = false;
        restored.MoveArchiveToRecycleBin = true;
        SettingsService.Instance.Settings.MoveArchiveToRecycleBin = true;
        await new MainViewModel().RetryArchiveCleanupAsync(restored);
        Assert.False(File.Exists(archive));
        Assert.Empty(_recycle.RecycledPaths);
        Assert.Equal("preserved after reload", File.ReadAllText(output));
        Assert.False(restored.HasPendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Done, restored.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
    }

    [Fact]
    public async Task LegacyCleanupAfterReload_PreservesUnverifiedPar2FileAndFinishesArchiveCleanup()
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));

        const string unrelatedName = "unrelated.par2";
        string unrelated = Path.Combine(package.SaveDirectory, unrelatedName);
        byte[] unrelatedBytes = [6, 2, 1, 0];
        File.WriteAllBytes(unrelated, unrelatedBytes);
        var info = new FileInfo(unrelated);
        var legacy = new ArchiveCleanupFile(unrelated, null, "", unrelatedName, info.Length, info.LastWriteTimeUtc.Ticks, false);
        var pending = package.PendingArchiveCleanup!;
        package.PendingArchiveCleanup = pending with { Files = [..pending.Files, legacy] };
        string output = Path.Combine(package.SaveDirectory, "payload.txt");
        byte[] outputBytes = File.ReadAllBytes(output);

        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        QueueManager.Instance.Packages.Clear();
        var restored = Assert.Single(storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        Assert.Contains(legacy, restored.PendingArchiveCleanup!.Files);

        await new MainViewModel().RetryArchiveCleanupAsync(restored);

        Assert.False(File.Exists(archive));
        Assert.True(File.Exists(unrelated));
        Assert.Equal(unrelatedBytes, File.ReadAllBytes(unrelated));
        Assert.Equal(outputBytes, File.ReadAllBytes(output));
        Assert.False(restored.HasPendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Done, restored.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedPar2Retry_AfterReloadChecksFileBytes(bool replace)
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        string parity = await Par2RepairServiceTests.CreateParityAsync(package.SaveDirectory, archive);
        byte[] bytes = File.ReadAllBytes(parity);
        var modified = File.GetLastWriteTimeUtc(parity);
        using (var locked = new FileStream(parity, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
            Assert.False(File.Exists(archive));
            var pending = Assert.Single(package.PendingArchiveCleanup!.Files);
            Assert.Null(pending.ItemId);
            Assert.Equal(parity, pending.Path);
            Assert.NotNull(pending.Par2Sha256);
        }

        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        if (replace) storage.SaveHistory([package], sync: true);
        else storage.SaveDownloads([package], sync: true);
        QueueManager.Instance.Packages.Clear();
        var restored = Assert.Single(replace ? storage.LoadHistory() : storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        string output = Path.Combine(restored.SaveDirectory, "payload.txt");
        byte[] outputBytes = File.ReadAllBytes(output);

        if (replace)
        {
            byte[] replacement = bytes.ToArray();
            replacement[^1] ^= 1;
            File.WriteAllBytes(parity, replacement);
            File.SetLastWriteTimeUtc(parity, modified);
            Assert.Equal(modified, File.GetLastWriteTimeUtc(parity));
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(restored, force: true));
            Assert.Equal(replacement, File.ReadAllBytes(parity));
            Assert.True(restored.HasPendingArchiveCleanup);
            File.WriteAllBytes(parity, bytes);
            File.SetLastWriteTimeUtc(parity, modified);
        }

        await new MainViewModel().RetryArchiveCleanupAsync(restored);

        Assert.False(File.Exists(parity));
        Assert.False(restored.HasPendingArchiveCleanup);
        Assert.Equal(outputBytes, File.ReadAllBytes(output));
        Assert.Equal(NextTaskStepState.Done, restored.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingCleanup_FollowsVerifiedPackageMoves(bool copy)
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        var plan = Assert.Single(PackageDirectoryMoveService.Prepare(new[] { package }, new[] { package }, Path.Combine(_root.FullName, "Moved")));
        Assert.True(await new PackageDirectoryMoveService(allowHardLinks: !copy).ExecuteAsync(plan));
        package.SaveDirectory = plan.Target;
        foreach (var pair in plan.ItemPaths) pair.Key.SaveFilePath = pair.Value;
        package.ExtractionDirectory = plan.ExtractionDirectory;
        string movedOutput = Path.Combine(package.SaveDirectory, "payload.txt");
        File.WriteAllText(movedOutput, "preserved after move");
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(File.Exists(package.Items[0].SaveFilePath));
        Assert.False(File.Exists(archive));
        Assert.False(package.HasPendingArchiveCleanup);
        Assert.Equal("preserved after move", File.ReadAllText(movedOutput));
    }

    [Fact]
    public async Task ChangedPendingFile_IsRetainedUntilConflictIsResolved()
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        File.WriteAllText(archive, "replacement user data");
        File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddMinutes(1));
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.Equal("replacement user data", File.ReadAllText(archive));
        Assert.True(package.HasPendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Failed, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        File.Move(archive, Path.Combine(_root.FullName, "preserved.bin"));
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(package.HasPendingArchiveCleanup);
        Assert.Equal("replacement user data", File.ReadAllText(Path.Combine(_root.FullName, "preserved.bin")));
    }

    [Fact]
    public async Task RecycleRetry_AfterReloadDoesNotAdoptAChangedPermanentDeletionSetting()
    {
        var package = CreatePackage();
        package.DeleteArchiveAfterExtraction = false;
        package.MoveArchiveToRecycleBin = true;
        var backend = ArchiveExtractionService.Instance.RecyclePaths;
        ArchiveExtractionService.Instance.RecyclePaths = _ => throw new IOException("Recycle unavailable.");
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        string archive = package.Items[0].SaveFilePath!;
        byte[] original = File.ReadAllBytes(archive);
        package.DeleteArchiveAfterExtraction = true;
        package.MoveArchiveToRecycleBin = false;
        SettingsService.Instance.Settings.DeleteArchiveAfterExtraction = true;
        using var storage = new DownloadPersistenceService(Path.Combine(_root.FullName, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        QueueManager.Instance.Packages.Clear();
        package = Assert.Single(storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(package);
        Assert.True(package.PendingArchiveCleanup!.RecycleArchives);
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.Equal(original, File.ReadAllBytes(archive));
        Assert.True(package.HasPendingArchiveCleanup);
        ArchiveExtractionService.Instance.RecyclePaths = backend;
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(File.Exists(archive));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(_recycle.RecycledPaths)));
        Assert.False(package.HasPendingArchiveCleanup);
    }

    [Fact]
    public async Task NewOwnerOfPendingPath_IsProtectedDuringRetry()
    {
        var package = CreatePackage();
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        byte[] original = File.ReadAllBytes(archive);
        var other = new DownloadPackage { Name = "Other", IsCustomName = true, AutoPar2Repair = false };
        other.Items.Add(new DownloadItem { FileName = "archive.zip", SaveFilePath = archive, Status = DownloadStatus.Paused });
        QueueManager.Instance.Packages.Add(other);
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.Equal(original, File.ReadAllBytes(archive));
        Assert.True(package.HasPendingArchiveCleanup);
        QueueManager.Instance.Packages.Remove(other);
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(File.Exists(archive));
    }

    [Fact]
    public async Task CancelledCleanup_RemainsRetryableWithoutUndoingExtraction()
    {
        var package = CreatePackage();
        package.DeleteArchiveAfterExtraction = false;
        package.MoveArchiveToRecycleBin = true;
        using var cancellation = new CancellationTokenSource();
        var backend = ArchiveExtractionService.Instance.RecyclePaths;
        ArchiveExtractionService.Instance.RecyclePaths = paths =>
        {
            backend(paths);
            cancellation.Cancel();
        };
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, cancellation.Token));
        Assert.True(package.IsExtracted);
        Assert.True(package.HasPendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Done, package.NextTaskSteps.Single(step => step.Key == "Extract").State);
        Assert.Equal(NextTaskStepState.Failed, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        string output = Path.Combine(package.SaveDirectory, "payload.txt");
        File.WriteAllText(output, "preserved after cancellation");
        ArchiveExtractionService.Instance.RecyclePaths = backend;
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.False(package.HasPendingArchiveCleanup);
        Assert.Equal("preserved after cancellation", File.ReadAllText(output));
    }

    [Theory]
    [InlineData("de", false)]
    [InlineData("en", true)]
    public async Task ManualCleanupFailure_UsesLocalizedStatusAndRemainsVisible(string language, bool globalRecycle)
    {
        var viewModel = new MainViewModel();
        LocalizationService.Instance.CurrentLanguage = language;
        var package = CreatePackage();
        package.AutoExtractArchives = false;
        SettingsService.Instance.Settings.MoveArchiveToRecycleBin = globalRecycle;
        string archive = package.Items[0].SaveFilePath!;
        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, force: true));
        Assert.True(package.IsExtracted);
        Assert.True(package.HasPendingArchiveCleanup);
        Assert.False(package.CheckIsFullyCompleted());
        Assert.Equal(Loc.Format("Status_ArchiveCleanupFailed", package.PendingArchiveCleanup!.Files.Length), package.StatusMessage);
        package.RecalculateAggregates(force: true);
        Assert.Equal(NextTaskStepState.Failed, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        string diagnostic = Loc.Format("Status_ArchiveCleanupFailed", package.PendingArchiveCleanup.Files.Length);
        Assert.Equal(diagnostic, package.StatusMessage);
        LocalizationService.Instance.CurrentLanguage = language == "de" ? "en" : "de";
        Assert.Equal(diagnostic, package.StatusMessage);
        Assert.Equal(NextTaskStepState.Failed, package.NextTaskSteps.Single(step => step.Key == "Cleanup").State);
        Assert.True(File.Exists(archive));
        await viewModel.RetryArchiveCleanupAsync(package);
        Assert.False(package.HasPendingArchiveCleanup);
        Assert.Equal(Loc.Get("Status_CompletedAndExtracted"), package.StatusMessage);
    }

    private DownloadPackage CreatePackage()
    {
        string directory = Path.Combine(_root.FullName, "Archive");
        Directory.CreateDirectory(directory);
        string archive = Path.Combine(directory, "archive.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("payload.txt").Open())) writer.Write("archive payload");
        string par2 = Path.Combine(directory, "archive.par2");
        File.WriteAllText(par2, "recovery input");
        var package = new DownloadPackage
        {
            Name = "Archive", IsCustomName = true, SaveDirectory = directory, AutoExtractArchives = true,
            AutoPar2Repair = false, DeleteArchiveAfterExtraction = true, HasCompletedNotified = true
        };
        foreach (string path in new[] { archive, par2 }) package.Items.Add(new DownloadItem
        {
            FileName = Path.GetFileName(path), SaveFilePath = path, Status = DownloadStatus.Completed,
            TotalBytes = new FileInfo(path).Length, DownloadedBytes = new FileInfo(path).Length
        });
        ArchiveCleanupSafetyTests.WriteDownloadSidecars(package.Items[0]);
        QueueManager.Instance.Packages.Add(package);
        return package;
    }

    public void Dispose()
    {
        _recycle.Dispose();
        QueueManager.Instance.Packages.Clear();
        foreach (var package in _previousPackages) QueueManager.Instance.Packages.Add(package);
        var settings = SettingsService.Instance.Settings;
        settings.DeleteArchiveAfterExtraction = _deleteArchives;
        settings.MoveArchiveToRecycleBin = _recycleArchives;
        settings.DeletePar2AfterExtraction = _deletePar2;
        LocalizationService.Instance.CurrentLanguage = _language;
        string temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(_root.Parent?.FullName, temporaryRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected temporary directory.");
        _root.Delete(recursive: true);
    }
}
