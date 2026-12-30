using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Reepax.Models;
using Reepax.Services.Browser;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

internal static partial class WindowDownloadFlowWorker
{
    private static async Task CheckExtensionWindowsAsync(string url, bool restart)
    {
        string root = BrowserExtensionService.ExtensionsDirectory;
        string statePath = Path.Combine(SettingsService.AppDataDirectory, "extensions.json");
        string otherPath = Path.Combine(root, "other", "manifest.json");
        if (!restart)
        {
            WriteExtension("shared", "Example");
            WriteExtension("other", "Other");
        }
        byte[] otherBytes = File.ReadAllBytes(otherPath);
        var service = BrowserExtensionService.Instance;
        BrowserExtensionInfo Current(string folder) => service.Extensions.Single(x => x.FolderName == folder);
        var first = Create(1);
        var second = Create(2);
        try
        {
            first.Show();
            await UntilAsync(() => first.WebView.CoreWebView2?.Source == url);
            var profile = first.WebView.CoreWebView2.Profile;
            var original = Current("shared");
            string id = Assert.IsType<string>(original.InstalledExtensionId);
            string otherId = Assert.IsType<string>(Current("other").InstalledExtensionId);
            var initial = Icon(first, "shared");
            CheckState(initial, !restart);
            second.Show();
            await UntilAsync(() => second.WebView.CoreWebView2?.Source == url);
            Assert.Equal(profile.ProfilePath, second.WebView.CoreWebView2.Profile.ProfilePath);
            Assert.Equal(id, Current("shared").InstalledExtensionId);
            Assert.NotSame(original, Current("shared"));
            Assert.True(first.IsVisible && second.IsVisible);

            if (!restart)
            {
                var oldButton = Icon(first, "shared");
                var oldMenu = oldButton.ContextMenu;
                var oldToggle = Menu(oldButton, "Disable");
                var oldOptions = Menu(oldButton, "Options");
                Invoke(oldButton);
                var popup = await OpenPage(first, original.PopupPageUrl);
                oldMenu.PlacementTarget = oldButton;
                oldMenu.IsOpen = true;
                Assert.True(oldMenu.IsOpen);
                Click(Menu(Icon(second, "shared"), "Disable"));
                await UntilAsync(() => !Current("shared").IsEnabled);
                await CheckBoth(false);
                Assert.False(popup.IsVisible);
                Assert.False(oldMenu.IsOpen);
                oldButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Click(oldOptions);
                Click(oldToggle);
                await IdleAsync();
                Assert.Empty(first.OwnedWindows.OfType<ExtensionOptionsWindow>());
                await CheckBoth(false);

                Click(Menu(Icon(first, "shared"), "Enable"));
                await UntilAsync(() => Current("shared").IsEnabled);
                await CheckBoth(true);
                byte[] before = File.ReadAllBytes(statePath);
                using (File.Open(statePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await Assert.ThrowsAsync<IOException>(() => service.SetEnabledAsync(Current("shared"), false));
                    await Assert.ThrowsAsync<IOException>(() => service.RemoveAsync(Current("shared")));
                }
                Assert.Equal(before, File.ReadAllBytes(statePath));
                await CheckBoth(true);

                // Hold the real profile gate so the sender closes before its command completes.
                var gate = Assert.IsType<SemaphoreSlim>(typeof(BrowserExtensionService)
                    .GetField("_profileGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service));
                var lastButton = Icon(second, "shared");
                await gate.WaitAsync();
                try
                {
                    Click(Menu(lastButton, "Disable"));
                    second.Close();
                }
                finally { gate.Release(); }
                await gate.WaitAsync();
                gate.Release();
                await IdleAsync();
                Assert.False(Current("shared").IsEnabled);
                CheckState(Icon(first, "shared"), false);
                Assert.Same(lastButton, Icon(second, "shared"));
                Assert.False(BrowserExtensionService.LoadSavedStates()["shared"].IsEnabled);
                Assert.False(Assert.Single(await profile.GetBrowserExtensionsAsync(), x => x.Id == id).IsEnabled);
                Click(Menu(Icon(first, "shared"), "Enable"));
                await UntilAsync(() => Current("shared").IsEnabled);
                CheckState(Icon(first, "shared"), true);
                Click(Menu(Icon(first, "shared"), "Disable"));
                await UntilAsync(() => !Current("shared").IsEnabled);
                Assert.False(Assert.Single(await profile.GetBrowserExtensionsAsync(), x => x.Id == id).IsEnabled);
                Assert.False(BrowserExtensionService.LoadSavedStates()["shared"].IsEnabled);
            }
            else
            {
                await CheckBoth(false);
                Click(Menu(Icon(first, "shared"), "Enable"));
                await UntilAsync(() => Current("shared").IsEnabled);
                await CheckBoth(true);
                var button = Icon(first, "shared");
                var remove = Menu(button, "Remove");
                Click(Menu(button, "Options"));
                var options = await OpenPage(first, Current("shared").OptionsPageUrl);
                Invoke(Icon(second, "other"));
                var otherPopup = await OpenPage(second, Current("other").PopupPageUrl);
                ConfirmDialog.ShowDialogOverrideForTesting = () => false;
                try { Click(remove); }
                finally { ConfirmDialog.ShowDialogOverrideForTesting = null; }
                await CheckBoth(true);
                Click(Menu(Icon(second, "shared"), "Remove"));
                await UntilAsync(() => service.Extensions.Count == 1);
                Assert.False(options.IsVisible);
                Assert.True(otherPopup.IsVisible);
                Assert.False(Directory.Exists(Path.Combine(root, "shared")));
                Assert.DoesNotContain(await profile.GetBrowserExtensionsAsync(), x => x.Id == id);
                Assert.False(BrowserExtensionService.LoadSavedStates().ContainsKey("shared"));
                foreach (var window in new[] { first, second })
                    Assert.Same(Icon(window, "other"), Assert.Single(window.ExtensionsPanel.Children.OfType<Button>()));

                WriteExtension("shared", "Replacement");
                await service.InstallIntoProfileAsync(profile);
                await IdleAsync();
                Assert.Equal("Replacement", Current("shared").Name);
                Assert.True(otherPopup.IsVisible);
                Click(remove);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await service.InstallIntoProfileAsync(profile);
                Assert.Empty(first.OwnedWindows.OfType<ExtensionOptionsWindow>());
                Assert.True(File.Exists(Path.Combine(root, "shared", "manifest.json")));
                await CheckBoth(true);

                // Native removal succeeds even when the file system needs a second attempt.
                string manifest = Path.Combine(root, "shared", "manifest.json");
                string replacementId = Assert.IsType<string>(Current("shared").InstalledExtensionId);
                byte[] replacement = File.ReadAllBytes(manifest);
                using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await Assert.ThrowsAsync<IOException>(() => service.RemoveAsync(Current("shared")));
                    Assert.True(BrowserExtensionService.LoadSavedStates()["shared"].RemovalPending);
                    Assert.DoesNotContain(await profile.GetBrowserExtensionsAsync(), x => x.Id == replacementId);
                    Assert.Equal(replacement, File.ReadAllBytes(manifest));
                    foreach (var window in new[] { first, second })
                        Assert.Same(Icon(window, "other"), Assert.Single(window.ExtensionsPanel.Children.OfType<Button>()));
                }
                await service.InstallIntoProfileAsync(profile);
                Assert.False(Directory.Exists(Path.Combine(root, "shared")));
                Assert.False(BrowserExtensionService.LoadSavedStates().ContainsKey("shared"));
            }

            Assert.Equal(otherId, Current("other").InstalledExtensionId);
            Assert.True(Assert.Single(await profile.GetBrowserExtensionsAsync(), x => x.Id == otherId).IsEnabled);
            Assert.Equal(otherId, BrowserExtensionService.LoadSavedStates()["other"].ExtensionId);
            Assert.Equal(otherBytes, File.ReadAllBytes(otherPath));

            async Task CheckBoth(bool enabled)
            {
                var current = Current("shared");
                Assert.Equal(enabled, current.IsEnabled);
                Assert.Equal(enabled, BrowserExtensionService.LoadSavedStates()["shared"].IsEnabled);
                Assert.Equal(enabled, Assert.Single(await profile.GetBrowserExtensionsAsync(), x => x.Id == current.InstalledExtensionId).IsEnabled);
                foreach (var window in new[] { first, second })
                {
                    var icon = Icon(window, "shared");
                    CheckState(icon, enabled);
                    Assert.Same(current, icon.Tag);
                    CheckState(Icon(window, "other"), true);
                }
            }
        }
        finally
        {
            if (second.IsVisible) second.Close();
            if (first.IsVisible) first.Close();
        }

        BrowserWindow Create(int number) => new(number, new DownloadItem { OriginalUrl = url, HosterName = "Example" })
            { ShowInTaskbar = false, ShowActivated = false };

        void WriteExtension(string folder, string name)
        {
            string path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
            File.WriteAllText(Path.Combine(path, "manifest.json"),
                $$"""{"manifest_version":3,"name":"{{name}}","version":"1.0","options_page":"options.html","action":{"default_popup":"popup.html"} }""");
            foreach (string page in new[] { "popup.html", "options.html" })
                File.WriteAllText(Path.Combine(path, page), "<!doctype html><title>Example</title><p>Example</p>");
        }

        static Button Icon(BrowserWindow window, string name) =>
            window.ExtensionsPanel.Children.OfType<Button>().Single(b => ((BrowserExtensionInfo)b.Tag).FolderName == name);

        static MenuItem Menu(Button button, string action) =>
            button.ContextMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, Loc.Get("Browser_Extension" + action)));

        static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        static void CheckState(Button button, bool enabled)
        {
            var ext = Assert.IsType<BrowserExtensionInfo>(button.Tag);
            Assert.Equal(enabled ? 1 : 0.35, button.Opacity);
            Assert.Equal(enabled, ext.IsEnabled);
            Assert.Equal(enabled ? ext.Name + "\n" + Loc.Get("Browser_ExtensionTooltipHint")
                : ext.Name + " " + Loc.Get("Browser_ExtensionDisabled"), button.ToolTip);
            var headers = button.ContextMenu.Items.OfType<MenuItem>().Select(m => (string)m.Header).ToArray();
            Assert.Contains(Loc.Get(enabled ? "Browser_ExtensionDisable" : "Browser_ExtensionEnable"), headers);
            Assert.DoesNotContain(Loc.Get(enabled ? "Browser_ExtensionEnable" : "Browser_ExtensionDisable"), headers);
            Assert.Equal(enabled, headers.Contains(ext.Name));
            Assert.Equal(enabled, headers.Contains(Loc.Get("Browser_ExtensionOptions")));
        }

        static async Task<ExtensionOptionsWindow> OpenPage(BrowserWindow window, string target)
        {
            await UntilAsync(() => window.OwnedWindows.OfType<ExtensionOptionsWindow>()
                .Any(w => w.IsVisible && w.WebView.CoreWebView2?.Source == target));
            return Assert.Single(window.OwnedWindows.OfType<ExtensionOptionsWindow>());
        }
    }
}
