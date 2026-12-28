using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Audio;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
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
    private string _selectedCompletionSound = SoundCatalog.Completion.DefaultSound;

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
    private string _selectedErrorSound = SoundCatalog.Failure.DefaultSound;

    partial void OnSelectedErrorSoundChanged(string value)
    {
        _settingsService.Settings.SelectedErrorSound = value;
        _settingsService.SaveSettings();
        OnPropertyChanged(nameof(SelectedErrorSoundDisplayName));
    }

    public bool AreSoundEffectsEnabled => EnableCompletionSound || EnableErrorSound ||
        EnableClickSound || EnableToggleSound || EnableUntoggleSound;

    public string SelectedCompletionSoundDisplayName => SoundCatalog.Completion.Selection(SelectedCompletionSound).Text;
    public string SelectedErrorSoundDisplayName => SoundCatalog.Failure.Selection(SelectedErrorSound).Text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreSoundEffectsEnabled))]
    private bool _enableClickSound;

    partial void OnEnableClickSoundChanged(bool value)
    {
        _settingsService.Settings.EnableClickSound = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreSoundEffectsEnabled))]
    private bool _enableToggleSound;

    partial void OnEnableToggleSoundChanged(bool value)
    {
        _settingsService.Settings.EnableToggleSound = value;
        _settingsService.SaveSettings();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AreSoundEffectsEnabled))]
    private bool _enableUntoggleSound;

    partial void OnEnableUntoggleSoundChanged(bool value)
    {
        _settingsService.Settings.EnableUntoggleSound = value;
        _settingsService.SaveSettings();
    }

    private int _clickSoundVolume = 35;
    public int ClickSoundVolume
    {
        get => _clickSoundVolume;
        set
        {
            int volume = Math.Clamp(value, 0, AppSettings.MaxSoundVolume);
            if (!SetProperty(ref _clickSoundVolume, volume)) return;
            _settingsService.Settings.ClickSoundVolume = volume;
            _settingsService.RequestSaveSettings();
        }
    }

    private int _toggleSoundVolume = 35;
    public int ToggleSoundVolume
    {
        get => _toggleSoundVolume;
        set
        {
            int volume = Math.Clamp(value, 0, AppSettings.MaxSoundVolume);
            if (!SetProperty(ref _toggleSoundVolume, volume)) return;
            _settingsService.Settings.ToggleSoundVolume = volume;
            _settingsService.RequestSaveSettings();
        }
    }

    private int _untoggleSoundVolume = 35;
    public int UntoggleSoundVolume
    {
        get => _untoggleSoundVolume;
        set
        {
            int volume = Math.Clamp(value, 0, AppSettings.MaxSoundVolume);
            if (!SetProperty(ref _untoggleSoundVolume, volume)) return;
            _settingsService.Settings.UntoggleSoundVolume = volume;
            _settingsService.RequestSaveSettings();
        }
    }

    private int _completionSoundVolume = 80;
    public int CompletionSoundVolume
    {
        get => _completionSoundVolume;
        set
        {
            int clamped = Math.Clamp(value, 0, AppSettings.MaxSoundVolume);
            if (SetProperty(ref _completionSoundVolume, clamped))
            {
                _settingsService.Settings.CompletionSoundVolume = clamped;
                _settingsService.RequestSaveSettings();
            }
        }
    }

    private int _errorSoundVolume = 80;
    public int ErrorSoundVolume
    {
        get => _errorSoundVolume;
        set
        {
            int clamped = Math.Clamp(value, 0, AppSettings.MaxSoundVolume);
            if (SetProperty(ref _errorSoundVolume, clamped))
            {
                _settingsService.Settings.ErrorSoundVolume = clamped;
                _settingsService.RequestSaveSettings();
            }
        }
    }

    public IReadOnlyList<SoundOption> CompletionSoundOptions => SoundCatalog.Completion.Sounds;
    public IReadOnlyList<SoundOption> ErrorSoundOptions => SoundCatalog.Failure.Sounds;
    private static string[] AvailableCompletionSounds => AppSettings.ValidCompletionSounds;
    private static string[] AvailableErrorSounds => AppSettings.ValidErrorSounds;

    [RelayCommand]
    public void SelectAndPreviewCompletionSound(string? soundFileName)
    {
        if (string.IsNullOrWhiteSpace(soundFileName)) return;
        SelectedCompletionSound = SoundCatalog.Completion.SanitizeSelection(soundFileName);
        AudioNotificationService.Instance.PlayPreview("sounds_done", SelectedCompletionSound, CompletionSoundVolume);
    }

    [RelayCommand]
    public void SelectAndPreviewErrorSound(string? soundFileName)
    {
        if (string.IsNullOrWhiteSpace(soundFileName)) return;
        SelectedErrorSound = SoundCatalog.Failure.SanitizeSelection(soundFileName);
        AudioNotificationService.Instance.PlayPreview("sounds_error", SelectedErrorSound, ErrorSoundVolume);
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
        AudioNotificationService.Instance.PlayPreview("sounds_done", SelectedCompletionSound, CompletionSoundVolume, updateVolumeOnlyIfPlaying: true);
    }

    [RelayCommand]
    public void PreviewErrorVolumeSound()
    {
        AudioNotificationService.Instance.PlayPreview("sounds_error", SelectedErrorSound, ErrorSoundVolume, updateVolumeOnlyIfPlaying: true);
    }

    [RelayCommand]
    public void PreviewVolumeSound()
    {
        PreviewCompletionVolumeSound();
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
}
