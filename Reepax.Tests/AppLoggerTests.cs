using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

public class AppLoggerTests : IDisposable
{
    private readonly string _testLogsDirectory;

    public AppLoggerTests()
    {
        _testLogsDirectory = Path.Combine(Path.GetTempPath(), "ReepaxTest_Logs_" + Guid.NewGuid().ToString("N"));
        AppLogger.LogsDirectory = _testLogsDirectory;
        AppLogger.IsLoggingEnabled = true;
    }

    public void Dispose()
    {
        AppLogger.Flush();
        AppLogger.LogsDirectory = null!;
        AppLogger.IsLoggingEnabled = false;
        try
        {
            if (Directory.Exists(_testLogsDirectory))
            {
                Directory.Delete(_testLogsDirectory, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void AppLogger_CreatesDirectoryAndDailyLogFile()
    {
        Assert.False(Directory.Exists(_testLogsDirectory));

        AppLogger.Info("Test message 1");
        AppLogger.Flush();

        Assert.True(Directory.Exists(_testLogsDirectory));
        var logFile = AppLogger.GetCurrentLogFilePath();
        Assert.True(File.Exists(logFile));
        Assert.Contains(DateTime.Now.ToString("yyyy-MM-dd"), Path.GetFileName(logFile));
    }

    [Fact]
    public void AppLogger_WritesFormattedEntriesWithTimestampAndLevel()
    {
        AppLogger.Info("Information notification");
        AppLogger.Warn("Warning notification");
        AppLogger.Error("Error notification");
        AppLogger.Flush();

        var logFile = AppLogger.GetCurrentLogFilePath();
        var lines = File.ReadAllLines(logFile);

        Assert.Equal(3, lines.Length);

        // Regex format: [yyyy-MM-dd HH:mm:ss] [LEVEL] Message
        var timestampRegex = new Regex(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] \[(INFO|WARN|ERROR)\] (.*)$");

        var match1 = timestampRegex.Match(lines[0]);
        Assert.True(match1.Success);
        Assert.Equal("INFO", match1.Groups[1].Value);
        Assert.Equal("Information notification", match1.Groups[2].Value);

        var match2 = timestampRegex.Match(lines[1]);
        Assert.True(match2.Success);
        Assert.Equal("WARN", match2.Groups[1].Value);
        Assert.Equal("Warning notification", match2.Groups[2].Value);

        var match3 = timestampRegex.Match(lines[2]);
        Assert.True(match3.Success);
        Assert.Equal("ERROR", match3.Groups[1].Value);
        Assert.Equal("Error notification", match3.Groups[2].Value);
    }

    [Fact]
    public void AppLogger_WritesExceptionDetails()
    {
        try
        {
            throw new InvalidOperationException("Test exception message for logger");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Operation failed", ex);
        }
        AppLogger.Flush();

        var logFile = AppLogger.GetCurrentLogFilePath();
        var content = File.ReadAllText(logFile);

        Assert.Contains("[ERROR] Operation failed", content);
        Assert.Contains("System.InvalidOperationException: Test exception message for logger", content);
        Assert.Contains(nameof(AppLoggerTests), content); // Stack trace verification
    }

    [Fact]
    public async Task AppLogger_ConcurrentWriting_ThreadSafeWithoutExceptions()
    {
        const int taskCount = 30;
        const int writesPerTask = 40;
        int totalExpectedLines = taskCount * writesPerTask;

        var tasks = Enumerable.Range(0, taskCount).Select(taskId => Task.Run(() =>
        {
            for (int i = 0; i < writesPerTask; i++)
            {
                if (i % 3 == 0)
                    AppLogger.Info($"Task {taskId} - Log entry {i}");
                else if (i % 3 == 1)
                    AppLogger.Warn($"Task {taskId} - Warning entry {i}");
                else
                    AppLogger.Error($"Task {taskId} - Error entry {i}");
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        AppLogger.Flush();

        var logFile = AppLogger.GetCurrentLogFilePath();
        var writtenLines = File.ReadAllLines(logFile);
        var taskLines = writtenLines.Where(l => l.Contains("Task ")).ToArray();

        Assert.Equal(totalExpectedLines, taskLines.Length);
    }

    [Fact]
    public void AppLogger_WhenDisabled_DoesNotCreateDirectoryOrFile()
    {
        AppLogger.IsLoggingEnabled = false;
        try
        {
            Assert.False(Directory.Exists(_testLogsDirectory));

            AppLogger.Info("This message should not be logged");
            AppLogger.Warn("Nor should this warning");
            AppLogger.Error(DiagnosticPrivacyTests.SensitiveMessage, DiagnosticPrivacyTests.CreateSensitiveException());
            AppLogger.Flush();

            Assert.False(Directory.Exists(_testLogsDirectory));
            Assert.False(File.Exists(AppLogger.GetCurrentLogFilePath()));
        }
        finally
        {
            AppLogger.IsLoggingEnabled = true;
        }
    }

    [Fact]
    public void AppLogger_WhenFileIsLocked_DoesNotBlockCallingThread()
    {
        // Pre-create and lock the daily log file with exclusive access
        Directory.CreateDirectory(_testLogsDirectory);
        var logFile = AppLogger.GetCurrentLogFilePath();
        using (var lockStream = new FileStream(logFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            AppLogger.Info("Non-blocking test entry while file is locked");
            sw.Stop();

            // Calling thread returns immediately without synchronous Thread.Sleep retries
            Assert.True(sw.ElapsedMilliseconds < 50, $"AppLogger.Info took {sw.ElapsedMilliseconds} ms, expected non-blocking < 50 ms.");
        }

        // After releasing the lock, flush the background queue
        AppLogger.Flush();
        Assert.True(File.Exists(logFile));
    }

    [Theory]
    [InlineData("https://files.example.test/TestPathSecret/archive.bin", "TestPathSecret")]
    [InlineData("https://files.example.test/archive.bin?token=TestQuerySecret", "TestQuerySecret")]
    [InlineData("https://files.example.test/archive.bin#TestFragmentSecret", "TestFragmentSecret")]
    [InlineData("https://TestAccount:TestCredentialSecret@files.example.test/archive.bin", "TestAccount|TestCredentialSecret")]
    [InlineData("file:///Z:/Private/TestFileUriSecret/archive.bin", "TestFileUriSecret")]
    [InlineData("File 'Z:\\Private\\TestPathSecret\\part 01.bin' failed: code=5", "TestPathSecret")]
    [InlineData("Open Z:\\Private\\TestUnquotedSecret\\archive.bin", "TestUnquotedSecret")]
    [InlineData("File '\\\\server.example.test\\share\\TestShareSecret\\part 01.bin' failed", "server.example.test|TestShareSecret")]
    [InlineData("Read '/home/example/TestUnixSecret/archive.bin' failed", "TestUnixSecret")]
    [InlineData("{\"url\":\"https:\\/\\/files.example.test\\/TestEscapedSecret\\/archive.bin\"}", "TestEscapedSecret")]
    public void AppLogger_RedactsSensitiveLocationsBeforeWriting(string message, string sensitiveValues)
    {
        AppLogger.Info("Probe failed status=403 " + message);
        AppLogger.Flush();

        string content = File.ReadAllText(AppLogger.GetCurrentLogFilePath());
        Assert.Contains("[INFO] Probe failed status=403", content);
        foreach (string value in sensitiveValues.Split('|'))
            Assert.DoesNotContain(value, content);
    }

    [Fact]
    public void AppLogger_RedactsExceptionMessagesAndStackLocations()
    {
        var outer = DiagnosticPrivacyTests.CreateSensitiveException();
        AppLogger.Error("Transfer failed status=403", outer);
        AppLogger.Flush();

        string content = File.ReadAllText(AppLogger.GetCurrentLogFilePath());
        Assert.Contains("System.InvalidOperationException", content);
        Assert.Contains("System.IO.IOException", content);
        Assert.Contains("Example.Component.Read()", content);
        Assert.Contains(":line 42", content);
        Assert.Contains("code=5", content);
        DiagnosticPrivacyTests.AssertSensitiveDataRemoved(content);
    }

    [Fact]
    public void AppLogger_FallbackFileContainsOnlyRedactedDiagnostics()
    {
        Directory.CreateDirectory(_testLogsDirectory);
        using var locked = new FileStream(AppLogger.GetCurrentLogFilePath(), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        AppLogger.Error(DiagnosticPrivacyTests.SensitiveMessage, DiagnosticPrivacyTests.CreateSensitiveException());
        AppLogger.Flush();

        string fallback = Assert.Single(Directory.GetFiles(_testLogsDirectory, "reepax_fallback_*.log"));
        string content = File.ReadAllText(fallback);
        DiagnosticPrivacyTests.AssertSensitiveDataRemoved(content);
        Assert.Contains("System.InvalidOperationException", content);
        Assert.Contains("System.IO.IOException", content);
        Assert.Contains("Example.Component.Read()", content);
        Assert.Contains(":line 42", content);
    }

    [Fact]
    public void Reports_PreserveEveryAggregateBranchAndNestedCauseWithoutLeakingLocations()
    {
        var error = new AggregateException("Parallel operation failed",
            new InvalidOperationException("First branch", DiagnosticPrivacyTests.CreateSensitiveException()),
            new IOException("Second branch", new ArgumentException("Deep cause")));
        AppLogger.Error("Operation failed", error);
        AppLogger.Flush();
        foreach (string report in new[] { File.ReadAllText(AppLogger.GetCurrentLogFilePath()), CrashLogService.FormatCrashReport("Example", error) })
        {
            Assert.Contains("First branch", report);
            Assert.Contains("Second branch", report);
            Assert.Contains("Deep cause", report);
            Assert.Contains("HResult: 0x", report);
            DiagnosticPrivacyTests.AssertSensitiveDataRemoved(report);
        }
    }

    [Fact]
    public void DiagnosticDates_UseGregorianDatesRegardlessOfUiCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            AppLogger.Info("Invariant date test");
            AppLogger.Flush();
            string date = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains(date, Path.GetFileName(AppLogger.GetCurrentLogFilePath()));
            Assert.Contains("[" + date, File.ReadAllText(AppLogger.GetCurrentLogFilePath()));
            Assert.Contains("[CRASH REPORT] " + date, CrashLogService.FormatCrashReport("Example", new Exception("Example failure")));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void DisablingLogging_CleansUpAfterQueuedWritesAndDoesNotRecreateFiles()
    {
        string? previous = SettingsService.AppDataDirectoryOverride;
        try
        {
            SettingsService.AppDataDirectoryOverride = _testLogsDirectory;
            AppLogger.LogsDirectory = SettingsService.LogsDirectory;
            AppLogger.Info("Before lock");
            AppLogger.Flush();
            Assert.Contains("Before lock", File.ReadAllText(AppLogger.GetCurrentLogFilePath()));
            using (var locked = new FileStream(AppLogger.GetCurrentLogFilePath(), FileMode.Open, FileAccess.Write, FileShare.None))
            {
                for (int i = 0; i < 250; i++) AppLogger.Info("Queued diagnostic entry");
                AppLogger.IsLoggingEnabled = false;
                AppLogger.CleanupDisabledLogs();
                AppLogger.Info("This must not be queued");
            }
            AppLogger.Flush();
            Assert.False(Directory.Exists(SettingsService.LogsDirectory));
        }
        finally { SettingsService.AppDataDirectoryOverride = previous; }
    }
}
