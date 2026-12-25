using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Converters;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Navigation;
using Reepax.Services.Shortcuts;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Update;

namespace Reepax.ViewModels;

public enum AppMainTab
{
    Downloads,
    Settings
}

public enum SettingsCategory
{
    General,
    DownloadConnections,
    Notifications,
    Shortcuts,
    About
}

public partial class MainViewModel : ObservableObject
{
    private readonly QueueManager _queueManager = QueueManager.Instance;
    private readonly SettingsService _settingsService = SettingsService.Instance;
    private readonly Func<string, (string Name, long FreeBytes, long TotalBytes)?> _readDriveSpace;
    private readonly System.Windows.Threading.DispatcherTimer? _statsTimer;
    private readonly System.Windows.Threading.DispatcherTimer? _updateTimer;
    private int _lastCommandStateActiveCount = -1;
    private bool _lastCommandStateQueueRunning = false;
    private int _lastCommandStatePackageCount = -1;
    private bool _lastCommandStateCanPauseAll;
    private bool _lastCommandStateCanStartAll;
    private bool _lastCommandStateCanClearCompleted;
    private readonly SemaphoreSlim _metadataAnalysisGate = new(1, 1);
    private int _metadataAnalysisVersion;
    internal LinkMetadataResolverService MetadataResolver { get; set; } = LinkMetadataResolverService.Instance;
    private readonly NavigationHistoryManager _navManager = new();
    private bool _isApplyingNavigation = false;
    private bool _isReorderingPackages = false;

    public NavigationHistoryManager NavigationHistory => _navManager;
    public DownloadOverviewViewModel Overview { get; }

    [ObservableProperty]
    private bool _canGoBack;

    [ObservableProperty]
    private bool _canGoForward;

    public ObservableCollection<DownloadPackage> Packages => _queueManager.Packages;
    public ObservableCollection<DownloadPackage> RootPackages { get; } = new();
    internal bool IsDownloadDragInProgress { get; set; }

    [ObservableProperty]
    private string _searchFilterText = string.Empty;

    [ObservableProperty]
    private DownloadStatusFilter _selectedStatusFilter = DownloadStatusFilter.All;

    public bool HasSearchFilterText => !string.IsNullOrWhiteSpace(SearchFilterText);
    public bool IsStatusFilterActive => SelectedStatusFilter != DownloadStatusFilter.All;

    public string SelectedStatusFilterText => SelectedStatusFilter switch
    {
        DownloadStatusFilter.Running => Loc.Get("Filter_Running"),
        DownloadStatusFilter.Paused => Loc.Get("Filter_Paused"),
        DownloadStatusFilter.Completed => Loc.Get("Filter_Completed"),
        DownloadStatusFilter.Failed => Loc.Get("Filter_Failed"),
        _ => Loc.Get("Filter_All")
    };

    partial void OnSearchFilterTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchFilterText));
        RefreshRootPackages();
    }

    partial void OnSelectedStatusFilterChanged(DownloadStatusFilter value)
    {
        if (_settingsService.Settings.SelectedStatusFilter != value)
        {
            _settingsService.Settings.SelectedStatusFilter = value;
            _settingsService.RequestSaveSettings();
        }

        OnPropertyChanged(nameof(IsStatusFilterActive));
        OnPropertyChanged(nameof(SelectedStatusFilterText));
        RefreshRootPackages();
    }

    [RelayCommand]
    public void ClearSearchFilter()
    {
        SearchFilterText = string.Empty;
    }

    [RelayCommand]
    public void SetStatusFilter(object? parameter)
    {
        if (parameter is DownloadStatusFilter filter)
        {
            SelectedStatusFilter = filter;
        }
        else if (parameter is string filterStr && Enum.TryParse<DownloadStatusFilter>(filterStr, true, out var parsed))
        {
            SelectedStatusFilter = parsed;
        }
    }

    public bool HasDownloads => Packages.Count > 0;
    public bool IsDownloadsEmpty => Packages.Count == 0;

    public string WindowTitle => "Reepax";

    public string AppVersion => Services.Update.AppUpdateService.AppCurrentVersion;
    public string AppDisplayVersion => $"v{Services.Update.AppUpdateService.AppCurrentVersion}";
    public string OperatingSystemInfo => $"Windows 10 / 11 ({(Environment.Is64BitOperatingSystem ? "64-Bit" : "32-Bit")})";
    public string DotNetRuntimeInfo => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
    public string ArchitectureInfo => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString();
    public string AppDataFolderPath => SettingsService.AppDataDirectory;
    public string LogsFolderPath => SettingsService.LogsDirectory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenAddLinks))]
    [NotifyCanExecuteChangedFor(nameof(OpenAddLinksCommand))]
    private AppMainTab _selectedMainTab = AppMainTab.Downloads;

    partial void OnSelectedMainTabChanged(AppMainTab value)
    {
        CancelRecordingShortcut();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        ToggleExpandCollapseAllCommand.NotifyCanExecuteChanged();
        ExpandAllCommand.NotifyCanExecuteChanged();
        CollapseAllCommand.NotifyCanExecuteChanged();
        TogglePauseResumeCommand.NotifyCanExecuteChanged();
        StartAllCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();

        if (!_isApplyingNavigation)
        {
            _navManager.Record(new NavigationState(value, SelectedSettingsCategory));
            UpdateNavigationProperties();
        }
    }

    [ObservableProperty]
    private SettingsCategory _selectedSettingsCategory = SettingsCategory.General;

    partial void OnSelectedSettingsCategoryChanged(SettingsCategory value)
    {
        CancelRecordingShortcut();
        if (!_isApplyingNavigation && SelectedMainTab == AppMainTab.Settings)
        {
            _navManager.Record(new NavigationState(SelectedMainTab, value));
            UpdateNavigationProperties();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    public void GoBack()
    {
        var state = _navManager.GoBack();
        if (state != null)
        {
            ApplyNavigationState(state);
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    public void GoForward()
    {
        var state = _navManager.GoForward();
        if (state != null)
        {
            ApplyNavigationState(state);
        }
    }

    private void ApplyNavigationState(NavigationState state)
    {
        _isApplyingNavigation = true;
        try
        {
            SelectedSettingsCategory = state.SettingsCategory;
            SelectedMainTab = state.Tab;
        }
        finally
        {
            _isApplyingNavigation = false;
            UpdateNavigationProperties();
        }
    }

    private void UpdateNavigationProperties()
    {
        CanGoBack = _navManager.CanGoBack;
        CanGoForward = _navManager.CanGoForward;
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }


    [RelayCommand]
    public void SwitchToDownloadsTab()
    {
        SelectedMainTab = AppMainTab.Downloads;
    }

    [RelayCommand]
    public void SwitchToSettingsTab(object? category = null)
    {
        if (category is SettingsCategory cat)
        {
            SelectedSettingsCategory = cat;
        }
        else if (category is string catStr && Enum.TryParse<SettingsCategory>(catStr, true, out var parsedCat))
        {
            SelectedSettingsCategory = parsedCat;
        }
        SelectedMainTab = AppMainTab.Settings;
    }

    [RelayCommand]
    public void OpenDefaultDownloadFolder()
    {
        OpenDownloadDirectoryInExplorer();
    }

    [ObservableProperty]
    private bool _isQueueRunning;

    [ObservableProperty]
    private string _statusSummary = string.Empty;

    [ObservableProperty]
    private string _selectedLanguage = "en";

    public bool IsEnglishSelected
    {
        get => SelectedLanguage == "en";
        set { if (value) SelectedLanguage = "en"; }
    }

    public bool IsGermanSelected
    {
        get => SelectedLanguage == "de";
        set { if (value) SelectedLanguage = "de"; }
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        var normalized = value?.ToLowerInvariant().StartsWith("de") == true ? "de" : "en";
        if (_settingsService.Settings.Language != normalized)
        {
            _settingsService.Settings.Language = normalized;
            _settingsService.SaveSettings();
        }
        if (LocalizationService.Instance.CurrentLanguage != normalized)
        {
            LocalizationService.Instance.CurrentLanguage = normalized;
        }
        OnPropertyChanged(nameof(IsEnglishSelected));
        OnPropertyChanged(nameof(IsGermanSelected));
        UpdateStatusSummary();
        RefreshUpdateTooltip();
    }

    [RelayCommand]
    public void SetLanguage(string lang)
    {
        SelectedLanguage = lang;
    }

    public void UpdateStatusSummary()
    {
        StatusSummary = IsQueueRunning
            ? Loc.Format("Status_QueueActiveMax", MaxConcurrentDownloads)
            : Loc.Get("Status_QueuePaused");
    }

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    /// <summary>
    /// True while a blocking operation is running (e.g. web link extraction).
    /// Disables adding links, drag & drop, and toolbar actions during this time.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenAddLinks))]
    [NotifyCanExecuteChangedFor(nameof(OpenAddLinksCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyMessage = string.Empty;

    private WebPageExtractionProgress? _webPageExtractionProgress;

    private string _busyDisplayMessage = string.Empty;
    public string BusyDisplayMessage => _busyDisplayMessage;

    partial void OnBusyMessageChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            SetProperty(ref _busyDisplayMessage, value, nameof(BusyDisplayMessage));
    }

    [ObservableProperty]
    private bool _isAnalyzingMetadata;

    [ObservableProperty]
    private int _metadataAnalysisCompleted;

    [ObservableProperty]
    private int _metadataAnalysisTotal;

    [ObservableProperty]
    private long _totalBytes;

    [ObservableProperty]
    private long _downloadedBytes;

    [ObservableProperty]
    private double _overallProgressPercentage;

    [ObservableProperty]
    private double _overallSpeedBytesPerSecond;

    [ObservableProperty]
    private int _activeDownloadsCount;

    [ObservableProperty]
    private int _totalDownloadsCount;

    [ObservableProperty]
    private string _overallSpeedText = "0 B/s";

    [ObservableProperty]
    private string _overallActiveDownloadsText = "0/0 aktiv";

    [ObservableProperty]
    private string _overallProgressText = "Gesamt: 0%";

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

    // Connection limits, concurrent downloads, and speed limiter settings have been moved to MainViewModel.Settings.cs


    [ObservableProperty]
    private DownloadPackage? _selectedPackage;

    partial void OnSelectedPackageChanged(DownloadPackage? value)
    {
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty]
    private DownloadItem? _selectedItem;

    partial void OnSelectedItemChanged(DownloadItem? value)
    {
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    // TreeListView Column properties, sorting, slots, and widths are implemented in MainViewModel.Columns.cs


    // Application settings, themes, sounds, and archive passwords have been moved to MainViewModel.Settings.cs


    public MainViewModel() : this(readDriveSpace: null)
    {
    }

    internal MainViewModel(Func<string, (string Name, long FreeBytes, long TotalBytes)?>? readDriveSpace = null,
        Func<bool?>? readWindowsAutostart = null, Func<bool, bool>? setWindowsAutostart = null)
    {
        _readDriveSpace = readDriveSpace ?? ReadDriveSpace;
        _readWindowsAutostart = readWindowsAutostart ?? WindowsStartupService.ReadAutostart;
        _setWindowsAutostart = setWindowsAutostart ?? WindowsStartupService.SetAutostart;
        Overview = new DownloadOverviewViewModel(_settingsService, () => Packages, () => RootPackages);
        var settings = _settingsService.Settings;

        // Migrate/sanitize old legacy bloated defaults (from earlier versions) so all columns fit cleanly without overflow
        if (settings.ColWidthSavePath >= 160 && (settings.ColWidthChecksum >= 100 || settings.ColWidthActions >= 110))
        {
            settings.ColWidthName = DefaultColWidthName;
            settings.ColWidthHoster = DefaultColWidthHoster;
            settings.ColWidthSavePath = DefaultColWidthSavePath;
            settings.ColWidthSize = DefaultColWidthSize;
            settings.ColWidthProgress = DefaultColWidthProgress;
            settings.ColWidthSpeed = DefaultColWidthSpeed;
            settings.ColWidthEta = DefaultColWidthEta;
            settings.ColWidthStatus = DefaultColWidthStatus;
            settings.ColWidthAddedDate = DefaultColWidthAddedDate;
            settings.ColWidthCompletedDate = DefaultColWidthCompletedDate;
            settings.ColWidthChecksum = DefaultColWidthChecksum;
            settings.ColWidthActions = DefaultColWidthActions;
            _settingsService.SaveSettings();
        }

        // Migrate status column width if it is at the old narrow default of 95 or uninitialized
        if (settings.ColWidthStatus <= 0 || Math.Abs(settings.ColWidthStatus - 95.0) < 0.01)
        {
            settings.ColWidthStatus = DefaultColWidthStatus;
            _settingsService.SaveSettings();
        }

        if (settings.ColWidthDuration <= 0)
        {
            settings.ColWidthDuration = DefaultColWidthDuration;
            _settingsService.SaveSettings();
        }

        ColWidthName = settings.ColWidthName;
        ColWidthHoster = settings.ColWidthHoster;
        ColWidthSavePath = settings.ColWidthSavePath;
        ColWidthSize = settings.ColWidthSize;
        ColWidthProgress = settings.ColWidthProgress;
        ColWidthSpeed = settings.ColWidthSpeed;
        ColWidthEta = settings.ColWidthEta;
        ColWidthStatus = settings.ColWidthStatus;
        ColWidthDuration = settings.ColWidthDuration;
        ColWidthAddedDate = settings.ColWidthAddedDate;
        ColWidthCompletedDate = settings.ColWidthCompletedDate;
        ColWidthChecksum = settings.ColWidthChecksum;
        ColWidthActions = settings.ColWidthActions;

        ShowColName = settings.ShowColName;
        ShowColHoster = settings.ShowColHoster;
        ShowColSavePath = settings.ShowColSavePath;
        ShowColSize = settings.ShowColSize;
        ShowColProgress = settings.ShowColProgress;
        ShowColSpeed = settings.ShowColSpeed;
        ShowColEta = settings.ShowColEta;
        ShowColStatus = settings.ShowColStatus;
        ShowColDuration = settings.ShowColDuration;
        ShowColAddedDate = settings.ShowColAddedDate;
        ShowColCompletedDate = settings.ShowColCompletedDate;
        ShowColChecksum = settings.ShowColChecksum;
        ShowColActions = settings.ShowColActions;
        ColumnOrder = AppSettings.SanitizeColumnOrder(settings.ColumnOrder);
        NotifyColumnOrderChanges();
        NotifyDividerChanges();

        MaxConcurrentDownloads = Math.Clamp(settings.MaxConcurrentBackgroundDownloads > 0 ? settings.MaxConcurrentBackgroundDownloads : 2, 1, 10);
        MaxConcurrentDownloadsText = MaxConcurrentDownloads.ToString();
        _queueManager.MaxConcurrentDownloads = MaxConcurrentDownloads;
        ConnectionsPerDownload = Math.Clamp(settings.ConnectionsPerDownload > 0 ? settings.ConnectionsPerDownload : 1, 1, 20);
        ConnectionsPerDownloadText = ConnectionsPerDownload.ToString();
        DownloadEngine.Instance.MaxConnectionsPerDownload = ConnectionsPerDownload;
        SelectedStatusFilter = settings.SelectedStatusFilter;
        AutoExtractArchives = settings.AutoExtractArchives;
        DeleteArchiveAfterExtraction = settings.DeleteArchiveAfterExtraction;
        MoveArchiveToRecycleBin = settings.MoveArchiveToRecycleBin;
        AutoPar2Repair = settings.AutoPar2Repair;
        DeletePar2AfterExtraction = settings.DeletePar2AfterExtraction;

        InitializeArchivePasswords();
        IsArchivePasswordsExpanded = settings.IsArchivePasswordsExpanded;

        var targetDir = settings.DefaultDownloadDirectory;
        IsLowResourceRecommended = DriveHardwareDetector.IsLowResourceRecommended(targetDir);
        DriveStorageTypeDescription = DriveHardwareDetector.GetDriveStorageDescription(targetDir);

        DriveHardwareDetector.DriveTypeDetected += (letter, type) =>
        {
            SafeDispatch(() =>
            {
                var dir = !string.IsNullOrWhiteSpace(CurrentDownloadDirectory) ? CurrentDownloadDirectory : _settingsService.Settings.DefaultDownloadDirectory;
                IsLowResourceRecommended = DriveHardwareDetector.IsLowResourceRecommended(dir);
                DriveStorageTypeDescription = DriveHardwareDetector.GetDriveStorageDescription(dir);
            });
        };

        if (settings.LowResourceExtraction.HasValue)
        {
            LowResourceExtraction = settings.LowResourceExtraction.Value;
        }
        else
        {
            LowResourceExtraction = false;
            settings.LowResourceExtraction = false;
            _settingsService.SaveSettings();
        }

        _selectedThemeId = ThemeCatalog.Resolve(settings.ThemeId).Id;
        _isDarkMode = ThemeCatalog.Resolve(settings.ThemeId).IsDark;
        MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        _selectedPackageDoubleClickAction = NormalizePackageDoubleClickAction(settings.PackageDoubleClickAction);
        InitializeWindowsAutostart(settings.StartWithWindows);
        EnableCompletionNotifications = settings.EnableCompletionNotifications;
        EnableCompletionSound = settings.EnableCompletionSound;
        CompletionSoundTrigger = settings.CompletionSoundTrigger;
        SelectedCompletionSound = !string.IsNullOrWhiteSpace(settings.SelectedCompletionSound) ? settings.SelectedCompletionSound : "1.mp3";
        CompletionSoundVolume = Math.Clamp(settings.CompletionSoundVolume, 0, 100);
        EnableErrorSound = settings.EnableErrorSound;
        SelectedErrorSound = !string.IsNullOrWhiteSpace(settings.SelectedErrorSound) ? settings.SelectedErrorSound : "1.mp3";
        ErrorSoundVolume = Math.Clamp(settings.ErrorSoundVolume, 0, 100);
        AutoCollapseCompletedPackages = settings.AutoCollapseCompletedPackages;
        EnableFileLogging = settings.EnableFileLogging;
        AppLogger.IsLoggingEnabled = EnableFileLogging;
        EnableClipboardMonitor = settings.EnableClipboardMonitor;
        SelectedLanguage = settings.Language ?? "en";
        LocalizationService.Instance.CurrentLanguage = SelectedLanguage;
        CurrentDownloadDirectory = settings.DefaultDownloadDirectory;
        StatusSummary = Loc.Get("Status_ReadyDragDrop");

        var shortcutConflicts = ShortcutManager.LoadCustomShortcuts(settings.CustomShortcuts);
        if (shortcutConflicts.Count > 0)
        {
            var repairedShortcuts = new Dictionary<string, string>(settings.CustomShortcuts, settings.CustomShortcuts.Comparer);
            foreach (var shortcut in shortcutConflicts)
                repairedShortcuts[shortcut.Id] = shortcut.Serialize();
            settings.CustomShortcuts = repairedShortcuts;
            _settingsService.RequestSaveSettings();
        }

        LocalizationService.Instance.LanguageChanged += _ =>
        {
            UpdateStatusSummary();
            UpdateDriveSpace(force: true);
            DriveStorageTypeDescription = DriveHardwareDetector.GetDriveStorageDescription(CurrentDownloadDirectory);
            ShortcutManager.RefreshLocalization();
            OnPropertyChanged(nameof(SelectedStatusFilterText));
            OnPropertyChanged(nameof(ClipboardMonitorTooltip));
            OnPropertyChanged(nameof(SelectedPackageDoubleClickActionDisplayName));
            OnPropertyChanged(nameof(PostDownloadActionTooltip));
            SafeDispatch(() =>
            {
                RefreshArchivePasswordEntries();
                Overview.RefreshLanguage();
                if (IsAnalyzingMetadata)
                    BusyMessage = Loc.Format("Busy_AnalyzingMetadata", MetadataAnalysisCompleted, MetadataAnalysisTotal);
                else if (_webPageExtractionProgress is { } progress)
                    BusyMessage = progress.GetLocalizedText();
                foreach (var package in Packages.ToArray())
                {
                    package.RefreshLocalizedAggregateText();
                    foreach (var item in package.Items.ToArray())
                    {
                        item.RefreshLocalizedStatusMessage();
                        item.RefreshChecksumVerificationSummary();
                        item.RefreshDownloadFailure();
                    }
                }
            });
        };
        
        SpeedLimitMBps = settings.SpeedLimitMBps == 0 && settings.SpeedLimitBytesPerSecond > 0
            ? Math.Min(AppSettings.MaxSpeedLimitMBps, (double)settings.SpeedLimitBytesPerSecond / AppSettings.BytesPerMegabyte)
            : settings.SpeedLimitMBps;

        ThemeService.Instance.ThemeChanged += dark =>
        {
            SynchronizeThemeSelection();
            if (_isDarkMode != dark)
            {
                _isDarkMode = dark;
                OnPropertyChanged(nameof(IsDarkMode));
            }
            OnPropertyChanged(nameof(AutoExtractArchives));
            OnPropertyChanged(nameof(DeleteArchiveAfterExtraction));
        };

        SyncAccentColorState(ThemeService.Instance.GetAccentSettings(settings.ThemeId).Hex);

        ThemeService.Instance.AccentColorChanged += hex =>
        {
            if (!_isUpdatingColorInternally && !string.Equals(hex, CurrentAccentColor, StringComparison.OrdinalIgnoreCase))
            {
                SafeDispatch(() => SyncAccentColorState(hex));
            }
        };

        _queueManager.QueueStateChanged += isRunning =>
        {
            SafeDispatch(() =>
            {
                IsQueueRunning = isRunning;
                UpdateStatusSummary();
            });
        };

        // Global stats are handled by the 500 ms timer below without per-item progress subscription overhead.
        DownloadEngine.Instance.DownloadCompleted += item =>
        {
            SafeDispatch(() =>
            {
                RecalculateGlobalStats();
                StatusSummary = Loc.Format("Status_FileDownloadedSuccess", item.FileName);
            });
            if (_settingsService.Settings.CompletionSoundTrigger == CompletionSoundTrigger.IndividualFiles)
            {
                Services.Audio.AudioNotificationService.Instance.PlayCompletionSound();
            }
        };
        DownloadEngine.Instance.DownloadFailed += (item, ex) =>
        {
            SafeDispatch(() =>
            {
                RecalculateGlobalStats();
                StatusSummary = Loc.Format("Status_FileDownloadError", item.FileName, ex.Message);
            });
            Services.Audio.AudioNotificationService.Instance.PlayErrorSound();
        };

        // Setup timer for periodic stats refresh (300ms cadence)
        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _statsTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _statsTimer.Tick += (s, e) => RecalculateGlobalStats();
            _statsTimer.Start();
        }

        RefreshRootPackages();
        _queueManager.Packages.CollectionChanged += (s, e) =>
        {
            if (_isReorderingPackages) return;
            SafeDispatch(RefreshRootPackages);
        };

        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _ = CheckForUpdatesInBackgroundAsync();

            _updateTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromHours(1)
            };
            _updateTimer.Tick += (s, e) => _ = CheckForUpdatesInBackgroundAsync();
            _updateTimer.Start();
        }

        _navManager.Record(new NavigationState(SelectedMainTab, SelectedSettingsCategory));
        UpdateNavigationProperties();

        PostDownloadActionService.Instance.StateChanged += () =>
        {
            SafeDispatch(() =>
            {
                OnPropertyChanged(nameof(CurrentPostDownloadAction));
                OnPropertyChanged(nameof(IsPostDownloadActionActive));
                OnPropertyChanged(nameof(PostDownloadActionTooltip));
                OnPropertyChanged(nameof(IsShutdownActionSelected));
                OnPropertyChanged(nameof(IsSleepActionSelected));
                OnPropertyChanged(nameof(IsExitAppActionSelected));
                OnPropertyChanged(nameof(IsNoneActionSelected));
                IsPostDownloadCountdownActive = PostDownloadActionService.Instance.IsCountdownActive;
                PostDownloadRemainingSeconds = PostDownloadActionService.Instance.RemainingSeconds;
            });
        };

        PostDownloadActionService.Instance.CountdownTick += seconds =>
        {
            SafeDispatch(() =>
            {
                IsPostDownloadCountdownActive = true;
                PostDownloadRemainingSeconds = seconds;
                var actionName = PostDownloadActionService.Instance.GetActionDisplayName(PostDownloadActionService.Instance.CurrentAction);
                PostDownloadCountdownText = Loc.Format("PostDownload_Countdown_Banner", actionName, seconds);
                StatusSummary = Loc.Format("PostDownload_Countdown_Status", actionName, seconds);
            });
        };

        PostDownloadActionService.Instance.CountdownCancelled += manual =>
        {
            SafeDispatch(() =>
            {
                IsPostDownloadCountdownActive = false;
                PostDownloadRemainingSeconds = 0;
                if (manual)
                {
                    StatusSummary = Loc.Get("PostDownload_Countdown_Cancelled");
                }
            });
        };

        PostDownloadActionService.Instance.CountdownFinished += () =>
        {
            SafeDispatch(() =>
            {
                IsPostDownloadCountdownActive = false;
                PostDownloadRemainingSeconds = 0;
            });
        };

        InitializeContributors();
        foreach (var package in Packages.Where(package => !package.IsCustomName &&
            !package.IsExtracted && !package.RequiresRecoveredPathConfirmation && PackageGrouper.IsSupplementaryComponentName(package.Name)))
        {
            if (!IsPackageBusyForPathChange(package))
                LinkMetadataResolverService.TryUpdatePackageName(package);
        }
    }

    // Settings commands, directory browsers, and diagnostic actions have been moved to MainViewModel.Settings.cs



    public bool CanStartAll
    {
        get
        {
            if (SelectedMainTab != AppMainTab.Downloads) return false;
            foreach (var p in Packages)
            {
                if (p.TryGetItemCounts(out var counts))
                {
                    if (counts.CanStart(_queueManager.IsRunning, IsQueueRunning)) return true;
                    continue;
                }
                foreach (var i in p.Items)
                {
                    if (i.IsEnabled &&
                        (i.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Aborted ||
                         (!_queueManager.IsRunning && i.Status is DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
                             DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha) ||
                         (i.Status != DownloadStatus.Completed &&
                          i.Status != DownloadStatus.Downloading &&
                          i.Status != DownloadStatus.InBrowser &&
                          i.Status != DownloadStatus.SolvingCaptcha &&
                          (i.Status != DownloadStatus.Queued || !IsQueueRunning))))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public bool CanPauseAll
    {
        get
        {
            if (SelectedMainTab != AppMainTab.Downloads || Packages.Count == 0) return false;
            foreach (var p in Packages)
            {
                if (p.TryGetItemCounts(out var counts))
                {
                    if (counts.PausableDownload || (_queueManager.IsRunning && p.IsEnabled && counts.PausableQueued)) return true;
                    continue;
                }
                foreach (var i in p.Items)
                {
                    if (i.IsUnavailableForProcessing) continue;
                    if (i.Status == DownloadStatus.Downloading ||
                        (_queueManager.IsRunning && p.IsEnabled && i.IsEnabled &&
                         i.Status is DownloadStatus.Queued or DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
                             DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.WaitingForBrowser))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public bool CanClearCompleted => SelectedMainTab == AppMainTab.Downloads && !IsRemovalInProgress &&
        Packages.Any(package => GetClearableItems(package).Any());

    private static IEnumerable<DownloadItem> GetClearableItems(DownloadPackage package)
    {
        if (package.TryGetItemCounts(out var counts) && !counts.HasCompleted) return [];

        var extractor = ArchiveExtractionService.Instance;
        var repair = Services.Verification.Par2RepairService.Instance;
        if (package.RequiresArchivePassword || package.HasPendingArchiveCleanup ||
            package.IsExtracting || package.IsExtractionPaused || extractor.IsPackageExtracting(package.Id) ||
            repair.IsPackageRepairing(package.Id) || package.NextTaskSteps.Any(step => step.State != NextTaskStepState.Done))
            return [];
        if (package.AutoExtractArchives && !package.IsExtracted && package.NextTaskSteps.Count == 0 &&
            (extractor.HasExtractableArchives(package) || (package.AutoPar2Repair && package.HasPar2Files())))
            return [];

        // The displayed package status only accounts for enabled downloads.
        bool allReady = true;
        foreach (var item in package.Items)
        {
            if (item.IsUnavailableForProcessing || item.IsVerifyingIntegrity ||
                (item.Status == DownloadStatus.Completed && !item.IsReadyForPostProcessing)) return [];
            allReady &= item.IsReadyForPostProcessing;
        }
        if (allReady) return package.Items;

        // A PAR2 index can protect arbitrary files, not just volumes with matching names.
        if (package.HasPar2Files() || package.Items.Any(item => !item.IsEnabled &&
            (repair.IsPar2File(item.FileName) || repair.IsPar2File(item.SaveFilePath)))) return [];
        return extractor.GetCompletedItemsOutsideIncompleteSeries(package);
    }

    public bool CanExpandCollapseAll => SelectedMainTab == AppMainTab.Downloads && Packages.Count > 0;

    public bool CanTogglePauseResume => SelectedMainTab == AppMainTab.Downloads && (CanPauseAll || CanStartAll);

    public bool CanDeleteSelected => SelectedMainTab == AppMainTab.Downloads && !IsRemovalInProgress &&
        EnumerateVisiblePackages().Any(package => package.IsSelected || ReferenceEquals(SelectedPackage, package) ||
            package.IsExpanded && package.Items.Any(item => item.IsSelected || ReferenceEquals(SelectedItem, item)));

    [RelayCommand(CanExecute = nameof(CanTogglePauseResume))]
    public void TogglePauseResume()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        if (CanPauseAll)
        {
            PauseAll();
        }
        else
        {
            StartAll();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartAll))]
    public void StartAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        foreach (var pkg in Packages)
        {
            _queueManager.ResumePackage(pkg, processQueue: false);
        }
        Services.Extractor.ArchiveExtractionService.Instance.ResumeAllExtractions();
        _queueManager.StartQueue();
        PostDownloadActionService.Instance.NotifyWorkStarted();
        StatusSummary = Loc.Format("Status_DownloadsStarted", MaxConcurrentDownloads);
        RecalculateGlobalStats();
    }

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    public void PauseAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        Services.Extractor.ArchiveExtractionService.Instance.PauseAllExtractions();
        _queueManager.PauseAllTrickle();
        StatusSummary = Loc.Get("Status_AllDownloadsPaused");
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void StartQueue()
    {
        _queueManager.StartQueue();
    }

    [RelayCommand]
    public void StopQueue()
    {
        _queueManager.StopQueue();
    }

    [RelayCommand]
    public void ToggleItemPause(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.ToggleItemPause(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void PauseItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.PauseItem(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void ResumeItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.ResumeItem(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void RetryItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.RetryItem(item);
        RecalculateGlobalStats();
    }

    internal void RetryItemWithoutLegacyMd5(DownloadItem item, string confirmedChecksum)
    {
        _queueManager.RetryItemWithoutLegacyMd5(item, confirmedChecksum);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void TogglePackagePause(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtractionPaused(package.Id))
            {
                Services.Extractor.ArchiveExtractionService.Instance.ResumePackageExtraction(package.Id);
                package.IsExtractionPaused = false;
                package.SetNextTaskRunning("Extract");
                package.StatusMessage = Loc.Get("Status_Extracting");
                StatusSummary = Loc.Format("Status_ExtractionResumedForPackage", package.Name);
            }
            else
            {
                Services.Extractor.ArchiveExtractionService.Instance.PausePackageExtraction(package.Id);
                package.IsExtractionPaused = true;
                package.StatusMessage = Loc.Get("Status_ExtractionPaused");
                StatusSummary = Loc.Format("Status_ExtractionPausedForPackage", package.Name);
            }
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.TogglePackagePause(package);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void PausePackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            Services.Extractor.ArchiveExtractionService.Instance.PausePackageExtraction(package.Id);
            package.IsExtractionPaused = true;
            package.StatusMessage = Loc.Get("Status_ExtractionPaused");
            StatusSummary = Loc.Format("Status_ExtractionPausedForPackage", package.Name);
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.PausePackage(package);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void ResumePackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            Services.Extractor.ArchiveExtractionService.Instance.ResumePackageExtraction(package.Id);
            package.IsExtractionPaused = false;
            package.SetNextTaskRunning("Extract");
            package.StatusMessage = Loc.Get("Status_Extracting");
            StatusSummary = Loc.Format("Status_ExtractionResumedForPackage", package.Name);
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.ResumePackage(package);
        PostDownloadActionService.Instance.NotifyWorkStarted();
        RecalculateGlobalStats();
    }

    // Package & item removal commands and disk cleanup helpers have been moved to MainViewModel.DiskCleanup.cs

    [RelayCommand(CanExecute = nameof(CanExpandCollapseAll))]
    public void ExpandAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        foreach (var p in Packages)
        {
            p.IsExpanded = true;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExpandCollapseAll))]
    public void CollapseAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        foreach (var p in Packages)
        {
            p.IsExpanded = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExpandCollapseAll))]
    public void ToggleExpandCollapseAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        if (Packages.Count == 0) return;
        bool shouldExpand = Packages.Any(p => !p.IsExpanded);
        foreach (var p in Packages)
        {
            p.IsExpanded = shouldExpand;
        }
    }

    [RelayCommand]
    public void StartRenamePackage(DownloadPackage? package)
    {
        if (package != null && !IsRemovalInProgress)
        {
            package.IsEditing = true;
        }
    }

    [RelayCommand]
    public void StartRenameItem(DownloadItem? item)
    {
        if (item != null && !IsRemovalInProgress)
        {
            item.IsEditing = true;
        }
    }

    [RelayCommand]
    public void OpenPackageFolder(DownloadPackage? package)
    {
        RunWhenCleanupPathsAvailable(() => OpenPackageFolderCore(package));
    }

    private void OpenPackageFolderCore(DownloadPackage? package)
    {
        if (package == null)
            return;

        try
        {
            if (!package.RefreshAndCheckExistsOnDisk())
            {
                StatusSummary = Loc.Format("Status_CannotOpenDownloadFolder", package.SaveDirectory ?? package.Name);
                return;
            }

            var dir = package.SaveDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
            StatusSummary = Loc.Format("Status_PackageFolderOpened", dir);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the package folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenFolder", ex.Message);
        }
    }

    [RelayCommand]
    public async Task ExtractPackageAsync(DownloadPackage? package)
    {
        package ??= SelectedPackage;
        if (package == null) return;

        var extractor = Services.Extractor.ArchiveExtractionService.Instance;
        if (package.IsExtracting || extractor.IsPackageExtracting(package.Id))
        {
            return;
        }

        var plan = extractor.PrepareManualPackageExtraction(package);
        if (plan == null)
        {
            StatusSummary = Loc.Get("Status_NoExtractableArchivesFound");
            return;
        }

        bool forceReextract = package.IsExtracted;
        bool confirmCleanup = plan.Sources.Length > 1 && (plan.Cleanup.Delete || plan.Cleanup.Recycle);
        if (forceReextract || confirmCleanup)
        {
            string message = forceReextract ? Loc.Format("Dialog_ReextractMessage", package.Name) : string.Empty;
            if (confirmCleanup)
            {
                string cleanupMessage = Loc.Format(plan.Cleanup.Recycle
                    ? "Dialog_ExtractMultipleRecycleMessage" : "Dialog_ExtractMultipleDeleteMessage", package.Name, plan.Sources.Length);
                message = forceReextract ? message + "\n\n" + cleanupMessage : cleanupMessage;
                if (plan.Cleanup.DeletePar2) message += "\n\n" + Loc.Get("Dialog_ExtractMultiplePar2Message");
            }
            bool confirmed = Views.ConfirmDialog.Show(
                Loc.Get(forceReextract ? "Dialog_ReextractTitle" : "Menu_ExtractPackage"),
                message,
                confirmText: Loc.Get("Common_Yes"),
                cancelText: Loc.Get("Common_No"),
                isDanger: confirmCleanup);

            if (!confirmed)
            {
                StatusSummary = forceReextract ? Loc.Get("Status_CompletedAndExtracted") : package.StatusMessage;
                return;
            }
        }

        while (true)
        {
            StatusSummary = Loc.Format("Status_ExtractingPackage", package.Name);
            bool extracted = await extractor.ExtractManualPackageAsync(package, plan, forceReextract);
            StatusSummary = package.StatusMessage;
            if (extracted || !package.RequiresArchivePassword || !ShowArchivePasswords(package)) break;
            forceReextract = false;
        }
        StatusSummary = package.StatusMessage;
    }

    [RelayCommand]
    public async Task Par2RepairPackageAsync(DownloadPackage? package)
    {
        package ??= SelectedPackage;
        if (package == null) return;

        bool? hasParity = null;
        bool repairCompleted = false;
        try
        {
            if (!await Services.Verification.Par2RepairService.Instance.ProcessPackagePar2Async(
                package,
                msg => { if (hasParity == true) package.StatusMessage = msg; },
                pct => package.StatusMessage = Loc.Format("Status_Par2Repairing", pct.ToString("0.0")),
                ct: default, confirmLooseRepair: ConfirmLoosePar2Repair, selectionResolved: available =>
                {
                    hasParity = available;
                    package.SetPar2StepAvailability(available);
                    if (!available)
                    {
                        StatusSummary = Loc.Get("Status_NoPar2FilesFound");
                        return;
                    }

                    StatusSummary = Loc.Get("Status_Par2Verifying");
                    package.SetNextTaskRunning("Par2");
                }))
                return;

            if (hasParity != true) return;
            if (package.RequiresArchivePassword)
                Services.Extractor.ArchiveExtractionService.Instance.InvalidatePackageArchivePasswords(package);
            package.SetNextTaskDone("Par2");
            StatusSummary = package.StatusMessage;
            repairCompleted = true;
        }
        finally
        {
            if (hasParity != false && !repairCompleted)
            {
                package.SetNextTaskFailed("Par2");
                StatusSummary = Loc.Get("Status_Par2RepairFailedGeneric");
            }
        }

        static bool ConfirmLoosePar2Repair(string index, IReadOnlyList<string> targets)
        {
            string directory = Path.GetDirectoryName(index)!;
            string files = string.Join(Environment.NewLine, targets.Select(path => Path.GetRelativePath(directory, path)));
            return Views.ConfirmDialog.Show(Loc.Get("Dialog_ConfirmLoosePar2Repair_Title"),
                Loc.Format("Dialog_ConfirmLoosePar2Repair_Message", Path.GetFileName(index), files), isDanger: true);
        }
    }

    [RelayCommand]
    public void OpenItemFolder(DownloadItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.SaveFilePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(item.SaveFilePath);
            if (string.IsNullOrWhiteSpace(dir))
                return;

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(item.SaveFilePath))
            {
                Process.Start("explorer.exe", $"/select,\"{item.SaveFilePath}\"");
            }
            else
            {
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
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the file folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenFolder", ex.Message);
        }
    }

    [RelayCommand]
    public void CopyItemUrl(DownloadItem? item)
    {
        if (item != null)
        {
            try
            {
                var urlToCopy = !string.IsNullOrWhiteSpace(item.DirectDownloadUrl) ? item.DirectDownloadUrl : item.OriginalUrl;
                if (!string.IsNullOrWhiteSpace(urlToCopy))
                {
                    SafeSetClipboardText(urlToCopy, Loc.Get("Status_DirectLinkCopied"));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[MainViewModel] Could not copy the item URL", ex);
                StatusSummary = Loc.Format("Status_CopyFailed", ex.Message);
            }
        }
    }

    [RelayCommand]
    public void CopyPackageUrls(DownloadPackage? package)
    {
        if (package != null && package.Items.Count > 0)
        {
            try
            {
                var urls = string.Join(Environment.NewLine, package.Items.ToArray()
                    .Select(i => !string.IsNullOrWhiteSpace(i.DirectDownloadUrl) ? i.DirectDownloadUrl : i.OriginalUrl)
                    .Where(u => !string.IsNullOrWhiteSpace(u)));
                if (!string.IsNullOrWhiteSpace(urls))
                {
                    SafeSetClipboardText(urls, Loc.Format("Status_PackageLinksCopied", package.Items.Count));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[MainViewModel] Could not copy the package URLs", ex);
                StatusSummary = Loc.Format("Status_CopyFailed", ex.Message);
            }
        }
    }

    [RelayCommand]
    public void ExportPackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (package.Status == DownloadStatus.Completed)
        {
            StatusSummary = Loc.Get("Dialog_ExportAlreadyCompletedMessage");
            return;
        }

        PackageExportImportService.ExportWithDialog(package);
    }

    internal Func<Microsoft.Win32.OpenFileDialog, string[]> PickPackageFiles { get; set; } =
        dialog => dialog.ShowDialog() == true ? dialog.FileNames : [];

    internal Action<string> PackageImportFailureNotification { get; set; } = message =>
    {
        if (DownloadPersistenceService.IsTestEnvironment) return;
        SafeInvoke(() =>
        {
            string title = Loc.Get("Shortcut_ImportPackage_Title");
            if (Application.Current?.MainWindow is { IsVisible: true } owner)
                MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    };

    [RelayCommand]
    public async Task ImportPackage()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Get("Dialog_ExportPackageTitle"),
            Filter = Loc.Get("Dialog_PackageFilter"),
            DefaultExt = PackageExportImportService.FileExtension,
            Multiselect = true
        };

        await ImportPackageFilesAsync(PickPackageFiles(openDialog));
    }

    internal Task ImportPackageArgumentsAsync(IEnumerable<string> arguments) =>
        ImportPackageFilesAsync(arguments.Where(PackageExportImportService.IsSupportedPackageFile));

    private async Task ImportPackageFilesAsync(IEnumerable<string> files)
    {
        var failures = new List<(string Name, string Key)>();
        int index = 0;
        foreach (string file in files)
        {
            index++;
            var result = await PackageExportImportService.ImportWithResultAsync(file, this);
            if (result.ErrorKey == null) continue;

            string name = Path.GetFileName(file);
            string label = $"#{index}";
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !file.Contains("://", StringComparison.Ordinal))
                label += $" {name}";
            failures.Add((label, result.ErrorKey));
        }

        if (failures.Count == 0) return;
        var lines = failures.Select(failure => $"{failure.Name} — {Loc.Get(failure.Key)}");
        PackageImportFailureNotification(Loc.Get("Import_RejectedFiles") + Environment.NewLine +
            string.Join(Environment.NewLine, lines));
    }

    internal Action<string> ClipboardTextWriter { get; set; } = Clipboard.SetText;

    private void SafeSetClipboardText(string text, string successMessage)
    {
        try
        {
            ClipboardTextWriter(text);
            ClipboardMonitorService.RegisterInternalCopy(text);
            StatusSummary = successMessage;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Clipboard is unavailable", ex);
            StatusSummary = Loc.Format("Status_ClipboardNotAvailable", ex.Message);
        }
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            var app = Application.Current;
            if (!DownloadPersistenceService.IsTestEnvironment &&
                app?.Dispatcher != null &&
                app.Dispatcher.Thread?.IsAlive == true &&
                !app.Dispatcher.HasShutdownStarted &&
                !app.Dispatcher.HasShutdownFinished &&
                !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(action);
            }
            else
            {
                action();
            }
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException) { }
        catch (Exception ex)
        {
            AppLogger.Debug($"[MainViewModel] SafeInvoke error", ex);
        }
    }

    private static void SafeDispatch(Action action)
    {
        try
        {
            var app = Application.Current;
            if (!DownloadPersistenceService.IsTestEnvironment &&
                app?.Dispatcher != null &&
                app.Dispatcher.Thread?.IsAlive == true &&
                !app.Dispatcher.HasShutdownStarted &&
                !app.Dispatcher.HasShutdownFinished)
            {
                if (!app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.BeginInvoke(action);
                    return;
                }
            }
            action();
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException) { }
        catch (Exception ex)
        {
            AppLogger.Debug($"[MainViewModel] SafeDispatch error", ex);
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearCompleted))]
    public void ClearCompleted()
    {
        if (!CanClearCompleted || !Views.ConfirmDialog.Show(
            Loc.Get("Dialog_ClearCompletedTitle"),
            Loc.Get("Dialog_ClearCompletedMessage"),
            Loc.Get("Common_Yes"),
            Loc.Get("Common_No"))) return;

        // The modal dialog can dispatch completion, verification and extraction updates.
        if (SelectedMainTab != AppMainTab.Downloads || IsRemovalInProgress) return;
        var removedPackages = new List<DownloadPackage>();
        bool changed = false;
        foreach (var package in Packages.ToArray())
        {
            var completed = GetClearableItems(package).ToArray();
            if (completed.Length == 0) continue;
            changed = true;
            if (completed.Length == package.Items.Count)
                removedPackages.Add(package);
            else
            {
                if (SelectedItem != null && completed.Contains(SelectedItem)) SelectedItem = null;
                package.UpdateItems(() =>
                {
                    foreach (var item in completed) package.Items.Remove(item);
                });
            }
        }

        if (!changed) return;
        RemovePackagesFromUi(removedPackages);
        DownloadPersistenceService.Instance.SaveDownloads(Packages);
        RecalculateGlobalStats();
    }

    #region Package Clipping / Docking

    // Reuse file matches between UI ticks for the current query and queue.
    private readonly Dictionary<DownloadPackage, (long Revision, bool Matches)> _itemSearchMatches =
        new(ReferenceEqualityComparer.Instance);

    public void RefreshRootPackages()
    {
        _itemSearchMatches.Clear();
        var roots = Packages.Where(p => !p.IsClipped && MatchesFilter(p)).ToList();
        SynchronizeRootPackages(roots);

        if (!string.IsNullOrEmpty(SortColumn) && SortDirection.HasValue)
        {
            foreach (var pkg in Packages)
            {
                var sortedItems = SortItems(pkg.Items.ToList(), SortColumn, SortDirection.Value);
                SyncItemOrder(pkg, sortedItems);
            }
        }

        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(IsDownloadsEmpty));
    }

    private bool RefreshFilteredRoots(DownloadPackage[] packages)
    {
        if ((!IsStatusFilterActive && !HasSearchFilterText) || _isReorderingPackages || IsDownloadDragInProgress)
            return false;

        var matches = packages.Where(p => !p.IsClipped && MatchesFilter(p)).ToList();
        // Compare membership without reapplying sort keys that change with progress.
        if (matches.Count == RootPackages.Count &&
            (matches.SequenceEqual(RootPackages, ReferenceEqualityComparer.Instance) ||
             new HashSet<DownloadPackage>(matches, ReferenceEqualityComparer.Instance).SetEquals(RootPackages)))
            return false;

        SynchronizeRootPackages(matches);
        return true;
    }

    private void SynchronizeRootPackages(List<DownloadPackage> roots)
    {
        var targetPackages = new HashSet<DownloadPackage>(roots, ReferenceEqualityComparer.Instance);
        var retainedPackages = new HashSet<DownloadPackage>(ReferenceEqualityComparer.Instance);

        // Preserve live instances and avoid searching the target list for each visible package.
        for (int i = RootPackages.Count - 1; i >= 0; i--)
        {
            if (!targetPackages.Contains(RootPackages[i]))
            {
                RootPackages.RemoveAt(i);
            }
            else
            {
                retainedPackages.Add(RootPackages[i]);
            }
        }

        // 2. Determine target ordering (sorted or natural queue order)
        var targetOrder = (!string.IsNullOrEmpty(SortColumn) && SortDirection.HasValue)
            ? SortPackages(roots, SortColumn, SortDirection.Value)
            : roots;

        // Search only when an existing package actually needs to move.
        for (int targetIndex = 0; targetIndex < targetOrder.Count; targetIndex++)
        {
            var targetPkg = targetOrder[targetIndex];
            if (targetIndex < RootPackages.Count && ReferenceEquals(RootPackages[targetIndex], targetPkg))
                continue;
            if (retainedPackages.Add(targetPkg))
            {
                RootPackages.Insert(targetIndex, targetPkg);
            }
            else
            {
                RootPackages.Move(RootPackages.IndexOf(targetPkg), targetIndex);
            }
        }
    }

    /// <summary>
    /// Checks whether a package matches the active search text and status filters.
    /// </summary>
    public bool MatchesFilter(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        // 1. Status Filter
        if (!MatchesStatusFilter(pkg, SelectedStatusFilter))
            return false;

        // 2. Search Text Filter
        return MatchesSearchFilter(pkg, SearchFilterText, _itemSearchMatches);
    }

    /// <summary>
    /// Checks whether a package or any of its items / clipped packages match the search query.
    /// Matches case-insensitively against package name, item file name, and item hoster/URL.
    /// </summary>
    public static bool MatchesSearchFilter(DownloadPackage pkg, string? searchText)
        => MatchesSearchFilter(pkg, searchText, null);

    private static bool MatchesSearchFilter(DownloadPackage pkg, string? searchText,
        Dictionary<DownloadPackage, (long Revision, bool Matches)>? itemMatches)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return true;

        var term = searchText.Trim();

        // 1. Package Name
        if (!string.IsNullOrEmpty(pkg.Name) && pkg.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            return true;

        // 2. Package Items: file name, hoster, or URL
        long revision = pkg.ItemSearchRevision;
        if (itemMatches == null || !itemMatches.TryGetValue(pkg, out var cached) || cached.Revision != revision)
        {
            cached = (revision, MatchesItemSearch(pkg, term));
            if (itemMatches != null)
                itemMatches[pkg] = cached;
        }
        if (cached.Matches)
            return true;

        // 3. Clipped Sub-packages
        if (pkg.ClippedPackages != null)
        {
            foreach (var clipped in pkg.ClippedPackages)
            {
                if (MatchesSearchFilter(clipped, term, itemMatches))
                    return true;
            }
        }

        return false;
    }

    private static bool MatchesItemSearch(DownloadPackage package, string term)
    {
        foreach (var item in package.Items)
        {
            if (item.FileName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.HosterName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.OriginalUrl?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.DirectDownloadUrl?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether a package matches the specified status filter.
    /// </summary>
    public static bool MatchesStatusFilter(DownloadPackage pkg, DownloadStatusFilter filter) => filter switch
    {
        DownloadStatusFilter.All => true,
        DownloadStatusFilter.Running => IsRunningPackage(pkg),
        DownloadStatusFilter.Paused => IsPausedPackage(pkg),
        DownloadStatusFilter.Completed => IsCompletedPackage(pkg),
        DownloadStatusFilter.Failed => IsFailedPackage(pkg),
        _ => true
    };

    private static bool IsRunningPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Downloading)
            return true;

        bool hasTerminalResult = pkg.Status == DownloadStatus.Completed ||
            pkg.NextTaskSteps?.Any(step => step.State == NextTaskStepState.Failed) == true;
        if (!hasTerminalResult && IsRunningStatus(pkg.StatusMessage))
            return true;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id) ||
            Services.Verification.Par2RepairService.Instance.IsPackageRepairing(pkg.Id))
            return true;

        if (pkg.NextTaskSteps != null && pkg.NextTaskSteps.Any(s => s.State == NextTaskStepState.Running))
            return true;

        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Downloading || i.IsVerifyingIntegrity ||
            (!hasTerminalResult && IsRunningStatus(i.StatusMessage))))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsRunningPackage))
            return true;

        return false;
    }

    private static bool IsRunningStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Downloading", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Extracting", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Repairing", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Verifying", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Entpack", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Reparier", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Prüf", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPausedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Paused || pkg.Status == DownloadStatus.Aborted)
            return true;

        if (IsPausedStatus(pkg.StatusMessage))
            return true;

        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Paused || i.Status == DownloadStatus.Aborted || IsPausedStatus(i.StatusMessage)))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsPausedPackage))
            return true;

        return false;
    }

    private static bool IsPausedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Paused", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Stopped", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Pausiert", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Gestoppt", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Aborted", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Abgebrochen", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Skipped", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Übersprungen", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompletedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Failed || IsFailedStatus(pkg.StatusMessage))
            return false;

        if (pkg.Status == DownloadStatus.Completed)
            return true;

        if (pkg.CheckIsFullyCompleted() || pkg.IsFullyCompleted)
            return true;

        if (IsCompletedStatus(pkg.StatusMessage))
            return true;

        if (pkg.NextTaskSteps != null && pkg.NextTaskSteps.Any(s => s.Key == "Extract" && s.State == NextTaskStepState.Done))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsCompletedPackage))
            return true;

        return false;
    }

    private static bool IsCompletedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Completed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Extracted", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fertiggestellt", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fertig", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Entpackt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFailedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Failed)
            return true;

        if (pkg.NextTaskSteps.Any(step => step.State == NextTaskStepState.Failed))
            return true;

        if (IsFailedStatus(pkg.StatusMessage))
            return true;

        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Failed || IsFailedStatus(i.StatusMessage)))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsFailedPackage))
            return true;

        return false;
    }

    private static bool IsFailedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("ExtractionFailed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fehler", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fehlgeschlagen", StringComparison.OrdinalIgnoreCase) ||
               Services.Extractor.ExtractionErrorClassifier.IsExtractionErrorStatus(message);
    }

    /// <summary>
    /// Checks whether clipping preserves the single-level package hierarchy.
    /// </summary>
    public static bool CanClip(DownloadPackage source, DownloadPackage target)
    {
        if (source == null || target == null)
            return false;

        if (source.Id == target.Id)
            return false;

        return !target.IsClipped && source.ClippedPackages.Count == 0;
    }

    /// <summary>
    /// Clips a package to a parent target package.
    /// </summary>
    public void ClipPackage(DownloadPackage packageToClip, DownloadPackage targetParent)
    {
        if (!CanClip(packageToClip, targetParent))
            return;

        _isReorderingPackages = true;
        try
        {
            // If package was already clipped to another package, remove it from old parent
            if (packageToClip.ParentPackageId.HasValue)
            {
                var oldParent = Packages.FirstOrDefault(p => p.Id == packageToClip.ParentPackageId.Value);
                oldParent?.ClippedPackages.Remove(packageToClip);
            }

            // Detach from RootPackages first so old visual tree is unhooked BEFORE IsClipped flips
            RootPackages.Remove(packageToClip);

            packageToClip.ParentPackageId = targetParent.Id;
            packageToClip.ParentPackageName = targetParent.Name;

            if (!targetParent.ClippedPackages.Contains(packageToClip))
            {
                targetParent.ClippedPackages.Add(packageToClip);
            }

            // Reorder in full Packages list so the clipped child is adjacent to its parent
            MoveInPackagesList(packageToClip, targetParent, insertBefore: false);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        DownloadPersistenceService.Instance.RequestSave();

        // Magnetic snap effect
        TriggerPackageSnapAnimation(packageToClip);
    }

    /// <summary>
    /// Unclips a clipped package from its parent package, making it a root package again.
    /// </summary>
    public void UnclipPackage(DownloadPackage packageToUnclip)
    {
        if (packageToUnclip == null || !packageToUnclip.ParentPackageId.HasValue)
            return;

        var parent = Packages.FirstOrDefault(p => p.Id == packageToUnclip.ParentPackageId.Value);

        _isReorderingPackages = true;
        try
        {
            parent?.ClippedPackages.Remove(packageToUnclip);

            packageToUnclip.ParentPackageId = null;
            packageToUnclip.ParentPackageName = null;

            if (MatchesFilter(packageToUnclip) && !RootPackages.Contains(packageToUnclip))
            {
                int insertIdx = -1;
                if (parent != null)
                {
                    int parentRootIdx = RootPackages.IndexOf(parent);
                    if (parentRootIdx >= 0)
                    {
                        insertIdx = parentRootIdx + 1;
                    }
                }

                if (insertIdx >= 0 && insertIdx <= RootPackages.Count)
                {
                    RootPackages.Insert(insertIdx, packageToUnclip);
                }
                else
                {
                    RootPackages.Add(packageToUnclip);
                }
            }

            // In Packages: position packageToUnclip right after parent (and any remaining clipped children)
            if (parent != null && Packages.Contains(packageToUnclip) && Packages.Contains(parent))
            {
                MoveInPackagesList(packageToUnclip, parent, insertBefore: false);
            }
        }
        finally
        {
            _isReorderingPackages = false;
        }

        DownloadPersistenceService.Instance.RequestSave();
        TriggerPackageUnclipAnimation(packageToUnclip);
    }

    /// <summary>
    /// Moves a package immediately before the specified target package.
    /// Unclips the package if it was clipped, clears active column sorting, and persists the new order.
    /// </summary>
    public void MovePackageBefore(DownloadPackage packageToMove, DownloadPackage targetPackage)
    {
        if (packageToMove == null || targetPackage == null || packageToMove == targetPackage)
            return;

        int oldIndex = RootPackages.IndexOf(packageToMove);
        bool wasClipped = packageToMove.ParentPackageId.HasValue;

        if (wasClipped && packageToMove.ParentPackageId == targetPackage.ParentPackageId)
        {
            MoveClippedSiblings([packageToMove], targetPackage, insertBefore: true);
            return;
        }

        // If package was clipped, unclip it so it becomes a root package
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // If target package is clipped to another parent, resolve target to its root parent
        var effectiveTarget = targetPackage;
        if (effectiveTarget.ParentPackageId.HasValue)
        {
            effectiveTarget = Packages.FirstOrDefault(p => p.Id == effectiveTarget.ParentPackageId.Value) ?? effectiveTarget;
        }

        if (packageToMove == effectiveTarget)
            return;

        // Reset column sorting only if active so manual order is active without redundant invalidations
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        // Pre-move or insert in RootPackages for instant 1-step layout transition
        int oldRootIdx = RootPackages.IndexOf(packageToMove);
        int targetRootIdx = RootPackages.IndexOf(effectiveTarget);
        if (oldRootIdx >= 0 && targetRootIdx >= 0 && oldRootIdx != targetRootIdx)
        {
            int newRootIdx = oldRootIdx < targetRootIdx ? targetRootIdx - 1 : targetRootIdx;
            if (newRootIdx >= 0 && newRootIdx < RootPackages.Count && oldRootIdx != newRootIdx)
            {
                RootPackages.Move(oldRootIdx, newRootIdx);
            }
        }
        else if (oldRootIdx < 0 && targetRootIdx >= 0)
        {
            RootPackages.Insert(targetRootIdx, packageToMove);
        }

        // Reorder in full Packages list (including any clipped children of packageToMove)
        _isReorderingPackages = true;
        try
        {
            MoveInPackagesList(packageToMove, effectiveTarget, insertBefore: true);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        int newIndex = RootPackages.IndexOf(packageToMove);
        if (newIndex != oldIndex)
        {
            bool movedUp = newIndex < oldIndex || oldIndex < 0;
            if (wasClipped)
            {
                TriggerPackageUnclipAnimation(packageToMove);
            }
            else
            {
                TriggerPackageMoveAnimation(packageToMove, movedUp);
            }
        }
    }

    /// <summary>
    /// Moves a package immediately after the specified target package (and after any of its clipped children).
    /// Unclips the package if it was clipped, clears active column sorting, and persists the new order.
    /// </summary>
    public void MovePackageAfter(DownloadPackage packageToMove, DownloadPackage targetPackage)
    {
        if (packageToMove == null || targetPackage == null || packageToMove == targetPackage)
            return;

        int oldIndex = RootPackages.IndexOf(packageToMove);
        bool wasClipped = packageToMove.ParentPackageId.HasValue;

        if (wasClipped && packageToMove.ParentPackageId == targetPackage.ParentPackageId)
        {
            MoveClippedSiblings([packageToMove], targetPackage, insertBefore: false);
            return;
        }

        // If package was clipped, unclip it so it becomes a root package
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // If target package is clipped to another parent, resolve target to its root parent
        var effectiveTarget = targetPackage;
        if (effectiveTarget.ParentPackageId.HasValue)
        {
            effectiveTarget = Packages.FirstOrDefault(p => p.Id == effectiveTarget.ParentPackageId.Value) ?? effectiveTarget;
        }

        if (packageToMove == effectiveTarget)
            return;

        // Reset column sorting only if active
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        // Pre-move or insert in RootPackages for instant 1-step layout transition
        int oldRootIdx = RootPackages.IndexOf(packageToMove);
        int targetRootIdx = RootPackages.IndexOf(effectiveTarget);
        if (oldRootIdx >= 0 && targetRootIdx >= 0 && oldRootIdx != targetRootIdx)
        {
            int newRootIdx = oldRootIdx < targetRootIdx ? targetRootIdx : targetRootIdx + 1;
            if (newRootIdx >= 0 && newRootIdx < RootPackages.Count && oldRootIdx != newRootIdx)
            {
                RootPackages.Move(oldRootIdx, newRootIdx);
            }
        }
        else if (oldRootIdx < 0 && targetRootIdx >= 0)
        {
            int insertIdx = Math.Min(targetRootIdx + 1, RootPackages.Count);
            RootPackages.Insert(insertIdx, packageToMove);
        }

        // Reorder in full Packages list (including any clipped children of packageToMove)
        _isReorderingPackages = true;
        try
        {
            MoveInPackagesList(packageToMove, effectiveTarget, insertBefore: false);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        int newIndex = RootPackages.IndexOf(packageToMove);
        if (newIndex != oldIndex)
        {
            bool movedUp = oldIndex >= 0 && newIndex < oldIndex;
            if (wasClipped)
            {
                TriggerPackageUnclipAnimation(packageToMove);
            }
            else
            {
                TriggerPackageMoveAnimation(packageToMove, movedUp);
            }
        }
    }

    /// <summary>
    /// Moves a package to the very end of the download queue.
    /// </summary>
    public void MovePackageToEnd(DownloadPackage packageToMove)
    {
        if (packageToMove == null) return;

        bool wasClipped = packageToMove.ParentPackageId.HasValue;
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // Reset column sorting only if active
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        var groupToMove = new List<DownloadPackage> { packageToMove };
        if (packageToMove.ClippedPackages.Count > 0)
        {
            groupToMove.AddRange(packageToMove.ClippedPackages);
        }

        var desiredList = new List<DownloadPackage>(Packages);
        desiredList.RemoveAll(p => groupToMove.Contains(p));
        desiredList.AddRange(groupToMove);

        _isReorderingPackages = true;
        try
        {
            SyncOrder(Packages, desiredList);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        if (wasClipped)
        {
            TriggerPackageUnclipAnimation(packageToMove);
        }
        else
        {
            TriggerPackageMoveAnimation(packageToMove, movedUp: false);
        }
    }

    public void MovePackagesBefore(IList<DownloadPackage> packagesToMove, DownloadPackage targetPackage)
    {
        if (targetPackage != null)
            MovePackageGroup(packagesToMove, targetPackage, insertBefore: true);
    }

    public void MovePackagesAfter(IList<DownloadPackage> packagesToMove, DownloadPackage targetPackage)
    {
        if (targetPackage != null)
            MovePackageGroup(packagesToMove, targetPackage, insertBefore: false);
    }

    public void MovePackagesToEnd(IList<DownloadPackage> packagesToMove)
    {
        MovePackageGroup(packagesToMove, null, insertBefore: false);
    }

    private void MovePackageGroup(IList<DownloadPackage> group, DownloadPackage? target, bool insertBefore)
    {
        if (group == null || group.Count == 0 || (target != null && group.Contains(target)))
            return;

        if (group.Count == 1)
        {
            MoveOne(group[0]);
            return;
        }

        if (group.Any(p => p.IsClipped))
        {
            MoveClippedSiblings(group, target, insertBefore);
            return;
        }

        var selected = group.ToHashSet();
        var roots = RootPackages.Where(selected.Contains).ToList();
        if (target != null && !insertBefore)
            roots.Reverse();
        foreach (var root in roots)
            MoveOne(root);

        void MoveOne(DownloadPackage package)
        {
            if (target == null) MovePackageToEnd(package);
            else if (insertBefore) MovePackageBefore(package, target);
            else MovePackageAfter(package, target);
        }
    }

    internal DownloadPackage? GetSiblingMoveParent(IList<DownloadPackage> group, DownloadPackage? target)
    {
        if (group.Count == 0 || group[0].ParentPackageId is not { } parentId ||
            group.Any(p => p.ParentPackageId != parentId) ||
            (target != null && target.ParentPackageId != parentId))
            return null;

        return RootPackages.FirstOrDefault(p => p.Id == parentId);
    }

    private void MoveClippedSiblings(IList<DownloadPackage> group, DownloadPackage? target, bool insertBefore)
    {
        var parent = GetSiblingMoveParent(group, target);
        if (parent == null) return;

        var original = parent.ClippedPackages.ToList();
        var selected = group.ToHashSet();
        var block = original.Where(selected.Contains).ToList();
        var desired = original.Where(p => !selected.Contains(p)).ToList();
        int index = target == null ? desired.Count : desired.IndexOf(target);
        if (block.Count != selected.Count || index < 0) return;
        if (target != null && !insertBefore) index++;

        desired.InsertRange(index, block);
        if (original.SequenceEqual(desired)) return;

        // A column sort can make the visible order differ from the saved queue.
        // Only replace this parent's child slots, even if they are not contiguous.
        var order = Packages.ToList();
        var pending = original.ToHashSet();
        int childIndex = 0;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i].ParentPackageId != parent.Id) continue;
            if (!pending.Remove(order[i])) return;
            order[i] = desired[childIndex++];
        }
        if (pending.Count != 0) return;

        SortColumn = null;
        SortDirection = null;
        _isReorderingPackages = true;
        try
        {
            SyncOrder(parent.ClippedPackages, desired);
            SyncOrder(Packages, order);
        }
        finally
        {
            _isReorderingPackages = false;
        }
        DownloadPersistenceService.Instance.RequestSave();
        for (int i = 0; i < block.Count; i++)
        {
            int oldIndex = original.IndexOf(block[i]);
            if (oldIndex != index + i)
                TriggerPackageMoveAnimation(block[i], movedUp: index + i < oldIndex);
        }
    }

    public void TriggerPackageMoveAnimation(DownloadPackage package, bool movedUp = true)
    {
        if (package == null) return;
        package.IsJustMoved = false;
        package.IsJustMovedUp = false;
        package.IsJustMovedDown = false;

        var app = Application.Current;
        if (!DownloadPersistenceService.IsTestEnvironment && app?.Dispatcher != null &&
            app.Dispatcher.Thread?.IsAlive == true &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished)
        {
            app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                package.IsJustMoved = true;
                if (movedUp)
                {
                    package.IsJustMovedUp = true;
                }
                else
                {
                    package.IsJustMovedDown = true;
                }

                _ = Task.Delay(220).ContinueWith(_ =>
                {
                    SafeDispatch(() =>
                    {
                        package.IsJustMoved = false;
                        package.IsJustMovedUp = false;
                        package.IsJustMovedDown = false;
                    });
                });
            });
        }
        else
        {
            package.IsJustMoved = true;
            if (movedUp) package.IsJustMovedUp = true;
            else package.IsJustMovedDown = true;
            if (DownloadPersistenceService.IsTestEnvironment)
            {
                package.IsJustMoved = false;
                package.IsJustMovedUp = false;
                package.IsJustMovedDown = false;
            }
        }
    }

    public void TriggerPackageSnapAnimation(DownloadPackage package)
    {
        if (package == null) return;
        package.IsJustSnapped = false;
        package.IsJustSnapped = true;

        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _ = Task.Delay(250).ContinueWith(_ =>
            {
                SafeDispatch(() =>
                {
                    package.IsJustSnapped = false;
                });
            });
        }
        else
        {
            package.IsJustSnapped = false;
        }
    }

    public void TriggerPackageUnclipAnimation(DownloadPackage package)
    {
        if (package == null) return;
        package.IsJustUnclipped = false;
        package.IsJustUnclipped = true;

        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _ = Task.Delay(250).ContinueWith(_ =>
            {
                SafeDispatch(() =>
                {
                    package.IsJustUnclipped = false;
                });
            });
        }
        else
        {
            package.IsJustUnclipped = false;
        }
    }

    private void MoveInPackagesList(DownloadPackage packageToMove, DownloadPackage targetPackage, bool insertBefore)
    {
        var groupToMove = new List<DownloadPackage> { packageToMove };
        if (packageToMove.ClippedPackages.Count > 0)
        {
            groupToMove.AddRange(packageToMove.ClippedPackages);
        }

        var desiredList = new List<DownloadPackage>(Packages);
        desiredList.RemoveAll(p => groupToMove.Contains(p));

        int targetIndex = desiredList.IndexOf(targetPackage);
        if (targetIndex < 0) targetIndex = 0;

        if (insertBefore)
        {
            desiredList.InsertRange(targetIndex, groupToMove);
        }
        else
        {
            if (targetPackage.ClippedPackages.Count > 0)
            {
                foreach (var child in targetPackage.ClippedPackages)
                {
                    int cIdx = desiredList.IndexOf(child);
                    if (cIdx > targetIndex) targetIndex = cIdx;
                }
            }
            int insertIndex = Math.Min(targetIndex + 1, desiredList.Count);
            desiredList.InsertRange(insertIndex, groupToMove);
        }

        if (groupToMove.Count == 1)
        {
            int oldIdx = Packages.IndexOf(packageToMove);
            int newIdx = desiredList.IndexOf(packageToMove);
            if (oldIdx >= 0 && newIdx >= 0 && oldIdx != newIdx)
            {
                Packages.Move(oldIdx, newIdx);
            }
        }
        else
        {
            SyncOrder(Packages, desiredList);
        }
    }

    /// <summary>
    /// Finds a suggested target package to clip onto (e.g. game name for a "[Game] - Updates" package).
    /// </summary>
    public static DownloadPackage? FindSuggestedClipTarget(DownloadPackage package, IEnumerable<DownloadPackage> candidates)
    {
        if (package == null || candidates == null)
            return null;

        var gameName = Services.Extractor.UpdateDetector.ExtractGameName(package.Name);
        if (string.IsNullOrWhiteSpace(gameName) || Services.Extractor.PackageGrouper.IsGenericOrCrypticName(gameName))
            return null;

        return candidates.FirstOrDefault(c => 
            c.Id != package.Id && 
            !c.IsClipped && 
            (string.Equals(c.Name, gameName, StringComparison.OrdinalIgnoreCase) ||
             c.Name.StartsWith(gameName, StringComparison.OrdinalIgnoreCase)));
    }

    #endregion

    #region Item Reordering & Moving

    /// <summary>
    /// Moves a download item immediately before the target item.
    /// Supports reordering within the same package or moving between packages.
    /// </summary>
    public void MoveItemBefore(DownloadItem itemToMove, DownloadItem targetItem)
    {
        if (itemToMove == null || targetItem == null || itemToMove == targetItem)
            return;

        var sourcePkg = Packages.FirstOrDefault(p => p.Id == itemToMove.PackageId) 
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(itemToMove));
        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));

        // Strict folder isolation: moving items between different packages is disallowed
        if (sourcePkg == null || targetPkg == null || sourcePkg != targetPkg)
            return;

        // Reset column sorting if active so manual order is visible
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        int oldIdx = sourcePkg.Items.IndexOf(itemToMove);
        int targetIdx = sourcePkg.Items.IndexOf(targetItem);
        if (oldIdx < 0 || targetIdx < 0 || oldIdx == targetIdx)
            return;

        int newIdx = oldIdx < targetIdx ? targetIdx - 1 : targetIdx;
        if (newIdx != oldIdx)
        {
            sourcePkg.Items.Move(oldIdx, newIdx);
            for (int i = 0; i < sourcePkg.Items.Count; i++)
            {
                sourcePkg.Items[i].OriginalOrderIndex = i + 1;
            }

            DownloadPersistenceService.Instance.RequestSave();
            TriggerItemMoveAnimation(itemToMove, movedUp: newIdx < oldIdx);
        }
    }

    /// <summary>
    /// Moves a download item immediately after the target item within the same package.
    /// Cross-package reordering is disallowed to preserve folder integrity.
    /// </summary>
    public void MoveItemAfter(DownloadItem itemToMove, DownloadItem targetItem)
    {
        if (itemToMove == null || targetItem == null || itemToMove == targetItem)
            return;

        var sourcePkg = Packages.FirstOrDefault(p => p.Id == itemToMove.PackageId) 
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(itemToMove));
        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));

        // Strict folder isolation: moving items between different packages is disallowed
        if (sourcePkg == null || targetPkg == null || sourcePkg != targetPkg)
            return;

        // Reset column sorting if active so manual order is visible
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        int oldIdx = sourcePkg.Items.IndexOf(itemToMove);
        int targetIdx = sourcePkg.Items.IndexOf(targetItem);
        if (oldIdx < 0 || targetIdx < 0 || oldIdx == targetIdx)
            return;

        int newIdx = oldIdx < targetIdx ? targetIdx : targetIdx + 1;
        if (newIdx > sourcePkg.Items.Count - 1) newIdx = sourcePkg.Items.Count - 1;

        if (newIdx != oldIdx)
        {
            sourcePkg.Items.Move(oldIdx, newIdx);
            for (int i = 0; i < sourcePkg.Items.Count; i++)
            {
                sourcePkg.Items[i].OriginalOrderIndex = i + 1;
            }

            DownloadPersistenceService.Instance.RequestSave();
            TriggerItemMoveAnimation(itemToMove, movedUp: newIdx < oldIdx);
        }
    }

    /// <summary>
    /// Moves multiple download items immediately before the specified target item within the same package.
    /// Preserves the relative order of the moved items.
    /// </summary>
    public void MoveItemsBefore(IList<DownloadItem> itemsToMove, DownloadItem targetItem)
    {
        if (itemsToMove == null || itemsToMove.Count == 0 || targetItem == null)
            return;

        if (itemsToMove.Count == 1)
        {
            MoveItemBefore(itemsToMove[0], targetItem);
            return;
        }

        if (itemsToMove.Contains(targetItem))
            return;

        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));
        if (targetPkg == null)
            return;

        var validItems = itemsToMove.Where(i => i != null && i.PackageId == targetPkg.Id && targetPkg.Items.Contains(i)).ToList();
        if (validItems.Count == 0)
            return;

        validItems = validItems.OrderBy(i => targetPkg.Items.IndexOf(i)).ToList();
        foreach (var item in validItems)
        {
            MoveItemBefore(item, targetItem);
        }
    }

    /// <summary>
    /// Moves multiple download items immediately after the specified target item within the same package.
    /// Preserves the relative order of the moved items.
    /// </summary>
    public void MoveItemsAfter(IList<DownloadItem> itemsToMove, DownloadItem targetItem)
    {
        if (itemsToMove == null || itemsToMove.Count == 0 || targetItem == null)
            return;

        if (itemsToMove.Count == 1)
        {
            MoveItemAfter(itemsToMove[0], targetItem);
            return;
        }

        if (itemsToMove.Contains(targetItem))
            return;

        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));
        if (targetPkg == null)
            return;

        var validItems = itemsToMove.Where(i => i != null && i.PackageId == targetPkg.Id && targetPkg.Items.Contains(i)).ToList();
        if (validItems.Count == 0)
            return;

        validItems = validItems.OrderBy(i => targetPkg.Items.IndexOf(i)).ToList();
        for (int i = validItems.Count - 1; i >= 0; i--)
        {
            MoveItemAfter(validItems[i], targetItem);
        }
    }

    /// <summary>
    /// Cross-package item moving is disallowed to preserve folder isolation.
    /// </summary>
    public void MoveItemToPackage(DownloadItem itemToMove, DownloadPackage targetPackage)
    {
        // Moving items between packages is disallowed
        return;
    }

    public void TriggerItemMoveAnimation(DownloadItem item, bool movedUp = true)
    {
        if (item == null) return;
        item.IsJustMoved = false;
        item.IsJustMovedUp = false;
        item.IsJustMovedDown = false;

        var app = Application.Current;
        if (!DownloadPersistenceService.IsTestEnvironment && app?.Dispatcher != null &&
            app.Dispatcher.Thread?.IsAlive == true &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished)
        {
            app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                item.IsJustMoved = true;
                if (movedUp)
                {
                    item.IsJustMovedUp = true;
                }
                else
                {
                    item.IsJustMovedDown = true;
                }

                _ = Task.Delay(200).ContinueWith(_ =>
                {
                    SafeDispatch(() =>
                    {
                        item.IsJustMoved = false;
                        item.IsJustMovedUp = false;
                        item.IsJustMovedDown = false;
                    });
                });
            });
        }
        else
        {
            item.IsJustMoved = true;
            if (movedUp) item.IsJustMovedUp = true;
            else item.IsJustMovedDown = true;
            if (DownloadPersistenceService.IsTestEnvironment)
            {
                item.IsJustMoved = false;
                item.IsJustMovedUp = false;
                item.IsJustMovedDown = false;
            }
        }
    }

    #endregion

    public void AddLinksFromText(
        string rawText, 
        string? customPackageName = null,
        bool autoExtractArchives = false,
        bool? lowResourceExtraction = null,
        string? customDownloadDir = null,
        bool deleteArchiveAfterExtraction = false,
        bool moveArchiveToRecycleBin = false,
        bool autoResolveHostLinks = false)
    {
        RunWhenCleanupPathsAvailable(() => AddLinksFromTextCore(rawText, customPackageName, autoExtractArchives,
            lowResourceExtraction, customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks));
    }

    private void AddLinksFromTextCore(
        string rawText,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return;

        // Web page link crawler
        var webPageUrl = WebPageLinkExtractor.FindExtractablePageUrl(rawText);
        if (webPageUrl != null)
        {
            _ = AddWebPagePackageAsync(webPageUrl, customPackageName, autoExtractArchives, lowResourceExtraction,
                customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks);
            return;
        }

        var extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: true);
        if (extracted.Count == 0)
        {
            extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: false);
        }
        if (extracted.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        var packages = AddLinkPackages(extracted, customPackageName, autoExtractArchives, lowResourceExtraction,
            customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin, autoResolveHostLinks);
        if (packages.Count > 0)
            _ = ResolvePackageSizesAsync(packages);
    }

    private List<DownloadPackage> AddLinkPackages(
        List<ExtractedLink> extracted,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks,
        WebPageExtractionResult? page = null)
    {
        List<DownloadPackage> newPackages;
        try
        {
            string directory = PackageImportTargets.ResolveDownloadDirectory(customDownloadDir,
                _settingsService.Settings.DefaultDownloadDirectory);
            newPackages = PackageGrouper.GroupLinksIntoPackages(extracted, directory, customPackageName,
                autoExtractArchives, lowResourceExtraction, deleteArchiveAfterExtraction, moveArchiveToRecycleBin,
                autoResolveHostLinks);
            if (newPackages.Any(package => !PackageImportTargets.CanReservePackageDirectory(package.SaveDirectory)))
                throw new IOException("Package directory unavailable.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusSummary = Loc.Get("Status_DownloadTargetCannotBeReserved");
            RenameFailureNotification(StatusSummary);
            return [];
        }

        if (!TryAssignNewDownloadTargets(newPackages.SelectMany(package => package.ItemsSnapshot)))
        {
            RenameFailureNotification(StatusSummary);
            return [];
        }

        if (page?.DirectDownload != null)
        {
            var item = newPackages.Single().Items.Single();
            item.TotalBytes = page.TotalSizeBytes.GetValueOrDefault();
            item.ExpectedChecksum = page.DirectDownloadChecksum;
            item.IsMetadataResolved = true;
            newPackages[0].RecalculateAggregates();
        }

        foreach (var package in newPackages)
        {
            package.EnsureNextTaskSteps();
            Packages.Add(package);
        }

        RecalculateGlobalStats();
        StatusSummary = page == null
            ? Loc.Format("Status_LinksAddedResolvingSizes", extracted.Count)
            : Loc.Format("Status_PackageUpdated", page.DirectDownload == null ? page.PageTitle : newPackages[0].Name);
        return newPackages;
    }

    /// <summary>
    /// Adds more links to an existing package (running or completed).
    /// Files are stored directly in the package directory; if the queue is running, they start immediately.
    /// </summary>
    public void AddLinksToPackage(DownloadPackage? package, string rawText, bool? autoResolveHostLinks = null)
    {
        RunWhenCleanupPathsAvailable(() => AddLinksToPackageCore(package, rawText, autoResolveHostLinks));
    }

    private void AddLinksToPackageCore(DownloadPackage? package, string rawText, bool? autoResolveHostLinks)
    {
        if (package == null || !Packages.Contains(package) || string.IsNullOrWhiteSpace(rawText))
            return;

        var extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: true);
        if (extracted.Count == 0)
        {
            extracted = LinkExtractor.ExtractLinks(rawText, fileHostersOnly: false);
        }
        if (extracted.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        bool isUpdate = UpdateDetector.IsUpdatePackage(package) ||
                        UpdateDetector.IsUpdate(rawText) ||
                        extracted.Any(UpdateDetector.IsUpdateLink);

        if (isUpdate)
        {
            LinkMetadataResolverService.TryUpdatePackageNameUnderLease(package);
        }

        bool autoQueue = _queueManager.IsRunning && package.IsEnabled;
        int crypticIndex = package.Items.Count;
        int added = 0;
        var newlyAddedItems = new List<DownloadItem>();

        foreach (var link in extracted)
        {
            // Skip already existing links (matching original page URL)
            if (package.Items.Any(i => DownloadUrlComparer.Instance.Equals(i.OriginalUrl, link.Url)))
                continue;

            var cleanFileName = PackageGrouper.MakeSafeFileName(link.RawFileName);
            if (string.IsNullOrWhiteSpace(cleanFileName) ||
                cleanFileName == "download_file" ||
                LinkExtractor.IsPureNumericOrHash(cleanFileName))
            {
                cleanFileName = $"{package.Name}.part{++crypticIndex:D2}.rar";
            }

            var effectiveSaveDir = !string.IsNullOrWhiteSpace(package.SaveDirectory)
                ? package.SaveDirectory
                : SettingsService.Instance.Settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(effectiveSaveDir))
            {
                effectiveSaveDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            var item = new DownloadItem
            {
                PackageId = package.Id,
                // OriginalUrl remains the page URL (allows re-resolve for expired links)
                OriginalUrl = link.Url,
                DirectDownloadUrl = link.DirectDownloadUrl,
                FileName = cleanFileName,
                HosterName = link.Hoster.DisplayName,
                HosterIconKey = link.Hoster.IconKey,
                SaveFilePath = Path.Combine(effectiveSaveDir, cleanFileName),
                Status = autoQueue ? DownloadStatus.Queued : DownloadStatus.Paused,
                StatusMessage = autoQueue ? Loc.Get("Status_Queued") : Loc.Get("Status_Paused")
            };

            newlyAddedItems.Add(item);
            added++;
        }

        if (added == 0)
        {
            StatusSummary = Loc.Get("Status_AllLinksAlreadyInPackage");
            return;
        }

        if (!TryAssignNewDownloadTargets(newlyAddedItems))
            return;
        package.AutoResolveHostLinks = !isUpdate && (autoResolveHostLinks ?? package.AutoResolveHostLinks);
        package.AppendLinks(newlyAddedItems);
        if (autoQueue) PostDownloadActionService.Instance.NotifyWorkStarted();
        RecalculateGlobalStats();
        StatusSummary = Loc.Format("Status_LinksAddedToPackage", added, package.Name);

        DownloadPersistenceService.Instance.SaveDownloads(Packages);

        if (autoQueue)
        {
            _queueManager.ProcessQueue();
        }

        _ = ResolvePackageSizesAsync(new[] { package }, newlyAddedItems);
    }

    /// <summary>
    /// Edits an existing package: updates options (extraction, directory, name),
    /// removes deleted links, and adds new links. Existing links preserve status &amp; progress.
    /// </summary>
    public async Task EditPackageAsync(
        DownloadPackage? package,
        string newRawText,
        string? newPackageName,
        string? newDownloadDirectory,
        bool autoExtractArchives,
        bool lowResourceExtraction,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        string? originalDownloadDirectory = null)
    {
        if (package == null || !Packages.Contains(package) || string.IsNullOrWhiteSpace(newRawText))
            return;

        var directoryBeforeEdit = originalDownloadDirectory ?? package.SaveDirectory;

        var newExtractedLinks = LinkExtractor.ExtractPackageEditLinks(newRawText, package.ItemsSnapshot);
        if (newExtractedLinks.Count == 0)
        {
            StatusSummary = Loc.Get("Status_NoValidLinksFound");
            return;
        }

        if (IsBusy || _isChangingDownloadPaths)
        {
            StatusSummary = Loc.Get("Status_DownloadPathBusy");
            RenameFailureNotification(StatusSummary);
            return;
        }

        _isChangingDownloadPaths = true;
        IsBusy = true;
        BusyMessage = Loc.Get("Status_ChangingDownloadPath");
        IReadOnlyList<DownloadItem> reservedItems = Array.Empty<DownloadItem>();
        bool renamingDirectory = false;
        bool extractAfterEdit = false;
        List<DownloadItem>? addedItems = null;
        try
        {
            using var lease = await PackagePathOperationGate.Instance.EnterAsync();
            if (!Packages.Contains(package)) return;

            var name = string.IsNullOrWhiteSpace(newPackageName) ? package.Name : newPackageName.Trim();
            bool rename = !string.Equals(package.Name, name, StringComparison.Ordinal);
            var directory = string.IsNullOrWhiteSpace(newDownloadDirectory) ? package.SaveDirectory : newDownloadDirectory.Trim();
            bool relocate = !string.IsNullOrWhiteSpace(newDownloadDirectory) &&
                (string.IsNullOrWhiteSpace(directoryBeforeEdit) ||
                 !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                     Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryBeforeEdit)), StringComparison.OrdinalIgnoreCase));
            renamingDirectory = rename && !relocate;
            var plan = renamingDirectory ? package.PrepareDirectoryRename(name) : null;
            if (relocate || plan != null)
            {
                var items = package.ItemsSnapshot;
                if (items.Any(item => item.IsUnavailableForProcessing) || IsPackageBusyForPathChange(package))
                {
                    StatusSummary = Loc.Get("Status_DownloadPathBusy");
                    RenameFailureNotification(StatusSummary);
                    return;
                }
                reservedItems = items;
                foreach (var item in reservedItems) item.SetPathChangePending(true);
                if (IsPackageBusyForPathChange(package))
                    throw new InvalidOperationException("The package is being processed.");
                if (relocate)
                {
                    if (!ConfirmRecoveredPathsForMove([package], out var confirmedPaths)) return;
                    var allPackages = Packages.ToArray();
                    var plans = await Task.Run(() => PackageDirectoryMoveService.Prepare([package], allPackages,
                        directory, useExactDestination: true, confirmedPaths: confirmedPaths));
                    plan = plans.Single();
                }
            }

            var (removed, added) = PreparePackageLinks(package, newExtractedLinks, name, plan?.Target ?? package.SaveDirectory);
            if (!TryAssignNewDownloadTargets(added, plan))
            {
                RenameFailureNotification(StatusSummary);
                return;
            }

            bool cleaned = true;
            if (relocate) cleaned = await ExecuteDownloadPathPlanAsync(plan!);
            else if (plan != null) package.ApplyDirectoryRename(plan);
            if (rename) package.RenameAfterRelocation(name);
            renamingDirectory = false;

            extractAfterEdit = EditPackageCore(package, newExtractedLinks, removed, added, autoExtractArchives, lowResourceExtraction,
                deleteArchiveAfterExtraction, moveArchiveToRecycleBin);
            addedItems = added;
            if (!cleaned)
            {
                StatusSummary = Loc.Format("Status_DownloadPathsCleanupIncomplete", 1);
                RenameFailureNotification(StatusSummary);
            }
        }
        catch (Exception)
        {
            AppLogger.Warn("[MainViewModel] Could not apply package changes.");
            StatusSummary = renamingDirectory ? Loc.Get("Status_PackageRenameFailed") : Loc.Format("Status_DownloadPathFailed", 0, 1);
            RenameFailureNotification(StatusSummary);
        }
        finally
        {
            foreach (var item in reservedItems) item.SetPathChangePending(false);
            _isChangingDownloadPaths = false;
            IsBusy = false;
            BusyMessage = string.Empty;
            _queueManager.ProcessQueue();
        }
        if (addedItems?.Count > 0)
            _ = ResolvePackageSizesAsync(new[] { package }, addedItems);
        if (extractAfterEdit)
            _ = Services.Extractor.ArchiveExtractionService.Instance.CheckAndExtractPackageAsync(package);
    }

    private static (List<DownloadItem> Removed, List<DownloadItem> Added) PreparePackageLinks(
        DownloadPackage package, List<ExtractedLink> newExtractedLinks, string name, string directory)
    {
        static bool Matches(ExtractedLink l, DownloadItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.OriginalUrl))
            {
                if (DownloadUrlComparer.Instance.Equals(l.Url, item.OriginalUrl))
                    return true;
            }
            if (!string.IsNullOrWhiteSpace(item.DirectDownloadUrl))
            {
                if (DownloadUrlComparer.Instance.Equals(l.Url, item.DirectDownloadUrl))
                    return true;
            }
            if (!string.IsNullOrWhiteSpace(l.DirectDownloadUrl) && !string.IsNullOrWhiteSpace(item.DirectDownloadUrl))
            {
                if (DownloadUrlComparer.Instance.Equals(l.DirectDownloadUrl, item.DirectDownloadUrl))
                    return true;
            }
            return false;
        }

        var itemsToRemove = package.Items
            .Where(item => !newExtractedLinks.Any(link => Matches(link, item)))
            .ToList();

        var linksToAdd = newExtractedLinks
            .Where(link => !package.Items.Any(item => Matches(link, item)))
            .ToList();

        int crypticIndex = package.Items.Count - itemsToRemove.Count;
        var newlyAddedItems = new List<DownloadItem>();
        if (string.IsNullOrWhiteSpace(directory))
            directory = SettingsService.Instance.Settings.DefaultDownloadDirectory;
        if (string.IsNullOrWhiteSpace(directory))
            directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        foreach (var link in linksToAdd)
        {
            var cleanFileName = PackageGrouper.MakeSafeFileName(link.RawFileName);
            if (string.IsNullOrWhiteSpace(cleanFileName) ||
                cleanFileName == "download_file" ||
                LinkExtractor.IsPureNumericOrHash(cleanFileName))
            {
                cleanFileName = $"{name}.part{++crypticIndex:D2}.rar";
            }

            var item = new DownloadItem
            {
                PackageId = package.Id,
                OriginalUrl = link.Url,
                DirectDownloadUrl = link.DirectDownloadUrl,
                FileName = cleanFileName,
                HosterName = link.Hoster.DisplayName,
                HosterIconKey = link.Hoster.IconKey,
                SaveFilePath = Path.Combine(directory, cleanFileName)
            };

            newlyAddedItems.Add(item);
        }
        return (itemsToRemove, newlyAddedItems);
    }

    private bool EditPackageCore(DownloadPackage package, List<ExtractedLink> newExtractedLinks,
        List<DownloadItem> itemsToRemove, List<DownloadItem> newlyAddedItems,
        bool autoExtractArchives, bool lowResourceExtraction, bool deleteArchiveAfterExtraction, bool moveArchiveToRecycleBin)
    {
        bool autoExtractChangedToTrue = !package.AutoExtractArchives && autoExtractArchives;
        bool autoQueue = _queueManager.IsRunning && package.IsEnabled;
        foreach (var item in newlyAddedItems)
        {
            item.Status = autoQueue ? DownloadStatus.Queued : DownloadStatus.Paused;
            item.StatusMessage = autoQueue ? Loc.Get("Status_Queued") : Loc.Get("Status_Paused");
        }

        package.AutoExtractArchives = autoExtractArchives;
        package.LowResourceExtraction = lowResourceExtraction;
        package.DeleteArchiveAfterExtraction = deleteArchiveAfterExtraction;
        package.MoveArchiveToRecycleBin = moveArchiveToRecycleBin;
        package.EnsureNextTaskSteps();
        foreach (var item in itemsToRemove)
        {
            _queueManager.CloseBrowserWindowForItem(item);
            _ = DownloadEngine.Instance.CancelOrPauseDownload(item.Id);
            package.Items.Remove(item);
        }
        package.AppendLinks(newlyAddedItems);
        if (autoQueue && newlyAddedItems.Count > 0) PostDownloadActionService.Instance.NotifyWorkStarted();

        if (package.AutoResolveHostLinks &&
            (UpdateDetector.IsUpdatePackage(package) || newExtractedLinks.Any(UpdateDetector.IsUpdateLink)))
            package.AutoResolveHostLinks = false;

        package.RecalculateAggregates();
        RecalculateGlobalStats();
        StatusSummary = Loc.Format("Status_PackageUpdated", package.Name);

        DownloadPersistenceService.Instance.SaveDownloads(Packages);

        if (autoQueue && newlyAddedItems.Count > 0)
        {
            _queueManager.ProcessQueue();
        }

        // Start retroactive extraction only after path reservations have been released.
        return autoExtractChangedToTrue && package.Items.Count > 0 &&
            package.Items.Where(i => i.IsEnabled).All(i => i.Status == DownloadStatus.Completed);
    }

    /// <summary>
    /// Loads a web page, extracts download links, and creates
    /// a new package named after the page title.
    /// The UI is locked via <see cref="IsBusy"/> during the process.
    /// </summary>
    private async Task AddWebPagePackageAsync(
        string pageUrl,
        string? customPackageName,
        bool autoExtractArchives,
        bool? lowResourceExtraction,
        string? customDownloadDir,
        bool deleteArchiveAfterExtraction,
        bool moveArchiveToRecycleBin,
        bool autoResolveHostLinks)
    {
        if (IsBusy)
        {
            StatusSummary = Loc.Get("Status_ExtractionAlreadyRunning");
            return;
        }

        IsBusy = true;
        List<DownloadPackage>? packagesToAnalyze = null;
        try
        {
            var progress = new SynchronousProgress<WebPageExtractionProgress>(update =>
            {
                _webPageExtractionProgress = update;
                BusyMessage = update.GetLocalizedText();
            });
            var result = await WebPageLinkExtractor.ExtractAsync(pageUrl, progress);

            if (result.DirectDownload == null && result.Links.Count == 0)
            {
                StatusSummary = Loc.Get("Status_NoValidLinksFound");
                return;
            }

            using var pathLease = await PackagePathOperationGate.Instance.EnterAsync();
            packagesToAnalyze = AddLinkPackages(result.DirectDownload is { } direct ? [direct] : result.Links,
                result.DirectDownload == null ? result.PageTitle : customPackageName, autoExtractArchives,
                lowResourceExtraction, customDownloadDir, deleteArchiveAfterExtraction, moveArchiveToRecycleBin,
                autoResolveHostLinks, result);
        }
        catch (Exception ex)
        {
            StatusSummary = ex.Message;
        }
        finally
        {
            _webPageExtractionProgress = null;
            IsBusy = false;
            BusyMessage = string.Empty;
        }

        if (packagesToAnalyze != null && packagesToAnalyze.Count > 0)
        {
            _ = ResolvePackageSizesAsync(packagesToAnalyze);
        }
    }

    public async Task ResolvePackageSizesAsync(
        IEnumerable<DownloadPackage> packages, 
        IEnumerable<DownloadItem>? specificItems = null)
    {
        var specificList = specificItems?.ToList();
        var candidates = packages.Distinct().ToArray();
        await _metadataAnalysisGate.WaitAsync();
        bool started = false;
        try
        {
            var jobs = candidates.Select(package => (Package: package,
                Items: LinkMetadataResolverService.GetPendingMetadataItems(package, specificList)))
                .Where(job => job.Items.Length > 0).ToArray();
            if (jobs.Length == 0) return;
            started = true;
            int version = ++_metadataAnalysisVersion;
            MetadataAnalysisTotal = jobs.Sum(job => job.Items.Length);
            MetadataAnalysisCompleted = 0;
            IsAnalyzingMetadata = true;
            IsBusy = true;
            BusyMessage = Loc.Format("Busy_AnalyzingMetadata", 0, MetadataAnalysisTotal);
            int completed = 0;
            foreach (var job in jobs)
            {
                int offset = completed;
                var progress = new SynchronousProgress<MetadataAnalysisProgress>(state =>
                {
                    if (IsAnalyzingMetadata && version == _metadataAnalysisVersion)
                    {
                        MetadataAnalysisCompleted = Math.Clamp(Math.Max(MetadataAnalysisCompleted, offset + state.Completed), 0, MetadataAnalysisTotal);
                        BusyMessage = Loc.Format("Busy_AnalyzingMetadata", MetadataAnalysisCompleted, MetadataAnalysisTotal);
                    }
                });
                await MetadataResolver.ResolvePackageMetadataAsync(job.Package, targetItems: job.Items, analysisProgress: progress);
                completed += job.Items.Length;
                MetadataAnalysisCompleted = completed;
                BusyMessage = Loc.Format("Busy_AnalyzingMetadata", completed, MetadataAnalysisTotal);
                job.Package.RecalculateAggregates();
                RecalculateGlobalStats();
            }

            RecalculateGlobalStats();

            DownloadPersistenceService.Instance.SaveDownloads(Packages);
        }
        catch (Exception)
        {
            AppLogger.Warn("[MainViewModel] Could not finish metadata analysis.");
        }
        finally
        {
            try
            {
                if (started)
                {
                    IsAnalyzingMetadata = false;
                    IsBusy = false;
                    BusyMessage = string.Empty;
                    RecalculateGlobalStats();
                }
            }
            finally { _metadataAnalysisGate.Release(); }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        // Finish progress updates before analysis returns and clears its status.
        public void Report(T value) => SafeInvoke(() => report(value));
    }

    public void RecalculateGlobalStats()
    {
        SafeInvoke(RecalculateGlobalStatsInternal);
    }

    public void NotifyCommandStates()
    {
        StartAllCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();
        ExpandAllCommand.NotifyCanExecuteChanged();
        CollapseAllCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        TogglePauseResumeCommand.NotifyCanExecuteChanged();
        ToggleExpandCollapseAllCommand.NotifyCanExecuteChanged();
    }

    private void RecalculateGlobalStatsInternal()
    {
        var packageSnapshot = Packages.ToArray();
        var stats = CollectGlobalStats(packageSnapshot);
        TotalBytes = stats.TotalBytes;
        DownloadedBytes = stats.DownloadedBytes;
        OverallSpeedBytesPerSecond = stats.Speed;
        ActiveDownloadsCount = stats.ActiveDownloads;
        TotalDownloadsCount = stats.TotalDownloads;

        if (stats.TotalBytes > 0)
        {
            if (stats.IncludedPackages > 0 && stats.AllCompleted)
            {
                OverallProgressPercentage = 100.0;
                DownloadedBytes = TotalBytes;
            }
            else
            {
                OverallProgressPercentage = Math.Clamp((double)stats.DownloadedBytes / stats.TotalBytes * 100.0, 0, 99.99);
            }
        }
        else if (stats.IncludedPackages > 0 && stats.AllCompleted)
        {
            OverallProgressPercentage = 100.0;
        }
        else if (stats.IncludedPackages > 0)
        {
            OverallProgressPercentage = Math.Clamp(stats.ProgressSum / stats.IncludedPackages, 0, 99.99);
        }
        else
        {
            OverallProgressPercentage = 0;
        }

        // Formatted overall stats
        OverallSpeedText = FormatSpeed(stats.Speed);
        OverallActiveDownloadsText = Loc.Format("StatusBar_OverallActiveDownloads", stats.ActiveDownloads, stats.TotalDownloads);
        OverallProgressText = Loc.Format("StatusBar_OverallProgress", (int)Math.Round(OverallProgressPercentage));
        bool filterMembershipChanged = RefreshFilteredRoots(packageSnapshot);
        Overview.Refresh(force: filterMembershipChanged && Overview.Scope == DownloadOverviewScope.Filtered);

        UpdateDriveSpace(packageSnapshot, force: false);
        PostDownloadActionService.Instance.Evaluate(Packages);

        // Update Command CanExecute only on genuine state changes
        bool canPauseAll = CanPauseAll;
        bool canStartAll = CanStartAll;
        bool canClearCompleted = CanClearCompleted;
        if (_lastCommandStateActiveCount != stats.ActiveDownloads ||
            _lastCommandStateQueueRunning != IsQueueRunning ||
            _lastCommandStatePackageCount != packageSnapshot.Length ||
            _lastCommandStateCanPauseAll != canPauseAll || _lastCommandStateCanStartAll != canStartAll ||
            _lastCommandStateCanClearCompleted != canClearCompleted)
        {
            _lastCommandStateActiveCount = stats.ActiveDownloads;
            _lastCommandStateQueueRunning = IsQueueRunning;
            _lastCommandStatePackageCount = packageSnapshot.Length;
            _lastCommandStateCanPauseAll = canPauseAll;
            _lastCommandStateCanStartAll = canStartAll;
            _lastCommandStateCanClearCompleted = canClearCompleted;
            NotifyCommandStates();
            OnPropertyChanged(nameof(HasDownloads));
            OnPropertyChanged(nameof(IsDownloadsEmpty));
        }
    }

    // DriveInfo query (Win32) at most every 5 seconds; 0 = not queried yet
    private const long DriveSpaceQueryIntervalMs = 5000;
    private long _lastDriveSpaceQueryTicks;
    private string? _measuredDriveRoot;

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

    // General settings toggles and keyboard shortcuts have been moved to MainViewModel.Settings.cs


    [RelayCommand]
    public void SelectAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        foreach (var pkg in EnumerateVisiblePackages())
        {
            pkg.IsSelected = true;
            if (pkg.IsExpanded)
                foreach (var item in pkg.Items)
                    item.IsSelected = true;
        }
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public void DeselectAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        SelectedPackage = null;
        SelectedItem = null;
        foreach (var pkg in Packages)
        {
            pkg.IsSelected = false;
            foreach (var item in pkg.Items)
                item.IsSelected = false;
        }
        DeleteSelectedCommand.NotifyCanExecuteChanged();
    }

    public event EventHandler? RequestShowAddLinksDialog;
    public event EventHandler<UpdateInfo>? RequestShowUpdateDialog;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private UpdateInfo? _availableUpdate;

    [ObservableProperty]
    private string _updateButtonLabel = "Update";

    [ObservableProperty]
    private string _updateTooltip = Loc.Get("Toolbar_UpdateChecking_ToolTip");

    public bool CanOpenUpdateDialog => IsUpdateAvailable && AvailableUpdate != null;

    partial void OnAvailableUpdateChanged(UpdateInfo? value)
    {
        if (value != null)
        {
            IsUpdateAvailable = true;
            UpdateButtonLabel = string.IsNullOrWhiteSpace(value.NewVersion)
                ? Loc.Get("Toolbar_UpdateAvailable_DefaultButton")
                : string.Format(Loc.Get("Toolbar_UpdateAvailable_Button"), value.NewVersion);
            UpdateTooltip = Loc.Get(value.RequiresPerUserMigration
                ? "Toolbar_UpdateMigrationRequired_ToolTip" : "Toolbar_UpdateAvailable_ToolTip");
        }
        else
        {
            IsUpdateAvailable = false;
            UpdateButtonLabel = Loc.Get("Toolbar_UpdateAvailable_DefaultButton");
            UpdateTooltip = Loc.Get("Toolbar_UpdateUpToDate_ToolTip");
        }
        OpenUpdateDialogCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanOpenUpdateDialog))]
    public void OpenUpdateDialog()
    {
        if (AvailableUpdate != null)
        {
            RequestShowUpdateDialog?.Invoke(this, AvailableUpdate);
        }
    }

    private void RefreshUpdateTooltip()
    {
        UpdateTooltip = Loc.Get(AppUpdateService.Instance.LastCheckStatus switch
        {
            UpdateCheckStatus.Checking => "Toolbar_UpdateChecking_ToolTip",
            UpdateCheckStatus.Available => "Toolbar_UpdateAvailable_ToolTip",
            UpdateCheckStatus.Incomplete => "Toolbar_UpdateIncomplete_ToolTip",
            UpdateCheckStatus.MigrationRequired => "Toolbar_UpdateMigrationRequired_ToolTip",
            UpdateCheckStatus.UpToDate => "Toolbar_UpdateUpToDate_ToolTip",
            _ => "Toolbar_UpdateCheckFailed_ToolTip"
        });
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        try
        {
            var update = await AppUpdateService.Instance.CheckForUpdatesAsync(AppUpdateService.AppCurrentVersion);
            SafeInvoke(() =>
            {
                AvailableUpdate = update;
                RefreshUpdateTooltip();
            });
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"[MainViewModel] Background update check failed", ex);
        }
    }

    public bool CanOpenAddLinks => SelectedMainTab == AppMainTab.Downloads && !IsBusy && !IsRemovalInProgress;

    [RelayCommand(CanExecute = nameof(CanOpenAddLinks))]
    public void OpenAddLinks()
    {
        if (!CanOpenAddLinks) return;
        RequestShowAddLinksDialog?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void OpenExtensionsFolder()
    {
        try
        {
            var dir = Services.Browser.BrowserExtensionService.ExtensionsDirectory;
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
            catch (Exception ex)
            {
                AppLogger.Warn("Could not launch the file browser for the extensions folder", ex);
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not open the extensions folder", ex);
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double len = bytes;
        while (len >= 1024 && order < suffixes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.#} {suffixes[order]}";
    }

    public static string FormatSpeed(double speed)
    {
        if (speed <= 0) return "0 KB/s";
        string[] suffixes = { "B/s", "KB/s", "MB/s", "GB/s" };
        int order = 0;
        double len = speed;
        while (len >= 1024 && order < suffixes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.#} {suffixes[order]}";
    }
}
