using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Audio;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.Verification;
using Xunit;

namespace Reepax.Tests;

public class AudioNotificationTests
{
    [Fact]
    public async Task CancellingVerification_DoesNotAnnounceSuccessOrFailure()
    {
        var settings = SettingsService.Instance.Settings;
        var audio = AudioNotificationService.Instance;
        var previous = (settings.CompletionSoundTrigger, settings.EnableChecksumVerification,
            settings.EnableCompletionSound, settings.EnableErrorSound, audio.NotificationRequestedForTesting);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new QueueManager(false, async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        var item = new DownloadItem { FileName = "payload.bin", Status = DownloadStatus.Completed };
        var sounds = new List<string>();
        try
        {
            settings.CompletionSoundTrigger = CompletionSoundTrigger.IndividualFiles;
            settings.EnableChecksumVerification = settings.EnableCompletionSound = settings.EnableErrorSound = true;
            audio.NotificationRequestedForTesting = (category, _) => sounds.Add(category);
            var completion = queue.HandleDownloadCompleted(item);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await queue.StopCompletionsForRemovalAsync([item]).WaitAsync(TimeSpan.FromSeconds(10));
            await completion;
            await queue.ReleaseItemsFromRemovalAsync([item], removed: true);
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.Empty(sounds);
        }
        finally
        {
            (settings.CompletionSoundTrigger, settings.EnableChecksumVerification,
                settings.EnableCompletionSound, settings.EnableErrorSound, audio.NotificationRequestedForTesting) = previous;
        }
    }

    [Theory]
    [InlineData(CompletionSoundTrigger.IndividualFiles, true, true)]
    [InlineData(CompletionSoundTrigger.EntirePackage, true, true)]
    [InlineData(CompletionSoundTrigger.IndividualFiles, false, true)]
    [InlineData(CompletionSoundTrigger.IndividualFiles, true, false)]
    public async Task RejectedArchive_OnlyReportsFinalFailure(CompletionSoundTrigger trigger, bool enabled, bool newTransfer)
    {
        var settings = SettingsService.Instance.Settings;
        var audio = AudioNotificationService.Instance;
        var previous = (settings.CompletionSoundTrigger, settings.EnableChecksumVerification,
            settings.MaxAutoRetryOnCorruption, settings.EnableCompletionSound, settings.EnableErrorSound,
            audio.NotificationRequestedForTesting);
        var directory = Directory.CreateTempSubdirectory("RejectedAudio_");
        var path = Path.Combine(directory.FullName, "payload.zip");
        byte[] bytes = Enumerable.Range(0, 91).Select(i => (byte)i).ToArray();
        var item = new DownloadItem { FileName = "payload.zip", SaveFilePath = path, TotalBytes = bytes.Length,
            DownloadedBytes = bytes.Length, Status = DownloadStatus.Completed };
        var queue = new QueueManager(false);
        var sounds = new List<string>();
        try
        {
            settings.CompletionSoundTrigger = trigger;
            settings.EnableChecksumVerification = settings.EnableCompletionSound = true;
            settings.EnableErrorSound = enabled;
            settings.MaxAutoRetryOnCorruption = 1;
            audio.NotificationRequestedForTesting = (category, _) => sounds.Add(category);
            File.WriteAllBytes(path, bytes);
            await queue.HandleDownloadCompleted(item, newTransfer).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Queued, item.Status);
            Assert.Equal(1, item.RetryCount);
            Assert.Empty(sounds);
            File.WriteAllBytes(path, bytes);
            item.DownloadedBytes = bytes.Length;
            item.Status = DownloadStatus.Completed;
            await queue.HandleDownloadCompleted(item, newTransfer).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(DownloadFailureKind.InvalidArchive, item.FailureDetails?.Kind);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(enabled && newTransfer ? new[] { "sounds_error" } : Array.Empty<string>(), sounds);
        }
        finally
        {
            (settings.CompletionSoundTrigger, settings.EnableChecksumVerification,
                settings.MaxAutoRetryOnCorruption, settings.EnableCompletionSound, settings.EnableErrorSound,
                audio.NotificationRequestedForTesting) = previous;
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(CompletionSoundTrigger.IndividualFiles, true, true)]
    [InlineData(CompletionSoundTrigger.EntirePackage, true, true)]
    [InlineData(CompletionSoundTrigger.IndividualFiles, false, false)]
    [InlineData(CompletionSoundTrigger.EntirePackage, false, false)]
    [InlineData(CompletionSoundTrigger.IndividualFiles, false, true)]
    [InlineData(CompletionSoundTrigger.IndividualFiles, true, false)]
    public async Task NativeTransferSounds_OnlyNotifyOncePerTransfer(
        CompletionSoundTrigger trigger, bool completionEnabled, bool errorEnabled)
    {
        var settings = SettingsService.Instance.Settings;
        var previous = (settings.CompletionSoundTrigger, settings.EnableCompletionSound, settings.EnableErrorSound,
            settings.CompletionSoundVolume, settings.ErrorSoundVolume);
        var audio = AudioNotificationService.Instance;
        var previousObserver = audio.NotificationRequestedForTesting;
        var sounds = new System.Collections.Concurrent.ConcurrentQueue<(string, int)>();
        var completedSound = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int checks = 0;
        var queue = new QueueManager(false, (item, token) =>
        {
            Interlocked.Increment(ref checks);
            return ChecksumVerificationService.Instance.VerifyFileIntegrityAsync(item, token);
        });
        var host = new QueueManagerTests.FakeBrowserWindowHost();
        queue.BrowserHost = host;
        var directory = Directory.CreateTempSubdirectory("TransferSounds_");
        var package = new DownloadPackage { Name = "Files", IsCustomName = true, SaveDirectory = directory.FullName,
            AutoResolveHostLinks = false, AutoExtractArchives = false };
        var item = new DownloadItem { FileName = "data.bin", OriginalUrl = "https://download.example.test/page",
            SaveFilePath = Path.Combine(directory.FullName, "data.bin") };
        package.AddItems([item]);
        queue.Packages.Add(package);
        var verified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DownloadItem.IsVerifyingIntegrity) && !item.IsVerifyingIntegrity)
                verified.TrySetResult();
        };
        try
        {
            (settings.CompletionSoundTrigger, settings.EnableCompletionSound, settings.EnableErrorSound,
                settings.CompletionSoundVolume, settings.ErrorSoundVolume) = (trigger, completionEnabled, errorEnabled, 37, 68);
            audio.NotificationRequestedForTesting = (folder, volume) =>
            {
                sounds.Enqueue((folder, volume));
                if (folder == "sounds_done") completedSound.TrySetResult(package.HasCompletedNotified);
            };
            queue.StartQueue();
            queue.OnNativeTransferStopped(1);
            await queue.OnBrowserNativeDownloadCompletedAsync(1, false, "interrupted", null);
            Assert.Equal(DownloadStatus.Paused, item.Status);
            Assert.Empty(sounds);

            item.Status = DownloadStatus.Queued;
            queue.StartQueue();
            await queue.OnBrowserNativeDownloadCompletedAsync(2, false, "interrupted", null);
            await queue.OnBrowserNativeDownloadCompletedAsync(2, false, "interrupted", null);
            Assert.Equal(DownloadStatus.Failed, item.Status);
            Assert.Equal(0, checks);
            var expected = new List<(string, int)>();
            if (errorEnabled) expected.Add(("sounds_error", 68));
            Assert.Equal(expected, sounds);

            item.Status = DownloadStatus.Queued;
            queue.StartQueue();
            byte[] data = [1, 2, 3, 4];
            File.WriteAllBytes(item.SaveFilePath!, data);
            await queue.OnBrowserNativeDownloadCompletedAsync(3, true, null, item.SaveFilePath);
            await queue.OnBrowserNativeDownloadCompletedAsync(3, true, null, item.SaveFilePath);
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(1, checks);
            Assert.Equal(data, File.ReadAllBytes(item.SaveFilePath!));
            if (completionEnabled)
            {
                bool packageClaimed = await completedSound.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(trigger == CompletionSoundTrigger.EntirePackage, packageClaimed);
                expected.Add(("sounds_done", 37));
            }
            queue.NotifyPackageCompletionIfEligible(package);
            Assert.True(package.HasCompletedNotified);
            Assert.Equal(expected, sounds);
            Assert.Equal((37, 68), (settings.CompletionSoundVolume, settings.ErrorSoundVolume));
        }
        finally
        {
            queue.StopQueue();
            await queue.StopCompletionsForRemovalAsync([item]);
            audio.NotificationRequestedForTesting = previousObserver;
            (settings.CompletionSoundTrigger, settings.EnableCompletionSound, settings.EnableErrorSound,
                settings.CompletionSoundVolume, settings.ErrorSoundVolume) = previous;
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HttpTransferSounds_NotifyForEachFileAndFailure()
    {
        var files = new Dictionary<string, byte[]> { ["one.bin"] = [1, 2], ["two.bin"] = [3, 4] };
        await using var fixture = await PackagePipelineFixture.CreateForFilesAsync(files);
        var settings = SettingsService.Instance.Settings;
        var previousTrigger = settings.CompletionSoundTrigger;
        var audio = AudioNotificationService.Instance;
        var previousObserver = audio.NotificationRequestedForTesting;
        var sounds = new List<string>();
        try
        {
            settings.CompletionSoundTrigger = CompletionSoundTrigger.IndividualFiles;
            settings.EnableCompletionSound = settings.EnableErrorSound = true;
            audio.NotificationRequestedForTesting = (folder, _) => sounds.Add(folder);
            foreach (var item in fixture.Package.Items)
            {
                await fixture.DownloadFileAsync(item);
                Assert.Equal(files[item.FileName], File.ReadAllBytes(item.SaveFilePath!));
            }
            Assert.Equal(0, fixture.PackageSounds);
            var completed = fixture.Package.Items[0];
            await QueueManager.Instance.StopCompletionsForRemovalAsync([completed]);
            completed.IsVerifyingIntegrity = true;
            await QueueManager.Instance.ReleaseItemsFromRemovalAsync([completed], removed: false);
            Assert.True(completed.IsReadyForPostProcessing);
            fixture.Engine.TriggerDownloadFailedForTesting(new DownloadItem(), new IOException("Interrupted"));
            Assert.Equal(new[] { "sounds_done", "sounds_done", "sounds_error" }, sounds);
        }
        finally
        {
            audio.NotificationRequestedForTesting = previousObserver;
            settings.CompletionSoundTrigger = previousTrigger;
        }
    }

    [Theory]
    [InlineData("missing.mp3")]
    [InlineData("\0invalid.mp3")]
    public void UnavailableSound_UsesTheBundledDefaultWithoutThrowing(string fileName)
    {
        var resolved = AudioNotificationService.ResolvePlayableSoundPath("sounds_done", fileName);
        Assert.NotNull(resolved);
        Assert.Equal("crest.wav", Path.GetFileName(resolved));
        Assert.Equal("downlink.wav", Path.GetFileName(AudioNotificationService.ResolvePlayableSoundPath("sounds_error", fileName)));
        Assert.True(File.Exists(resolved));
        Assert.Null(AudioNotificationService.ResolvePlayableSoundPath("unavailable", fileName));
    }

    [Fact]
    public void Notifications_FinishBeforeTheNextSoundStartsAndIgnoreStaleEvents()
    {
        var voices = new List<FakeAudioVoice>();
        long now = 0;
        using var playback = CreatePlayback(voices, () => now);
        playback.PlayNotification("completion", SoundUri("first"), 0.8);
        var first = Assert.Single(voices);
        Assert.Equal(0, first.PlayCalls);
        var staleOpened = first.OpenedSnapshot;
        var staleEnded = first.EndedSnapshot;
        first.RaiseOpened();
        Assert.Equal(1, first.PlayCalls);
        now = 600;
        playback.PlayNotification("error", SoundUri("second"), 0.5);
        Assert.Single(voices);
        Assert.Equal(0, first.DisposeCalls);
        first.RaiseEnded();
        Assert.Equal(1, first.DisposeCalls);
        Assert.Equal(2, voices.Count);
        var second = voices[1];
        Assert.Equal(SoundUri("second"), second.Source);
        staleOpened?.Invoke();
        staleEnded?.Invoke();
        Assert.Equal(0, second.DisposeCalls);
        second.RaiseOpened();
        second.RaiseOpened();
        Assert.Equal(1, second.PlayCalls);
        second.RaiseEnded();
        Assert.Equal(1, second.DisposeCalls);
    }

    [Fact]
    public void NotificationBursts_CoalesceWithoutDroppingErrorsOrCreatingAnUnboundedQueue()
    {
        var voices = new List<FakeAudioVoice>();
        long now = 0;
        using var playback = CreatePlayback(voices, () => now);
        playback.PlayNotification("completion", SoundUri("first"), 0.8);
        now = 100;
        playback.PlayNotification("error", SoundUri("error"), 0.6);
        for (int index = 0; index < 30; index++)
        {
            now += 600;
            playback.PlayNotification("completion", SoundUri("latest"), 0.8);
        }
        Assert.Single(voices);
        Assert.Equal(0, voices[0].DisposeCalls);
        voices[0].RaiseEnded();
        Assert.Equal(SoundUri("error"), voices[1].Source);
        voices[1].RaiseEnded();
        Assert.Equal(SoundUri("latest"), voices[2].Source);
        voices[2].RaiseEnded();
        Assert.Equal(3, voices.Count);
        Assert.All(voices, voice => Assert.Equal(1, voice.DisposeCalls));
    }

    [Fact]
    public void PreviewVolumeChanges_KeepPlaybackPositionAndDoNotInterruptNotifications()
    {
        var voices = new List<FakeAudioVoice>();
        using var playback = CreatePlayback(voices, () => 0);
        var source = SoundUri("preview");
        playback.PlayPreview(source, 0.8, updateVolumeOnlyIfPlaying: false);
        playback.PlayPreview(source, 0.3, updateVolumeOnlyIfPlaying: true);
        Assert.Single(voices);
        voices[0].RaiseOpened();
        Assert.Equal(0.3, voices[0].Volume);
        playback.PlayPreview(source, 0.2, updateVolumeOnlyIfPlaying: true);
        Assert.Equal(1, voices[0].OpenCalls);
        Assert.Equal(1, voices[0].PlayCalls);
        Assert.Equal(0.2, voices[0].Volume);
        playback.PlayNotification("completion", SoundUri("notification"), 0.6);
        voices[1].RaiseOpened();
        Assert.Equal(0, voices[0].DisposeCalls);
        playback.PlayPreview(SoundUri("replacement"), 0.4, updateVolumeOnlyIfPlaying: false);
        Assert.Equal(1, voices[0].DisposeCalls);
        Assert.Equal(0, voices[1].DisposeCalls);
        Assert.Equal(3, voices.Count);
    }

    [Fact]
    public void PlaybackFailureAndShutdown_ReleasePlayersAndPreventLatePlayback()
    {
        var voices = new List<FakeAudioVoice>();
        using var playback = CreatePlayback(voices, () => 0);
        playback.PlayNotification("completion", SoundUri("first"), 0.8);
        playback.PlayNotification("error", SoundUri("second"), 0.7);
        voices[0].RaiseFailed();
        Assert.Equal(1, voices[0].DisposeCalls);
        Assert.Equal(2, voices.Count);
        playback.PlayPreview(SoundUri("preview"), 0.5, updateVolumeOnlyIfPlaying: false);
        var lateOpened = voices[1].OpenedSnapshot;
        playback.Dispose();
        lateOpened?.Invoke();
        playback.PlayNotification("error", SoundUri("ignored"), 0.8);
        Assert.Equal(3, voices.Count);
        Assert.All(voices, voice => Assert.Equal(1, voice.DisposeCalls));
        Assert.Equal(0, voices[1].PlayCalls);
    }

    [Fact]
    public void QueuedNotifications_RespectUpdatedVolumeAndDisabledSounds()
    {
        var voices = new List<FakeAudioVoice>();
        long now = 0;
        double completionVolume = 0.8;
        double errorVolume = 0.7;
        using var playback = CreatePlayback(voices, () => now);
        playback.PlayNotification("completion", SoundUri("first"), completionVolume, () => completionVolume);
        now = 600;
        playback.PlayNotification("completion", SoundUri("muted"), completionVolume, () => completionVolume);
        playback.PlayNotification("error", SoundUri("error"), errorVolume, () => errorVolume);
        completionVolume = 0;
        errorVolume = 0.2;
        voices[0].RaiseEnded();
        Assert.Equal(2, voices.Count);
        Assert.Equal(SoundUri("error"), voices[1].Source);
        voices[1].RaiseOpened();
        Assert.Equal(0.2, voices[1].Volume);
        Assert.Equal(1, voices[1].PlayCalls);
    }

    [Fact]
    public void InteractionSounds_ReusePlayersWithoutThrottlingAndRecoverFromFailure()
    {
        var voices = new List<FakeAudioVoice>();
        var source = SoundUri("click");
        using var player = new InteractionVoice(() =>
        {
            var voice = new FakeAudioVoice();
            voices.Add(voice);
            return voice;
        }, source);
        double volume = 0.4;
        player.Play(() => volume);
        var first = Assert.Single(voices);
        Assert.Equal(source, first.Source);
        volume = 0;
        first.RaiseOpened();
        Assert.Equal(0, first.PlayCalls);
        for (int i = 0; i < 10; i++) player.Play(() => 0.15);
        Assert.Equal(10, first.PlayCalls);
        Assert.Equal(0.15, first.Volume);
        Assert.Equal(1, first.OpenCalls);
        first.RaiseFailed();
        Assert.Equal(1, first.DisposeCalls);
        player.Play(() => 0.3);
        Assert.Equal(2, voices.Count);
        player.Dispose();
        voices[1].OpenedSnapshot?.Invoke();
        Assert.Equal(0, voices[1].PlayCalls);
        Assert.Equal(1, voices[1].DisposeCalls);
        player.Play(() => 0.4);
        Assert.Equal(2, voices.Count);
    }

    private static Uri SoundUri(string name) => new("https://example.invalid/" + name + ".mp3");

    private static AudioNotificationPlayback CreatePlayback(List<FakeAudioVoice> voices, Func<long> timestamp) => new(() =>
    {
        var voice = new FakeAudioVoice();
        voices.Add(voice);
        return voice;
    }, timestamp);

    private sealed class FakeAudioVoice : IAudioNotificationVoice
    {
        public event Action? Opened;
        public event Action? Ended;
        public event Action? Failed;
        public double Volume { get; set; }
        internal Uri? Source;
        internal int OpenCalls;
        internal int PlayCalls;
        internal int DisposeCalls;
        internal Action? OpenedSnapshot;
        internal Action? EndedSnapshot;
        public void Open(Uri source)
        {
            Source = source;
            OpenCalls++;
            OpenedSnapshot = Opened;
            EndedSnapshot = Ended;
        }
        public void Play() => PlayCalls++;
        public void Dispose() => DisposeCalls++;
        internal void RaiseOpened() => Opened?.Invoke();
        internal void RaiseEnded() => Ended?.Invoke();
        internal void RaiseFailed() => Failed?.Invoke();
    }

    [Fact]
    public void AudioAssets_ResolveOnlyWithinTheirOwnCategory()
    {
        foreach (var category in new[] { "sounds_done", "sounds_error" })
        {
            var catalog = category == "sounds_done" ? SoundCatalog.Completion : SoundCatalog.Failure;
            Assert.Equal(7, catalog.Sounds.Count);
            foreach (var sound in catalog.Sounds)
            {
                Assert.Equal(sound.FullPath, AudioNotificationService.ResolveSoundPath(category, sound.Value));
                Assert.Null(AudioNotificationService.ResolveSoundPath(category == "sounds_done" ? "sounds_error" : "sounds_done", sound.Value));
                Assert.True(File.Exists(sound.FullPath));
            }
        }
    }

    [Theory]
    [InlineData("sounds_done", "CompletionSoundButton")]
    [InlineData("sounds_error", "ErrorSoundButton")]
    public void SoundCatalog_MatchesBundledAssetsMenusAndPersistedSettings(string folder, string selectorName)
    {
        bool completion = folder == "sounds_done";
        var catalog = completion ? AppSettings.ValidCompletionSounds : AppSettings.ValidErrorSounds;
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Reepax"));
        var directory = completion ? "completion" : "failure";
        var files = Directory.GetFiles(Path.Combine(project, "Assets", "sounds", directory), "*.wav")
            .Select(path => $"sounds/{directory}/" + Path.GetFileName(path)).ToArray();
        Assert.Equal(catalog.OrderBy(name => name, StringComparer.Ordinal), files.OrderBy(name => name, StringComparer.Ordinal));
        var view = XDocument.Load(Path.Combine(project, "Views", "SettingsView.xaml"));
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var selector = Assert.Single(view.Descendants(), element => element.Name.LocalName == "SingleChoiceDropdown" &&
            (string?)element.Attribute(xaml + "Name") == selectorName);
        string prefix = completion ? "Completion" : "Error";
        Assert.Equal("{Binding Selected" + prefix + "Sound, Mode=TwoWay}", (string?)selector.Attribute("SelectedValue"));
        Assert.Equal(prefix + "Sound_SelectionCommitted", (string?)selector.Attribute("SelectionCommitted"));
        Assert.Equal("{Binding " + prefix + "SoundOptions}", (string?)selector.Attribute("ItemsSource"));
        Assert.Equal("7", (string?)selector.Attribute("MaxVisibleItems"));
        Assert.Empty(AppSettings.ValidCompletionSounds.Intersect(AppSettings.ValidErrorSounds));
        foreach (var sound in catalog)
        {
            var settings = new AppSettings();
            if (completion) settings.SelectedCompletionSound = sound;
            else settings.SelectedErrorSound = sound;
            var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
            AppSettings.SanitizeSoundSettings(restored);
            Assert.Equal(sound, completion ? restored.SelectedCompletionSound : restored.SelectedErrorSound);
        }
    }

    [Fact]
    public void AppSettings_AudioProperties_DefaultValues()
    {
        var settings = new AppSettings();

        Assert.False(settings.EnableClickSound || settings.EnableToggleSound || settings.EnableUntoggleSound);
        Assert.Equal((35, 35, 35), (settings.ClickSoundVolume, settings.ToggleSoundVolume, settings.UntoggleSoundVolume));
        Assert.False(settings.EnableCompletionSound);
        Assert.Equal("sounds/completion/crest.wav", settings.SelectedCompletionSound);
        Assert.False(settings.EnableErrorSound);
        Assert.Equal("sounds/failure/downlink.wav", settings.SelectedErrorSound);
        Assert.Equal(80, settings.SoundVolume);
        Assert.Equal(80, settings.CompletionSoundVolume);
        Assert.Equal(80, settings.ErrorSoundVolume);
    }

    [Fact]
    public void AppSettings_AudioProperties_JsonRoundTrip()
    {
        var original = new AppSettings
        {
            EnableCompletionSound = false,
            SelectedCompletionSound = "sounds/completion/ripple.wav",
            EnableErrorSound = false,
            SelectedErrorSound = "sounds/failure/nightfall.wav",
            SoundVolume = 45,
            CompletionSoundVolume = 65,
            ErrorSoundVolume = 90
        };

        string json = JsonSerializer.Serialize(original);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

        Assert.NotNull(deserialized);
        Assert.False(deserialized.EnableCompletionSound);
        Assert.Equal("sounds/completion/ripple.wav", deserialized.SelectedCompletionSound);
        Assert.False(deserialized.EnableErrorSound);
        Assert.Equal("sounds/failure/nightfall.wav", deserialized.SelectedErrorSound);
        Assert.Equal(65, deserialized.CompletionSoundVolume);
        Assert.Equal(90, deserialized.ErrorSoundVolume);
    }

    [Fact]
    public void AppSettings_AudioProperties_LegacySoundVolume_DeserializesToBothVolumes()
    {
        string legacyJson = "{\"SoundVolume\":45}";
        var deserialized = JsonSerializer.Deserialize<AppSettings>(legacyJson);

        Assert.NotNull(deserialized);
        Assert.Equal(45, deserialized.CompletionSoundVolume);
        Assert.Equal(45, deserialized.ErrorSoundVolume);
    }

    [Fact]
    public void AudioNotificationService_HeadlessSafety_DoesNotThrow()
    {
        var service = AudioNotificationService.Instance;

        // Calling audio playback methods in a test runner without an active WPF Application must execute safely without throwing.
        var ex1 = Record.Exception(() => service.PlayCompletionSound());
        Assert.Null(ex1);

        var ex2 = Record.Exception(() => service.PlayErrorSound());
        Assert.Null(ex2);

        var ex3 = Record.Exception(() => service.PlayPreview("sounds_done", "sounds/completion/crest.wav", 50));
        Assert.Null(ex3);

        var ex4 = Record.Exception(() => service.PlayPreview("sounds_error", "sounds/failure/nightfall.wav", 100));
        Assert.Null(ex4);
    }

    [Fact]
    public void AudioNotificationService_ResolveSoundPath_InvalidInput_ReturnsNullOrFallbackGracefully()
    {
        Assert.Null(AudioNotificationService.ResolveSoundPath("", ""));
        Assert.Null(AudioNotificationService.ResolveSoundPath("sounds_done", ""));
        Assert.Null(AudioNotificationService.ResolveSoundPath("", "sounds/completion/crest.wav"));

        string? nonExistent = AudioNotificationService.ResolveSoundPath("non_existent_folder", "missing.mp3");
        Assert.Null(nonExistent);
    }

    [Theory]
    [InlineData("Settings_Card_Sounds_Title")]
    [InlineData("Settings_Card_Sounds_Subtitle")]
    [InlineData("Settings_Sound_Volume_Title")]
    [InlineData("Settings_Sound_Volume_InlineTitle")]
    [InlineData("Settings_Sound_Volume_Subtitle")]
    [InlineData("Settings_Sound_Completion_Title")]
    [InlineData("Settings_Sound_Completion_Subtitle")]
    [InlineData("Settings_Sound_Trigger_Title")]
    [InlineData("Settings_Sound_Trigger_Subtitle")]
    [InlineData("Settings_Sound_Trigger_EntirePackage")]
    [InlineData("Settings_Sound_Trigger_IndividualFiles")]
    [InlineData("Settings_Sound_Click_Title")]
    [InlineData("Settings_Sound_Click_Subtitle")]
    [InlineData("Settings_Sound_Toggle_Title")]
    [InlineData("Settings_Sound_Toggle_Subtitle")]
    [InlineData("Settings_Sound_Untoggle_Title")]
    [InlineData("Settings_Sound_Untoggle_Subtitle")]
    [InlineData("Settings_Sound_Error_Title")]
    [InlineData("Settings_Sound_Error_Subtitle")]
    [InlineData("Settings_Sound_Chip_ToolTip")]
    [InlineData("Settings_Sound_Chip_Label")]
    public void Localization_AudioNotificationKeys_ExistInBothLanguages(string key)
    {
        Assert.True(Strings_de.Map.ContainsKey(key), $"Key '{key}' is missing in Strings_de");
        Assert.False(string.IsNullOrWhiteSpace(Strings_de.Map[key]), $"Value for '{key}' is empty in Strings_de");

        Assert.True(Strings_en.Map.ContainsKey(key), $"Key '{key}' is missing in Strings_en");
        Assert.False(string.IsNullOrWhiteSpace(Strings_en.Map[key]), $"Value for '{key}' is empty in Strings_en");
    }

    [Theory]
    [InlineData("sounds/completion/crest.wav", "Crest")]
    [InlineData("sounds/completion/ping.wav", "Ping")]
    [InlineData("sounds/completion/release.wav", "Release")]
    [InlineData("sounds/completion/ripple.wav", "Ripple")]
    [InlineData("sounds/completion/signal.wav", "Signal")]
    [InlineData("sounds/completion/summit.wav", "Summit")]
    [InlineData(null, "Crest")]
    [InlineData("", "Crest")]
    public void MainViewModel_SoundDisplayName_FormatsCorrectly(string? soundFile, string expected)
    {
        var vm = new ViewModels.MainViewModel();
        vm.SelectedCompletionSound = soundFile!;
        Assert.Equal(expected, vm.SelectedCompletionSoundDisplayName);
    }

    [Fact]
    public void MainViewModel_AreSoundEffectsEnabled_ReflectsAllChannels()
    {
        var vm = new ViewModels.MainViewModel();

        vm.EnableCompletionSound = true;
        vm.EnableErrorSound = true;
        Assert.True(vm.AreSoundEffectsEnabled);

        vm.EnableCompletionSound = false;
        vm.EnableErrorSound = true;
        Assert.True(vm.AreSoundEffectsEnabled);

        vm.EnableCompletionSound = true;
        vm.EnableErrorSound = false;
        Assert.True(vm.AreSoundEffectsEnabled);

        vm.EnableCompletionSound = false;
        vm.EnableErrorSound = false;
        Assert.False(vm.AreSoundEffectsEnabled);
        vm.EnableClickSound = true;
        Assert.True(vm.AreSoundEffectsEnabled);
        vm.EnableClickSound = false;
        vm.EnableToggleSound = true;
        Assert.True(vm.AreSoundEffectsEnabled);
        vm.EnableToggleSound = false;
        vm.EnableUntoggleSound = true;
        Assert.True(vm.AreSoundEffectsEnabled);
        vm.EnableUntoggleSound = false;
        Assert.False(vm.AreSoundEffectsEnabled);
    }

    [Fact]
    public void MainViewModel_SoundProperties_FiresPropertyChangedNotifications()
    {
        var vm = new ViewModels.MainViewModel();
        var triggered = new System.Collections.Generic.List<string>();
        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName != null)
                triggered.Add(e.PropertyName);
        };

        vm.SelectedCompletionSound = "sounds/completion/release.wav";
        Assert.Contains(nameof(vm.SelectedCompletionSoundDisplayName), triggered);

        vm.SelectedErrorSound = "sounds/failure/nightfall.wav";
        Assert.Contains(nameof(vm.SelectedErrorSoundDisplayName), triggered);

        vm.EnableCompletionSound = true;
        Assert.Contains(nameof(vm.AreSoundEffectsEnabled), triggered);
    }

    [Fact]
    public void MainViewModel_CycleCompletionSound_CyclesCorrectly()
    {
        var vm = new ViewModels.MainViewModel
        {
            SelectedCompletionSound = "sounds/completion/crest.wav"
        };

        // Forward cycling includes the newly registered sounds.
        vm.CycleCompletionSound(true);
        Assert.Equal("sounds/completion/ping.wav", vm.SelectedCompletionSound);

        vm.CycleCompletionSound(true);
        Assert.Equal("sounds/completion/release.wav", vm.SelectedCompletionSound);

        vm.SelectedCompletionSound = "sounds/completion/ripple.wav";
        vm.CycleCompletionSound(true);
        Assert.Equal("sounds/completion/signal.wav", vm.SelectedCompletionSound);
        vm.CycleCompletionSound(true);
        Assert.Equal("sounds/completion/summit.wav", vm.SelectedCompletionSound);
        vm.SelectedCompletionSound = AppSettings.ValidCompletionSounds[^1];
        vm.CycleCompletionSound(true);
        Assert.Equal("sounds/completion/crest.wav", vm.SelectedCompletionSound);

        // Backward cycling wraps to the final registered sound.
        vm.CycleCompletionSound(false);
        Assert.Equal(AppSettings.ValidCompletionSounds[^1], vm.SelectedCompletionSound);

        vm.CycleCompletionSound(false);
        Assert.Equal(AppSettings.ValidCompletionSounds[^2], vm.SelectedCompletionSound);
    }

    [Fact]
    public void MainViewModel_CycleErrorSound_CyclesCorrectly()
    {
        var vm = new ViewModels.MainViewModel
        {
            SelectedErrorSound = "sounds/failure/downlink.wav"
        };

        // Forward cycling includes the newly registered sounds.
        vm.CycleErrorSound(true);
        Assert.Equal("sounds/failure/nightfall.wav", vm.SelectedErrorSound);

        vm.CycleErrorSound(true);
        Assert.Equal("sounds/failure/nudge.wav", vm.SelectedErrorSound);
        vm.SelectedErrorSound = AppSettings.ValidErrorSounds[^1];
        vm.CycleErrorSound(true);
        Assert.Equal("sounds/failure/downlink.wav", vm.SelectedErrorSound);

        // Backward cycling wraps to the final registered sound.
        vm.CycleErrorSound(false);
        Assert.Equal(AppSettings.ValidErrorSounds[^1], vm.SelectedErrorSound);

        vm.CycleErrorSound(false);
        Assert.Equal(AppSettings.ValidErrorSounds[^2], vm.SelectedErrorSound);
    }

    [Fact]
    public void MainViewModel_SelectAndPreview_UpdatesSelectedSoundAndDisplayName()
    {
        var vm = new ViewModels.MainViewModel();

        vm.SelectAndPreviewCompletionSound("sounds/completion/tine.wav");
        Assert.Equal("sounds/completion/tine.wav", vm.SelectedCompletionSound);
        Assert.Equal("Tine", vm.SelectedCompletionSoundDisplayName);

        vm.SelectAndPreviewCompletionSound("sounds/completion/ripple.wav");
        Assert.Equal("sounds/completion/ripple.wav", vm.SelectedCompletionSound);
        Assert.Equal("Ripple", vm.SelectedCompletionSoundDisplayName);

        vm.SelectAndPreviewErrorSound("sounds/failure/nightfall.wav");
        Assert.Equal("sounds/failure/nightfall.wav", vm.SelectedErrorSound);
        Assert.Equal("Nightfall", vm.SelectedErrorSoundDisplayName);
    }

    [Fact]
    public void MainViewModel_VolumeProperties_ClampAndPersist()
    {
        var vm = new ViewModels.MainViewModel();

        vm.CompletionSoundVolume = 42;
        Assert.Equal(42, vm.CompletionSoundVolume);

        vm.CompletionSoundVolume = 150;
        Assert.Equal(150, vm.CompletionSoundVolume);

        vm.CompletionSoundVolume = -20;
        Assert.Equal(0, vm.CompletionSoundVolume);

        vm.ErrorSoundVolume = 65;
        Assert.Equal(65, vm.ErrorSoundVolume);

        vm.ErrorSoundVolume = 200;
        Assert.Equal(150, vm.ErrorSoundVolume);

        vm.ErrorSoundVolume = -5;
        Assert.Equal(0, vm.ErrorSoundVolume);

        // Preview volume methods must execute without throwing
        var ex1 = Record.Exception(() => vm.PreviewCompletionVolumeSound());
        Assert.Null(ex1);

        var ex2 = Record.Exception(() => vm.PreviewErrorVolumeSound());
        Assert.Null(ex2);
    }

    [Fact]
    public void AppSettings_CompletionSoundTrigger_DefaultIsEntirePackage()
    {
        var settings = new AppSettings();
        Assert.Equal(CompletionSoundTrigger.EntirePackage, settings.CompletionSoundTrigger);
    }

    [Fact]
    public void AppSettings_CompletionSoundTrigger_JsonRoundTrip()
    {
        var settings = new AppSettings
        {
            CompletionSoundTrigger = CompletionSoundTrigger.IndividualFiles
        };

        string json = JsonSerializer.Serialize(settings);
        var deserialized = JsonSerializer.Deserialize<AppSettings>(json);

        Assert.NotNull(deserialized);
        Assert.Equal(CompletionSoundTrigger.IndividualFiles, deserialized.CompletionSoundTrigger);
    }

    [Fact]
    public void AppSettings_AudioProperties_Sanitization_FixesMissingExtensionsAndClampsVolume()
    {
        var settings = new AppSettings
        {
            SelectedCompletionSound = "RELEASE",
            SelectedErrorSound = "nightfall",
            CompletionSoundVolume = 150,
            ErrorSoundVolume = -25
        };

        AppSettings.SanitizeSoundSettings(settings);

        Assert.Equal("sounds/completion/release.wav", settings.SelectedCompletionSound);
        Assert.Equal("sounds/failure/nightfall.wav", settings.SelectedErrorSound);
        Assert.Equal(150, settings.CompletionSoundVolume);
        Assert.Equal(0, settings.ErrorSoundVolume);

        // Fallback for invalid sound names
        settings.SelectedCompletionSound = "invalid_sound.mp3";
        settings.SelectedErrorSound = "non_existent.wav";
        AppSettings.SanitizeSoundSettings(settings);

        Assert.Equal("sounds/completion/crest.wav", settings.SelectedCompletionSound);
        Assert.Equal("sounds/failure/downlink.wav", settings.SelectedErrorSound);
    }

    [Theory]
    [InlineData("sounds/1.wav")]
    [InlineData("sounds/31.wav")]
    [InlineData("sounds/click/nib.wav")]
    [InlineData("sounds/toggle-untoggle/toggle-Clasp.wav")]
    [InlineData("../sounds/completion/ping.wav")]
    [InlineData("12.mp3")]
    [InlineData("3")]
    [InlineData(null)]
    public void ObsoleteOrUnrelatedSelections_FallBackWithinEachCategory(string? value)
    {
        var settings = new AppSettings { SelectedCompletionSound = value!, SelectedErrorSound = value! };
        AppSettings.SanitizeSoundSettings(settings);
        Assert.Equal("sounds/completion/crest.wav", settings.SelectedCompletionSound);
        Assert.Equal("sounds/failure/downlink.wav", settings.SelectedErrorSound);
    }

    [Fact]
    public void MainViewModel_CompletionSoundTrigger_TogglesAndPersists()
    {
        var vm = new ViewModels.MainViewModel();
        var previousTrigger = vm.CompletionSoundTrigger;
        try
        {
            vm.CompletionSoundTrigger = CompletionSoundTrigger.EntirePackage;
            Assert.True(vm.IsCompletionSoundEntirePackage);
            Assert.False(vm.IsCompletionSoundIndividualFiles);

            vm.IsCompletionSoundIndividualFiles = true;
            Assert.Equal(CompletionSoundTrigger.IndividualFiles, vm.CompletionSoundTrigger);
            Assert.False(vm.IsCompletionSoundEntirePackage);
            Assert.True(vm.IsCompletionSoundIndividualFiles);

            vm.IsCompletionSoundEntirePackage = true;
            Assert.Equal(CompletionSoundTrigger.EntirePackage, vm.CompletionSoundTrigger);
            Assert.True(vm.IsCompletionSoundEntirePackage);
            Assert.False(vm.IsCompletionSoundIndividualFiles);
        }
        finally
        {
            vm.CompletionSoundTrigger = previousTrigger;
        }
    }

    [Fact]
    public void AudioNotificationService_ConvertToMediaPlayerVolume_ScaleAndMonotonicity()
    {
        // 0% maps to 0.0
        Assert.Equal(0.0, AudioNotificationService.ConvertToMediaPlayerVolume(0));

        // Clamping boundaries
        Assert.Equal(0.0, AudioNotificationService.ConvertToMediaPlayerVolume(-10));
        Assert.Equal(0.99, AudioNotificationService.ConvertToMediaPlayerVolume(150));

        Assert.Equal(0.99, AudioNotificationService.ConvertToMediaPlayerVolume(151));
        Assert.Equal(0.66, AudioNotificationService.ConvertToMediaPlayerVolume(100), 10);

        double prev = 0.0;
        for (int p = 1; p <= 150; p++)
        {
            double current = AudioNotificationService.ConvertToMediaPlayerVolume(p);
            Assert.True(current > prev, $"Volume at {p}% ({current}) must exceed previous ({prev})");
            Assert.True(current <= 0.99, $"Volume at {p}% ({current}) must never exceed 0.99");
            prev = current;
        }
    }
}
