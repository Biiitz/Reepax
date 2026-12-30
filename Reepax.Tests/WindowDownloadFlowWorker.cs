using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using Reepax.Helpers;
using System.Windows.Markup;
using System.Xml.Linq;
using Microsoft.Web.WebView2.Core;
using Reepax.Models;
using Reepax.Services.Browser;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

internal static partial class WindowDownloadFlowWorker
{
    internal static int Run(string root, string language, bool columnsOnly = false, bool clipboardOnly = false,
        bool filtersOnly = false, bool shortcutsOnly = false, string? packageRestartStage = null, string? powerSessionTarget = null,
        string? par2ExitTarget = null, string? itemMenuInput = null, string? dropRoute = null, bool taskbarOnly = false,
        string? extensionStage = null)
    {
        int result = 1;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await ExecuteAsync(root, language, columnsOnly, clipboardOnly, filtersOnly, shortcutsOnly, packageRestartStage, powerSessionTarget, par2ExitTarget, itemMenuInput, dropRoute, taskbarOnly, extensionStage).WaitAsync(TimeSpan.FromSeconds(75)); result = 0; }
                catch (Exception error) { Console.Error.WriteLine(DiagnosticPrivacy.Sanitize(error.ToString())); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static async Task ExecuteAsync(string root, string language, bool columnsOnly, bool clipboardOnly,
        bool filtersOnly, bool shortcutsOnly, string? packageRestartStage, string? powerSessionTarget, string? par2ExitTarget,
        string? itemMenuInput, string? dropRoute, bool taskbarOnly, string? extensionStage)
    {
        root = Path.GetFullPath(root);
        if (!Path.GetFileName(root).StartsWith("WindowFlow_", StringComparison.Ordinal) ||
            !string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            language is not ("en" or "de")) throw new InvalidOperationException("Unexpected window test configuration.");
        DownloadPersistenceService.IsTestEnvironment = true;
        SettingsService.AppDataDirectoryOverride = Path.Combine(root, "profile");
        AppLogger.LogsDirectory = Path.Combine(root, "logs");
        AppLogger.IsLoggingEnabled = false;
        var settings = SettingsService.Instance.Settings;
        settings.Language = language;
        settings.DefaultDownloadDirectory = Directory.CreateDirectory(Path.Combine(root, "downloads")).FullName;
        settings.AutoPar2Repair = settings.EnableCompletionNotifications = settings.EnableCompletionSound = settings.EnableErrorSound = false;
        settings.EnableAdBlocker = language == "de";
        settings.EnableClipboardMonitor = settings.MinimizeToTrayOnClose = false;
        settings.PostDownloadAction = PostDownloadAction.None;
        if ((columnsOnly || extensionStage != null) && language == "de") settings.ThemeId = Reepax.Services.ThemeCatalog.MacOSId;
        settings.EnableChecksumVerification = true;
        settings.MaxAutoRetryOnCorruption = 0;
        // Load production resources and windows without registering file associations or owning the user's app instance.
        var app = powerSessionTarget != null ? new SessionEndingApp() : new Application();
        var markup = XDocument.Load(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Reepax", "App.xaml")));
        var resources = new XElement(markup.Descendants().First(element => element.Name.LocalName == "ResourceDictionary"));
        foreach (var element in resources.DescendantsAndSelf())
        {
            if (element.Name.NamespaceName.StartsWith("clr-namespace:") && !element.Name.NamespaceName.Contains(";assembly="))
                element.Name = XName.Get(element.Name.LocalName, element.Name.NamespaceName + ";assembly=Reepax");
            if (element.Attribute("Source") is { } sourceAttribute)
                sourceAttribute.Value = "pack://application:,,,/Reepax;component/" + sourceAttribute.Value;
        }
        foreach (var attribute in markup.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
            resources.SetAttributeValue(attribute.Name, attribute.Value.StartsWith("clr-namespace:") ? attribute.Value + ";assembly=Reepax" : attribute.Value);
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        LocalizationService.Instance.CurrentLanguage = language;
        if (taskbarOnly)
        {
            await CheckTaskbarIconAsync();
            Console.WriteLine("Taskbar icon passed");
            return;
        }
        if (app is SessionEndingApp sessionApp)
        {
            RunPowerShutdown(sessionApp, settings.DefaultDownloadDirectory, powerSessionTarget!);
            Console.WriteLine("Power shutdown flow passed");
            return;
        }
        if (packageRestartStage != null)
        {
            await CheckPackageRestartAsync(root, packageRestartStage);
            return;
        }
        if (par2ExitTarget == "menu")
        {
            await CheckPar2MenuAsync(settings.DefaultDownloadDirectory);
            Console.WriteLine("PAR2 menu passed");
            return;
        }
        if (par2ExitTarget == "restart")
        {
            await CheckPar2RestartAsync(settings.DefaultDownloadDirectory);
            Console.WriteLine("PAR2 restart passed");
            return;
        }
        if (par2ExitTarget != null)
        {
            await CheckPar2ExitAsync(settings.DefaultDownloadDirectory, fromTray: par2ExitTarget == "tray");
            Console.WriteLine("PAR2 exit flow passed");
            return;
        }
        if (itemMenuInput != null)
        {
            if (itemMenuInput.StartsWith("color-", StringComparison.Ordinal))
            {
                await CheckPackageColorsAsync(settings.DefaultDownloadDirectory, language, itemMenuInput == "color-keyboard");
                Console.WriteLine("Package colors passed");
                return;
            }
            if (itemMenuInput.StartsWith("extract-", StringComparison.Ordinal))
            {
                await CheckItemMenuExtractionAsync(settings.DefaultDownloadDirectory, keyboard: itemMenuInput == "extract-keyboard");
                Console.WriteLine("Item extraction menu passed");
                return;
            }
            await CheckItemMenuDownloadAsync(settings.DefaultDownloadDirectory, keyboard: itemMenuInput == "keyboard");
            Console.WriteLine("Item context menu passed");
            return;
        }
        await using var source = new BrowserHandoffSource();
        var main = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        var model = (MainViewModel)main.DataContext;
        var queue = QueueManager.Instance;
        CoreWebView2Environment? environment = null;
        try
        {
            main.Show();
            await IdleAsync();
            if (dropRoute != null)
            {
                await CheckLinkDropAsync(main, model, dropRoute, root);
                Console.WriteLine("Link drop passed");
                return;
            }
            if (shortcutsOnly)
            {
                await CheckWindowShortcutsAsync(main, model, root);
                Console.WriteLine("Window shortcuts passed");
                return;
            }
            if (extensionStage != null)
            {
                environment = await BrowserWindowController.GetSharedEnvironmentAsync();
                await CheckExtensionWindowsAsync(source.Url("/start"), extensionStage == "restart");
                Console.WriteLine("Shared extension profile passed");
                return;
            }
            if (filtersOnly)
            {
                environment = await CheckFilterUpdatesAsync(language);
                Console.WriteLine("Browser filter updates passed");
                return;
            }
            if (clipboardOnly)
            {
                await CheckClipboardHandoffsAsync(main, app);
                Console.WriteLine("Clipboard handoff passed");
                return;
            }
            if (columnsOnly)
            {
                await CheckColumnMenuAsync(main);
                Console.WriteLine("Column menu placement passed");
                return;
            }
            var power = Assert.IsType<SingleChoiceDropdown>(main.FindName("PostDownloadActionButton"));
            Assert.Equal(38, power.ActualWidth);
            Assert.Equal(34, power.ActualHeight);
            Assert.IsType<System.Windows.Shapes.Path>(power.Content);
            var filter = Assert.IsType<SingleChoiceDropdown>(main.FindName("StatusFilterButton"));
            Assert.Equal(41, filter.ActualHeight);
            Assert.Equal(new Thickness(0), filter.Margin);
            Assert.Equal(new Thickness(0, 0, 1, 0), filter.BorderThickness);
            Assert.Equal(2, Descendants<System.Windows.Shapes.Path>(filter).Count());
            filter.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            Assert.Equal(DownloadStatusFilter.All, model.SelectedStatusFilter);
            Invoke(filter);
            await UntilAsync(() => filter.IsDropdownOpen);
            Assert.True(filter.DropdownPopup.AllowsTransparency);
            var paused = Descendants<Button>(filter.DropdownPopup.Child).Single(button => Equals(button.CommandParameter, DownloadStatusFilter.Paused));
            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent };
            paused.RaiseEvent(press);
            Assert.False(press.Handled);
            Assert.True(filter.IsDropdownOpen);
            Invoke(paused);
            await UntilAsync(() => model.SelectedStatusFilter == DownloadStatusFilter.Paused && !filter.IsDropdownOpen);
            Assert.Contains(Descendants<TextBlock>(filter), text => text.Text == model.SelectedStatusFilterText);
            model.SelectedStatusFilter = DownloadStatusFilter.All;
            var settingsTab = (Button)main.FindName("SettingsTabButton");
            Invoke(settingsTab);
            await UntilAsync(() => model.SelectedMainTab == AppMainTab.Settings);
            var add = (Button)main.FindName("AddLinksButton");
            Assert.False(add.IsEnabled);
            var settingsView = (SettingsView)main.FindName("SettingsTabContent");
            var scroll = (ScrollViewer)settingsView.FindName("SettingsContentScrollViewer");
            Assert.Equal(SettingsCategory.General, model.SelectedSettingsCategory);
            scroll.ScrollToVerticalOffset(137);
            await IdleAsync();
            Assert.Equal(137, scroll.VerticalOffset);

            var downloads = Descendants<Button>(main).Single(button => ReferenceEquals(button.Command, model.SwitchToDownloadsTabCommand));
            Invoke(downloads);
            await UntilAsync(() => add.IsEnabled);
            Assert.False(settingsView.IsVisible);
            Invoke(settingsTab);
            await UntilAsync(() => settingsView.IsVisible);
            Assert.Equal(SettingsCategory.General, model.SelectedSettingsCategory);
            Assert.Equal(137, scroll.VerticalOffset);

            Invoke((Button)settingsView.FindName("ShortcutsCategoryButton"));
            await UntilAsync(() => model.SelectedSettingsCategory == SettingsCategory.Shortcuts);
            Assert.Equal(0, scroll.VerticalOffset);
            scroll.ScrollToVerticalOffset(83);
            await IdleAsync();
            Assert.Equal(83, scroll.VerticalOffset);
            model.GoBack();
            await IdleAsync();
            Assert.Equal(SettingsCategory.General, model.SelectedSettingsCategory);
            Assert.Equal(137, scroll.VerticalOffset);
            model.GoForward();
            await IdleAsync();
            Assert.Equal(SettingsCategory.Shortcuts, model.SelectedSettingsCategory);
            Assert.Equal(83, scroll.VerticalOffset);
            Invoke(downloads);
            await UntilAsync(() => add.IsEnabled);
            main.UpdateLayout();
            var search = Assert.IsType<TextBox>(main.FindName("BottomSearchFilterBox"));
            var placeholder = Assert.IsType<TextBlock>(main.FindName("DownloadSearchPlaceholder"));
            Assert.True(placeholder.IsVisible);
            var caret = search.TranslatePoint(search.GetRectFromCharacterIndex(0).TopLeft, main);
            Assert.InRange(placeholder.TranslatePoint(new Point(), main).X - caret.X, 4, 10);
            string destination = language == "de" ? Path.Combine(root, "new", "target") : settings.DefaultDownloadDirectory;
            var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialogWatcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            dialogWatcher.Tick += (_, _) =>
            {
                var dialog = app.Windows.OfType<AddLinksDialog>().SingleOrDefault();
                if (dialog == null) return;
                dialogWatcher.Stop();
                try
                {
                    // A pasted link list exercises deduplication and the regular package path.
                    dialog.LinksTextBox.Text = source.Url("/manual") + Environment.NewLine + source.Url("/manual");
                    dialog.PackageNameTextBox.Text = "Window sample";
                    dialog.DownloadPathTextBox.Text = destination;
                    dialog.AutoExtractCheckBox.IsChecked = true;
                    Invoke(dialog.AddButton);
                    filled.TrySetResult();
                }
                catch (Exception error) { dialog.Close(); filled.TrySetException(error); }
            };
            dialogWatcher.Start();
            try { Invoke(add); await filled.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { dialogWatcher.Stop(); }
            await UntilAsync(() => model.Packages.Count == 1 && !model.IsAnalyzingMetadata);
            var package = Assert.Single(model.Packages);
            Console.WriteLine("Package added");
            Assert.True(package.AutoExtractArchives);
            Assert.Equal(Path.Combine(destination, "Window sample"), package.SaveDirectory);
            Invoke(Descendants<Button>(main).Single(button => ReferenceEquals(button.Command, model.StartAllCommand)));
            await UntilAsync(() => app.Windows.OfType<BrowserWindow>().Any(window => window.WebView.CoreWebView2?.Source.EndsWith("/manual") == true));
            var browser = app.Windows.OfType<BrowserWindow>().Single();
            Console.WriteLine("Browser ready");
            if (settings.EnableAdBlocker) Assert.True(Reepax.Services.AdBlock.AdBlockRustEngine.Instance.IsNativeAvailable);
            environment = browser.WebView.CoreWebView2.Environment;
            using (var ready = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                while (await browser.WebView.ExecuteScriptAsync("document.readyState === 'complete' && document.querySelector('button') !== null") != "true")
                    await Task.Delay(20, ready.Token);
            // Drive Chromium's input pipeline instead of calling the DOM click handler.
            var point = JsonSerializer.Deserialize<PointPosition>(await browser.WebView.ExecuteScriptAsync("(()=>{const r=document.querySelector('button').getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()"))!;
            await browser.WebView.ExecuteScriptAsync("document.querySelector('button').addEventListener('click',()=>window.testClicked=true)");
            await browser.WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseMoved", x = point.x, y = point.y }));
            foreach (string type in new[] { "mousePressed", "mouseReleased" })
                await browser.WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x = point.x, y = point.y, button = "left", clickCount = 1 }));
            await UntilAsync(() => package.IsExtracted && package.HasCompletedNotified && !package.IsExtracting);
            var item = Assert.Single(package.Items);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal(Path.Combine(destination, "Window sample"), Path.GetDirectoryName(item.SaveFilePath));
            if (destination != settings.DefaultDownloadDirectory)
                Assert.Empty(Directory.EnumerateFileSystemEntries(settings.DefaultDownloadDirectory));
            Assert.Equal(source.Bytes, File.ReadAllBytes(item.SaveFilePath!));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(source.Bytes)).ToLowerInvariant(), item.CalculatedChecksum);
            Assert.Equal(Enumerable.Range(0, 8192).Select(index => (byte)(index * 31)).ToArray(), File.ReadAllBytes(Path.Combine(package.SaveDirectory, "example.bin")));
            Assert.Equal(Loc.Get("Status_CompletedAndExtracted"), package.StatusMessage);
            Assert.Empty(app.Windows.OfType<BrowserWindow>());
            Assert.Equal(1, source.Requests.Count(request => request.Path == "/file" && request.Browser && request.Method == "GET"));
            Assert.Contains(Descendants<TextBlock>(main), text => text.Text == package.StatusMessage);
            Assert.Equal(DownloadStatus.Completed, package.PackageStatus);
            await AppendArchiveAsync(main, package, language == "de");
            Console.WriteLine("Window download flow passed");
        }
        finally
        {
            Console.WriteLine("Final state: " + string.Join(",", model.Packages.SelectMany(package => package.Items).Select(item => item.Status + ":" + item.StatusMessage)));
            Console.WriteLine("Requests: " + string.Join(",", source.Requests.Select(request => request.Method + " " + request.Path)));
            foreach (var activeBrowser in app.Windows.OfType<BrowserWindow>())
                if (activeBrowser.WebView.CoreWebView2 != null)
                    Console.WriteLine("Click observed: " + await activeBrowser.WebView.ExecuteScriptAsync("window.testClicked===true"));
            queue.StopQueue();
            await DownloadEngine.Instance.PauseAllAsync();
            queue.BrowserHost?.CloseAllWindows();
            foreach (var dialog in app.Windows.OfType<AddLinksDialog>().ToArray()) dialog.Close();
            main.Close();
            if (environment != null)
            {
                var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Exit(object? sender, CoreWebView2BrowserProcessExitedEventArgs args) => exited.TrySetResult();
                environment.BrowserProcessExited += Exit;
                try { if (environment.GetProcessInfos().Count > 0) await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { environment.BrowserProcessExited -= Exit; }
            }
        }
    }

    private static async Task CheckColumnMenuAsync(MainWindow main)
    {
        var gear = (Button)main.FindName("ColumnConfigButton");
        var header = (Border)main.FindName("ColumnHeadersBorder");
        var menu = header.ContextMenu;
        var gearMenu = gear.ContextMenu;
        void OpenHeaderContextMenu()
        {
            // Exercise WPF's context-menu ownership lifecycle without moving the user's pointer.
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(header), Environment.TickCount, Key.Apps)
                { RoutedEvent = Keyboard.KeyUpEvent, Source = header });
        }
        void CheckGearPlacement()
        {
            var topLeft = gearMenu.PointToScreen(new Point());
            var anchorRight = gear.PointToScreen(new Point(gear.ActualWidth, gear.ActualHeight));
            var menuRight = gearMenu.PointToScreen(new Point(gearMenu.ActualWidth, 0));
            Assert.InRange(Math.Abs(menuRight.X - anchorRight.X), 0, 3);
            Assert.True(topLeft.X >= main.PointToScreen(new Point()).X,
                $"Column menu moved outside the window: {topLeft.X}, expected near {anchorRight.X}.");
        }
        void CheckVerticalPlacement(ContextMenu popup)
        {
            var surface = Descendants<MorphingPopupBorder>(popup).Single();
            Assert.Null(surface.Effect);
            Assert.Equal(new Thickness(0), surface.Margin);
            double bottom = header.PointToScreen(new Point(0, header.ActualHeight)).Y;
            Assert.InRange(Math.Abs(surface.PointToScreen(new Point()).Y - bottom), 0, 1);
        }
        try
        {
            Invoke(gear);
            await UntilAsync(() => gearMenu.IsOpen && gearMenu.ActualWidth > 0);
            CheckGearPlacement();
            CheckVerticalPlacement(gearMenu);
            gearMenu.IsOpen = false;
            await UntilAsync(() => !gearMenu.IsOpen);
            OpenHeaderContextMenu();
            await UntilAsync(() => menu.IsOpen);
            CheckVerticalPlacement(menu);
            void OpenAt(double anchor)
            {
                var request = (ContextMenuEventArgs)Activator.CreateInstance(typeof(ContextMenuEventArgs),
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    null, new object[] { header, true, anchor, 5.0 }, null)!;
                header.RaiseEvent(request);
                Assert.True(request.Handled);
            }
            await UntilAsync(() => !Descendants<MorphingPopupBorder>(menu).Single().IsMorphing);
            int reopenCount = 0;
            menu.Opened += (_, _) => reopenCount++;
            foreach (double anchor in new[] { 160.0, 360.0, 220.0 })
            {
                OpenAt(anchor);
                await IdleAsync();
                double expected = header.PointToScreen(new Point(anchor, 0)).X;
                Assert.InRange(Math.Abs(menu.PointToScreen(new Point()).X - expected), 0, 1);
                CheckVerticalPlacement(menu);
                Assert.False(Descendants<MorphingPopupBorder>(menu).Single().IsMorphing);
            }
            Assert.Equal(0, reopenCount);
            foreach (double anchor in new[] { 320.0, 180.0, 380.0 })
            {
                menu.IsOpen = false;
                OpenAt(anchor);
                await UntilAsync(() => menu.IsOpen && !Descendants<MorphingPopupBorder>(menu).Single().IsMorphing);
                Assert.InRange(Math.Abs(menu.PointToScreen(new Point()).X - header.PointToScreen(new Point(anchor, 0)).X), 0, 1);
                CheckVerticalPlacement(menu);
            }
            Invoke(gear);
            await UntilAsync(() => gearMenu.IsOpen);
            Assert.False(menu.IsOpen);
            CheckGearPlacement();
            gearMenu.IsOpen = false;
            await UntilAsync(() => !gearMenu.IsOpen);
            OpenHeaderContextMenu();
            await UntilAsync(() => menu.IsOpen);
            menu.IsOpen = false;
            await UntilAsync(() => !menu.IsOpen);
            Invoke(gear);
            await UntilAsync(() => gearMenu.IsOpen);
            CheckGearPlacement();
            Assert.False(((MenuItem)gearMenu.Items[0]).IsEnabled);
            Assert.False(((MenuItem)gearMenu.Items[7]).IsEnabled);
            var model = (MainViewModel)main.DataContext;
            bool original = model.ShowColHoster;
            var toggle = (IToggleProvider)new MenuItemAutomationPeer((MenuItem)gearMenu.Items[1])
                .GetPattern(PatternInterface.Toggle);
            toggle.Toggle();
            await UntilAsync(() => model.ShowColHoster != original);
            Assert.True(gearMenu.IsOpen);
            gearMenu.IsOpen = false;
            await UntilAsync(() => !gearMenu.IsOpen);
            OpenHeaderContextMenu();
            await UntilAsync(() => menu.IsOpen);
            Assert.Equal(!original, ((MenuItem)menu.Items[1]).IsChecked);
            Assert.False(((MenuItem)menu.Items[0]).IsEnabled);
            Assert.False(((MenuItem)menu.Items[7]).IsEnabled);
            ((IToggleProvider)new MenuItemAutomationPeer((MenuItem)menu.Items[1])
                .GetPattern(PatternInterface.Toggle)).Toggle();
            await UntilAsync(() => model.ShowColHoster == original);
            Assert.True(menu.IsOpen);
        }
        finally { menu.IsOpen = gearMenu.IsOpen = false; }
    }

    private static async Task CheckClipboardHandoffsAsync(MainWindow main, Application app)
    {
        var model = (MainViewModel)main.DataContext;
        bool previousTestEnvironment = Reepax.Services.SystemIntegration.ClipboardMonitorService.IsTestEnvironment;
        Reepax.Services.SystemIntegration.ClipboardMonitorService.IsTestEnvironment = true;
        using var monitor = (Reepax.Services.SystemIntegration.ClipboardMonitorService)Activator.CreateInstance(
            typeof(Reepax.Services.SystemIntegration.ClipboardMonitorService), nonPublic: true)!;
        var handler = typeof(MainWindow).GetMethod("OnClipboardLinksDetected",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        int deliveries = 0;
        int formatReads = 0;
        uint currentSequence = 0;
        string? text = null;
        Task Notify() => monitor.ProcessClipboardChangeAsync(() => currentSequence, () =>
        {
            formatReads++;
            return (null, text);
        });
        bool Deliver(List<string> urls)
        {
            deliveries++;
            return (bool?)handler.Invoke(main, new object[] { urls }) == true;
        }
        try
        {
            monitor.Start(new IntPtr(1), urls => Deliver(urls));
            for (int state = 0; state < 4; state++)
            {
                model.EnableClipboardMonitor = state != 3;
                model.SelectedMainTab = state == 0 ? AppMainTab.Settings : AppMainTab.Downloads;
                model.IsBusy = state == 1;
                model.IsRemovalInProgress = state == 2;
                string first = $"https://files.example.invalid/sample-{state}.zip";
                string sameResource = $"HTTPS://FILES.EXAMPLE.INVALID/sample-{state}.zip";
                string second = $"https://files.example.invalid/extra-{state}.zip";
                var urls = Reepax.Services.SystemIntegration.ClipboardMonitorService.ExtractLinksFromData(null, first);
                Assert.Equal(new[] { first }, urls);
                int before = deliveries;
                uint sequence = (uint)(state * 5 + 1);
                monitor.DispatchDetectedLinks(urls, sequence);
                Assert.Equal(before + 1, deliveries);
                Assert.Empty(app.Windows.OfType<AddLinksDialog>());
                model.SelectedMainTab = AppMainTab.Downloads;
                model.IsBusy = model.IsRemovalInProgress = false;
                model.EnableClipboardMonitor = true;
                int readsBefore = formatReads;
                currentSequence = sequence;
                text = first;
                AddLinksDialog? observed = null;
                Exception? failure = null;
                var watcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                watcher.Tick += async (_, _) =>
                {
                    var dialog = app.Windows.OfType<AddLinksDialog>().SingleOrDefault();
                    if (dialog?.IsVisible != true) return;
                    watcher.Stop();
                    observed = dialog;
                    try
                    {
                        Assert.Same(main, dialog.Owner);
                        Assert.Equal(first, dialog.LinksTextBox.Text);
                        await Notify();
                        Assert.Equal(readsBefore + 1, formatReads);
                        Assert.Equal(before + 2, deliveries);
                        currentSequence = sequence + 1;
                        text = sameResource;
                        await Notify();
                        Assert.Equal(before + 3, deliveries);
                        Assert.Equal(first, dialog.LinksTextBox.Text);
                        currentSequence = sequence + 2;
                        text = first + Environment.NewLine + second;
                        await Task.WhenAll(Notify(), Notify(), Notify());
                        Assert.Equal(readsBefore + 3, formatReads);
                        Assert.Equal(before + 4, deliveries);
                        Assert.Equal(first + Environment.NewLine + second, dialog.LinksTextBox.Text);
                        Assert.Single(app.Windows.OfType<AddLinksDialog>());
                    }
                    catch (Exception error) { failure = error; }
                    finally { dialog.DialogResult = false; }
                };
                watcher.Start();
                try { await Notify().WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { watcher.Stop(); }
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                Assert.NotNull(observed);
                Assert.Empty(app.Windows.OfType<AddLinksDialog>());
                await Notify();
                Assert.Equal(before + 4, deliveries);
                Assert.Equal(readsBefore + 3, formatReads);
                currentSequence = sequence + 3;
                text = null;
                await Notify();

                observed = null;
                var reopenWatcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                reopenWatcher.Tick += (_, _) =>
                {
                    var dialog = app.Windows.OfType<AddLinksDialog>().SingleOrDefault();
                    if (dialog?.IsVisible != true) return;
                    reopenWatcher.Stop();
                    observed = dialog;
                    try { Assert.Equal(second, dialog.LinksTextBox.Text); }
                    catch (Exception error) { failure = error; }
                    finally { dialog.DialogResult = false; }
                };
                reopenWatcher.Start();
                currentSequence = sequence + 4;
                text = second;
                try { await Notify().WaitAsync(TimeSpan.FromSeconds(10)); }
                finally { reopenWatcher.Stop(); }
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                Assert.NotNull(observed);
                Assert.Equal(before + 5, deliveries);
                Assert.Empty(app.Windows.OfType<AddLinksDialog>());
                Assert.Empty(model.Packages);
            }
        }
        finally
        {
            model.EnableClipboardMonitor = false;
            Reepax.Services.SystemIntegration.ClipboardMonitorService.IsTestEnvironment = previousTestEnvironment;
        }
    }

    private sealed record PointPosition(double x, double y);
    private static void Invoke(Button button)
    {
        Assert.True(button.IsEnabled);
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static void DropLinks(UIElement target, DataObject data, bool preview = false)
    {
        DragDropEffects Raise(RoutedEvent routedEvent)
        {
            var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                null, [data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point()], null)!;
            args.RoutedEvent = routedEvent;
            target.RaiseEvent(args);
            Assert.True(args.Handled, routedEvent.Name);
            return args.Effects;
        }

        if (target is MainWindow)
        {
            Assert.Equal(DragDropEffects.Copy, Raise(DragDrop.DragEnterEvent));
            Assert.Equal(DragDropEffects.Copy, Raise(DragDrop.DragOverEvent));
        }
        Raise(preview ? DragDrop.PreviewDropEvent : DragDrop.DropEvent);
    }

    private static async Task CheckLinkDropAsync(MainWindow main, MainViewModel model, string route, string root)
    {
        QueueManager.Instance.StopQueue();
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]>
        {
            ["one.zip"] = [1, 2], ["two.zip"] = [3, 4, 5], ["three.zip"] = [6]
        });
        string first = source.Url("one.zip"), second = source.Url("two.zip"), third = source.Url("three.zip");
        string north = "North Collection\r\n" + first, south = "South Collection\r\n" + second;
        string input = north + "\r\n" + south;
        var list = Assert.IsType<DownloadListView>(main.FindName("DownloadRowsList"));
        if (route == "open")
        {
            var html = new DataObject(DataFormats.Html, $"<a href=\"{first}\">Download</a>");
            DropLinks(main, html);
            await UntilAsync(() => main.OwnedWindows.OfType<AddLinksDialog>().Any(d => d.IsVisible));
            var browser = Assert.Single(main.OwnedWindows.OfType<AddLinksDialog>());
            Assert.Equal(first, browser.LinksTextBox.Text);
            var direct = new DataObject(DataFormats.UnicodeText, third);
            direct.SetData("UniformResourceLocatorW", second);
            DropLinks(browser.LinksTextBox, direct, preview: true);
            Assert.Equal(first + "\r\n" + second, browser.LinksTextBox.Text);
            browser.AppendText(first + "\r\n" + third, skipExistingLinks: true);
            Assert.Equal(first + "\r\n" + second + "\r\n" + third, browser.LinksTextBox.Text);
            browser.DialogResult = false;
            await IdleAsync();
            Assert.Empty(model.Packages);
        }
        var initial = new DataObject(DataFormats.UnicodeText, route == "new" ? input : north);
        string file = Path.Combine(root, "links.txt");
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(north);
        if (route == "append")
        {
            File.WriteAllBytes(file, bytes);
            initial = new DataObject(DataFormats.FileDrop, new[] { file });
            initial.SetData(DataFormats.UnicodeText, "links.txt");
        }
        DropLinks(list.ScrollViewer!, initial);
        await UntilAsync(() => main.OwnedWindows.OfType<AddLinksDialog>().Any(d => d.IsVisible));
        var dialog = Assert.Single(main.OwnedWindows.OfType<AddLinksDialog>());
        if (route != "new")
        {
            Assert.Equal(route == "append" ? north + Environment.NewLine : north, dialog.LinksTextBox.Text);
            if (route == "append") Assert.Equal(bytes, File.ReadAllBytes(file));
            var more = new DataObject();
            more.SetData(DataFormats.Text, south, autoConvert: false);
            if (route == "open") DropLinks(dialog.LinksTextBox, more, preview: true);
            else DropLinks(main, more);
            await IdleAsync();
            Assert.Same(dialog, Assert.Single(main.OwnedWindows.OfType<AddLinksDialog>()));
        }
        Assert.Empty(dialog.CustomPackageName);
        Invoke(dialog.AddButton);
        await UntilAsync(() => !dialog.IsVisible && model.Packages.Count > 0 && !model.IsAnalyzingMetadata);
        Assert.Collection(model.Packages,
            p => Assert.Equal(("North Collection", first), (p.Name, Assert.Single(p.Items).OriginalUrl)),
            p => Assert.Equal(("South Collection", second), (p.Name, Assert.Single(p.Items).OriginalUrl)));
        Assert.Equal(input, dialog.EnteredText);
        var target = model.Packages[0];
        target.IsExpanded = route == "open";
        await IdleAsync();
        var row = Assert.Single(Descendants<Border>(main), b => target.IsExpanded
            ? b.Name == "ItemBorder" && ReferenceEquals(b.DataContext, target.Items[0])
            : b.Name == "PackageBorder" && ReferenceEquals(b.DataContext, target));
        DropLinks(row, new DataObject(DataFormats.UnicodeText, north + "\r\nOther Collection\r\n" + third));
        await UntilAsync(() => target.Items.Count == 2 && !model.IsAnalyzingMetadata);
        Assert.Empty(main.OwnedWindows.OfType<AddLinksDialog>());
        Assert.Equal(2, model.Packages.Count);
        Assert.Equal(new[] { first, third }, target.Items.Select(i => i.OriginalUrl));
        Assert.Equal(second, Assert.Single(model.Packages[1].Items).OriginalUrl);
        using var storage = new DownloadPersistenceService(Path.Combine(root, "dropped.json"));
        storage.SaveDownloads(model.Packages, sync: true);
        var restored = storage.LoadDownloads();
        Assert.Equal(new[] { "North Collection", "South Collection" }, restored.Select(p => p.Name));
        Assert.Equal(new[] { first, third, second }, restored.SelectMany(p => p.Items).Select(i => i.OriginalUrl));
        Assert.All(restored, p => Assert.All(p.Items, item =>
            Assert.Equal(Path.Combine(root, "downloads", p.Name, Path.GetFileName(item.OriginalUrl)), item.SaveFilePath)));
    }

    private static async Task AppendArchiveAsync(MainWindow main, DownloadPackage package, bool drop)
    {
        QueueManager.Instance.StopQueue();
        byte[] changed = [1, 3, 5], added = [2, 4, 6];
        string previous = Path.Combine(package.SaveDirectory, "example.bin");
        File.WriteAllBytes(previous, changed);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("additional.bin").Open()) entry.Write(added);
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["additional.zip"] = buffer.ToArray() });
        string url = source.Url("additional.zip");
        var row = Assert.Single(Descendants<Border>(main), border => border.Name == "PackageBorder" &&
            ReferenceEquals(border.DataContext, package));
        if (drop)
        {
            DropLinks(row, new DataObject(DataFormats.UnicodeText, url));
        }
        else
        {
            var menu = row.ContextMenu;
            menu.PlacementTarget = row;
            var add = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, Loc.Get("Menu_AddLinksToPackage")));
            var watcher = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            watcher.Tick += (_, _) =>
            {
                var dialog = Application.Current.Windows.OfType<AddLinksDialog>().SingleOrDefault();
                if (dialog == null) return;
                watcher.Stop();
                dialog.LinksTextBox.Text = url;
                Invoke(dialog.AddButton);
            };
            watcher.Start();
            try { add.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            finally { watcher.Stop(); }
        }
        await UntilAsync(() => package.Items.Count == 2 && package.Items[1].DirectDownloadUrl != null);
        Assert.False(package.IsExtracted);
        Assert.False(package.HasCompletedNotified);
        QueueManager.Instance.StartQueue();
        await UntilAsync(() => package.IsFullyCompleted && package.HasCompletedNotified && !package.IsExtracting);
        Assert.Equal(added, File.ReadAllBytes(Path.Combine(package.SaveDirectory, "additional.bin")));
        Assert.Equal(changed, File.ReadAllBytes(previous));
        Assert.Equal(buffer.ToArray(), File.ReadAllBytes(package.Items[1].SaveFilePath!));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition()) { await Task.Delay(20, limit.Token); }
        await IdleAsync();
    }
    private static async Task IdleAsync() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
