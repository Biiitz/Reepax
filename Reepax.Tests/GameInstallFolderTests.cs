using System;
using System.IO;
using System.Text.Json;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public class GameInstallFolderTests : IDisposable
{
    private readonly string _tempTestDir;
    private readonly string _previousInstallDirectory;

    public GameInstallFolderTests()
    {
        _tempTestDir = Path.Combine(Path.GetTempPath(), "Reepax_GameInstallTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempTestDir);
        _previousInstallDirectory = SettingsService.Instance.Settings.GameInstallDirectory;
        SettingsService.Instance.Settings.GameInstallDirectory = _tempTestDir;
    }

    public void Dispose()
    {
        SettingsService.Instance.Settings.GameInstallDirectory = _previousInstallDirectory;
        try
        {
            if (Directory.Exists(_tempTestDir))
            {
                Directory.Delete(_tempTestDir, recursive: true);
            }
        }
        catch { }
    }

    [Theory]
    [InlineData("Open_Tool_Update_from_v1.0.1_to_v1.0.2.rar", "Open_Tool_Update_from_v1.0.1_to_v1.0.2.rar")]
    [InlineData("Example App - Updates", "Example App - Updates")]
    [InlineData("Example Software 2026", "Example Software 2026")]
    [InlineData("Example.Software.v2.1-Setup", "Example.Software.v2.1-Setup")]
    [InlineData("Example Suite [Deluxe Edition]", "Example Suite [Deluxe Edition]")]
    [InlineData("Example Name: Special Edition / Part 1", "Example Name Special Edition Part 1")]
    [InlineData("Example *Test* <1> | New?", "Example Test 1 New")]
    public void GetGameInstallName_RetainsExactInAppPackageName_AndSanitizesUnsupportedChars(string packageName, string expectedFolderName)
    {
        // Arrange
        var pkg = new DownloadPackage
        {
            Name = packageName
        };

        // Act
        var result = GameInstallFolderService.GetGameInstallName(pkg);

        // Assert
        Assert.Equal(expectedFolderName, result);
    }

    [Fact]
    public async Task CreateAndCopyGameInstallFolder_CreatesDirectoryOnDisk()
    {
        // Arrange
        var pkg = new DownloadPackage
        {
            Name = "Example App"
        };

        // Act
        var createdPath = await GameInstallFolderService.CreateAndCopyGameInstallFolderAsync(pkg, showNotification: false);

        // Assert
        Assert.NotNull(createdPath);
        Assert.True(Directory.Exists(createdPath));
        Assert.Equal(Path.Combine(_tempTestDir, "Example App"), createdPath);
    }

    [Fact]
    public async Task CreateAndCopyGameInstallFolder_ForUpdatePackage_CreatesExactFolderDirectory()
    {
        // Arrange
        var pkg = new DownloadPackage
        {
            Name = "Example App - Updates"
        };

        // Act
        var createdPath = await GameInstallFolderService.CreateAndCopyGameInstallFolderAsync(pkg, showNotification: false);

        // Assert
        Assert.NotNull(createdPath);
        Assert.True(Directory.Exists(createdPath));
        // Must point to the exact package folder name, not stripped!
        Assert.Equal(Path.Combine(_tempTestDir, "Example App - Updates"), createdPath);
    }

    [Fact]
    public void AppSettings_LegacyAutomaticFolderOption_IsIgnoredAndDirectoryIsPreserved()
    {
        var customPath = Path.Combine(_tempTestDir, "CustomApps");
        var legacyJson = JsonSerializer.Serialize(new { CreateGameInstallFolder = true, GameInstallDirectory = customPath });
        var settings = JsonSerializer.Deserialize<AppSettings>(legacyJson);

        Assert.NotNull(settings);
        Assert.Equal(customPath, settings.GameInstallDirectory);
        Assert.DoesNotContain("CreateGameInstallFolder", JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("de", false)]
    [InlineData("de", true)]
    [InlineData("en", false)]
    [InlineData("en", true)]
    public async Task InstallFolderCommand_WithoutClipboard_ReportsFolderAndMissingCopy(string language, bool existing)
    {
        Assert.True(DownloadPersistenceService.IsTestEnvironment);
        var model = new MainViewModel();
        var package = new DownloadPackage { Name = "Example" };
        string target = Path.Combine(_tempTestDir, package.Name);
        if (existing) Directory.CreateDirectory(target);
        string previous = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = language;
            await model.CreateGameInstallFolderForPackageCommand.ExecuteAsync(package);
            Assert.True(Directory.Exists(target));
            Assert.Contains(target, model.StatusSummary);
            Assert.Contains(language == "de" ? "nicht kopiert" : "not copied", model.StatusSummary);
            Assert.Contains(existing ? (language == "de" ? "existiert bereits" : "already exists")
                : (language == "de" ? "erstellt" : "created"), model.StatusSummary);
        }
        finally { LocalizationService.Instance.CurrentLanguage = previous; }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 4)]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    [InlineData(true, 4)]
    [InlineData(true, 5)]
    public async Task InstallFolder_ReportsCopySeparatelyAndPreservesExistingFiles(bool existing, int lockedAttempts)
    {
        var package = new DownloadPackage { Name = "Example: Ü" };
        string target = Path.Combine(_tempTestDir, "Example Ü");
        string file = Path.Combine(target, "existing.bin");
        byte[] bytes = [0, 1, 255, 2];
        if (existing)
        {
            Directory.CreateDirectory(target);
            File.WriteAllBytes(file, bytes);
        }

        var clipboard = new TestClipboard(lockedAttempts);
        var delays = new List<int>();
        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(package, _tempTestDir,
            clipboard, milliseconds => { delays.Add(milliseconds); return Task.CompletedTask; });

        bool copied = lockedAttempts < 5;
        Assert.Equal(existing ? GameInstallFolderStatus.AlreadyExists : GameInstallFolderStatus.Created, result.Status);
        Assert.Equal(target, result.Path);
        Assert.True(Directory.Exists(target));
        if (existing) Assert.Equal(bytes, File.ReadAllBytes(file));
        else Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Null(result.ErrorMessage);
        Assert.Equal(copied, result.PathCopied);
        Assert.Equal(copied ? target : "previous", clipboard.Text);
        Assert.Equal(copied ? 1 : 0, clipboard.Writes);
        Assert.Equal(copied ? 1 : 0, clipboard.Closes);
        Assert.Equal(Math.Min(5, lockedAttempts + 1), clipboard.Attempts);
        Assert.Equal(Enumerable.Repeat(40, Math.Min(4, lockedAttempts)), delays);

        string previous = LocalizationService.Instance.CurrentLanguage;
        try
        {
            foreach (string language in new[] { "de", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = language;
                string state = existing ? (language == "de" ? "existiert bereits" : "already exists")
                    : (language == "de" ? "erstellt" : "created");
                string success = language == "de" ? "in die Zwischenablage kopiert" : "copied to the clipboard";
                string failure = language == "de" ? "nicht kopiert" : "not copied";
                Assert.Contains(state, result.DialogTitle, StringComparison.OrdinalIgnoreCase);
                foreach (string message in new[] { result.StatusMessage, result.DialogMessage })
                {
                    Assert.Contains(state, message);
                    Assert.Contains(target, message);
                    Assert.Contains(copied ? success : failure, message);
                    Assert.DoesNotContain(copied ? failure : success, message);
                }
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = previous; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstallFolder_PendingRetryCannotOverwriteNewClipboardContent(bool changeOnOpen)
    {
        var clipboard = new TestClipboard(1);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(
            new DownloadPackage { Name = "Example" }, _tempTestDir, clipboard, _ => resume.Task);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, clipboard.Attempts);
        if (changeOnOpen) clipboard.OnOpen = clipboard.Replace;
        else clipboard.Replace();
        resume.SetResult();

        var result = await pending;
        Assert.Equal(GameInstallFolderStatus.Created, result.Status);
        Assert.False(result.PathCopied);
        Assert.Equal("new content", clipboard.Text);
        Assert.Equal(0, clipboard.Writes);
        Assert.Equal(changeOnOpen ? 1 : 0, clipboard.Closes);
    }

    [Fact]
    public async Task InstallFolder_OnlyLatestPendingRequestCanWrite()
    {
        var clipboard = new TestClipboard(2);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(
            new DownloadPackage { Name = "First" }, _tempTestDir, clipboard, _ => first.Task);
        var newer = GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(
            new DownloadPackage { Name = "Second" }, _tempTestDir, clipboard, _ => second.Task);
        first.SetResult();
        Assert.False((await older).PathCopied);
        Assert.Equal("previous", clipboard.Text);
        second.SetResult();
        Assert.True((await newer).PathCopied);
        Assert.Equal(Path.Combine(_tempTestDir, "Second"), clipboard.Text);
        Assert.Equal(1, clipboard.Writes);
    }

    [Fact]
    public async Task InstallFolder_WriteErrorReleasesClipboardAndKeepsCreatedFolder()
    {
        var clipboard = new TestClipboard(0) { FailWrite = true };
        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(
            new DownloadPackage { Name = "Example" }, _tempTestDir, clipboard, Task.Delay);
        Assert.Equal(GameInstallFolderStatus.Created, result.Status);
        Assert.True(Directory.Exists(result.Path));
        Assert.False(result.PathCopied);
        Assert.Equal(1, clipboard.Attempts);
        Assert.Equal(1, clipboard.Closes);
    }

    [Fact]
    public async Task InstallFolder_OccupiedTargetPreservesFileAndSkipsClipboard()
    {
        var clipboard = new TestClipboard(0);
        string file = Path.Combine(_tempTestDir, "Example");
        byte[] bytes = [12, 0, 45];
        File.WriteAllBytes(file, bytes);
        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(
            new DownloadPackage { Name = "Example" }, _tempTestDir, clipboard, Task.Delay);
        Assert.Equal(GameInstallFolderStatus.Failed, result.Status);
        Assert.False(result.PathCopied);
        Assert.Null(result.Path);
        Assert.NotEmpty(result.ErrorMessage!);
        Assert.Equal(0, clipboard.Attempts);
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    private sealed class TestClipboard(int lockedAttempts) : IInstallFolderClipboard
    {
        public uint Sequence { get; private set; } = 42;
        public string Text { get; private set; } = "previous";
        public int Attempts { get; private set; }
        public int Writes { get; private set; }
        public int Closes { get; private set; }
        public bool FailWrite { get; init; }
        public Action? OnOpen { get; set; }
        public void Replace() { Text = "new content"; Sequence++; }
        public bool TryOpen()
        {
            if (++Attempts <= lockedAttempts) return false;
            OnOpen?.Invoke();
            return true;
        }
        public bool SetText(string text)
        {
            if (FailWrite) throw new InvalidOperationException("Write failed");
            Writes++;
            Text = text;
            Sequence++;
            return true;
        }
        public void Close() => Closes++;
    }

    [Fact]
    public void QueueManager_NotifyPackageCompletion_DoesNotCreateInstallFolder()
    {
        // Arrange
        SettingsService.Instance.Settings.GameInstallDirectory = _tempTestDir;

        var pkg = new DownloadPackage
        {
            Name = "Example Package",
            SaveDirectory = _tempTestDir,
            Status = DownloadStatus.Completed
        };
        var item = new DownloadItem
        {
            FileName = "example_package.zip",
            Status = DownloadStatus.Completed,
            TotalBytes = 1000,
            DownloadedBytes = 1000
        };
        pkg.Items.Add(item);

        // Act
        Services.Download.QueueManager.Instance.NotifyPackageCompletionIfEligible(pkg);

        // Assert
        var expectedFolder = Path.Combine(_tempTestDir, "Example Package");
        Assert.False(Directory.Exists(expectedFolder));
    }

    [Fact]
    public async Task CreateOrValidateGameInstallFolder_DistinguishesCreatedAndAlreadyExists()
    {
        // Arrange
        var pkg = new DownloadPackage
        {
            Name = "Example Project"
        };

        // Act 1: First call creates folder
        var result1 = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(pkg);

        // Assert 1
        Assert.Equal(GameInstallFolderStatus.Created, result1.Status);
        Assert.NotNull(result1.Path);
        Assert.True(Directory.Exists(result1.Path));

        // Act 2: Second call detects already exists
        var result2 = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(pkg);

        // Assert 2
        Assert.Equal(GameInstallFolderStatus.AlreadyExists, result2.Status);
        Assert.Equal(result1.Path, result2.Path);
    }

    [Fact]
    public async Task CreateOrValidateGameInstallFolder_WithCustomBaseDir_CreatesInCustomDirectory()
    {
        // Arrange
        var customBase = Path.Combine(_tempTestDir, "SelectedFolderAtRuntime");
        var pkg = new DownloadPackage
        {
            Name = "Example Suite"
        };

        // Act
        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(pkg, customBase);

        // Assert
        Assert.Equal(GameInstallFolderStatus.Created, result.Status);
        var expected = Path.Combine(customBase, "Example Suite");
        Assert.Equal(expected, result.Path);
        Assert.True(Directory.Exists(expected));
    }
}
