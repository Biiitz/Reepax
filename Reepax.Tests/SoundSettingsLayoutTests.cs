using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Audio;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData(true, "CompletionSoundVolumeContainer", "sounds_done")]
    [InlineData(false, "ErrorSoundVolumeContainer", "sounds_error")]
    public void SoundSettings_VolumeGesturesPreviewImmediatelyAndSaveOnce(bool completion, string container, string channel)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var app = Application.Current;
            var audio = AudioNotificationService.Instance;
            var previous = (app.ShutdownMode, SettingsService.AppDataDirectoryOverride,
                AppLogger.IsLoggingEnabled, audio.PreviewRequestedForTesting);
            var directory = Directory.CreateTempSubdirectory("ReepaxVolume_");
            Window? host = null;
            try
            {
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                SettingsService.AppDataDirectoryOverride = directory.FullName;
                Assert.Equal(Path.Combine(directory.FullName, "logs"), SettingsService.LogsDirectory);
                string path = Path.Combine(directory.FullName, "settings.json");
                var timer = new VolumeSaveTimer();
                var storage = new SettingsService(path, timer.Create);
                var settings = storage.Settings;
                settings.Language = LocalizationService.Instance.CurrentLanguage;
                settings.DefaultDownloadDirectory = directory.FullName;
                settings.EnableCompletionSound = settings.EnableErrorSound = true;
                settings.DownloadSelectionOpacity = 0.35;
                var vm = new MainViewModel(settingsService: storage);
                var view = new SettingsView { DataContext = vm };
                host = new Window { Content = view, Width = 900, Height = 680,
                    Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
                host.Show();
                RenderSettings(view, "VolumeGestures");
                var slider = Assert.Single(Descendants<Slider>((Border)view.FindName(container)));
                var track = (Track)slider.Template.FindName("PART_Track", slider);
                Assert.True(track.ActualWidth > track.Thumb.ActualWidth);
                var previews = new List<(string, int)>();
                audio.PreviewRequestedForTesting = (folder, volume) => previews.Add((folder, volume));
                storage.SaveSettings();
                timer.Advance(350);
                byte[] original = File.ReadAllBytes(path);
                int CurrentVolume() => completion ? settings.CompletionSoundVolume : settings.ErrorSoundVolume;

                // Ten one-percent steps through the real thumb and its two-way binding.
                double step = (track.ActualWidth - track.Thumb.ActualWidth) / 100;
                for (int i = 1; i <= 10; i++)
                {
                    track.Thumb.RaiseEvent(new DragDeltaEventArgs(-step, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                    Assert.Equal(80 - i, CurrentVolume());
                    timer.Advance(40);
                }
                slider.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseUpEvent });
                Assert.Equal((channel, 70), Assert.Single(previews));
                Assert.Equal(original, File.ReadAllBytes(path));

                slider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    { RoutedEvent = Mouse.MouseWheelEvent });
                Assert.Equal(75, CurrentVolume());
                Assert.Equal((channel, 75), previews[1]);
                timer.Advance(300);
                slider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(slider), 0, Key.Left)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                Assert.Equal(70, CurrentVolume());
                timer.Advance(349);
                Assert.Equal(original, File.ReadAllBytes(path));
                timer.Advance(1);

                byte[] saved = File.ReadAllBytes(path);
                Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
                Assert.True(SecureAppDataStorage.IsEncrypted(File.ReadAllText(path)));
                var reopened = new SettingsService(path).Settings;
                Assert.Equal(completion ? (70, 80) : (80, 70), (reopened.CompletionSoundVolume, reopened.ErrorSoundVolume));
                Assert.Equal(0.35, reopened.DownloadSelectionOpacity);

                vm.CompletionSoundVolume = settings.CompletionSoundVolume;
                vm.ErrorSoundVolume = settings.ErrorSoundVolume;
                timer.Advance(350);
                Assert.Equal(saved, File.ReadAllBytes(path));

                // Normal exit flushes outstanding changes before the timer expires.
                vm.CompletionSoundVolume = 23;
                vm.ErrorSoundVolume = 61;
                Assert.Equal(saved, File.ReadAllBytes(path));
                storage.SaveSettings();
                byte[] flushed = File.ReadAllBytes(path);
                reopened = new SettingsService(path).Settings;
                Assert.Equal((23, 61), (reopened.CompletionSoundVolume, reopened.ErrorSoundVolume));
                Assert.Equal(0.35, reopened.DownloadSelectionOpacity);
                timer.Advance(350);
                Assert.Equal(flushed, File.ReadAllBytes(path));
                Assert.Equal(saved, File.ReadAllBytes(path + ".bak"));
            }
            finally
            {
                host?.Close();
                audio.PreviewRequestedForTesting = previous.PreviewRequestedForTesting;
                app.ShutdownMode = previous.ShutdownMode;
                AppLogger.IsLoggingEnabled = previous.IsLoggingEnabled;
                SettingsService.AppDataDirectoryOverride = previous.AppDataDirectoryOverride;
                directory.Delete(true);
            }
        });
    }

    private sealed class VolumeSaveTimer : ITimer
    {
        private TimerCallback? _callback;
        private TimeSpan? _remaining;

        public ITimer Create(TimerCallback callback)
        {
            _callback = callback;
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            _remaining = dueTime;
            return true;
        }

        public void Advance(int milliseconds)
        {
            _remaining -= TimeSpan.FromMilliseconds(milliseconds);
            if (_remaining <= TimeSpan.Zero)
            {
                _remaining = null;
                _callback!(null);
            }
        }

        public void Dispose() => _remaining = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void SoundSettings_AlignControlsAndPreserveSettingsWhenCollapsed(string language)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var vm = new MainViewModel();
            var previous = (vm.SelectedLanguage, vm.EnableCompletionSound, vm.EnableErrorSound,
                vm.CompletionSoundVolume, vm.ErrorSoundVolume, vm.IsCompletionSoundEntirePackage,
                vm.SelectedCompletionSound, vm.SelectedErrorSound);
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var view = new SettingsView { DataContext = vm };
            var host = new Window { Content = view, Width = 900, Height = 680,
                Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                vm.SelectedLanguage = language;
                vm.SelectedCompletionSound = vm.SelectedErrorSound = "sounds/1.wav";
                vm.IsCompletionSoundEntirePackage = true;
                vm.EnableCompletionSound = vm.EnableErrorSound = true;
                vm.CompletionSoundVolume = 37;
                vm.ErrorSoundVolume = 33;
                host.Show();
                RenderSettings(view, "SoundSettings");
                var completion = (Button)view.FindName("CompletionSoundButton");
                var failure = (Button)view.FindName("ErrorSoundButton");
                Assert.Equal(completion.TranslatePoint(new Point(), view).X, failure.TranslatePoint(new Point(), view).X, precision: 1);
                var completionArea = (Border)view.FindName("CompletionSoundVolumeContainer");
                var failureArea = (Border)view.FindName("ErrorSoundVolumeContainer");
                Assert.Equal(Visibility.Visible, completionArea.Visibility);
                Assert.Equal(Visibility.Visible, failureArea.Visibility);
                Assert.True(completionArea.ActualWidth > 300);
                var sliders = Descendants<Slider>(completionArea).Concat(Descendants<Slider>(failureArea)).ToArray();
                Assert.Equal(2, sliders.Length);
                sliders[0].SetCurrentValue(RangeBase.ValueProperty, 42.0);
                sliders[1].SetCurrentValue(RangeBase.ValueProperty, 28.0);
                Assert.Equal(42, vm.CompletionSoundVolume);
                Assert.Equal(28, vm.ErrorSoundVolume);
                var trigger = (SingleChoiceDropdown)view.FindName("CompletionSoundTriggerSelector");
                trigger.SetCurrentValue(SingleChoiceDropdown.SelectedValueProperty, CompletionSoundTrigger.IndividualFiles);
                Assert.True(vm.IsCompletionSoundIndividualFiles);
                host.Width = 1280;
                RenderSettings(view, "SoundSettingsWide", width: 1280);
                double triggerCenter = trigger.TranslatePoint(new Point(0, trigger.ActualHeight / 2), view).Y;
                double selectorCenter = completion.TranslatePoint(new Point(0, completion.ActualHeight / 2), view).Y;
                Assert.InRange(Math.Abs(triggerCenter - selectorCenter), 0, 1);
                Assert.True(trigger.TranslatePoint(new Point(), view).X < completion.TranslatePoint(new Point(), view).X);
                host.Width = 900;
                vm.EnableCompletionSound = vm.EnableErrorSound = false;
                RenderSettings(view, "SoundSettingsCollapsed");
                Assert.Equal(Visibility.Collapsed, completionArea.Visibility);
                Assert.Equal(Visibility.Collapsed, failureArea.Visibility);
                vm.EnableCompletionSound = vm.EnableErrorSound = true;
                RenderSettings(view, "SoundSettingsExpanded");
                Assert.Equal(42, vm.CompletionSoundVolume);
                Assert.Equal(28, vm.ErrorSoundVolume);
                Assert.True(vm.IsCompletionSoundIndividualFiles);
            }
            finally
            {
                host.Close();
                vm.SelectedLanguage = previous.SelectedLanguage;
                vm.EnableCompletionSound = previous.EnableCompletionSound;
                vm.EnableErrorSound = previous.EnableErrorSound;
                vm.CompletionSoundVolume = previous.CompletionSoundVolume;
                vm.ErrorSoundVolume = previous.ErrorSoundVolume;
                vm.IsCompletionSoundEntirePackage = previous.IsCompletionSoundEntirePackage;
                vm.SelectedCompletionSound = previous.SelectedCompletionSound;
                vm.SelectedErrorSound = previous.SelectedErrorSound;
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }
}
