using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

internal static partial class WindowDownloadFlowWorker
{
    private static readonly DependencyPropertyKey PressedKey = (DependencyPropertyKey)typeof(ButtonBase)
        .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
        .Single(field => field.FieldType == typeof(DependencyPropertyKey) && field.Name.Contains("IsPressed", StringComparison.Ordinal))
        .GetValue(null)!;

    private static async Task CheckPackageColorsAsync(string directory, string language, bool keyboard)
    {
        var first = Add("Atlas Collection", PackageColor.None);
        var second = Add("Atlas Updates", PackageColor.Gold);
        var other = Add("Soundtrack", PackageColor.Teal);
        var main = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        var menu = (ContextMenu)main.FindResource("PackageContextMenu");
        var model = main.ViewModel;
        try
        {
            main.Show();
            await IdleAsync();
            if (language == "de") model.SelectedThemeId = ThemeCatalog.MacOSId;
            model.SearchFilterText = "Atlas";
            await IdleAsync();
            Assert.Equal(2, model.RootPackages.Count);
            var originalSize = Row(first).RenderSize;
            first.IsSelected = second.IsSelected = other.IsSelected = true;
            await Choose(first, PackageColor.Violet, expected: null);
            Assert.Equal(PackageColor.Violet, first.MarkerColor);
            Assert.Equal(PackageColor.Violet, second.MarkerColor);
            Assert.Equal(PackageColor.Teal, other.MarkerColor);
            await Settled(first, PackageColor.Violet);
            Assert.Equal(originalSize, Row(first).RenderSize);
            Assert.True(first.IsSelected && second.IsSelected);

            model.SearchFilterText = "";
            await IdleAsync();
            first.IsSelected = second.IsSelected = other.IsSelected = false;
            await Choose(second, PackageColor.Orange, PackageColor.Violet);
            Assert.Equal(PackageColor.Violet, first.MarkerColor);
            Assert.Equal(PackageColor.Orange, second.MarkerColor);
            await Settled(second, PackageColor.Orange);
            // The row tint must remain visible through the entire expander hit area.
            var toggle = Assert.Single(Descendants<ToggleButton>(Row(second)), b => b.GetType() == typeof(ToggleButton));
            var hover = (DependencyPropertyKey)typeof(UIElement).GetField("IsMouseOverPropertyKey",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            toggle.SetValue(hover, true);
            await IdleAsync();
            Assert.True((bool)toggle.GetValue(UIElement.IsMouseOverProperty));
            var surface = Assert.IsType<Grid>(VisualTreeHelper.GetChild(toggle, 0));
            Assert.Equal(0, Assert.IsType<SolidColorBrush>(surface.Background).Color.A);
            Assert.DoesNotContain(Descendants<Border>(toggle), b => b.Background != null || b.BorderThickness != new Thickness(0));
            var arrow = Assert.IsType<System.Windows.Shapes.Path>(toggle.Template.FindName("Arrow", toggle));
            Assert.True(arrow.IsVisible && toggle.IsHitTestVisible && toggle.ActualWidth >= 16);
            var size = arrow.RenderSize;
            var center = arrow.TranslatePoint(new Point(size.Width / 2, size.Height / 2), toggle);
            var rotation = Assert.IsType<RotateTransform>(arrow.RenderTransform);
            Assert.Equal(90, rotation.Angle);
            main.Activate();
            toggle.Focus();
            main.UpdateLayout();
            Assert.True(toggle.IsKeyboardFocused);
            Assert.Equal(size, arrow.RenderSize);
            Assert.Equal(0, Assert.IsType<SolidColorBrush>(surface.Background).Color.A);
            toggle.SetValue(PressedKey, true);
            main.UpdateLayout();
            Assert.True(toggle.IsPressed);
            Assert.Equal(size, arrow.RenderSize);
            Assert.Equal(0, Assert.IsType<SolidColorBrush>(surface.Background).Color.A);
            DialogUiTests.SaveOverviewPreview(main.DownloadRowsList, "PackageArrow-" + language);
            toggle.SetValue(PressedKey, false);
            var peer = new ToggleButtonAutomationPeer(toggle);
            var action = Assert.IsAssignableFrom<IToggleProvider>(peer.GetPattern(PatternInterface.Toggle));
            action.Toggle();
            if (SystemParameters.ClientAreaAnimation) Assert.True(rotation.HasAnimatedProperties);
            await UntilAsync(() => !rotation.HasAnimatedProperties);
            Assert.False(second.IsExpanded);
            Assert.Same(rotation, arrow.RenderTransform);
            Assert.Equal(0, Assert.IsType<RotateTransform>(arrow.RenderTransform).Angle);
            Assert.Equal(size, arrow.RenderSize);
            Assert.Equal(center, arrow.TranslatePoint(new Point(size.Width / 2, size.Height / 2), toggle));
            Assert.Equal(0, Assert.IsType<SolidColorBrush>(surface.Background).Color.A);
            DialogUiTests.SaveOverviewPreview(main.DownloadRowsList, "PackageClosed-" + language);
            action.Toggle();
            if (SystemParameters.ClientAreaAnimation) Assert.True(rotation.HasAnimatedProperties);
            await UntilAsync(() => !rotation.HasAnimatedProperties);
            Assert.True(second.IsExpanded);
            Assert.Same(rotation, arrow.RenderTransform);
            Assert.Equal(90, Assert.IsType<RotateTransform>(arrow.RenderTransform).Angle);
            Assert.Equal(size, arrow.RenderSize);
            Assert.Equal(center, arrow.TranslatePoint(new Point(size.Width / 2, size.Height / 2), toggle));
            action.Toggle();
            action.Toggle();
            await UntilAsync(() => !rotation.HasAnimatedProperties);
            Assert.True(second.IsExpanded);
            Assert.Equal(90, rotation.Angle);
            Assert.Equal(size, arrow.RenderSize);
            toggle.SetValue(hover, false);
            Assert.Equal(PackageColor.Orange, second.MarkerColor);
            var previous = Marker(second).DisplayColor;
            DialogUiTests.SaveOverviewPreview(main.DownloadRowsList, "PackageColors-" + language);
            model.SelectedThemeId = language == "de" ? ThemeCatalog.DefaultId : ThemeCatalog.MacOSId;
            await IdleAsync();
            await Settled(second, PackageColor.Orange);
            Assert.NotEqual(previous, Marker(second).DisplayColor);

            await Choose(first, PackageColor.None, PackageColor.Violet);
            await Settled(first, PackageColor.None);
            Assert.Equal(PackageColor.None, first.MarkerColor);
            Assert.Equal(PackageColor.Orange, second.MarkerColor);

            // Edit a slot that is already used by the row and its cached context menu.
            var accent = model.CurrentAccentColor;
            model.IsColorPaletteOpen = true;
            model.EditQuickColorCommand.Execute(nameof(PackageColor.Orange));
            model.CustomAccentColorHex = "#569AD3";
            Assert.NotEqual("#569AD3", ColorHelper.ToHex(Marker(second).DisplayColor));
            model.SaveQuickColorsCommand.Execute(null);
            await IdleAsync();
            await Settled(second, PackageColor.Orange);
            Assert.Equal("#569AD3", ColorHelper.ToHex(Marker(second).DisplayColor));
            Assert.Equal(accent, model.CurrentAccentColor);
            // A cancelled draft cannot leak into the accent or the download list.
            model.SelectedMainTab = AppMainTab.Settings;
            await IdleAsync();
            model.EditQuickColorCommand.Execute(nameof(PackageColor.Orange));
            model.CustomAccentColorHex = "#EF1357";
            var settings = (SettingsView)main.FindName("SettingsTabContent");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(settings), 0, Key.Escape)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            settings.RaiseEvent(escape);
            Assert.True(escape.Handled);
            Assert.False(model.IsEditingQuickColors);
            Assert.Equal(accent, model.CustomAccentColorHex);
            model.EditQuickColorCommand.Execute(nameof(PackageColor.Orange));
            model.CustomAccentColorHex = "#234567";
            model.SelectedMainTab = AppMainTab.Downloads;
            await IdleAsync();
            Assert.False(model.IsEditingQuickColors);
            Assert.Equal(accent, model.CustomAccentColorHex);
            await Settled(second, PackageColor.Orange);
            Assert.Equal("#569AD3", ColorHelper.ToHex(Marker(second).DisplayColor));
            await Choose(first, PackageColor.Orange, PackageColor.None);
            await Settled(first, PackageColor.Orange);
            Assert.Equal(Marker(second).DisplayColor, Marker(first).DisplayColor);
            await Choose(first, PackageColor.None, PackageColor.Orange);
            Assert.Equal(PackageColor.None, first.MarkerColor);
            Assert.Equal(PackageColor.Orange, second.MarkerColor);
            Assert.Equal(PackageColor.Teal, other.MarkerColor);
            Assert.Equal(new[] { first, second, other }, model.Packages);
            Assert.All(model.Packages, package =>
            {
                var item = Assert.Single(package.Items);
                Assert.Equal(DownloadStatus.Paused, item.Status);
                Assert.Equal(17, item.DownloadedBytes);
                Assert.Empty(Descendants<PackageColorMarker>(Row(item)));
            });
        }
        finally
        {
            menu.IsOpen = false;
            main.Close();
        }

        DownloadPackage Add(string name, PackageColor color)
        {
            var package = new DownloadPackage { Name = name, MarkerColor = color, IsExpanded = true,
                SaveDirectory = Path.Combine(directory, name), AutoExtractArchives = false, AutoPar2Repair = false };
            package.Items.Add(new DownloadItem { FileName = "sample.bin", TotalBytes = 100, DownloadedBytes = 17,
                PackageId = package.Id, Status = DownloadStatus.Paused, OriginalUrl = "https://example.invalid/sample.bin" });
            QueueManager.Instance.Packages.Add(package);
            return package;
        }

        Border Row(object target) => Assert.Single(Descendants<Border>(main.DownloadRowsList),
            b => b.Name is "PackageBorder" or "ItemBorder" && ReferenceEquals(b.DataContext, target));

        PackageColorMarker Marker(DownloadPackage package) => Assert.Single(Descendants<PackageColorMarker>(Row(package)));

        async Task Settled(DownloadPackage package, PackageColor color)
        {
            var marker = Marker(package);
            Assert.False(marker.IsHitTestVisible);
            Assert.Equal(color, marker.MarkerColor);
            await UntilAsync(() => !marker.HasAnimatedProperties);
            if (color == PackageColor.None) Assert.Equal(0, marker.DisplayColor.A);
            else Assert.Equal(((SolidColorBrush)main.FindResource(PackageColorMarker.BrushKey(color))).Color, marker.DisplayColor);
        }

        async Task Choose(DownloadPackage target, PackageColor color, PackageColor? expected)
        {
            var row = Row(target);
            Assert.Same(menu, row.ContextMenu);
            if (!keyboard)
                row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
                    { RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent });
            menu.Placement = PlacementMode.Bottom;
            menu.PlacementTarget = row;
            menu.IsOpen = true;
            await IdleAsync();
            var header = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Tag, "PackageColor"));
            Assert.Equal(language == "de" ? "Paketfarbe" : "Package color", header.Header);
            string customLabel = language == "de" ? "Himmelblau" : "Sky blue";
            Assert.Equal(expected == PackageColor.Orange ? customLabel :
                expected.HasValue ? Loc.Get("PackageColor_" + expected) : Loc.Get("PackageColor_Mixed"), header.InputGestureText);
            if (keyboard) PressKey(header, Key.Right);
            else header.IsSubmenuOpen = true;
            await IdleAsync();
            Assert.True(header.IsSubmenuOpen);
            var popup = Assert.IsType<Popup>(header.Template.FindName("PART_Popup", header));
            Assert.True(popup.IsOpen && PopupMorph.GetIsEnabled(popup));
            var choices = header.Items.Cast<MenuItem>().ToArray();
            Assert.Equal(9, choices.Length);
            Assert.Equal(9, choices.Select(entry => entry.Tag).Distinct().Count());
            foreach (var choice in choices)
            {
                var value = (PackageColor)choice.Tag;
                Assert.Equal(expected == value, choice.IsChecked);
                Assert.True(choice.IsVisible && choice.IsEnabled && choice.ActualHeight > 0);
                Assert.DoesNotContain("PackageColor_", (string)choice.Header);
                if (value == PackageColor.Orange && (expected == PackageColor.Orange || expected == PackageColor.None))
                    Assert.Equal(customLabel, choice.Header);
                if (value != PackageColor.None)
                    Assert.Equal(((SolidColorBrush)main.FindResource(PackageColorMarker.BrushKey(value))).Color,
                        ((SolidColorBrush)((System.Windows.Shapes.Ellipse)choice.Icon).Fill).Color);
            }
            if (color == PackageColor.Orange)
            {
                await UntilAsync(() => !((MorphingPopupBorder)popup.Child).HasAnimatedProperties);
                DialogUiTests.SaveOverviewPreview(menu, "PackageMenu-" + language);
                DialogUiTests.SaveOverviewPreview((FrameworkElement)popup.Child, "ColorOptions-" + language);
            }
            var action = choices.Single(entry => Equals(entry.Tag, color));
            if (keyboard) PressKey(action, Key.Enter);
            else
            {
                // Use the real menu action without moving the system pointer into the popup.
                var invoke = Assert.IsAssignableFrom<IInvokeProvider>(
                    new MenuItemAutomationPeer(action).GetPattern(PatternInterface.Invoke));
                invoke.Invoke();
            }
            await IdleAsync();
            Assert.False(menu.IsOpen);
        }

        static void PressKey(MenuItem action, Key key)
        {
            action.Focus();
            var press = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(action), 0, key)
                { RoutedEvent = Keyboard.KeyDownEvent };
            action.RaiseEvent(press);
            Assert.True(press.Handled);
        }
    }
}
