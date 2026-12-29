using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Reepax.Services.Download;

namespace Reepax.Services.Storage;

/// <summary>
/// Result containing details of a crash logging operation.
/// </summary>
public class CrashLogResult
{
    public bool Success { get; set; }
    public string PrimaryLogPath { get; set; } = string.Empty;
    public List<string> SavedPaths { get; set; } = new();
    public string? ErrorMessage { get; set; }
    public bool LoggingDisabled { get; set; }
}

/// <summary>
/// Resilient service for recording fatal and unhandled exceptions to disk across multiple locations
/// in the application data directories with immediate disk flushing.
/// </summary>
public static class CrashLogService
{
    private static readonly object _fileLock = new();

    /// <summary>
    /// Gets whether file logging and error reporting are currently enabled in application settings.
    /// </summary>
    public static bool IsLoggingEnabled
    {
        get
        {
            try
            {
                return SettingsService.Instance.Settings.EnableFileLogging;
            }
            catch
            {
                return AppLogger.IsLoggingEnabled;
            }
        }
    }

    /// <summary>
    /// Formats and records crash details to all designated crash log locations if logging is enabled.
    /// </summary>
    public static CrashLogResult LogCrash(string source, Exception ex, bool forceWrite = false)
    {
        static CrashLogResult Disabled() => new()
        {
            LoggingDisabled = true,
            ErrorMessage = "Logging is disabled in application settings."
        };

        if (!forceWrite && !IsLoggingEnabled) return Disabled();
        var reportText = FormatCrashReport(source, ex);
        var successfulPaths = new List<string>();

        lock (_fileLock)
        {
            // Formatting can outlast the user's decision to turn off logging.
            if (!forceWrite && !IsLoggingEnabled) return Disabled();
            foreach (var path in ResolveTargetPaths())
            {
                if (TryWriteCrashLog(path, reportText)) successfulPaths.Add(path);
            }

            if (successfulPaths.Count == 0)
            {
                foreach (string path in ResolveEmergencyLogPaths())
                {
                    if (!TryWriteEmergencyLog(path, reportText)) continue;
                    successfulPaths.Add(path);
                    break;
                }
            }
        }

        var result = new CrashLogResult();
        result.SavedPaths = successfulPaths;
        result.Success = successfulPaths.Count > 0;
        result.PrimaryLogPath = successfulPaths.Count > 0
            ? successfulPaths[0]
            : Path.Combine(SettingsService.AppDataDirectory, "crash.log");

        if (!result.Success)
        {
            result.ErrorMessage = "Failed to write crash log to all candidate paths.";
        }

        // Also record to rotating daily log via AppLogger if available
        try
        {
            AppLogger.Log($"[CRASH] [{source}] {ex.Message}", "CRITICAL", ex);
        }
        catch
        {
            // Logging must never crash the crash handler
        }

        return result;
    }

    internal static string[] ResolveEmergencyLogPaths()
    {
        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "Reepax");
            // An unmarked legacy file must not block new reports or be adopted as our own.
            return [Path.Combine(directory, "crash.log"), Path.Combine(directory, "crash.emergency.log")];
        }
        catch { return []; }
    }

    private static ReadOnlySpan<byte> EmergencyFooter => "\r\n[End Reepax emergency log]\r\n"u8;

    private static bool CheckOrMarkEmergencyLog(FileStream stream, string appDataDirectory, bool creating)
    {
        var file = RejectedDownloadFiles.ReadIdentity(stream.SafeFileHandle, requireSingleLink: true);
        if (file == null) return false;
        // Bind the marker to this profile and file without recording the profile path.
        string owner = FormattableString.Invariant($"{appDataDirectory.ToUpperInvariant()}|{file.Volume}|{file.Index}|{file.Created}");
        string tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
        byte[] expected = Encoding.UTF8.GetBytes($"[Reepax emergency log v1 {tag}]\r\n");
        if (creating)
        {
            stream.Write(expected);
            return true;
        }

        if (stream.Length <= expected.Length + EmergencyFooter.Length) return false;
        Span<byte> header = stackalloc byte[expected.Length];
        stream.ReadExactly(header);
        if (!header.SequenceEqual(expected)) return false;
        Span<byte> footer = stackalloc byte[EmergencyFooter.Length];
        stream.Seek(-footer.Length, SeekOrigin.End);
        stream.ReadExactly(footer);
        return footer.SequenceEqual(EmergencyFooter);
    }

    private static bool HasLinkedDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent && HasLinkedDirectory(parent)) return true;
        try { return (File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0; }
        catch (DirectoryNotFoundException) { return false; }
        catch (FileNotFoundException) { return false; }
    }

    private static bool TryWriteEmergencyLog(string path, string report)
    {
        try
        {
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if (HasLinkedDirectory(directory)) return false;
            directory.Create();
            bool existing = File.Exists(path);
            using var stream = existing
                ? RelocationFileAccess.OpenForUpdate(path)
                : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            if (!CheckOrMarkEmergencyLog(stream, SettingsService.AppDataDirectory, creating: !existing)) return false;
            stream.Write(Encoding.UTF8.GetBytes(report));
            stream.Write(EmergencyFooter);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch { return false; }
    }

    internal static void CleanupEmergencyLogs(string[] paths, string appDataDirectory)
    {
        lock (_fileLock)
        {
            foreach (string path in paths)
            {
                try
                {
                    if (HasLinkedDirectory(new DirectoryInfo(Path.GetDirectoryName(path)!)) || !File.Exists(path)) continue;
                    // Delete the verified file by handle, never a later replacement at the same path.
                    using var file = RelocationFileAccess.OpenSource(path);
                    if (file.CanDelete && CheckOrMarkEmergencyLog(file.Stream, appDataDirectory, creating: false))
                        file.TryDelete();
                }
                catch { } // A locked report can be retried on the next startup.
            }
        }
    }

    /// <summary>
    /// Resolves crash log paths within the current application data directories.
    /// </summary>
    public static List<string> ResolveTargetPaths()
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                paths.Add(path);
            }
        }

        // Use the configured log directory first.
        try
        {
            var logsDir = SettingsService.LogsDirectory;
            if (!string.IsNullOrEmpty(logsDir))
            {
                AddIfValid(Path.Combine(logsDir, "crash.log"));
            }
        }
        catch { }

        // Retain a second copy in the application data directory.
        try
        {
            var appDataDir = SettingsService.AppDataDirectory;
            if (!string.IsNullOrEmpty(appDataDir))
            {
                AddIfValid(Path.Combine(appDataDir, "crash.log"));
            }
        }
        catch { }

        return paths;
    }

    /// <summary>
    /// Writes content to the specified file path atomically with explicit disk flushing.
    /// </summary>
    public static bool TryWriteCrashLog(string filePath, string content)
    {
        try
        {
            content = DiagnosticPrivacy.Sanitize(content);
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (_fileLock)
            {
                using var fileStream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(fileStream, Encoding.UTF8);
                writer.Write(content);
                writer.Flush();
                fileStream.Flush(flushToDisk: true);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Generates a standardized, detailed crash report string.
    /// </summary>
    public static string FormatCrashReport(string source, Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine("================================================================================");
        sb.AppendLine("[CRASH REPORT] " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.AppendLine($"Source:       {source}");
        sb.AppendLine($"App Version:  {GetAppVersion()}");
        sb.AppendLine($"OS Version:   {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})");
        sb.AppendLine($"Runtime:      .NET {Environment.Version}");
        sb.AppendLine($"Base Dir:     {AppDomain.CurrentDomain.BaseDirectory}");
        sb.AppendLine($"AppData Dir:  {SettingsService.AppDataDirectory}");
        sb.AppendLine("--------------------------------------------------------------------------------");
        DiagnosticExceptionFormatter.Append(sb, ex);

        sb.AppendLine("================================================================================");
        sb.AppendLine();
        return DiagnosticPrivacy.Sanitize(sb.ToString());
    }

    private static string GetAppVersion()
    {
        try
        {
            return Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
                   ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                   ?? "1.0.0";
        }
        catch
        {
            return "1.0.0";
        }
    }
}
