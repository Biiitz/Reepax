using System.Windows;
using System.Windows.Media;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services;

public partial class ThemeService
{
    private readonly Dictionary<string, ThemeAccentSettings> _previewAccents = new();
    private AppSettings? _accentSettingsOwner;

    internal ThemeAccentSettings GetAccentSettings(string? themeId)
    {
        var settings = SettingsService.Instance.Settings;
        if (!ReferenceEquals(_accentSettingsOwner, settings))
        {
            _previewAccents.Clear();
            _accentSettingsOwner = settings;
        }
        settings.ThemeAccents ??= new();
        // Seed all existing themes before the legacy active color can change.
        foreach (var theme in ThemeCatalog.Themes)
        {
            if (!settings.ThemeAccents.TryGetValue(theme.Id, out var saved) || saved == null ||
                !ColorHelper.TryParseHex(saved.Hex, out _))
                settings.ThemeAccents[theme.Id] = new ThemeAccentSettings
                {
                    Hex = ColorHelper.TryParseHex(settings.AccentColorHex, out _) ? settings.AccentColorHex : FixedAccentColorHex,
                    Hue = settings.AccentColorHue, Saturation = settings.AccentColorSaturation, Value = settings.AccentColorValue
                };
        }
        string id = ThemeCatalog.Resolve(themeId).Id;
        return _previewAccents.TryGetValue(id, out var preview) ? preview : settings.ThemeAccents[id];
    }

    private static void SetLegacyAccent(AppSettings settings, ThemeAccentSettings accent)
    {
        settings.AccentColorHex = accent.Hex;
        settings.AccentColorHue = accent.Hue;
        settings.AccentColorSaturation = accent.Saturation;
        settings.AccentColorValue = accent.Value;
    }

    private ResourceDictionary? _themeDefaults;

    internal static string? CustomQuickColor(PackageColor slot)
    {
        var colors = SettingsService.Instance.Settings.QuickColors;
        return slot != PackageColor.None && colors != null && colors.TryGetValue(slot.ToString(), out var hex) &&
            ColorHelper.TryParseHex(hex, out var color) && color.A == 255 ? ColorHelper.ToHex(color) : null;
    }

    internal static string QuickColorName(PackageColor slot, string? customHex)
    {
        var name = slot != PackageColor.None && customHex != null && ColorHelper.TryParseHex(customHex, out var color)
            ? ColorHelper.ShadeName(color) : slot.ToString();
        return Loc.Get($"PackageColor_{name}");
    }

    internal string DefaultQuickColor(PackageColor slot)
    {
        var key = PackageColorMarker.BrushKey(slot);
        var brush = (SolidColorBrush)(_themeDefaults?[key] ?? Application.Current.FindResource(key));
        return ColorHelper.ToHex(brush.Color);
    }

    private void ApplyQuickColors()
    {
        if (Application.Current is not { } app) return;
        foreach (var slot in Enum.GetValues<PackageColor>())
        {
            if (slot == PackageColor.None) continue;
            var key = PackageColorMarker.BrushKey(slot);
            var hex = CustomQuickColor(slot) ?? DefaultQuickColor(slot);
            if (app.TryFindResource(key) is SolidColorBrush current && ColorHelper.ToHex(current.Color) == hex)
                continue;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            app.Resources[key] = brush;
        }
    }

    internal void SaveQuickColors(Dictionary<string, string> colors)
    {
        var service = SettingsService.Instance;
        service.Settings.QuickColors = colors;
        ApplyQuickColors();
        service.RequestSaveSettings();
    }

    internal static double NormalizeSelectionOpacity(double opacity) =>
        double.IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : 1;

    internal void ApplySelectionOpacity()
    {
        if (Application.Current is { } app)
            app.Resources["DownloadSelectionOpacity"] = NormalizeSelectionOpacity(SettingsService.Instance.Settings.DownloadSelectionOpacity);
    }
}
