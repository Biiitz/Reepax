using System;
using System.Diagnostics;
using System.IO;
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
    public void CleanupLogFiles_RemovesLogsDirectoryAndCrashLog()
    {
        var dummyLogDir = SettingsService.LogsDirectory;
        Directory.CreateDirectory(dummyLogDir);
        File.WriteAllText(Path.Combine(dummyLogDir, "reepax_test.log"), "Test log entry");

        var dummyCrashLog = Path.Combine(SettingsService.AppDataDirectory, "crash.log");
        File.WriteAllText(dummyCrashLog, "Test crash entry");

        Assert.True(Directory.Exists(dummyLogDir));
        Assert.True(File.Exists(dummyCrashLog));

        SettingsService.CleanupLogFiles();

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
