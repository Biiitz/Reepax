using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

[Trait("Category", "Integration")]
public sealed class WindowDownloadFlowTests
{
    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public async Task MainWindow_ShowsTaskbarIconBeforeAndAfterTrayRestore(string language)
        => await RunWindowWorkerAsync(language, "--taskbar-icon-worker", "Taskbar icon passed");

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task MainWindow_AddStartBrowserDownloadAndExtract_PreservesOriginalBytes(string language)
        => await RunWindowWorkerAsync(language, "--window-flow-worker", "Window download flow passed");

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task MainWindow_ColumnMenuSwitchesFromHeaderToGearWithoutMovingOutsideWindow(string language)
        => await RunWindowWorkerAsync(language, "--column-menu-worker", "Column menu placement passed");

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task MainWindow_ClipboardRetriesRejectedLinksAndAppendsOnlyNewLinks(string language)
        => await RunWindowWorkerAsync(language, "--clipboard-window-worker", "Clipboard handoff passed");

    [Theory]
    [InlineData("new", "de")]
    [InlineData("open", "en")]
    [InlineData("append", "de")]
    public async Task MainWindow_DroppedHeadingsGroupFilesUnlessTargetingAPackage(string route, string language)
        => await RunWindowWorkerAsync(language, "--drop-window-worker", "Link drop passed", extraArguments: [route]);

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task MainWindow_RenameAndDeleteFollowActiveKeyboardShortcuts(string language)
        => await RunWindowWorkerAsync(language, "--shortcut-window-worker", "Window shortcuts passed");

    [Theory]
    [InlineData("mouse", "de")]
    [InlineData("keyboard", "en")]
    public async Task ItemContextMenu_ResumesDirectDownloadWithBusyAndFreeSlots(string input, string language)
        => await RunWindowWorkerAsync(language, "--item-menu-window-worker", "Item context menu passed", extraArguments: [input]);

    [Theory]
    [InlineData("color-mouse", "de")]
    [InlineData("color-keyboard", "en")]
    public async Task PackageColor_MenuMarksVisibleSelectionAndClearsWithoutChangingDownloads(string input, string language)
        => await RunWindowWorkerAsync(language, "--item-menu-window-worker", "Package colors passed", extraArguments: [input]);

    [Theory]
    [InlineData("extract-mouse", "de")]
    [InlineData("extract-keyboard", "en")]
    public async Task ItemContextMenu_LabelsAndConfirmsPackageExtraction(string input, string language)
        => await RunWindowWorkerAsync(language, "--item-menu-window-worker", "Item extraction menu passed", extraArguments: [input]);

    [Theory]
    [InlineData("de", false)]
    [InlineData("de", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    public async Task MainWindow_PackageImportReportsEachRejectionAndKeepsValidFiles(string language, bool validFirst)
    {
        var root = Directory.CreateTempSubdirectory("WindowFlow_");
        try
        {
            string[] names = ["conflict.repx", "locked.sdlr", "missing.repx", "disk.repx", "broken.repx", "valid.repx"];
            if (validFirst) Array.Reverse(names);
            await RunWindowWorkerAsync(root.FullName, language, "--package-restart-window-worker",
                "Package import feedback passed", ["imports", .. names.Select(name => Path.Combine(root.FullName, name))]);
        }
        finally { await DeleteWorkerDirectoryAsync(root.FullName); }
    }

    [Theory]
    [InlineData("keep", ".repx")]
    [InlineData("remove", ".sdlr")]
    [InlineData("move", ".repx")]
    public async Task MainWindow_RestartDoesNotReplayPackageOpenedAtStartup(string scenario, string extension)
    {
        var root = Directory.CreateTempSubdirectory("WindowFlow_");
        try
        {
            string source = Path.Combine(root.FullName, "example package" + extension);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new ReepaxPackageDto
            {
                Format = extension[1..], Name = "Example package", AutoResolveHostLinks = false,
                Items = [new() { FileName = "example.bin", OriginalUrl = "https://example.test/example.bin", TotalBytes = 16 }]
            });
            File.WriteAllBytes(source, bytes);
            await RunWindowWorkerAsync(root.FullName, "en", "--package-restart-window-worker", "Package state saved", scenario, source);
            string[] restartArgs = JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(Path.Combine(root.FullName, "restart.json")))!;
            await RunWindowWorkerAsync(root.FullName, "en", "--package-restart-window-worker", "Restarted package state verified", ["verify-" + scenario, ..restartArgs]);
            Assert.Equal(bytes, File.ReadAllBytes(source));
        }
        finally { await DeleteWorkerDirectoryAsync(root.FullName); }
    }

    [Theory]
    [InlineData("parking")]
    [InlineData("main")]
    public async Task MainWindow_FailedShutdownOrCancelledSessionKeepsTrayRestoreAndConfirmedSessionSaves(string target)
        => await RunWindowWorkerAsync("en", "--power-shutdown-window-worker", "Power shutdown flow passed", extraArguments: [target]);

    [Theory]
    [InlineData("window", "en")]
    [InlineData("tray", "de")]
    public async Task ManualExit_ConfirmsAndWaitsForAllPar2Repairs(string target, string language)
        => await RunWindowWorkerAsync(language, "--par2-exit-window-worker", "PAR2 exit flow passed", extraArguments: [target]);

    [Fact]
    public async Task Restart_WaitsForNativePar2AndItsBackupCleanupBeforeLaunch()
        => await RunWindowWorkerAsync("en", "--par2-exit-window-worker", "PAR2 restart passed", extraArguments: ["restart"]);

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task PackageMenu_LoadsLoosePar2WithoutBlockingTheDispatcher(string language)
        => await RunWindowWorkerAsync(language, "--par2-exit-window-worker", "PAR2 menu passed", extraArguments: ["menu"]);

    [Theory]
    [InlineData("par2-main")]
    [InlineData("par2-parking")]
    [InlineData("par2-fallback")]
    public async Task WindowsSessionEnd_StopsNativePar2AndRestoresBackupBeforeExit(string target)
        => await RunWindowWorkerAsync("en", "--power-shutdown-window-worker", "Power shutdown flow passed", extraArguments: [target]);

    [Fact]
    public async Task MainWindow_CancelThenConfirmExitDuringVerification_PreservesPublishedFile()
        => await RunWindowWorkerAsync("de", "--package-restart-window-worker", "Pending verification saved",
            extraArguments: ["verification-exit"]);

    [Fact]
    public async Task MainWindow_RestartLaunchFailurePreservesOwnershipAndSavedDownloadProgress()
    {
        var root = Directory.CreateTempSubdirectory("WindowFlow_");
        try
        {
            await RunWindowWorkerAsync(root.FullName, "en", "--package-restart-window-worker",
                "Restart launch failure recovered", "launch-failure");
        }
        finally { await DeleteWorkerDirectoryAsync(root.FullName); }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task Browser_FilterListButtonUpdatesRealRequestsAndPreservesRulesOnFailure(string language)
        => await RunWindowWorkerAsync(language, "--filter-update-worker",
            Environment.GetEnvironmentVariable("REEPAX_LIVE_FILTER_CHECK") == "1" && language == "en"
                ? "Live HTTPS filter update and unchanged-list detection passed"
                : "Browser filter updates passed");

    private static async Task RunWindowWorkerAsync(string language, string worker, string success, params string[] extraArguments)
    {
        string root = Directory.CreateTempSubdirectory("WindowFlow_").FullName;
        try { await RunWindowWorkerAsync(root, language, worker, success, extraArguments); }
        finally { await DeleteWorkerDirectoryAsync(root); }
    }

    internal static async Task RunWindowWorkerAsync(string root, string language, string worker, string success, params string[] extraArguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string value in new[] { typeof(WindowDownloadFlowTests).Assembly.Location, worker, root, language })
            start.ArgumentList.Add(value);
        foreach (string value in extraArguments)
            start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Window worker did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(100));
            Assert.True(process.ExitCode == 0, await output + await error);
            Assert.Contains(success, await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await Task.WhenAll(output, error);
        }
    }

    internal static async Task DeleteWorkerDirectoryAsync(string root)
    {
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(root));
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(root, recursive: true); break; }
            catch (IOException) when (attempt < 40) { await Task.Delay(100); }
        }
    }
}
