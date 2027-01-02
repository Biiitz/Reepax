using System;
using System.Diagnostics;
using System.IO;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

/// <summary>
/// Unit and integration tests for CrashLogService verifying crash reporting,
/// disk flushing and application data path resolution,
/// host system isolation, setting enforcement, and nested exception formatting.
/// </summary>
public class CrashLogServiceTests : IDisposable
{
    private readonly string? _originalAppDataOverride;
    private readonly bool _originalFileLogging;
    private readonly bool _originalLoggerState = AppLogger.IsLoggingEnabled;
    private readonly string? _originalTemp = Environment.GetEnvironmentVariable("TEMP");
    private readonly string? _originalTmp = Environment.GetEnvironmentVariable("TMP");
    private readonly string _testTempDir;
    private readonly string _temporary;

    public CrashLogServiceTests()
    {
        _originalAppDataOverride = SettingsService.AppDataDirectoryOverride;
        _originalFileLogging = SettingsService.Instance.Settings.EnableFileLogging;

        _testTempDir = Path.Combine(Path.GetTempPath(), "Reepax_CrashLogTests_" + Guid.NewGuid().ToString("N"));
        _temporary = Directory.CreateDirectory(Path.Combine(_testTempDir, "fallback")).FullName;
        Environment.SetEnvironmentVariable("TEMP", _temporary);
        Environment.SetEnvironmentVariable("TMP", _temporary);
        SettingsService.AppDataDirectoryOverride = _testTempDir;
        SettingsService.Instance.Settings.EnableFileLogging = true;
        AppLogger.IsLoggingEnabled = false;
    }

    public void Dispose()
    {
        AppLogger.Flush();
        AppLogger.IsLoggingEnabled = _originalLoggerState;
        Environment.SetEnvironmentVariable("TEMP", _originalTemp);
        Environment.SetEnvironmentVariable("TMP", _originalTmp);
        SettingsService.AppDataDirectoryOverride = _originalAppDataOverride;
        SettingsService.Instance.Settings.EnableFileLogging = _originalFileLogging;

        try
        {
            if (Directory.Exists(_testTempDir))
            {
                Directory.Delete(_testTempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void FormatCrashReport_IncludesAllDiagnosticInfoAndInnerExceptions()
    {
        var inner = new ArgumentNullException("paramName", "Inner parameter was null");
        var outer = new InvalidOperationException("Outer operation failed", inner);

        var report = CrashLogService.FormatCrashReport("TestDispatcher", outer);

        Assert.Contains("[CRASH REPORT]", report);
        Assert.Contains("Source:       TestDispatcher", report);
        Assert.Contains("InvalidOperationException: Outer operation failed", report);
        Assert.Contains("Inner Exception [1]: System.ArgumentNullException", report);
        Assert.Contains("Inner parameter was null", report);
        Assert.Contains("Runtime:", report);
        Assert.Contains("OS Version:", report);
    }

    [Fact]
    public void LogCrash_WritesOnlyToAppDataAndLogsDirectory()
    {
        var result = CrashLogService.LogCrash("StorageTest", new Exception("Simulated failure"));
        string appDataLog = Path.Combine(SettingsService.AppDataDirectory, "crash.log");
        string logsLog = Path.Combine(SettingsService.LogsDirectory, "crash.log");

        Assert.True(result.Success);
        Assert.True(File.Exists(appDataLog));
        Assert.True(File.Exists(logsLog));
        Assert.Equal(2, result.SavedPaths.Count);
        Assert.Contains(appDataLog, result.SavedPaths);
        Assert.Contains(logsLog, result.SavedPaths);
        Assert.All(result.SavedPaths, path => Assert.StartsWith(_testTempDir, path, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Simulated failure", File.ReadAllText(result.PrimaryLogPath));
        Assert.Contains("StorageTest", File.ReadAllText(result.PrimaryLogPath));
    }

    [Fact]
    public void CrashReport_RedactsLocationsAndNestedExceptionsWhileRetainingDiagnosticDetails()
    {
        var exception = DiagnosticPrivacyTests.CreateSensitiveException();
        string report = CrashLogService.FormatCrashReport("ExampleSource", exception);

        Assert.Contains("App Version:", report);
        Assert.Contains("Runtime:", report);
        Assert.Contains("Source:       ExampleSource", report);
        Assert.Contains("System.InvalidOperationException", report);
        Assert.Contains("System.IO.IOException", report);
        Assert.Contains("Example.Component.Read()", report);
        Assert.Contains(":line 42", report);
        Assert.Contains("code=5", report);
        DiagnosticPrivacyTests.AssertSensitiveDataRemoved(report);
        Assert.DoesNotContain(SettingsService.AppDataDirectory, report);
        Assert.DoesNotContain(AppContext.BaseDirectory, report);

        var result = CrashLogService.LogCrash("ExampleSource", exception);
        Assert.True(result.Success);
        foreach (string path in result.SavedPaths)
        {
            string saved = File.ReadAllText(path);
            DiagnosticPrivacyTests.AssertSensitiveDataRemoved(saved);
            Assert.Contains("System.InvalidOperationException", saved);
            Assert.Contains("System.IO.IOException", saved);
            Assert.DoesNotContain(SettingsService.AppDataDirectory, saved);
            Assert.Contains("Example.Component.Read()", saved);
        }
    }

    [Fact]
    public void TryWriteCrashLog_RedactsDirectContentWithoutChangingItsDestination()
    {
        string path = Path.Combine(_testTempDir, "direct-crash.log");
        Assert.True(CrashLogService.TryWriteCrashLog(path,
            "Source: ExampleSource; https://files.example.test/TestDirectSecret/archive.bin"));
        string content = File.ReadAllText(path);
        Assert.Contains("ExampleSource", content);
        Assert.DoesNotContain("TestDirectSecret", content);
    }

    [Fact]
    public void LogCrash_WhenPrimaryTargetsAreBlocked_WritesOnlyRedactedEmergencyReportAndCleansItOnDisable()
    {
        var model = new MainViewModel(readWindowsAutostart: () => false);
        Assert.True(model.EnableFileLogging);
        BlockPrimaryTargets();
        var result = CrashLogService.LogCrash("ExampleSource", DiagnosticPrivacyTests.CreateSensitiveException());
        Assert.True(result.Success);
        string path = Assert.Single(result.SavedPaths);
        Assert.Equal(Path.Combine(_temporary, "Reepax", "crash.log"), path);
        string text = File.ReadAllText(path);
        DiagnosticPrivacyTests.AssertSensitiveDataRemoved(text);
        Assert.Contains("System.InvalidOperationException", text);
        Assert.Contains("System.IO.IOException", text);
        Assert.Contains("Example.Component.Read()", text);
        Assert.Contains(":line 42", text);

        string neighbor = Path.Combine(_temporary, "Reepax", "crash.log.bak");
        string update = Path.Combine(_temporary, "Reepax", "Update", Guid.NewGuid().ToString("N"), "partial.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(update)!);
        byte[] report = File.ReadAllBytes(path);
        File.WriteAllBytes(neighbor, report);
        File.WriteAllBytes(update, [1, 2, 3]);
        AppLogger.Flush();
        var regular = RestorePrimaryTargetsAndLogCrash();
        Assert.Equal(report, File.ReadAllBytes(path));

        model.EnableFileLogging = false;
        AppLogger.Flush();

        Assert.False(SettingsService.Instance.Settings.EnableFileLogging);
        Assert.False(AppLogger.IsLoggingEnabled);
        Assert.All(regular.SavedPaths, saved => Assert.False(File.Exists(saved)));
        Assert.False(File.Exists(path), "The emergency report survived disabling file logging.");
        Assert.Equal(report, File.ReadAllBytes(neighbor));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(update));
    }

    private void BlockPrimaryTargets()
    {
        Assert.Equal(_temporary, Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
        Assert.StartsWith(_testTempDir, SettingsService.LogsDirectory, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(SettingsService.LogsDirectory, "blocked directory");
        Directory.CreateDirectory(Path.Combine(_testTempDir, "crash.log"));
    }

    private CrashLogResult RestorePrimaryTargetsAndLogCrash()
    {
        File.Delete(SettingsService.LogsDirectory);
        Directory.Delete(Path.Combine(_testTempDir, "crash.log"));
        var regular = CrashLogService.LogCrash("Recovered", new Exception("Regular report"));
        Assert.Equal(2, regular.SavedPaths.Count);
        return regular;
    }

    [Fact]
    public void EmergencyLog_AppendsAndRetriesCleanupOnlyAfterSettingsLoadSuccessfully()
    {
        BlockPrimaryTargets();
        string path = Assert.Single(CrashLogService.LogCrash("First", new Exception("First failure")).SavedPaths);
        byte[] first = File.ReadAllBytes(path);
        Assert.Equal(path, Assert.Single(CrashLogService.LogCrash("Second", new Exception("Second failure")).SavedPaths));
        byte[] both = File.ReadAllBytes(path);
        Assert.Equal(first, both[..first.Length]);
        Assert.Contains("Second failure", File.ReadAllText(path));

        var regular = RestorePrimaryTargetsAndLogCrash();
        var originals = regular.SavedPaths.ToDictionary(p => p, File.ReadAllBytes);
        originals.Add(path, both);
        string settings = Path.Combine(_testTempDir, "settings.json");
        string disabled = SecureAppDataStorage.EncryptString("""{"EnableFileLogging":false}""");
        File.WriteAllText(settings, disabled);
        using (File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.True(new SettingsService(settings).HasSettingsLoadFailed);
        Assert.All(originals, entry => Assert.Equal(entry.Value, File.ReadAllBytes(entry.Key)));
        File.WriteAllText(settings, "invalid settings");
        Assert.True(new SettingsService(settings).HasSettingsLoadFailed);
        Assert.All(originals, entry => Assert.Equal(entry.Value, File.ReadAllBytes(entry.Key)));

        File.WriteAllText(settings, disabled);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(new SettingsService(settings).HasSettingsLoadFailed);
        Assert.All(regular.SavedPaths, saved => Assert.False(File.Exists(saved)));
        Assert.Equal(both, File.ReadAllBytes(path));
        Assert.False(new SettingsService(settings).HasSettingsLoadFailed);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("corrupt")]
    [InlineData("provisional")]
    [InlineData("provisional-disabled")]
    public void SettingsReload_PreservesLogsAndStopsWritingUntilThePreferenceIsKnown(string scenario)
    {
        string settings = Path.Combine(_testTempDir, "settings.json");
        string backup = settings + ".bak";
        string enabled = SecureAppDataStorage.EncryptString("""{"EnableFileLogging":true}""");
        File.WriteAllText(settings, enabled);
        File.WriteAllText(backup, scenario == "provisional-disabled"
            ? SecureAppDataStorage.EncryptString("""{"EnableFileLogging":false}""") : enabled);
        var storage = new SettingsService(settings);
        Assert.True(AppLogger.IsLoggingEnabled);
        var originals = WriteRegularLogs().ToDictionary(p => p, File.ReadAllBytes);

        if (scenario == "corrupt")
        {
            File.WriteAllText(settings, "{");
            File.WriteAllText(backup, "invalid");
            storage.LoadSettings();
        }
        else
        {
            using var primaryLock = File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.None);
            using var backupLock = scenario == "locked"
                ? File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            storage.LoadSettings();
        }
        Assert.Equal(scenario is "locked" or "corrupt", storage.HasSettingsLoadFailed);
        AppLogger.Info("While settings are unavailable");
        AppLogger.Flush();
        AssertUnchanged(originals);
        Assert.False(AppLogger.IsLoggingEnabled);
        Assert.False(storage.Settings.EnableFileLogging);
        var sourceFiles = new[] { settings, backup }.ToDictionary(p => p, File.ReadAllBytes);
        storage.SaveSettings();
        AppLogger.Flush();
        Assert.False(AppLogger.IsLoggingEnabled);
        AssertUnchanged(sourceFiles);
        AssertUnchanged(originals);

        File.WriteAllText(settings, enabled);
        storage.LoadSettings();
        Assert.False(storage.HasSettingsLoadFailed);
        Assert.True(AppLogger.IsLoggingEnabled);
        AssertUnchanged(originals);
        AppLogger.Info("After successful reload");
        AppLogger.Flush();
        Assert.Contains("After successful reload", File.ReadAllText(AppLogger.GetCurrentLogFilePath()));
        ReloadWithLoggingDisabled();
        Assert.All(originals.Keys, path => Assert.False(File.Exists(path), path));
    }

    [Fact]
    public async Task FailedReload_DoesNotReviveCleanupAfterLoggingWasReenabled()
    {
        var model = new MainViewModel(readWindowsAutostart: () => false);
        Assert.True(model.EnableFileLogging);
        var originals = WriteRegularLogs().ToDictionary(p => p, File.ReadAllBytes);
        string settings = Path.Combine(_testTempDir, "settings.json");
        File.WriteAllText(settings, "{");

        using (await PackagePathOperationGate.Instance.EnterAsync())
        {
            model.EnableFileLogging = false;
            Assert.False(AppLogger.IsLoggingEnabled);
            AssertUnchanged(originals);
            model.EnableFileLogging = true;
            Assert.True(AppLogger.IsLoggingEnabled);
            Assert.True(new SettingsService(settings).HasSettingsLoadFailed);
        }
        AppLogger.Flush();
        Assert.False(AppLogger.IsLoggingEnabled);
        AssertUnchanged(originals);
        ReloadWithLoggingDisabled();
        Assert.All(originals.Keys, path => Assert.False(File.Exists(path), path));
    }

    [Fact]
    public void FailedProfileLoad_OtherSettingsCannotResumeLogging()
    {
        string settings = Path.Combine(_testTempDir, "settings.json");
        var originals = WriteRegularLogs().ToDictionary(p => p, File.ReadAllBytes);
        AppLogger.IsLoggingEnabled = false;
        File.WriteAllText(settings, "{");
        Assert.True(new SettingsService(settings).HasSettingsLoadFailed);

        string other = Directory.CreateDirectory(Path.Combine(_testTempDir, "other")).FullName;
        string path = Path.Combine(other, "settings.json");
        File.WriteAllText(path, SecureAppDataStorage.EncryptString("""{"EnableFileLogging":true}"""));
        var foreign = new SettingsService(path);
        Assert.True(foreign.Settings.EnableFileLogging);
        Assert.False(AppLogger.IsLoggingEnabled);
        foreign.SaveSettings();
        AppLogger.Info("Unrelated profile");
        AppLogger.Flush();
        Assert.False(AppLogger.IsLoggingEnabled);
        AssertUnchanged(originals);
    }

    [Fact]
    public void EmergencyLog_OnlyCleansTheOriginalFileForTheCurrentProfile()
    {
        BlockPrimaryTargets();
        string path = Assert.Single(CrashLogService.LogCrash("Example", new Exception("Example failure")).SavedPaths);
        byte[] report = File.ReadAllBytes(path);
        string other = Directory.CreateDirectory(Path.Combine(_testTempDir, "other")).FullName;
        var settings = Path.Combine(other, "settings.json");
        File.WriteAllText(settings, SecureAppDataStorage.EncryptString("""{"EnableFileLogging":false}"""));
        Assert.False(new SettingsService(settings).HasSettingsLoadFailed);
        Assert.Equal(report, File.ReadAllBytes(path));

        SettingsService.AppDataDirectoryOverride = other;
        SettingsService.CleanupLogFiles();
        Assert.Equal(report, File.ReadAllBytes(path));
        SettingsService.AppDataDirectoryOverride = _testTempDir;
        File.Move(path, path + ".original");
        File.WriteAllBytes(path, report);
        SettingsService.CleanupLogFiles();
        Assert.Equal(report, File.ReadAllBytes(path));
        Assert.Equal(report, File.ReadAllBytes(path + ".original"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmergencyLog_LeavesUnmarkedAndMixedFilesUntouched(bool mixed)
    {
        BlockPrimaryTargets();
        string directory = Directory.CreateDirectory(Path.Combine(_temporary, "Reepax")).FullName;
        string path = Path.Combine(directory, "crash.log");
        if (mixed)
            Assert.Equal(path, Assert.Single(CrashLogService.LogCrash("Example", new Exception("Example failure")).SavedPaths));
        File.AppendAllText(path, CrashLogService.FormatCrashReport("Example", new Exception("Unmarked report")));
        byte[] original = File.ReadAllBytes(path);

        SettingsService.CleanupLogFiles();
        Assert.Equal(original, File.ReadAllBytes(path));
        var result = CrashLogService.LogCrash("Another", DiagnosticPrivacyTests.CreateSensitiveException());
        string alternate = Assert.Single(result.SavedPaths);
        Assert.Equal(Path.Combine(directory, "crash.emergency.log"), alternate);
        Assert.Equal(alternate, result.PrimaryLogPath);
        DiagnosticPrivacyTests.AssertSensitiveDataRemoved(File.ReadAllText(alternate));
        Assert.Equal(original, File.ReadAllBytes(path));
        SettingsService.CleanupLogFiles();
        Assert.False(File.Exists(alternate));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmergencyLog_DoesNotWriteOrDeleteThroughLinks(bool junction)
    {
        BlockPrimaryTargets();
        string path = Assert.Single(CrashLogService.LogCrash("Example", new Exception("Example failure")).SavedPaths);
        byte[] original = File.ReadAllBytes(path);
        string target = Path.Combine(_temporary, "target");
        if (junction)
        {
            Directory.Move(Path.GetDirectoryName(path)!, target);
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c mklink /J Reepax target")
            {
                WorkingDirectory = _temporary, UseShellExecute = false, CreateNoWindow = true
            })!;
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
            Assert.True(File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint));
            target = Path.Combine(target, "crash.log");
        }
        else
        {
            Assert.True(RelocationFileAccess.TryCreateHardLink(path, target));
        }

        SettingsService.CleanupLogFiles();
        Assert.Equal(original, File.ReadAllBytes(path));
        var result = CrashLogService.LogCrash("Another", new Exception("Another failure"));
        if (junction)
        {
            Assert.False(result.Success);
            Assert.Empty(result.SavedPaths);
            Assert.Equal(target, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!)));
        }
        else
        {
            Assert.Contains("Another failure", File.ReadAllText(Assert.Single(result.SavedPaths)));
        }
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void LogCrash_DisabledDuringFormatting_DoesNotRecreateEmergencyLog()
    {
        BlockPrimaryTargets();
        var exception = new CallbackException(() =>
        {
            SettingsService.Instance.Settings.EnableFileLogging = false;
            AppLogger.CleanupDisabledLogs();
            AppLogger.Flush();
        });

        var result = CrashLogService.LogCrash("Example", exception);

        Assert.True(result.LoggingDisabled);
        Assert.Empty(result.SavedPaths);
        Assert.False(Directory.Exists(Path.Combine(_temporary, "Reepax")));
    }

    private sealed class CallbackException(Action onFormat) : Exception
    {
        public override string Message
        {
            get { onFormat(); return "Example failure"; }
        }
    }

    [Fact]
    public void LogCrash_WhenLoggingDisabled_DoesNotWriteToDisk()
    {
        try
        {
            SettingsService.Instance.Settings.EnableFileLogging = false;

            var ex = DiagnosticPrivacyTests.CreateSensitiveException();
            var result = CrashLogService.LogCrash("DisabledLoggingTest", ex, forceWrite: false);

            Assert.False(result.Success);
            Assert.True(result.LoggingDisabled);
            Assert.Empty(result.SavedPaths);

            var expectedLog = Path.Combine(SettingsService.AppDataDirectory, "crash.log");
            Assert.False(File.Exists(expectedLog), "Crash log file must not be created on disk when logging is disabled.");
            Assert.Empty(Directory.GetFiles(_testTempDir, "*", SearchOption.AllDirectories));
        }
        finally
        {
            SettingsService.Instance.Settings.EnableFileLogging = true;
        }
    }

    [Fact]
    public void Startup_PreservesLegacyTempPackageAndItsPartialFiles()
    {
        var package = CreateSharedPackage("Temp");
        var files = WritePackageFiles(package);
        ReloadWithLoggingDisabled();
        AssertUnchanged(files);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedLogDirectory_RemovesOnlyOwnedLogsOnStartupOrDisable(bool startup)
    {
        var package = CreateSharedPackage("logs");
        var files = WritePackageFiles(package);
        var model = new MainViewModel(readWindowsAutostart: () => false);
        model.Packages.Add(package);
        try
        {
            var owned = WriteRegularLogs();
            string nested = Directory.CreateDirectory(Path.Combine(package.SaveDirectory, "foreign")).FullName;
            foreach (string name in new[] { "export.json", "reepax_test.log", "reepax_2024-01-02.log",
                "reepax_fallback_2024-01-02.log", "crash.log.bak", Path.Combine(nested, "crash.log") })
            {
                string path = Path.Combine(package.SaveDirectory, name);
                File.WriteAllBytes(path, File.ReadAllBytes(owned[0]));
                files.Add(path, File.ReadAllBytes(path));
            }

            if (startup) ReloadWithLoggingDisabled();
            else
            {
                model.EnableFileLogging = false;
                AppLogger.Flush();
            }
            Assert.All(owned, path => Assert.False(File.Exists(path), path));
            AssertUnchanged(files);
            ReloadWithLoggingDisabled();
            AssertUnchanged(files);
        }
        finally { model.Packages.Remove(package); }
    }

    [Theory]
    [InlineData("live")]
    [InlineData("downloads")]
    [InlineData("backup")]
    [InlineData("history")]
    [InlineData("extracted")]
    public void Cleanup_ProtectsLogPathsClaimedBySavedOrLiveDownloads(string source)
    {
        var package = CreateSharedPackage("logs");
        var logs = WriteRegularLogs();
        var item = Assert.Single(package.Items);
        if (source == "extracted") package.RecordExtractedFiles([ExtractedPackageFile.Capture(logs[0])]);
        else
        {
            item.FileName = Path.GetFileName(logs[0]);
            item.SaveFilePath = logs[0];
        }
        var bytes = File.ReadAllBytes(logs[0]);
        var model = new MainViewModel(readWindowsAutostart: () => false);
        bool saved = source != "live";
        if (saved)
        {
            string path = Path.Combine(_testTempDir, "downloads.json");
            using var storage = new DownloadPersistenceService(path);
            if (source == "history") storage.SaveHistory([package], sync: true);
            else storage.SaveDownloads([package], sync: true);
            if (source == "backup") File.Move(path, path + ".bak");
            var restored = Assert.Single(source == "history" ? storage.LoadHistory() : storage.LoadDownloads());
            if (source == "extracted") Assert.Equal(logs[0], Assert.Single(restored.ExtractedFiles).Path);
            else Assert.Equal(logs[0], Assert.Single(restored.Items).SaveFilePath);
        }
        else model.Packages.Add(package);
        try
        {
            if (saved) ReloadWithLoggingDisabled();
            else
            {
                model.EnableFileLogging = false;
                AppLogger.Flush();
            }
            Assert.Equal(bytes, File.ReadAllBytes(logs[0]));
            Assert.All(logs.Skip(1), path => Assert.False(File.Exists(path), path));
        }
        finally { model.Packages.Remove(package); }
    }

    [Fact]
    public void UnmarkedLogs_AreNeitherExtendedNorDeleted()
    {
        var logs = Directory.CreateDirectory(SettingsService.LogsDirectory).FullName;
        var daily = AppLogger.GetCurrentLogFilePath();
        var files = new Dictionary<string, byte[]>
        {
            [daily] = [],
            [Path.Combine(logs, "reepax_test.log")] = "Test log entry"u8.ToArray(),
            [Path.Combine(logs, "crash.log")] = "Test crash entry"u8.ToArray(),
            [Path.Combine(_testTempDir, "crash.log")] = "Test crash entry"u8.ToArray()
        };
        foreach (var file in files) File.WriteAllBytes(file.Key, file.Value);
        AppLogger.IsLoggingEnabled = true;
        var emergency = Assert.Single(CrashLogService.LogCrash("Example", new Exception("Test failure")).SavedPaths);
        AppLogger.Flush();
        string fallback = Assert.Single(Directory.GetFiles(logs, "reepax_fallback_*.log"));
        Assert.Contains("Test failure", File.ReadAllText(fallback));
        AssertUnchanged(files);
        ReloadWithLoggingDisabled();
        Assert.False(File.Exists(fallback));
        Assert.False(File.Exists(emergency));
        AssertUnchanged(files);
    }

    [Fact]
    public void ReusedLogName_PreservesInPlaceChangesEvenWhenLoggingResumes()
    {
        AppLogger.IsLoggingEnabled = true;
        AppLogger.Info("Initial diagnostic");
        AppLogger.Flush();
        string path = AppLogger.GetCurrentLogFilePath();
        byte[] replacement = File.ReadAllBytes(path);
        replacement[10] ^= 1;
        using (var stream = File.OpenWrite(path)) stream.Write(replacement);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));
        AppLogger.Info("Later diagnostic");
        AppLogger.Flush();
        Assert.Equal(replacement, File.ReadAllBytes(path));
        var fallback = Assert.Single(Directory.GetFiles(SettingsService.LogsDirectory, "reepax_fallback_*.log"));
        Assert.Contains("Later diagnostic", File.ReadAllText(fallback));
        ReloadWithLoggingDisabled();
        Assert.Equal(replacement, File.ReadAllBytes(path));
        Assert.False(File.Exists(fallback));
    }

    [Fact]
    public void Cleanup_UnavailableDownloadsAndLockedLogsAreRetriedOnStartup()
    {
        var logs = WriteRegularLogs();
        var original = logs.ToDictionary(path => path, File.ReadAllBytes);
        var downloads = Path.Combine(_testTempDir, "downloads.json");
        File.WriteAllText(downloads, SecureAppDataStorage.EncryptString("[]"));
        using (File.Open(downloads, FileMode.Open, FileAccess.Read, FileShare.None))
            ReloadWithLoggingDisabled();
        AssertUnchanged(original);
        using (File.Open(logs[0], FileMode.Open, FileAccess.Read, FileShare.None))
            ReloadWithLoggingDisabled();
        Assert.All(logs.Skip(1), path => Assert.False(File.Exists(path), path));
        Assert.Equal(original[logs[0]], File.ReadAllBytes(logs[0]));
        ReloadWithLoggingDisabled();
        Assert.False(File.Exists(logs[0]));
    }

    [Fact]
    public async Task DisableDuringPathChange_UsesTheCommittedDownloadPath()
    {
        var model = new MainViewModel(readWindowsAutostart: () => false);
        var package = CreateSharedPackage("logs");
        model.Packages.Add(package);
        try
        {
            var logs = WriteRegularLogs();
            var original = File.ReadAllBytes(logs[0]);
            using (await PackagePathOperationGate.Instance.EnterAsync())
            {
                model.EnableFileLogging = false;
                var item = Assert.Single(package.Items);
                item.FileName = Path.GetFileName(logs[0]);
                item.SaveFilePath = logs[0];
            }
            AppLogger.Flush();
            Assert.Equal(original, File.ReadAllBytes(logs[0]));
            Assert.All(logs.Skip(1), path => Assert.False(File.Exists(path), path));
        }
        finally { model.Packages.Remove(package); }
    }

    [Fact]
    public void Cleanup_PreservesReplacementsMixedLogsAndUnmarkedCrashFiles()
    {
        var logs = WriteRegularLogs();
        var bytes = File.ReadAllBytes(logs[0]);
        File.Move(logs[0], logs[0] + ".original");
        File.WriteAllBytes(logs[0], bytes);
        File.AppendAllText(logs[1], "unrelated content");
        foreach (var path in logs.Skip(2))
        {
            var time = File.GetLastWriteTimeUtc(path);
            using (var stream = File.OpenWrite(path)) stream.Write("Test crash entry"u8);
            File.SetLastWriteTimeUtc(path, time);
        }
        var files = logs.ToDictionary(p => p, File.ReadAllBytes);
        files.Add(logs[0] + ".original", bytes);
        ReloadWithLoggingDisabled();
        AssertUnchanged(files);
    }

    [Theory]
    [InlineData("Temp")]
    [InlineData("logs")]
    [InlineData("hardlink")]
    public void Cleanup_PreservesDirectoryLinksAndMultiplyLinkedLogs(string kind)
    {
        var logs = WriteRegularLogs();
        string target = Path.Combine(_testTempDir, "target");
        string link;
        if (kind == "hardlink")
        {
            link = logs[0];
            Assert.True(RelocationFileAccess.TryCreateHardLink(link, target));
        }
        else
        {
            link = Path.Combine(_testTempDir, kind);
            if (kind == "logs") Directory.Move(link, target);
            else Directory.CreateDirectory(target);
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J {kind} target")
            {
                WorkingDirectory = _testTempDir, UseShellExecute = false, CreateNoWindow = true
            })!;
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
            target = Path.Combine(target, "crash.log");
            if (kind == "Temp") File.WriteAllBytes(target, [3, 5, 7]);
        }
        var original = File.ReadAllBytes(target);
        ReloadWithLoggingDisabled();
        if (kind == "hardlink") Assert.Equal(original, File.ReadAllBytes(link));
        else Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    private DownloadPackage CreateSharedPackage(string name)
    {
        var directory = PackageImportTargets.ResolveDownloadDirectory(_testTempDir, "");
        var link = new ExtractedLink { Url = "https://example.invalid/probe.bin", RawFileName = "probe.bin" };
        var package = Assert.Single(PackageGrouper.GroupLinksIntoPackages([link], directory, name));
        Assert.Equal(Path.Combine(_testTempDir, name), package.SaveDirectory);
        Assert.True(PackageImportTargets.CanReservePackageDirectory(package.SaveDirectory));
        Directory.CreateDirectory(package.SaveDirectory);
        return package;
    }

    private static Dictionary<string, byte[]> WritePackageFiles(DownloadPackage package)
    {
        var item = Assert.Single(package.Items);
        string path = Path.Combine(package.SaveDirectory, "probe.bin");
        Assert.Equal(path, item.SaveFilePath);
        item.Status = DownloadStatus.Completed;
        File.WriteAllBytes(path, [0, 3, 5, 255]);
        ArchiveCleanupSafetyTests.WriteDownloadSidecars(item);
        return PackageImportTargets.ReservedPaths(path).ToDictionary(p => p, File.ReadAllBytes);
    }

    private static void AssertUnchanged(Dictionary<string, byte[]> files) =>
        Assert.All(files, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));

    private static string[] WriteRegularLogs()
    {
        AppLogger.IsLoggingEnabled = true;
        AppLogger.Info("Daily diagnostic");
        AppLogger.Flush();
        string daily = AppLogger.GetCurrentLogFilePath();
        using (File.Open(daily, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            AppLogger.Info("Fallback diagnostic");
            AppLogger.Flush();
        }
        string fallback = Assert.Single(Directory.GetFiles(SettingsService.LogsDirectory, "reepax_fallback_*.log"));
        Assert.Contains("Fallback diagnostic", File.ReadAllText(fallback));
        var crash = CrashLogService.LogCrash("Example", new Exception("Test failure"));
        AppLogger.Flush();
        Assert.Equal(2, crash.SavedPaths.Count);
        return [daily, fallback, .. crash.SavedPaths];
    }

    private void ReloadWithLoggingDisabled()
    {
        var settings = Path.Combine(_testTempDir, "settings.json");
        File.WriteAllText(settings, SecureAppDataStorage.EncryptString("""{"EnableFileLogging":false}"""));
        bool previous = DownloadPersistenceService.IsTestEnvironment;
        try
        {
            DownloadPersistenceService.IsTestEnvironment = false;
            Assert.False(new SettingsService().HasSettingsLoadFailed);
            Assert.False(AppLogger.IsLoggingEnabled);
        }
        finally { DownloadPersistenceService.IsTestEnvironment = previous; }
    }

    [Fact]
    public void CleanupLogFiles_RemovesLogsDirectoryAndCrashLog()
    {
        var dummyLogDir = SettingsService.LogsDirectory;
        var owned = WriteRegularLogs();
        AppLogger.IsLoggingEnabled = false;
        var dummyCrashLog = Path.Combine(SettingsService.AppDataDirectory, "crash.log");

        Assert.True(Directory.Exists(dummyLogDir));
        Assert.True(File.Exists(dummyCrashLog));
        Assert.All(owned, path => Assert.True(File.Exists(path), path));

        SettingsService.CleanupLogFiles();

        Assert.All(owned, path => Assert.False(File.Exists(path), path));
        Assert.False(Directory.Exists(dummyLogDir), "Logs directory must be removed by CleanupLogFiles().");
        Assert.False(File.Exists(dummyCrashLog), "crash.log must be removed by CleanupLogFiles().");
    }

    [Fact]
    public void LogCrash_WhenDisabled_DoesNotForwardTheReportToAnEnabledLogger()
    {
        bool previousLoggerState = AppLogger.IsLoggingEnabled;
        try
        {
            SettingsService.Instance.Settings.EnableFileLogging = false;
            AppLogger.IsLoggingEnabled = true;
            var result = CrashLogService.LogCrash("ExampleSource", DiagnosticPrivacyTests.CreateSensitiveException());
            AppLogger.Flush();

            Assert.True(result.LoggingDisabled);
            Assert.Empty(result.SavedPaths);
            Assert.Empty(Directory.GetFiles(_testTempDir, "*", SearchOption.AllDirectories));
        }
        finally
        {
            AppLogger.IsLoggingEnabled = previousLoggerState;
            SettingsService.Instance.Settings.EnableFileLogging = true;
        }
    }

    [Fact]
    public void TryWriteCrashLog_CreatesDirectoryAutomaticallyAndAppends()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Reepax_CrashLogTest_" + Guid.NewGuid().ToString("N"));
        var testFile = Path.Combine(tempDir, "subfolder", "crash.log");

        try
        {
            var success1 = CrashLogService.TryWriteCrashLog(testFile, "Entry 1\n");
            Assert.True(success1);
            Assert.True(File.Exists(testFile));

            var success2 = CrashLogService.TryWriteCrashLog(testFile, "Entry 2\n");
            Assert.True(success2);

            var content = File.ReadAllText(testFile);
            Assert.Contains("Entry 1", content);
            Assert.Contains("Entry 2", content);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
