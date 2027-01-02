using System;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

[Collection("SharedQueue")]
public class DownloadFilterTests : IDisposable
{
    private readonly MainViewModel _viewModel;

    public DownloadFilterTests()
    {
        _viewModel = new MainViewModel();
        _viewModel.Packages.Clear();
        _viewModel.SearchFilterText = string.Empty;
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.All;
        _viewModel.ClearColumnSort();
    }

    public void Dispose()
    {
        _viewModel.Packages.Clear();
        _viewModel.SearchFilterText = string.Empty;
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.All;
        _viewModel.ClearColumnSort();
    }

    [Fact]
    public void SearchFilter_ByPackageName_FiltersCorrectly()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Example Alpha Suite" };
        var pkg2 = new DownloadPackage { Name = "Example Beta Pack" };
        var pkg3 = new DownloadPackage { Name = "Example Gamma Update" };

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.Packages.Add(pkg3);
        _viewModel.RefreshRootPackages();

        Assert.Equal(3, _viewModel.RootPackages.Count);

        // Act - case-insensitive substring
        _viewModel.SearchFilterText = "alpha";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg1.Id, _viewModel.RootPackages[0].Id);

        // Act - match different package
        _viewModel.SearchFilterText = "GAMMA";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg3.Id, _viewModel.RootPackages[0].Id);
    }

    [Fact]
    public void LiveSearch_RenamesRemoveLastMatchFromListAndFilteredOverview()
    {
        var package = new DownloadPackage { Name = "Sample marker", IsCustomName = true, IsSelected = true };
        var item = new DownloadItem { FileName = "data.bin" };
        package.Items.Add(item);
        _viewModel.Packages.Add(package);
        _viewModel.SearchFilterText = "marker";
        var overview = _viewModel.Overview;
        var previousScope = overview.Scope;
        bool wasShown = overview.IsShown;
        try
        {
            overview.IsShown = true;
            overview.Scope = DownloadOverviewScope.Filtered;
            overview.SetPresentationActive(true);
            var files = overview.Metrics.Single(metric => metric.Id == "Files");
            Assert.Same(package, Assert.Single(_viewModel.RootPackages));
            Assert.Equal("1", files.Value);

            _viewModel.RenamePackageWhenAvailable(package, "Renamed");
            Assert.Equal("Renamed", package.Name);
            _viewModel.RecalculateGlobalStats();
            Assert.Empty(_viewModel.RootPackages);
            Assert.Equal("0", files.Value);

            _viewModel.RenameItemWhenAvailable(item, "marker.bin");
            _viewModel.RecalculateGlobalStats();
            Assert.Same(package, Assert.Single(_viewModel.RootPackages));
            Assert.Equal("1", files.Value);

            _viewModel.RenameItemWhenAvailable(item, "other.bin");
            Assert.Equal("other.bin", item.FileName);
            _viewModel.RecalculateGlobalStats();
            Assert.Empty(_viewModel.RootPackages);
            Assert.Equal("0", files.Value);
            Assert.True(package.IsSelected);
            Assert.Same(package, Assert.Single(_viewModel.Packages));
        }
        finally
        {
            overview.SetPresentationActive(false);
            overview.Scope = previousScope;
            overview.IsShown = wasShown;
        }
    }

    [Theory]
    [InlineData(DownloadStatusFilter.All)]
    [InlineData(DownloadStatusFilter.Paused)]
    public void LiveSearch_TracksClippedMetadataAndMembership(DownloadStatusFilter filter)
    {
        var parent = new DownloadPackage { Name = "Parent" };
        var child = new DownloadPackage { Name = "Child", IsCustomName = true };
        var item = new DownloadItem { FileName = "data.bin", Status = DownloadStatus.Paused };
        child.Items.Add(item);
        _viewModel.Packages.Add(parent);
        _viewModel.Packages.Add(child);
        _viewModel.ClipPackage(child, parent);
        _viewModel.SelectedStatusFilter = filter;
        _viewModel.SearchFilterText = "marker";
        Assert.Empty(_viewModel.RootPackages);

        item.HosterName = "Marker";
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        item.HosterName = "Other";
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);

        item.DirectDownloadUrl = "https://example.test/marker";
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        item.DirectDownloadUrl = null;
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);

        var added = new DownloadItem { FileName = "marker.bin", Status = DownloadStatus.Paused };
        child.Items.Add(added);
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        child.Items.Remove(added);
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);

        item.OriginalUrl = "https://example.test/marker";
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        _viewModel.UnclipPackage(child);
        _viewModel.RecalculateGlobalStats();
        Assert.Same(child, Assert.Single(_viewModel.RootPackages));
        _viewModel.ClipPackage(child, parent);
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));

        _viewModel.SearchFilterText = "absent";
        Assert.Empty(_viewModel.RootPackages);
        _viewModel.SearchFilterText = "data.bin";
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        child.Items.Clear();
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);
    }

    [Fact]
    public void LiveSearch_DefersReplacementUntilDragEnds()
    {
        var leaving = new DownloadPackage { Name = "Marker A", IsSelected = true };
        var entering = new DownloadPackage { Name = "Other" };
        _viewModel.Packages.Add(leaving);
        _viewModel.Packages.Add(entering);
        _viewModel.SearchFilterText = "marker";
        _viewModel.IsDownloadDragInProgress = true;
        leaving.Name = "Renamed";
        entering.Name = "Marker B";
        _viewModel.RecalculateGlobalStats();
        Assert.Same(leaving, Assert.Single(_viewModel.RootPackages));

        _viewModel.IsDownloadDragInProgress = false;
        _viewModel.RecalculateGlobalStats();
        Assert.Same(entering, Assert.Single(_viewModel.RootPackages));
        Assert.True(leaving.IsSelected);
    }

    [Fact]
    public void SearchFilter_ByItemFileName_MatchesParentPackage()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Linux Distro Collection" };
        pkg1.Items.Add(new DownloadItem { FileName = "ubuntu-24.04-desktop-amd64.iso" });

        var pkg2 = new DownloadPackage { Name = "Software Tools" };
        pkg2.Items.Add(new DownloadItem { FileName = "archlinux-latest-x86_64.iso" });

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SearchFilterText = "ubuntu";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg1.Id, _viewModel.RootPackages[0].Id);
    }

    [Fact]
    public void SearchFilter_SwitchingFileMatchesPreservesStatusAndSelection()
    {
        var first = new DownloadPackage { Name = "First", IsCustomName = true, IsSelected = true };
        var second = new DownloadPackage { Name = "Second", IsCustomName = true };
        var failed = new DownloadPackage { Name = "Third", IsCustomName = true };
        first.Items.Add(new DownloadItem { FileName = "alpha.bin", Status = DownloadStatus.Paused });
        second.Items.Add(new DownloadItem { FileName = "beta.bin", Status = DownloadStatus.Paused });
        failed.Items.Add(new DownloadItem { FileName = "beta.bin", Status = DownloadStatus.Failed });
        _viewModel.Packages.Add(first);
        _viewModel.Packages.Add(second);
        _viewModel.Packages.Add(failed);

        _viewModel.SetStatusFilterCommand.Execute(DownloadStatusFilter.Paused);
        _viewModel.SearchFilterText = "alpha";
        Assert.Same(first, Assert.Single(_viewModel.RootPackages));

        _viewModel.SearchFilterText = " BETA ";
        Assert.Same(second, Assert.Single(_viewModel.RootPackages));

        _viewModel.ClearSearchFilterCommand.Execute(null);
        Assert.Equal(DownloadStatusFilter.Paused, _viewModel.SelectedStatusFilter);
        Assert.Equal(new[] { first, second }, _viewModel.RootPackages);
        Assert.True(first.IsSelected);
        Assert.Equal(new[] { first, second, failed }, _viewModel.Packages);
    }

    [Fact]
    public void SearchFilter_ByItemHoster_MatchesParentPackage()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Package A" };
        pkg1.Items.Add(new DownloadItem { FileName = "data1.bin", HosterName = "Rapidgator" });

        var pkg2 = new DownloadPackage { Name = "Package B" };
        pkg2.Items.Add(new DownloadItem { FileName = "data2.bin", HosterName = "1Fichier" });

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SearchFilterText = "rapidgator";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg1.Id, _viewModel.RootPackages[0].Id);

        // Act
        _viewModel.SearchFilterText = "fichier";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg2.Id, _viewModel.RootPackages[0].Id);
    }

    [Fact]
    public void SearchFilter_ByItemUrl_MatchesParentPackage()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Archive One" };
        pkg1.Items.Add(new DownloadItem { FileName = "part1.rar", OriginalUrl = "https://example.com/download/archive_001.rar" });

        var pkg2 = new DownloadPackage { Name = "Archive Two" };
        pkg2.Items.Add(new DownloadItem { FileName = "part2.rar", OriginalUrl = "https://mirror.net/files/different.zip" });

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SearchFilterText = "example.com";

        // Assert
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg1.Id, _viewModel.RootPackages[0].Id);
    }

    [Fact]
    public void StatusFilter_All_ReturnsAllRootPackages()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Running Package", Status = DownloadStatus.Downloading };
        var pkg2 = new DownloadPackage { Name = "Paused Package", Status = DownloadStatus.Paused };
        var pkg3 = new DownloadPackage { Name = "Completed Package", Status = DownloadStatus.Completed };
        var pkg4 = new DownloadPackage { Name = "Failed Package", Status = DownloadStatus.Failed };

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.Packages.Add(pkg3);
        _viewModel.Packages.Add(pkg4);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.All;

        // Assert
        Assert.Equal(4, _viewModel.RootPackages.Count);
    }

    [Fact]
    public void StatusFilter_Running_MatchesDownloadingAndExtractingAndRepairing()
    {
        // Arrange
        var pkgDownloading = new DownloadPackage { Name = "Pkg 1", Status = DownloadStatus.Downloading };
        var pkgExtracting = new DownloadPackage { Name = "Pkg 2", StatusMessage = "Extracting..." };
        var pkgRepairing = new DownloadPackage { Name = "Pkg 3", StatusMessage = "PAR2: Repairing (45%)" };
        var pkgVerifying = new DownloadPackage { Name = "Pkg 4", StatusMessage = "Verifying checksum" };
        var pkgItemDownloading = new DownloadPackage { Name = "Pkg 5" };
        pkgItemDownloading.Items.Add(new DownloadItem { Status = DownloadStatus.Downloading });
        var pkgPaused = new DownloadPackage { Name = "Pkg 6", Status = DownloadStatus.Paused };

        _viewModel.Packages.Add(pkgDownloading);
        _viewModel.Packages.Add(pkgExtracting);
        _viewModel.Packages.Add(pkgRepairing);
        _viewModel.Packages.Add(pkgVerifying);
        _viewModel.Packages.Add(pkgItemDownloading);
        _viewModel.Packages.Add(pkgPaused);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;

        // Assert
        Assert.Equal(5, _viewModel.RootPackages.Count);
        Assert.DoesNotContain(pkgPaused, _viewModel.RootPackages);
        Assert.Contains(pkgDownloading, _viewModel.RootPackages);
        Assert.Contains(pkgExtracting, _viewModel.RootPackages);
        Assert.Contains(pkgRepairing, _viewModel.RootPackages);
        Assert.Contains(pkgVerifying, _viewModel.RootPackages);
        Assert.Contains(pkgItemDownloading, _viewModel.RootPackages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatusFilter_FailedStepDoesNotHideOtherActiveWork(bool verifying)
    {
        var package = new DownloadPackage { AutoExtractArchives = true, AutoPar2Repair = false };
        var item = new DownloadItem { FileName = "payload.zip", Status = DownloadStatus.Completed,
            TotalBytes = 100, DownloadedBytes = 100 };
        package.Items.Add(item);
        package.EnsureNextTaskSteps();
        package.SetNextTaskFailed("Extract");
        Assert.Equal(NextTaskStepState.Failed, Assert.Single(package.NextTaskSteps, step => step.Key == "Extract").State);
        package.StatusMessage = "Verifying checksum failed";
        if (verifying) item.IsVerifyingIntegrity = true;
        else item.Status = DownloadStatus.Downloading;

        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Failed));

        item.Status = DownloadStatus.Completed;
        item.IsVerifyingIntegrity = false;
        package.RecalculateAggregates();

        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Failed));
    }

    [Fact]
    public void RunningFilter_IgnoresFailedStatusTextButKeepsIndependentWork()
    {
        var package = new DownloadPackage { Status = DownloadStatus.Failed, StatusMessage = "Verifying checksum failed" };
        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        var failed = new DownloadItem { FileName = "failed.bin", Status = DownloadStatus.Failed, StatusMessage = "Prüfsummenfehler" };
        package.Items.Add(failed);
        package.Status = DownloadStatus.Queued;
        package.StatusMessage = string.Empty;
        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));

        package.Status = DownloadStatus.Failed;
        var child = new DownloadPackage { Name = "Child" };
        var active = new DownloadItem { FileName = "active.bin", Status = DownloadStatus.Downloading };
        child.Items.Add(active);
        package.ClippedPackages.Add(child);
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        active.Status = DownloadStatus.Paused;
        child.RecalculateAggregates(force: true);
        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        var extraction = new NextTaskStep { Key = "Extract", State = NextTaskStepState.Running };
        package.NextTaskSteps.Add(extraction);
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        extraction.State = NextTaskStepState.Done;
        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Failed));
    }

    [Fact]
    public void RunningFilter_QueuedFailureIsNotAnActiveVerification()
    {
        string previous = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "de";
            var package = new DownloadPackage { AutoExtractArchives = false, AutoPar2Repair = false };
            var item = new DownloadItem { FileName = "retry.bin", Status = DownloadStatus.Queued };
            item.SetDownloadFailure(new DownloadFailure
            {
                Kind = DownloadFailureKind.ChecksumMismatch, RetryAttempt = 1, RetryLimit = 2
            });
            package.Items.Add(item);
            Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
            item.IsVerifyingIntegrity = true;
            Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
            item.IsVerifyingIntegrity = false;
            Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Running));
            Assert.Equal(1, item.FailureDetails?.RetryAttempt);
        }
        finally { LocalizationService.Instance.CurrentLanguage = previous; }
    }

    [Theory]
    [InlineData(DownloadFailureKind.ChecksumMismatch, "DownloadFailure_Checksum")]
    [InlineData(DownloadFailureKind.FileAccess, "DownloadFailure_FileAccess")]
    public void RunningFilter_LocalizedFailuresLeaveTheListAndFilteredOverview(DownloadFailureKind kind, string key)
    {
        var overview = _viewModel.Overview;
        var previousScope = overview.Scope;
        bool wasShown = overview.IsShown;
        string previousLanguage = LocalizationService.Instance.CurrentLanguage;
        var settings = SettingsService.Instance.Settings;
        bool wasSoundEnabled = settings.EnableErrorSound;
        try
        {
            settings.EnableErrorSound = false;
            LocalizationService.Instance.CurrentLanguage = "de";
            var package = new DownloadPackage { Name = "Example", AutoExtractArchives = false, AutoPar2Repair = false };
            var item = new DownloadItem { FileName = "probe.bin", Status = DownloadStatus.Downloading,
                RetryCount = settings.MaxAutoRetryOnCorruption };
            package.Items.Add(item);
            var other = new DownloadPackage { Name = "Other", IsSelected = true };
            other.Items.Add(new DownloadItem { FileName = "other.bin", Status = DownloadStatus.Downloading });
            _viewModel.Packages.Add(package);
            _viewModel.Packages.Add(other);
            _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;
            overview.IsShown = true;
            overview.Scope = DownloadOverviewScope.Filtered;
            overview.SetPresentationActive(true);
            Assert.Equal(Loc.Format("Overview_Compact", 2, 2), overview.CompactSummary);

            var queue = new QueueManager(subscribeToDownloadEvents: false);
            queue.OnBackgroundDownloadFailed(item, kind == DownloadFailureKind.ChecksumMismatch
                ? new DownloadIntegrityException("Mismatch", new InvalidOperationException())
                : new UnauthorizedAccessException());
            var failure = Assert.IsType<DownloadFailure>(item.FailureDetails);
            Assert.Equal(kind, failure.Kind);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.False(item.IsVerifyingIntegrity);
            foreach (string language in new[] { "de", "en", "de" })
            {
                LocalizationService.Instance.CurrentLanguage = language;
                _viewModel.RecalculateGlobalStats();
                Assert.Equal(Loc.Get(key), item.StatusMessage);
                Assert.Equal(Loc.Get(key), item.ErrorMessage);
                Assert.Same(failure, item.FailureDetails);
                Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Failed));
                Assert.Same(other, Assert.Single(_viewModel.RootPackages));
                Assert.Equal(Loc.Format("Overview_Compact", 1, 1), overview.CompactSummary);
                Assert.True(other.IsSelected);
            }

            var sibling = new DownloadItem { FileName = "sibling.bin", Status = DownloadStatus.Downloading };
            package.Items.Add(sibling);
            _viewModel.RecalculateGlobalStats();
            Assert.Contains(package, _viewModel.RootPackages);
            Assert.Equal(Loc.Format("Overview_Compact", 3, 2), overview.CompactSummary);
            sibling.Status = DownloadStatus.Paused;
            _viewModel.RecalculateGlobalStats();
            Assert.Same(other, Assert.Single(_viewModel.RootPackages));
            Assert.Equal(Loc.Format("Overview_Compact", 1, 1), overview.CompactSummary);
            _viewModel.SelectedStatusFilter = DownloadStatusFilter.Failed;
            Assert.Same(package, Assert.Single(_viewModel.RootPackages));
            Assert.Same(failure, item.FailureDetails);
            Assert.True(other.IsSelected);
        }
        finally
        {
            overview.SetPresentationActive(false);
            overview.Scope = previousScope;
            overview.IsShown = wasShown;
            settings.EnableErrorSound = wasSoundEnabled;
            LocalizationService.Instance.CurrentLanguage = previousLanguage;
        }
    }

    [Fact]
    public void StatusFilter_Paused_MatchesPausedAndStopped()
    {
        // Arrange
        var pkgPaused = new DownloadPackage { Name = "Pkg 1", Status = DownloadStatus.Paused };
        var pkgStopped = new DownloadPackage { Name = "Pkg 2", StatusMessage = "Stopped" };
        var pkgItemPaused = new DownloadPackage { Name = "Pkg 3" };
        pkgItemPaused.Items.Add(new DownloadItem { Status = DownloadStatus.Paused });
        var pkgDownloading = new DownloadPackage { Name = "Pkg 4", Status = DownloadStatus.Downloading };

        _viewModel.Packages.Add(pkgPaused);
        _viewModel.Packages.Add(pkgStopped);
        _viewModel.Packages.Add(pkgItemPaused);
        _viewModel.Packages.Add(pkgDownloading);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Paused;

        // Assert
        Assert.Equal(3, _viewModel.RootPackages.Count);
        Assert.DoesNotContain(pkgDownloading, _viewModel.RootPackages);
        Assert.Contains(pkgPaused, _viewModel.RootPackages);
        Assert.Contains(pkgStopped, _viewModel.RootPackages);
        Assert.Contains(pkgItemPaused, _viewModel.RootPackages);
    }

    [Fact]
    public void StatusFilter_Completed_MatchesCompletedAndExtracted()
    {
        // Arrange
        var pkgCompleted = new DownloadPackage { Name = "Pkg 1", Status = DownloadStatus.Completed };
        var pkgExtracted = new DownloadPackage { Name = "Pkg 2", StatusMessage = "Completed & Extracted" };
        var pkgRunning = new DownloadPackage { Name = "Pkg 3", Status = DownloadStatus.Downloading };
        var pkgFailed = new DownloadPackage { Name = "Pkg 4", Status = DownloadStatus.Failed };

        _viewModel.Packages.Add(pkgCompleted);
        _viewModel.Packages.Add(pkgExtracted);
        _viewModel.Packages.Add(pkgRunning);
        _viewModel.Packages.Add(pkgFailed);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Completed;

        // Assert
        Assert.Equal(2, _viewModel.RootPackages.Count);
        Assert.Contains(pkgCompleted, _viewModel.RootPackages);
        Assert.Contains(pkgExtracted, _viewModel.RootPackages);
        Assert.DoesNotContain(pkgRunning, _viewModel.RootPackages);
        Assert.DoesNotContain(pkgFailed, _viewModel.RootPackages);
    }

    [Fact]
    public void StatusFilter_Failed_MatchesFailedAndErrorAndExtractionFailed()
    {
        // Arrange
        var pkgFailed = new DownloadPackage { Name = "Pkg 1", Status = DownloadStatus.Failed };
        var pkgErrorMsg = new DownloadPackage { Name = "Pkg 2", StatusMessage = "Error occurred" };
        var pkgExtractFailed = new DownloadPackage { Name = "Pkg 3", StatusMessage = "ExtractionFailed: CRC mismatch" };
        var pkgItemFailed = new DownloadPackage { Name = "Pkg 4" };
        pkgItemFailed.Items.Add(new DownloadItem { Status = DownloadStatus.Failed });
        var pkgCompleted = new DownloadPackage { Name = "Pkg 5", Status = DownloadStatus.Completed };

        _viewModel.Packages.Add(pkgFailed);
        _viewModel.Packages.Add(pkgErrorMsg);
        _viewModel.Packages.Add(pkgExtractFailed);
        _viewModel.Packages.Add(pkgItemFailed);
        _viewModel.Packages.Add(pkgCompleted);
        _viewModel.RefreshRootPackages();

        // Act
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Failed;

        // Assert
        Assert.Equal(4, _viewModel.RootPackages.Count);
        Assert.DoesNotContain(pkgCompleted, _viewModel.RootPackages);
        Assert.Contains(pkgFailed, _viewModel.RootPackages);
        Assert.Contains(pkgErrorMsg, _viewModel.RootPackages);
        Assert.Contains(pkgExtractFailed, _viewModel.RootPackages);
        Assert.Contains(pkgItemFailed, _viewModel.RootPackages);
    }

    [Fact]
    public void ClearSearchFilterCommand_ResetsSearchTextAndRestoresAllPackages()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Example Alpha" };
        var pkg2 = new DownloadPackage { Name = "Example Beta" };
        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.RefreshRootPackages();

        _viewModel.SearchFilterText = "Alpha";
        Assert.Single(_viewModel.RootPackages);

        // Act
        _viewModel.ClearSearchFilterCommand.Execute(null);

        // Assert
        Assert.Equal(string.Empty, _viewModel.SearchFilterText);
        Assert.False(_viewModel.HasSearchFilterText);
        Assert.Equal(2, _viewModel.RootPackages.Count);
    }

    [Fact]
    public void SetStatusFilterCommand_UpdatesSelectedStatusFilter_AndFiltersList()
    {
        // Arrange
        var pkgRunning = new DownloadPackage { Name = "Running", Status = DownloadStatus.Downloading };
        var pkgPaused = new DownloadPackage { Name = "Paused", Status = DownloadStatus.Paused };
        _viewModel.Packages.Add(pkgRunning);
        _viewModel.Packages.Add(pkgPaused);
        _viewModel.RefreshRootPackages();

        // Act - with Enum parameter
        _viewModel.SetStatusFilterCommand.Execute(DownloadStatusFilter.Running);

        // Assert
        Assert.Equal(DownloadStatusFilter.Running, _viewModel.SelectedStatusFilter);
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkgRunning.Id, _viewModel.RootPackages[0].Id);

        // Act - with String parameter
        _viewModel.SetStatusFilterCommand.Execute("Paused");

        // Assert
        Assert.Equal(DownloadStatusFilter.Paused, _viewModel.SelectedStatusFilter);
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkgPaused.Id, _viewModel.RootPackages[0].Id);
    }

    [Fact]
    public void CombinedFilter_SearchAndStatus_MustSatisfyBothConditions()
    {
        // Arrange
        var pkg1 = new DownloadPackage { Name = "Example Project", Status = DownloadStatus.Downloading };
        var pkg2 = new DownloadPackage { Name = "Example Project DLC", Status = DownloadStatus.Completed };
        var pkg3 = new DownloadPackage { Name = "Sample Package", Status = DownloadStatus.Downloading };
        var pkg4 = new DownloadPackage { Name = "Sample Package", Status = DownloadStatus.Paused };

        _viewModel.Packages.Add(pkg1);
        _viewModel.Packages.Add(pkg2);
        _viewModel.Packages.Add(pkg3);
        _viewModel.Packages.Add(pkg4);
        _viewModel.RefreshRootPackages();

        // Act: Search for "Project" + Status "Downloading"
        _viewModel.SearchFilterText = "Project";
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;

        // Assert: Only pkg1 matches both
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg1.Id, _viewModel.RootPackages[0].Id);

        // Act: Change Status to "Completed"
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Completed;

        // Assert: Only pkg2 matches both
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg2.Id, _viewModel.RootPackages[0].Id);

        // Act: Clear search, keep status "Completed"
        _viewModel.ClearSearchFilterCommand.Execute(null);

        // Assert: Only pkg2 is completed in the queue
        Assert.Single(_viewModel.RootPackages);
        Assert.Equal(pkg2.Id, _viewModel.RootPackages[0].Id);

        // Act: Reset status to All
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.All;

        // Assert: All 4 restored
        Assert.Equal(4, _viewModel.RootPackages.Count);
    }

    [Fact]
    public void FilterChanges_SkipItemOrderChecksForUnchangedLists()
    {
        var packages = Enumerable.Range(0, 100).Select(index =>
        {
            var package = new DownloadPackage { Name = $"Package {index:D2}", IsCustomName = true };
            package.AddItems(Enumerable.Range(0, 100).Select(file =>
                new ComparisonCountingItem { FileName = $"file-{file:D2}.bin" }));
            return package;
        }).ToArray();
        foreach (var package in packages.Reverse()) _viewModel.Packages.Add(package);
        var files = packages.SelectMany(p => p.Items).Cast<ComparisonCountingItem>().ToArray();
        var selected = files[0];
        selected.IsSelected = true;
        foreach (var item in files) item.Comparisons = 0;
        _viewModel.ToggleColumnSort("Name");
        Assert.True(files.Sum(item => item.Comparisons) > 0);
        foreach (var item in files) item.Comparisons = 0;

        const string query = "zzzzz";
        for (int length = 1; length <= query.Length; length++)
        {
            _viewModel.SearchFilterText = query[..length];
            Assert.Empty(_viewModel.RootPackages);
        }
        int typing = files.Sum(item => item.Comparisons);
        for (int length = query.Length - 1; length >= 0; length--)
            _viewModel.SearchFilterText = query[..length];
        int deleting = files.Sum(item => item.Comparisons) - typing;
        Assert.Equal(packages, _viewModel.RootPackages);
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Paused;
        Assert.Empty(_viewModel.RootPackages);
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.All;
        int status = files.Sum(item => item.Comparisons) - typing - deleting;

        Assert.Equal(packages, _viewModel.RootPackages);
        Assert.Same(selected, _viewModel.RootPackages[0].Items[0]);
        Assert.True(selected.IsSelected);
        Assert.Equal((0, 0, 0), (typing, deleting, status));
    }

    [Theory]
    [InlineData("Hoster")]
    [InlineData("Checksum")]
    public void FilterChanges_RootOrderUsesTheSortedFirstFile(string column)
    {
        static DownloadItem File(char key) => new() { HosterName = key.ToString(), ExpectedChecksum = new string(key, 64) };
        var first = new DownloadPackage { Name = "Sample 1" };
        var second = new DownloadPackage { Name = "Sample 2" };
        var c = File('c');
        var a = File('a');
        first.AddItems([c, a]);
        second.Items.Add(File('b'));
        _viewModel.Packages.Add(first);
        _viewModel.Packages.Add(second);

        _viewModel.ToggleColumnSort(column);
        Assert.Equal(new[] { a, c }, first.Items);
        Assert.Equal(new[] { first, second }, _viewModel.RootPackages);
        int changes = 0;
        _viewModel.RootPackages.CollectionChanged += (_, _) => changes++;
        _viewModel.SearchFilterText = "S";
        Assert.Equal(0, changes);

        var added = File('0');
        second.Items.Add(added);
        _viewModel.SearchFilterText = "Sa";
        Assert.Same(added, second.Items[0]);
        Assert.Equal(new[] { second, first }, _viewModel.RootPackages);
        Assert.Equal(1, changes);
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Actions")]
    [InlineData("Hoster")]
    [InlineData("SavePath")]
    [InlineData("Size")]
    [InlineData("Progress")]
    [InlineData("Speed")]
    [InlineData("Eta")]
    [InlineData("Status")]
    [InlineData("Duration")]
    [InlineData("AddedDate")]
    [InlineData("CompletedDate")]
    [InlineData("Checksum")]
    public void FilterChanges_OnlyReorderThePackageWithAChangedSortKey(string column)
    {
        var date = new DateTime(2026, 1, 1);
        DownloadItem File() => new()
        {
            FileName = "b.bin", HosterName = "B", SaveFilePath = "b.bin", CreatedAt = date,
            RemainingSeconds = 10, Status = DownloadStatus.Paused, ExpectedChecksum = "bb"
        };
        var first = File();
        var second = File();
        var changed = new DownloadPackage { Name = "Target", IsCustomName = true };
        changed.AddItems([first, second]);
        var other = new DownloadPackage { Name = "Other" };
        var probe = new ComparisonCountingItem { FileName = "probe.bin" };
        other.AddItems([probe, File()]);
        _viewModel.Packages.Add(changed);
        _viewModel.Packages.Add(other);
        _viewModel.ToggleColumnSort(column);
        Assert.Same(first, changed.Items[0]);
        probe.Comparisons = 0;
        probe.IsSelected = true;

        switch (column)
        {
            case "Name": second.FileName = "a.bin"; break;
            case "Actions": second.FileName = "z.bin"; break;
            case "Hoster": second.HosterName = "A"; break;
            case "SavePath": second.SaveFilePath = "a.bin"; break;
            case "Size": second.TotalBytes = 10; break;
            case "Progress": second.ProgressPercentage = 50; break;
            case "Speed": second.SpeedBytesPerSecond = 10; break;
            case "Eta": second.RemainingSeconds = 5; break;
            case "Status": second.Status = DownloadStatus.Queued; break;
            case "Duration": second.ElapsedDurationMs = 1000; break;
            case "AddedDate": second.CreatedAt = date.AddDays(1); break;
            case "CompletedDate": second.CompletedAt = date; break;
            case "Checksum": second.CalculatedChecksum = "aa"; break;
        }

        _viewModel.SearchFilterText = "Target";
        Assert.Same(changed, Assert.Single(_viewModel.RootPackages));
        Assert.Equal(new[] { second, first }, changed.Items);
        Assert.Equal(0, probe.Comparisons);
        Assert.True(probe.IsSelected);
    }

    private sealed class ComparisonCountingItem : DownloadItem
    {
        public int Comparisons { get; set; }
        public override bool Equals(object? other)
        {
            Comparisons++;
            return ReferenceEquals(this, other);
        }
        public override int GetHashCode() => base.GetHashCode();
    }

    [Fact]
    public void FilterChanges_TrackActiveDurationWithoutProgressNotifications()
    {
        var package = new DownloadPackage { Name = "Target" };
        var paused = new DownloadItem { Status = DownloadStatus.Paused, ElapsedDurationMs = 600_000 };
        var active = new DownloadItem { Status = DownloadStatus.Downloading, CurrentSessionStartedAt = DateTime.UtcNow };
        package.AddItems([paused, active]);
        _viewModel.Packages.Add(package);
        _viewModel.ToggleColumnSort("Duration");
        Assert.Same(paused, package.Items[0]);

        active.CurrentSessionStartedAt = DateTime.UtcNow.AddMinutes(-20);
        _viewModel.SearchFilterText = "Target";
        Assert.Equal(new[] { active, paused }, package.Items);
        active.Status = DownloadStatus.Paused;
        _viewModel.ClearSearchFilter();
        Assert.Equal(new[] { paused, active }, package.Items);
    }

    [Fact]
    public void FilterChanges_SortNewAndRenamedFilesAndRestoreManualOrder()
    {
        var parent = new DownloadPackage { Name = "Parent" };
        var child = new DownloadPackage { Name = "Child", IsCustomName = true };
        var first = new DownloadItem { FileName = "a.bin", IsSelected = true, Status = DownloadStatus.Paused };
        var second = new DownloadItem { FileName = "b.bin" };
        child.AddItems([first, second]);
        _viewModel.Packages.Add(parent);
        _viewModel.Packages.Add(child);
        _viewModel.ClipPackage(child, parent);
        _viewModel.MoveItemBefore(second, first);
        _viewModel.ToggleColumnSort("Name");
        Assert.Equal(new[] { first, second }, child.Items);
        _viewModel.SearchFilterText = "hidden";
        Assert.Empty(_viewModel.RootPackages);

        var added = new DownloadItem { FileName = "aa.bin" };
        child.Items.Add(added);
        _viewModel.SearchFilterText = "aa.bin";
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        Assert.Same(child, Assert.Single(parent.ClippedPackages));
        Assert.Equal(new[] { first, added, second }, child.Items);
        first.FileName = "z.bin";
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Paused;
        Assert.Equal(new[] { added, second, first }, child.Items);
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        Assert.True(first.IsSelected);

        _viewModel.ClearSearchFilter();
        _viewModel.ClearColumnSort();
        Assert.Equal(new[] { second, first, added }, child.Items);
    }

    [Fact]
    public void Sorting_WithActiveFilter_MaintainsFilteredSubsetAndCorrectSortOrder()
    {
        // Arrange
        var pkgB = new DownloadPackage { Name = "Beta Update", Status = DownloadStatus.Downloading };
        var pkgA = new DownloadPackage { Name = "Alpha Update", Status = DownloadStatus.Downloading };
        var pkgC = new DownloadPackage { Name = "Gamma Update", Status = DownloadStatus.Paused };

        _viewModel.Packages.Add(pkgB);
        _viewModel.Packages.Add(pkgA);
        _viewModel.Packages.Add(pkgC);
        _viewModel.RefreshRootPackages();

        // Act - Filter to running
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;
        Assert.Equal(2, _viewModel.RootPackages.Count);

        // Sort by Name Ascending
        _viewModel.ToggleColumnSort("Name");
        Assert.Equal(ListSortDirection.Ascending, _viewModel.SortDirection);

        // Assert
        Assert.Equal(2, _viewModel.RootPackages.Count);
        Assert.Equal("Alpha Update", _viewModel.RootPackages[0].Name);
        Assert.Equal("Beta Update", _viewModel.RootPackages[1].Name);

        // Sort by Name Descending
        _viewModel.ToggleColumnSort("Name");
        Assert.Equal(ListSortDirection.Descending, _viewModel.SortDirection);

        // Assert
        Assert.Equal(2, _viewModel.RootPackages.Count);
        Assert.Equal("Beta Update", _viewModel.RootPackages[0].Name);
        Assert.Equal("Alpha Update", _viewModel.RootPackages[1].Name);
    }

    [Theory]
    [InlineData(DownloadStatusFilter.Running, DownloadStatus.Downloading)]
    [InlineData(DownloadStatusFilter.Paused, DownloadStatus.Paused)]
    [InlineData(DownloadStatusFilter.Failed, DownloadStatus.Failed)]
    public void ActiveStatusFilter_UpdatesWhenClippedChildChangesStatus(DownloadStatusFilter filter, DownloadStatus status)
    {
        var parent = new DownloadPackage { Name = "Example parent", IsSelected = true };
        var child = new DownloadPackage { Name = "Example child" };
        var item = new DownloadItem { FileName = "example.bin", TotalBytes = 100 };
        child.Items.Add(item);
        _viewModel.Packages.Add(parent);
        _viewModel.Packages.Add(child);
        _viewModel.ClipPackage(child, parent);
        _viewModel.SearchFilterText = "child";
        _viewModel.SelectedStatusFilter = filter;
        Assert.Empty(_viewModel.RootPackages);

        item.Status = status;
        _viewModel.RecalculateGlobalStats();
        Assert.Same(parent, Assert.Single(_viewModel.RootPackages));
        Assert.Same(child, Assert.Single(parent.ClippedPackages));
        Assert.True(parent.IsSelected);

        item.Status = DownloadStatus.Queued;
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);
        Assert.Same(child, Assert.Single(parent.ClippedPackages));
        Assert.True(parent.IsSelected);
    }

    [Fact]
    public void RunningFilter_UpdatesWhenExtractionStepEnds()
    {
        var package = new DownloadPackage { Name = "Example archive", AutoExtractArchives = true };
        package.Items.Add(new DownloadItem { FileName = "example.zip", TotalBytes = 100 });
        package.EnsureNextTaskSteps();
        var extraction = Assert.Single(package.NextTaskSteps, step => step.Key == "Extract");
        extraction.State = NextTaskStepState.Running;
        _viewModel.Packages.Add(package);
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;
        Assert.Same(package, Assert.Single(_viewModel.RootPackages));

        extraction.State = NextTaskStepState.Done;
        _viewModel.RecalculateGlobalStats();
        Assert.Empty(_viewModel.RootPackages);
    }

    [Theory]
    [InlineData(DownloadStatusFilter.Running, "")]
    [InlineData(DownloadStatusFilter.All, "bin")]
    public void ActiveFilter_DoesNotResortWhenOnlyProgressChanges(DownloadStatusFilter filter, string search)
    {
        var first = new DownloadPackage { Name = "First" };
        var firstItem = new DownloadItem { FileName = "first.bin", Status = DownloadStatus.Downloading, TotalBytes = 100, DownloadedBytes = 50 };
        first.Items.Add(firstItem);
        var second = new DownloadPackage { Name = "Second", IsSelected = true };
        var secondItem = new DownloadItem { FileName = "second.bin", Status = DownloadStatus.Downloading, TotalBytes = 100, DownloadedBytes = 10 };
        second.Items.Add(secondItem);
        _viewModel.Packages.Add(second);
        _viewModel.Packages.Add(first);
        _viewModel.SelectedStatusFilter = filter;
        _viewModel.SearchFilterText = search;
        _viewModel.ToggleColumnSort("Progress");
        Assert.Equal(new[] { first, second }, _viewModel.RootPackages);

        int changes = 0;
        _viewModel.RootPackages.CollectionChanged += (_, _) => changes++;
        long revision = second.ItemSearchRevision;
        secondItem.DownloadedBytes = 80;
        _viewModel.RecalculateGlobalStats();

        Assert.True(second.ProgressPercentage > first.ProgressPercentage);
        Assert.Equal(revision, second.ItemSearchRevision);
        Assert.Equal(new[] { first, second }, _viewModel.RootPackages);
        Assert.Equal(0, changes);
        Assert.True(second.IsSelected);
    }

    [Fact]
    public void ActiveStatusFilter_DefersMembershipChangesDuringDragAndKeepsSortOrder()
    {
        var moved = new DownloadPackage { Name = "Example B", IsSelected = true };
        var retained = new DownloadPackage { Name = "Example C" };
        var entering = new DownloadPackage { Name = "Example A" };
        var movedItem = new DownloadItem { FileName = "moved.bin", Status = DownloadStatus.Paused };
        var retainedItem = new DownloadItem { FileName = "retained.bin", Status = DownloadStatus.Paused };
        var enteringItem = new DownloadItem { FileName = "entering.bin" };
        moved.Items.Add(movedItem);
        retained.Items.Add(retainedItem);
        entering.Items.Add(enteringItem);
        _viewModel.Packages.Add(retained);
        _viewModel.Packages.Add(moved);
        _viewModel.Packages.Add(entering);
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Paused;
        _viewModel.ToggleColumnSort("Name");
        Assert.Equal(new[] { moved, retained }, _viewModel.RootPackages);

        _viewModel.IsDownloadDragInProgress = true;
        movedItem.Status = DownloadStatus.Queued;
        enteringItem.Status = DownloadStatus.Paused;
        _viewModel.RecalculateGlobalStats();
        Assert.Equal(new[] { moved, retained }, _viewModel.RootPackages);

        _viewModel.MovePackageAfter(moved, retained);
        _viewModel.IsDownloadDragInProgress = false;
        _viewModel.RecalculateGlobalStats();
        Assert.Equal(new[] { retained, entering }, _viewModel.RootPackages);
        Assert.True(moved.IsSelected);

        _viewModel.ToggleColumnSort("Name");
        retainedItem.Status = DownloadStatus.Queued;
        movedItem.Status = DownloadStatus.Paused;
        _viewModel.RecalculateGlobalStats();
        Assert.Equal(new[] { entering, moved }, _viewModel.RootPackages);
    }

    [Fact]
    public void SelectedStatusFilter_WhenChanged_PersistsToSettings()
    {
        // Act: change filter directly on viewmodel
        _viewModel.SelectedStatusFilter = DownloadStatusFilter.Running;

        // Assert: settings are updated
        Assert.Equal(DownloadStatusFilter.Running, SettingsService.Instance.Settings.SelectedStatusFilter);

        // Act: change via command with string parameter
        _viewModel.SetStatusFilterCommand.Execute("Completed");

        // Assert: settings are updated
        Assert.Equal(DownloadStatusFilter.Completed, SettingsService.Instance.Settings.SelectedStatusFilter);
        Assert.Equal(DownloadStatusFilter.Completed, _viewModel.SelectedStatusFilter);

        // Act: reset back to All
        _viewModel.SetStatusFilterCommand.Execute(DownloadStatusFilter.All);
        Assert.Equal(DownloadStatusFilter.All, SettingsService.Instance.Settings.SelectedStatusFilter);
    }

    [Fact]
    public void MainViewModel_OnInitialization_RestoresSavedFilterFromSettings()
    {
        try
        {
            // Arrange
            SettingsService.Instance.Settings.SelectedStatusFilter = DownloadStatusFilter.Paused;

            // Act
            var freshVm = new MainViewModel();

            // Assert
            Assert.Equal(DownloadStatusFilter.Paused, freshVm.SelectedStatusFilter);
            Assert.True(freshVm.IsStatusFilterActive);
        }
        finally
        {
            SettingsService.Instance.Settings.SelectedStatusFilter = DownloadStatusFilter.All;
        }
    }

    [Fact]
    public void AppSettings_SerializesAndDeserializesSelectedStatusFilter_AsString()
    {
        // Arrange
        var settings = new AppSettings
        {
            SelectedStatusFilter = DownloadStatusFilter.Failed
        };

        // Act
        var json = JsonSerializer.Serialize(settings);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

        // Assert
        Assert.NotNull(deserialized);
        Assert.Contains("\"SelectedStatusFilter\":\"Failed\"", json);
        Assert.Equal(DownloadStatusFilter.Failed, deserialized.SelectedStatusFilter);
    }
}
