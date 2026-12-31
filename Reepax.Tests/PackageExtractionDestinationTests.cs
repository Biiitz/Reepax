using System.IO;
using System.IO.Compression;
using System.Windows.Threading;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public sealed class PackageExtractionDestinationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Reepax_ExtractionDestinations_");
    private readonly List<DownloadPackage> _registered = [];
    private readonly bool _deleteArchives = SettingsService.Instance.Settings.DeleteArchiveAfterExtraction;
    private readonly bool _recycleArchives = SettingsService.Instance.Settings.MoveArchiveToRecycleBin;

    public PackageExtractionDestinationTests()
    {
        SettingsService.Instance.Settings.DeleteArchiveAfterExtraction = false;
        SettingsService.Instance.Settings.MoveArchiveToRecycleBin = false;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleArchive_PublishesOnceOffDispatcherAndPreservesBytes(bool lowResource)
    {
        byte[] bytes = new byte[1024 * 1024];
        new Random(42).NextBytes(bytes);
        var package = CreateArchivePackage("sample.zip", "payload.bin", bytes, includeExtraFile: false);
        package.LowResourceExtraction = lowResource;
        var destination = Path.Combine(_root.FullName, "payload.bin");
        File.WriteAllBytes(destination, [1, 2]);
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var moves = new List<(string Path, bool OnDispatcher)>();
        var previous = ExtractionRecoveryJournal.PublicationCheckpoint;
        try
        {
            ExtractionRecoveryJournal.PublicationCheckpoint = (path, phase) =>
            {
                if (phase == ExtractionPublicationBoundary.ReplacementMoved)
                    moves.Add((path, dispatcher.CheckAccess()));
            };
            var extraction = await dispatcher.InvokeAsync(() => ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package)).Task;
            Assert.True(await extraction);
            Assert.Equal(bytes, File.ReadAllBytes(destination));
            Assert.Equal(destination, Assert.Single(package.ExtractedFiles).Path);
            Assert.DoesNotContain(moves, move => move.OnDispatcher);
            Assert.Equal(destination, Assert.Single(moves).Path);
            Assert.Empty(_root.GetDirectories(".archive-work-*"));
        }
        finally
        {
            ExtractionRecoveryJournal.PublicationCheckpoint = previous;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleArchives_IndependentTargetsPublishEachFileOnce(bool lowResource)
    {
        var package = CreateArchivePackage("first.update.zip", "first.bin", [1, 2]);
        AddArchive(package, "second.zip", "extra.txt", [3, 4], includeExtraFile: false);
        package.LowResourceExtraction = lowResource;
        string first = Path.Combine(_root.FullName, "first.update");
        string second = Path.Combine(_root.FullName, "second");
        var moves = new List<string>();
        var previous = ExtractionRecoveryJournal.PublicationCheckpoint;
        try
        {
            ExtractionRecoveryJournal.PublicationCheckpoint = (path, phase) =>
            {
                if (phase == ExtractionPublicationBoundary.ReplacementMoved) moves.Add(path);
            };
            Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        }
        finally { ExtractionRecoveryJournal.PublicationCheckpoint = previous; }

        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(first, "first.bin")));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(first, "extra.txt")));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(second, "extra.txt")));
        Assert.Equal(3, package.ExtractedFiles.Count());
        Assert.Empty(_root.GetDirectories(".archive-work-*", SearchOption.AllDirectories));
        Assert.Equal(package.ExtractedFiles.Select(file => file.Path).Order(), moves.Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleArchives_SharedDestinationPreservesMergeOrder(bool lowResource)
    {
        var package = CreateArchivePackage("first.zip", "first.bin", [1, 2]);
        AddArchive(package, "second.zip", "extra.txt", [3, 4], includeExtraFile: false);
        package.LowResourceExtraction = lowResource;
        Assert.True(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(_root.FullName, "first.bin")));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(_root.FullName, "extra.txt")));
        Assert.Equal(2, package.ExtractedFiles.Count());
        Assert.Empty(_root.GetDirectories(".archive-work-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void MultipleArchives_NestedTargetCannotDiscardParentOutputOnRetry()
    {
        string child = Path.Combine(_root.FullName, "nested");
        using var batch = new PackageExtractionWorkspace([child, _root.FullName]);
        string staged = Path.Combine(batch.GetStagingDirectory(_root.FullName), "first.bin");
        File.WriteAllBytes(staged, [1, 2]);
        Assert.Throws<InvalidOperationException>(() => batch.DiscardFailedAttempt(batch.GetWorkspace(child)));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(staged));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualPackageExtraction_MultipleArchivesRequireCleanupConfirmation(bool recycle)
    {
        using var recycleBin = new ArchiveRecycleTestScope();
        var package = CreateArchivePackage("first.zip", "first.bin", [1, 2], includeExtraFile: false);
        AddArchive(package, "second.zip", "second.bin", [3, 4], includeExtraFile: false);
        package.AutoExtractArchives = false;
        package.DeleteArchiveAfterExtraction = !recycle;
        package.MoveArchiveToRecycleBin = recycle;
        var archives = package.Items.ToDictionary(item => item.SaveFilePath!, item => File.ReadAllBytes(item.SaveFilePath!));
        string firstOutput = Path.Combine(_root.FullName, "first.bin");
        string secondOutput = Path.Combine(_root.FullName, "second.bin");
        byte[] existing = [9, 8, 7];
        File.WriteAllBytes(firstOutput, existing);
        File.WriteAllBytes(secondOutput, existing);
        var previousOverride = ConfirmDialog.ShowDialogOverrideForTesting;
        int confirmations = 0;
        bool confirmed = false;
        ConfirmDialog.ShowDialogOverrideForTesting = () => { confirmations++; return confirmed; };
        try
        {
            var vm = new MainViewModel();
            await vm.ExtractPackageAsync(package);
            Assert.All(archives, archive => Assert.True(File.Exists(archive.Key), "An archive was removed without confirmation."));
            Assert.All(archives, archive => Assert.Equal(archive.Value, File.ReadAllBytes(archive.Key)));
            Assert.Equal(existing, File.ReadAllBytes(firstOutput));
            Assert.Equal(existing, File.ReadAllBytes(secondOutput));
            Assert.Equal(1, confirmations);
            Assert.False(package.IsExtracted);
            Assert.Empty(package.ExtractedFiles);
            Assert.Null(package.PendingArchiveCleanup);
            Assert.Empty(recycleBin.RecycledPaths);

            confirmed = true;
            await vm.ExtractPackageAsync(package);
            Assert.Equal(2, confirmations);
            Assert.True(package.IsExtracted);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(firstOutput));
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(secondOutput));
            Assert.All(archives.Keys, path => Assert.False(File.Exists(path)));
            Assert.Equal(recycle ? 2 : 0, recycleBin.RecycledPaths.Count);
            if (recycle)
            {
                var recycledContents = recycleBin.RecycledPaths.Select(File.ReadAllBytes).ToArray();
                Assert.All(archives.Values, expected => Assert.Contains(recycledContents, bytes => bytes.SequenceEqual(expected)));
            }
        }
        finally { ConfirmDialog.ShowDialogOverrideForTesting = previousOverride; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualPackageExtraction_ChangedScopeCannotReuseConfirmation(bool addArchive)
    {
        using var recycleBin = new ArchiveRecycleTestScope();
        var package = CreateArchivePackage("first.zip", "first.bin", [1], includeExtraFile: false);
        AddArchive(package, "second.zip", "second.bin", [2], includeExtraFile: false);
        package.AutoExtractArchives = false;
        package.MoveArchiveToRecycleBin = true;
        var previousOverride = ConfirmDialog.ShowDialogOverrideForTesting;
        int confirmations = 0;
        ConfirmDialog.ShowDialogOverrideForTesting = () =>
        {
            confirmations++;
            if (addArchive)
                AddArchive(package, "third.zip", "third.bin", [3], includeExtraFile: false);
            else
                package.DeleteArchiveAfterExtraction = true;
            return true;
        };
        try
        {
            await new MainViewModel().ExtractPackageAsync(package);
            Assert.Equal(1, confirmations);
            Assert.Equal(Loc.Get("Status_ExtractionPlanChanged"), package.StatusMessage);
            Assert.All(package.Items, item => Assert.True(File.Exists(item.SaveFilePath)));
            Assert.Empty(Directory.GetFiles(_root.FullName, "*.bin"));
            Assert.Empty(recycleBin.RecycledPaths);
            Assert.False(package.IsExtracted);
            Assert.Null(package.PendingArchiveCleanup);
        }
        finally { ConfirmDialog.ShowDialogOverrideForTesting = previousOverride; }
    }

    [Fact]
    public async Task DownloadHandleGracePeriod_OnlyWaitsForLockedVolumesAndHonorsCancellation()
    {
        string first = Path.Combine(_root.FullName, "sample.001");
        string second = Path.Combine(_root.FullName, "sample.002");
        string missing = Path.Combine(_root.FullName, "sample.003");
        File.WriteAllBytes(first, [1]);
        File.WriteAllBytes(second, [2]);
        PackageArchiveSource[] sources = [new(first, [first, second, missing])];
        using var cancel = new CancellationTokenSource();
        Task Check() => ArchiveExtractionService.WaitForDownloadHandlesAsync(sources, new HashSet<string> { missing }, cancel.Token);

        Assert.True(Check().IsCompletedSuccessfully);
        using var writer = File.Open(second, FileMode.Open, FileAccess.Write, FileShare.Read);
        var waiting = Check();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        writer.Dispose();
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(second));
    }

    [Fact]
    public async Task ManualPackageExtraction_RejectsCleanupEnabledAfterStarting()
    {
        var package = CreateArchivePackage("first.zip", "first.bin", [1], includeExtraFile: false);
        AddArchive(package, "second.zip", "second.bin", [2], includeExtraFile: false);
        package.AutoExtractArchives = false;
        package.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(DownloadPackage.ExtractionDirectory))
                package.DeleteArchiveAfterExtraction = true;
        };

        await new MainViewModel().ExtractPackageAsync(package);

        Assert.Equal(Loc.Get("Status_ExtractionPlanChanged"), package.StatusMessage);
        Assert.All(package.Items, item => Assert.True(File.Exists(item.SaveFilePath)));
        Assert.Empty(Directory.GetFiles(_root.FullName, "*.bin"));
        Assert.False(package.IsExtracted);
        Assert.Null(package.PendingArchiveCleanup);
    }

    [Theory]
    [InlineData("", "", false)]
    [InlineData("nested", ".part", false)]
    [InlineData("nested", ".part.segments", true)]
    public async Task ExtractionConflict_PreservesAnotherPackagesDownload(string subdirectory, string suffix, bool registerDuringExtraction)
    {
        string directory = Path.Combine(_root.FullName, subdirectory);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, "payload.bin");
        string protectedFile = destination + suffix;
        byte[] original = [5, 4, 3, 2, 1];
        File.WriteAllBytes(protectedFile, original);
        var download = new DownloadItem
        {
            FileName = "payload.bin", SaveFilePath = destination,
            Status = suffix.Length == 0 ? DownloadStatus.Completed : DownloadStatus.Paused,
            DownloadedBytes = original.Length
        };
        var other = new DownloadPackage { Name = "Download package", SaveDirectory = directory };
        other.Items.Add(download);

        string entry = Path.GetRelativePath(_root.FullName, protectedFile).Replace('\\', '/');
        var package = CreateArchivePackage("sample.zip", entry, [9, 8, 7]);
        package.DeleteArchiveAfterExtraction = true;
        if (registerDuringExtraction)
        {
            package.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName != nameof(DownloadPackage.ExtractionDirectory)) return;
                Assert.True(PackagePathOperationGate.Instance.TryEnter(out var lease));
                using (lease) Register(other);
            };
        }
        else Register(other);

        string archive = package.Items[0].SaveFilePath!;
        byte[] archiveBytes = File.ReadAllBytes(archive);
        var originalStatus = download.Status;
        bool success = await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package);

        Assert.Contains(other, QueueManager.Instance.Packages);
        Assert.Equal(original, File.ReadAllBytes(protectedFile));
        Assert.Equal(originalStatus, download.Status);
        Assert.Equal(original.Length, download.DownloadedBytes);
        Assert.Equal(archiveBytes, File.ReadAllBytes(archive));
        Assert.False(success);
        Assert.False(package.IsExtracted);
        Assert.Empty(package.ExtractedFiles);
        Assert.Null(package.PendingArchiveCleanup);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "extra.txt")));
        Assert.Equal(Loc.Format("Status_ExtractionFailed", Loc.Get("Extraction_TargetReserved")), package.StatusMessage);
        Assert.Empty(Directory.GetDirectories(_root.FullName, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AppendDuringExtraction_WaitsForTheAddedArchiveAfterCleanup()
    {
        var package = CreateArchivePackage("first.zip", "first.bin", [1, 2], includeExtraFile: false);
        package.DeleteArchiveAfterExtraction = true;
        var pending = new DownloadItem { FileName = "second.zip", Status = DownloadStatus.Paused,
            SaveFilePath = Path.Combine(_root.FullName, "second.zip") };
        package.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(DownloadPackage.ExtractionDirectory) && package.Items.Count == 1)
                package.AppendLinks([pending]);
        };
        var service = ArchiveExtractionService.Instance;
        Assert.True(await service.CheckAndExtractPackageAsync(package));
        Assert.Equal(2, package.Items.Count);
        Assert.False(File.Exists(package.Items[0].SaveFilePath));
        Assert.False(package.HasCompletedNotified);
        Assert.False(package.IsExtracted);
        using (var zip = ZipFile.Open(pending.SaveFilePath!, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("second.bin").Open()) entry.Write([3, 4]);
        pending.Status = DownloadStatus.Completed;
        Assert.True(await service.CheckAndExtractPackageAsync(package));
        Assert.True(package.IsFullyCompleted);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(_root.FullName, "first.bin")));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(_root.FullName, "second.bin")));
    }

    [Fact]
    public async Task Extraction_SelectionChangePreventsPublicationAndCleanup()
    {
        var package = CreateArchivePackage("sample.zip", "payload.bin", [9, 8, 7]);
        package.DeleteArchiveAfterExtraction = true;
        string archive = package.Items[0].SaveFilePath!;
        byte[] archiveBytes = File.ReadAllBytes(archive);
        string output = Path.Combine(_root.FullName, "payload.bin");
        byte[] previous = [2, 4, 6];
        File.WriteAllBytes(output, previous);
        package.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(DownloadPackage.ExtractionDirectory))
                package.Items[0].IsEnabled = false;
        };

        Assert.False(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        Assert.False(package.IsExtracted);
        Assert.False(package.Items[0].IsEnabled);
        Assert.Equal(previous, File.ReadAllBytes(output));
        Assert.Equal(archiveBytes, File.ReadAllBytes(archive));
        Assert.Empty(package.ExtractedFiles);
        Assert.Null(package.PendingArchiveCleanup);
        Assert.Empty(Directory.GetDirectories(_root.FullName, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("", false, false, "absolute")]
    [InlineData(".part", true, false, "absolute")]
    [InlineData(".part.segments", false, true, "absolute")]
    [InlineData("", true, true, "fallback")]
    [InlineData(".part.segments", true, false, "legacy")]
    [InlineData(".part", false, false, "relative")]
    public async Task ExtractionConflict_PreservesOwnDownloadTargets(string suffix, bool manual, bool addedLate, string pathKind)
    {
        const string fileName = "payload.bin";
        string target = Path.Combine(_root.FullName, fileName);
        string protectedPath = target + suffix;
        byte[] original = [1, 2, 3, 4, 5];
        byte[] archiveEntry = [9, 8, 7];
        bool hasOriginal = pathKind != "fallback";
        if (hasOriginal) File.WriteAllBytes(protectedPath, original);
        var download = new DownloadItem
        {
            FileName = fileName,
            SaveFilePath = pathKind switch
            {
                "fallback" => null,
                "legacy" => target + ".part",
                "relative" => fileName,
                _ => target
            },
            Status = suffix.Length == 0 && hasOriginal ? DownloadStatus.Completed : DownloadStatus.Paused,
            IsEnabled = addedLate,
            DownloadedBytes = hasOriginal ? original.Length : 0,
            TotalBytes = suffix.Length == 0 ? original.Length : 10
        };
        var package = CreateArchivePackage("sample.zip", fileName + suffix, archiveEntry);
        package.AutoExtractArchives = !manual;
        package.DeleteArchiveAfterExtraction = manual;
        var source = Assert.Single(package.Items);
        string archive = source.SaveFilePath!;
        byte[] archiveBytes = File.ReadAllBytes(archive);
        string extra = Path.Combine(_root.FullName, "extra.txt");
        byte[] previousOutput = [5, 6];
        File.WriteAllBytes(extra, previousOutput);
        if (addedLate)
        {
            package.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName != nameof(DownloadPackage.ExtractionDirectory)) return;
                Assert.True(PackagePathOperationGate.Instance.TryEnter(out var lease));
                using (lease) package.Items.Add(download);
            };
        }
        else package.Items.Add(download);

        var status = download.Status;
        string? savedPath = download.SaveFilePath;
        var extractor = ArchiveExtractionService.Instance;
        bool success = await extractor.CheckAndExtractPackageAsync(package, force: manual);

        if (hasOriginal) Assert.Equal(original, File.ReadAllBytes(protectedPath));
        else Assert.False(Path.Exists(protectedPath));
        Assert.False(success);
        Assert.Equal(previousOutput, File.ReadAllBytes(extra));
        Assert.Equal(archiveBytes, File.ReadAllBytes(archive));
        Assert.Contains(download, package.Items);
        Assert.Equal(savedPath, download.SaveFilePath);
        Assert.Equal(status, download.Status);
        Assert.Equal(addedLate, download.IsEnabled);
        Assert.Equal(hasOriginal ? original.Length : 0, download.DownloadedBytes);
        Assert.False(package.IsExtracted);
        Assert.Empty(package.ExtractedFiles);
        Assert.Null(package.PendingArchiveCleanup);
        Assert.Equal(NextTaskStepState.Failed, Assert.Single(package.NextTaskSteps, step => step.Key == "Extract").State);
        Assert.Equal(Loc.Format("Status_ExtractionFailed", Loc.Get("Extraction_TargetReserved")), package.StatusMessage);
        Assert.Empty(Directory.GetDirectories(_root.FullName, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Extraction_ReextractsOwnArchiveSidecarOutput()
    {
        const string entry = "sample.zip.part";
        byte[] expected = [1, 2, 3];
        var package = CreateArchivePackage("sample.zip", entry, expected);
        var extractor = ArchiveExtractionService.Instance;
        string path = Path.Combine(_root.FullName, entry);

        Assert.True(await extractor.CheckAndExtractPackageAsync(package));
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Contains(package.ExtractedFiles, file => file.Path == path);

        File.WriteAllBytes(path, [9, 8]);
        Assert.True(await extractor.CheckAndExtractPackageAsync(package, force: true, forceReextract: true));
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Contains(package.ExtractedFiles, file => file.Path == path);
    }

    [Fact]
    public async Task ExtractionConflict_PreservesAnotherPackagesOutputAndAllowsItsOwnReextraction()
    {
        byte[] original = [5, 4, 3, 2, 1];
        var owner = CreateArchivePackage("owner.zip", "payload.bin", original);
        var extractor = ArchiveExtractionService.Instance;
        Assert.True(await extractor.CheckAndExtractPackageAsync(owner));
        var ownedFiles = owner.ExtractedFiles;
        string output = Path.Combine(_root.FullName, "payload.bin");
        Assert.Contains(ownedFiles, file => file.Path == output);

        var other = CreateArchivePackage("other.zip", "PAYLOAD.BIN", [9, 8, 7], includeExtraFile: false);
        bool success = await extractor.CheckAndExtractPackageAsync(other, force: true);
        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.False(success);
        Assert.False(other.IsExtracted);
        Assert.Empty(other.ExtractedFiles);
        Assert.Same(ownedFiles, owner.ExtractedFiles);

        File.WriteAllBytes(output, [1, 1]);
        Assert.True(await extractor.CheckAndExtractPackageAsync(owner, force: true, forceReextract: true));
        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.True(owner.IsExtracted);
        Assert.Empty(Directory.GetDirectories(_root.FullName, ".archive-work-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("reserved.bin", "reserved.bin")]
    [InlineData("reserved.bin", "reserved.bin/content.txt")]
    [InlineData("reserved.bin/content.txt", "reserved.bin")]
    public async Task ExtractionConflict_LeavesUnusedDownloadReservationAvailable(string downloadPath, string entryName)
    {
        string reservedFile = Path.Combine(_root.FullName, downloadPath);
        var other = new DownloadPackage
        {
            Name = "Queued package", SaveDirectory = Path.GetDirectoryName(reservedFile)!
        };
        other.Items.Add(new DownloadItem { FileName = Path.GetFileName(reservedFile), Status = DownloadStatus.Queued });
        Register(other);

        var package = CreateArchivePackage("sample.zip", entryName, [1, 2, 3]);
        Assert.False(await ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package));
        Assert.False(Path.Exists(Path.Combine(_root.FullName, "reserved.bin")));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "extra.txt")));
        Assert.Empty(package.ExtractedFiles);
        Assert.Empty(Directory.GetDirectories(_root.FullName, ".archive-work-*", SearchOption.AllDirectories));
    }

    private DownloadPackage CreateArchivePackage(string name, string entryName, byte[] bytes, bool includeExtraFile = true)
    {
        var package = new DownloadPackage
        {
            Name = name, SaveDirectory = _root.FullName, AutoExtractArchives = true, AutoPar2Repair = false
        };
        AddArchive(package, name, entryName, bytes, includeExtraFile);
        Register(package);
        return package;
    }

    private void AddArchive(DownloadPackage package, string name, string entryName, byte[] bytes, bool includeExtraFile)
    {
        string path = Path.Combine(_root.FullName, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            if (includeExtraFile)
            {
                using var extra = zip.CreateEntry("extra.txt").Open();
                extra.WriteByte(42);
            }
            using var entry = zip.CreateEntry(entryName).Open();
            entry.Write(bytes);
        }
        package.Items.Add(new DownloadItem { FileName = name, SaveFilePath = path, Status = DownloadStatus.Completed });
    }

    private void Register(DownloadPackage package)
    {
        QueueManager.Instance.Packages.Add(package);
        _registered.Add(package);
    }

    public void Dispose()
    {
        foreach (var package in _registered) QueueManager.Instance.Packages.Remove(package);
        SettingsService.Instance.Settings.DeleteArchiveAfterExtraction = _deleteArchives;
        SettingsService.Instance.Settings.MoveArchiveToRecycleBin = _recycleArchives;
        _root.Delete(recursive: true);
    }
}
