using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Download;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    private int _maxConcurrentDownloads = 2;

    [ObservableProperty]
    private string _maxConcurrentDownloadsText = "2";

    [ObservableProperty]
    private int _connectionsPerDownload = 1;

    [ObservableProperty]
    private string _connectionsPerDownloadText = "1";

    partial void OnConnectionsPerDownloadChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 20);
        if (_connectionsPerDownload != clamped)
        {
            _connectionsPerDownload = clamped;
        }
        if (_connectionsPerDownloadText != clamped.ToString())
        {
            ConnectionsPerDownloadText = clamped.ToString();
        }
        DownloadEngine.Instance.MaxConnectionsPerDownload = clamped;
        _settingsService.Settings.ConnectionsPerDownload = clamped;
        _settingsService.SaveSettings();
    }

    partial void OnConnectionsPerDownloadTextChanged(string value)
    {
        if (int.TryParse(value.Trim(), out int parsed))
        {
            int clamped = Math.Clamp(parsed, 1, 20);
            if (parsed > 20 || parsed < 1)
            {
                // Snap directly to 20 (or 1) if user types higher/lower
                ConnectionsPerDownload = clamped;
                ConnectionsPerDownloadText = clamped.ToString();
                return;
            }

            if (_connectionsPerDownload != clamped)
            {
                ConnectionsPerDownload = clamped;
            }
        }
    }

    [RelayCommand]
    public void IncrementConnections()
    {
        if (ConnectionsPerDownload < 20)
        {
            ConnectionsPerDownload++;
        }
        else
        {
            ConnectionsPerDownloadText = "20";
        }
    }

    [RelayCommand]
    public void DecrementConnections()
    {
        if (ConnectionsPerDownload > 1)
        {
            ConnectionsPerDownload--;
        }
        else
        {
            ConnectionsPerDownloadText = "1";
        }
    }

    partial void OnMaxConcurrentDownloadsChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 10);
        if (_maxConcurrentDownloads != clamped)
        {
            _maxConcurrentDownloads = clamped;
        }
        if (_maxConcurrentDownloadsText != clamped.ToString())
        {
            MaxConcurrentDownloadsText = clamped.ToString();
        }
        _queueManager.MaxConcurrentDownloads = clamped;
        _settingsService.Settings.MaxConcurrentBackgroundDownloads = clamped;
        _settingsService.SaveSettings();
        if (IsQueueRunning)
        {
            StatusSummary = $"Queue aktiv (Max {clamped} zeitgleiche Downloads)";
            _queueManager.ProcessQueue();
        }
        RecalculateGlobalStats();
    }

    partial void OnMaxConcurrentDownloadsTextChanged(string value)
    {
        if (int.TryParse(value.Trim(), out int parsed))
        {
            int clamped = Math.Clamp(parsed, 1, 10);
            if (parsed > 10 || parsed < 1)
            {
                // Snap directly to 10 (or 1) if user types higher/lower
                MaxConcurrentDownloads = clamped;
                MaxConcurrentDownloadsText = clamped.ToString();
                return;
            }

            if (_maxConcurrentDownloads != clamped)
            {
                MaxConcurrentDownloads = clamped;
            }
        }
    }

    [RelayCommand]
    public void IncrementMaxDownloads()
    {
        if (MaxConcurrentDownloads < 10)
        {
            MaxConcurrentDownloads++;
        }
        else
        {
            MaxConcurrentDownloadsText = "10";
        }
    }

    [RelayCommand]
    public void DecrementMaxDownloads()
    {
        if (MaxConcurrentDownloads > 1)
        {
            MaxConcurrentDownloads--;
        }
        else
        {
            MaxConcurrentDownloadsText = "1";
        }
    }

    private double _speedLimitMBps;
    public double SpeedLimitMBps
    {
        get => _speedLimitMBps;
        set
        {
            if (!AppSettings.TryNormalizeSpeedLimit(value, out var normalized)) return;
            ApplySpeedLimit(normalized);
            SpeedLimitText = FormatSpeedLimit();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpeedLimitError))]
    private string _speedLimitText = "0";

    public bool HasSpeedLimitError => !TryParseSpeedLimit(SpeedLimitText, out _);

    private string FormatSpeedLimit() => SpeedLimitMBps.ToString("0.##", CultureInfo.CurrentCulture);

    internal void RestoreInvalidSpeedLimit()
    {
        if (HasSpeedLimitError) SpeedLimitText = FormatSpeedLimit();
    }

    partial void OnSpeedLimitTextChanged(string value)
    {
        // Keep the user's decimal separator and unfinished input while typing.
        if (TryParseSpeedLimit(value, out var parsed) && parsed != SpeedLimitMBps)
            ApplySpeedLimit(parsed);
    }

    private void ApplySpeedLimit(double value)
    {
        long bytes = checked((long)(value * AppSettings.BytesPerMegabyte));
        SetProperty(ref _speedLimitMBps, value, nameof(SpeedLimitMBps));
        var settings = _settingsService.Settings;
        if (settings.SpeedLimitMBps != value || settings.SpeedLimitBytesPerSecond != bytes)
        {
            settings.SpeedLimitMBps = value;
            settings.SpeedLimitBytesPerSecond = bytes;
            _settingsService.SaveSettings();
        }
        if (DownloadEngine.Instance.CurrentSpeedLimit != bytes)
            DownloadEngine.Instance.SetSpeedLimit(bytes);
    }

    [RelayCommand]
    public void IncrementSpeedLimit()
    {
        SpeedLimitMBps = Math.Floor(SpeedLimitMBps) + 1;
    }

    [RelayCommand]
    public void DecrementSpeedLimit()
    {
        SpeedLimitMBps = Math.Ceiling(SpeedLimitMBps) - 1;
    }

    public static bool TryParseSpeedLimit(string text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;

        string normalized = text.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            AppSettings.TryNormalizeSpeedLimit(parsed, out value);
    }
}
