using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.SystemIntegration;

/// <summary>
/// Status of folder creation / validation.
/// </summary>
public enum GameInstallFolderStatus
{
    Created,
    AlreadyExists,
    Failed,
    Cancelled
}

/// <summary>
/// Result of folder creation.
/// </summary>
public record GameInstallFolderResult(GameInstallFolderStatus Status, string? Path, string? ErrorMessage = null,
    bool PathCopied = false)
{
    private bool AlreadyExisted => Status == GameInstallFolderStatus.AlreadyExists;
    private string CopyNotice => PathCopied
        ? Loc.Get("GameInstallFolder_PathCopied")
        : Loc.Get("GameInstallFolder_PathNotCopied");

    internal string StatusMessage => AlreadyExisted
        ? Loc.Format("Status_GameInstallFolderExists", Path!, CopyNotice)
        : Loc.Format("Status_GameInstallFolderCreated", Path!, CopyNotice);

    internal string DialogTitle => AlreadyExisted
        ? Loc.Get("Dialog_GameInstallFolderExistsTitle")
        : Loc.Get("Dialog_GameInstallFolderCreatedTitle");

    internal string DialogMessage => AlreadyExisted
        ? Loc.Format("Dialog_GameInstallFolderExistsMessage", Path!, CopyNotice)
        : Loc.Format("Dialog_GameInstallFolderCreatedMessage", Path!, CopyNotice);
}

/// <summary>
/// Service for manual creation of game installation folders
/// and copying the directory path to the Windows clipboard (e.g. for setup.exe).
/// </summary>
public static class GameInstallFolderService
{
    private static readonly Regex TagBracketsRegex = new(
        @"(?i)(?:\[[^\]]*(?:setup|update|patch|edition|dlc|multi\d*|v\d+|build|\d+bit|x64|x86|win\d*)[^\]]*\]|\([^\)]*(?:setup|update|patch|edition|dlc|multi\d*|v\d+|build|\d+bit|x64|x86|win\d*)[^\)]*\))",
        RegexOptions.Compiled);

    private static readonly Regex TrailingReleaseTagsRegex = new(
        @"(?i)[\s._-]+(?:setup|update|patch|release|edition|installer|standalone)(?:[\s._-]+|$).*$",
        RegexOptions.Compiled);

    private static readonly Regex TrailingVersionRegex = new(
        @"(?i)[\s._-]+(?:v\d+(?:\.\d+)*|build[.\s_-]*\d+)(?:[\s._-]+|$).*$",
        RegexOptions.Compiled);

    private static readonly HashSet<char> InvalidFolderChars = Path.GetInvalidFileNameChars()
        .Concat(Path.GetInvalidPathChars())
        .Concat(new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*' })
        .Distinct()
        .ToHashSet();

    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Determines the installation folder name for the package.
    /// Uses the same name as the in-app package (package.Name),
    /// filtering out unsupported filesystem characters (\ / : * ? " < > |).
    /// </summary>
    public static string GetGameInstallName(DownloadPackage? package)
    {
        if (package == null)
            return "Game";

        var name = package.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            var candidate = package.Items
                .Select(i => i.FileName)
                .FirstOrDefault(f => !string.IsNullOrWhiteSpace(f));

            name = candidate ?? "Game";
        }

        return SanitizeFolderName(name);
    }

    /// <summary>
    /// Cleans a folder name for the Windows filesystem.
    /// Preserves the in-app package name while filtering out
    /// invalid characters.
    /// </summary>
    public static string SanitizeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Game";

        // Replace unsupported characters with spaces
        var chars = name.Select(c => InvalidFolderChars.Contains(c) ? ' ' : c).ToArray();
        var sanitized = new string(chars);

        // Collapse multiple whitespace characters
        sanitized = Regex.Replace(sanitized, @"\s+", " ").Trim();

        // Windows does not allow folder names ending in '.' or ' '
        sanitized = sanitized.TrimEnd('.', ' ');

        // Prevent directory traversal (e.g. "..")
        while (sanitized.Contains(".."))
        {
            sanitized = sanitized.Replace("..", ".");
        }
        sanitized = sanitized.Trim('.', ' ');

        if (string.IsNullOrWhiteSpace(sanitized))
            return "Game";

        var baseName = sanitized.Split('.')[0];
        if (ReservedDosNames.Contains(sanitized) || ReservedDosNames.Contains(baseName))
        {
            sanitized += "_Folder";
        }

        return sanitized;
    }

    /// <summary>
    /// Cleans raw text by stripping release tags, version numbers, and bracket tags.
    /// </summary>
    public static string CleanGameInstallTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var name = UpdateDetector.ExtractGameName(text);
        if (string.IsNullOrWhiteSpace(name))
            name = text;

        // 1. Remove bracket tags like [Update] or (Patch)
        name = TagBracketsRegex.Replace(name, "").Trim();

        // 2. Remove trailing release tags
        name = TrailingReleaseTagsRegex.Replace(name, "").Trim();

        // 3. Remove trailing version indicators like .v2.1 or build 1234
        name = TrailingVersionRegex.Replace(name, "").Trim();

        // 4. Replace dots and underscores with spaces (if any remain)
        name = Regex.Replace(name, @"[_\.]+", " ").Trim();

        // 5. Collapse duplicate whitespace
        name = Regex.Replace(name, @"\s{2,}", " ").Trim(' ', '-', '_', ':');

        return name;
    }

    /// <summary>
    /// Returns the configured base directory (default: C:\Games or UserProfile\Games).
    /// </summary>
    public static string GetEffectiveBaseDirectory()
    {
        var configured = SettingsService.Instance.Settings.GameInstallDirectory;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return Directory.Exists(systemDrive) 
            ? Path.Combine(systemDrive, "Games") 
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games");
    }

    /// <summary>
    /// Creates or validates the target folder for the game and copies the full path to the clipboard.
    /// Accurately detects whether the folder was newly created or already existed.
    /// </summary>
    public static Task<GameInstallFolderResult> CreateOrValidateGameInstallFolderAsync(DownloadPackage package, string? customBaseDir = null)
        => CreateOrValidateGameInstallFolderAsync(package, customBaseDir,
            DownloadPersistenceService.IsTestEnvironment ? null : InstallFolderClipboard.Instance, Task.Delay);

    internal static async Task<GameInstallFolderResult> CreateOrValidateGameInstallFolderAsync(
        DownloadPackage package, string? customBaseDir, IInstallFolderClipboard? clipboard, Func<int, Task> delay)
    {
        if (package == null)
            return new GameInstallFolderResult(GameInstallFolderStatus.Failed, null, "No package specified");

        string targetPath;
        bool alreadyExists;
        try
        {
            var gameName = GetGameInstallName(package);
            var baseDir = !string.IsNullOrWhiteSpace(customBaseDir)
                ? customBaseDir.Trim()
                : GetEffectiveBaseDirectory();

            if (!Directory.Exists(baseDir))
            {
                Directory.CreateDirectory(baseDir);
            }

            targetPath = Path.Combine(baseDir, gameName);
            alreadyExists = Directory.Exists(targetPath);

            if (!alreadyExists)
            {
                Directory.CreateDirectory(targetPath);
            }

            AppLogger.Info($"[GameInstallFolderService] {(alreadyExists ? "Folder already exists" : "Folder newly created")}: '{targetPath}' for package '{package.Name}'");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[GameInstallFolderService] Error creating game installation folder for '{package.Name}'", ex);
            return new GameInstallFolderResult(GameInstallFolderStatus.Failed, null, ex.Message);
        }

        bool copied = clipboard != null && await CopyToClipboardAsync(targetPath, clipboard, delay);
        return new GameInstallFolderResult(
            alreadyExists ? GameInstallFolderStatus.AlreadyExists : GameInstallFolderStatus.Created,
            targetPath, PathCopied: copied);
    }

    /// <summary>
    /// Creates the game installation target folder and copies the full path to clipboard.
    /// </summary>
    public static async Task<string?> CreateAndCopyGameInstallFolderAsync(DownloadPackage package, bool showNotification = true)
    {
        if (package == null)
            return null;

        var result = await CreateOrValidateGameInstallFolderAsync(package);
        if (result.Status is GameInstallFolderStatus.Created or GameInstallFolderStatus.AlreadyExists)
        {
            if (showNotification && !string.IsNullOrWhiteSpace(result.Path))
            {
                SafeInvoke(() =>
                {
                    if (Application.Current?.MainWindow?.DataContext is ViewModels.MainViewModel vm)
                    {
                        vm.StatusSummary = result.StatusMessage;
                    }
                });
            }
            return result.Path;
        }

        return null;
    }

    private static long _copyRequest;

    private static async Task<bool> CopyToClipboardAsync(string text, IInstallFolderClipboard clipboard, Func<int, Task> delay)
    {
        long request = Interlocked.Increment(ref _copyRequest);
        try
        {
            uint sequence = clipboard.Sequence;
            const int maxAttempts = 5;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (request != Volatile.Read(ref _copyRequest) || clipboard.Sequence != sequence)
                    return false;

                if (clipboard.TryOpen())
                {
                    try
                    {
                        // Check again under the clipboard lock, before replacing anything.
                        return request == Volatile.Read(ref _copyRequest) && clipboard.Sequence == sequence &&
                            clipboard.SetText(text);
                    }
                    finally { clipboard.Close(); }
                }

                if (attempt < maxAttempts) await delay(40);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[GameInstallFolderService] Could not set clipboard text", ex);
        }

        return false;
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            var app = Application.Current;
            if (app?.Dispatcher != null && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            {
                if (!app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            else
            {
                action();
            }
        }
        catch { }
    }
}
