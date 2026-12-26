using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    private readonly Func<string, (string Name, long FreeBytes, long TotalBytes)?> _readDriveSpace;

    // DriveInfo query (Win32) at most every 5 seconds; 0 = not queried yet
    private const long DriveSpaceQueryIntervalMs = 5000;
    private long _lastDriveSpaceQueryTicks;
    private string? _measuredDriveRoot;

    [ObservableProperty]
    private string _driveName = "C:";

    [ObservableProperty]
    private long _freeDiskSpaceBytes;

    [ObservableProperty]
    private long _totalDiskSpaceBytes;

    [ObservableProperty]
    private string _freeDiskSpaceText = "Speicherplatz wird berechnet...";

    [ObservableProperty]
    private long _totalRequiredDiskSpaceBytes;

    [ObservableProperty]
    private string _totalRequiredDiskSpaceText = "0 B";

    [ObservableProperty]
    private bool _isDiskSpaceWarning;

    [ObservableProperty]
    private string _diskSpaceWarningMessage = string.Empty;

    private static (string Name, long FreeBytes, long TotalBytes)? ReadDriveSpace(string root)
    {
        var drive = new DriveInfo(root);
        return drive.IsReady ? (drive.Name.TrimEnd('\\'), drive.AvailableFreeSpace, drive.TotalSize) : null;
    }

    public void UpdateDriveSpace(bool force = false) => UpdateDriveSpace(Packages.ToArray(), force);

    private void UpdateDriveSpace(DownloadPackage[] packages, bool force)
    {
        // Cache capacity only. Download targets and their remaining space can change between queries.
        var nowTicks = Environment.TickCount64;
        if (force || _lastDriveSpaceQueryTicks == 0 || nowTicks - _lastDriveSpaceQueryTicks >= DriveSpaceQueryIntervalMs)
        {
            _lastDriveSpaceQueryTicks = nowTicks;
            _measuredDriveRoot = null;
            try
            {
                var targetDir = !string.IsNullOrWhiteSpace(CurrentDownloadDirectory)
                    ? CurrentDownloadDirectory
                    : _settingsService.Settings.DefaultDownloadDirectory;

                if (string.IsNullOrWhiteSpace(targetDir))
                {
                    targetDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                var fullPath = Path.GetFullPath(targetDir);
                var root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrWhiteSpace(root) && (root.StartsWith(@"\\") || root.StartsWith("//")))
                {
                    DriveName = root.TrimEnd('\\', '/');
                    FreeDiskSpaceBytes = 0;
                    TotalDiskSpaceBytes = 0;
                    FreeDiskSpaceText = Loc.Format("DiskSpace_NetworkDriveUnc", DriveName);
                }
                else if (!string.IsNullOrWhiteSpace(root))
                {
                    try
                    {
                        if (_readDriveSpace(root) is { } driveSpace)
                        {
                            _measuredDriveRoot = root.TrimEnd('\\', '/');
                            DriveName = driveSpace.Name;
                            FreeDiskSpaceBytes = driveSpace.FreeBytes;
                            TotalDiskSpaceBytes = driveSpace.TotalBytes;
                            FreeDiskSpaceText = Loc.Format("DiskSpace_FreeTotal", DriveName, FormatBytes(FreeDiskSpaceBytes), FormatBytes(TotalDiskSpaceBytes));
                        }
                        else
                        {
                            DriveName = root.TrimEnd('\\');
                            FreeDiskSpaceBytes = 0;
                            TotalDiskSpaceBytes = 0;
                            FreeDiskSpaceText = Loc.Format("DiskSpace_NotReady", DriveName);
                        }
                    }
                    catch (ArgumentException)
                    {
                        DriveName = root.TrimEnd('\\');
                        FreeDiskSpaceBytes = 0;
                        TotalDiskSpaceBytes = 0;
                        FreeDiskSpaceText = Loc.Format("DiskSpace_NetworkDrive", DriveName);
                    }
                }

                IsLowResourceRecommended = DriveHardwareDetector.IsLowResourceRecommended(targetDir);
                DriveStorageTypeDescription = DriveHardwareDetector.GetDriveStorageDescription(targetDir);
            }
            catch
            {
                _measuredDriveRoot = null;
                DriveName = "C:";
                FreeDiskSpaceBytes = 0;
                TotalDiskSpaceBytes = 0;
                FreeDiskSpaceText = Loc.Get("DiskSpace_Unknown");
            }
        }

        TotalRequiredDiskSpaceBytes = TotalBytes * 3;
        TotalRequiredDiskSpaceText = FormatBytes(TotalRequiredDiskSpaceBytes);

        long needed = _measuredDriveRoot == null ? 0 : PendingDownloadBytes(packages, _measuredDriveRoot);
        if (needed > FreeDiskSpaceBytes)
        {
            IsDiskSpaceWarning = true;
            DiskSpaceWarningMessage = Loc.Format("DiskSpace_WarningInsufficient", DriveName, FormatBytes(needed), FormatBytes(FreeDiskSpaceBytes));
        }
        else if (needed > 0 && FreeDiskSpaceBytes < 5L * 1024 * 1024 * 1024)
        {
            IsDiskSpaceWarning = true;
            DiskSpaceWarningMessage = Loc.Format("DiskSpace_WarningLowSpace", DriveName, FormatBytes(FreeDiskSpaceBytes));
        }
        else
        {
            IsDiskSpaceWarning = false;
            DiskSpaceWarningMessage = string.Empty;
        }
    }

    private static long PendingDownloadBytes(DownloadPackage[] packages, string driveRoot)
    {
        long needed = 0;
        foreach (var package in packages)
        {
            if (!package.IsEnabled) continue;
            var items = package.ItemsSnapshot;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.IsEnabled || item.Status == DownloadStatus.Completed || item.PendingVerification != null)
                    continue;

                long occupied = Math.Max(0, item.PartFileLength ?? item.DownloadedBytes);
                long total = item.TotalBytes;
                if (total <= occupied) continue;

                // Relative file names inherit the package directory, then the displayed default.
                var root = Path.GetPathRoot(item.SaveFilePath.AsSpan());
                if (root.IsEmpty) root = Path.GetPathRoot(package.SaveDirectory.AsSpan());
                if (!root.IsEmpty && !root.TrimEnd("\\/").Equals(driveRoot, StringComparison.OrdinalIgnoreCase))
                    continue;

                long remaining = total - occupied;
                if (remaining > long.MaxValue - needed) return long.MaxValue;
                needed += remaining;
            }
        }
        return needed;
    }
}
