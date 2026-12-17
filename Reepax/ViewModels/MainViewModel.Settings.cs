using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Audio;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Shortcuts;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;

namespace Reepax.ViewModels;

public partial class MainViewModel
{


    // =========================================================================
    // Connection Limits, Concurrent Downloads & Speed Limiter
    // =========================================================================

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

    [ObservableProperty]
    private double _speedLimitMBps = 0;

    [ObservableProperty]
    private string _speedLimitText = "0";

    partial void OnSpeedLimitMBpsChanged(double value)
    {
        long bytesPerSec = value > 0 ? (long)(value * 1024 * 1024) : 0;
        _settingsService.Settings.SpeedLimitMBps = value;
        _settingsService.Settings.SpeedLimitBytesPerSecond = bytesPerSec;
        _settingsService.SaveSettings();
        DownloadEngine.Instance.SetSpeedLimit(bytesPerSec);

        if (!TryParseSpeedLimit(_speedLimitText, out double currentTextVal) || Math.Abs(currentTextVal - value) > 0.0001)
        {
            _speedLimitText = value > 0 ? value.ToString("0.##", CultureInfo.CurrentCulture) : "0";
            OnPropertyChanged(nameof(SpeedLimitText));
        }
    }

    partial void OnSpeedLimitTextChanged(string value)
    {
        if (TryParseSpeedLimit(value, out double parsed))
        {
            if (Math.Abs(_speedLimitMBps - parsed) > 0.0001)
            {
                _speedLimitMBps = parsed;
                OnPropertyChanged(nameof(SpeedLimitMBps));
                long bytesPerSec = parsed > 0 ? (long)(parsed * 1024 * 1024) : 0;
                _settingsService.Settings.SpeedLimitMBps = parsed;
                _settingsService.Settings.SpeedLimitBytesPerSecond = bytesPerSec;
                _settingsService.SaveSettings();
                DownloadEngine.Instance.SetSpeedLimit(bytesPerSec);
            }
            else
            {
                long bytesPerSec = parsed > 0 ? (long)(parsed * 1024 * 1024) : 0;
                DownloadEngine.Instance.SetSpeedLimit(bytesPerSec);
            }
        }
    }

    [RelayCommand]
    public void IncrementSpeedLimit()
    {
        double current = SpeedLimitMBps;
        double next = Math.Floor(current) + 1;
        if (next < 0) next = 0;
        SpeedLimitMBps = next;
        SpeedLimitText = next > 0 ? next.ToString("0.##", CultureInfo.CurrentCulture) : "0";
    }

    [RelayCommand]
    public void DecrementSpeedLimit()
    {
        double current = SpeedLimitMBps;
        double next = Math.Ceiling(current) - 1;
        if (next < 0) next = 0;
        SpeedLimitMBps = next;
        SpeedLimitText = next > 0 ? next.ToString("0.##", CultureInfo.CurrentCulture) : "0";
    }

    public static bool TryParseSpeedLimit(string text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        string normalized = text.Trim().Replace(',', '.');
        if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double result))
        {
            if (result < 0) result = 0;
            value = Math.Round(result, 2);
            return true;
        }

        return false;
    }

    // =========================================================================
    // Storage Directories & Extraction Options
    // =========================================================================

    [ObservableProperty]
    private string _currentDownloadDirectory = string.Empty;

    partial void OnCurrentDownloadDirectoryChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && _settingsService.Settings.DefaultDownloadDirectory != value)
        {
            _settingsService.Settings.DefaultDownloadDirectory = value;
            _settingsService.SaveSettings();
        }
        UpdateDriveSpace(force: true);
    }

    [ObservableProperty]
    private string _appDataDirectoryPath = SettingsService.AppDataDirectory;

    [ObservableProperty]
    private bool _autoExtractArchives = false;

    [ObservableProperty]
    private bool _deleteArchiveAfterExtraction = false;

    [ObservableProperty]
    private bool _moveArchiveToRecycleBin = false;

    [ObservableProperty]
    private bool _lowResourceExtraction = false;

    [ObservableProperty]
    private bool _isLowResourceRecommended = false;

    [ObservableProperty]
    private string _driveStorageTypeDescription = string.Empty;

    [ObservableProperty]
    private bool _isDarkMode = true;

    partial void OnAutoExtractArchivesChanged(bool value)
    {
        _settingsService.Settings.AutoExtractArchives = value;
        if (!value)
        {
            LowResourceExtraction = false;
        }
        _settingsService.SaveSettings();
    }

    partial void OnDeleteArchiveAfterExtractionChanged(bool value)
    {
        if (value && MoveArchiveToRecycleBin)
        {
            MoveArchiveToRecycleBin = false;
        }
        _settingsService.Settings.DeleteArchiveAfterExtraction = value;
        _settingsService.SaveSettings();
    }

    partial void OnMoveArchiveToRecycleBinChanged(bool value)
    {
        if (value && DeleteArchiveAfterExtraction)
        {
            DeleteArchiveAfterExtraction = false;
        }
        _settingsService.Settings.MoveArchiveToRecycleBin = value;
        _settingsService.SaveSettings();
    }

    partial void OnLowResourceExtractionChanged(bool value)
    {
        _settingsService.Settings.LowResourceExtraction = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    private bool _autoPar2Repair = true;

    partial void OnAutoPar2RepairChanged(bool value)
    {
        _settingsService.Settings.AutoPar2Repair = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    private bool _deletePar2AfterExtraction = true;

    partial void OnDeletePar2AfterExtractionChanged(bool value)
    {
        _settingsService.Settings.DeletePar2AfterExtraction = value;
        _settingsService.SaveSettings();
    }

    // =========================================================================
    // Archive Passwords Management
    // =========================================================================

    private string _newArchivePasswordInput = string.Empty;
    public string NewArchivePasswordInput
    {
        get => _newArchivePasswordInput;
        set
        {
            if (SetProperty(ref _newArchivePasswordInput, value))
            {
                OnPropertyChanged(nameof(HasNewArchivePasswordInput));
                NotifyArchivePasswordAddState();
            }
        }
    }

    public bool HasNewArchivePasswordInput => !string.IsNullOrEmpty(_newArchivePasswordInput);
    public bool CanAddArchivePassword => HasNewArchivePasswordInput &&
        !ArchivePasswords.Contains(NewArchivePasswordInput, StringComparer.Ordinal) &&
        !_settingsService.ContainsArchivePassword(NewArchivePasswordInput);

    private bool _isArchivePasswordsExpanded = false;
    public bool IsArchivePasswordsExpanded
    {
        get => _isArchivePasswordsExpanded;
        set
        {
            if (SetProperty(ref _isArchivePasswordsExpanded, value))
            {
                if (_settingsService?.Settings != null)
                {
                    _settingsService.Settings.IsArchivePasswordsExpanded = value;
                    _settingsService.SaveSettings();
                }
            }
        }
    }

    private RelayCommand? _toggleArchivePasswordsExpandedCommand;
    public IRelayCommand ToggleArchivePasswordsExpandedCommand =>
        _toggleArchivePasswordsExpandedCommand ??= new RelayCommand(ToggleArchivePasswordsExpanded);

    public void ToggleArchivePasswordsExpanded()
    {
        IsArchivePasswordsExpanded = !IsArchivePasswordsExpanded;
    }

    public ObservableCollection<string> ArchivePasswords { get; } = new();
    public ObservableCollection<ArchivePasswordEntry> ArchivePasswordEntries { get; } = new();
    private readonly object _archivePasswordRefreshLock = new();
    private CoalescedDispatcherRefresh? _archivePasswordRefresh;

    private void InitializeArchivePasswords()
    {
        RefreshArchivePasswordEntries();
        _archivePasswordRefresh = new CoalescedDispatcherRefresh(() => SafeDispatch(RefreshArchivePasswordEntries),
            () => DownloadPersistenceService.IsTestEnvironment ? null : Application.Current?.Dispatcher);
        ArchivePasswords.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasArchivePasswords));
            OnPropertyChanged(nameof(ArchivePasswordsCount));
            NotifyArchivePasswordAddState();
        };
        var reference = new WeakReference<MainViewModel>(this);
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (reference.TryGetTarget(out var viewModel))
                viewModel._archivePasswordRefresh!.Request();
            else
                SettingsService.Instance.ArchivePasswordsChanged -= handler;
        };
        _settingsService.ArchivePasswordsChanged += handler;
    }

    private void RefreshArchivePasswordEntries()
    {
        lock (_archivePasswordRefreshLock)
        {
            var entries = _settingsService.GetArchivePasswordEntries();
            if (!ArchivePasswords.SequenceEqual(entries.Select(entry => entry.Password), StringComparer.Ordinal))
            {
                ArchivePasswords.Clear();
                foreach (var entry in entries) ArchivePasswords.Add(entry.Password);
            }
            if (!ArchivePasswordEntries.Select(entry => entry.Password).SequenceEqual(entries.Select(entry => entry.Password), StringComparer.Ordinal))
            {
                ArchivePasswordEntries.Clear();
                foreach (var entry in entries) ArchivePasswordEntries.Add(entry);
            }
            else
            {
                for (int index = 0; index < entries.Length; index++)
                {
                    ArchivePasswordEntries[index].AddedAt = entries[index].AddedAt;
                    ArchivePasswordEntries[index].UsageCount = entries[index].UsageCount;
                    ArchivePasswordEntries[index].SuccessCount = entries[index].SuccessCount;
                    ArchivePasswordEntries[index].RefreshDateText();
                }
            }
            OnPropertyChanged(nameof(HasArchivePasswords));
            OnPropertyChanged(nameof(ArchivePasswordsCount));
            NotifyArchivePasswordAddState();
        }
    }

    private void NotifyArchivePasswordAddState()
    {
        OnPropertyChanged(nameof(CanAddArchivePassword));
        _addArchivePasswordCommand?.NotifyCanExecuteChanged();
    }

    public bool HasArchivePasswords => ArchivePasswords.Count > 0;

    public int ArchivePasswordsCount => ArchivePasswords.Count;

    private RelayCommand? _addArchivePasswordCommand;
    public IRelayCommand AddArchivePasswordCommand =>
        _addArchivePasswordCommand ??= new RelayCommand(AddArchivePassword, () => CanAddArchivePassword);

    public void AddArchivePassword()
    {
        if (!CanAddArchivePassword)
            return;

        var pwd = NewArchivePasswordInput;
        if (!_settingsService.RememberArchivePassword(pwd)) return;
        RefreshArchivePasswordEntries();
        IsArchivePasswordsExpanded = true;
        NewArchivePasswordInput = string.Empty;
    }

    private RelayCommand<string?>? _removeArchivePasswordCommand;
    public IRelayCommand<string?> RemoveArchivePasswordCommand =>
        _removeArchivePasswordCommand ??= new RelayCommand<string?>(RemoveArchivePassword);

    public void RemoveArchivePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return;

        _settingsService.RemoveArchivePassword(password);
        RefreshArchivePasswordEntries();
    }

    private RelayCommand<string?>? _copyArchivePasswordCommand;
    public IRelayCommand<string?> CopyArchivePasswordCommand =>
        _copyArchivePasswordCommand ??= new RelayCommand<string?>(CopyArchivePassword);

    public void CopyArchivePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return;

        SafeSetClipboardText(password, Loc.Get("Settings_ArchivePasswords_Copied"));
    }

    partial void OnIsDarkModeChanged(bool value)
    {
        if (value != ThemeService.Instance.IsDarkMode)
        {
            _isDarkMode = ThemeService.Instance.IsDarkMode;
            OnPropertyChanged(nameof(IsDarkMode));
        }
    }



    [ObservableProperty]
    private bool _minimizeToTrayOnClose = false;

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        _settingsService.Settings.MinimizeToTrayOnClose = value;
        _settingsService.SaveSettings();
    }

    private bool _startWithWindows;
    private readonly Func<bool?> _readWindowsAutostart;
    private readonly Func<bool, bool> _setWindowsAutostart;

    [ObservableProperty]
    private bool _startWithWindowsChangeFailed;

    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (value == _startWithWindows) return;
            if (_setWindowsAutostart(value))
            {
                ApplyWindowsAutostartState(value);
                StartWithWindowsChangeFailed = false;
                return;
            }

            ApplyWindowsAutostartState(_readWindowsAutostart() ?? _startWithWindows);
            StartWithWindowsChangeFailed = true;
            // Refresh the checkbox after its two-way binding has finished updating the source.
            var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
            if (dispatcher is { HasShutdownStarted: false })
                _ = dispatcher.InvokeAsync(() => OnPropertyChanged(nameof(StartWithWindows)), DispatcherPriority.DataBind);
            else
                OnPropertyChanged(nameof(StartWithWindows));
        }
    }

    private void InitializeWindowsAutostart(bool saved)
    {
        // Refresh enabled registrations so they keep pointing at the current executable.
        bool registered = saved && _setWindowsAutostart(true);
        StartWithWindowsChangeFailed = saved && !registered;
        ApplyWindowsAutostartState(registered || (_readWindowsAutostart() ?? saved));
    }

    private void ApplyWindowsAutostartState(bool enabled)
    {
        if (_settingsService.Settings.StartWithWindows != enabled)
        {
            _settingsService.Settings.StartWithWindows = enabled;
            _settingsService.SaveSettings();
        }
        SetProperty(ref _startWithWindows, enabled, nameof(StartWithWindows));
    }

    [ObservableProperty]
    private bool _enableCompletionNotifications = false;

    partial void OnEnableCompletionNotificationsChanged(bool value)
    {
        _settingsService.Settings.EnableCompletionNotifications = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    private bool _enableCompletionSound = false;

    partial void OnEnableCompletionSoundChanged(bool value)
    {
        _settingsService.Settings.EnableCompletionSound = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(AreSoundEffectsEnabled));
    }

    [ObservableProperty]
    private CompletionSoundTrigger _completionSoundTrigger = CompletionSoundTrigger.EntirePackage;

    partial void OnCompletionSoundTriggerChanged(CompletionSoundTrigger value)
    {
        _settingsService.Settings.CompletionSoundTrigger = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(IsCompletionSoundEntirePackage));
        OnPropertyChanged(nameof(IsCompletionSoundIndividualFiles));
    }

    public bool IsCompletionSoundEntirePackage
    {
        get => CompletionSoundTrigger == CompletionSoundTrigger.EntirePackage;
        set
        {
            if (value && CompletionSoundTrigger != CompletionSoundTrigger.EntirePackage)
            {
                CompletionSoundTrigger = CompletionSoundTrigger.EntirePackage;
            }
        }
    }

    public bool IsCompletionSoundIndividualFiles
    {
        get => CompletionSoundTrigger == CompletionSoundTrigger.IndividualFiles;
        set
        {
            if (value && CompletionSoundTrigger != CompletionSoundTrigger.IndividualFiles)
            {
                CompletionSoundTrigger = CompletionSoundTrigger.IndividualFiles;
            }
        }
    }

    [ObservableProperty]
    private string _selectedCompletionSound = "sounds/1.wav";

    partial void OnSelectedCompletionSoundChanged(string value)
    {
        _settingsService.Settings.SelectedCompletionSound = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(SelectedCompletionSoundDisplayName));
    }

    [ObservableProperty]
    private bool _enableErrorSound = false;

    partial void OnEnableErrorSoundChanged(bool value)
    {
        _settingsService.Settings.EnableErrorSound = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(AreSoundEffectsEnabled));
    }

    [ObservableProperty]
    private string _selectedErrorSound = "sounds/1.wav";

    partial void OnSelectedErrorSoundChanged(string value)
    {
        _settingsService.Settings.SelectedErrorSound = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(SelectedErrorSoundDisplayName));
    }

    public bool AreSoundEffectsEnabled => EnableCompletionSound || EnableErrorSound;

    public string SelectedCompletionSoundDisplayName => FormatSoundDisplayName(SelectedCompletionSound);

    public string SelectedErrorSoundDisplayName => FormatSoundDisplayName(SelectedErrorSound);

    private static string FormatSoundDisplayName(string? soundFileName)
    {
        if (string.IsNullOrWhiteSpace(soundFileName)) return "Sound 1";
        string name = Path.GetFileNameWithoutExtension(soundFileName);
        return $"Sound {name}";
    }

    private int _completionSoundVolume = 80;
    public int CompletionSoundVolume
    {
        get => _completionSoundVolume;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _completionSoundVolume, clamped))
            {
                _settingsService.Settings.CompletionSoundVolume = clamped;
                _settingsService.SaveSettings();
            }
        }
    }

    private int _errorSoundVolume = 80;
    public int ErrorSoundVolume
    {
        get => _errorSoundVolume;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (SetProperty(ref _errorSoundVolume, clamped))
            {
                _settingsService.Settings.ErrorSoundVolume = clamped;
                _settingsService.SaveSettings();
            }
        }
    }

    public System.Collections.Generic.IReadOnlyList<SoundOption> SoundOptions => SoundCatalog.Default.Sounds;
    private static string[] AvailableCompletionSounds => AppSettings.ValidCompletionSounds;
    private static string[] AvailableErrorSounds => AppSettings.ValidErrorSounds;

    [RelayCommand]
    public void SelectAndPreviewCompletionSound(string? soundFileName)
    {
        if (string.IsNullOrWhiteSpace(soundFileName)) return;
        SelectedCompletionSound = soundFileName;
        AudioNotificationService.Instance.PlayPreview("sounds_done", soundFileName, CompletionSoundVolume);
    }

    [RelayCommand]
    public void SelectAndPreviewErrorSound(string? soundFileName)
    {
        if (string.IsNullOrWhiteSpace(soundFileName)) return;
        SelectedErrorSound = soundFileName;
        AudioNotificationService.Instance.PlayPreview("sounds_error", soundFileName, ErrorSoundVolume);
    }

    [RelayCommand]
    public void CycleCompletionSound(bool forward)
    {
        if (AvailableCompletionSounds.Length == 0) return;
        int currentIndex = Array.IndexOf(AvailableCompletionSounds, SelectedCompletionSound);
        if (currentIndex < 0) currentIndex = 0;
        int newIndex = forward
            ? (currentIndex + 1) % AvailableCompletionSounds.Length
            : (currentIndex - 1 + AvailableCompletionSounds.Length) % AvailableCompletionSounds.Length;

        SelectAndPreviewCompletionSound(AvailableCompletionSounds[newIndex]);
    }

    [RelayCommand]
    public void CycleErrorSound(bool forward)
    {
        if (AvailableErrorSounds.Length == 0) return;
        int currentIndex = Array.IndexOf(AvailableErrorSounds, SelectedErrorSound);
        if (currentIndex < 0) currentIndex = 0;
        int newIndex = forward
            ? (currentIndex + 1) % AvailableErrorSounds.Length
            : (currentIndex - 1 + AvailableErrorSounds.Length) % AvailableErrorSounds.Length;

        SelectAndPreviewErrorSound(AvailableErrorSounds[newIndex]);
    }

    [RelayCommand]
    public void PreviewCompletionVolumeSound()
    {
        string sound = !string.IsNullOrWhiteSpace(SelectedCompletionSound) ? SelectedCompletionSound : "sounds/1.wav";
        AudioNotificationService.Instance.PlayPreview("sounds_done", sound, CompletionSoundVolume, updateVolumeOnlyIfPlaying: true);
    }

    [RelayCommand]
    public void PreviewErrorVolumeSound()
    {
        string sound = !string.IsNullOrWhiteSpace(SelectedErrorSound) ? SelectedErrorSound : "sounds/1.wav";
        AudioNotificationService.Instance.PlayPreview("sounds_error", sound, ErrorSoundVolume, updateVolumeOnlyIfPlaying: true);
    }

    [RelayCommand]
    public void PreviewVolumeSound()
    {
        PreviewCompletionVolumeSound();
    }

    [ObservableProperty]
    private bool _autoCollapseCompletedPackages = true;

    partial void OnAutoCollapseCompletedPackagesChanged(bool value)
    {
        _settingsService.Settings.AutoCollapseCompletedPackages = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    private bool _enableFileLogging = false;

    partial void OnEnableFileLoggingChanged(bool value)
    {
        if (_settingsService?.Settings != null)
        {
            _settingsService.Settings.EnableFileLogging = value;
            _settingsService.SaveSettings();
        }
        AppLogger.IsLoggingEnabled = value;

        if (!value)
        {
            AppLogger.CleanupDisabledLogs();
        }
    }

    private bool _enableClipboardMonitor;
    public bool EnableClipboardMonitor
    {
        get => _enableClipboardMonitor;
        set
        {
            if (SetProperty(ref _enableClipboardMonitor, value))
            {
                if (_settingsService?.Settings != null)
                {
                    _settingsService.Settings.EnableClipboardMonitor = value;
                    if (!value) ClipboardMonitorService.Instance.CancelPendingRead();
                    _settingsService.SaveSettings();
                }
                OnPropertyChanged(nameof(ClipboardMonitorTooltip));
            }
        }
    }

    private IRelayCommand? _toggleClipboardMonitorCommand;
    public IRelayCommand ToggleClipboardMonitorCommand => _toggleClipboardMonitorCommand ??= new RelayCommand(ToggleClipboardMonitor);

    public void ToggleClipboardMonitor()
    {
        EnableClipboardMonitor = !EnableClipboardMonitor;
    }

    public string ClipboardMonitorTooltip => EnableClipboardMonitor
        ? Loc.Get("Toolbar_ClipboardMonitor_Active_ToolTip")
        : Loc.Get("Toolbar_ClipboardMonitor_Inactive_ToolTip");

    // =========================================================================
    // Post-Download Action (Auto-Shutdown, Sleep/Hibernate, Exit App)
    // =========================================================================

    public PostDownloadAction CurrentPostDownloadAction
    {
        get => PostDownloadActionService.Instance.CurrentAction;
        set
        {
            if (PostDownloadActionService.Instance.CurrentAction != value)
            {
                PostDownloadActionService.Instance.CurrentAction = value;
                OnPropertyChanged(nameof(CurrentPostDownloadAction));
                OnPropertyChanged(nameof(IsPostDownloadActionActive));
                OnPropertyChanged(nameof(PostDownloadActionTooltip));
                OnPropertyChanged(nameof(IsShutdownActionSelected));
                OnPropertyChanged(nameof(IsSleepActionSelected));
                OnPropertyChanged(nameof(IsExitAppActionSelected));
                OnPropertyChanged(nameof(IsNoneActionSelected));
            }
        }
    }

    public bool IsPostDownloadActionActive => CurrentPostDownloadAction != PostDownloadAction.None;

    public bool IsNoneActionSelected
    {
        get => CurrentPostDownloadAction == PostDownloadAction.None;
        set { if (value) CurrentPostDownloadAction = PostDownloadAction.None; }
    }

    public bool IsShutdownActionSelected
    {
        get => CurrentPostDownloadAction == PostDownloadAction.Shutdown;
        set { if (value) CurrentPostDownloadAction = PostDownloadAction.Shutdown; }
    }

    public bool IsSleepActionSelected
    {
        get => CurrentPostDownloadAction == PostDownloadAction.Sleep;
        set { if (value) CurrentPostDownloadAction = PostDownloadAction.Sleep; }
    }

    public bool IsExitAppActionSelected
    {
        get => CurrentPostDownloadAction == PostDownloadAction.ExitApp;
        set { if (value) CurrentPostDownloadAction = PostDownloadAction.ExitApp; }
    }

    public string PostDownloadActionTooltip => Loc.Format("PostDownload_Toolbar_Tooltip", PostDownloadActionService.Instance.GetActionDisplayName(CurrentPostDownloadAction));

    private bool _isPostDownloadCountdownActive;
    public bool IsPostDownloadCountdownActive
    {
        get => _isPostDownloadCountdownActive;
        set => SetProperty(ref _isPostDownloadCountdownActive, value);
    }

    private int _postDownloadRemainingSeconds;
    public int PostDownloadRemainingSeconds
    {
        get => _postDownloadRemainingSeconds;
        set => SetProperty(ref _postDownloadRemainingSeconds, value);
    }

    private string _postDownloadCountdownText = string.Empty;
    public string PostDownloadCountdownText
    {
        get => _postDownloadCountdownText;
        set => SetProperty(ref _postDownloadCountdownText, value);
    }

    [RelayCommand]
    public void SetPostDownloadAction(object? actionParam)
    {
        if (actionParam is PostDownloadAction action)
        {
            CurrentPostDownloadAction = action;
        }
        else if (actionParam is string actionStr && Enum.TryParse<PostDownloadAction>(actionStr, true, out var parsed))
        {
            CurrentPostDownloadAction = parsed;
        }
    }

    [RelayCommand]
    public void CyclePostDownloadAction()
    {
        CurrentPostDownloadAction = CurrentPostDownloadAction switch
        {
            PostDownloadAction.None => PostDownloadAction.Shutdown,
            PostDownloadAction.Shutdown => PostDownloadAction.Sleep,
            PostDownloadAction.Sleep => PostDownloadAction.ExitApp,
            PostDownloadAction.ExitApp => PostDownloadAction.None,
            _ => PostDownloadAction.None
        };
    }

    [RelayCommand]
    public void CancelPostDownloadCountdown()
    {
        PostDownloadActionService.Instance.CancelCountdown(manual: true);
    }

    // =========================================================================
    // Theming & Accent Color Palette
    // =========================================================================

    public const double DefaultAccentHue = 217.22;
    public const double DefaultAccentSaturation = 0.76;
    public const double DefaultAccentValue = 0.96;

    private bool _isUpdatingColorInternally;

    [ObservableProperty]
    private string _currentAccentColor = ThemeService.FixedAccentColorHex;

    [ObservableProperty]
    private Brush _currentAccentBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246));

    [ObservableProperty]
    private string _customAccentColorHex = ThemeService.FixedAccentColorHex;

    partial void OnCustomAccentColorHexChanged(string value)
    {
        if (_isUpdatingColorInternally) return;

        if (Helpers.ColorHelper.TryParseHex(value, out var color))
        {
            UpdateFromRgb(color.R, color.G, color.B, updateHexText: false);
        }
    }

    [ObservableProperty]
    private double _pickerHue = DefaultAccentHue;

    partial void OnPickerHueChanged(double value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromHsv(value, PickerSaturation, PickerValue);
    }

    [ObservableProperty]
    private double _pickerSaturation = DefaultAccentSaturation;

    partial void OnPickerSaturationChanged(double value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromHsv(PickerHue, value, PickerValue);
    }

    [ObservableProperty]
    private double _pickerValue = DefaultAccentValue;

    partial void OnPickerValueChanged(double value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromHsv(PickerHue, PickerSaturation, value);
    }

    [ObservableProperty]
    private Brush _pureHueBrush = new SolidColorBrush(Color.FromRgb(0, 102, 255));

    [ObservableProperty]
    private byte _colorR = 59;

    partial void OnColorRChanged(byte value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromRgb(value, ColorG, ColorB);
    }

    [ObservableProperty]
    private byte _colorG = 130;

    partial void OnColorGChanged(byte value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromRgb(ColorR, value, ColorB);
    }

    [ObservableProperty]
    private byte _colorB = 246;

    partial void OnColorBChanged(byte value)
    {
        if (_isUpdatingColorInternally) return;
        UpdateFromRgb(ColorR, ColorG, value);
    }

    [ObservableProperty]
    private bool _isColorPaletteOpen;

    [RelayCommand]
    public void ToggleColorPalette()
    {
        if (!CanCustomizeAccent) return;
        IsColorPaletteOpen = !IsColorPaletteOpen;
    }

    public void UpdateFromHsv(double hue, double saturation, double value, bool updateHexText = true, bool applyToTheme = true)
    {
        _isUpdatingColorInternally = true;
        try
        {
            PickerHue = Math.Clamp(hue, 0, 360);
            PickerSaturation = Math.Clamp(saturation, 0, 1);
            PickerValue = Math.Clamp(value, 0, 1);

            var color = Helpers.ColorHelper.FromHsv(PickerHue, PickerSaturation, PickerValue);
            var pureColor = Helpers.ColorHelper.FromHsv(PickerHue, 1.0, 1.0);

            ColorR = color.R;
            ColorG = color.G;
            ColorB = color.B;

            var hex = Helpers.ColorHelper.ToHex(color);
            CurrentAccentColor = hex;
            if (updateHexText)
            {
                CustomAccentColorHex = hex;
            }

            var pureBrush = new SolidColorBrush(pureColor);
            pureBrush.Freeze();
            PureHueBrush = pureBrush;

            var accentBrush = new SolidColorBrush(color);
            accentBrush.Freeze();
            CurrentAccentBrush = accentBrush;

            if (applyToTheme)
            {
                ThemeService.Instance.SetAccentColor(hex, save: true, hue: PickerHue, sat: PickerSaturation, val: PickerValue);
            }
        }
        finally
        {
            _isUpdatingColorInternally = false;
        }
    }

    public void UpdateFromRgb(byte r, byte g, byte b, bool updateHexText = true, bool applyToTheme = true)
    {
        _isUpdatingColorInternally = true;
        try
        {
            ColorR = r;
            ColorG = g;
            ColorB = b;

            var color = Color.FromRgb(r, g, b);
            Helpers.ColorHelper.ToHsv(color, PickerHue, out double h, out double s, out double v);

            PickerHue = Math.Clamp(h, 0, 360);
            PickerSaturation = Math.Clamp(s, 0, 1);
            PickerValue = Math.Clamp(v, 0, 1);

            var pureColor = Helpers.ColorHelper.FromHsv(PickerHue, 1.0, 1.0);
            var hex = Helpers.ColorHelper.ToHex(color);
            CurrentAccentColor = hex;
            if (updateHexText)
            {
                CustomAccentColorHex = hex;
            }

            var pureBrush = new SolidColorBrush(pureColor);
            pureBrush.Freeze();
            PureHueBrush = pureBrush;

            var accentBrush = new SolidColorBrush(color);
            accentBrush.Freeze();
            CurrentAccentBrush = accentBrush;

            if (applyToTheme)
            {
                ThemeService.Instance.SetAccentColor(hex, save: true, hue: PickerHue, sat: PickerSaturation, val: PickerValue);
            }
        }
        finally
        {
            _isUpdatingColorInternally = false;
        }
    }

    public void SyncAccentColorState(string hex)
    {
        var accent = ThemeService.Instance.GetAccentSettings(ThemeService.Instance.CurrentTheme.Id);
        if (string.Equals(hex, accent.Hex, StringComparison.OrdinalIgnoreCase) &&
            accent.Hue is >= 0 and <= 360 && accent.Saturation is >= 0 and <= 1 && accent.Value is >= 0 and <= 1 &&
            Helpers.ColorHelper.ToHex(Helpers.ColorHelper.FromHsv(accent.Hue.Value, accent.Saturation.Value, accent.Value.Value))
                .Equals(hex, StringComparison.OrdinalIgnoreCase))
        {
            UpdateFromHsv(accent.Hue.Value, accent.Saturation.Value, accent.Value.Value, applyToTheme: false);
            return;
        }
        if (Helpers.ColorHelper.TryParseHex(hex, out var color))
        {
            UpdateFromRgb(color.R, color.G, color.B, updateHexText: true, applyToTheme: false);
        }
        else
        {
            UpdateFromHsv(DefaultAccentHue, DefaultAccentSaturation, DefaultAccentValue, updateHexText: true, applyToTheme: false);
        }
    }

    [RelayCommand]
    public void SelectAccentColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Helpers.ColorHelper.TryParseHex(hex, out var color))
        {
            UpdateFromRgb(color.R, color.G, color.B);
        }
    }

    [RelayCommand]
    public void ResetAccentColor()
    {
        if (Helpers.ColorHelper.TryParseHex(ThemeService.Instance.CurrentTheme.AccentColor, out var defaultColor))
        {
            UpdateFromRgb(defaultColor.R, defaultColor.G, defaultColor.B);
        }
        else
        {
            UpdateFromRgb(59, 130, 246);
        }
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        IsDarkMode = ThemeService.Instance.IsDarkMode;
    }

    // =========================================================================
    // Settings Commands, Navigation & System Integration
    // =========================================================================

    [RelayCommand]
    public void SelectSettingsCategory(object? parameter)
    {
        if (parameter is SettingsCategory cat)
        {
            SelectedSettingsCategory = cat;
        }
        else if (parameter is string s && Enum.TryParse<SettingsCategory>(s, true, out var parsedCat))
        {
            SelectedSettingsCategory = parsedCat;
        }
        else if (parameter is string sIdx && int.TryParse(sIdx, out int idx))
        {
            if (Enum.IsDefined(typeof(SettingsCategory), idx))
            {
                SelectedSettingsCategory = (SettingsCategory)idx;
            }
        }
        else if (parameter is int intIdx)
        {
            if (Enum.IsDefined(typeof(SettingsCategory), intIdx))
            {
                SelectedSettingsCategory = (SettingsCategory)intIdx;
            }
        }
    }

    [RelayCommand]
    public async Task BrowseDownloadDirectory()
    {
        var currentDir = _settingsService.Settings.DefaultDownloadDirectory;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.Get("Dialog_SelectDefaultDownloadDirTitle"),
            InitialDirectory = Directory.Exists(currentDir) ? currentDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog() == true)
        {
            using var pathLease = await PackagePathOperationGate.Instance.EnterAsync();
            _settingsService.Settings.DefaultDownloadDirectory = dialog.FolderName;
            _settingsService.SaveSettings();
            CurrentDownloadDirectory = dialog.FolderName;
            StatusSummary = Loc.Format("Status_DownloadDirChanged", dialog.FolderName);
        }
    }

    [RelayCommand]
    public void CreateGameInstallFolderForPackage(DownloadPackage? package)
    {
        var pkg = package ?? SelectedPackage;
        if (pkg == null) return;

        var targetDir = GameInstallFolderService.CreateAndCopyGameInstallFolder(pkg, showNotification: true);
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            StatusSummary = Loc.Format("Status_GameInstallFolderCreated", targetDir);
        }
    }

    [RelayCommand]
    public void OpenDownloadDirectoryInExplorer()
    {
        try
        {
            var dir = _settingsService.Settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the download folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenDownloadFolder", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenSettingsFileInExplorer()
    {
        try
        {
            var file = Path.Combine(SettingsService.AppDataDirectory, "settings.json");
            if (File.Exists(file))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{file}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                OpenAppDataFolderInExplorer();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the configuration file", ex);
            StatusSummary = Loc.Format("Status_CannotOpenSettingsFile", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenAppDataFolderInExplorer()
    {
        try
        {
            var dir = SettingsService.AppDataDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the application data folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenAppDataFolder", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenLogsFolderInExplorer()
    {
        try
        {
            var dir = SettingsService.LogsDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{dir}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the logs folder", ex);
        }
    }

    [RelayCommand]
    public void OpenGitHubRepository()
    {
        OpenBrowserUrl("https://github.com/Biiitz/Reepax");
    }

    [RelayCommand]
    public void OpenGitHubReleases()
    {
        OpenBrowserUrl("https://github.com/Biiitz/Reepax/releases");
    }

    [RelayCommand]
    public void OpenGitHubIssues()
    {
        OpenBrowserUrl("https://github.com/Biiitz/Reepax/issues");
    }

    [RelayCommand]
    public void OpenGitHubContributing()
    {
        OpenBrowserUrl("https://github.com/Biiitz/Reepax/blob/main/CONTRIBUTING.md");
    }

    [RelayCommand]
    public void CopySystemDiagnosticInfo()
    {
        try
        {
            SafeSetClipboardText(BuildSystemDiagnosticInfo(), Loc.Get("About_DiagnosticCopied"));
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[MainViewModel] Could not copy diagnostics", ex);
        }
    }

    internal string BuildSystemDiagnosticInfo()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("### Reepax Diagnostic Information");
        sb.AppendLine($"- App Version: {AppVersion}");
        sb.AppendLine($"- OS: {OperatingSystemInfo}");
        sb.AppendLine($"- Architecture: {ArchitectureInfo}");
        sb.AppendLine($"- .NET Runtime: {DotNetRuntimeInfo}");
        sb.AppendLine("- Native Engine: reepax_adblock.dll (Rust x86_64)");
        sb.AppendLine("- Archive Engine: SharpCompress & par2 (Parchive 2.0)");
        sb.AppendLine($"- AppData Path: {AppDataFolderPath}");
        sb.AppendLine($"- Logs Path: {LogsFolderPath}");
        sb.AppendLine($"- Language: {LocalizationService.Instance.CurrentLanguage}");
        return DiagnosticPrivacy.Sanitize(sb.ToString());
    }

    private static void OpenBrowserUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the requested URL", ex);
        }
    }

    [RelayCommand]
    public void ToggleAutoExtractArchives()
    {
        AutoExtractArchives = !AutoExtractArchives;
    }

    [RelayCommand]
    public void ToggleDeleteArchiveAfterExtraction()
    {
        DeleteArchiveAfterExtraction = !DeleteArchiveAfterExtraction;
    }

    [RelayCommand]
    public void ToggleMoveArchiveToRecycleBin()
    {
        MoveArchiveToRecycleBin = !MoveArchiveToRecycleBin;
    }

    [RelayCommand]
    public void ToggleLowResourceExtraction()
    {
        LowResourceExtraction = !LowResourceExtraction;
    }

    // =========================================================================
    // General Toggles & Keyboard Shortcuts
    // =========================================================================

    [RelayCommand]
    public void ToggleMinimizeToTrayOnClose()
    {
        MinimizeToTrayOnClose = !MinimizeToTrayOnClose;
    }

    [RelayCommand]
    public void ToggleStartWithWindows()
    {
        StartWithWindows = !StartWithWindows;
    }

    [RelayCommand]
    public void ToggleCompletionNotifications()
    {
        EnableCompletionNotifications = !EnableCompletionNotifications;
    }

    [RelayCommand]
    public void ToggleCompletionSound()
    {
        EnableCompletionSound = !EnableCompletionSound;
    }

    [RelayCommand]
    public void ToggleErrorSound()
    {
        EnableErrorSound = !EnableErrorSound;
    }

    [RelayCommand]
    public void ToggleAutoCollapseCompletedPackages()
    {
        AutoCollapseCompletedPackages = !AutoCollapseCompletedPackages;
    }

    public KeyboardShortcutManager ShortcutManager => KeyboardShortcutManager.Instance;
    public ObservableCollection<KeyboardShortcut> Shortcuts => ShortcutManager.Shortcuts;

    [ObservableProperty]
    private KeyboardShortcut? _recordingShortcut;

    private bool IsShortcutPageActive => SelectedMainTab == AppMainTab.Settings &&
        SelectedSettingsCategory == SettingsCategory.Shortcuts;

    internal KeyboardShortcut? GetActiveRecordingShortcut()
    {
        if (RecordingShortcut == null) return null;
        if (IsShortcutPageActive && RecordingShortcut.IsRecording && Shortcuts.Contains(RecordingShortcut))
            return RecordingShortcut;
        CancelRecordingShortcut();
        return null;
    }

    [RelayCommand]
    public void StartRecordingShortcut(KeyboardShortcut? shortcut)
    {
        CancelRecordingShortcut();
        if (!IsShortcutPageActive || shortcut == null || !Shortcuts.Contains(shortcut)) return;
        foreach (var s in Shortcuts) s.IsRecording = false;
        shortcut.IsRecording = true;
        RecordingShortcut = shortcut;
    }

    [RelayCommand]
    public void CancelRecordingShortcut()
    {
        if (RecordingShortcut != null)
        {
            RecordingShortcut.IsRecording = false;
            RecordingShortcut = null;
        }
    }

    public void FinishRecordingShortcut(Key key, ModifierKeys modifiers)
    {
        if (GetActiveRecordingShortcut() is not { } shortcut) return;
        ShortcutManager.AssignGesture(shortcut, key, modifiers);
        CancelRecordingShortcut();
        SaveCustomShortcuts();
    }

    [RelayCommand]
    public void ResetShortcut(KeyboardShortcut? shortcut)
    {
        if (shortcut == null) return;
        if (ReferenceEquals(RecordingShortcut, shortcut)) CancelRecordingShortcut();
        ShortcutManager.AssignGesture(shortcut, shortcut.DefaultKey, shortcut.DefaultModifiers);
        SaveCustomShortcuts();
    }

    [RelayCommand]
    public void ResetAllShortcuts()
    {
        CancelRecordingShortcut();
        ShortcutManager.ResetAll();
        SaveCustomShortcuts();
    }

    internal AppRestartService RestartService { get; set; } = AppRestartService.Instance;

    [RelayCommand]
    public async Task RestartApplicationAsync()
    {
        if (await RestartService.TryRestartAsync() || Services.Verification.Par2RepairService.Instance.IsExitPending) return;

        string message = Loc.Get("Status_AppRestartFailed");
        StatusSummary = message;
        if (!DownloadPersistenceService.IsTestEnvironment)
            SafeInvoke(() => MessageBox.Show(message, Loc.Get("Dialog_ErrorTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    private void SaveCustomShortcuts()
    {
        _settingsService.Settings.CustomShortcuts = ShortcutManager.ExportCustomShortcuts();
        _settingsService.SaveSettings();
    }

    // =========================================================================
    // Contributors
    // =========================================================================

    public ObservableCollection<ContributorInfo> Contributors { get; } = new();

    public void InitializeContributors()
    {
        Contributors.Clear();
        Contributors.Add(new ContributorInfo
        {
            Username = "Biiitz",
            ProfileUrl = "https://github.com/Biiitz",
            HasCrown = true
        });
    }

    [RelayCommand]
    public void OpenContributorProfile(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            url = "https://github.com/Biiitz";
        }
        OpenBrowserUrl(url);
    }
}
