using System;
using System.Threading;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using System.Windows.Threading;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

[Trait("Category", "UI")]
public partial class DialogUiTests
{
    private static Dispatcher? _staDispatcher;
    private static readonly object _staLock = new();

    private static void RunInSta(Action action)
    {
        lock (_staLock)
        {
            if (_staDispatcher == null || _staDispatcher.Thread?.IsAlive != true)
            {
                using var readyEvent = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    _staDispatcher = Dispatcher.CurrentDispatcher;
                    readyEvent.Set();
                    Dispatcher.Run();
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                readyEvent.Wait();
            }

            Exception? caughtEx = null;
            _staDispatcher!.Invoke(() =>
            {
                try
                {
                    var app = Application.Current ?? new Application();
                    if (!app.Resources.Contains("IconShield"))
                    {
                        var uri = new Uri("pack://application:,,,/Reepax;component/Themes/VectorIcons.xaml", UriKind.RelativeOrAbsolute);
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = uri });
                    }

                    action();
                }
                catch (Exception ex)
                {
                    caughtEx = ex;
                }
            });

            if (caughtEx != null)
            {
                throw new AggregateException(caughtEx);
            }
        }
    }

    [Fact]
    public void AddLinksDialog_NewPackage_SyncsExtractionDefaultsAndDetectsNames()
    {
        RunInSta(() =>
        {
            var dialog = new AddLinksDialog("https://rapidgator.net/file/12345/Example.App.Update.v2.12-Release.rar");

            // Verify auto-detected update package name
            Assert.False(string.IsNullOrWhiteSpace(dialog.PackageNameTextBox.Text));
            Assert.Contains("Example App", dialog.PackageNameTextBox.Text);

            // User typing custom package name
            dialog.PackageNameTextBox.Text = "ExampleApp";
            Assert.Equal("ExampleApp", dialog.PackageNameTextBox.Text);

            // Enable AutoExtract first
            dialog.AutoExtractCheckBox.IsChecked = true;
            Assert.True(dialog.AutoExtractCheckBox.IsChecked);
            Assert.True(dialog.DeleteArchivesCheckBox.IsEnabled);
            Assert.True(dialog.RecycleArchivesCheckBox.IsEnabled);

            // Verify checkbox mutual exclusivity:
            // Check DeleteArchives
            dialog.DeleteArchivesCheckBox.IsChecked = true;
            Assert.True(dialog.DeleteArchivesCheckBox.IsChecked);
            Assert.False(dialog.RecycleArchivesCheckBox.IsChecked);

            // Check RecycleArchives -> DeleteArchives should be unchecked
            dialog.RecycleArchivesCheckBox.IsChecked = true;
            Assert.True(dialog.RecycleArchivesCheckBox.IsChecked);
            Assert.False(dialog.DeleteArchivesCheckBox.IsChecked);

            // Unchecking AutoExtract should disable child extraction checkboxes and clear them
            dialog.AutoExtractCheckBox.IsChecked = false;
            Assert.False(dialog.AutoExtractCheckBox.IsChecked);
            Assert.False(dialog.DeleteArchivesCheckBox.IsEnabled);
            Assert.False(dialog.RecycleArchivesCheckBox.IsEnabled);
            Assert.False(dialog.DeleteArchivesCheckBox.IsChecked);
            Assert.False(dialog.RecycleArchivesCheckBox.IsChecked);
        });
    }

    [Fact]
    public void PasswordInput_EnterCannotResubmitAnExistingPassword()
    {
        RunInSta(() =>
        {
            var settings = SettingsService.Instance.Settings;
            var previousPasswords = settings.ExtractionPasswords;
            var previousStatistics = settings.ArchivePasswordStatistics;
            settings.ExtractionPasswords = new();
            settings.ArchivePasswordStatistics = new();
            var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Reepax"));
            var application = XDocument.Load(Path.Combine(project, "App.xaml"));
            var resources = new XElement(application.Descendants().First(element => element.Name.LocalName == "ResourceDictionary"));
            foreach (var element in resources.DescendantsAndSelf())
            {
                if (element.Name.NamespaceName.StartsWith("clr-namespace:") && !element.Name.NamespaceName.Contains(";assembly="))
                    element.Name = XName.Get(element.Name.LocalName, element.Name.NamespaceName + ";assembly=Reepax");
                if (element.Attribute("Source") is { } source)
                    source.Value = "pack://application:,,,/Reepax;component/" + source.Value;
            }
            foreach (var attribute in application.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                resources.SetAttributeValue(attribute.Name, attribute.Value.StartsWith("clr-namespace:")
                    ? attribute.Value + ";assembly=Reepax" : attribute.Value);
            var dictionary = (ResourceDictionary)XamlReader.Parse(resources.ToString());
            Application.Current.Resources.MergedDictionaries.Add(dictionary);
            try
            {
                var vm = new MainViewModel();
                var view = new SettingsView { DataContext = vm };
                using var source = new HwndSource(new HwndSourceParameters("PasswordInputProbe")
                {
                    Width = 600, Height = 400, PositionX = -32000, PositionY = -32000,
                    WindowStyle = unchecked((int)0x80000000)
                });
                void PressEnter() => view.NewArchivePasswordTextBox.RaiseEvent(new KeyEventArgs(
                    Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                vm.NewArchivePasswordInput = "KnownKey";
                PressEnter();
                Assert.Single(vm.ArchivePasswordEntries);
                vm.NewArchivePasswordInput = "KnownKey";
                PressEnter();
                Assert.Single(vm.ArchivePasswordEntries);
                Assert.Equal("KnownKey", vm.NewArchivePasswordInput);
                Assert.False(vm.AddArchivePasswordCommand.CanExecute(null));
                view.DataContext = null;
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                settings.ExtractionPasswords = previousPasswords;
                settings.ArchivePasswordStatistics = previousStatistics;
            }
        });
    }

    [Theory]
    [InlineData("Project.Alpha.part01.rar")]
    [InlineData("Project.Alpha.7z.001")]
    public void AddLinksDialog_AutomaticNameTracksLinksWithoutBecomingCustom(string fileName)
    {
        RunInSta(() =>
        {
            var dialog = new AddLinksDialog("https://example.invalid/" + fileName);
            Assert.Equal("Project Alpha", dialog.PackageNameTextBox.Text);
            Assert.Empty(dialog.CustomPackageName);
            dialog.LinksTextBox.Text = "https://example.invalid/Project.Beta.Update.v2.0.zip";
            Assert.Contains("Project Beta", dialog.PackageNameTextBox.Text);
            dialog.LinksTextBox.Text = "https://example.invalid/Project.Gamma.zip";
            Assert.Equal("Project Gamma", dialog.PackageNameTextBox.Text);
            dialog.LinksTextBox.Clear();
            Assert.Empty(dialog.PackageNameTextBox.Text);
        });
    }

    [Fact]
    public void AddLinksDialog_ManualNameSurvivesLinkChangesAndCanReturnToAutomaticNaming()
    {
        RunInSta(() =>
        {
            var dialog = new AddLinksDialog("https://example.invalid/Project.Alpha.zip");
            dialog.PackageNameTextBox.Text = "My Collection";
            dialog.LinksTextBox.Text = "https://example.invalid/Project.Beta.zip";
            Assert.Equal("My Collection", dialog.PackageNameTextBox.Text);
            Assert.Equal("My Collection", dialog.CustomPackageName);
            dialog.PackageNameTextBox.Clear();
            dialog.LinksTextBox.Text = "https://example.invalid/Project.Gamma.zip";
            Assert.Equal("Project Gamma", dialog.PackageNameTextBox.Text);
            Assert.Empty(dialog.CustomPackageName);
        });
    }

    [Theory]
    [InlineData("<html><body>Selection only</body></html>", "UnicodeText",
        "https://example.invalid/payload.zip", "https://example.invalid/payload.zip")]
    [InlineData("<a href=\"https://example.invalid/target.zip\">Open file</a>", "UnicodeText",
        "https://example.invalid/display.zip", "https://example.invalid/target.zip")]
    [InlineData(null, "UniformResourceLocatorW",
        "https://example.invalid/payload.zip", "https://example.invalid/payload.zip")]
    [InlineData(null, "UniformResourceLocator",
        "https://example.invalid/payload.zip", "https://example.invalid/payload.zip")]
    [InlineData(null, "text/x-moz-url",
        "https://example.invalid/payload.zip\nExample file", "https://example.invalid/payload.zip")]
    [InlineData(null, "UnicodeText", "Example collection\r\nhttps://example.invalid/payload.zip",
        "Example collection\r\nhttps://example.invalid/payload.zip")]
    [InlineData(null, "UnicodeText", "<a href=\"https://example.invalid/target.zip\">Download</a>",
        "https://example.invalid/target.zip")]
    [InlineData(null, "Text", "Example text", "Example text")]
    [InlineData("<html><body>Selection only</body></html>", null, null, null)]
    [InlineData(null, null, null, null)]
    public void AddLinksDialog_PasteClipboard_PrefersLinkFormatsAndPreservesPlainInput(
        string? html, string? format, string? value, string? expected)
    {
        RunInSta(() =>
        {
            const string initial = "https://example.invalid/existing.zip";
            var application = Application.Current;
            var shutdownMode = application.ShutdownMode;
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            AddLinksDialog? dialog = null;
            try
            {
                var data = new DataObject();
                if (html != null) data.SetData(DataFormats.Html, html, autoConvert: false);
                if (format != null) data.SetData(format, value!, autoConvert: false);
                if (format is "UniformResourceLocatorW" or "UniformResourceLocator" or "text/x-moz-url")
                    data.SetData(DataFormats.UnicodeText, "https://example.invalid/display.zip", autoConvert: false);
                int reads = 0;
                dialog = new AddLinksDialog(initial, null, false, () =>
                {
                    reads++;
                    return data;
                });

                if (format != null)
                {
                    const string before = "Before\r\n", after = "\r\nAfter";
                    dialog.LinksTextBox.Text = before + initial + after;
                    dialog.LinksTextBox.Select(before.Length, initial.Length);
                    PasteSelection(dialog, data, format == DataFormats.Text ? DataFormats.Text : DataFormats.UnicodeText);
                    Assert.Equal(before + expected + after, dialog.LinksTextBox.Text);
                }

                dialog.PasteFromClipboardButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(expected ?? initial, dialog.LinksTextBox.Text);
                Assert.Equal(1, reads);
            }
            finally
            {
                dialog?.Close();
                application.ShutdownMode = shutdownMode;
            }
        });
    }

    private static void PasteSelection(AddLinksDialog dialog, DataObject data, string? format = null)
    {
        // Use the routed paste event and its selected format without changing the system clipboard.
        var paste = new DataObjectPastingEventArgs(data, isDragDrop: false, format ?? DataFormats.UnicodeText);
        dialog.LinksTextBox.RaiseEvent(paste);
        Assert.False(paste.CommandCancelled);
        dialog.LinksTextBox.SelectedText = Assert.IsType<string>(paste.DataObject.GetData(paste.FormatToApply));
    }

    [Theory]
    [InlineData("paste")]
    [InlineData("button")]
    [InlineData("prefill")]
    public void AddLinksDialog_ClipboardHeadingsGroupFilesUnlessNamedExplicitly(string route)
    {
        RunInSta(() =>
        {
            const string first = "https://example.invalid/one.zip", second = "https://example.invalid/two.zip";
            string input = string.Join(Environment.NewLine, "North Collection", first, "South Collection", second);
            var data = new DataObject(DataFormats.UnicodeText, input);
            var dialog = new AddLinksDialog(route == "prefill" ? null : "Replace", null, false, () => data);
            if (route == "paste")
            {
                dialog.LinksTextBox.SelectAll();
                PasteSelection(dialog, data);
            }
            else if (route == "button")
                dialog.PasteFromClipboardButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var links = LinkExtractor.ExtractLinks(dialog.LinksTextBox.Text);
            var packages = PackageGrouper.GroupLinksIntoPackages(links, Path.GetTempPath(), dialog.CustomPackageName);
            Assert.Collection(packages,
                north => Assert.Equal(("North Collection", first), (north.Name, Assert.Single(north.Items).OriginalUrl)),
                south => Assert.Equal(("South Collection", second), (south.Name, Assert.Single(south.Items).OriginalUrl)));
            Assert.Equal(input, dialog.LinksTextBox.Text);
            dialog.PackageNameTextBox.Text = "Shared Collection";
            var combined = Assert.Single(PackageGrouper.GroupLinksIntoPackages(links, Path.GetTempPath(), dialog.CustomPackageName));
            Assert.Equal("Shared Collection", combined.Name);
            Assert.Equal(new[] { first, second }, combined.Items.Select(item => item.OriginalUrl));
        });
    }

    [Fact]
    public void AddLinksDialog_PrefillIgnoresUnrelatedClipboardText()
    {
        RunInSta(() =>
        {
            var data = new DataObject(DataFormats.UnicodeText, "Unrelated notes");
            var dialog = new AddLinksDialog(null, null, false, () => data);
            Assert.Empty(dialog.LinksTextBox.Text);
        });
    }

    [Fact]
    public async Task AddLinksDialog_SavingPastedMixedLinksKeepsBothExistingItems()
    {
        const string input = "https://example.invalid/archive.zip\r\nhttps://example.invalid/abruf/42";
        var model = new MainViewModel();
        var root = Directory.CreateTempSubdirectory("PasteLinks_");
        var package = PackageGrouper.CreatePackage("Existing", LinkExtractor.ExtractLinks(input, fileHostersOnly: false), root.FullName);
        var original = package.Items.ToArray();
        Assert.Equal(2, original.Length);
        model.Packages.Add(package);
        try
        {
            string pasted = string.Empty;
            RunInSta(() =>
            {
                var editor = new AddLinksDialog(package);
                editor.LinksTextBox.SelectAll();
                PasteSelection(editor, new DataObject(DataFormats.UnicodeText, input));
                pasted = editor.LinksTextBox.Text;
            });

            await model.EditPackageAsync(package, pasted, package.Name, package.SaveDirectory, false, true, false, false);
            Assert.True(package.LowResourceExtraction);
            Assert.Equal(original, package.Items);
            using var storage = new DownloadPersistenceService(Path.Combine(root.FullName, "downloads.json"));
            storage.SaveDownloads([package], sync: true);
            var restored = Assert.Single(storage.LoadDownloads());
            Assert.Equal(original.Select(item => (item.Id, item.OriginalUrl)), restored.Items.Select(item => (item.Id, item.OriginalUrl)));
        }
        finally
        {
            model.Packages.Remove(package);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void AddLinksDialog_EditExistingPackage_PopulatesFieldsAndPreservesSettings()
    {
        RunInSta(() =>
        {
            const string archive = "https://example.invalid/example.zip";
            const string original = "https://example.invalid/abruf/42";
            const string direct = "https://example.invalid/download/42";
            const string other = "https://example.invalid/unrelated";
            var pkg = new DownloadPackage
            {
                Name = "ExistingPackage_v1",
                SaveDirectory = @"C:\Downloads\ExistingPackage_v1",
                AutoExtractArchives = true,
                DeleteArchiveAfterExtraction = true,
                MoveArchiveToRecycleBin = false
            };
            pkg.AddItems([
                new DownloadItem { FileName = "example.zip", OriginalUrl = archive },
                new DownloadItem { FileName = "payload.bin", OriginalUrl = original, DirectDownloadUrl = direct }
            ]);

            var dialog = new AddLinksDialog(pkg);

            Assert.True(dialog.IsEditMode);
            Assert.False(dialog.IsAddingLinksToExisting);
            Assert.Equal(pkg, dialog.EditingPackage);

            // Fields populated from existing package
            Assert.Equal("ExistingPackage_v1", dialog.PackageNameTextBox.Text);
            Assert.Equal(@"C:\Downloads\ExistingPackage_v1", dialog.DownloadPathTextBox.Text);
            Assert.Equal(string.Join(Environment.NewLine, archive, original), dialog.LinksTextBox.Text);
            Assert.True(dialog.AutoExtractCheckBox.IsChecked);
            Assert.True(dialog.DeleteArchivesCheckBox.IsChecked);
            Assert.False(dialog.RecycleArchivesCheckBox.IsChecked);
            AssertCount(2);
            string input = dialog.LinksTextBox.Text;
            dialog.LinksTextBox.SelectAll();
            PasteSelection(dialog, new DataObject(DataFormats.UnicodeText, input));
            Assert.Equal(input, dialog.LinksTextBox.Text);
            AssertCount(2);
            dialog.LinksTextBox.Text = string.Join(Environment.NewLine, archive, "HTTPS://EXAMPLE.INVALID/download/42", other);
            AssertCount(2);
            dialog.LinksTextBox.Text = string.Join(Environment.NewLine, archive, other);
            AssertCount(1);
            dialog.LinksTextBox.Text = string.Join(Environment.NewLine, direct, other);
            AssertCount(2);

            void AssertCount(int count)
            {
                Assert.True(dialog.AddButton.IsEnabled);
                Assert.Equal(Reepax.Services.Localization.Loc.Format("AddLinks_LinksDetectedSummary", count),
                    dialog.ExtractionSummaryText.Text);
            }
        });
    }

    [Fact]
    public void AddLinksDialog_AddLinksToExistingPackage_LocksNameAndPath()
    {
        RunInSta(() =>
        {
            var pkg = new DownloadPackage
            {
                Name = "ExpansionPackage",
                SaveDirectory = @"C:\Downloads\ExpansionPackage"
            };

            var dialog = new AddLinksDialog("https://rapidgator.net/file/222/dlc.zip", pkg, isAddingLinksToExisting: true);

            Assert.True(dialog.IsAddingLinksToExisting);
            Assert.False(dialog.IsEditMode);

            // Controls must be locked to prevent renaming the target package or redirecting its folder
            Assert.Equal("ExpansionPackage", dialog.PackageNameTextBox.Text);
            Assert.False(dialog.PackageNameTextBox.IsEnabled);
            Assert.NotNull(dialog.PackageNameTextBox.ToolTip);

            Assert.Equal(@"C:\Downloads\ExpansionPackage", dialog.DownloadPathTextBox.Text);
            Assert.False(dialog.DownloadPathTextBox.IsEnabled);
            Assert.NotNull(dialog.DownloadPathTextBox.ToolTip);

            Assert.False(dialog.BrowseFolderButton.IsEnabled);
            Assert.NotNull(dialog.BrowseFolderButton.ToolTip);
        });
    }

    [Fact]
    public void AddLinksDialog_CompletedOrExtractedPackage_LocksExtractionSettings()
    {
        RunInSta(() =>
        {
            var pkg = new DownloadPackage
            {
                Name = "FinishedPackage",
                SaveDirectory = @"C:\Downloads\FinishedPackage",
                Status = DownloadStatus.Completed,
                AutoExtractArchives = true
            };

            var dialog = new AddLinksDialog(pkg);

            // Since extraction already finished or package is fully completed, extraction controls are locked
            Assert.False(dialog.AutoExtractCheckBox.IsEnabled);
            Assert.False(dialog.DeleteArchivesCheckBox.IsEnabled);
            Assert.False(dialog.RecycleArchivesCheckBox.IsEnabled);
            Assert.NotNull(dialog.AutoExtractCheckBox.ToolTip);
        });
    }

    [Fact]
    public void PasswordPromptDialog_PasswordTogglingAndReveal()
    {
        RunInSta(() =>
        {
            var dialog = new PasswordPromptDialog("top_secret.7z", retry: true);
            Assert.Equal(Visibility.Visible, dialog.RetryMessage.Visibility);
            Assert.False(dialog.ExtractButton.IsEnabled);

            // Verify archive name chip display
            Assert.Equal("top_secret.7z", dialog.ArchiveNameTextBlock.Text);
            Assert.Equal(Visibility.Visible, dialog.ArchiveNameBorder.Visibility);

            // Type masked password
            dialog.PasswordInputBox.Password = "SuperSecretPassword42";
            Assert.Equal("SuperSecretPassword42", dialog.Password);
            Assert.True(dialog.ExtractButton.IsEnabled);

            // Click reveal button to show plain text
            dialog.RevealButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(Visibility.Visible, dialog.PasswordRevealBox.Visibility);
            Assert.Equal(Visibility.Collapsed, dialog.PasswordInputBox.Visibility);
            Assert.Equal("SuperSecretPassword42", dialog.PasswordRevealBox.Text);
            Assert.Equal("🙈", dialog.RevealIcon.Text);

            // Edit password while revealed
            dialog.PasswordRevealBox.Text = "ModifiedSecretKey99";
            Assert.Equal("ModifiedSecretKey99", dialog.Password);
            dialog.PasswordRevealBox.Text = string.Empty;
            Assert.False(dialog.ExtractButton.IsEnabled);
            dialog.PasswordRevealBox.Text = "ModifiedSecretKey99";
            Assert.True(dialog.ExtractButton.IsEnabled);

            // Click reveal button again to hide password
            dialog.RevealButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(Visibility.Collapsed, dialog.PasswordRevealBox.Visibility);
            Assert.Equal(Visibility.Visible, dialog.PasswordInputBox.Visibility);
            Assert.Equal("ModifiedSecretKey99", dialog.PasswordInputBox.Password);
            Assert.Equal("👁", dialog.RevealIcon.Text);

            // Remember checkbox
            dialog.RememberCheckBox.IsChecked = true;
            Assert.True(dialog.RememberCheckBox.IsChecked);
            Assert.Equal("ModifiedSecretKey99", dialog.Password);
        });
    }

    [Fact]
    public void ConfirmDialog_ShowAndShowWithOption_RespectsOverrideAndRetrievesOption()
    {
        try
        {
            // Override returns true
            ConfirmDialog.ShowDialogOverrideForTesting = () => true;
            bool resultTrue = ConfirmDialog.Show("Delete?", "Are you sure?");
            Assert.True(resultTrue);

            // Override returns false
            ConfirmDialog.ShowDialogOverrideForTesting = () => false;
            bool resultFalse = ConfirmDialog.Show("Delete?", "Are you sure?");
            Assert.False(resultFalse);

            // Test ShowWithOption passing defaultOptionChecked
            ConfirmDialog.ShowDialogOverrideForTesting = () => true;
            bool optResult = ConfirmDialog.ShowWithOption(
                "Delete Files?",
                "Delete files from disk?",
                "Also delete archive",
                out bool isOptionChecked,
                defaultOptionChecked: true);

            Assert.True(optResult);
            Assert.True(isOptionChecked);

            ConfirmDialog.ShowWithOption(
                "Delete Files?",
                "Delete files from disk?",
                "Also delete archive",
                out bool isOptionCheckedFalse,
                defaultOptionChecked: false);

            Assert.False(isOptionCheckedFalse);
        }
        finally
        {
            ConfirmDialog.ShowDialogOverrideForTesting = null;
        }
    }

    [Fact]
    public void ConfirmDialog_FileRemovalDefaultsToRecyclingAndRequiresFileOptIn()
    {
        RunInSta(() =>
        {
            var theme = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Reepax;component/Themes/DarkTheme.xaml")
            };
            Application.Current.Resources.MergedDictionaries.Add(theme);
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var dialog = new ConfirmDialog("Remove", "Remove the selected package?");
                Assert.Equal(Visibility.Collapsed, dialog.FileDeletionOptionsPanel.Visibility);
                dialog.ConfigureFileDeletionOptions("Also remove associated files");
                Assert.Equal(Visibility.Visible, dialog.OptionCheckBox.Visibility);
                Assert.Equal(Visibility.Visible, dialog.FileDeletionOptionsPanel.Visibility);
                Assert.False(dialog.IsOptionChecked);
                Assert.True(dialog.RecycleFilesRadioButton.IsChecked);
                Assert.False(dialog.PermanentlyDeleteFilesRadioButton.IsChecked == true);
                dialog.FileDeletionOptionsPanel.GetBindingExpression(UIElement.IsEnabledProperty)?.UpdateTarget();
                Assert.False(dialog.FileDeletionOptionsPanel.IsEnabled);
                dialog.OptionCheckBox.IsChecked = true;
                dialog.FileDeletionOptionsPanel.GetBindingExpression(UIElement.IsEnabledProperty)?.UpdateTarget();
                Assert.True(dialog.FileDeletionOptionsPanel.IsEnabled);
                dialog.PermanentlyDeleteFilesRadioButton.IsChecked = true;
                Assert.False(dialog.RecycleFilesRadioButton.IsChecked == true);
                Assert.True(dialog.PermanentlyDeleteFilesRadioButton.IsChecked);
                dialog.Close();
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(theme);
                Application.Current.ShutdownMode = shutdownMode;
            }
        });
    }
}
