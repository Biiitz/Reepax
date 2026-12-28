using System;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Windows.Input;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Audio;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Shortcuts;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public class MainViewModelUiAndSettingsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RestoredPackageName_RefinesAutomaticNamesAndPreservesCustomOrExtractedPackages(bool custom, bool extracted)
    {
        var vm = new MainViewModel();
        var previous = vm.Packages.ToArray();
        vm.Packages.Clear();
        QueueManager.Instance.StopQueue();
        var root = Path.Combine(Path.GetTempPath(), "RestoredNaming_" + Guid.NewGuid().ToString("N"));
        const string component = "pkg-selective-videos-hd";
        var package = new DownloadPackage { Name = component, SaveDirectory = Path.Combine(root, component), IsCustomName = custom,
            IsExtracted = extracted, AutoPar2Repair = false };
        for (int index = 0; index < 8; index++)
        {
            var name = index < 6 ? $"{component}.part{index + 1:00}.rar" : $"Sample.Collection.part{index - 5:00}.rar";
            package.Items.Add(new DownloadItem { FileName = name, OriginalUrl = "https://example.invalid/" + name,
                SaveFilePath = Path.Combine(package.SaveDirectory, name), IsMetadataResolved = true, Status = DownloadStatus.Paused });
        }
        vm.Packages.Add(package);
        try
        {
            _ = new MainViewModel();
            var expected = custom || extracted ? component : "Sample Collection";
            Assert.Equal(expected, package.Name);
            Assert.Equal(Path.Combine(root, expected), package.SaveDirectory);
            Assert.All(package.Items, item => Assert.Equal(Path.Combine(package.SaveDirectory, item.FileName), item.SaveFilePath));
            Assert.Equal(8, package.Items.Count);
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            vm.Packages.Clear();
            foreach (var entry in previous) vm.Packages.Add(entry);
        }
    }

    // =========================================================================
    // 1. ConnectionsPerDownload Stepper & Slider Tests
    // =========================================================================

    [Fact]
    public void ConnectionsPerDownload_IncrementAndDecrement_RespectsBoundaries()
    {
        var vm = new MainViewModel();

        // Set to middle value
        vm.ConnectionsPerDownload = 5;
        Assert.Equal(5, vm.ConnectionsPerDownload);
        Assert.Equal("5", vm.ConnectionsPerDownloadText);

        // Increment
        vm.IncrementConnections();
        Assert.Equal(6, vm.ConnectionsPerDownload);
        Assert.Equal("6", vm.ConnectionsPerDownloadText);

        // Decrement
        vm.DecrementConnections();
        Assert.Equal(5, vm.ConnectionsPerDownload);
        Assert.Equal("5", vm.ConnectionsPerDownloadText);

        // Test upper boundary (max 20)
        vm.ConnectionsPerDownload = 20;
        vm.IncrementConnections();
        Assert.Equal(20, vm.ConnectionsPerDownload);
        Assert.Equal("20", vm.ConnectionsPerDownloadText);

        // Test lower boundary (min 1)
        vm.ConnectionsPerDownload = 1;
        vm.DecrementConnections();
        Assert.Equal(1, vm.ConnectionsPerDownload);
        Assert.Equal("1", vm.ConnectionsPerDownloadText);
    }

    [Theory]
    [InlineData("10", 10)]
    [InlineData("1", 1)]
    [InlineData("20", 20)]
    [InlineData("0", 1)]     // snaps up to min 1
    [InlineData("-5", 1)]    // snaps up to min 1
    [InlineData("25", 20)]   // snaps down to max 20
    [InlineData("999", 20)]  // snaps down to max 20
    public void ConnectionsPerDownloadText_TwoWayInput_ClampsAndSnapsCorrectly(string input, int expectedValue)
    {
        var vm = new MainViewModel();
        vm.ConnectionsPerDownloadText = input;

        Assert.Equal(expectedValue, vm.ConnectionsPerDownload);
        Assert.Equal(expectedValue.ToString(), vm.ConnectionsPerDownloadText);
    }

    // =========================================================================
    // 2. MaxConcurrentDownloads Stepper & Slider Tests
    // =========================================================================

    [Fact]
    public void MaxConcurrentDownloads_IncrementAndDecrement_RespectsBoundaries()
    {
        using var limit = new DownloadLimitTestScope();
        var vm = new MainViewModel();

        vm.MaxConcurrentDownloads = 3;
        Assert.Equal(3, vm.MaxConcurrentDownloads);
        Assert.Equal("3", vm.MaxConcurrentDownloadsText);

        vm.IncrementMaxDownloads();
        Assert.Equal(4, vm.MaxConcurrentDownloads);
        Assert.Equal("4", vm.MaxConcurrentDownloadsText);

        vm.DecrementMaxDownloads();
        Assert.Equal(3, vm.MaxConcurrentDownloads);
        Assert.Equal("3", vm.MaxConcurrentDownloadsText);

        // Upper limit is 10
        vm.MaxConcurrentDownloads = 10;
        vm.IncrementMaxDownloads();
        Assert.Equal(10, vm.MaxConcurrentDownloads);
        Assert.Equal("10", vm.MaxConcurrentDownloadsText);

        // Lower limit is 1
        vm.MaxConcurrentDownloads = 1;
        vm.DecrementMaxDownloads();
        Assert.Equal(1, vm.MaxConcurrentDownloads);
        Assert.Equal("1", vm.MaxConcurrentDownloadsText);
    }

    [Theory]
    [InlineData("5", 5)]
    [InlineData("1", 1)]
    [InlineData("10", 10)]
    [InlineData("0", 1)]     // snaps up to min 1
    [InlineData("-2", 1)]    // snaps up to min 1
    [InlineData("15", 10)]   // snaps down to max 10
    [InlineData("100", 10)]  // snaps down to max 10
    public void MaxConcurrentDownloadsText_TwoWayInput_ClampsAndSnapsCorrectly(string input, int expectedValue)
    {
        using var limit = new DownloadLimitTestScope();
        var vm = new MainViewModel();
        vm.MaxConcurrentDownloadsText = input;

        Assert.Equal(expectedValue, vm.MaxConcurrentDownloads);
        Assert.Equal(expectedValue.ToString(), vm.MaxConcurrentDownloadsText);
    }

    // =========================================================================
    // 3. SpeedLimitMBps Stepper & Number Parsing Tests
    // =========================================================================

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("15", 15.0)]
    [InlineData("12.5", 12.5)]
    [InlineData("12,5", 12.5)]   // comma locale support
    [InlineData("  50  ", 50.0)]
    [InlineData("-5", 0.0)]      // negative clamped to 0
    [InlineData("", 0.0)]
    public void TryParseSpeedLimit_SupportsCommasDotsAndWhitespace(string input, double expected)
    {
        bool success = MainViewModel.TryParseSpeedLimit(input, out double parsed);
        Assert.True(success);
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    [InlineData("1e309")]
    [InlineData("1e100")]
    [InlineData("8796093022208")]
    [InlineData("8796093022207.999")]
    public void TryParseSpeedLimit_RejectsUnrepresentableRates(string input)
    {
        Assert.False(MainViewModel.TryParseSpeedLimit(input, out var value));
        Assert.Equal(0, value);
    }

    [Fact]
    public void SpeedLimit_InvalidInputPreservesRateAndStepperUsesLastValidValue()
    {
        var settings = SettingsService.Instance.Settings;
        var engine = DownloadEngine.Instance;
        var saved = (settings.SpeedLimitMBps, settings.SpeedLimitBytesPerSecond);
        long previousLimit = engine.CurrentSpeedLimit;
        try
        {
            var vm = new MainViewModel { SpeedLimitMBps = 1.5 };
            string validText = vm.SpeedLimitText;

            vm.SpeedLimitText = "1..5";
            Assert.True(vm.HasSpeedLimitError);
            Assert.Equal(1.5, settings.SpeedLimitMBps);
            Assert.Equal(3L * AppSettings.BytesPerMegabyte / 2, engine.CurrentSpeedLimit);

            vm.RestoreInvalidSpeedLimit();
            Assert.Equal(validText, vm.SpeedLimitText);
            Assert.False(vm.HasSpeedLimitError);

            vm.IncrementSpeedLimitCommand.Execute(null);
            Assert.Equal(2.0, vm.SpeedLimitMBps);
            Assert.Equal(2L * AppSettings.BytesPerMegabyte, settings.SpeedLimitBytesPerSecond);
            Assert.Equal(settings.SpeedLimitBytesPerSecond, engine.CurrentSpeedLimit);
        }
        finally
        {
            (settings.SpeedLimitMBps, settings.SpeedLimitBytesPerSecond) = saved;
            engine.SetSpeedLimit(previousLimit);
        }
    }

    [Fact]
    public void SpeedLimitStepper_IncrementAndDecrement_StepsAccurately()
    {
        var vm = new MainViewModel();
        vm.SpeedLimitMBps = 0;
        Assert.Equal("0", vm.SpeedLimitText);

        vm.IncrementSpeedLimit();
        Assert.Equal(1.0, vm.SpeedLimitMBps);

        vm.IncrementSpeedLimit();
        Assert.Equal(2.0, vm.SpeedLimitMBps);

        vm.DecrementSpeedLimit();
        Assert.Equal(1.0, vm.SpeedLimitMBps);

        vm.DecrementSpeedLimit();
        Assert.Equal(0.0, vm.SpeedLimitMBps);

        // Cannot go below 0
        vm.DecrementSpeedLimit();
        Assert.Equal(0.0, vm.SpeedLimitMBps);
    }

    [Fact]
    public void SpeedLimitMBps_FractionalIncrement_SnapsToCeilFloor()
    {
        var vm = new MainViewModel();
        vm.SpeedLimitMBps = 2.4;

        vm.IncrementSpeedLimit();
        Assert.Equal(3.0, vm.SpeedLimitMBps);

        vm.SpeedLimitMBps = 2.4;
        vm.DecrementSpeedLimit();
        Assert.Equal(2.0, vm.SpeedLimitMBps);
    }

    // =========================================================================
    // 4. Sound & Audio Settings Tests (Sliders, Volume, Cycling, Previews)
    // =========================================================================

    [Fact]
    public void NotificationCommands_KeepNotificationsAndSoundsIndependent()
    {
        var settings = SettingsService.Instance.Settings;
        var saved = (settings.EnableCompletionNotifications, settings.EnableCompletionSound, settings.EnableErrorSound);
        try
        {
            var vm = new MainViewModel
            {
                EnableCompletionNotifications = false,
                EnableCompletionSound = false,
                EnableErrorSound = false
            };

            vm.ToggleCompletionSoundCommand.Execute(null);
            Assert.True(settings.EnableCompletionSound);
            Assert.False(settings.EnableErrorSound);
            Assert.False(settings.EnableCompletionNotifications);

            vm.ToggleCompletionNotificationsCommand.Execute(null);
            vm.ToggleErrorSoundCommand.Execute(null);
            vm.ToggleCompletionSoundCommand.Execute(null);
            Assert.True(settings.EnableCompletionNotifications);
            Assert.False(settings.EnableCompletionSound);
            Assert.True(settings.EnableErrorSound);
            Assert.True(vm.AreSoundEffectsEnabled);

            vm.ToggleErrorSoundCommand.Execute(null);
            Assert.False(vm.AreSoundEffectsEnabled);
            Assert.True(settings.EnableCompletionNotifications);
        }
        finally
        {
            (settings.EnableCompletionNotifications, settings.EnableCompletionSound, settings.EnableErrorSound) = saved;
        }
    }

    [Fact]
    public void SoundVolumeSliders_ClampBetween0And150()
    {
        var vm = new MainViewModel();

        // Completion volume
        vm.CompletionSoundVolume = 50;
        Assert.Equal(50, vm.CompletionSoundVolume);

        vm.CompletionSoundVolume = 150;
        Assert.Equal(150, vm.CompletionSoundVolume);

        vm.CompletionSoundVolume = -20;
        Assert.Equal(0, vm.CompletionSoundVolume);

        // Error volume
        vm.ErrorSoundVolume = 70;
        Assert.Equal(70, vm.ErrorSoundVolume);

        vm.ErrorSoundVolume = 200;
        Assert.Equal(150, vm.ErrorSoundVolume);

        vm.ErrorSoundVolume = -5;
        Assert.Equal(0, vm.ErrorSoundVolume);
    }

    [Fact]
    public void CompletionSoundTrigger_SwitchBetweenPackageAndIndividualFiles()
    {
        var vm = new MainViewModel();
        var previousTrigger = vm.CompletionSoundTrigger;
        try
        {
            vm.IsCompletionSoundEntirePackage = true;
            Assert.True(vm.IsCompletionSoundEntirePackage);
            Assert.False(vm.IsCompletionSoundIndividualFiles);
            Assert.Equal(CompletionSoundTrigger.EntirePackage, vm.CompletionSoundTrigger);

            vm.IsCompletionSoundIndividualFiles = true;
            Assert.True(vm.IsCompletionSoundIndividualFiles);
            Assert.False(vm.IsCompletionSoundEntirePackage);
            Assert.Equal(CompletionSoundTrigger.IndividualFiles, vm.CompletionSoundTrigger);
        }
        finally
        {
            vm.CompletionSoundTrigger = previousTrigger;
        }
    }

    [Fact]
    public void CycleCompletionSound_ForwardAndBackward_WrapsCorrectly()
    {
        var vm = new MainViewModel();
        vm.SelectedCompletionSound = "sounds/completion/crest.wav";
        Assert.Equal("Crest", vm.SelectedCompletionSoundDisplayName);

        // Cycle forward
        vm.CycleCompletionSound(forward: true);
        Assert.Equal("sounds/completion/ping.wav", vm.SelectedCompletionSound);

        // Cycle backwards
        vm.CycleCompletionSound(forward: false);
        Assert.Equal("sounds/completion/crest.wav", vm.SelectedCompletionSound);

        // Cycling backward wraps to the final registered sound.
        vm.CycleCompletionSound(forward: false);
        Assert.Equal(AppSettings.ValidCompletionSounds[^1], vm.SelectedCompletionSound);

        // Cycling forward from the final sound restores the first sound.
        vm.CycleCompletionSound(forward: true);
        Assert.Equal("sounds/completion/crest.wav", vm.SelectedCompletionSound);
    }

    [Fact]
    public void CycleErrorSound_ForwardAndBackward_WrapsCorrectly()
    {
        var vm = new MainViewModel();
        vm.SelectedErrorSound = "sounds/failure/downlink.wav";
        Assert.Equal("Downlink", vm.SelectedErrorSoundDisplayName);

        // Cycle forward to Nightfall
        vm.CycleErrorSound(forward: true);
        Assert.Equal("sounds/failure/nightfall.wav", vm.SelectedErrorSound);

        vm.SelectedErrorSound = AppSettings.ValidErrorSounds[^1];
        vm.CycleErrorSound(forward: true);
        Assert.Equal("sounds/failure/downlink.wav", vm.SelectedErrorSound);

        // Cycling backward wraps to the final registered sound.
        vm.CycleErrorSound(forward: false);
        Assert.Equal(AppSettings.ValidErrorSounds[^1], vm.SelectedErrorSound);

        // Restore default
        vm.SelectedErrorSound = "sounds/failure/downlink.wav";
    }

    [Fact]
    public void SoundPreviewCommands_ExecuteWithoutCrashing()
    {
        var vm = new MainViewModel();

        // Preview completion sound command
        vm.SelectAndPreviewCompletionSound("sounds/completion/release.wav");
        Assert.Equal("sounds/completion/release.wav", vm.SelectedCompletionSound);

        // Preview error sound command
        vm.SelectAndPreviewErrorSound("sounds/failure/nightfall.wav");
        Assert.Equal("sounds/failure/nightfall.wav", vm.SelectedErrorSound);

        // Volume preview commands
        vm.PreviewCompletionVolumeSound();
        vm.PreviewErrorVolumeSound();
        vm.PreviewVolumeSound();

        // Empty/null input guards
        vm.SelectAndPreviewCompletionSound(null);
        Assert.Equal("sounds/completion/release.wav", vm.SelectedCompletionSound);

        vm.SelectAndPreviewErrorSound("");
        Assert.Equal("sounds/failure/nightfall.wav", vm.SelectedErrorSound);

        // Restore defaults
        vm.SelectedCompletionSound = "sounds/completion/crest.wav";
        vm.SelectedErrorSound = "sounds/failure/downlink.wav";
    }

    // =========================================================================
    // 5. General Toggles & Settings Commands
    // =========================================================================

    [Fact]
    public void ExtractionToggles_ToggleStateCorrectly()
    {
        var vm = new MainViewModel();

        // AutoExtractArchives toggle
        bool initialAutoExtract = vm.AutoExtractArchives;
        vm.ToggleAutoExtractArchives();
        Assert.Equal(!initialAutoExtract, vm.AutoExtractArchives);
        vm.ToggleAutoExtractArchives();
        Assert.Equal(initialAutoExtract, vm.AutoExtractArchives);

        // DeleteArchiveAfterExtraction toggle
        bool initialDelete = vm.DeleteArchiveAfterExtraction;
        vm.ToggleDeleteArchiveAfterExtraction();
        Assert.Equal(!initialDelete, vm.DeleteArchiveAfterExtraction);
        vm.ToggleDeleteArchiveAfterExtraction();
        Assert.Equal(initialDelete, vm.DeleteArchiveAfterExtraction);

        // MoveArchiveToRecycleBin toggle
        bool initialRecycle = vm.MoveArchiveToRecycleBin;
        vm.ToggleMoveArchiveToRecycleBin();
        Assert.Equal(!initialRecycle, vm.MoveArchiveToRecycleBin);
        vm.ToggleMoveArchiveToRecycleBin();
        Assert.Equal(initialRecycle, vm.MoveArchiveToRecycleBin);

        // LowResourceExtraction toggle
        bool initialLowRes = vm.LowResourceExtraction;
        vm.ToggleLowResourceExtraction();
        Assert.Equal(!initialLowRes, vm.LowResourceExtraction);
        vm.ToggleLowResourceExtraction();
        Assert.Equal(initialLowRes, vm.LowResourceExtraction);
    }

    [Fact]
    public void SystemToggles_ToggleStateCorrectly()
    {
        var vm = new MainViewModel();

        // MinimizeToTrayOnClose
        bool initialTray = vm.MinimizeToTrayOnClose;
        vm.ToggleMinimizeToTrayOnClose();
        Assert.Equal(!initialTray, vm.MinimizeToTrayOnClose);
        vm.ToggleMinimizeToTrayOnClose();
        Assert.Equal(initialTray, vm.MinimizeToTrayOnClose);

        // CompletionNotifications
        bool initialNotif = vm.EnableCompletionNotifications;
        vm.ToggleCompletionNotifications();
        Assert.Equal(!initialNotif, vm.EnableCompletionNotifications);
        vm.ToggleCompletionNotifications();
        Assert.Equal(initialNotif, vm.EnableCompletionNotifications);

        // CompletionSound
        bool initialCompSound = vm.EnableCompletionSound;
        vm.ToggleCompletionSound();
        Assert.Equal(!initialCompSound, vm.EnableCompletionSound);
        vm.ToggleCompletionSound();
        Assert.Equal(initialCompSound, vm.EnableCompletionSound);

        // ErrorSound
        bool initialErrSound = vm.EnableErrorSound;
        vm.ToggleErrorSound();
        Assert.Equal(!initialErrSound, vm.EnableErrorSound);
        vm.ToggleErrorSound();
        Assert.Equal(initialErrSound, vm.EnableErrorSound);

        // AutoCollapseCompletedPackages
        bool initialCollapse = vm.AutoCollapseCompletedPackages;
        vm.ToggleAutoCollapseCompletedPackages();
        Assert.Equal(!initialCollapse, vm.AutoCollapseCompletedPackages);
        vm.ToggleAutoCollapseCompletedPackages();
        Assert.Equal(initialCollapse, vm.AutoCollapseCompletedPackages);

        // ClipboardMonitor
        bool initialClipboard = vm.EnableClipboardMonitor;
        vm.ToggleClipboardMonitor();
        Assert.Equal(!initialClipboard, vm.EnableClipboardMonitor);
        Assert.False(string.IsNullOrWhiteSpace(vm.ClipboardMonitorTooltip));
        vm.ToggleClipboardMonitor();
        Assert.Equal(initialClipboard, vm.EnableClipboardMonitor);
    }

    [Fact]
    public void ArchivePasswords_AddRemoveExpandAndCopy_WorkReliably()
    {
        var vm = new MainViewModel();
        SettingsService.Instance.ReplaceArchivePasswords(Array.Empty<string>());

        // Toggle expanded
        bool initExpanded = vm.IsArchivePasswordsExpanded;
        vm.ToggleArchivePasswordsExpanded();
        Assert.Equal(!initExpanded, vm.IsArchivePasswordsExpanded);

        // Add password
        vm.NewArchivePasswordInput = " Secret123 ";
        Assert.True(vm.HasNewArchivePasswordInput);

        vm.AddArchivePassword();
        Assert.Equal(1, vm.ArchivePasswordsCount);
        Assert.True(vm.HasArchivePasswords);
        Assert.Contains(" Secret123 ", vm.ArchivePasswords);
        Assert.Empty(vm.NewArchivePasswordInput);

        // Adding duplicate is ignored
        vm.NewArchivePasswordInput = " Secret123 ";
        vm.AddArchivePassword();
        Assert.Equal(1, vm.ArchivePasswordsCount);

        // Copy command does not crash
        vm.CopyArchivePassword(" Secret123 ");
        vm.CopyArchivePassword(null);

        // Remove password
        vm.RemoveArchivePassword(" Secret123 ");
        Assert.Equal(0, vm.ArchivePasswordsCount);
        Assert.False(vm.HasArchivePasswords);
    }

    // =========================================================================
    // 6. Post-Download Action Commands & State
    // =========================================================================

    [Fact]
    public void PostDownloadAction_SetAndCycleCommands_UpdateFlagsAndTooltips()
    {
        var vm = new MainViewModel();

        // Default / none
        vm.SetPostDownloadAction(PostDownloadAction.None);
        Assert.False(vm.IsPostDownloadActionActive);
        Assert.True(vm.IsNoneActionSelected);

        // Set via enum
        vm.SetPostDownloadAction(PostDownloadAction.Shutdown);
        Assert.True(vm.IsPostDownloadActionActive);
        Assert.True(vm.IsShutdownActionSelected);
        Assert.False(vm.IsSleepActionSelected);

        // Set via string (e.g. from XAML CommandParameter)
        vm.SetPostDownloadAction("Sleep");
        Assert.True(vm.IsSleepActionSelected);

        vm.SetPostDownloadAction("ExitApp");
        Assert.True(vm.IsExitAppActionSelected);

        // Cycle through all actions
        vm.SetPostDownloadAction(PostDownloadAction.None);
        vm.CyclePostDownloadAction();
        Assert.Equal(PostDownloadAction.Shutdown, vm.CurrentPostDownloadAction);

        vm.CyclePostDownloadAction();
        Assert.Equal(PostDownloadAction.Sleep, vm.CurrentPostDownloadAction);

        vm.CyclePostDownloadAction();
        Assert.Equal(PostDownloadAction.ExitApp, vm.CurrentPostDownloadAction);

        vm.CyclePostDownloadAction();
        Assert.Equal(PostDownloadAction.None, vm.CurrentPostDownloadAction);

        // Cancel countdown command
        vm.CancelPostDownloadCountdown();
    }

    // =========================================================================
    // 7. Keyboard Shortcut Recording, Conflict Handling & Resets
    // =========================================================================

    [Fact]
    public void KeyboardShortcut_RecordAndFinish_WithConflictResolution()
    {
        var vm = new MainViewModel { SelectedMainTab = AppMainTab.Settings, SelectedSettingsCategory = SettingsCategory.Shortcuts };
        var shortcuts = vm.Shortcuts;
        Assert.NotEmpty(shortcuts);

        var first = shortcuts[0]; // e.g. TogglePauseResume
        var second = shortcuts[1]; // e.g. AddLinks

        // Start recording
        vm.StartRecordingShortcut(first);
        Assert.True(first.IsRecording);
        Assert.Equal(first, vm.RecordingShortcut);

        // Cancel recording
        vm.CancelRecordingShortcut();
        Assert.False(first.IsRecording);
        Assert.Null(vm.RecordingShortcut);

        // Record again and finish with a custom combination (Ctrl + Alt + K)
        vm.StartRecordingShortcut(first);
        vm.FinishRecordingShortcut(Key.K, ModifierKeys.Control | ModifierKeys.Alt);

        Assert.Equal(Key.K, first.Key);
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Alt, first.Modifiers);
        Assert.False(first.IsRecording);
        Assert.Null(vm.RecordingShortcut);
        Assert.True(first.IsCustomized);

        // Conflict handling: Assign the same combination to the second shortcut
        vm.StartRecordingShortcut(second);
        vm.FinishRecordingShortcut(Key.K, ModifierKeys.Control | ModifierKeys.Alt);

        Assert.Equal(Key.K, second.Key);
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Alt, second.Modifiers);

        // The first shortcut's duplicate combination must have been cleared
        Assert.Equal(Key.None, first.Key);
        Assert.Equal(ModifierKeys.None, first.Modifiers);

        // Reset individual shortcut
        vm.ResetShortcut(first);
        Assert.Equal(first.DefaultKey, first.Key);
        Assert.Equal(first.DefaultModifiers, first.Modifiers);

        // Reset all shortcuts
        vm.ResetAllShortcuts();
        Assert.False(second.IsCustomized);
        Assert.Equal(second.DefaultKey, second.Key);
    }

    // =========================================================================
    // 8. Queue & Toolbar Buttons: Expand, Collapse, Pause, Start, Clear
    // =========================================================================

    [Fact]
    public void ExpandAll_CollapseAll_And_ToggleExpandCollapse_WorkCorrectly()
    {
        var vm = new MainViewModel();
        vm.Packages.Clear();

        Assert.False(vm.CanExpandCollapseAll);

        var pkg1 = new DownloadPackage { Name = "Pkg 1", IsExpanded = false };
        var pkg2 = new DownloadPackage { Name = "Pkg 2", IsExpanded = false };
        vm.Packages.Add(pkg1);
        vm.Packages.Add(pkg2);

        Assert.True(vm.CanExpandCollapseAll);

        // ExpandAll
        vm.ExpandAll();
        Assert.True(pkg1.IsExpanded);
        Assert.True(pkg2.IsExpanded);

        // CollapseAll
        vm.CollapseAll();
        Assert.False(pkg1.IsExpanded);
        Assert.False(pkg2.IsExpanded);

        // ToggleExpandCollapseAll (since all are collapsed, it should expand all)
        vm.ToggleExpandCollapseAll();
        Assert.True(pkg1.IsExpanded);
        Assert.True(pkg2.IsExpanded);

        // If at least one is collapsed, it should expand all
        pkg1.IsExpanded = false;
        vm.ToggleExpandCollapseAll();
        Assert.True(pkg1.IsExpanded);
        Assert.True(pkg2.IsExpanded);

        // If all are expanded, it should collapse all
        vm.ToggleExpandCollapseAll();
        Assert.False(pkg1.IsExpanded);
        Assert.False(pkg2.IsExpanded);
    }

    [Fact]
    public void QueueCommands_NotifyWhenNavigatingToSettingsAndBack()
    {
        var vm = new MainViewModel();
        var package = new DownloadPackage { Name = "Sample", IsCustomName = true, AutoPar2Repair = false };
        package.Items.Add(new DownloadItem { FileName = "paused.bin", Status = DownloadStatus.Paused });
        package.Items.Add(new DownloadItem { FileName = "active.bin", Status = DownloadStatus.Downloading });
        ICommand[] commands = [vm.StartAllCommand, vm.PauseAllCommand, vm.TogglePauseResumeCommand];
        var states = new Dictionary<ICommand, bool>();
        void RecordState(object? sender, EventArgs args)
        {
            if (sender is ICommand command)
                states[command] = command.CanExecute(null);
        }

        try
        {
            vm.Packages.Add(package);
            Assert.All(commands, command => Assert.True(command.CanExecute(null)));
            foreach (var command in commands) command.CanExecuteChanged += RecordState;

            vm.SwitchToSettingsTabCommand.Execute(null);
            Assert.Equal(AppMainTab.Settings, vm.SelectedMainTab);
            Assert.All(commands, command => Assert.False(states[command]));

            states.Clear();
            vm.GoBackCommand.Execute(null);
            Assert.Equal(AppMainTab.Downloads, vm.SelectedMainTab);
            Assert.All(commands, command => Assert.True(states[command]));
        }
        finally
        {
            foreach (var command in commands) command.CanExecuteChanged -= RecordState;
            vm.Packages.Remove(package);
        }
    }

    [Theory]
    [InlineData(DownloadStatus.Paused, false)]
    [InlineData(DownloadStatus.Queued, false)]
    [InlineData(DownloadStatus.WaitingForBrowser, false)]
    [InlineData(DownloadStatus.InBrowser, false)]
    [InlineData(DownloadStatus.Downloading, true)]
    public void PauseAll_StoppedQueueUsesCurrentItemState(DownloadStatus status, bool canPause)
    {
        var vm = new MainViewModel();
        var previous = vm.Packages.ToArray();
        vm.Packages.Clear();
        QueueManager.Instance.StopQueue();
        try
        {
            var package = new DownloadPackage { Name = "Package" };
            package.Items.Add(new DownloadItem { FileName = "data.bin", Status = status });
            vm.Packages.Add(package);
            vm.RecalculateGlobalStats();
            vm.ActiveDownloadsCount = 1;
            Assert.Equal(canPause, vm.CanPauseAll);
            Assert.Equal(canPause, vm.PauseAllCommand.CanExecute(null));
            if (status == DownloadStatus.InBrowser) Assert.True(vm.StartAllCommand.CanExecute(null));
        }
        finally
        {
            vm.Packages.Clear();
            foreach (var package in previous) vm.Packages.Add(package);
        }
    }

    [Fact]
    public async Task MetadataAnalysis_OnlyProbesSelectedPendingItemsInRequestedPackages()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var client = new HttpClient(new TestMockHttpMessageHandler((request, _) =>
        {
            requests.Enqueue(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8]) });
        }));
        var vm = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };
        var package = new DownloadPackage { Name = "Sample", IsCustomName = true, AutoPar2Repair = false };
        var existing = new DownloadItem { FileName = "existing.bin", OriginalUrl = "https://example.invalid/existing.bin" };
        var added = new DownloadItem { FileName = "added.bin", OriginalUrl = "https://example.invalid/added.bin" };
        var unrelated = new DownloadItem { FileName = "other.bin", OriginalUrl = "https://example.invalid/other.bin" };
        package.Items.Add(existing);
        package.Items.Add(added);

        await vm.ResolvePackageSizesAsync([package, package], specificItems: [added, unrelated])
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(added.OriginalUrl, Assert.Single(requests));
        Assert.True(added.IsMetadataResolved);
        Assert.Equal(8, added.TotalBytes);
        Assert.False(existing.IsMetadataResolved);
        Assert.Equal(0, existing.TotalBytes);
        Assert.False(unrelated.IsMetadataResolved);
        Assert.Equal(1, vm.MetadataAnalysisTotal);
        Assert.Equal(1, vm.MetadataAnalysisCompleted);
        Assert.False(vm.IsAnalyzingMetadata);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task MetadataAnalysis_AggregatesPackagesAndSerializesOverlappingRequests()
    {
        var vm = new MainViewModel();
        var previous = vm.Packages.ToArray();
        vm.Packages.Clear();
        QueueManager.Instance.StopQueue();
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new TestMockHttpMessageHandler(async (_, cancellationToken) =>
        {
            requested.TrySetResult(true);
            await release.Task.WaitAsync(cancellationToken);
            var content = new ByteArrayContent(new byte[8]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = new HttpClient(handler);
        vm.MetadataResolver = new LinkMetadataResolverService(client);
        DownloadPackage CreatePackage(string name, int count)
        {
            var package = new DownloadPackage { Name = name, IsCustomName = true, AutoPar2Repair = false };
            for (int index = 0; index < count; index++)
                package.Items.Add(new DownloadItem { FileName = "download_file", TotalBytes = 8, OriginalUrl = $"https://example.invalid/{name}/{index}.bin" });
            vm.Packages.Add(package);
            return package;
        }
        var first = CreatePackage("First", 2);
        var second = CreatePackage("Second", 1);
        var later = CreatePackage("Later", 1);
        Task? firstRun = null;
        Task? laterRun = null;
        try
        {
            firstRun = vm.ResolvePackageSizesAsync(new[] { first, second });
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(vm.IsAnalyzingMetadata);
            Assert.True(vm.IsBusy);
            Assert.Equal(3, vm.MetadataAnalysisTotal);
            Assert.Equal(0, vm.MetadataAnalysisCompleted);
            laterRun = vm.ResolvePackageSizesAsync(new[] { later });
            Assert.False(laterRun.IsCompleted);
            Assert.Equal(3, vm.MetadataAnalysisTotal);
            release.TrySetResult(true);
            await Task.WhenAll(firstRun, laterRun).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(vm.Packages.SelectMany(package => package.Items), item => Assert.True(item.IsMetadataResolved));
            Assert.Equal(1, vm.MetadataAnalysisCompleted);
            Assert.Equal(1, vm.MetadataAnalysisTotal);
            Assert.False(vm.IsAnalyzingMetadata);
            Assert.False(vm.IsBusy);
            Assert.Empty(vm.BusyMessage);
        }
        finally
        {
            release.TrySetResult(true);
            if (firstRun != null) await firstRun.WaitAsync(TimeSpan.FromSeconds(10));
            if (laterRun != null) await laterRun.WaitAsync(TimeSpan.FromSeconds(10));
            vm.Packages.Clear();
            foreach (var package in previous) vm.Packages.Add(package);
        }
    }

    [Fact]
    public void PauseAll_RefreshesCommandWhenLastWaitingItemIsPaused()
    {
        var vm = new MainViewModel();
        var previous = vm.Packages.ToArray();
        vm.Packages.Clear();
        QueueManager.Instance.StartQueue();
        try
        {
            var package = new DownloadPackage { Name = "Package" };
            var item = new DownloadItem { FileName = "data.bin", Status = DownloadStatus.Queued };
            package.Items.Add(item);
            vm.Packages.Add(package);
            vm.RecalculateGlobalStats();
            Assert.True(vm.PauseAllCommand.CanExecute(null));
            int notifications = 0;
            vm.PauseAllCommand.CanExecuteChanged += (_, _) => notifications++;
            item.Status = DownloadStatus.Paused;
            vm.RecalculateGlobalStats();
            Assert.False(vm.PauseAllCommand.CanExecute(null));
            Assert.True(vm.StartAllCommand.CanExecute(null));
            Assert.True(notifications > 0);
        }
        finally
        {
            QueueManager.Instance.StopQueue();
            vm.Packages.Clear();
            foreach (var package in previous) vm.Packages.Add(package);
        }
    }

    [Fact]
    public void TogglePauseResumeCommand_SwitchesBetweenPauseAllAndStartAll()
    {
        var vm = new MainViewModel();
        vm.Packages.Clear();

        var pkg = new DownloadPackage { Name = "Package", Status = DownloadStatus.Paused };
        var item = new DownloadItem { FileName = "file.zip", Status = DownloadStatus.Paused, IsEnabled = true };
        pkg.Items.Add(item);
        vm.Packages.Add(pkg);

        Assert.True(vm.CanTogglePauseResume);

        // Initially paused -> TogglePauseResume should call StartAll
        vm.TogglePauseResume();
        // Item/package should now be queued or running
        Assert.NotEqual(DownloadStatus.Paused, item.Status);

        // Now queue is running -> TogglePauseResume should call PauseAll
        vm.TogglePauseResume();
        Assert.Equal(DownloadStatus.Paused, item.Status);
    }

    [Fact]
    public void ItemPauseResumeRetryCommands_ExecuteCleanly()
    {
        var vm = new MainViewModel();
        var item = new DownloadItem { FileName = "sample.bin", Status = DownloadStatus.Downloading, IsEnabled = true };

        // Toggle pause
        vm.ToggleItemPause(item);
        Assert.Equal(DownloadStatus.Paused, item.Status);

        // Toggle resume
        vm.ToggleItemPause(item);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        // Explicit Pause
        vm.PauseItem(item);
        Assert.Equal(DownloadStatus.Paused, item.Status);

        // Explicit Resume
        vm.ResumeItem(item);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        // Retry (e.g. from Failed state)
        item.Status = DownloadStatus.Failed;
        vm.RetryItem(item);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        // Null guard does not throw
        vm.ToggleItemPause(null);
        vm.PauseItem(null);
        vm.ResumeItem(null);
        vm.RetryItem(null);
    }

    [Fact]
    public void PackagePauseResumeCommands_ReflectExtractionState()
    {
        var vm = new MainViewModel();
        var pkg = new DownloadPackage { Id = Guid.NewGuid(), Name = "ArchivePkg" };
        var item = new DownloadItem { FileName = "archive.part1.rar", Status = DownloadStatus.Downloading, IsEnabled = true };
        pkg.Items.Add(item);
        pkg.RecalculateAggregates();
        vm.Packages.Add(pkg);

        // Normal pause & resume
        vm.PausePackage(pkg);
        Assert.Equal(DownloadStatus.Paused, item.Status);
        Assert.Equal(DownloadStatus.Paused, pkg.Status);

        vm.ResumePackage(pkg);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        // Toggle package pause
        item.Status = DownloadStatus.Downloading;
        vm.TogglePackagePause(pkg);
        Assert.Equal(DownloadStatus.Paused, item.Status);

        vm.TogglePackagePause(pkg);
        Assert.Equal(DownloadStatus.Queued, item.Status);

        // Null guard
        vm.PausePackage(null);
        vm.ResumePackage(null);
        vm.TogglePackagePause(null);
    }

    [Fact]
    public void SearchAndStatusFilter_FilterPackagesAndItemsAccurately()
    {
        var vm = new MainViewModel();
        vm.Packages.Clear();

        var pkg1 = new DownloadPackage { Name = "Alpha Project", Status = DownloadStatus.Completed };
        pkg1.Items.Add(new DownloadItem { FileName = "alpha_part1.rar", Status = DownloadStatus.Completed, IsEnabled = true });

        var pkg2 = new DownloadPackage { Name = "Beta Project", Status = DownloadStatus.Downloading };
        pkg2.Items.Add(new DownloadItem { FileName = "beta_setup.iso", Status = DownloadStatus.Downloading, IsEnabled = true });

        vm.Packages.Add(pkg1);
        vm.Packages.Add(pkg2);

        // Search text filtering
        vm.SearchFilterText = "Alpha";
        Assert.True(vm.HasSearchFilterText);

        vm.ClearSearchFilter();
        Assert.Empty(vm.SearchFilterText);
        Assert.False(vm.HasSearchFilterText);

        // Status filter command via enum
        vm.SetStatusFilter(DownloadStatusFilter.Completed);
        Assert.Equal(DownloadStatusFilter.Completed, vm.SelectedStatusFilter);
        Assert.True(vm.IsStatusFilterActive);

        // Status filter command via string
        vm.SetStatusFilter("Running");
        Assert.Equal(DownloadStatusFilter.Running, vm.SelectedStatusFilter);

        // Reset to All
        vm.SetStatusFilter(DownloadStatusFilter.All);
        Assert.False(vm.IsStatusFilterActive);
    }

    [Fact]
    public async Task RemovePackage_UnclipsChildPackagesAndPromotesToRoot()
    {
        var vm = new MainViewModel();
        vm.Packages.Clear();
        vm.RootPackages.Clear();

        var parent = new DownloadPackage { Id = Guid.NewGuid(), Name = "Parent Package" };
        var child = new DownloadPackage { Id = Guid.NewGuid(), Name = "Child Package", ParentPackageId = parent.Id, ParentPackageName = parent.Name };
        parent.ClippedPackages.Add(child);

        vm.Packages.Add(parent);
        vm.Packages.Add(child);
        vm.RootPackages.Add(parent);

        // Removing the parent package with deleteFilesFromDisk: false
        await vm.RemovePackage(parent, deleteFilesFromDisk: false);

        // Parent should be removed, child should be promoted to RootPackages and unlinked
        Assert.DoesNotContain(parent, vm.Packages);
        Assert.DoesNotContain(parent, vm.RootPackages);
        Assert.Contains(child, vm.Packages);
        Assert.Contains(child, vm.RootPackages);
        Assert.Null(child.ParentPackageId);
        Assert.Null(child.ParentPackageName);
    }

    [Fact]
    public async Task RemoveItemAndRemovePackage_WhenItemsInBrowserWindow_ClosesBrowserWindowsAndFreesSlots()
    {
        var qm = QueueManager.Instance;
        var prevHost = qm.BrowserHost;
        var prevOverride = qm.ActiveDownloadsCountOverride;
        var prevMax = qm.MaxConcurrentDownloads;

        try
        {
            var vm = new MainViewModel();
            vm.Packages.Clear();
            vm.RootPackages.Clear();

            var host = new TestBrowserHost();
            qm.BrowserHost = host;
            qm.ActiveDownloadsCountOverride = () => 0;
            qm.MaxConcurrentDownloads = 1;

            var pkg = new DownloadPackage { Name = "BrowserCleanupPkg", IsEnabled = true };
            var item1 = new DownloadItem
            {
                PackageId = pkg.Id,
                FileName = "part1.rar",
                OriginalUrl = "https://example.com/file/1/part1.rar",
                Status = DownloadStatus.Queued,
                IsEnabled = true
            };
            var item2 = new DownloadItem
            {
                PackageId = pkg.Id,
                FileName = "part2.rar",
                OriginalUrl = "https://example.com/file/2/part2.rar",
                Status = DownloadStatus.Queued,
                IsEnabled = true
            };
            pkg.Items.Add(item1);
            pkg.Items.Add(item2);
            vm.Packages.Add(pkg);

            qm.StartQueue();
            Assert.Equal(DownloadStatus.InBrowser, item1.Status);
            Assert.Equal(1, host.ActiveWindowCount);

            // Removing item1 closes window 1 and promotes item2 to window 2
            await vm.RemoveItem(item1, deleteFilesFromDisk: false);
            Assert.Null(qm.GetWindowItem(1));
            Assert.Equal(DownloadStatus.InBrowser, item2.Status);
            Assert.Same(item2, qm.GetWindowItem(2));

            // Removing pkg closes window 2
            await vm.RemovePackage(pkg, deleteFilesFromDisk: false);
            Assert.Null(qm.GetWindowItem(2));
            Assert.Equal(0, host.ActiveWindowCount);
        }
        finally
        {
            qm.StopQueue();
            qm.BrowserHost = prevHost;
            qm.ActiveDownloadsCountOverride = prevOverride;
            qm.MaxConcurrentDownloads = prevMax;
            qm.Packages.Clear();
        }
    }

    private sealed class TestBrowserHost : Reepax.Services.Browser.IBrowserWindowHost
    {
        private int _nextId;
        private readonly System.Collections.Generic.HashSet<int> _open = new();
        public int ActiveWindowCount => _open.Count;
        public event Action? WindowCapacityChanged;

        public bool TryOpenWindow(DownloadItem item, bool hidden, out int windowId)
        {
            windowId = ++_nextId;
            _open.Add(windowId);
            return true;
        }

        public void CloseWindow(int windowId)
        {
            if (_open.Remove(windowId))
            {
                WindowCapacityChanged?.Invoke();
            }
        }

        public void CloseAllWindows()
        {
            _open.Clear();
        }
    }
}
