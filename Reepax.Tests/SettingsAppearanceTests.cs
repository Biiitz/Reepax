using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData("#FFFFFF", true)]
    [InlineData("#FFFF00", true)]
    [InlineData("#000000", false)]
    [InlineData("#1E293B", false)]
    public void AccentGlyphs_KeepContrastAndUpdateExistingCheckboxes(string hex, bool darkGlyph)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            string original = ThemeService.Instance.CurrentAccentColorHex;
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Window? host = null;
            try
            {
                var checkbox = new CheckBox { IsChecked = true };
                host = new Window { Content = checkbox, Width = 100, Height = 60 };
                checkbox.Style = (Style)Application.Current.FindResource(typeof(CheckBox));
                checkbox.ApplyTemplate();
                ThemeService.Instance.SetAccentColor(hex, save: false);
                host.Measure(new Size(100, 60));
                host.Arrange(new Rect(0, 0, 100, 60));
                PumpSettingsAnimations();
                var glyph = Assert.IsType<System.Windows.Shapes.Path>(checkbox.Template.FindName("CheckGlyph", checkbox));
                var dash = Assert.IsType<Border>(checkbox.Template.FindName("IndeterminateGlyph", checkbox));
                Color expected = darkGlyph ? Colors.Black : Colors.White;
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(glyph.Stroke).Color);
                Assert.Equal(expected, Assert.IsType<SolidColorBrush>(dash.Background).Color);
                Assert.Equal(expected, ColorHelper.GetContrastForeground((Color)ColorConverter.ConvertFromString(hex)));
            }
            finally
            {
                if (host != null) { host.Content = null; host.Close(); }
                ThemeService.Instance.SetAccentColor(original, save: false);
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }

    [Fact]
    public void SettingsSurface_PreservesLanguageSelectionAndCategoryContent()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var vm = new MainViewModel();
            string previousLanguage = vm.SelectedLanguage;
            string previousAccent = ThemeService.Instance.CurrentAccentColorHex;
            bool previousPasswordsExpanded = vm.IsArchivePasswordsExpanded;
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Window? host = null;
            try
            {
                var view = new SettingsView { DataContext = vm };
                host = new Window { Content = view, Width = 900, Height = 680 };
                RenderSettings(view, "General");
                var languageSelector = Assert.IsType<SingleChoiceDropdown>(view.FindName("LanguageSelector"));
                Assert.Equal(2, languageSelector.Options.Count);
                Assert.Null(languageSelector.FocusVisualStyle);
                var expanders = Descendants<AnimatedExpansionDecorator>(view).ToArray();
                Assert.Equal(2, expanders.Length);
                Assert.All(expanders, expander => Assert.True(expander.EnableAnimation));
                var palette = Assert.IsType<Border>(view.FindName("ColorPaletteContainer"));
                Assert.Equal(new Thickness(0), palette.BorderThickness);
                Assert.Null(palette.Background);
                vm.ToggleColorPaletteCommand.Execute(null);
                RenderSettings(view, "PaletteExpanded");
                Assert.True(expanders[0].IsExpanded);
                vm.ToggleColorPaletteCommand.Execute(null);
                languageSelector.SetCurrentValue(SingleChoiceDropdown.SelectedValueProperty, "de");
                Assert.Equal("de", vm.SelectedLanguage);
                languageSelector.SetCurrentValue(SingleChoiceDropdown.SelectedValueProperty, "en");
                Assert.Equal("en", vm.SelectedLanguage);
                foreach (SettingsCategory category in Enum.GetValues<SettingsCategory>().Where(category => category.ToString() is "General" or "DownloadConnections" or "Shortcuts" or "About"))
                {
                    vm.SelectedSettingsCategory = category;
                    RenderSettings(view, category.ToString());
                    Assert.True(view.DesiredSize.Width > 0);
                    Assert.NotEmpty(Descendants<Button>(view));
                }
                vm.SelectedSettingsCategory = SettingsCategory.DownloadConnections;
                vm.IsArchivePasswordsExpanded = true;
                RenderSettings(view, "PasswordsExpanded");
                expanders[1].BringIntoView();
                RenderSettings(view, "PasswordsExpanded");
                Assert.True(expanders[1].IsExpanded);
                Assert.Equal(Visibility.Visible, expanders[1].Child.Visibility);
                ThemeService.Instance.SetAccentColor("#FFFFFF", save: false);
                vm.SelectedSettingsCategory = SettingsCategory.General;
                RenderSettings(view, "GeneralWhite");
                Assert.Equal("en", languageSelector.SelectedValue);
                languageSelector.DropdownPopup.IsOpen = true;
                PumpSettingsAnimations();
                Assert.All(Descendants<System.Windows.Shapes.Path>(languageSelector.DropdownPopup.Child),
                    glyph => Assert.Equal(Application.Current.FindResource("TextPrimaryBrush"), glyph.Fill));
                languageSelector.CloseDropdown();
            }
            finally
            {
                if (host != null) { host.Content = null; host.Close(); }
                vm.SelectedLanguage = previousLanguage;
                vm.IsArchivePasswordsExpanded = previousPasswordsExpanded;
                ThemeService.Instance.SetAccentColor(previousAccent, save: false);
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }

    [Fact]
    public void AccentPalette_ToggleKeepsTheSettingsBorderWhenFocused()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var model = new MainViewModel();
            var view = new SettingsView { DataContext = model };
            RenderSettings(view, "AccentClosed");
            var toggle = Assert.Single(Descendants<Button>(view), b => b.Command == model.ToggleColorPaletteCommand);
            var border = Assert.IsType<Border>(VisualTreeHelper.GetChild(toggle, 0));
            var original = border.BorderBrush;
            var focus = (DependencyPropertyKey)typeof(UIElement).GetField("IsKeyboardFocusedPropertyKey",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            toggle.SetValue(focus, true);
            model.ToggleColorPalette();
            RenderSettings(view, "AccentFocused");
            Assert.True((bool)toggle.GetValue(UIElement.IsKeyboardFocusedProperty));
            Assert.Same(original, border.BorderBrush);
            Assert.Same(view.FindResource("BorderDarkBrush"), border.BorderBrush);
        });
    }

    [Theory]
    [InlineData(ThemeCatalog.DefaultId, "de")]
    [InlineData(ThemeCatalog.DefaultId, "en")]
    [InlineData(ThemeCatalog.MacOSId, "de")]
    [InlineData(ThemeCatalog.MacOSId, "en")]
    public void AccentPalette_AlignsVisibleEdgesAndInputCentersWhenResized(string theme, string language)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var service = ThemeService.Instance;
            var settings = SettingsService.Instance.Settings;
            var previous = (service.CurrentTheme.Id, settings.ThemeId, settings.Language, LocalizationService.Instance.CurrentLanguage);
            try
            {
                settings.ThemeId = theme;
                service.SelectTheme(theme, save: false);
                settings.Language = language;
                var model = new MainViewModel { IsColorPaletteOpen = true };
                var view = new SettingsView { DataContext = model, UseLayoutRounding = true, SnapsToDevicePixels = true };
                using var source = new HwndSource(new HwndSourceParameters("PaletteAlignment")
                {
                    Width = 1380, Height = 680, PositionX = -32000, PositionY = -32000,
                    WindowStyle = unchecked((int)0x80000000)
                });
                source.RootVisual = view;
                foreach (int width in new[] { 900, 1380 })
                {
                    view.Width = width;
                    RenderSettings(view, $"Palette-{theme}-{language}-{width}", width);
                    Assert.Equal(width, view.ActualWidth);
                    Assert.Equal(theme, ((SingleChoiceDropdown)view.FindName("ThemeSelector")).SelectedValue);
                    var palette = Assert.IsType<Border>(view.FindName("ColorPaletteContainer"));
                    var spectrum = Assert.IsType<Grid>(view.FindName("SpectrumBox"));
                    var fields = Descendants<TextBox>(palette).ToArray();
                    var presets = Descendants<Button>(palette).Where(b => b.Command == model.SelectAccentColorCommand).ToArray();
                    var label = Assert.Single(Descendants<TextBlock>(palette), text => text.Text == Loc.Get("Settings_AccentColor_Presets"));
                    Assert.Equal(4, fields.Length);
                    Assert.Equal(8, presets.Length);
                    var slider = Assert.IsType<Slider>(view.FindName("HueSlider"));
                    double CenterY(FrameworkElement element) => element.TranslatePoint(new Point(0, element.ActualHeight / 2), palette).Y;
                    double Left(FrameworkElement element) => element.TranslatePoint(new Point(), palette).X;
                    double Top(FrameworkElement element) => element.TranslatePoint(new Point(), palette).Y;
                    double Bottom(FrameworkElement element) => Top(element) + element.ActualHeight;
                    Assert.All(fields, input => Assert.InRange(Math.Abs(CenterY(input) - CenterY(slider)), 0, 1));

                    // Compare the painted gradient and frame, not the slider's invisible hit area.
                    var frame = Assert.IsType<Border>(spectrum.Parent);
                    var rainbow = Assert.Single(Descendants<Border>((Grid)slider.Parent), b => b.Background is LinearGradientBrush);
                    Assert.Equal(Left(frame), Left(rainbow), 3);
                    Assert.Equal(frame.ActualWidth, rainbow.ActualWidth, 3);
                    Assert.All(fields, input =>
                    {
                        Assert.Equal(Bottom(input), Bottom(rainbow), 3);
                        Assert.Equal(Top(input), Top(rainbow), 3);
                    });
                    var track = Assert.IsType<Track>(slider.Template.FindName("PART_Track", slider));
                    Assert.Equal(Top(rainbow), Top(track), 3);
                    Assert.Equal(Bottom(rainbow), Bottom(track), 3);
                    foreach (double y in new[] { Top(rainbow) + 1, Bottom(rainbow) - 1 })
                    {
                        var point = new Point(Left(rainbow) + rainbow.ActualWidth / 2, y);
                        var hit = Assert.IsAssignableFrom<DependencyObject>(palette.InputHitTest(point));
                        Assert.True(slider.IsAncestorOf(hit));
                    }

                    var swatchesInRow = presets.Select(b => (Border)b.Template.FindName("Swatch", b)).ToArray();
                    Assert.InRange(Math.Abs(Left(fields[0]) - Left(swatchesInRow[0])), 0, 1);
                    Assert.InRange(Math.Abs(Left(fields[^1]) + fields[^1].ActualWidth - Left(swatchesInRow[^1]) - swatchesInRow[^1].ActualWidth), 0, 1);
                    // The user sees the glyphs below the font's built-in top padding.
                    var title = new FormattedText(label.Text, System.Globalization.CultureInfo.CurrentCulture, label.FlowDirection,
                        new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch),
                        label.FontSize, label.Foreground, VisualTreeHelper.GetDpi(label).PixelsPerDip);
                    double titleTop = label.TranslatePoint(new Point(), palette).Y + title.BuildGeometry(new Point()).Bounds.Top;
                    Assert.InRange(Math.Abs(titleTop - spectrum.TranslatePoint(new Point(), palette).Y), 0, 1.5);
                    Assert.Equal(Left(swatchesInRow[0]), Left(label), 3);
                    var image = new RenderTargetBitmap((int)palette.ActualWidth, (int)Bottom(label), 96, 96, PixelFormats.Pbgra32);
                    image.Render(palette);
                    int FirstPaintedRow(FrameworkElement element)
                    {
                        var area = new Int32Rect((int)Left(element), 0, (int)element.ActualWidth, image.PixelHeight);
                        var pixels = new uint[area.Width * area.Height];
                        image.CopyPixels(area, pixels, area.Width * 4, 0);
                        int firstInk = Array.FindIndex(pixels, pixel => (pixel >> 24) >= 32);
                        Assert.True(firstInk >= 0);
                        return firstInk / area.Width;
                    }
                    Assert.Equal(FirstPaintedRow(frame), FirstPaintedRow(label));
                    for (int i = 1; i < swatchesInRow.Length; i++)
                        Assert.InRange(Left(swatchesInRow[i]) - Left(swatchesInRow[i - 1]) - swatchesInRow[i - 1].ActualWidth, 7, 9);
                }
            }
            finally
            {
                settings.ThemeId = previous.ThemeId;
                settings.Language = previous.Language;
                LocalizationService.Instance.CurrentLanguage = previous.CurrentLanguage;
                service.SelectTheme(previous.Id, save: false);
            }
        });
    }

    [Theory]
    [InlineData(ThemeCatalog.DefaultId, "en", 1380)]
    [InlineData(ThemeCatalog.MacOSId, "de", 900)]
    public void AccentPalette_PresetsAndCustomInputsStayInSyncAtDifferentWidths(string theme, string language, int width)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var service = ThemeService.Instance;
            var settings = SettingsService.Instance.Settings;
            var previous = (settings.ThemeId, settings.AccentColorHex, settings.AccentColorHue,
                settings.AccentColorSaturation, settings.AccentColorValue, settings.IsDarkMode, settings.ThemeAccents, settings.Language, settings.QuickColors);
            string previousLanguage = LocalizationService.Instance.CurrentLanguage;
            var shutdown = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var host = new Window { Width = width, Height = 680 };
            try
            {
                settings.ThemeAccents = new();
                settings.QuickColors = new();
                settings.Language = language;
                service.SelectTheme(theme);
                service.SetAccentColor(service.CurrentTheme.AccentColor, save: false);
                var model = new MainViewModel();
                var view = new SettingsView { DataContext = model };
                host.Content = view;
                model.ToggleColorPalette();
                RenderSettings(view, $"Accent-{theme}", width);
                var palette = Assert.IsType<Border>(view.FindName("ColorPaletteContainer"));
                var spectrum = Assert.IsType<Grid>(view.FindName("SpectrumBox"));
                var fields = Descendants<TextBox>(palette).ToArray();
                var presets = Descendants<Button>(palette).Where(b => b.Command == model.SelectAccentColorCommand).ToArray();
                var reset = Assert.Single(Descendants<Button>(palette), b => b.Command == model.ResetAccentColorCommand);
                var label = Assert.Single(Descendants<TextBlock>(palette), text => text.Text == Loc.Get("Settings_AccentColor_Presets"));
                Assert.True(label.TranslatePoint(new Point(label.ActualWidth, 0), palette).X < reset.TranslatePoint(new Point(), palette).X);
                Assert.Equal(4, fields.Length);
                Assert.Equal(8, presets.Select(b => b.CommandParameter).Distinct().Count());
                var slots = Enum.GetValues<PackageColor>().Where(slot => slot != PackageColor.None);
                Assert.Equal(slots.Select(slot => ColorHelper.ToHex(((SolidColorBrush)view.FindResource(PackageColorMarker.BrushKey(slot))).Color)),
                    presets.Select(b => (string)b.CommandParameter));
                Assert.All(fields, field => Assert.InRange(field.ActualWidth, 40, 140));
                Assert.True(spectrum.ActualWidth >= palette.ActualWidth * 0.45);
                foreach (var preset in presets)
                {
                    Assert.True(preset.Focusable && preset.ActualWidth >= 24);
                    string hex = Assert.IsType<string>(preset.CommandParameter);
                    Assert.True(ColorHelper.TryParseHex(hex, out var color));
                    Assert.Equal(color, Assert.IsType<SolidColorBrush>(preset.Background).Color);
                    Invoke(preset);
                    Assert.Equal(hex, service.CurrentAccentColorHex);
                    Assert.Equal(new[] { hex, color.R.ToString(), color.G.ToString(), color.B.ToString() }, fields.Select(f => f.Text));
                    Assert.Same(preset, Assert.Single(presets, IsMarked));
                }
                RenderSettings(view, $"AccentSelected-{theme}", width);
                fields[0].SetCurrentValue(TextBox.TextProperty, "#FFFFFF");
                fields[0].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                RenderSettings(view, $"AccentWhite-{theme}", width);
                Assert.Equal("#FFFFFF", model.CurrentAccentColor);
                var marker = Assert.IsType<System.Windows.Shapes.Rectangle>(view.FindName("SpectrumThumb"));
                Assert.Equal(0, Canvas.GetLeft(marker));
                Assert.Equal(0, Canvas.GetTop(marker));
                Assert.DoesNotContain(presets, IsMarked);
                fields[1].SetCurrentValue(TextBox.TextProperty, "0");
                fields[1].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                Assert.Equal("#00FFFF", fields[0].Text);
                var hue = Assert.IsType<Slider>(view.FindName("HueSlider"));
                Assert.Equal(180, hue.Value, precision: 1);
                hue.SetCurrentValue(RangeBase.ValueProperty, 120d);
                Assert.Equal("#00FF00", fields[0].Text);
                Assert.Equal(spectrum.ActualWidth, Canvas.GetLeft(marker) + marker.ActualWidth, 3);
                Invoke(reset);
                Assert.Equal(service.CurrentTheme.AccentColor, fields[0].Text);
                Assert.Equal(service.CurrentTheme.AccentColor, service.CurrentAccentColorHex);

                var edit = Assert.Single(Descendants<Button>(palette), b => b.Command == model.EditQuickColorCommand);
                Assert.True(edit.TranslatePoint(new Point(edit.ActualWidth, 0), palette).X <= reset.TranslatePoint(new Point(), palette).X);
                Invoke(edit);
                Assert.True(model.IsEditingQuickColors);
                var cancel = Assert.Single(Descendants<Button>(palette), b => b.Command == model.CancelQuickColorsCommand);
                var save = Assert.Single(Descendants<Button>(palette), b => b.Command == model.SaveQuickColorsCommand);
                var restore = Assert.Single(Descendants<Button>(palette), b => b.Command == model.ResetQuickColorCommand);
                string accent = service.CurrentAccentColorHex;
                Invoke(presets[1]);
                Assert.Equal(PackageColor.Orange, model.EditingQuickColor!.Slot);
                hue.SetCurrentValue(RangeBase.ValueProperty, 210d);
                Assert.Equal(accent, service.CurrentAccentColorHex);
                Invoke(cancel);
                Assert.Empty(settings.QuickColors);
                Assert.False(model.IsEditingQuickColors);
                Assert.Equal(accent, fields[0].Text);

                RenderSettings(view, $"QuickColors-{theme}", width);
                var swatches = Descendants<Button>(palette).Where(b => b.Command == model.SelectAccentColorCommand).ToArray();
                var rightClick = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0,
                    System.Windows.Input.MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent };
                swatches[3].RaiseEvent(rightClick);
                Assert.True(rightClick.Handled);
                Assert.Equal(PackageColor.Green, model.EditingQuickColor!.Slot);
                string original = fields[0].Text;
                fields[0].SetCurrentValue(TextBox.TextProperty, "#234567");
                fields[0].GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                Invoke(swatches[6]);
                model.UpdateFromHsv(120, 1, 1);
                Invoke(swatches[1]);
                model.CustomAccentColorHex = service.IsDarkMode ? "#1A1A1A" : "#FFFFFF";
                Assert.NotNull(model.EditingQuickColor!.SwatchEdge);
                Invoke(restore);
                Invoke(swatches[6]);
                RenderSettings(view, $"QuickColors-Edit-{theme}", width);
                Assert.Same(swatches[6], Assert.Single(swatches, IsMarked));
                string green = language == "de" ? "Grün" : "Green";
                Assert.Equal(green, swatches[6].ToolTip);
                Assert.Contains(green, label.Text);
                model.CustomAccentColorHex = "#569AD3";
                RenderSettings(view, $"QuickColors-Sky-{theme}", width);
                string sky = language == "de" ? "Himmelblau" : "Sky blue";
                Assert.Equal(sky, swatches[6].ToolTip);
                Assert.Contains(sky, label.Text);
                LocalizationService.Instance.CurrentLanguage = language == "de" ? "en" : "de";
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                string translated = language == "de" ? "Sky blue" : "Himmelblau";
                Assert.Equal(translated, swatches[6].ToolTip);
                Assert.Contains(translated, label.Text);
                LocalizationService.Instance.CurrentLanguage = language;
                model.UpdateFromHsv(120, 1, 1);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(green, swatches[6].ToolTip);
                Assert.Contains(green, label.Text);
                Assert.Equal(language == "de" ? "Dunkelblau" : "Dark blue", swatches[3].ToolTip);
                Assert.True(label.TranslatePoint(new Point(label.ActualWidth, 0), palette).X < restore.TranslatePoint(new Point(), palette).X);
                Assert.Equal(original, ColorHelper.ToHex(((SolidColorBrush)view.FindResource("PackageColorGreenBrush")).Color));
                Assert.Equal(accent, model.CurrentAccentColor);
                Invoke(save);
                Assert.False(model.IsEditingQuickColors);
                Assert.Equal(accent, service.CurrentAccentColorHex);
                Assert.Equal("#234567", settings.QuickColors["Green"]);
                Assert.Equal("#00FF00", settings.QuickColors["Violet"]);
                Assert.Equal("#234567", ColorHelper.ToHex(((SolidColorBrush)view.FindResource("PackageColorGreenBrush")).Color));

                service.Initialize();
                model.SelectedThemeId = theme == ThemeCatalog.DefaultId ? ThemeCatalog.MacOSId : ThemeCatalog.DefaultId;
                Assert.Equal("#234567", model.QuickColors.Single(c => c.Slot == PackageColor.Green).Hex);
                Assert.Equal("#234567", ColorHelper.ToHex(((SolidColorBrush)view.FindResource("PackageColorGreenBrush")).Color));
                model.IsColorPaletteOpen = true;
                RenderSettings(view, $"QuickColors-Restored-{theme}", width);
                Invoke(edit);
                Invoke(Descendants<Button>(palette).Single(b => b.DataContext is QuickColorOption { Slot: PackageColor.Green }));
                Invoke(restore);
                Invoke(save);
                Assert.False(settings.QuickColors.ContainsKey("Orange"));
                Assert.False(settings.QuickColors.ContainsKey("Green"));
                Assert.Equal("#00FF00", settings.QuickColors["Violet"]);
                Assert.Equal(ThemeService.Instance.DefaultQuickColor(PackageColor.Green),
                    ColorHelper.ToHex(((SolidColorBrush)view.FindResource("PackageColorGreenBrush")).Color));
            }
            finally
            {
                host.Content = null;
                host.Close();
                Application.Current.ShutdownMode = shutdown;
                LocalizationService.Instance.CurrentLanguage = previousLanguage;
                (settings.ThemeId, settings.AccentColorHex, settings.AccentColorHue,
                    settings.AccentColorSaturation, settings.AccentColorValue, settings.IsDarkMode, settings.ThemeAccents, settings.Language, settings.QuickColors) = previous;
                service.Initialize();
            }

            static bool IsMarked(Button button) =>
                Assert.Single(Descendants<System.Windows.Shapes.Path>(button)).Visibility == Visibility.Visible;

            static void Invoke(Button button)
            {
                var peer = new ButtonAutomationPeer(button);
                Assert.False(string.IsNullOrWhiteSpace(peer.GetName()));
                ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }
        });
    }

    [Fact]
    public void SettingsSurface_AutostartCheckboxRevertsShowsErrorAndAllowsRetry()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var settings = SettingsService.Instance.Settings;
            bool previous = settings.StartWithWindows;
            bool registered = false;
            bool allowWrite = false;
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Window? host = null;
            try
            {
                settings.StartWithWindows = false;
                var vm = new MainViewModel(readWindowsAutostart: () => registered, setWindowsAutostart: value =>
                {
                    if (!allowWrite) return false;
                    registered = value;
                    return true;
                });
                var view = new SettingsView { DataContext = vm };
                host = new Window { Width = 900, Height = 680, Content = view };
                RenderSettings(view, "Autostart");
                var checkBox = Assert.IsType<CheckBox>(view.FindName("StartWithWindowsCheckBox"));
                var error = Assert.IsType<TextBlock>(view.FindName("StartWithWindowsError"));
                var toggle = Assert.IsAssignableFrom<IToggleProvider>(
                    new CheckBoxAutomationPeer(checkBox).GetPattern(PatternInterface.Toggle));
                void Toggle()
                {
                    toggle.Toggle();
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }

                Assert.False(checkBox.IsChecked);
                Assert.Equal(Visibility.Collapsed, error.Visibility);
                Toggle();
                Assert.False(checkBox.IsChecked);
                Assert.Equal(Visibility.Visible, error.Visibility);
                Assert.Equal(Loc.Get("Settings_StartWithWindows_ChangeFailed"), error.Text);

                allowWrite = true;
                Toggle();
                Assert.True(checkBox.IsChecked);
                Assert.Equal(Visibility.Collapsed, error.Visibility);

                allowWrite = false;
                Toggle();
                Assert.True(checkBox.IsChecked);
                Assert.Equal(Visibility.Visible, error.Visibility);
                var reopened = new SettingsView { DataContext = vm };
                host.Content = reopened;
                RenderSettings(reopened, "AutostartReopened");
                var reopenedCheckBox = Assert.IsType<CheckBox>(reopened.FindName("StartWithWindowsCheckBox"));
                Assert.True(reopenedCheckBox.IsChecked);
                Assert.True(registered);
                Assert.True(settings.StartWithWindows);
            }
            finally
            {
                if (host != null) { host.Content = null; host.Close(); }
                settings.StartWithWindows = previous;
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }

    [Fact]
    public void Chevron_ReversesWithoutReplacingTheExistingTransform()
    {
        RunInSta(() =>
        {
            var original = new TranslateTransform(3, 2);
            var icon = new Border { RenderTransform = original };
            ControlMotion.SetIsExpanded(icon, true);
            var group = Assert.IsType<TransformGroup>(icon.RenderTransform);
            Assert.Same(original, group.Children[0]);
            Assert.Equal(180, Assert.IsType<RotateTransform>(group.Children[1]).Angle);
            ControlMotion.SetIsExpanded(icon, false);
            Assert.Equal(0, Assert.IsType<RotateTransform>(group.Children[1]).Angle);
        });
    }

    private static void EnsureSettingsTheme()
    {
        var app = Application.Current!;
        if (!app.Resources.Contains("EqualsToVisConverter"))
        {
            string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Reepax"));
            var application = XDocument.Load(Path.Combine(project, "App.xaml"));
            var resources = new XElement(application.Descendants().First(element => element.Name.LocalName == "ResourceDictionary"));
            foreach (var element in resources.DescendantsAndSelf())
            {
                if (element.Name.NamespaceName.StartsWith("clr-namespace:") && !element.Name.NamespaceName.Contains(";assembly="))
                    element.Name = XName.Get(element.Name.LocalName, element.Name.NamespaceName + ";assembly=Reepax");
                if (element.Attribute("Source") is { } source)
                    source.Value = "pack://application:,,,/Reepax;component/" + source.Value;
            }
            foreach (var attribute in application.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                resources.SetAttributeValue(attribute.Name, attribute.Value.StartsWith("clr-namespace:") ? attribute.Value + ";assembly=Reepax" : attribute.Value);
            app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(resources.ToString()));
        }
        if (!app.Resources.Contains("ModernButtonStyle"))
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Reepax;component/Themes/DarkTheme.xaml") });
    }

    [Fact]
    public void ButtonFeedback_PreservesPositionAndReleasesAnimationsOnUnload()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var position = new TranslateTransform(12, 3);
            var button = new Button { Style = (Style)Application.Current.FindResource("ModernButtonStyle"), RenderTransform = position };
            button.ApplyTemplate();
            var frame = Assert.IsType<Border>(VisualTreeHelper.GetChild(button, 0));
            var surface = Assert.IsAssignableFrom<FrameworkElement>(frame.Child);
            Transform original = surface.RenderTransform;
            Transform frameTransform = frame.RenderTransform;
            button.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var field = typeof(ButtonBase).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Single(candidate => candidate.FieldType == typeof(DependencyPropertyKey) && candidate.Name.Contains("IsPressed", StringComparison.Ordinal));
            var pressedKey = (DependencyPropertyKey)field.GetValue(null)!;
            button.SetValue(pressedKey, true);
            var group = Assert.IsType<TransformGroup>(surface.RenderTransform);
            var offset = Assert.IsType<TranslateTransform>(group.Children[1]);
            PumpSettingsAnimations();
            Assert.Equal(1, offset.Y, precision: 3);
            Assert.Same(frameTransform, frame.RenderTransform);
            button.SetValue(pressedKey, false);
            button.SetValue(pressedKey, true);
            button.SetValue(pressedKey, false);
            PumpSettingsAnimations();
            Assert.Equal(0, offset.Y, precision: 3);
            Assert.False(offset.HasAnimatedProperties);
            button.SetValue(pressedKey, true);
            button.IsEnabled = false;
            Assert.Equal(0, offset.Y);
            Assert.False(offset.HasAnimatedProperties);
            Assert.Same(position, button.RenderTransform);
            button.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            Assert.Same(original, surface.RenderTransform);
            button.SetValue(pressedKey, true);
            Assert.Same(original, surface.RenderTransform);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Expansion_RapidReversalSettlesAndUnloadingReleasesAnimation(bool expanded)
    {
        RunInSta(() =>
        {
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var original = new TranslateTransform(2, 3);
            var icon = new Border { Width = 8, Height = 8 };
            var child = new Border { Width = 180, Height = 140, RenderTransform = original, Child = icon };
            var expander = new AnimatedExpansionDecorator { Child = child, IsExpanded = false, EnableAnimation = true };
            BindingOperations.SetBinding(icon, ControlMotion.IsExpandedProperty, new Binding(nameof(expander.IsExpanded)) { Source = expander });
            var host = new Window { Content = expander, Width = 220, Height = 200, Left = -10000, Top = -10000, ShowInTaskbar = false };
            try
            {
                host.Show();
                PumpSettingsAnimations();
                expander.IsExpanded = true;
                PumpSettingsAnimations(45);
                double progress = expander.ExpansionProgress;
                var rotation = Assert.IsType<RotateTransform>(Assert.IsType<TransformGroup>(icon.RenderTransform).Children[1]);
                double angle = rotation.Angle;
                Assert.InRange(progress, 0.0, 1.0);
                expander.IsExpanded = false;
                if (SystemParameters.ClientAreaAnimation)
                {
                    Assert.Equal(progress, expander.ExpansionProgress, precision: 3);
                    Assert.Equal(angle, rotation.Angle, precision: 3);
                }
                Assert.False(child.IsHitTestVisible);
                expander.IsExpanded = true;
                expander.IsExpanded = expanded;
                PumpSettingsAnimations();
                Assert.Equal(expanded ? 1.0 : 0.0, expander.ExpansionProgress);
                Assert.Equal(expanded ? Visibility.Visible : Visibility.Collapsed, child.Visibility);
                Assert.Equal(expanded, child.IsHitTestVisible);
                Assert.False(expander.HasAnimatedProperties);
                Assert.Equal(expanded ? 180 : 0, rotation.Angle);
                Assert.False(rotation.HasAnimatedProperties);
                Assert.Same(original, Assert.IsType<TransformGroup>(child.RenderTransform).Children[0]);
                expander.IsExpanded = !expanded;
                host.Content = null;
                PumpSettingsAnimations();
                Assert.False(expander.HasAnimatedProperties);
                Assert.False(rotation.HasAnimatedProperties);
                Assert.Equal(expander.IsExpanded ? 1.0 : 0.0, expander.ExpansionProgress);
                expander.Child = null;
                Assert.Same(original, child.RenderTransform);
            }
            finally
            {
                host.Content = null;
                host.Close();
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }

    private static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    [Fact]
    public void StartupSurface_RendersLocalizedStepsWithoutChangingProgressLayout()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Reepax", "MainWindow.xaml"));
            var document = XDocument.Load(source);
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var overlayMarkup = new XElement(document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "StartupLoadingOverlay"));
            foreach (var attribute in document.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                overlayMarkup.SetAttributeValue(attribute.Name, attribute.Value.StartsWith("clr-namespace:") ? attribute.Value + ";assembly=Reepax" : attribute.Value);
            var overlay = (Grid)XamlReader.Parse(overlayMarkup.ToString());
            var progress = (ScaleTransform)overlay.FindName("StartupProgressScale");
            var fill = (Border)overlay.FindName("StartupProgressFill");
            var detail = (TextBlock)overlay.FindName("StartupStatusDetail");
            string language = Reepax.Services.Localization.LocalizationService.Instance.CurrentLanguage;
            try
            {
                foreach (string selectedLanguage in new[] { "de", "en" })
                {
                    Reepax.Services.Localization.LocalizationService.Instance.CurrentLanguage = selectedLanguage;
                    detail.Text = Reepax.Services.Localization.Loc.Get("Startup_Step_PreheatingComponents");
                    progress.ScaleX = 0.55;
                    RenderSettings(overlay, "Startup" + selectedLanguage);
                    Assert.Equal(300, fill.ActualWidth);
                    progress.ScaleX = 1;
                    overlay.UpdateLayout();
                    Assert.Equal(300, fill.ActualWidth);
                    Assert.True(detail.ActualWidth <= 300);
                }
            }
            finally
            {
                Reepax.Services.Localization.LocalizationService.Instance.CurrentLanguage = language;
            }
        });
    }

    private static void RenderSettings(FrameworkElement view, string name, int width = 900)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        view.Measure(new Size(width, 680));
        view.Arrange(new Rect(0, 0, width, 680));
        view.UpdateLayout();
        WaitForSettingsLayout(view);
        SaveSettingsPreview(view, name, width, 680);
    }

    private static void SaveSettingsPreview(FrameworkElement view, string name, int width, int height)
    {
        string? directory = Environment.GetEnvironmentVariable("REEPAX_UI_PREVIEW_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(output);
    }

    private static void WaitForSettingsLayout(FrameworkElement view)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var expanders = Descendants<AnimatedExpansionDecorator>(view).ToArray();
        var elements = Descendants<FrameworkElement>(view).Where(element =>
            element is AnimatedExpansionDecorator || element.Name.StartsWith("Category", StringComparison.Ordinal) ||
            element.Name.EndsWith("SoundVolumeContainer", StringComparison.Ordinal) ||
            element.Name.EndsWith("SoundVolumeContent", StringComparison.Ordinal) ||
            FadeAnimation.GetIsShown(element).HasValue).Prepend(view).ToArray();
        bool VolumeReady(string name, bool expanded) => view.FindName(name) is not Border border ||
            (border.Visibility == (expanded ? Visibility.Visible : Visibility.Collapsed) && !border.HasAnimatedProperties);
        bool Settled() => view.IsMeasureValid && view.IsArrangeValid &&
            expanders.All(element => !element.HasAnimatedProperties && element.ExpansionProgress == (element.IsExpanded ? 1 : 0)) &&
            elements.All(element => !element.HasAnimatedProperties && !element.RenderTransform.HasAnimatedProperties) &&
            (view.DataContext is not MainViewModel model ||
                (VolumeReady("CompletionSoundVolumeContainer", model.EnableCompletionSound) &&
                 VolumeReady("ErrorSoundVolumeContainer", model.EnableErrorSound) &&
                 VolumeReady("ClickSoundVolumeContainer", model.EnableClickSound) &&
                 VolumeReady("ToggleSoundVolumeContainer", model.EnableToggleSound) &&
                 VolumeReady("UntoggleSoundVolumeContainer", model.EnableUntoggleSound)));
        if (Settled()) return;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => frame.Continue = !Settled() && deadline.Elapsed < TimeSpan.FromSeconds(3);
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(Settled(), "Settings layout and transitions did not finish.");
    }

    private static void PumpSettingsAnimations(int milliseconds = 280)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
