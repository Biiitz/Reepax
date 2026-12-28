using System;
using System.IO;

namespace Reepax.Models;

public class AppSettings
{
    public string DefaultDownloadDirectory { get; set; } = 
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { } profile && !string.IsNullOrWhiteSpace(profile)
            ? Path.Combine(profile, "Downloads")
            : string.Empty;

    public int MaxConcurrentBackgroundDownloads { get; set; } = 2;
    public int ConnectionsPerDownload { get; set; } = 1; // 1-20 parallel connections (chunks) per file
    public int MaxConcurrentDownloads 
    { 
        get => MaxConcurrentBackgroundDownloads; 
        set => MaxConcurrentBackgroundDownloads = value; 
    }
    public bool IsDarkMode { get; set; } = true;
    public string ThemeId { get; set; } = Services.ThemeCatalog.DefaultId;
    public bool EnableForcedDarkMode { get; set; } = true;
    public string AccentColorHex { get; set; } = "#3B82F6";
    public double? AccentColorHue { get; set; } = 217.22;
    public double? AccentColorSaturation { get; set; } = 0.76;
    public double? AccentColorValue { get; set; } = 0.96;
    public Dictionary<string, ThemeAccentSettings> ThemeAccents { get; set; } = new();
    public Dictionary<string, string> QuickColors { get; set; } = new();
    public double DownloadSelectionOpacity { get; set; } = 1;
    public bool ShowPixelProgressBars { get; set; } = false;
    public DownloadOverviewSettings DownloadOverview { get; set; } = new();
    public bool EnableAdBlocker { get; set; } = true;
    internal const int BytesPerMegabyte = 1024 * 1024;
    // As a double, long.MaxValue rounds up to 2^63. Stay one display step below it.
    internal const double MaxSpeedLimitMBps = (double)long.MaxValue / BytesPerMegabyte - 0.01;

    internal static bool TryNormalizeSpeedLimit(double input, out double value)
    {
        value = 0;
        if (!double.IsFinite(input)) return false;
        double rounded = Math.Round(Math.Max(0, input), 2);
        if (rounded > MaxSpeedLimitMBps) return false;
        value = rounded;
        return true;
    }

    public double SpeedLimitMBps
    {
        get;
        set
        {
            if (TryNormalizeSpeedLimit(value, out var normalized)) field = normalized;
        }
    }
    public long SpeedLimitBytesPerSecond { get; set; } = 0; // 0 = unlimited
    public bool AutoStartDownloads { get; set; } = false;
    public bool EnableAutoHostResolver { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = false;
    public PackageDoubleClickAction PackageDoubleClickAction { get; set; } = PackageDoubleClickAction.None;
    public bool StartWithWindows { get; set; } = false;
    public bool EnableCompletionNotifications { get; set; } = false;

    public const int MaxSoundVolume = 150;
    public bool EnableClickSound { get; set; }
    public int ClickSoundVolume { get; set; } = 35;
    public bool EnableToggleSound { get; set; }
    public int ToggleSoundVolume { get; set; } = 35;
    public bool EnableUntoggleSound { get; set; }
    public int UntoggleSoundVolume { get; set; } = 35;

    public bool EnableCompletionSound { get; set; } = false;
    public CompletionSoundTrigger CompletionSoundTrigger { get; set; } = CompletionSoundTrigger.EntirePackage;
    public string SelectedCompletionSound { get; set; } = Services.Audio.SoundCatalog.Completion.DefaultSound;

    private int _completionSoundVolume = 80;
    public int CompletionSoundVolume
    {
        get => _completionSoundVolume;
        set
        {
            _completionSoundVolume = value;
            _hasExplicitCompletionVolume = true;
        }
    }

    public bool EnableErrorSound { get; set; } = false;
    public string SelectedErrorSound { get; set; } = Services.Audio.SoundCatalog.Failure.DefaultSound;

    private int _errorSoundVolume = 80;
    public int ErrorSoundVolume
    {
        get => _errorSoundVolume;
        set
        {
            _errorSoundVolume = value;
            _hasExplicitErrorVolume = true;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    private bool _hasExplicitCompletionVolume;

    [System.Text.Json.Serialization.JsonIgnore]
    private bool _hasExplicitErrorVolume;

    [System.Text.Json.Serialization.JsonPropertyName("SoundVolume")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacySoundVolume
    {
        get => null;
        set
        {
            if (value.HasValue)
            {
                if (!_hasExplicitCompletionVolume)
                    _completionSoundVolume = value.Value;
                if (!_hasExplicitErrorVolume)
                    _errorSoundVolume = value.Value;
            }
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public int SoundVolume
    {
        get => CompletionSoundVolume;
        set
        {
            CompletionSoundVolume = value;
            ErrorSoundVolume = value;
        }
    }
    public bool AutoCollapseCompletedPackages { get; set; } = true;
    public bool EnableFileLogging { get; set; } = false;
    public bool EnableClipboardMonitor { get; set; } = false;
    public PostDownloadAction PostDownloadAction { get; set; } = PostDownloadAction.None;
    public DownloadStatusFilter SelectedStatusFilter { get; set; } = DownloadStatusFilter.All;
    public string Language { get; set; } = "en"; // "en" (default) or "de"
    public Dictionary<string, string> CustomShortcuts { get; set; } = new();

    // Core Engine Security & Origin Descriptor
    [System.Text.Json.Serialization.JsonPropertyName("securityDescriptor")]
    public string SecurityDescriptor { get; set; } = "made by Biiitz";

    // Archive Extractor & Integrity Settings
    public bool AutoExtractArchives { get; set; } = false;
    public bool DeleteArchiveAfterExtraction { get; set; } = false;
    public bool MoveArchiveToRecycleBin { get; set; } = false; // true = send to recycle bin, false = permanent delete
    public bool? LowResourceExtraction { get; set; } = false; // Always false by default; enabled only when manually toggled
    public bool EnableChecksumVerification { get; set; } = true;
    public int MaxAutoRetryOnCorruption { get; set; } = 3;
    public bool AutoPar2Repair { get; set; } = true;
    public bool DeletePar2AfterExtraction { get; set; } = true;
    public List<string> ExtractionPasswords { get; set; } = new();
    public List<ArchivePasswordEntry> ArchivePasswordStatistics { get; set; } = new();
    public bool IsArchivePasswordsExpanded { get; set; } = false;

    public static List<string> SanitizeExtractionPasswords(IEnumerable<string>? passwords)
    {
        if (passwords == null)
        {
            return new List<string>();
        }

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pwd in passwords)
        {
            if (string.IsNullOrEmpty(pwd))
                continue;

            if (seen.Add(pwd))
            {
                list.Add(pwd);
            }
        }

        return list;
    }

    // Game Installation Directory Settings
    public string GameInstallDirectory { get; set; } = GetDefaultGameInstallDirectory();

    private static string GetDefaultGameInstallDirectory()
    {
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return Directory.Exists(systemDrive) 
            ? Path.Combine(systemDrive, "Games") 
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games");
    }

    // Window Geometry & State
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 780;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool IsWindowMaximized { get; set; } = false;
    public double AddLinksWindowWidth { get; set; } = 780;
    public double AddLinksWindowHeight { get; set; } = 520;
    public double? AddLinksWindowLeft { get; set; }
    public double? AddLinksWindowTop { get; set; }
    public bool IsAddLinksWindowMaximized { get; set; } = false;
    public double UpdateDialogWidth { get; set; } = 600;
    public double UpdateDialogHeight { get; set; } = 450;
    public double? UpdateDialogLeft { get; set; }
    public double? UpdateDialogTop { get; set; }
    public bool IsUpdateDialogMaximized { get; set; } = false;

    // TreeListView Column Widths
    public double ColWidthName { get; set; } = 220;
    public double ColWidthHoster { get; set; } = 75;
    public double ColWidthSavePath { get; set; } = 140;
    public double ColWidthSize { get; set; } = 75;
    public double ColWidthProgress { get; set; } = 110;
    public double ColWidthSpeed { get; set; } = 80;
    public double ColWidthEta { get; set; } = 65;
    public double ColWidthStatus { get; set; } = 170;
    public double ColWidthDuration { get; set; } = 75;
    public double ColWidthAddedDate { get; set; } = 95;
    public double ColWidthCompletedDate { get; set; } = 95;
    public double ColWidthChecksum { get; set; } = 90;
    public double ColWidthActions { get; set; } = 95;

    [System.Text.Json.Serialization.JsonPropertyName("_engineSignature")]
    public string EngineSignature { get; set; } = "made by Biiitz";

    // TreeListView Column Visibility
    public bool ShowColName { get; set; } = true;
    public bool ShowColHoster { get; set; } = true;
    public bool ShowColSavePath { get; set; } = false;
    public bool ShowColSize { get; set; } = true;
    public bool ShowColProgress { get; set; } = true;
    public bool ShowColSpeed { get; set; } = true;
    public bool ShowColEta { get; set; } = true;
    public bool ShowColStatus { get; set; } = true;
    public bool ShowColDuration { get; set; } = false;
    public bool ShowColAddedDate { get; set; } = false;
    public bool ShowColCompletedDate { get; set; } = false;
    public bool ShowColChecksum { get; set; } = false;
    public bool ShowColActions { get; set; } = true;

    // TreeListView Column Order
    public static readonly string[] DefaultColumnOrder = new[]
    {
        "Name",
        "Hoster",
        "SavePath",
        "Size",
        "Progress",
        "Speed",
        "Eta",
        "Status",
        "Duration",
        "AddedDate",
        "CompletedDate",
        "Checksum",
        "Actions"
    };

    public List<string> ColumnOrder { get; set; } = new(DefaultColumnOrder);

    public static List<string> SanitizeColumnOrder(IEnumerable<string>? order)
    {
        var list = new List<string>();
        if (order != null)
        {
            foreach (var col in order)
            {
                if (DefaultColumnOrder.Contains(col, StringComparer.OrdinalIgnoreCase) &&
                    !list.Contains(col, StringComparer.OrdinalIgnoreCase))
                {
                    // Use canonical casing from DefaultColumnOrder
                    string canonical = DefaultColumnOrder.First(c => string.Equals(c, col, StringComparison.OrdinalIgnoreCase));
                    list.Add(canonical);
                }
            }
        }
        foreach (var def in DefaultColumnOrder)
        {
            if (!list.Contains(def, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(def);
            }
        }
        return list;
    }

    public static string[] ValidCompletionSounds => Services.Audio.SoundCatalog.Completion.Sounds.Select(sound => sound.Value).ToArray();
    public static string[] ValidErrorSounds => Services.Audio.SoundCatalog.Failure.Sounds.Select(sound => sound.Value).ToArray();

    public static void SanitizeSoundSettings(AppSettings? settings)
    {
        if (settings == null) return;
        settings.SelectedCompletionSound = Services.Audio.SoundCatalog.Completion.SanitizeSelection(settings.SelectedCompletionSound);
        settings.SelectedErrorSound = Services.Audio.SoundCatalog.Failure.SanitizeSelection(settings.SelectedErrorSound);

        // Volume clamping
        settings.ClickSoundVolume = Math.Clamp(settings.ClickSoundVolume, 0, MaxSoundVolume);
        settings.ToggleSoundVolume = Math.Clamp(settings.ToggleSoundVolume, 0, MaxSoundVolume);
        settings.UntoggleSoundVolume = Math.Clamp(settings.UntoggleSoundVolume, 0, MaxSoundVolume);
        settings.CompletionSoundVolume = Math.Clamp(settings.CompletionSoundVolume, 0, MaxSoundVolume);
        settings.ErrorSoundVolume = Math.Clamp(settings.ErrorSoundVolume, 0, MaxSoundVolume);
    }
}

public enum PostDownloadAction
{
    None = 0,
    Shutdown = 1,
    Sleep = 2,
    ExitApp = 3
}

public enum CompletionSoundTrigger
{
    EntirePackage = 0,
    IndividualFiles = 1
}
