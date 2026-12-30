using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reepax.Models;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class ColumnWidthPersistenceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ColumnWidths_");
    private string SettingsPath => Path.Combine(_directory.FullName, "settings.json");
    private SettingsService? _storage;

    private MainViewModel Open()
    {
        _storage = new SettingsService(SettingsPath);
        Assert.False(_storage.HasSettingsLoadFailed);
        return new MainViewModel(settingsService: _storage, readWindowsAutostart: () => false);
    }

    private static double[] Widths(MainViewModel model) =>
        AppSettings.DefaultColumnOrder.Select(model.GetColumnPixelWidth).ToArray();

    private void SaveAndCheck(double[] widths)
    {
        _storage!.SaveSettings();
        string file = File.ReadAllText(SettingsPath);
        Assert.True(SecureAppDataStorage.IsEncrypted(file));
        using var saved = JsonDocument.Parse(SecureAppDataStorage.DecryptString(file));
        Assert.Equal(widths, AppSettings.DefaultColumnOrder.Select(column =>
            saved.RootElement.GetProperty("ColWidth" + column).GetDouble()));
    }

    [Theory]
    [InlineData(180, 110, 95, 137)]
    [InlineData(160, 100, 95, 137)]
    [InlineData(159.9, 100, 110, 137)]
    [InlineData(160, 99.9, 109.9, 137)]
    [InlineData(160, 99.9, 110, 137)]
    [InlineData(160.1, 100.1, 110.1, 137)]
    [InlineData(140, 90, 95, 95)]
    public void ResizedColumns_SurviveTwoRestarts(double savePath, double checksum, double actions, double status)
    {
        var model = Open();
        model.ShowColSavePath = model.ShowColChecksum = model.ShowColDuration = true;
        model.ShowColSpeed = false;
        model.ToggleColumnSort("Duration");
        model.MoveColumn("Duration", 1);
        model.ColWidthName = 500;
        var order = model.ColumnOrder.ToArray();
        var visible = order.Select(model.IsColumnVisible).ToArray();

        void Resize(string column, double width)
        {
            double current = model.GetColumnPixelWidth(column);
            MainWindow.ResizeMetadataColumn(model, column, current, model.ColWidthName, width - current);
            Assert.Equal(width, model.GetColumnPixelWidth(column));
        }
        Resize("SavePath", savePath);
        Resize("Checksum", checksum);
        Resize("Actions", actions);
        Resize("Status", status);
        Resize("Size", 103.5);
        Resize("Duration", 88);
        Assert.Equal("Duration", model.SortColumn);
        Assert.Equal(ListSortDirection.Descending, model.SortDirection);
        var widths = Widths(model);
        SaveAndCheck(widths);

        for (int i = 0; i < 2; i++)
        {
            model = Open();
            Assert.Equal(widths, Widths(model));
            Assert.Equal(order, model.ColumnOrder);
            Assert.Equal(visible, order.Select(model.IsColumnVisible));
            Assert.Equal(88, model.ActualColWidthSlot1);
            SaveAndCheck(widths);
        }
    }

    // Serialized defaults from 4216098 and 780825b, before the Duration column existed.
    private static JsonObject LegacyLayout(bool wide)
    {
        string[] columns = AppSettings.DefaultColumnOrder.Where(c => c != "Duration").ToArray();
        int[] widths = wide ? [340, 120, 180, 95, 180, 105, 85, 160, 130, 130, 110, 135]
                            : [220, 75, 140, 75, 110, 80, 65, 95, 95, 95, 90, 95];
        var json = new JsonObject();
        if (!wide) json["ColumnOrder"] = JsonSerializer.SerializeToNode(columns);
        for (int i = 0; i < columns.Length; i++)
        {
            json["ColWidth" + columns[i]] = widths[i];
            json["ShowCol" + columns[i]] = columns[i] is not ("SavePath" or "AddedDate" or "CompletedDate" or "Checksum");
        }
        return json;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void HistoricalDefaults_MigrateOnceAndCanBeChosenAgain(bool wide, bool backup)
    {
        var legacy = LegacyLayout(wide);
        legacy["DefaultDownloadDirectory"] = _directory.FullName;
        File.WriteAllText(SettingsPath + (backup ? ".bak" : ""), legacy.ToJsonString());
        var model = Open();
        double[] defaults = [220, 75, 140, 75, 110, 80, 65, 170, 75, 95, 95, 90, 95];
        Assert.Equal(defaults, Widths(model));
        SaveAndCheck(defaults);

        model = Open();
        Assert.Equal(defaults, Widths(model));
        Assert.Equal(_directory.FullName, _storage!.Settings.DefaultDownloadDirectory);
        foreach (var column in AppSettings.DefaultColumnOrder.Where(c => c != "Duration"))
            MainWindow.SetColumnWidth(model, column, legacy["ColWidth" + column]!.GetValue<int>());
        var chosen = Widths(model);
        SaveAndCheck(chosen);
        model = Open();
        Assert.Equal(chosen, Widths(model));
        model.ResetColumnWidths();
        Assert.Equal(defaults, Widths(Open()));
    }

    [Theory]
    [InlineData(true, "custom")]
    [InlineData(false, "custom")]
    [InlineData(true, "visibility")]
    [InlineData(false, "order")]
    [InlineData(false, "missing")]
    [InlineData(false, "ambiguous")]
    public void IncompleteOrCustomizedLegacyLayouts_ArePreserved(bool wide, string variant)
    {
        var legacy = LegacyLayout(wide);
        if (variant == "custom") legacy["ColWidthSize"] = 102;
        if (variant == "visibility") legacy["ShowColSavePath"] = true;
        if (variant == "order") legacy["ColumnOrder"] = JsonSerializer.SerializeToNode(
            AppSettings.DefaultColumnOrder.Where(c => c != "Duration").Reverse());
        if (variant == "missing") legacy.Remove("ColWidthSize");
        if (variant == "ambiguous") legacy["AccentColorHex"] = "#3B82F6";
        File.WriteAllText(SettingsPath, legacy.ToJsonString());
        var model = Open();
        Assert.Equal(wide ? 180 : 140, model.ColWidthSavePath);
        Assert.Equal(wide ? 160 : 95, model.ColWidthStatus);
        Assert.Equal(variant == "custom" ? 102 : wide ? 95 : 75, model.ColWidthSize);
        Assert.Equal(variant == "visibility", model.ShowColSavePath);
        Assert.Equal(variant == "order" ? "Actions" : "Name", model.ColumnOrder[0]);
    }

    [Fact]
    public void InvalidWidths_OnlyResetAffectedColumns()
    {
        File.WriteAllText(SettingsPath, """
            {"ColWidthSize": -1, "ColWidthStatus": 0, "ColWidthDuration": -5, "ColWidthSavePath": 184, "ColWidthChecksum": 112}
            """);
        var model = Open();
        Assert.Equal(MainViewModel.DefaultColWidthSize, model.ColWidthSize);
        Assert.Equal(MainViewModel.DefaultColWidthStatus, model.ColWidthStatus);
        Assert.Equal(MainViewModel.DefaultColWidthDuration, model.ColWidthDuration);
        Assert.Equal(184, model.ColWidthSavePath);
        Assert.Equal(112, model.ColWidthChecksum);
        SaveAndCheck(Widths(model));
    }

    public void Dispose()
    {
        _storage?.SaveSettings();
        _directory.Delete(recursive: true);
    }
}
