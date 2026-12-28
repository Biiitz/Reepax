using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Localization;

namespace Reepax.ViewModels;

public sealed partial class QuickColorOption(PackageColor slot) : ObservableObject
{
    public PackageColor Slot { get; } = slot;
    public string Key => Slot.ToString();
    public string DefaultHex { get; } = ThemeService.Instance.DefaultQuickColor(slot);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hex), nameof(Label), nameof(CheckBrush), nameof(SwatchEdge))]
    private string? _customHex = ThemeService.CustomQuickColor(slot);

    [ObservableProperty]
    private bool _isMarked;

    public string Hex => CustomHex ?? DefaultHex;
    public string Label => ThemeService.QuickColorName(Slot, CustomHex);
    public Brush CheckBrush => ColorHelper.TryParseHex(Hex, out var color) && ColorHelper.GetContrastForeground(color) == Colors.Black
        ? Brushes.Black : Brushes.White;

    public Brush? SwatchEdge => ColorHelper.TryParseHex(Hex, out var color) && ColorHelper.NeedsSwatchEdge(color)
        ? Brushes.Gray : null;

    internal void RefreshLanguage() => OnPropertyChanged(nameof(Label));
}

public partial class MainViewModel
{
    private QuickColorOption[]? _quickColors;
    public IReadOnlyList<QuickColorOption> QuickColors
    {
        get
        {
            if (_quickColors == null)
            {
                _quickColors = Enum.GetValues<PackageColor>().Where(slot => slot != PackageColor.None)
                    .Select(slot => new QuickColorOption(slot)).ToArray();
                UpdateQuickColorSelection();
            }
            return _quickColors;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingQuickColors), nameof(QuickColorHeading))]
    private QuickColorOption? _editingQuickColor;

    public bool IsEditingQuickColors => EditingQuickColor != null;
    public string QuickColorHeading => EditingQuickColor == null ? Loc.Get("Settings_AccentColor_Presets")
        : Loc.Format("Settings_QuickColors_Editing", EditingQuickColor.Label);

    partial void OnCurrentAccentColorChanged(string value) => UpdateQuickColorSelection();

    private void UpdateQuickColorSelection()
    {
        if (_quickColors == null) return;
        foreach (var option in _quickColors)
            option.IsMarked = EditingQuickColor == null ? option.Hex == CurrentAccentColor : option == EditingQuickColor;
    }

    private void ReloadQuickColors()
    {
        if (_quickColors == null) return;
        _quickColors = null;
        OnPropertyChanged(nameof(QuickColors));
    }

    partial void OnIsColorPaletteOpenChanged(bool value)
    {
        if (!value) CancelQuickColors();
    }

    [RelayCommand]
    private void EditQuickColor(string? key)
    {
        if (!IsColorPaletteOpen) return;
        EditingQuickColor = QuickColors.FirstOrDefault(c => key == null ? c.IsMarked : c.Key == key) ?? QuickColors[0];
        UpdateQuickColorSelection();
        LoadQuickColor();
    }

    private void LoadQuickColor()
    {
        if (EditingQuickColor != null && ColorHelper.TryParseHex(EditingQuickColor.Hex, out var color))
            UpdateFromRgb(color.R, color.G, color.B, applyToTheme: false);
    }

    [RelayCommand]
    private void ResetQuickColor()
    {
        if (EditingQuickColor == null) return;
        EditingQuickColor.CustomHex = null;
        LoadQuickColor();
    }

    [RelayCommand]
    private void SaveQuickColors()
    {
        if (!IsEditingQuickColors) return;
        var colors = new Dictionary<string, string>(_settingsService.Settings.QuickColors ?? new());
        foreach (var option in QuickColors)
        {
            if (option.CustomHex == null) colors.Remove(option.Key);
            else colors[option.Key] = option.CustomHex;
        }
        ThemeService.Instance.SaveQuickColors(colors);
        CancelQuickColors();
    }

    [RelayCommand]
    private void CancelQuickColors()
    {
        if (!IsEditingQuickColors) return;
        EditingQuickColor = null;
        ReloadQuickColors();
        SyncAccentColorState(ThemeService.Instance.CurrentAccentColorHex);
    }
}
