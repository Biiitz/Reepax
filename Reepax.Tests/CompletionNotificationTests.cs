using System;
using System.IO;
using System.Linq;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public class CompletionNotificationTests
{
    [Fact]
    public void CheckIsFullyCompleted_EmptyPackage_ReturnsFalse()
    {
        var pkg = new DownloadPackage { Name = "Empty" };
        Assert.False(pkg.CheckIsFullyCompleted());
    }

    [Fact]
    public void CheckIsFullyCompleted_ItemsIncomplete_ReturnsFalse()
    {
        var pkg = new DownloadPackage { Name = "Incomplete" };
        pkg.Items.Add(new DownloadItem { FileName = "file1.zip", Status = DownloadStatus.Completed, IsEnabled = true });
        pkg.Items.Add(new DownloadItem { FileName = "file2.zip", Status = DownloadStatus.Downloading, IsEnabled = true });

        Assert.False(pkg.CheckIsFullyCompleted());
    }

    [Fact]
    public void CheckIsFullyCompleted_AllItemsCompleted_NoExtract_ReturnsTrue()
    {
        var pkg = new DownloadPackage { Name = "NoExtract", AutoExtractArchives = false };
        pkg.Items.Add(new DownloadItem { FileName = "file1.zip", Status = DownloadStatus.Completed, IsEnabled = true });
        pkg.Items.Add(new DownloadItem { FileName = "file2.zip", Status = DownloadStatus.Completed, IsEnabled = true });

        Assert.True(pkg.CheckIsFullyCompleted());
    }

    [Fact]
    public void CheckIsFullyCompleted_WithAutoExtract_StepsPending_ReturnsFalse()
    {
        var pkg = new DownloadPackage { Name = "ExtractPending", AutoExtractArchives = true };
        pkg.Items.Add(new DownloadItem { FileName = "archive.part1.rar", Status = DownloadStatus.Completed, IsEnabled = true });
        pkg.EnsureNextTaskSteps();

        // At least one step is pending
        Assert.Contains(pkg.NextTaskSteps, s => s.State == NextTaskStepState.Pending);
        Assert.False(pkg.CheckIsFullyCompleted());
    }

    [Fact]
    public void CheckIsFullyCompleted_WithAutoExtract_AllStepsDone_ReturnsTrue()
    {
        var pkg = new DownloadPackage { Name = "ExtractDone", AutoExtractArchives = true };
        pkg.Items.Add(new DownloadItem { FileName = "archive.part1.rar", Status = DownloadStatus.Completed, IsEnabled = true });
        pkg.EnsureNextTaskSteps();

        foreach (var step in pkg.NextTaskSteps)
        {
            step.State = NextTaskStepState.Done;
        }

        Assert.True(pkg.CheckIsFullyCompleted());
    }

    [Fact]
    public void PackageCompletion_WaitsForIntegrityBeforeShowingAndNotifyingCompletion()
    {
        var package = new DownloadPackage { AutoExtractArchives = false };
        var item = new DownloadItem { FileName = "sample.bin", Status = DownloadStatus.Downloading };
        package.Items.Add(item);
        item.IsVerifyingIntegrity = true;
        item.Status = DownloadStatus.Completed;
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);

        Assert.False(package.CheckIsFullyCompleted());
        Assert.NotEqual(DownloadStatus.Completed, package.PackageStatus);
        Assert.Null(package.PackageCompletedAt);
        Assert.False(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Completed));
        Assert.False(package.HasCompletedNotified);

        item.CalculatedChecksum = item.ExpectedChecksum = new string('a', 64);
        item.IsVerifyingIntegrity = false;
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
        Assert.Equal(DownloadStatus.Completed, package.PackageStatus);
        Assert.True(package.HasCompletedNotified);
        Assert.True(MainViewModel.MatchesStatusFilter(package, DownloadStatusFilter.Completed));
    }

    [Fact]
    public void PackageCompletion_WaitsForPasswordExtractionAndCleanup()
    {
        var package = new DownloadPackage { AutoExtractArchives = true, AutoPar2Repair = false, DeleteArchiveAfterExtraction = false };
        var item = new DownloadItem { FileName = "sample.zip", Status = DownloadStatus.Downloading };
        package.Items.Add(item);
        package.EnsureNextTaskSteps();
        item.Status = DownloadStatus.Completed;
        package.IsExtracting = true;
        package.SetNextTaskRunning("Extract");
        package.RequiresArchivePassword = true;
        package.IsExtracting = false;
        Assert.False(package.IsFullyCompleted);
        Assert.NotEqual(DownloadStatus.Completed, package.PackageStatus);
        package.RequiresArchivePassword = false;
        package.IsExtracting = true;
        package.SetNextTaskDone("Extract");
        package.PendingArchiveCleanup = new ArchiveCleanupState(false,
            [new ArchiveCleanupFile(item.FileName, item.Id, "", null, 512, 0, false)]);
        package.EnsureNextTaskSteps();
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
        Assert.False(package.HasCompletedNotified);
        package.PendingArchiveCleanup = null;
        package.SetNextTaskDone("Cleanup");
        Assert.False(package.IsFullyCompleted);
        package.IsExtracting = false;
        QueueManager.Instance.NotifyPackageCompletionIfEligible(package);
        Assert.True(package.IsFullyCompleted);
        Assert.True(package.HasCompletedNotified);
    }

    [Fact]
    public void NotifyPackageCompletionIfEligible_SetsNotifiedAndNewlyCompleted()
    {
        _ = QueueManager.Instance;
        var pkg = new DownloadPackage { Name = "CompletePkg", AutoExtractArchives = false, IsExpanded = true };
        var item = new DownloadItem { FileName = "setup.exe", Status = DownloadStatus.Downloading, IsEnabled = true };
        pkg.Items.Add(item);

        Assert.False(pkg.HasCompletedNotified);
        Assert.False(pkg.IsNewlyCompleted);
        Assert.True(pkg.IsExpanded);

        // When item transitions to completed, RecalculateAggregates triggers completion automatically
        item.Status = DownloadStatus.Completed;

        Assert.True(pkg.HasCompletedNotified);
        Assert.True(pkg.IsNewlyCompleted);
        Assert.False(pkg.IsExpanded);

        // Calling again does not re-trigger
        pkg.IsNewlyCompleted = false;
        QueueManager.Instance.NotifyPackageCompletionIfEligible(pkg);
        Assert.False(pkg.IsNewlyCompleted);
    }

    [Fact]
    public void NotifyPackageCompletionIfEligible_AlreadyCollapsed_RemainsCollapsed()
    {
        _ = QueueManager.Instance;
        var pkg = new DownloadPackage { Name = "AlreadyClosedPkg", AutoExtractArchives = false, IsExpanded = false };
        var item = new DownloadItem { FileName = "setup.exe", Status = DownloadStatus.Downloading, IsEnabled = true };
        pkg.Items.Add(item);

        Assert.False(pkg.IsExpanded);
        item.Status = DownloadStatus.Completed;

        Assert.True(pkg.HasCompletedNotified);
        Assert.False(pkg.IsExpanded);
    }

    [Fact]
    public void NotifyPackageCompletionIfEligible_SettingDisabled_DoesNotCollapse()
    {
        var originalSetting = SettingsService.Instance.Settings.AutoCollapseCompletedPackages;
        try
        {
            SettingsService.Instance.Settings.AutoCollapseCompletedPackages = false;

            var pkg = new DownloadPackage { Name = "NoCollapsePkg", AutoExtractArchives = false, IsExpanded = true };
            var item = new DownloadItem { FileName = "setup.exe", Status = DownloadStatus.Downloading, IsEnabled = true };
            pkg.Items.Add(item);

            item.Status = DownloadStatus.Completed;

            Assert.True(pkg.HasCompletedNotified);
            Assert.True(pkg.IsExpanded, "Package should remain expanded when AutoCollapseCompletedPackages setting is false");
        }
        finally
        {
            SettingsService.Instance.Settings.AutoCollapseCompletedPackages = originalSetting;
        }
    }

    [Fact]
    public void EnableCompletionNotifications_DefaultAndToggleWorks()
    {
        var vm = new MainViewModel();

        // Default should be false
        Assert.False(vm.EnableCompletionNotifications);
        Assert.False(SettingsService.Instance.Settings.EnableCompletionNotifications);

        // Toggle to true
        vm.ToggleCompletionNotificationsCommand.Execute(null);
        Assert.True(vm.EnableCompletionNotifications);
        Assert.True(SettingsService.Instance.Settings.EnableCompletionNotifications);

        // Toggle back to false
        vm.ToggleCompletionNotificationsCommand.Execute(null);
        Assert.False(vm.EnableCompletionNotifications);
        Assert.False(SettingsService.Instance.Settings.EnableCompletionNotifications);
    }

    [Fact]
    public void AutoCollapseCompletedPackages_DefaultAndToggleWorks()
    {
        var vm = new MainViewModel();

        // Default should be true
        Assert.True(vm.AutoCollapseCompletedPackages);
        Assert.True(SettingsService.Instance.Settings.AutoCollapseCompletedPackages);

        // Toggle to false
        vm.ToggleAutoCollapseCompletedPackagesCommand.Execute(null);
        Assert.False(vm.AutoCollapseCompletedPackages);
        Assert.False(SettingsService.Instance.Settings.AutoCollapseCompletedPackages);

        // Toggle back to true
        vm.ToggleAutoCollapseCompletedPackagesCommand.Execute(null);
        Assert.True(vm.AutoCollapseCompletedPackages);
        Assert.True(SettingsService.Instance.Settings.AutoCollapseCompletedPackages);
    }

    [Fact]
    public void Persistence_CompletedPackage_RestoresWithHasCompletedNotifiedTrue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Reepax_NotifTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var downloadsPath = Path.Combine(tempDir, "downloads.json");
        var historyPath = Path.Combine(tempDir, "history.json");

        try
        {
            using var svc = new DownloadPersistenceService(downloadsPath);

            var pkg = new DownloadPackage
            {
                Name = "AlreadyFinished",
                AutoExtractArchives = false
            };
            pkg.Items.Add(new DownloadItem
            {
                FileName = "done.iso",
                Status = DownloadStatus.Completed,
                IsEnabled = true
            });

            svc.SaveDownloads(new[] { pkg });

            var loaded = svc.LoadDownloads();
            Assert.Single(loaded);
            var loadedPkg = loaded[0];

            Assert.True(loadedPkg.CheckIsFullyCompleted());
            Assert.True(loadedPkg.HasCompletedNotified, "Restored completed packages should have HasCompletedNotified = true to avoid notifying on startup");
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void IsNewlyCompleted_Toggling_FiresIsFullyCompletedNotification()
    {
        var pkg = new DownloadPackage { Name = "TestNotify" };
        var notifiedProperties = new List<string>();
        pkg.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != null) notifiedProperties.Add(e.PropertyName);
        };

        pkg.IsNewlyCompleted = true;
        Assert.Contains(nameof(pkg.IsFullyCompleted), notifiedProperties);

        notifiedProperties.Clear();
        pkg.IsNewlyCompleted = false;
        Assert.Contains(nameof(pkg.IsFullyCompleted), notifiedProperties);
    }

    [Fact]
    public void SetNextTaskDone_FiresIsFullyCompletedNotification()
    {
        var pkg = new DownloadPackage { Name = "TestNextTaskNotify", AutoExtractArchives = true };
        pkg.EnsureNextTaskSteps();
        var notifiedProperties = new List<string>();
        pkg.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != null) notifiedProperties.Add(e.PropertyName);
        };

        pkg.SetNextTaskDone("Extract");
        Assert.Contains(nameof(pkg.IsFullyCompleted), notifiedProperties);
    }
}
