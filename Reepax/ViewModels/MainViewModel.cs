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
    private readonly SettingsService _settingsService;
    private readonly System.Windows.Threading.DispatcherTimer? _statsTimer;
    private readonly System.Windows.Threading.DispatcherTimer? _updateTimer;
    private readonly SemaphoreSlim _metadataAnalysisGate = new(1, 1);
    private int _metadataAnalysisVersion;
    internal LinkMetadataResolverService MetadataResolver { get; set; } = LinkMetadataResolverService.Instance;
    private readonly NavigationHistoryManager _navManager = new();
    private bool _isApplyingNavigation = false;

    public NavigationHistoryManager NavigationHistory => _navManager;
    public DownloadOverviewViewModel Overview { get; }

    [ObservableProperty]
    private bool _canGoBack;

    [ObservableProperty]
    private bool _canGoForward;

    public ObservableCollection<DownloadPackage> Packages => _queueManager.Packages;
    public ObservableCollection<DownloadPackage> RootPackages { get; } = new();
    internal bool IsDownloadDragInProgress { get; set; }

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
        CancelQuickColors();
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
        CancelQuickColors();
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

    // Download limits are defined in MainViewModel.DownloadLimits.cs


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

    // Column layout is in MainViewModel.Columns.cs and sorting is in MainViewModel.ColumnSorting.cs.


    // General settings and archive passwords are defined in MainViewModel.Settings.cs


    public MainViewModel() : this(readDriveSpace: null)
    {
    }

    internal MainViewModel(Func<string, (string Name, long FreeBytes, long TotalBytes)?>? readDriveSpace = null,
        Func<bool?>? readWindowsAutostart = null, Func<bool, bool>? setWindowsAutostart = null,
        SettingsService? settingsService = null)
    {
        _settingsService = settingsService ?? SettingsService.Instance;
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
        EnableClickSound = settings.EnableClickSound;
        ClickSoundVolume = settings.ClickSoundVolume;
        EnableToggleSound = settings.EnableToggleSound;
        ToggleSoundVolume = settings.ToggleSoundVolume;
        EnableUntoggleSound = settings.EnableUntoggleSound;
        UntoggleSoundVolume = settings.UntoggleSoundVolume;
        EnableCompletionSound = settings.EnableCompletionSound;
        CompletionSoundTrigger = settings.CompletionSoundTrigger;
        SelectedCompletionSound = Services.Audio.SoundCatalog.Completion.SanitizeSelection(settings.SelectedCompletionSound);
        CompletionSoundVolume = settings.CompletionSoundVolume;
        EnableErrorSound = settings.EnableErrorSound;
        SelectedErrorSound = Services.Audio.SoundCatalog.Failure.SanitizeSelection(settings.SelectedErrorSound);
        ErrorSoundVolume = settings.ErrorSoundVolume;
        AutoCollapseCompletedPackages = settings.AutoCollapseCompletedPackages;
        EnableFileLogging = settings.EnableFileLogging;
        AppLogger.IsLoggingEnabled = EnableFileLogging;
        EnableClipboardMonitor = settings.EnableClipboardMonitor;
        SelectedLanguage = settings.Language ?? "en";
        LocalizationService.Instance.CurrentLanguage = SelectedLanguage;
        CurrentDownloadDirectory = settings.DefaultDownloadDirectory;

        // A non-default limit refreshes statistics. Reuse the directory's initial capacity reading.
        MaxConcurrentDownloads = Math.Clamp(settings.MaxConcurrentBackgroundDownloads > 0 ? settings.MaxConcurrentBackgroundDownloads : 2, 1, 10);
        MaxConcurrentDownloadsText = MaxConcurrentDownloads.ToString();
        _queueManager.MaxConcurrentDownloads = MaxConcurrentDownloads;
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
                OnPropertyChanged(nameof(QuickColorHeading));
                if (_quickColors != null)
                    foreach (var color in _quickColors) color.RefreshLanguage();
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
        };
        DownloadEngine.Instance.DownloadFailed += (item, ex) =>
        {
            SafeDispatch(() =>
            {
                RecalculateGlobalStats();
                StatusSummary = Loc.Format("Status_FileDownloadError", item.FileName, ex.Message);
            });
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

    public bool CanDeleteSelected => SelectedMainTab == AppMainTab.Downloads && !IsRemovalInProgress &&
        EnumerateVisiblePackages().Any(package => package.IsSelected || ReferenceEquals(SelectedPackage, package) ||
            package.IsExpanded && package.Items.Any(item => item.IsSelected || ReferenceEquals(SelectedItem, item)));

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
}
