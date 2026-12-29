using System.IO;
using System.IO.Compression;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Verification;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class PackagePipelineTests
{
    [Theory]
    [InlineData("keep")]
    [InlineData("removed")]
    [InlineData("restart")]
    [InlineData("restart-ready")]
    [InlineData("parity")]
    [InlineData("plain")]
    [InlineData("collision")]
    [InlineData("foreign")]
    [InlineData("cancel")]
    [InlineData("cleanup")]
    public async Task AppendToExtractedPackage_ProcessesOnlyNewArchives(string scenario)
    {
        static byte[] Zip(string name, byte[] contents)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var output = zip.CreateEntry(name).Open()) output.Write(contents);
            return buffer.ToArray();
        }

        var files = new Dictionary<string, byte[]> { ["first.zip"] = Zip("first.bin", [1, 2, 3]) };
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(files);
        var package = fixture.Package;
        var actions = PostDownloadActionService.Instance;
        actions.CurrentAction = PostDownloadAction.None;
        package.AutoPar2Repair = false;
        package.DeleteArchiveAfterExtraction = scenario is "removed" or "cleanup";
        var first = Assert.Single(package.Items);
        await fixture.DownloadFileAsync(first);
        Assert.True(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(package.IsExtracted);
        Assert.Equal(1, fixture.NotificationCount);
        Assert.Equal(1, fixture.PackageSounds);
        string previous = Path.Combine(package.SaveDirectory, "first.bin");
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(previous));
        byte[] edited = [17, 18, 19];
        File.WriteAllBytes(previous, edited);
        var model = new MainViewModel();
        model.AddLinksToPackage(package, first.OriginalUrl);
        Assert.True(package.HasCompletedNotified);
        Assert.True(package.IsExtracted);
        Assert.Single(package.Items);
        Assert.False(fixture.HasPendingExtraction);

        if (scenario == "parity")
        {
            package.AutoPar2Repair = true;
            package.Items.Add(new DownloadItem { FileName = "first.par2",
                SaveFilePath = Path.Combine(package.SaveDirectory, "first.par2"), Status = DownloadStatus.Completed });
            package.SetNextTaskDone("Par2");
        }
        if (scenario == "cleanup")
        {
            File.WriteAllBytes(first.SaveFilePath!, files["first.zip"]);
            var source = new FileInfo(first.SaveFilePath!);
            package.PendingArchiveCleanup = new(false,
                [new(source.FullName, first.Id, "", source.Name, source.Length, source.LastWriteTimeUtc.Ticks, false)]);
            package.SetNextTaskFailed("Cleanup");
        }
        string name = scenario == "plain" ? "second.bin" : "second.zip";
        byte[] payload = [4, 5, 6];
        files[name] = scenario == "plain" ? payload : Zip(scenario switch
        {
            "collision" => "first.bin",
            "foreign" => "unaffected.bin",
            _ => "second.bin"
        }, payload);
        actions.CurrentAction = PostDownloadAction.Sleep;
        model.AddLinksToPackage(package, fixture.Source.Url(name));
        await model.ResolvePackageSizesAsync([package]);
        Assert.Equal(scenario == "parity" ? 3 : 2, package.Items.Count);
        Assert.Equal(1, fixture.PackageSounds);
        if (scenario is "restart" or "removed" or "cleanup")
        {
            fixture.ReloadPackage();
            package = fixture.Package;
        }
        var second = package.Items.Last();
        Assert.False(package.IsFullyCompleted);
        Assert.Equal(0, fixture.CountdownCount);
        if (scenario is "cancel" or "restart-ready") fixture.AutoStartExtraction = false;
        await fixture.DownloadFileAsync(second);
        if (scenario == "restart-ready")
        {
            fixture.ReloadPackage();
            package = fixture.Package;
            Assert.False(package.IsFullyCompleted);
            Assert.False(package.HasCompletedNotified);
            fixture.AutoStartExtraction = true;
            QueueManager.Instance.ProcessQueue();
        }
        if (scenario != "plain")
        {
            Assert.False(package.IsFullyCompleted);
            Assert.False(package.HasCompletedNotified);
            Assert.Equal(1, fixture.PackageSounds);
            Assert.Equal(0, fixture.CountdownCount);
            if (scenario == "cancel")
            {
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                Assert.False(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package, cancelled.Token));
                Assert.False(package.IsExtracted);
                Assert.True(await fixture.RetryExtractionAsync());
            }
            else
            {
                bool result = await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(scenario is not ("collision" or "foreign"), result);
            }
        }
        Assert.Equal(edited, File.ReadAllBytes(previous));
        Assert.Equal(fixture.Unaffected, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "unaffected.bin")));
        if (scenario == "removed") Assert.False(File.Exists(first.SaveFilePath));
        else Assert.Equal(files["first.zip"], File.ReadAllBytes(first.SaveFilePath!));
        if (scenario is "collision" or "foreign" or "cleanup")
        {
            Assert.False(package.IsFullyCompleted);
            Assert.Equal(0, fixture.CountdownCount);
            Assert.Equal(1, fixture.NotificationCount);
            Assert.Equal(1, fixture.PackageSounds);
            if (scenario == "cleanup")
            {
                Assert.Equal(first.Id, Assert.Single(package.PendingArchiveCleanup!.Files).ItemId);
                Assert.False(File.Exists(second.SaveFilePath));
                Assert.Equal(payload, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "second.bin")));
            }
            else Assert.Equal(files[name], File.ReadAllBytes(second.SaveFilePath!));
            return;
        }
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "second.bin")));
        Assert.True(package.IsFullyCompleted);
        Assert.True(package.IsExtracted);
        package.RecalculateAggregates(force: true);
        Assert.True(package.IsFullyCompleted);
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
        fixture.EvaluateCompletion();
        await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, fixture.NotificationCount);
        Assert.Equal(2, fixture.PackageSounds);
        Assert.Equal(1, fixture.CountdownCount);
        Assert.Empty(fixture.EarlyCompletion);
        Assert.False(actions.IsCountdownActive);
    }

    [Fact]
    public async Task LocalDownload_EntersCompletedFilterAndUpdatesFilteredOverview()
    {
        byte[] bytes = [2, 4, 6, 8];
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(
            new Dictionary<string, byte[]> { ["download.bin"] = bytes });
        var model = new MainViewModel();
        var previousFilter = model.SelectedStatusFilter;
        var previousScope = model.Overview.Scope;
        bool wasOverviewShown = model.Overview.IsShown;
        try
        {
            model.SelectedStatusFilter = DownloadStatusFilter.Completed;
            model.Overview.IsShown = true;
            model.Overview.Scope = DownloadOverviewScope.Filtered;
            model.Overview.SetPresentationActive(true);
            Assert.Empty(model.RootPackages);
            Assert.Equal(Loc.Format("Overview_Compact", 0, 0), model.Overview.CompactSummary);

            var package = fixture.Package;
            var item = Assert.Single(package.Items);
            await fixture.DownloadFileAsync(item);
            Assert.True(package.IsFullyCompleted);
            Assert.Equal(bytes, File.ReadAllBytes(item.SaveFilePath!));

            model.RecalculateGlobalStats();
            Assert.Same(package, Assert.Single(model.RootPackages));
            Assert.Equal(Loc.Format("Overview_Compact", 1, 0), model.Overview.CompactSummary);
        }
        finally
        {
            model.Overview.SetPresentationActive(false);
            model.Overview.Scope = previousScope;
            model.Overview.IsShown = wasOverviewShown;
            model.SelectedStatusFilter = previousFilter;
        }
    }

    [Fact]
    public async Task LocalDownload_PlainFilesCompleteWithoutExtractionAndReleaseGlobalAction()
    {
        byte[] data = [1, 3, 5, 7];
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(new Dictionary<string, byte[]>
        {
            ["first.bin"] = data,
            ["second.txt"] = data
        });
        var package = fixture.Package;
        package.DeleteArchiveAfterExtraction = true;
        var alreadyComplete = new DownloadPackage { HasCompletedNotified = true };
        alreadyComplete.Items.Add(new DownloadItem { FileName = "other.txt", Status = DownloadStatus.Completed });
        QueueManager.Instance.Packages.Add(alreadyComplete);

        await fixture.DownloadFileAsync(package.Items[0]);
        Assert.False(package.IsFullyCompleted);
        Assert.Equal(0, fixture.NotificationCount);
        Assert.Equal(0, fixture.CountdownCount);
        await fixture.DownloadFileAsync(package.Items[1]);

        Assert.True(package.AreDownloadsCompleted);
        Assert.True(package.IsFullyCompleted);
        Assert.False(package.IsExtracted);
        Assert.False(package.HasNextTasks);
        Assert.Empty(package.NextTaskSteps);
        Assert.Equal(Loc.Get("Status_Completed"), package.StatusMessage);
        Assert.False(fixture.HasPendingExtraction);
        foreach (var item in package.Items)
        {
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Equal(item.ExpectedChecksum, item.CalculatedChecksum, ignoreCase: true);
        }
        await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
        fixture.EvaluateCompletion();
        Assert.Equal(1, fixture.NotificationCount);
        Assert.Equal(1, fixture.CountdownCount);
        Assert.Empty(fixture.EarlyCompletion);
        Assert.False(PostDownloadActionService.Instance.IsCountdownActive);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("loose")]
    [InlineData("foreign")]
    [InlineData("disabled")]
    public async Task LocalDownload_ExtractsOnlyAnActivePackageArchive(string archiveOwner)
    {
        bool responseNamesArchive = archiveOwner == "download";
        byte[] payload = [1, 3, 5, 7];
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = archive.CreateEntry("payload.bin").Open())
            entry.Write(payload);
        byte[] zip = memory.ToArray();
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(
            new Dictionary<string, byte[]> { ["download.bin"] = responseNamesArchive ? zip : payload },
            responseNamesArchive ? new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=example.zip" } : null);
        string archivePath = Path.Combine(fixture.Package.SaveDirectory, "example.zip");
        if (!responseNamesArchive)
            File.WriteAllBytes(archivePath, zip);

        var item = Assert.Single(fixture.Package.Items);
        var archiveItem = new DownloadItem { FileName = "example.zip", SaveFilePath = archivePath,
            Status = DownloadStatus.Completed, IsEnabled = archiveOwner != "disabled" };
        DownloadPackage? other = null;
        string otherOutput = Path.Combine(fixture.Package.SaveDirectory, "other-result.bin");
        if (archiveOwner == "foreign")
        {
            other = new DownloadPackage { Name = "Other package", IsCustomName = true, SaveDirectory = fixture.Package.SaveDirectory };
            other.AddItems([archiveItem]);
            File.WriteAllBytes(otherOutput, fixture.Unaffected);
            other.RecordExtractedFiles([new ExtractedPackageFile(otherOutput, fixture.Unaffected.Length, File.GetLastWriteTimeUtc(otherOutput).Ticks)]);
            QueueManager.Instance.Packages.Add(other);
        }
        else if (archiveOwner == "disabled") fixture.Package.AddItems([archiveItem]);
        await fixture.DownloadFileAsync(item);
        Assert.Equal(responseNamesArchive ? "example.zip" : "download.bin", item.FileName);
        if (fixture.HasPendingExtraction)
            Assert.True(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(15)));

        var service = ArchiveExtractionService.Instance;
        Assert.True(fixture.Package.IsFullyCompleted);
        Assert.Equal(responseNamesArchive, fixture.Package.IsExtracted);
        Assert.Equal(responseNamesArchive ? payload : fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(zip, File.ReadAllBytes(archivePath));
        if (!responseNamesArchive)
        {
            Assert.False(service.CanExtractPackage(fixture.Package));
            Assert.Empty(service.GetPackageArchivePasswordTargets(fixture.Package));
            Assert.False((await service.CheckPackagePasswordsAsync(fixture.Package, default)).Ready);
            Assert.False(await fixture.RetryExtractionAsync());
            Assert.Empty(fixture.Package.ExtractedFiles);
            Assert.Empty(fixture.Package.NextTaskSteps);
        }
        if (other != null)
        {
            Assert.Equal(otherOutput, Assert.Single(other.ExtractedFiles).Path);
            Assert.Equal(fixture.Unaffected, File.ReadAllBytes(otherOutput));
        }
        Assert.Equal(1, fixture.NotificationCount);
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("reload")]
    [InlineData("disabled")]
    [InlineData("insufficient")]
    [InlineData("unrelated")]
    [InlineData("missing-companion")]
    [InlineData("cancel")]
    [InlineData("manual-plan")]
    public async Task MissingRegisteredVolume_UsesPar2BeforeExtraction(string scenario)
    {
        const string firstName = "example.zip.001";
        const string secondName = "example.zip.002";
        const string companionName = "description.txt";
        byte[] payload = Enumerable.Range(0, 128).Select(index => (byte)index).ToArray();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("payload.bin", CompressionLevel.NoCompression).Open())
            entry.Write(payload);
        byte[] archive = buffer.ToArray();
        var files = new Dictionary<string, byte[]>
        {
            [firstName] = archive[..^100],
            [secondName] = archive[^100..]
        };
        if (scenario == "missing-companion") files.Add(companionName, "example description"u8.ToArray());
        var originals = Directory.CreateTempSubdirectory("SplitZipParity_");
        try
        {
            foreach (var (name, bytes) in files) File.WriteAllBytes(Path.Combine(originals.FullName, name), bytes);
            string[] targets = (scenario == "unrelated" ? new[] { firstName } : files.Keys.ToArray())
                .Select(name => Path.Combine(originals.FullName, name)).ToArray();
            string index = await Par2RepairServiceTests.CreateParityAsync(originals.FullName, targets);
            foreach (string parity in Directory.GetFiles(originals.FullName, "*.par2"))
                if (scenario != "insufficient" || parity == index)
                    files.Add(Path.GetFileName(parity), File.ReadAllBytes(parity));
        }
        finally { originals.Delete(recursive: true); }

        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(files);
        var queue = QueueManager.Instance;
        var package = fixture.Package;
        bool succeeded = scenario is "completion" or "reload" or "cancel";
        package.AutoPar2Repair = scenario != "disabled";
        package.DeleteArchiveAfterExtraction = !succeeded;
        var primary = package.Items.Single(item => item.FileName == firstName);
        var missing = package.Items.Single(item => item.FileName == (scenario == "missing-companion" ? companionName : secondName));
        foreach (var item in package.Items.Where(item => item != primary))
            await fixture.DownloadFileAsync(item);
        File.Delete(missing.SaveFilePath!);

        var repair = Par2RepairService.Instance;
        var previousCheckpoint = repair.RepairWorkspaceVerified;
        bool stagedMissingVolume = false;
        if (scenario == "cancel")
            repair.RepairWorkspaceVerified = workspace =>
            {
                stagedMissingVolume = File.ReadAllBytes(Path.Combine(workspace, secondName)).SequenceEqual(files[secondName]);
                ArchiveExtractionService.Instance.CancelPackageExtraction(package.Id);
            };
        try
        {
            if (scenario is "reload" or "manual-plan") fixture.AutoStartExtraction = false;
            await fixture.DownloadFileAsync(primary);
            if (scenario == "reload")
            {
                queue.StopQueue();
                using var storage = new DownloadPersistenceService(Path.Combine(package.SaveDirectory, "downloads.json"));
                storage.SaveDownloads([package], sync: true);
                var restored = Assert.Single(storage.LoadDownloads());
                Assert.True(restored.AreDownloadsCompleted);
                Assert.False(restored.IsFullyCompleted);
                queue.Packages.Remove(package);
                queue.Packages.Add(restored);
                package = restored;
                fixture.AutoStartExtraction = true;
                queue.StartQueue();
            }

            Task<bool> extraction;
            if (scenario == "manual-plan")
            {
                var extractor = ArchiveExtractionService.Instance;
                var plan = extractor.PrepareManualPackageExtraction(package);
                Assert.NotNull(plan);
                extraction = extractor.ExtractManualPackageAsync(package, plan, forceReextract: false);
            }
            else extraction = await fixture.NextExtractionAsync();
            if (scenario == "cancel")
            {
                Assert.False(await extraction.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(stagedMissingVolume);
                Assert.False(File.Exists(missing.SaveFilePath));
                Assert.Equal(fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
                Assert.False(package.IsFullyCompleted);
                Assert.DoesNotContain(package.Id, repair.GetActiveRepairs().Keys);
                repair.RepairWorkspaceVerified = previousCheckpoint;
                extraction = fixture.RetryExtractionAsync();
            }
            Assert.Equal(succeeded, await extraction.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(succeeded, package.IsExtracted);
            Assert.Equal(succeeded, package.IsFullyCompleted);
            Assert.Equal(succeeded, File.Exists(missing.SaveFilePath));
            Assert.Equal(succeeded ? payload : fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
            Assert.Null(package.PendingArchiveCleanup);
            foreach (var item in package.Items.Where(item => item.FileName != missing.FileName || succeeded))
                Assert.Equal(files[item.FileName], File.ReadAllBytes(item.SaveFilePath!));
            Assert.Equal(fixture.Unaffected, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "unaffected.bin")));
            Assert.Equal(fixture.Unaffected, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "unaffected.bin.1")));
            foreach (var parity in package.Items.Where(item => item.FileName.EndsWith(".par2", StringComparison.Ordinal)))
                Assert.Equal(parity.ExpectedChecksum, parity.CalculatedChecksum);
            if (scenario == "insufficient")
                Assert.Contains(package.NextTaskSteps, step => step.Key == "Par2" && step.State == NextTaskStepState.Failed);
            if (scenario == "unrelated")
                Assert.Contains(package.NextTaskSteps, step => step.Key == "Par2" && step.State == NextTaskStepState.Done);
            if (succeeded)
            {
                Assert.All(package.NextTaskSteps, step => Assert.Equal(NextTaskStepState.Done, step.State));
                Assert.Equal(payload, File.ReadAllBytes(Assert.Single(package.ExtractedFiles).Path));
            }
        }
        finally { repair.RepairWorkspaceVerified = previousCheckpoint; }
    }

    [Fact]
    public async Task QueueRestart_IgnoresLooseArchiveAddedAfterPlainFileCompleted()
    {
        byte[] payload = [2, 4, 6, 8];
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(
            new Dictionary<string, byte[]> { ["download.bin"] = payload });
        var package = fixture.Package;
        await fixture.DownloadFileAsync(Assert.Single(package.Items));
        Assert.True(package.IsFullyCompleted);
        Assert.Empty(package.NextTaskSteps);

        var queue = QueueManager.Instance;
        queue.StopQueue();
        using (var archive = ZipFile.Open(Path.Combine(package.SaveDirectory, "companion.zip"), ZipArchiveMode.Create))
        using (var output = archive.CreateEntry("companion.txt").Open())
            output.Write(payload);

        queue.StartQueue();
        Assert.False(fixture.HasPendingExtraction);
        Assert.False(package.IsExtracted);
        Assert.False(File.Exists(Path.Combine(package.SaveDirectory, "companion.txt")));
        Assert.Equal(1, fixture.NotificationCount);
    }

    [Theory]
    [InlineData("plain.txt", false)]
    [InlineData("missing.zip", true)]
    [InlineData("example.7z.002", true)]
    [InlineData("empty.zip", true)]
    public void Reload_LegacyPendingExtractionIsKeptOnlyForExpectedArchives(string fileName, bool expectsExtraction)
    {
        string directory = Directory.CreateTempSubdirectory("ExtractionReload_").FullName;
        try
        {
            using var storage = new DownloadPersistenceService(Path.Combine(directory, "downloads.json"));
            storage.SaveDownloadsFromDtos([new DownloadPackageDto
            {
                Id = Guid.NewGuid(), Name = "Example package", SaveDirectory = directory, IsCustomName = true,
                AutoExtractArchives = true, DeleteArchiveAfterExtraction = true, Status = DownloadStatus.Completed,
                NextTaskSteps = [new() { Key = "Extract" }, new() { Key = "Cleanup" }],
                Items = [new() { FileName = fileName, SaveFilePath = Path.Combine(directory, fileName),
                    IsEnabled = true, Status = DownloadStatus.Completed, TotalBytes = 4, DownloadedBytes = 4 }]
            }], sync: true);
            using (var zip = ZipFile.Open(Path.Combine(directory, "unrelated.zip"), ZipArchiveMode.Create))
            using (var output = zip.CreateEntry("unrelated.txt").Open())
                output.WriteByte(42);
            if (fileName.EndsWith(".002", StringComparison.Ordinal))
                File.WriteAllBytes(Path.Combine(directory, fileName), [1, 3, 5, 7]);
            if (fileName == "empty.zip")
                File.WriteAllBytes(Path.Combine(directory, fileName), []);

            var package = Assert.Single(storage.LoadDownloads());
            Assert.Equal(!expectsExtraction, package.IsFullyCompleted);
            Assert.Equal(!expectsExtraction, package.HasCompletedNotified);
            Assert.False(package.IsNewlyCompleted);
            Assert.False(package.IsExtracted);
            Assert.Equal(expectsExtraction, package.NextTaskSteps.Any(step => step.Key == "Extract" && step.State == NextTaskStepState.Pending));
            Assert.Equal(expectsExtraction, PostDownloadActionService.CheckHasActiveWork([package]));
            Assert.False(ArchiveExtractionService.Instance.CanExtractPackage(package));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("unrelated")]
    [InlineData("mixed-targets")]
    public async Task LocalDownload_UnrelatedPar2DoesNotBlockAnIntactArchive(string indexKind)
    {
        byte[] payload = [2, 3, 5, 7];
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = archive.CreateEntry("result.bin").Open())
            entry.Write(payload);
        byte[] archiveBytes = buffer.ToArray();
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(
            new Dictionary<string, byte[]> { ["example.zip"] = archiveBytes });
        var item = Assert.Single(fixture.Package.Items);
        string directory = fixture.Package.SaveDirectory;
        fixture.Package.Name = Path.GetFileName(directory);
        Assert.True(MainViewModel.IsDedicatedPackageDirectory(fixture.Package, directory));
        string foreign = Path.Combine(directory, "unrelated.par2");
        string unrelatedFile = Path.Combine(directory, "other.bin");
        byte[] other = Enumerable.Range(0, 80).Select(index => (byte)index).ToArray();
        File.WriteAllBytes(unrelatedFile, other);
        if (indexKind == "mixed-targets")
        {
            File.WriteAllBytes(item.SaveFilePath!, archiveBytes);
            File.Move(await Par2RepairServiceTests.CreateParityAsync(directory, item.SaveFilePath!, unrelatedFile), foreign);
            File.Delete(item.SaveFilePath!);
        }
        else if (indexKind == "unrelated")
            File.Move(await Par2RepairServiceTests.CreateParityAsync(directory, unrelatedFile), foreign);
        else
            File.WriteAllBytes(foreign, "unrelated text"u8.ToArray());
        var parity = Directory.GetFiles(directory, "*.par2").ToDictionary(path => path, File.ReadAllBytes);

        var service = Par2RepairService.Instance;
        var previous = service.ProcessStarted;
        int nativeStarts = 0;
        service.ProcessStarted = (_, _) => Interlocked.Increment(ref nativeStarts);
        try
        {
            await fixture.DownloadFileAsync(item);
            Assert.True(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            service.ProcessStarted = previous;
        }
        Assert.Equal(0, nativeStarts);
        Assert.True(fixture.Package.IsFullyCompleted);
        Assert.DoesNotContain(fixture.Package.NextTaskSteps, step => step.Key == "Par2");
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(directory, "result.bin")));
        Assert.Equal(archiveBytes, File.ReadAllBytes(item.SaveFilePath!));
        Assert.All(parity, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Assert.Equal(other, File.ReadAllBytes(unrelatedFile));
        Assert.Equal(1, fixture.NotificationCount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task LocalDownload_AssociatedPar2ControlsExtractionBesideAnUnrelatedIndex(bool listed, bool repairable)
    {
        await using var fixture = await PackagePipelineFixture.CreateAsync(repairable ? "repairable" : "unrepairable",
            createPackage: directory => new DownloadPackage
        {
            Name = Path.GetFileName(directory), AutoPar2Repair = true, AutoExtractArchives = true, IsCustomName = true
        });
        Assert.True(MainViewModel.IsDedicatedPackageDirectory(fixture.Package, fixture.Package.SaveDirectory));
        string foreign = Path.Combine(fixture.Package.SaveDirectory, "000-unrelated.par2");
        byte[] unrelated = "unrelated index"u8.ToArray();
        File.WriteAllBytes(foreign, unrelated);
        await fixture.DownloadRepairFilesAsync();
        if (!listed)
            foreach (var item in fixture.Package.Items.Where(item => item != fixture.Archive).ToArray())
                fixture.Package.Items.Remove(item);

        await fixture.DownloadArchiveAsync();

        bool repairedAutomatically = listed && repairable;
        Assert.Equal(repairedAutomatically, await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(repairedAutomatically ? fixture.OriginalArchive : fixture.ServedArchive,
            File.ReadAllBytes(fixture.Archive.SaveFilePath!));
        Assert.Equal(repairedAutomatically ? fixture.Payload : fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(unrelated, File.ReadAllBytes(foreign));
        Assert.Equal(!listed || repairable ? NextTaskStepState.Done : NextTaskStepState.Failed,
            Assert.Single(fixture.Package.NextTaskSteps, step => step.Key == "Par2").State);
        Assert.Equal(repairedAutomatically, fixture.Package.IsFullyCompleted);

        if (listed || !repairable) return;

        var viewModel = new MainViewModel();
        string archive = fixture.Archive.SaveFilePath!;
        var previousConfirmation = Reepax.Views.ConfirmDialog.ShowDialogOverrideForTesting;
        var parity = Directory.GetFiles(fixture.Package.SaveDirectory, "*.par2").ToDictionary(path => path, File.ReadAllBytes);
        bool approve = false;
        int prompts = 0;
        Reepax.Views.ConfirmDialog.ShowDialogOverrideForTesting = () =>
        {
            prompts++;
            Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(archive));
            Assert.False(File.Exists(archive + ".1"));
            return approve;
        };
        try
        {
            await viewModel.Par2RepairPackageCommand.ExecuteAsync(fixture.Package);
            Assert.Equal(1, prompts);
            Assert.Contains(Loc.Get("Status_Par2LooseRepairDeclined"), fixture.Package.StatusMessage);
            Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(archive));
            Assert.Equal(fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
            Assert.Equal(PackagePipelineFixture.Hash(fixture.ServedArchive), fixture.Archive.CalculatedChecksum);
            Assert.Empty(Directory.GetDirectories(fixture.Package.SaveDirectory, ".par2-work-*"));

            approve = true;
            await viewModel.Par2RepairPackageCommand.ExecuteAsync(fixture.Package);
            Assert.Equal(2, prompts);
            Assert.Equal(Loc.Get("Status_Par2Repaired"), viewModel.StatusSummary);
            Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(archive));
            Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(archive + ".1"));
            Assert.Null(fixture.Archive.CalculatedChecksum);
            Assert.True(await fixture.RetryExtractionAsync());
            Assert.Equal(fixture.Payload, File.ReadAllBytes(fixture.OutputPath));
            Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(archive + ".1"));
            Assert.All(parity, entry => Assert.Equal(entry.Value, File.ReadAllBytes(entry.Key)));
            fixture.AssertUnaffectedFiles();
        }
        finally { Reepax.Views.ConfirmDialog.ShowDialogOverrideForTesting = previousConfirmation; }
    }

    [Theory]
    [InlineData("loose", true)]
    [InlineData("index-only", true)]
    [InlineData("matching-alternative", true)]
    [InlineData("listed", true)]
    [InlineData("loose", false)]
    [InlineData("index-only", false)]
    [InlineData("matching-alternative", false)]
    public async Task LocalDownload_PreservesVerifiedArchiveWhenParityTargetsAnOlderVersion(string indexKind, bool hasExpectedChecksum)
    {
        const string fileName = "example.zip";
        byte[] oldPayload = [2, 3, 5, 7];
        byte[] newPayload = [11, 13, 17, 19];
        byte[] oldArchive = CreateArchive(oldPayload);
        byte[] newArchive = CreateArchive(newPayload);
        Assert.Equal(oldArchive.Length, newArchive.Length);
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(
            new Dictionary<string, byte[]> { [fileName] = newArchive });
        var item = Assert.Single(fixture.Package.Items);
        if (!hasExpectedChecksum) item.ExpectedChecksum = null;
        string directory = fixture.Package.SaveDirectory;
        fixture.Package.Name = Path.GetFileName(directory);
        Assert.True(MainViewModel.IsDedicatedPackageDirectory(fixture.Package, directory));

        File.WriteAllBytes(item.SaveFilePath!, oldArchive);
        string index = await Par2RepairServiceTests.CreateParityAsync(directory, item.SaveFilePath!);
        if (indexKind == "index-only")
            foreach (string volume in Directory.GetFiles(directory, "data.vol*.par2"))
                File.Delete(volume);
        File.WriteAllBytes(item.SaveFilePath!, newArchive);
        var service = Par2RepairService.Instance;
        Assert.Equal(indexKind == "index-only" ? Par2VerificationStatus.RepairNotPossible : Par2VerificationStatus.RepairPossible,
            (await service.VerifyAsync(index)).Status);
        if (indexKind == "matching-alternative")
        {
            string source = Directory.CreateDirectory(Path.Combine(directory, "source")).FullName;
            string copy = Path.Combine(source, fileName);
            File.WriteAllBytes(copy, newArchive);
            File.Move(await Par2RepairServiceTests.CreateParityAsync(source, copy), Path.Combine(directory, "matching.par2"));
        }
        File.Delete(item.SaveFilePath!);
        var parity = Directory.GetFiles(directory, "*.par2").ToDictionary(path => path, File.ReadAllBytes);
        if (indexKind == "listed")
            fixture.Package.Items.Add(new DownloadItem { PackageId = fixture.Package.Id, FileName = Path.GetFileName(index),
                SaveFilePath = index, IsEnabled = true, Status = DownloadStatus.Completed });

        var previousHook = service.ProcessStarted;
        var verifiedIndexes = new List<string>();
        int repairs = 0;
        service.ProcessStarted = (process, repair) =>
        {
            if (repair) repairs++;
            else verifiedIndexes.Add(Path.GetFileName(process.StartInfo.ArgumentList[^1]));
        };
        bool extracted;
        try
        {
            await fixture.DownloadFileAsync(item);
            extracted = await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { service.ProcessStarted = previousHook; }

        bool listed = indexKind == "listed";
        Assert.Equal(!listed, extracted);
        Assert.Equal(!listed, fixture.Package.IsFullyCompleted);
        Assert.Equal(listed ? 1 : 0, repairs);
        if (indexKind == "matching-alternative")
            Assert.Equal(new[] { "data.par2", "matching.par2" }, verifiedIndexes);
        else
            Assert.Equal("data.par2", Assert.Single(verifiedIndexes));
        Assert.Equal(newArchive, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(listed ? fixture.PreviousOutput : newPayload, File.ReadAllBytes(fixture.OutputPath));
        if (listed)
        {
            Assert.Contains(Loc.Get("Status_Par2RepairChecksumMismatch"), fixture.Package.StatusMessage);
            Assert.Null(item.CalculatedChecksum);
        }
        else
            Assert.Equal(PackagePipelineFixture.Hash(newArchive), item.CalculatedChecksum);
        Assert.All(parity, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        fixture.AssertUnaffectedFiles(item);
        Assert.Equal(listed ? 0 : 1, fixture.NotificationCount);
        Assert.Empty(Directory.GetDirectories(directory, ".par2-work-*"));

        if (indexKind == "loose" && hasExpectedChecksum)
        {
            var viewModel = new MainViewModel();
            await viewModel.Par2RepairPackageCommand.ExecuteAsync(fixture.Package);
            Assert.Equal(Loc.Get("Status_Par2StaleSetSkipped"), viewModel.StatusSummary);
            Assert.Equal(newArchive, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Equal(newPayload, File.ReadAllBytes(fixture.OutputPath));
        }

        static byte[] CreateArchive(byte[] payload)
        {
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("payload.bin", CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);
                using var output = entry.Open();
                output.Write(payload);
            }
            return buffer.ToArray();
        }
    }

    [Theory]
    [InlineData("existing", "intact")]
    [InlineData("existing", "repairable")]
    [InlineData("imported", "intact")]
    [InlineData("imported", "repairable")]
    [InlineData("new", "intact")]
    [InlineData("new", "repairable")]
    public async Task LocalDownload_UsesPackagePar2OptionWhenGlobalDefaultIsDisabled(string origin, string scenario)
    {
        var settings = SettingsService.Instance.Settings;
        await using var fixture = await PackagePipelineFixture.CreateAsync(scenario, createPackage: directory =>
        {
            if (origin == "existing")
            {
                var existing = PackageGrouper.CreatePackage("Example package", [], directory, autoExtractArchives: true);
                settings.AutoPar2Repair = false;
                return existing;
            }

            settings.AutoPar2Repair = false;
            if (origin == "new")
                return PackageGrouper.CreatePackage("Example package", [], directory, autoExtractArchives: true);

            string exported = PackageExportImportService.ExportToJson(new DownloadPackage
            {
                Name = "Example package", AutoExtractArchives = true, AutoPar2Repair = true
            });
            return PackageExportImportService.ImportFromJson(exported);
        });

        bool repairEnabled = origin != "new";
        bool shouldExtract = repairEnabled || scenario == "intact";
        Assert.False(settings.AutoPar2Repair);
        Assert.Equal(repairEnabled, fixture.Package.AutoPar2Repair);
        await fixture.DownloadRepairFilesAsync();
        await fixture.DownloadArchiveAsync();
        Assert.Equal(shouldExtract, await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(30)));
        if (repairEnabled)
            Assert.Equal(NextTaskStepState.Done, Assert.Single(fixture.Package.NextTaskSteps, step => step.Key == "Par2").State);
        else
            Assert.DoesNotContain(fixture.Package.NextTaskSteps, step => step.Key == "Par2");

        Assert.Equal(repairEnabled ? fixture.OriginalArchive : fixture.ServedArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
        Assert.Equal(shouldExtract ? fixture.Payload : fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(shouldExtract, fixture.Package.IsFullyCompleted);
        Assert.Equal(shouldExtract, fixture.Package.HasCompletedNotified);
        if (shouldExtract)
        {
            await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(fixture.Package.NextTaskSteps, step => Assert.Equal(NextTaskStepState.Done, step.State));
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(fixture.Package));
            QueueManager.Instance.NotifyPackageCompletionIfEligible(fixture.Package);
        }
        fixture.EvaluateCompletion();
        Assert.Equal(shouldExtract ? 1 : 0, fixture.NotificationCount);
        Assert.Equal(shouldExtract ? 1 : 0, fixture.CountdownCount);
        Assert.False(PostDownloadActionService.Instance.IsCountdownActive);
        Assert.Empty(fixture.EarlyCompletion);
        Assert.Equal(1, fixture.Source.Requests["archive.zip"]);
        fixture.AssertUnaffectedFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviouslySkippedPar2_RemainsPendingAfterReloadUntilExplicitReextraction(bool history)
    {
        await using var fixture = await PackagePipelineFixture.CreateAsync("intact");
        SettingsService.Instance.Settings.AutoPar2Repair = false;
        fixture.AutoStartExtraction = false;
        await fixture.DownloadRepairFilesAsync();
        await fixture.DownloadArchiveAsync();

        // Recreate the state saved by the old extraction path.
        File.WriteAllBytes(fixture.OutputPath, fixture.Payload);
        fixture.Package.SetNextTaskDone("Extract");
        fixture.Package.StatusMessage = Loc.Get("Status_CompletedAndExtracted");
        Assert.Equal(NextTaskStepState.Pending, Assert.Single(fixture.Package.NextTaskSteps, step => step.Key == "Par2").State);
        using var storage = new DownloadPersistenceService(Path.Combine(fixture.Package.SaveDirectory, "downloads.json"));
        if (history) storage.SaveHistory([fixture.Package], sync: true);
        else storage.SaveDownloads([fixture.Package], sync: true);
        File.WriteAllBytes(fixture.OutputPath, fixture.PreviousOutput);
        var restored = Assert.Single(history ? storage.LoadHistory() : storage.LoadDownloads());

        Assert.True(restored.IsExtracted);
        Assert.True(restored.AutoPar2Repair);
        Assert.False(restored.IsFullyCompleted);
        Assert.Equal(NextTaskStepState.Pending, Assert.Single(restored.NextTaskSteps, step => step.Key == "Par2").State);
        Assert.Equal(NextTaskStepState.Done, Assert.Single(restored.NextTaskSteps, step => step.Key == "Extract").State);
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(restored));
        Assert.Equal(fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
        Assert.False(restored.IsFullyCompleted);
        Assert.Equal(0, fixture.CountdownCount);

        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(restored, force: true, forceReextract: true));
        Assert.True(restored.IsFullyCompleted);
        Assert.All(restored.NextTaskSteps, step => Assert.Equal(NextTaskStepState.Done, step.State));
        Assert.Equal(fixture.Payload, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
        fixture.AssertUnaffectedFiles();
    }

    [Fact]
    public async Task LocalDownload_FailedPublicationBlocksCompletionUntilSuccessfulRetry()
    {
        await using var fixture = await PackagePipelineFixture.CreateAsync("intact");
        fixture.Package.AutoPar2Repair = false;
        fixture.Package.EnsureNextTaskSteps();
        await fixture.DownloadRepairFilesAsync();
        using (var lockedTarget = new FileStream(fixture.OutputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await fixture.DownloadArchiveAsync();
            Assert.False(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(30)));
            fixture.EvaluateCompletion();
            Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
            Assert.Equal(PackagePipelineFixture.Hash(fixture.OriginalArchive), fixture.Archive.CalculatedChecksum);
            Assert.Equal(DownloadStatus.Completed, fixture.Package.Status);
            Assert.Contains(fixture.Package.NextTaskSteps, step => step.Key == "Extract" && step.State == NextTaskStepState.Failed);
            Assert.False(fixture.Package.IsFullyCompleted);
            Assert.False(fixture.Package.HasCompletedNotified);
            Assert.Equal(fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
            Assert.Equal(0, fixture.NotificationCount);
            Assert.Equal(0, fixture.CountdownCount);
            Assert.Equal(PostDownloadAction.Sleep, PostDownloadActionService.Instance.CurrentAction);
            fixture.AssertUnaffectedFiles();
        }

        Assert.True(await fixture.RetryExtractionAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(fixture.Payload, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
        Assert.True(fixture.Package.IsFullyCompleted);
        Assert.All(fixture.Package.NextTaskSteps, step => Assert.Equal(NextTaskStepState.Done, step.State));
        Assert.Equal(1, fixture.NotificationCount);
        Assert.Equal(1, fixture.CountdownCount);
        Assert.Empty(fixture.EarlyCompletion);
        Assert.Equal(1, fixture.Source.Requests["archive.zip"]);
        fixture.AssertUnaffectedFiles();
        Assert.Empty(Directory.GetDirectories(fixture.Package.SaveDirectory, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("repairable")]
    [InlineData("unrepairable")]
    [InlineData("checksum-rejected")]
    public async Task LocalDownload_ValidatesRepairsAndPublishesOnlySuccessfulPackages(string scenario)
    {
        await using var fixture = await PackagePipelineFixture.CreateAsync(scenario);
        await fixture.DownloadRepairFilesAsync();
        await fixture.DownloadArchiveAsync();

        if (scenario == "checksum-rejected")
        {
            Assert.Equal(DownloadStatus.Failed, fixture.Archive.Status);
            Assert.False(File.Exists(fixture.Archive.SaveFilePath));
            Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath + ".part"));
            Assert.False(fixture.HasPendingExtraction);
            Assert.DoesNotContain(fixture.Package.NextTaskSteps, step => step.State == NextTaskStepState.Done);
        }
        else
        {
            Task<bool> extraction = await fixture.NextExtractionAsync();
            bool extracted = await extraction.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(scenario != "unrepairable", extracted);
            if (scenario == "unrepairable")
            {
                Assert.Equal(fixture.ServedArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
                Assert.Contains(fixture.Package.NextTaskSteps, step => step.Key == "Par2" && step.State == NextTaskStepState.Failed);
                string parity = Path.Combine(fixture.Package.SaveDirectory, "archive.par2");
                var verification = await Par2RepairService.Instance.VerifyAsync(parity);
                Assert.Equal(Par2VerificationStatus.RepairNotPossible, verification.Status);
                Assert.True(verification.NeededRecoveryBlocks > 0);
            }
            else
            {
                await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
                Assert.Equal(fixture.Payload, File.ReadAllBytes(fixture.OutputPath));
                Assert.True(fixture.Package.IsFullyCompleted);
                Assert.True(fixture.Package.IsExtracted);
                Assert.All(fixture.Package.NextTaskSteps, step => Assert.Equal(NextTaskStepState.Done, step.State));
                Assert.Equal(1, fixture.NotificationCount);
                Assert.Equal(1, fixture.CountdownCount);
                Assert.Empty(fixture.EarlyCompletion);
                Assert.True(string.IsNullOrEmpty(fixture.Archive.CalculatedChecksum) ||
                    fixture.Archive.CalculatedChecksum == PackagePipelineFixture.Hash(fixture.OriginalArchive),
                    "A repaired file must not retain a fingerprint of discarded bytes.");
            }
        }

        bool completed = scenario is not ("unrepairable" or "checksum-rejected");
        Assert.Equal(completed, fixture.Package.PackageStatus == DownloadStatus.Completed);
        Assert.Equal(completed, MainViewModel.MatchesStatusFilter(fixture.Package, DownloadStatusFilter.Completed));
        if (!completed)
        {
            fixture.EvaluateCompletion();
            Assert.False(fixture.Package.IsFullyCompleted);
            Assert.False(fixture.Package.HasCompletedNotified);
            Assert.False(fixture.Package.IsExtracted);
            Assert.Equal(fixture.PreviousOutput, File.ReadAllBytes(fixture.OutputPath));
            Assert.Equal(0, fixture.NotificationCount);
            Assert.Equal(0, fixture.CountdownCount);
            Assert.Empty(fixture.EarlyCompletion);
        }
        Assert.Equal(1, fixture.Source.Requests["archive.zip"]);
        fixture.AssertUnaffectedFiles();
        Assert.Empty(Directory.GetDirectories(fixture.Package.SaveDirectory, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalDownload_WaitsForPasswordAndAutomaticallyContinuesAfterItIsSaved(bool saveBeforeAttemptFinishes)
    {
        await using var fixture = await PackagePipelineFixture.CreateAsync("password", encrypted: true);
        SettingsService.Instance.ReplaceArchivePasswords(["Incorrect example key"]);
        bool observedWait = false;
        void ObserveWait(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName != nameof(DownloadPackage.RequiresArchivePassword) || !fixture.Package.RequiresArchivePassword) return;
            observedWait = !fixture.Package.IsFullyCompleted && !fixture.Package.HasCompletedNotified &&
                fixture.CountdownCount == 0 && fixture.PreviousOutput.SequenceEqual(File.ReadAllBytes(fixture.OutputPath));
            if (saveBeforeAttemptFinishes)
                SettingsService.Instance.RememberArchivePassword(PackagePipelineFixture.Password);
        }
        fixture.Package.PropertyChanged += ObserveWait;
        await fixture.DownloadRepairFilesAsync();
        await fixture.DownloadArchiveAsync();
        Assert.False(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(30)));
        fixture.Package.PropertyChanged -= ObserveWait;
        Assert.True(observedWait);
        Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));

        if (!saveBeforeAttemptFinishes)
        {
            Assert.True(fixture.Package.RequiresArchivePassword);
            Assert.Equal(0, fixture.CountdownCount);
            SettingsService.Instance.RememberArchivePassword(PackagePipelineFixture.Password);
        }
        Assert.True(await (await fixture.NextExtractionAsync()).WaitAsync(TimeSpan.FromSeconds(30)));
        await fixture.CountdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(fixture.Package.RequiresArchivePassword);
        Assert.True(fixture.Package.IsFullyCompleted);
        Assert.Equal(fixture.Payload, File.ReadAllBytes(fixture.OutputPath));
        Assert.Equal(fixture.OriginalArchive, File.ReadAllBytes(fixture.Archive.SaveFilePath!));
        Assert.Equal(1, fixture.Source.Requests["archive.zip"]);
        Assert.Equal(1, fixture.NotificationCount);
        Assert.Equal(1, fixture.CountdownCount);
        Assert.Empty(fixture.EarlyCompletion);
        fixture.AssertUnaffectedFiles();
        var saved = SettingsService.Instance.GetArchivePasswordEntries();
        Assert.Equal(1, saved.Single(entry => entry.Password == "Incorrect example key").UsageCount);
        Assert.Equal(0, saved.Single(entry => entry.Password == "Incorrect example key").SuccessCount);
        Assert.Equal(1, saved.Single(entry => entry.Password == PackagePipelineFixture.Password).SuccessCount);
    }
}
