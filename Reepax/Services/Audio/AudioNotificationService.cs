using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.Services.Audio;

/// <summary>
/// Singleton service for audio notifications (download completed, download failed, and sound previews).
/// Utilizes WPF's native MediaPlayer with volume control, running safely on the UI dispatcher.
/// </summary>
public sealed class AudioNotificationService
{
    private static readonly Lazy<AudioNotificationService> _instance =
        new(() => new AudioNotificationService());

    public static AudioNotificationService Instance => _instance.Value;

    private AudioNotificationPlayback? _playback;
    internal Action<string, int>? NotificationRequestedForTesting { get; set; }
    internal Action<string, int>? PreviewRequestedForTesting { get; set; }

    private AudioNotificationService()
    {
    }

    /// <summary>
    /// Plays the configured download completion sound if enabled in settings.
    /// </summary>
    public void PlayCompletionSound(bool isPreview = false)
    {
        var settings = SettingsService.Instance.Settings;
        if (!isPreview && !settings.EnableCompletionSound)
        {
            return;
        }

        PlaySoundInternal("sounds_done", settings.SelectedCompletionSound, settings.CompletionSoundVolume, isPreview);
    }

    /// <summary>
    /// Plays the configured download failure sound if enabled in settings.
    /// </summary>
    public void PlayErrorSound(bool isPreview = false)
    {
        var settings = SettingsService.Instance.Settings;
        if (!isPreview && !settings.EnableErrorSound)
        {
            return;
        }

        PlaySoundInternal("sounds_error", settings.SelectedErrorSound, settings.ErrorSoundVolume, isPreview);
    }

    /// <summary>
    /// Plays a preview of a specific sound at the specified volume.
    /// </summary>
    public void PlayPreview(string folder, string fileName, int? volume = null, bool updateVolumeOnlyIfPlaying = false)
    {
        int defaultVol = folder.Contains("error", StringComparison.OrdinalIgnoreCase)
            ? SettingsService.Instance.Settings.ErrorSoundVolume
            : SettingsService.Instance.Settings.CompletionSoundVolume;
        int effectiveVolume = volume ?? defaultVol;
        PlaySoundInternal(folder, fileName, effectiveVolume, isPreview: true, updateVolumeOnlyIfPlaying);
    }

    private static SoundCatalog? CatalogFor(string folder) => folder switch
    {
        "sounds_done" => SoundCatalog.Completion,
        "sounds_error" => SoundCatalog.Failure,
        _ => null
    };

    public static string? ResolveSoundPath(string folder, string fileName) => CatalogFor(folder)?.Resolve(fileName);

    public static double ConvertToMediaPlayerVolume(int volumePercent)
    {
        // WAVs include 1.5x gain so 100% keeps the reference level and 150% stays within WPF's safe range.
        return 0.99 * Math.Clamp(volumePercent, 0, AppSettings.MaxSoundVolume) / AppSettings.MaxSoundVolume;
    }

    internal static string? ResolvePlayableSoundPath(string folder, string fileName)
    {
        var catalog = CatalogFor(folder);
        var path = catalog?.Resolve(fileName);
        return File.Exists(path) ? path : catalog?.Sounds.FirstOrDefault(sound => File.Exists(sound.FullPath))?.FullPath;
    }

    private readonly Dictionary<InteractionSound, InteractionVoice> _interactions = new();

    internal void PlaySwitch(bool enabled) => PlayInteraction(enabled ? InteractionSound.Toggle : InteractionSound.Untoggle);

    internal void PlayInteraction(InteractionSound sound, int? previewVolume = null)
    {
        var settings = SettingsService.Instance.Settings;
        int CurrentVolume() => sound switch
        {
            InteractionSound.Click when settings.EnableClickSound => settings.ClickSoundVolume,
            InteractionSound.Toggle when settings.EnableToggleSound => settings.ToggleSoundVolume,
            InteractionSound.Untoggle when settings.EnableUntoggleSound => settings.UntoggleSoundVolume,
            _ => 0
        };
        int volume = previewVolume ?? CurrentVolume();
        if (volume <= 0) return;
        if (DownloadPersistenceService.IsTestEnvironment)
        {
            (previewVolume.HasValue ? PreviewRequestedForTesting : NotificationRequestedForTesting)?.Invoke(sound.ToString(), volume);
            return;
        }

        // All input and slider events run on the WPF dispatcher.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || !dispatcher.CheckAccess() || dispatcher.HasShutdownStarted) return;
        try
        {
            if (!_interactions.TryGetValue(sound, out var player))
            {
                player = new InteractionVoice(() => new MediaAudioVoice(), new Uri(SoundCatalog.InteractionPath(sound)));
                _interactions.Add(sound, player);
                dispatcher.ShutdownStarted += (_, _) => player.Dispose();
            }
            player.Play(() => ConvertToMediaPlayerVolume(previewVolume ?? CurrentVolume()));
        }
        catch (Exception)
        {
            AppLogger.Warn("[Audio] Could not play interaction sound.");
        }
    }

    private void PlaySoundInternal(string folder, string fileName, int volumePercent, bool isPreview, bool updateVolumeOnlyIfPlaying = false)
    {
        string? resolvedPath = ResolvePlayableSoundPath(folder, fileName);
        if (resolvedPath == null)
        {
            AppLogger.Warn("[Audio] The configured sound asset is unavailable.");
            return;
        }

        if (DownloadPersistenceService.IsTestEnvironment)
        {
            (isPreview ? PreviewRequestedForTesting : NotificationRequestedForTesting)?.Invoke(folder, volumePercent);
            return;
        }

        var app = Application.Current;
        if (app?.Dispatcher == null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
        {
            // Headless context or application shutting down
            return;
        }

        try
        {
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return;
                    if (_playback == null)
                    {
                        _playback = new AudioNotificationPlayback(() => new MediaAudioVoice());
                        app.Dispatcher.ShutdownStarted += (_, _) => _playback.Dispose();
                    }
                    var source = new Uri(resolvedPath, UriKind.Absolute);
                    double volume = ConvertToMediaPlayerVolume(volumePercent);
                    if (isPreview) _playback.PlayPreview(source, volume, updateVolumeOnlyIfPlaying);
                    else _playback.PlayNotification(folder, source, volume, () =>
                    {
                        var settings = SettingsService.Instance.Settings;
                        bool error = string.Equals(folder, "sounds_error", StringComparison.Ordinal);
                        bool enabled = error ? settings.EnableErrorSound : settings.EnableCompletionSound;
                        return enabled ? ConvertToMediaPlayerVolume(error ? settings.ErrorSoundVolume : settings.CompletionSoundVolume) : 0;
                    });
                }
                catch (Exception)
                {
                    AppLogger.Warn("[Audio] Could not play an audio notification.");
                }
            }));
        }
        catch (Exception)
        {
            AppLogger.Warn("[Audio] Could not dispatch audio playback.");
        }
    }

    private sealed class MediaAudioVoice : IAudioNotificationVoice
    {
        private readonly MediaPlayer _player = new();
        public event Action? Opened;
        public event Action? Ended;
        public event Action? Failed;
        public double Volume { get => _player.Volume; set => _player.Volume = value; }

        internal MediaAudioVoice()
        {
            _player.MediaOpened += OnOpened;
            _player.MediaEnded += OnEnded;
            _player.MediaFailed += OnFailed;
        }

        private void OnOpened(object? sender, EventArgs args) => Opened?.Invoke();
        private void OnEnded(object? sender, EventArgs args) => Ended?.Invoke();
        private void OnFailed(object? sender, ExceptionEventArgs args) => Failed?.Invoke();
        public void Open(Uri source) => _player.Open(source);
        public void Play()
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
        }

        public void Dispose()
        {
            _player.MediaOpened -= OnOpened;
            _player.MediaEnded -= OnEnded;
            _player.MediaFailed -= OnFailed;
            _player.Close();
        }
    }
}
