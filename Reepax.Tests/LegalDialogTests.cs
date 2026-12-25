using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Reepax.Services;
using Reepax.Services.Settings;
using Reepax.ViewModels;
using Reepax.Views;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData("en", ThemeCatalog.DefaultId)]
    [InlineData("de", ThemeCatalog.MacOSId)]
    public void LegalDocuments_OpenFromAboutInSelectedLanguage(string language, string theme)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var model = new MainViewModel();
            var previousLanguage = model.SelectedLanguage;
            var previousCategory = model.SelectedSettingsCategory;
            var previousTheme = ThemeService.Instance.CurrentTheme.Id;
            var shutdownMode = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var host = new Window { Width = 900, Height = 720, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                bool german = language == "de";
                model.SelectedLanguage = language;
                ThemeService.Instance.SelectTheme(theme, save: false);
                model.SelectedSettingsCategory = SettingsCategory.About;
                var view = new SettingsView { DataContext = model };
                host.Content = view;
                host.Show();
                RenderSettings(view, "LegalAbout-" + language);
                view.SettingsContentScrollViewer.ScrollToEnd();
                RenderSettings(view, "LegalAbout-" + language);
                var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
                CheckDialog("License", dialog =>
                {
                    Assert.Contains(german ? "Inoffizielle deutsche Übersetzung" : "MIT License", dialog.DocumentText.Text);
                    Assert.Equal(german, dialog.Sections.IsVisible);
                    if (german) SwitchTo(dialog, 1);
                    Assert.Equal(File.ReadAllText(Path.Combine(root, "LICENSE")), dialog.DocumentText.Text, ignoreLineEndingDifferences: true);
                });
                CheckDialog("Disclaimer", dialog =>
                {
                    Assert.Contains(german ? "Haftungsausschluss" : "Warranty and liability", ReadOverview(dialog));
                    if (german) SwitchTo(dialog, 1);
                    Assert.Contains("Files and external services", ReadOverview(dialog));
                });
                CheckDialog("ThirdParty", dialog =>
                {
                    string overview = ReadOverview(dialog);
                    Assert.Contains(german ? "Audiodateien" : "Audio files", overview);
                    Assert.Contains("SharpCompress", overview);
                    Assert.Contains("React Bits", overview);
                    SwitchTo(dialog, 1);
                    Assert.True(dialog.SearchPanel.IsVisible);
                    Assert.Equal(File.ReadAllText(Path.Combine(root, "legal", "THIRD_PARTY_NOTICES.txt")), dialog.DocumentText.Text, ignoreLineEndingDifferences: true);
                    Assert.True(dialog.Search.Focus());
                    dialog.Search.Text = "copyright";
                    Assert.True(dialog.Next.IsEnabled);
                    int first = dialog.DocumentText.SelectionStart;
                    dialog.Search.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!, 0, Key.Enter)
                    {
                        RoutedEvent = Keyboard.PreviewKeyDownEvent
                    });
                    Assert.True(dialog.DocumentText.SelectionStart > first);
                    dialog.Previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(first, dialog.DocumentText.SelectionStart);
                    dialog.Search.Text = "react bits";
                    Assert.Equal("React Bits", dialog.DocumentText.SelectedText, ignoreCase: true);
                    Capture(dialog, "Search");
                    var match = dialog.DocumentText.GetRectFromCharacterIndex(dialog.DocumentText.SelectionStart);
                    Assert.InRange(match.Top, 0, dialog.DocumentText.ActualHeight - match.Height);
                    dialog.Search.Text = "absent-test-string";
                    Assert.Equal(german ? "Kein Treffer" : "No match", dialog.MatchCount.Text);
                    SwitchTo(dialog, 2);
                    Assert.Empty(dialog.Search.Text);
                    Assert.Equal(File.ReadAllText(Path.Combine(root, "legal", "SHARPCOMPRESS_NOTICES.txt")), dialog.DocumentText.Text, ignoreLineEndingDifferences: true);
                    SwitchTo(dialog, 0);
                    Assert.False(dialog.SearchPanel.IsVisible);
                    Assert.Equal(overview, ReadOverview(dialog));
                    dialog.Width = dialog.MinWidth;
                    Capture(dialog, "Narrow");
                    Assert.All(dialog.Sections.Children.OfType<RadioButton>(), tab =>
                        Assert.True(tab.TranslatePoint(new Point(tab.ActualWidth, 0), dialog).X <= dialog.ActualWidth));
                });

                void Capture(LegalDialog dialog, string page)
                {
                    dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    SaveSettingsPreview(dialog, "Legal" + page + "-" + language, (int)dialog.ActualWidth, (int)dialog.ActualHeight);
                }

                void CheckDialog(string page, Action<LegalDialog> check)
                {
                    var button = Assert.IsType<Button>(view.FindName(page + "Button"));
                    Assert.True(button.IsVisible);
                    Assert.Contains(view.SettingsSearchEntries, entry => entry.Key == "About_Links_" + page);
                    var inspection = host.Dispatcher.InvokeAsync(() =>
                    {
                        var dialog = Assert.Single(host.OwnedWindows.OfType<LegalDialog>());
                        try
                        {
                            Assert.Equal(AutomationProperties.GetName(button), dialog.Title);
                            Capture(dialog, page);
                            check(dialog);
                        }
                        finally { dialog.Close(); }
                    }, DispatcherPriority.ApplicationIdle);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(inspection.Task.IsCompleted);
                    inspection.Task.GetAwaiter().GetResult();
                }
            }
            finally
            {
                host.Close();
                model.SelectedSettingsCategory = previousCategory;
                model.SelectedLanguage = previousLanguage;
                ThemeService.Instance.SelectTheme(previousTheme, save: false);
                Application.Current.ShutdownMode = shutdownMode;
            }
        });

        static void SwitchTo(LegalDialog dialog, int index)
        {
            ((RadioButton)dialog.Sections.Children[index]).IsChecked = true;
            dialog.UpdateLayout();
        }

        static string ReadOverview(LegalDialog dialog)
        {
            Assert.True(dialog.Overview.IsVisible);
            var document = dialog.Overview.Document;
            return new TextRange(document.ContentStart, document.ContentEnd).Text;
        }
    }
}
