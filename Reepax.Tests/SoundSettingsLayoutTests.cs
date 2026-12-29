using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Audio;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    private sealed class SoundCheckBox : CheckBox
    {
        public void Activate() => OnClick();
    }

    [Fact]
    public void InteractionSounds_OnlyLeftPressAndUserSwitchesPlayWithIndependentLevels()
    {
        RunInSta(() =>
        {
            var settings = SettingsService.Instance.Settings;
            var audio = AudioNotificationService.Instance;
            var previous = (settings.EnableClickSound, settings.EnableToggleSound, settings.EnableUntoggleSound,
                settings.ClickSoundVolume, settings.ToggleSoundVolume, settings.UntoggleSoundVolume, audio.NotificationRequestedForTesting);
            var events = new List<(string, int)>();
            try
            {
                settings.EnableClickSound = settings.EnableToggleSound = settings.EnableUntoggleSound = true;
                (settings.ClickSoundVolume, settings.ToggleSoundVolume, settings.UntoggleSoundVolume) = (18, 29, 47);
                audio.NotificationRequestedForTesting = (name, level) => events.Add((name, level));
                void Input(MouseButton button, RoutedEvent routedEvent) =>
                    InteractionInput.OnInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = routedEvent });
                Input(MouseButton.Right, Mouse.PreviewMouseDownEvent);
                Input(MouseButton.Left, Mouse.MouseDownEvent);
                Input(MouseButton.Left, Mouse.PreviewMouseUpEvent);
                var check = new SoundCheckBox();
                check.Click += InteractionInput.OnToggle;
                check.IsChecked = true;
                check.IsChecked = false;
                Assert.Empty(events);
                Input(MouseButton.Left, Mouse.PreviewMouseDownEvent);
                Input(MouseButton.Left, Mouse.PreviewMouseDownEvent);
                check.Activate();
                check.Activate();
                Assert.Equal(new[] { ("Click", 18), ("Click", 18), ("Toggle", 29), ("Untoggle", 47) }, events);
                events.Clear();
                settings.EnableClickSound = settings.EnableToggleSound = false;
                Input(MouseButton.Left, Mouse.PreviewMouseDownEvent);
                check.Activate();
                check.Activate();
                settings.UntoggleSoundVolume = 0;
                check.Activate();
                check.Activate();
                Assert.Equal(("Untoggle", 47), Assert.Single(events));
            }
            finally
            {
                (settings.EnableClickSound, settings.EnableToggleSound, settings.EnableUntoggleSound,
                    settings.ClickSoundVolume, settings.ToggleSoundVolume, settings.UntoggleSoundVolume,
                    audio.NotificationRequestedForTesting) = previous;
            }
        });
    }

    [Theory]
    [InlineData("CompletionSoundVolumeContainer", "sounds_done")]
    [InlineData("ErrorSoundVolumeContainer", "sounds_error")]
    [InlineData("ClickSoundVolumeContainer", "Click")]
    [InlineData("ToggleSoundVolumeContainer", "Toggle")]
    [InlineData("UntoggleSoundVolumeContainer", "Untoggle")]
    public void SoundSettings_VolumeGesturesPreviewImmediatelyAndSaveOnce(string container, string channel)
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
                settings.EnableClickSound = settings.EnableToggleSound = settings.EnableUntoggleSound = true;
                settings.ClickSoundVolume = settings.ToggleSoundVolume = settings.UntoggleSoundVolume = 80;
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
                int CurrentVolume() => channel switch
                {
                    "sounds_done" => settings.CompletionSoundVolume,
                    "sounds_error" => settings.ErrorSoundVolume,
                    "Click" => settings.ClickSoundVolume,
                    "Toggle" => settings.ToggleSoundVolume,
                    _ => settings.UntoggleSoundVolume
                };

                // Ten one-percent steps through the real thumb and its two-way binding.
                Assert.Equal(150, slider.Maximum);
                double step = (track.ActualWidth - track.Thumb.ActualWidth) / slider.Maximum;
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
                slider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(slider), 0, Key.Left)
                    { RoutedEvent = Keyboard.PreviewKeyUpEvent });
                Assert.Equal(new[] { (channel, 70), (channel, 75), (channel, 70) }, previews);
                timer.Advance(349);
                Assert.Equal(original, File.ReadAllBytes(path));
                timer.Advance(1);

                byte[] saved = File.ReadAllBytes(path);
                Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
                Assert.True(SecureAppDataStorage.IsEncrypted(File.ReadAllText(path)));
                var reopened = new SettingsService(path).Settings;
                Assert.Equal(channel == "sounds_done" ? 70 : 80, reopened.CompletionSoundVolume);
                Assert.Equal(channel == "sounds_error" ? 70 : 80, reopened.ErrorSoundVolume);
                Assert.Equal(channel == "Click" ? 70 : 80, reopened.ClickSoundVolume);
                Assert.Equal(channel == "Toggle" ? 70 : 80, reopened.ToggleSoundVolume);
                Assert.Equal(channel == "Untoggle" ? 70 : 80, reopened.UntoggleSoundVolume);
                Assert.True(reopened.EnableClickSound && reopened.EnableToggleSound && reopened.EnableUntoggleSound);
                Assert.Equal(0.35, reopened.DownloadSelectionOpacity);

                vm.CompletionSoundVolume = settings.CompletionSoundVolume;
                vm.ErrorSoundVolume = settings.ErrorSoundVolume;
                vm.ClickSoundVolume = settings.ClickSoundVolume;
                vm.ToggleSoundVolume = settings.ToggleSoundVolume;
                vm.UntoggleSoundVolume = settings.UntoggleSoundVolume;
                timer.Advance(350);
                Assert.Equal(saved, File.ReadAllBytes(path));

                // Normal exit flushes outstanding changes before the timer expires.
                vm.CompletionSoundVolume = 23;
                vm.ErrorSoundVolume = 61;
                vm.ClickSoundVolume = -1;
                vm.ToggleSoundVolume = 151;
                vm.UntoggleSoundVolume = 45;
                Assert.Equal(saved, File.ReadAllBytes(path));
                storage.SaveSettings();
                byte[] flushed = File.ReadAllBytes(path);
                reopened = new SettingsService(path).Settings;
                Assert.Equal((0, 150, 45), (reopened.ClickSoundVolume, reopened.ToggleSoundVolume, reopened.UntoggleSoundVolume));
                Assert.Equal((23, 61), (reopened.CompletionSoundVolume, reopened.ErrorSoundVolume));
                Assert.Equal(0.35, reopened.DownloadSelectionOpacity);
                timer.Advance(350);
                Assert.Equal(flushed, File.ReadAllBytes(path));
                Assert.Equal(saved, File.ReadAllBytes(path + ".bak"));

                // Cross 100% by dragging, then reach the new upper bound by wheel and keyboard.
                slider.SetCurrentValue(RangeBase.ValueProperty, 95d);
                track.Thumb.RaiseEvent(new DragDeltaEventArgs(step * 45, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                Assert.Equal(140, CurrentVolume());
                slider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    { RoutedEvent = Mouse.MouseWheelEvent });
                Assert.Equal((channel, 145), previews.Last());
                foreach (var keyEvent in new[] { Keyboard.KeyDownEvent, Keyboard.PreviewKeyUpEvent })
                    slider.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(slider), 0, Key.Right)
                        { RoutedEvent = keyEvent });
                Assert.Equal((channel, 150), previews.Last());
                slider.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    { RoutedEvent = Mouse.MouseWheelEvent });
                Assert.Equal(150, CurrentVolume());
                Assert.Equal((channel, 150), previews.Last());
                timer.Advance(350);
                var restored = new MainViewModel(settingsService: new SettingsService(path));
                Assert.Equal(channel == "sounds_done" ? 150 : 23, restored.CompletionSoundVolume);
                Assert.Equal(channel == "sounds_error" ? 150 : 61, restored.ErrorSoundVolume);
                Assert.Equal(channel == "Click" ? 150 : 0, restored.ClickSoundVolume);
                Assert.Equal(150, restored.ToggleSoundVolume);
                Assert.Equal(channel == "Untoggle" ? 150 : 45, restored.UntoggleSoundVolume);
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
    [InlineData("en", ThemeCatalog.DefaultId)]
    [InlineData("de", ThemeCatalog.DefaultId)]
    [InlineData("en", ThemeCatalog.MacOSId)]
    [InlineData("de", ThemeCatalog.MacOSId)]
    public void SoundSettings_AlignControlsAndPreserveSettingsWhenCollapsed(string language, string theme)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var vm = new MainViewModel();
            var previousTheme = ThemeService.Instance.CurrentTheme.Id;
            var previous = (vm.EnableClickSound, vm.EnableToggleSound, vm.EnableUntoggleSound, vm.SelectedLanguage, vm.EnableCompletionSound, vm.EnableErrorSound,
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
                ThemeService.Instance.SelectTheme(theme, save: false);
                vm.SelectedCompletionSound = "sounds/completion/summit.wav";
                vm.SelectedErrorSound = "sounds/failure/downlink.wav";
                vm.EnableClickSound = vm.EnableToggleSound = vm.EnableUntoggleSound = true;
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
                var effects = new[] { "Click", "Toggle", "Untoggle" }
                    .Select(k => (Border)view.FindName(k + "SoundVolumeContainer")).ToArray();
                var scroll = (ScrollViewer)view.FindName("SettingsContentScrollViewer");
                void CheckAlignment(int width)
                {
                    foreach (var area in new[] { completionArea, failureArea }.Concat(effects))
                    {
                        var row = Assert.IsType<Grid>(area.Parent);
                        var title = Assert.Single(row.Children.OfType<StackPanel>());
                        var info = Assert.Single(title.Children.OfType<Border>());
                        double infoEdge = info.TranslatePoint(new Point(info.ActualWidth, 0), view).X;
                        Assert.True(infoEdge <= area.TranslatePoint(new Point(), view).X - 8);
                        Assert.True(infoEdge <= title.TranslatePoint(new Point(title.ActualWidth, 0), view).X);
                    }
                    Assert.All(effects, area =>
                    {
                        var slider = Assert.Single(Descendants<Slider>(area));
                        Assert.True(slider.IsVisible);
                        Assert.Equal(sliders[1].TranslatePoint(new Point(), view).X, slider.TranslatePoint(new Point(), view).X, 1);
                        Assert.Equal(sliders[0].TranslatePoint(new Point(), view).X, slider.TranslatePoint(new Point(), view).X, 1);
                        Assert.Equal(sliders[1].ActualWidth, slider.ActualWidth);
                    });
                    scroll.ScrollToVerticalOffset(completionArea.TranslatePoint(new Point(), scroll).Y + scroll.VerticalOffset - 20);
                    RenderSettings(view, $"SoundRows-{language}-{theme}-{width}", width);
                    var label = Assert.Single(Descendants<TextBlock>(completionArea), t => t.Text == "150%");
                    Assert.True(label.ActualWidth > 0 && label.ActualWidth >= label.DesiredSize.Width);
                }
                sliders[0].SetCurrentValue(RangeBase.ValueProperty, 150d);
                Assert.Equal(150, vm.CompletionSoundVolume);
                CheckAlignment(900);
                var trigger = (SingleChoiceDropdown)view.FindName("CompletionSoundTriggerSelector");
                double triggerBottom = trigger.TranslatePoint(new Point(0, trigger.ActualHeight), view).Y;
                Assert.True(completion.TranslatePoint(new Point(), view).Y >= triggerBottom + 6);
                trigger.SetCurrentValue(SingleChoiceDropdown.SelectedValueProperty, CompletionSoundTrigger.IndividualFiles);
                Assert.True(vm.IsCompletionSoundIndividualFiles);
                host.Width = 1280;
                RenderSettings(view, "SoundSettingsWide", width: 1280);
                CheckAlignment(1280);
                double triggerCenter = trigger.TranslatePoint(new Point(0, trigger.ActualHeight / 2), view).Y;
                double selectorCenter = completion.TranslatePoint(new Point(0, completion.ActualHeight / 2), view).Y;
                Assert.InRange(Math.Abs(triggerCenter - selectorCenter), 0, 1);
                Assert.True(trigger.TranslatePoint(new Point(), view).X < completion.TranslatePoint(new Point(), view).X);
                sliders[0].SetCurrentValue(RangeBase.ValueProperty, 42d);
                host.Width = 900;
                vm.EnableClickSound = vm.EnableToggleSound = vm.EnableUntoggleSound = false;
                vm.EnableCompletionSound = vm.EnableErrorSound = false;
                RenderSettings(view, "SoundSettingsCollapsed");
                Assert.All(effects, area => Assert.Equal(Visibility.Collapsed, area.Visibility));
                Assert.Equal(Visibility.Collapsed, completionArea.Visibility);
                Assert.Equal(Visibility.Collapsed, failureArea.Visibility);
                vm.EnableCompletionSound = vm.EnableErrorSound = true;
                RenderSettings(view, "SoundSettingsExpanded");
                vm.EnableCompletionSound = false;
                vm.EnableCompletionSound = true;
                WaitForSettingsLayout(view);
                Assert.True(completionArea.IsVisible);
                Assert.True(sliders[0].IsVisible);
                Assert.Equal(42, vm.CompletionSoundVolume);
                Assert.Equal(28, vm.ErrorSoundVolume);
                Assert.True(vm.IsCompletionSoundIndividualFiles);
            }
            finally
            {
                host.Close();
                ThemeService.Instance.SelectTheme(previousTheme, save: false);
                vm.EnableClickSound = previous.EnableClickSound;
                vm.EnableToggleSound = previous.EnableToggleSound;
                vm.EnableUntoggleSound = previous.EnableUntoggleSound;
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
