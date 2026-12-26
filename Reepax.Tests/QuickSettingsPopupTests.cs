using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData(false, "de")]
    [InlineData(true, "en")]
    public void SpeedLimit_InvalidEditPreservesThrottleAndOtherSettings(bool quick, string language)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var directory = Directory.CreateTempSubdirectory("SpeedLimit_");
            string path = Path.Combine(directory.FullName, "settings.json");
            var storage = new SettingsService(path);
            var settings = SettingsService.Instance.Settings;
            var engine = DownloadEngine.Instance;
            var previous = (settings.SpeedLimitMBps, settings.SpeedLimitBytesPerSecond, engine.CurrentSpeedLimit,
                LocalizationService.Instance.CurrentLanguage);
            var vm = new MainViewModel { SelectedSettingsCategory = SettingsCategory.DownloadConnections };
            var view = new SettingsView { DataContext = vm };
            var popup = new QuickSettingsPopupView { DataContext = vm };
            try
            {
                vm.SelectedLanguage = language;
                popup.IsOpen = quick;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                var box = quick ? popup.QuickSpeedLimitBox : view.SpeedLimitBox;
                var owner = quick ? (FrameworkElement)popup : view;
                box.Text = "2,5";
                const long validBytes = 2621440;
                Assert.Equal(validBytes, engine.CurrentSpeedLimit);
                foreach (string invalid in new[] { "Infinity", "NaN", "1e309", "1e100", "8796093022208", "invalid" })
                {
                    storage.Settings.Language = language;
                    storage.SaveSettings();
                    box.Text = invalid;
                    string changed = language == "de" ? "en" : "de";
                    vm.SelectedLanguage = changed;
                    storage.Settings.Language = settings.Language;
                    storage.Settings.SpeedLimitMBps = settings.SpeedLimitMBps;
                    storage.Settings.SpeedLimitBytesPerSecond = settings.SpeedLimitBytesPerSecond;
                    storage.SaveSettings();
                    var reopened = new SettingsService(path);
                    Assert.False(reopened.HasSettingsLoadFailed);
                    Assert.Equal(changed, reopened.Settings.Language);
                    Assert.Equal(2.5, reopened.Settings.SpeedLimitMBps);
                    Assert.Equal(validBytes, reopened.Settings.SpeedLimitBytesPerSecond);
                    Assert.Equal(2.5, vm.SpeedLimitMBps);
                    Assert.Equal(2.5, settings.SpeedLimitMBps);
                    Assert.Equal(validBytes, engine.CurrentSpeedLimit);
                    Assert.Equal(invalid, box.Text);
                    var error = Assert.IsType<TextBlock>(owner.FindName("SpeedLimitError"));
                    Assert.Equal(Visibility.Visible, error.Visibility);
                    Assert.Equal(Loc.Get("Settings_SpeedLimit_Invalid"), error.Text);
                    box.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, box, null)
                        { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
                    Assert.Equal(2.5.ToString("0.##", CultureInfo.CurrentCulture), box.Text);
                    Assert.Equal(Visibility.Collapsed, error.Visibility);
                    vm.SelectedLanguage = language;
                }

                box.Text = "NaN";
                box.Text = "3.456";
                Assert.Equal(3.46, vm.SpeedLimitMBps);
                Assert.Equal("3.456", box.Text);
                box.Text = "1e309";
                Wheel(120);
                Assert.Equal("4", box.Text);
                Assert.Equal(4 * 1024 * 1024, engine.CurrentSpeedLimit);
                Wheel(-120);
                Assert.Equal("3", box.Text);
                box.Text = "8796093022207.99";
                long maxBytes = checked((long)(8796093022207.99 * 1024 * 1024));
                Assert.Equal(maxBytes, engine.CurrentSpeedLimit);
                Wheel(120);
                Assert.Equal(maxBytes, engine.CurrentSpeedLimit);
                Assert.Equal(8796093022207.99, vm.SpeedLimitMBps);
                vm.SpeedLimitMBps = double.PositiveInfinity;
                Assert.Equal(maxBytes, engine.CurrentSpeedLimit);
                Assert.Equal(8796093022207.99, vm.SpeedLimitMBps);
                box.Text = "0";
                Assert.Equal(0, engine.CurrentSpeedLimit);

                void Wheel(int delta)
                {
                    var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                        { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                    box.RaiseEvent(args);
                    Assert.True(args.Handled);
                }
            }
            finally
            {
                popup.IsOpen = false;
                popup.DataContext = view.DataContext = null;
                vm.SelectedLanguage = previous.CurrentLanguage;
                settings.SpeedLimitMBps = previous.SpeedLimitMBps;
                settings.SpeedLimitBytesPerSecond = previous.SpeedLimitBytesPerSecond;
                engine.SetSpeedLimit(previous.CurrentSpeedLimit);
                directory.Delete(true);
            }
        });
    }

    [Theory]
    [InlineData("en", ThemeCatalog.DefaultId)]
    [InlineData("de", ThemeCatalog.MacOSId)]
    public void QuickSettingsPopup_HintsFitBesideTheInputs(string language, string theme)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var model = new MainViewModel();
            var previous = (model.SelectedLanguage, ThemeService.Instance.CurrentTheme.Id);
            var popup = new QuickSettingsPopupView { DataContext = model };
            try
            {
                model.SelectedLanguage = language;
                ThemeService.Instance.SelectTheme(theme, save: false);
                PumpSettingsAnimations(20);
                var content = popup.PopupContent;
                content.Measure(new Size(340, double.PositiveInfinity));
                content.Arrange(new Rect(new Point(), content.DesiredSize));
                content.UpdateLayout();
                foreach (var (name, input) in new[] { ("QuickSpeedHint", popup.QuickSpeedLimitBox),
                    ("QuickDownloadsHint", popup.QuickMaxDownloadsBox), ("QuickConnectionsHint", popup.QuickConnectionsBox) })
                {
                    var hint = (TextBlock)popup.FindName(name);
                    Assert.False(string.IsNullOrWhiteSpace(hint.Text));
                    Assert.DoesNotContain("QuickSettings_", hint.Text);
                    var text = new FormattedText(hint.Text, CultureInfo.CurrentCulture, hint.FlowDirection,
                        new Typeface(hint.FontFamily, hint.FontStyle, hint.FontWeight, hint.FontStretch), hint.FontSize,
                        Brushes.White, VisualTreeHelper.GetDpi(hint).PixelsPerDip);
                    Assert.True(text.WidthIncludingTrailingWhitespace <= hint.ActualWidth + 0.5, name);
                    var hintBounds = hint.TransformToAncestor(content).TransformBounds(new Rect(hint.RenderSize));
                    var inputBounds = input.TransformToAncestor(content).TransformBounds(new Rect(input.RenderSize));
                    Assert.True(hintBounds.Right <= inputBounds.Left - 8, name);
                    Assert.True(((string)hint.ToolTip).Length > hint.Text.Length);
                }
                SaveOverviewPreview(content, "QuickSettings-" + theme);
            }
            finally
            {
                popup.IsOpen = false;
                popup.DataContext = null;
                model.SelectedLanguage = previous.SelectedLanguage;
                ThemeService.Instance.SelectTheme(previous.Id, save: false);
            }
        });
    }

    [Fact]
    public void QuickSettingsPopup_DisplaysNumbersAndBindsCorrectly()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            using var limit = new DownloadLimitTestScope();
            var vm = new MainViewModel();
            var popup = new QuickSettingsPopupView
            {
                DataContext = vm
            };

            popup.IsOpen = true;

            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);

            var speedBox = popup.QuickSpeedLimitBox;
            var maxDownloadsBox = popup.QuickMaxDownloadsBox;
            var connectionsBox = popup.QuickConnectionsBox;

            // Numbers must not be empty/null, they must reflect the ViewModel's values
            Assert.False(string.IsNullOrEmpty(speedBox.Text), "SpeedLimitBox must not be empty");
            Assert.False(string.IsNullOrEmpty(maxDownloadsBox.Text), "MaxDownloadsBox must not be empty");
            Assert.False(string.IsNullOrEmpty(connectionsBox.Text), "ConnectionsBox must not be empty");

            Assert.Equal(vm.SpeedLimitText, speedBox.Text);
            Assert.Equal(vm.MaxConcurrentDownloadsText, maxDownloadsBox.Text);
            Assert.Equal(vm.ConnectionsPerDownloadText, connectionsBox.Text);

            // Test incrementing properties via ViewModel
            vm.IncrementSpeedLimit();
            Assert.Equal(vm.SpeedLimitText, speedBox.Text);

            vm.IncrementMaxDownloads();
            Assert.Equal(vm.MaxConcurrentDownloadsText, maxDownloadsBox.Text);

            vm.IncrementConnections();
            Assert.Equal(vm.ConnectionsPerDownloadText, connectionsBox.Text);

            // Test TwoWay binding by typing into the TextBox
            speedBox.Text = "25";
            Assert.Equal("25", vm.SpeedLimitText);

            popup.IsOpen = false;
            popup.DataContext = null;
        });
    }

    [Fact]
    public void QuickSettingsPopup_Preheat_ExecutesSafelyWithoutThrowing()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var vm = new MainViewModel();
            var popup = new QuickSettingsPopupView
            {
                DataContext = vm
            };

            popup.Preheat();
            Assert.False(popup.IsOpen);
        });
    }
}
