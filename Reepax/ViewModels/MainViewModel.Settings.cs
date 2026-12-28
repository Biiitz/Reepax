using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Shortcuts;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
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
        Services.Audio.AudioNotificationService.Instance.PlaySwitch(EnableClipboardMonitor);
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
    public async Task CreateGameInstallFolderForPackage(DownloadPackage? package)
    {
        var pkg = package ?? SelectedPackage;
        if (pkg == null) return;

        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(pkg);
        if (result.Status is GameInstallFolderStatus.Created or GameInstallFolderStatus.AlreadyExists)
        {
            StatusSummary = result.StatusMessage;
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
