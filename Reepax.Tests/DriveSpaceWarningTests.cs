using System.IO;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class DriveSpaceWarningTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly string _directory = SettingsService.Instance.Settings.DefaultDownloadDirectory;
    private readonly DownloadPackage[] _previous = QueueManager.Instance.Packages.ToArray();
    private readonly string _root = Path.GetPathRoot(Path.GetTempPath())!;
    private readonly string _other;
    private readonly MainViewModel _model;
    private readonly List<string> _queries = [];
    private long? _free = 8 * GiB;

    public DriveSpaceWarningTests()
    {
        _other = _root.Equals(@"D:\", StringComparison.OrdinalIgnoreCase) ? @"E:\" : @"D:\";
        QueueManager.Instance.Packages.Clear();
        SettingsService.Instance.Settings.DefaultDownloadDirectory = Path.GetTempPath();
        _model = new MainViewModel(root =>
        {
            _queries.Add(root);
            return _free.HasValue ? (root.TrimEnd('\\'), _free.Value, 64 * GiB) : null;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompletedDownloads_NeverRequireSpaceAgain(bool local)
    {
        var package = AddPackage(local ? _root : _other);
        package.Items.Add(new DownloadItem { Status = DownloadStatus.Completed, TotalBytes = 12 * GiB, DownloadedBytes = 12 * GiB });
        _model.RecalculateGlobalStats();
        Assert.Equal(12 * GiB, _model.TotalBytes);
        Assert.Equal(12 * GiB, _model.DownloadedBytes);
        Assert.Equal(100, _model.OverallProgressPercentage);
        Assert.False(_model.IsDiskSpaceWarning);
        Assert.Empty(_model.DiskSpaceWarningMessage);
        Assert.Equal(_root, Assert.Single(_queries));
    }

    [Fact]
    public void MixedTargets_OnlyCountRemainingEnabledBytesOnDisplayedDrive()
    {
        var package = AddPackage(_other);
        var local = new DownloadItem { SaveFilePath = _root.ToLowerInvariant() + "local.bin", TotalBytes = 12 * GiB,
            DownloadedBytes = 4 * GiB, Status = DownloadStatus.Paused };
        package.Items.Add(local);
        package.Items.Add(new DownloadItem { TotalBytes = 11 * GiB, DownloadedBytes = GiB, SaveFilePath = "remote.bin" });
        package.Items.Add(new DownloadItem { TotalBytes = 12 * GiB, SaveFilePath = @"\\example.test\share\file.bin" });
        var sameDrive = AddPackage(_root);
        sameDrive.Items.Add(new DownloadItem { TotalBytes = 20 * GiB, IsEnabled = false });
        sameDrive.Items.Add(new DownloadItem { TotalBytes = 6 * GiB, Status = DownloadStatus.Completed, DownloadedBytes = 6 * GiB });
        var disabled = AddPackage(_root);
        disabled.Items.Add(new DownloadItem { TotalBytes = 13 * GiB });
        disabled.IsEnabled = false;

        _model.RecalculateGlobalStats();
        Assert.Equal(41 * GiB, _model.TotalBytes);
        Assert.Equal(11 * GiB, _model.DownloadedBytes);
        Assert.False(_model.IsDiskSpaceWarning);

        var extra = new DownloadItem { TotalBytes = 2 * GiB, DownloadedBytes = GiB, SaveFilePath = "extra.bin" };
        sameDrive.Items.Add(extra);
        _model.RecalculateGlobalStats();
        Assert.True(_model.IsDiskSpaceWarning);
        Assert.Equal(Loc.Format("DiskSpace_WarningInsufficient", _model.DriveName, "9 GB", "8 GB"), _model.DiskSpaceWarningMessage);

        local.SaveFilePath = _other + "moved.bin";
        _model.RecalculateGlobalStats();
        Assert.False(_model.IsDiskSpaceWarning);
        Assert.Empty(_model.DiskSpaceWarningMessage);
        Assert.Equal(_root, Assert.Single(_queries));

        _model.CurrentDownloadDirectory = _other;
        Assert.Equal(_other, _queries.Last());
        Assert.Equal(2, _queries.Count);
        Assert.Equal(Loc.Format("DiskSpace_WarningInsufficient", _model.DriveName, "18 GB", "8 GB"), _model.DiskSpaceWarningMessage);
    }

    [Fact]
    public void FilteredList_HiddenDownloadsStillUpdateGlobalProgressAndDriveWarnings()
    {
        var visible = AddPackage(_root);
        visible.Items.Add(new DownloadItem { FileName = "visible.bin", Status = DownloadStatus.Paused,
            TotalBytes = 4 * GiB, DownloadedBytes = 2 * GiB });
        var hidden = new DownloadItem { FileName = "hidden.bin", Status = DownloadStatus.Paused,
            TotalBytes = 12 * GiB, DownloadedBytes = 4 * GiB };
        AddPackage(_root).Items.Add(hidden);
        var previousFilter = _model.SelectedStatusFilter;
        try
        {
            _model.SelectedStatusFilter = DownloadStatusFilter.All;
            _model.SearchFilterText = "visible.bin";
            _model.RecalculateGlobalStats();

            Assert.Same(visible, Assert.Single(_model.RootPackages));
            Assert.Equal(2, _model.TotalDownloadsCount);
            Assert.Equal(16 * GiB, _model.TotalBytes);
            Assert.Equal(6 * GiB, _model.DownloadedBytes);
            Assert.Equal(37.5, _model.OverallProgressPercentage);
            Assert.True(_model.IsDiskSpaceWarning);
            Assert.Equal(Loc.Format("DiskSpace_WarningInsufficient", _model.DriveName, "10 GB", "8 GB"),
                _model.DiskSpaceWarningMessage);

            hidden.DownloadedBytes = 6 * GiB;
            _model.RecalculateGlobalStats();

            Assert.Same(visible, Assert.Single(_model.RootPackages));
            Assert.Equal(8 * GiB, _model.DownloadedBytes);
            Assert.Equal(50, _model.OverallProgressPercentage);
            Assert.False(_model.IsDiskSpaceWarning);
            Assert.Empty(_model.DiskSpaceWarningMessage);
        }
        finally
        {
            _model.SearchFilterText = string.Empty;
            _model.SelectedStatusFilter = previousFilter;
        }
    }

    [Fact]
    public void CapacityRefresh_ClearsLowSpaceWarningAtFiveGiBWithoutChangingProgress()
    {
        var package = AddPackage(_root);
        package.Items.Add(new DownloadItem { Status = DownloadStatus.Paused, TotalBytes = 2 * GiB, DownloadedBytes = GiB });
        _model.RecalculateGlobalStats();
        var warnings = new List<bool>();
        void RecordWarning(object? sender, System.ComponentModel.PropertyChangedEventArgs change)
        {
            if (change.PropertyName == nameof(MainViewModel.IsDiskSpaceWarning))
                warnings.Add(_model.IsDiskSpaceWarning);
        }

        _model.PropertyChanged += RecordWarning;
        try
        {
            _free = 4 * GiB;
            _model.UpdateDriveSpace(force: true);
            Assert.Equal(Loc.Format("DiskSpace_WarningLowSpace", _model.DriveName, "4 GB"), _model.DiskSpaceWarningMessage);

            _free = 5 * GiB;
            _model.UpdateDriveSpace(force: true);
        }
        finally
        {
            _model.PropertyChanged -= RecordWarning;
        }

        Assert.Equal(new[] { true, false }, warnings);
        Assert.Empty(_model.DiskSpaceWarningMessage);
        Assert.Equal(5 * GiB, _model.FreeDiskSpaceBytes);
        Assert.Equal(50, _model.OverallProgressPercentage);
    }

    [Fact]
    public void FullDrive_WarnsUntilWorkIsCompleteOrCapacityIsUnknown()
    {
        var package = AddPackage(_root);
        var item = new DownloadItem { TotalBytes = GiB, Status = DownloadStatus.Downloading };
        package.Items.Add(item);
        _model.RecalculateGlobalStats();
        _free = 0;
        _model.UpdateDriveSpace(force: true);
        Assert.True(_model.IsDiskSpaceWarning);
        Assert.Equal(Loc.Format("DiskSpace_WarningInsufficient", _model.DriveName, "1 GB", "0 B"), _model.DiskSpaceWarningMessage);
        _free = 2 * GiB;
        _model.UpdateDriveSpace(force: true);
        Assert.Equal(Loc.Format("DiskSpace_WarningLowSpace", _model.DriveName, "2 GB"), _model.DiskSpaceWarningMessage);
        item.DownloadedBytes = GiB;
        _model.RecalculateGlobalStats();
        Assert.False(_model.IsDiskSpaceWarning);
        item.DownloadedBytes = 0;
        _model.RecalculateGlobalStats();
        Assert.True(_model.IsDiskSpaceWarning);
        _free = null;
        _model.UpdateDriveSpace(force: true);
        Assert.False(_model.IsDiskSpaceWarning);
        Assert.Empty(_model.DiskSpaceWarningMessage);
        _model.CurrentDownloadDirectory = @"\\example.test\share";
        Assert.False(_model.IsDiskSpaceWarning);
        Assert.Equal(4, _queries.Count);
    }

    [Fact]
    public void PausedSegments_ReloadRetainsProgressWithoutChargingPreallocatedBytes()
    {
        var folder = Directory.CreateTempSubdirectory("DriveSpace_");
        try
        {
            string path = Path.Combine(folder.FullName, "sample.bin");
            byte[] data = [1, 2, 0, 0, 5, 0, 0, 0];
            File.WriteAllBytes(path + ".part", data);
            const string segments = """{"TotalBytes":8,"Segments":[{"Start":0,"End":3,"Done":2},{"Start":4,"End":7,"Done":1}]}""";
            File.WriteAllText(path + ".part.segments", segments);
            var package = AddPackage(folder.FullName);
            package.Items.Add(new DownloadItem { FileName = "sample.bin", SaveFilePath = path, TotalBytes = 8,
                Status = DownloadStatus.Downloading });
            PartialDownloadFixture.Bind(package.Items[0]);
            _free = 1;
            _model.UpdateDriveSpace(force: true);
            QueueManager.Instance.StopQueue(isExiting: true);
            CheckReservation();

            using var storage = new DownloadPersistenceService(Path.Combine(folder.FullName, "downloads.json"));
            storage.SaveDownloads(_model.Packages, sync: true);
            _model.Packages.Clear();
            _model.Packages.Add(Assert.Single(storage.LoadDownloads()));
            CheckReservation();
            Assert.Equal(data, File.ReadAllBytes(path + ".part"));
            Assert.Equal(segments, File.ReadAllText(path + ".part.segments"));
            Assert.Equal(2, _queries.Count);
        }
        finally { folder.Delete(true); }

        void CheckReservation()
        {
            _model.RecalculateGlobalStats();
            Assert.Equal(8, _model.TotalBytes);
            Assert.Equal(3, _model.DownloadedBytes);
            Assert.Equal(37.5, _model.OverallProgressPercentage);
            Assert.False(_model.IsDiskSpaceWarning);
        }
    }

    private DownloadPackage AddPackage(string directory)
    {
        var package = new DownloadPackage { IsCustomName = true, SaveDirectory = directory,
            AutoExtractArchives = false, AutoPar2Repair = false };
        _model.Packages.Add(package);
        return package;
    }

    public void Dispose()
    {
        _model.Packages.Clear();
        foreach (var package in _previous) _model.Packages.Add(package);
        SettingsService.Instance.Settings.DefaultDownloadDirectory = _directory;
    }
}
