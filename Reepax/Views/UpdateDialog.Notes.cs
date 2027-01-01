using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Reepax.Services;
using Reepax.Services.Storage;

namespace Reepax.Views;

public partial class UpdateDialog
{
    private WebView2? _notes;

    private async Task ShowPublishedNotesAsync(string html)
    {
        if (_notes != null) return;
        try
        {
            // Keep the text viewer available while the isolated renderer starts.
            var view = new WebView2 { Visibility = Visibility.Hidden };
            _notes = view;
            NotesHost.Children.Add(view);
            var environment = await CoreWebView2Environment.CreateAsync(null,
                Path.Combine(SettingsService.AppDataDirectory, "ReleaseNotes"));
            if (_notes != view) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await view.EnsureCoreWebView2Async(environment, options);
            if (_notes != view) return;

            view.AllowExternalDrop = false;
            var core = view.CoreWebView2;
            core.Settings.IsScriptEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
                e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) OpenNotesLink(e.Uri);
            };
            ulong? documentNavigation = null;
            core.NavigationStarting += (_, e) =>
            {
                // NavigateToString reports a data URI on some runtimes and about:blank on others.
                if (documentNavigation == null && !e.IsUserInitiated &&
                    (e.Uri == "about:blank" || e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase)))
                {
                    documentNavigation = e.NavigationId;
                    return;
                }
                if (e.Uri.StartsWith("about:blank#", StringComparison.Ordinal)) return;
                e.Cancel = true;
                if (e.IsUserInitiated) OpenNotesLink(e.Uri);
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (_notes != view || e.NavigationId != documentNavigation || !e.IsSuccess) return;
                ReleaseNotesLineIndicator.Visibility = Visibility.Collapsed;
                ChangelogViewer.Visibility = Visibility.Collapsed;
                view.Visibility = Visibility.Visible;
            };
            core.ProcessFailed += (_, _) => Dispatcher.InvokeAsync(DisposeNotes);
            core.NavigateToString(NotesDocument(html, ThemeService.Instance.IsDarkMode));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[UpdateDialog] Using text release notes: " + ex.GetType().Name);
            DisposeNotes();
        }
    }

    private void DisposeNotes()
    {
        if (_notes is not { } view) return;
        _notes = null;
        NotesHost.Children.Remove(view);
        view.Dispose();
        ChangelogViewer.Visibility = Visibility.Visible;
    }

    internal static bool IsWebLink(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" &&
        link.Host.Length != 0 && link.UserInfo.Length == 0;

    private static void OpenNotesLink(string address)
    {
        if (!IsWebLink(address)) return;
        try { Process.Start(new ProcessStartInfo(new Uri(address).AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { AppLogger.Warn("[UpdateDialog] Cannot open the release link", ex); }
    }

    private static string NotesDocument(string html, bool dark)
    {
        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
        return $$"""
            <!doctype html>
            <html class="{{(dark ? "dark" : "light")}}">
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-{{nonce}}'; base-uri 'none'; form-action 'none'">
            <meta name="referrer" content="no-referrer">
            <style nonce="{{nonce}}">
            .light { color-scheme:light; --text:#1f2328; --bg:#fff; --subtle:#f6f8fa; --rule:#d1d9e0; --link:#0969da; --muted:#59636e }
            .dark { color-scheme:dark; --text:#f0f6fc; --bg:#0d1117; --subtle:#151b23; --rule:#3d444d; --link:#4493f8; --muted:#9198a1 }
            body { margin:0; padding:16px; background:var(--bg); color:var(--text); overflow-wrap:anywhere;
                   font:16px/1.5 "Segoe UI",sans-serif,"Segoe UI Emoji","Segoe UI Symbol" }
            main>:first-child { margin-top:0 } main>:last-child { margin-bottom:0 }
            h1,h2,h3,h4,h5,h6 { margin:24px 0 16px; font-weight:600; line-height:1.25 }
            h1,h2 { padding-bottom:.3em; border-bottom:1px solid var(--rule) }
            h1 { font-size:2em } h2 { font-size:1.5em } h3 { font-size:1.25em } h4 { font-size:1em }
            strong,b,th { font-weight:600 } a { color:var(--link); text-underline-offset:.2em }
            p,ul,ol,table,pre,blockquote,details { margin:0 0 16px }
            ul,ol { padding-left:2em } li+li { margin-top:.25em } li>ul,li>ol { margin:0 }
            .task-list-item { list-style:none } .task-list-item input { margin-left:-1.5em }
            table { display:block; border-collapse:collapse; max-width:100%; overflow:auto; overflow-wrap:normal }
            td,th { padding:6px 13px; border:1px solid var(--rule) }
            tr:nth-child(even),pre,code,tt { background:var(--subtle) }
            code,tt { padding:.2em .4em; font-size:85% } pre { padding:16px; overflow:auto }
            pre code { padding:0; font-size:inherit } summary { cursor:pointer }
            blockquote,.markdown-alert { padding:0 1em; margin:0 0 16px; border-left:.25em solid var(--rule); color:var(--muted) }
            .markdown-alert { border-color:var(--link); color:inherit }
            .markdown-alert-title { color:var(--link); font-weight:600 }
            hr { height:4px; background:var(--rule); margin:24px 0; border:0 }
            g-emoji { font-family:"Segoe UI Emoji"; font-size:1em } svg { fill:currentColor; vertical-align:text-bottom }
            </style>
            <main>{{html}}</main></html>
            """;
    }
}
