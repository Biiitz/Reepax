using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Reepax.Services;
using Reepax.Services.Localization;
using Reepax.Services.Update;

namespace Reepax.Views;

internal enum LegalPage { License, ThirdParty, Disclaimer }

public partial class LegalDialog : Window
{
    private readonly List<int> _matches = new();
    private int _match;

    internal LegalDialog(LegalPage page)
    {
        InitializeComponent();
        Title = page switch
        {
            LegalPage.License => Loc.Get("About_Links_License"),
            LegalPage.ThirdParty => Loc.Get("About_Links_ThirdParty"),
            LegalPage.Disclaimer => Loc.Get("About_Links_Disclaimer"),
            _ => throw new ArgumentOutOfRangeException(nameof(page))
        };
        ThemeService.ApplyDarkTitleBar(this, ThemeService.Instance.IsDarkMode);

        bool german = LocalizationService.Instance.CurrentLanguage == "de";
        if (page == LegalPage.ThirdParty)
        {
            AddSection(Loc.Get("Legal_Overview"), "THIRD_PARTY_LICENSES.md", german);
            AddSection(Loc.Get("Legal_Notices"), "THIRD_PARTY_NOTICES.txt");
            AddSection("SharpCompress", "SHARPCOMPRESS_NOTICES.txt");
        }
        else
        {
            string file = page == LegalPage.License ? "LICENSE" : "DISCLAIMER.md";
            if (german) AddSection(Loc.Get("Legal_Translation"), file, true);
            AddSection(Loc.Get("Legal_Original"), file);
        }

        if (Sections.Children.Count == 1) Sections.Visibility = Visibility.Collapsed;
        ((RadioButton)Sections.Children[0]).IsChecked = true;
    }

    private void AddSection(string label, string file, bool german = false)
    {
        var tab = new RadioButton { Content = label, Style = (Style)FindResource("LegalTab") };
        tab.Checked += (_, _) => ShowDocument(file, german);
        Sections.Children.Add(tab);
    }

    private void ShowDocument(string file, bool german)
    {
        string resource = (german ? "Reepax.Legal.de." : "Reepax.Legal.") + file;
        using var stream = typeof(LegalDialog).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException(resource);
        using var reader = new StreamReader(stream);
        string text = reader.ReadToEnd();

        Search.Clear();
        bool markdown = file.EndsWith(".md", StringComparison.Ordinal);
        Overview.Visibility = markdown ? Visibility.Visible : Visibility.Collapsed;
        DocumentText.Visibility = markdown ? Visibility.Collapsed : Visibility.Visible;
        SearchPanel.Visibility = file.EndsWith(".txt", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        Previous.IsEnabled = Next.IsEnabled = false;
        if (markdown)
        {
            // The repository documents use centered HTML headings and repository-relative links.
            text = Regex.Replace(text, @"<h1 align=""center"">(.+?)</h1>", "# $1");
            text = Regex.Replace(text, @"<h2 align=""center"">(.+?)</h2>", "## $1");
            text = Regex.Replace(text, @"\[([^\]]+)\]\((?!https?://)[^)]+\)", "$1");
            Overview.Document = MarkdownDocumentRenderer.CreateFlowDocument(text);
            Overview.Document.PagePadding = new Thickness(14, 10, 14, 14);
            Overview.Document.FontSize = 13;
            Overview.Document.TextAlignment = TextAlignment.Left;
        }
        else
        {
            DocumentText.Text = text;
            DocumentText.ScrollToHome();
            if (IsLoaded && SearchPanel.IsVisible) DocumentText.Focus();
        }
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        string query = Search.Text;
        Placeholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _matches.Clear();
        string text = DocumentText.Text;
        if (query.Length > 0)
        {
            for (int start = 0; start < text.Length;)
            {
                int index = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                _matches.Add(index);
                start = index + query.Length;
            }
        }

        Previous.IsEnabled = Next.IsEnabled = _matches.Count > 1;
        if (_matches.Count == 0)
        {
            DocumentText.SelectionLength = 0;
            MatchCount.Text = query.Length == 0 ? "" : Loc.Get("Legal_NoMatch");
            return;
        }
        SelectMatch(0);
    }

    private void SelectMatch(int index)
    {
        if (_matches.Count == 0) return;
        _match = (index + _matches.Count) % _matches.Count;
        MatchCount.Text = $"{_match + 1} / {_matches.Count}";
        int offset = _matches[_match];
        DocumentText.Select(offset, Search.Text.Length);
        var match = DocumentText.GetRectFromCharacterIndex(offset);
        if (!match.IsEmpty)
            DocumentText.ScrollToVerticalOffset(DocumentText.VerticalOffset + match.Top - DocumentText.ViewportHeight / 3);
    }

    private void FindNext(object sender, RoutedEventArgs e) => SelectMatch(_match + 1);
    private void FindPrevious(object sender, RoutedEventArgs e) => SelectMatch(_match - 1);

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && SearchPanel.IsVisible)
        {
            Search.Focus();
            Search.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Search.IsKeyboardFocused)
        {
            SelectMatch(_match + (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1));
            e.Handled = true;
        }
    }
}
