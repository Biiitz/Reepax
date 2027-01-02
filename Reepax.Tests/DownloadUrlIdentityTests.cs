using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Reepax.Tests;

public sealed class DownloadUrlIdentityTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> InputCases()
    {
        foreach (string route in new[] { "text", "html", "drop-text", "drop-html", "clipboard" })
        {
            yield return new object[] { route, "/Payload.bin", "/payload.bin" };
            yield return new object[] { route, "/payload.bin?token=Ab1", "/payload.bin?token=aB1" };
            yield return new object[] { route, "/payload.bin#KeyAb1", "/payload.bin#KeyaB1" };
        }
    }

    [Theory]
    [MemberData(nameof(InputCases))]
    public void InputRoutes_PreserveDistinctResourcesAndRemoveOnlyDuplicates(string route, string first, string second)
    {
        string a = "https://files.example.invalid" + first;
        string b = "https://files.example.invalid" + second;
        string duplicate = "HTTPS://FILES.EXAMPLE.INVALID" + first;

        Assert.Equal(new[] { a, b }, Extract(route, new[] { a, b, duplicate, a }));
    }

    private static string[] Extract(string route, string[] urls)
    {
        string text = string.Join(Environment.NewLine, urls);
        string html = string.Join("", urls.Select(url => $"<a href=\"{url}\">Download</a>"));
        if (route == "text" || route == "html")
            return LinkExtractor.ExtractLinks(route == "text" ? text : html).Select(link => link.Url).ToArray();
        if (route == "clipboard")
            return ClipboardMonitorService.ExtractLinksFromData(html, text).ToArray();
        var data = new DataObject();
        data.SetData(route == "drop-html" ? DataFormats.Html : DataFormats.UnicodeText,
            route == "drop-html" ? html : text);
        return LinkExtractor.ExtractUrlsFromDataObject(data).ToArray();
    }

    [Theory]
    [InlineData("HTTPS://FILES.EXAMPLE.INVALID/payload.bin?token=Ab1", "https://files.example.invalid/payload.bin?token=Ab1", true)]
    [InlineData("https://files.example.invalid", "https://FILES.EXAMPLE.INVALID/", true)]
    [InlineData("ftp://FILES.EXAMPLE.INVALID/payload.bin", "FTP://files.example.invalid/payload.bin", true)]
    [InlineData("https://files.example.invalid/payload.bin?sig=%2BAb%2F", "https://files.example.invalid/payload.bin?sig=%2BaB%2F", false)]
    [InlineData("https://files.example.invalid/payload.bin?sig=%2BAb%2F", "https://files.example.invalid/payload.bin?sig=%2BAb%2f", false)]
    [InlineData("https://test:Sample@files.example.invalid/payload.bin", "https://test:sample@files.example.invalid/payload.bin", false)]
    [InlineData("https://files.example.invalid:8080/payload.bin", "https://files.example.invalid:8081/payload.bin", false)]
    [InlineData("https://files.example.invalid/payload.bin", "http://files.example.invalid/payload.bin", false)]
    [InlineData("https://files.example.invalid/payload", "https://files.example.invalid/payload/", false)]
    public void UrlComparison_PreservesResourceAndAuthorityBoundaries(string first, string second, bool equivalent)
    {
        var comparer = DownloadUrlComparer.Instance;
        Assert.Equal(equivalent, comparer.Equals(first, second));
        Assert.Equal(equivalent ? 1 : 2, new HashSet<string>(new[] { first, second }, comparer).Count);
        if (equivalent) Assert.Equal(comparer.GetHashCode(first), comparer.GetHashCode(second));
    }

    [Fact]
    public void ClipboardDispatch_DoesNotSuppressAChangedCaseSensitiveResource()
    {
        using var monitor = (ClipboardMonitorService)Activator.CreateInstance(typeof(ClipboardMonitorService), nonPublic: true)!;
        var detected = new List<string[]>();
        monitor.Start(new IntPtr(1), links => { detected.Add(links.ToArray()); return true; });
        string first = "https://files.example.invalid/payload.bin?token=Ab1";
        string second = "https://files.example.invalid/payload.bin?token=aB1";

        monitor.DispatchDetectedLinks(new List<string> { first }, 1);
        monitor.DispatchDetectedLinks(new List<string> { "HTTPS://FILES.EXAMPLE.INVALID/payload.bin?token=Ab1" }, 1);
        monitor.DispatchDetectedLinks(new List<string> { second }, 2);
        monitor.DispatchDetectedLinks(new List<string> { second }, 2);

        Assert.Equal(2, detected.Count);
        Assert.Equal(new[] { first }, detected[0]);
        Assert.Equal(new[] { second }, detected[1]);
    }

    [Fact]
    public async Task ExtractedLocalLinks_RetrieveEachCaseSensitiveResourceByteForByte()
    {
        var originals = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["Payload.bin"] = new byte[] { 2, 3, 5 },
            ["payload.bin"] = new byte[] { 7, 11, 13 },
            ["payload.bin?token=Ab1"] = new byte[] { 17, 19, 23 },
            ["payload.bin?token=aB1"] = new byte[] { 29, 31, 37 }
        };
        await using var source = new PipelineHttpSource(originals);
        using var client = new HttpClient();
        var links = LinkExtractor.ExtractLinks(string.Join("\n", originals.Keys.Select(source.Url)));

        Assert.Equal(originals.Count, links.Count);
        foreach (var pair in originals)
        {
            var link = Assert.Single(links, link => link.Url == source.Url(pair.Key));
            Assert.Equal(pair.Value, await client.GetByteArrayAsync(link.Url));
            Assert.Equal(1, source.Requests[pair.Key]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WebPageExtraction_ImportsUnknownHostZipOnceLikeTextInput(bool anchors)
    {
        var files = new Dictionary<string, byte[]>();
        await using var source = new PipelineHttpSource(files, contentType: _ => "text/html");
        string url = source.Url("sample.zip");
        string navigation = source.Url("help");
        string entry = anchors ? $"<a href=\"{url}\">Download</a>" : url;
        files["page"] = Encoding.UTF8.GetBytes(
            $"<title>Example page</title><a href=\"{navigation}\">Help</a>\n{entry}\n{entry}\n{navigation}");

        Assert.False(HosterInfo.IsKnownHoster(url));
        Assert.True(HosterInfo.IsFileHosterUrl(url));
        var text = Assert.Single(LinkExtractor.ExtractLinks(url, fileHostersOnly: true));
        Assert.Equal("sample.zip", text.RawFileName);

        var result = await WebPageLinkExtractor.ExtractAsync(source.Url("page"));
        Assert.Equal("Example page", result.PageTitle);
        Assert.Equal(2, source.Requests["page"]);
        var link = Assert.Single(result.Links);
        Assert.Equal(url, link.Url);
        Assert.Equal(text.RawFileName, link.RawFileName);
        Assert.Equal(text.Hoster.Domain, link.Hoster.Domain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WebPageExtraction_KeepsHosterLinksAlongsideDirectZipAnchors(bool hosterAnchor)
    {
        var files = new Dictionary<string, byte[]>();
        await using var source = new PipelineHttpSource(files, contentType: _ => "text/html");
        string zip = source.Url("sample.zip?part=Ab1&v=2");
        string other = source.Url("other.7z");
        string host = $"https://dl1.{FastHostResolver.CanonicalDomain}/dl/example";
        string entry = hosterAnchor ? $"<a href=\"{host}\">part.rar</a>" : host;
        files["page"] = Encoding.UTF8.GetBytes(
            $"<a href=\"{System.Net.WebUtility.HtmlEncode(zip)}\">Example.zip</a>\n{zip}\n{entry}\n{other}");

        var result = await WebPageLinkExtractor.ExtractAsync(source.Url("page"));
        Assert.Equal(new[] { zip, host, other }, result.Links.Select(link => link.Url));
        Assert.Equal("Example.zip", result.Links[0].RawFileName);
        Assert.Equal(host, result.Links[1].DirectDownloadUrl);
        Assert.Equal(hosterAnchor ? "part.rar" : "", result.Links[1].RawFileName);
        Assert.Equal("other.7z", result.Links[2].RawFileName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WebPageExtraction_PreservesDistinctLocalLinks(bool anchors)
    {
        var files = new Dictionary<string, byte[]>();
        await using var source = new PipelineHttpSource(files,
            contentType: name => name == "page" ? "text/html" : "application/octet-stream");
        string[] urls = new[] { source.Url("Payload.bin"), source.Url("payload.bin"),
            source.Url("payload.bin?token=Ab1"), source.Url("payload.bin?token=aB1") };
        files["page"] = Encoding.UTF8.GetBytes("<title>Example package</title>" + string.Join("\n",
            urls.Concat(new[] { urls[0] }).Select(url => anchors ? $"<a href=\"{url}\">payload.bin</a>" : url)));
        var localHost = new HosterInfo { Name = "local-fixture", DomainPattern = @"^http://127\.0\.0\.1:" };
        HosterInfo.KnownHosters.Add(localHost);
        try
        {
            var result = await WebPageLinkExtractor.ExtractAsync(source.Url("page"));
            Assert.Equal(urls, result.Links.Select(link => link.Url));
            Assert.Equal(2, source.Requests["page"]);
        }
        finally { HosterInfo.KnownHosters.Remove(localHost); }
    }

    [Theory]
    [InlineData("sample.pdf", "application/pdf", "sample.pdf", true)]
    [InlineData("file.mp4?token=Ab1", "video/mp4", "file.mp4", true)]
    [InlineData("get?token=Ab1", "application/pdf", "downloaded-file.pdf", true)]
    [InlineData("get?token=Ab1", "video/mp4", "downloaded-file.mp4", false)]
    public async Task AddLinksFromText_SingleFileLinksDoNotReadThePayloadBeforeDownloading(
        string route, string mediaType, string fileName, bool supportsHead)
    {
        using var directory = new IsolatedDownloads();
        byte[] payload = [7, 19, 64, 125, 208];
        byte[] digest = MD5.HashData(payload);
        int fullBodies = 0;
        int bodyRequests = 0;
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { [route] = payload },
            writeBody: async (_, _, stream, bytes, token) =>
            {
                if (Interlocked.Increment(ref bodyRequests) == 1 && !supportsHead)
                {
                    // A GET used for classification must complete with the rest of the body withheld.
                    await stream.WriteAsync(bytes[..1], token);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return;
                }
                if (bytes.Length == payload.Length) Interlocked.Increment(ref fullBodies);
                await stream.WriteAsync(bytes, token);
            },
            responseHeaders: new Dictionary<string, string> { ["Content-MD5"] = Convert.ToBase64String(digest) },
            contentType: _ => mediaType, supportsHead: supportsHead);
        using var client = new HttpClient();
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };

        string url = source.Url(route);
        model.AddLinksFromText(url, "Example package", customDownloadDir: directory.Root);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (model.IsBusy)
                await Task.Delay(20, timeout.Token);

        var package = Assert.Single(model.Packages);
        var item = Assert.Single(package.Items);
        await model.ResolvePackageSizesAsync([package]).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, Volatile.Read(ref fullBodies));
        Assert.Equal(url, item.OriginalUrl);
        Assert.Equal(url, item.DirectDownloadUrl);
        Assert.Equal(Path.Combine(directory.Root, "Example package", fileName), item.SaveFilePath);
        Assert.Equal(payload.Length, item.TotalBytes);
        Assert.Equal(Convert.ToHexString(digest), item.ExpectedChecksum, ignoreCase: true);
        Assert.Equal(supportsHead ? 0 : 1, Volatile.Read(ref bodyRequests));

        var engine = new DownloadEngine(client);
        await engine.StartDownloadAsync(item, item.DirectDownloadUrl!, null, null, null, null)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(payload, File.ReadAllBytes(item.SaveFilePath!));
        Assert.Equal(1, Volatile.Read(ref fullBodies));
    }

    [Theory]
    [InlineData("en", true, false)]
    [InlineData("de", true, false)]
    [InlineData("en", false, false)]
    [InlineData("en", true, true)]
    public async Task AddLinksFromText_HtmlPageProgressFollowsTheLanguageAndPreservesLinks(
        string initialLanguage, bool hasLinks, bool automatic)
    {
        const string title = "Fixture & Tools";
        using var directory = new IsolatedDownloads();
        var pageRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new Dictionary<string, byte[]> { ["sample.bin"] = [3, 29, 101] };
        await using var source = new PipelineHttpSource(files,
            writeBody: async (name, _, stream, bytes, token) =>
            {
                if (name == "page")
                {
                    pageRequested.TrySetResult();
                    await releasePage.Task.WaitAsync(token);
                }
                await stream.WriteAsync(bytes, token);
            },
            contentType: name => name == "page" ? "text/html; charset=utf-8" : "application/octet-stream");
        string url = source.Url("sample.bin");
        string html = "<title>Fixture &amp; Tools</title>";
        if (hasLinks) html += $"<a href=\"{url}\">sample.bin</a>";
        files["page"] = Encoding.UTF8.GetBytes(html);
        var hoster = new HosterInfo
        {
            Name = "fixture", DisplayName = "Fixture", DomainPattern = "^" + System.Text.RegularExpressions.Regex.Escape(url) + "$"
        };
        var localization = LocalizationService.Instance;
        var settings = SettingsService.Instance.Settings;
        string previousLanguage = localization.CurrentLanguage;
        string previousSetting = settings.Language;
        HosterInfo.KnownHosters.Add(hoster);
        using var client = new HttpClient();
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };
        var progress = new ConcurrentQueue<string>();
        var pageFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(model.BusyDisplayMessage))
                progress.Enqueue(model.BusyDisplayMessage);
            if (args.PropertyName == nameof(model.BusyMessage) && model.BusyMessage.Length == 0 && !model.IsBusy)
                pageFinished.TrySetResult();
        };
        try
        {
            model.SetLanguage(initialLanguage);
            model.AddLinksFromText(source.Url("page"), customDownloadDir: directory.Root, autoResolveHostLinks: automatic);
            await pageRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(model.IsBusy);
            Assert.Equal(initialLanguage == "en" ? "Loading page" : "Seite wird geladen", model.BusyDisplayMessage);

            string switchedLanguage = initialLanguage == "en" ? "de" : "en";
            model.SetLanguage(switchedLanguage);
            Assert.Equal(switchedLanguage == "en" ? "Loading page" : "Seite wird geladen", model.BusyDisplayMessage);

            releasePage.TrySetResult();
            await pageFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(switchedLanguage == "en"
                ? "Extracting links from “Fixture & Tools”" : "Links aus „Fixture & Tools“ werden extrahiert", progress);
            if (hasLinks)
            {
                var package = Assert.Single(model.Packages);
                await model.ResolvePackageSizesAsync([package]).WaitAsync(TimeSpan.FromSeconds(10));
                var item = Assert.Single(package.Items);
                Assert.Equal(title, package.Name);
                Assert.Equal(automatic, package.AutoResolveHostLinks);
                Assert.Equal(url, item.OriginalUrl);
                Assert.Equal("sample.bin", item.FileName);
                Assert.Equal(3, item.TotalBytes);
                Assert.Contains(switchedLanguage == "en"
                    ? "Resolving direct downloads (1 link(s) found)" : "Direktdownloads werden aufgelöst (1 Link(s) gefunden)", progress);
                Assert.Contains(switchedLanguage == "en"
                    ? "Creating package (1 link(s) found)" : "Paket wird erstellt (1 Link(s) gefunden)", progress);
            }
            else
            {
                Assert.Empty(model.Packages);
                Assert.Equal(Loc.Get("Status_NoValidLinksFound"), model.StatusSummary);
            }
            Assert.False(model.IsBusy);
            Assert.Empty(model.BusyMessage);
            Assert.Equal(2, source.Requests["page"]);
        }
        finally
        {
            releasePage.TrySetResult();
            try
            {
                await pageFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await model.ResolvePackageSizesAsync(model.Packages.ToArray()).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                HosterInfo.KnownHosters.Remove(hoster);
                settings.Language = previousSetting;
                localization.CurrentLanguage = previousLanguage;
            }
        }
    }

    [Theory]
    [InlineData("Example page", "My collection", "My collection", true)]
    [InlineData("Example page", "", "Example page", true)]
    [InlineData("Example page", "   ", "Example page", true)]
    [InlineData("Example page", "My/collection", "My_collection", true)]
    [InlineData("Example update", "My collection", "My collection - Updates", false)]
    [InlineData(null, "My collection", "My collection", true)]
    [InlineData(null, "", "Sample", true)]
    public async Task AddLinksFromText_WebImportKeepsPackageNameAndTargetsAcrossReload(
        string? title, string customName, string expectedName, bool expectedAutomatic)
    {
        using var directory = new IsolatedDownloads();
        bool direct = title == null;
        var files = new Dictionary<string, byte[]> { ["files/Sample.bin"] = [5, 6, 7], ["files/extra.zip"] = [11, 12] };
        await using var source = new PipelineHttpSource(files,
            responseHeaders: direct ? new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=Sample.bin" } : null,
            contentType: name => !direct && name == "page" ? "text/html" : "application/octet-stream");
        string page = source.Url("page");
        string sample = source.Url("files/Sample.bin"), extra = source.Url("files/extra.zip");
        files["page"] = direct ? files["files/Sample.bin"] : Encoding.UTF8.GetBytes(
            $"<title>{title}</title><a href=\"{sample}\">Sample.bin</a><a href=\"{extra}\">extra.zip</a>");
        var hoster = new HosterInfo { Name = "fixture", DisplayName = "Fixture",
            DomainPattern = "^" + System.Text.RegularExpressions.Regex.Escape(source.Url("files/")) };
        string folder = Directory.CreateDirectory(Path.Combine(directory.Root, expectedName)).FullName;
        string occupied = Path.Combine(folder, "Sample.bin");
        byte[] foreign = [31, 41, 59];
        File.WriteAllBytes(occupied, foreign);
        using var client = new HttpClient();
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };
        HosterInfo.KnownHosters.Add(hoster);
        try
        {
            model.AddLinksFromText(page, customName, customDownloadDir: directory.Root, autoResolveHostLinks: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (model.IsBusy) await Task.Delay(20, timeout.Token);
            var package = Assert.Single(model.Packages);
            await model.ResolvePackageSizesAsync([package]).WaitAsync(timeout.Token);
            CheckPackage(package);
            Assert.Equal(Loc.Format("Status_PackageUpdated", expectedName), model.StatusSummary);

            using var storage = new DownloadPersistenceService(Path.Combine(directory.Root, "downloads.json"));
            storage.SaveDownloads(model.Packages, sync: true);
            var restored = Assert.Single(storage.LoadDownloads());
            CheckPackage(restored);
            Assert.Equal(package.Items.Select(item => item.Id), restored.Items.Select(item => item.Id));
            Assert.Equal(foreign, File.ReadAllBytes(occupied));
        }
        finally { HosterInfo.KnownHosters.Remove(hoster); }

        void CheckPackage(DownloadPackage package)
        {
            Assert.Equal(expectedName, package.Name);
            Assert.Equal(folder, package.SaveDirectory);
            Assert.Equal(expectedAutomatic, package.AutoResolveHostLinks);
            Assert.Equal(!direct || customName.Length > 0, package.IsCustomName);
            Assert.Equal(direct ? new[] { page } : new[] { sample, extra }, package.Items.Select(item => item.OriginalUrl));
            Assert.Equal(Path.Combine(folder, "Sample_1.bin"), package.Items[0].SaveFilePath);
            Assert.Equal(3, package.Items[0].TotalBytes);
            if (direct) Assert.Equal(page, package.Items[0].DirectDownloadUrl);
            else
            {
                Assert.Equal(Path.Combine(folder, "extra.zip"), package.Items[1].SaveFilePath);
                Assert.Equal(2, package.Items[1].TotalBytes);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64 * 1024 + 123)]
    public async Task AddLinksFromText_SameFileNamePreservesBothLocalDownloadsAcrossReload(int splitAt)
    {
        using var directory = new IsolatedDownloads();
        byte[] first = Enumerable.Repeat((byte)17, 1024 * 1024).ToArray();
        byte[] second = Enumerable.Repeat((byte)43, 1024 * 1024).ToArray();
        byte[] foreign = [67, 89];
        var fragmentReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prefixReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int prefixLength = 256 * 1024;
        int held = 0;
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]>
        {
            ["one/example.bin"] = first,
            ["two/example.bin"] = second
        }, writeBody: async (name, _, stream, bytes, token) =>
        {
            if (name == "one/example.bin" && Interlocked.Exchange(ref held, 1) == 0)
            {
                if (splitAt > 0)
                {
                    await stream.WriteAsync(bytes[..splitAt], token);
                    await stream.FlushAsync(token);
                    await fragmentReceived.Task.WaitAsync(token);
                }
                await stream.WriteAsync(bytes[splitAt..prefixLength], token);
                await stream.FlushAsync(token);
                await releaseBody.Task.WaitAsync(token);
                await stream.WriteAsync(bytes[prefixLength..], token);
            }
            else await stream.WriteAsync(bytes, token);
        });
        using var client = new HttpClient();
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };
        string packageFolder = Directory.CreateDirectory(Path.Combine(directory.Root, "Example")).FullName;
        string unrelated = Path.Combine(packageFolder, "unrelated.bin");
        File.WriteAllBytes(unrelated, foreign);
        var engine = new DownloadEngine(client) { SequentialProgressInterval = TimeSpan.Zero };
        try
        {
            string url1 = source.Url("one/example.bin"), url2 = source.Url("two/example.bin");
            model.AddLinksFromText(url1 + "\n" + url2, "Example", autoExtractArchives: false, customDownloadDir: directory.Root);
            var package = Assert.Single(model.Packages);
            Assert.Equal(2, package.Items.Count);
            var a = package.Items.Single(item => item.OriginalUrl == url1);
            var b = package.Items.Single(item => item.OriginalUrl == url2);
            Assert.False(string.Equals(a.SaveFilePath, b.SaveFilePath, StringComparison.OrdinalIgnoreCase));
            await model.ResolvePackageSizesAsync([package]);

            // A fragmented response can leave the last block buffered until pause flushes the file.
            engine.DownloadProgressUpdated += item =>
            {
                if (item != a) return;
                if (item.DownloadedBytes == splitAt) fragmentReceived.TrySetResult();
                if (item.DownloadedBytes == prefixLength) prefixReceived.TrySetResult();
            };
            Task pending = engine.StartDownloadAsync(a, url1, null, null, null, null);
            await prefixReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            string partial = a.SaveFilePath + ".part";
            await engine.CancelOrPauseDownload(a.Id)!.WaitAsync(TimeSpan.FromSeconds(10));
            await pending;
            releaseBody.TrySetResult();
            Assert.Equal(first[..prefixLength], File.ReadAllBytes(partial));

            using var storage = new DownloadPersistenceService(Path.Combine(directory.Root, "downloads.json"));
            storage.SaveDownloads([package], sync: true);
            var reloaded = Assert.Single(storage.LoadDownloads());
            model.Packages.Clear();
            model.Packages.Add(reloaded);
            var restoredA = reloaded.Items.Single(item => item.OriginalUrl == url1);
            var restoredB = reloaded.Items.Single(item => item.OriginalUrl == url2);
            Assert.Equal(a.SaveFilePath, restoredA.SaveFilePath);
            Assert.Equal(b.SaveFilePath, restoredB.SaveFilePath);
            Assert.Equal(prefixLength, restoredA.DownloadedBytes);
            await engine.StartDownloadAsync(restoredB, url2, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Completed, restoredB.Status);
            Assert.Equal(second, File.ReadAllBytes(restoredB.SaveFilePath!));
            Assert.Equal(first[..prefixLength], File.ReadAllBytes(partial));
            await engine.StartDownloadAsync(restoredA, url1, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(DownloadStatus.Completed, restoredA.Status);
            Assert.Equal(first, File.ReadAllBytes(restoredA.SaveFilePath!));
            Assert.Contains(source.Ranges, range => range.File == "one/example.bin" && range.Start == prefixLength);
            Assert.Equal(foreign, File.ReadAllBytes(unrelated));
        }
        finally
        {
            releaseBody.TrySetResult();
            await engine.PauseAllAsync();
        }
    }

    [Theory]
    [InlineData("example.bin", "", false)]
    [InlineData("example.bin", ".part", false)]
    [InlineData("example.bin", ".part.segments", false)]
    [InlineData("example.part01.rar", ".part", true)]
    public async Task AddLinksFromText_ReservesAllWorkingPathsAndKeepsArchiveNames(string name, string suffix, bool archive)
    {
        using var directory = new IsolatedDownloads();
        byte[] existing = [19, 73, 101];
        string packageFolder = Directory.CreateDirectory(Path.Combine(directory.Root, "Example")).FullName;
        string occupied = Path.Combine(packageFolder, name + suffix);
        File.WriteAllBytes(occupied, existing);
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]>
        {
            ["one/" + name] = [1, 2, 3],
            ["two/other.bin"] = [4, 5, 6]
        });
        using var client = new HttpClient();
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };

        model.AddLinksFromText(source.Url("one/" + name) + "\n" + source.Url("two/other.bin"),
            "Example", autoExtractArchives: false, customDownloadDir: directory.Root);

        if (archive)
        {
            Assert.Empty(model.Packages);
            Assert.Equal(Reepax.Services.Localization.Loc.Get("Import_OccupiedTargets"), model.StatusSummary);
        }
        else
        {
            var package = Assert.Single(model.Packages);
            await model.ResolvePackageSizesAsync([package]);
            Assert.Equal(2, package.Items.Count);
            Assert.Equal(Path.Combine(packageFolder, "example_1.bin"), package.Items[0].SaveFilePath);
            Assert.Equal(Path.Combine(packageFolder, "other.bin"), package.Items[1].SaveFilePath);
        }
        Assert.Equal(existing, File.ReadAllBytes(occupied));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ServerFileNameCannotClaimAnotherQueuedDownloadsFinalOrWorkingPaths(int connections)
    {
        using var directory = new IsolatedDownloads();
        byte[] data = Enumerable.Repeat((byte)53, 9 * 1024 * 1024).ToArray();
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["original.bin"] = data },
            responseHeaders: new Dictionary<string, string>
            {
                ["Content-Disposition"] = "attachment; filename=queued.bin.part",
                ["ETag"] = "\"fixture-v1\""
            });
        using var client = new HttpClient();
        string original = Path.Combine(directory.Root, "original.bin");
        string queued = Path.Combine(directory.Root, "queued.bin");
        var item = new DownloadItem { FileName = "original.bin", SaveFilePath = original, OriginalUrl = source.Url("original.bin") };
        var other = new DownloadItem { FileName = "queued.bin", SaveFilePath = queued };
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory.Root, IsCustomName = true };
        package.AddItems([item, other]);
        QueueManager.Instance.Packages.Add(package);

        var engine = new DownloadEngine(client) { MaxConnectionsPerDownload = connections };
        await engine.StartDownloadAsync(item, item.OriginalUrl, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DownloadStatus.Completed, item.Status);
        Assert.Equal(original, item.SaveFilePath);
        Assert.Equal(data, File.ReadAllBytes(original));
        Assert.Equal(queued, other.SaveFilePath);
        Assert.False(File.Exists(queued + ".part"));
        Assert.False(other.Rename("original.bin", isUserAction: false));
        if (connections == 4) Assert.True(source.Ranges.Count > 1);
    }

    [Fact]
    public async Task RestoredConflictingTargetsStopBeforeChangingPartialFiles()
    {
        using var directory = new IsolatedDownloads();
        byte[] data = [23, 53, 97];
        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["sample.bin"] = data });
        using var client = new HttpClient();
        string path = Path.Combine(directory.Root, "sample.bin");
        File.WriteAllBytes(path + ".part", data);
        File.WriteAllText(path + ".part.segments", "example checkpoint");
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory.Root, IsCustomName = true };
        package.AddItems([
            new DownloadItem { FileName = "sample.bin", SaveFilePath = path, OriginalUrl = source.Url("sample.bin"), Status = DownloadStatus.Paused },
            new DownloadItem { FileName = "sample.bin", SaveFilePath = path, OriginalUrl = source.Url("sample.bin") + "?variant=2", Status = DownloadStatus.Paused }
        ]);
        using var storage = new DownloadPersistenceService(Path.Combine(directory.Root, "downloads.json"));
        storage.SaveDownloads([package], sync: true);
        var restored = Assert.Single(storage.LoadDownloads());
        QueueManager.Instance.Packages.Add(restored);
        var engine = new DownloadEngine(client);
        var item = restored.Items[1];
        await engine.StartDownloadAsync(item, item.OriginalUrl, null, null, null, null).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DownloadStatus.Failed, item.Status);
        Assert.Equal(DownloadFailureKind.DestinationExists, item.FailureDetails?.Kind);
        Assert.Empty(source.Requests);
        Assert.Equal(data, File.ReadAllBytes(path + ".part"));
        Assert.Equal("example checkpoint", File.ReadAllText(path + ".part.segments"));
    }

    [Fact]
    public void PackageRenameDoesNotMoveIntoAnotherQueuedPackagesDirectory()
    {
        using var directory = new IsolatedDownloads();
        string original = Directory.CreateDirectory(Path.Combine(directory.Root, "Original")).FullName;
        string reserved = Path.Combine(directory.Root, "Reserved");
        var moving = new DownloadPackage { Name = "Original", SaveDirectory = original };
        var other = new DownloadPackage { Name = "Reserved", SaveDirectory = reserved };
        moving.Items.Add(new DownloadItem { FileName = "sample.bin", SaveFilePath = Path.Combine(original, "sample.bin") });
        other.Items.Add(new DownloadItem { FileName = "sample.bin", SaveFilePath = Path.Combine(reserved, "sample.bin") });
        QueueManager.Instance.Packages.Add(moving);
        QueueManager.Instance.Packages.Add(other);
        byte[] bytes = [9, 13, 21];
        File.WriteAllBytes(Path.Combine(original, "sample.bin"), bytes);

        Assert.False(moving.Rename("Reserved", isUserAction: false));
        Assert.Equal(original, moving.SaveDirectory);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(original, "sample.bin")));
        Assert.False(Directory.Exists(reserved));
    }

    [Theory]
    [InlineData("single", "new")]
    [InlineData("multiple", "new")]
    [InlineData("html", "new")]
    [InlineData("html-direct", "new")]
    [InlineData("file", "new")]
    [InlineData("single", "existing")]
    [InlineData("multiple", "existing")]
    [InlineData("html", "existing")]
    [InlineData("file", "existing")]
    [InlineData("html", "removed")]
    [InlineData("file", "removed")]
    [InlineData("single", "blocked")]
    [InlineData("multiple", "blocked")]
    [InlineData("html", "blocked")]
    [InlineData("file", "blocked")]
    [InlineData("single", "blank")]
    public async Task AddLinksFromText_UsesChosenDirectoryAcrossReload(string route, string target)
    {
        using var directory = new IsolatedDownloads();
        string fallback = Path.Combine(directory.Root, "default");
        string destination = Path.Combine(directory.Root, "selected", "new folder");
        if (target is "existing" or "removed" or "blocked") Directory.CreateDirectory(destination);
        byte[] foreign = [13, 14, 15];
        void ChangeDestination()
        {
            Directory.Delete(destination);
            if (target == "blocked") File.WriteAllBytes(destination, foreign);
        }

        var files = new Dictionary<string, byte[]>
        {
            ["example.zip"] = [5, 6, 7], ["other.bin"] = [11, 12], ["get?file=sample"] = [23, 24, 25]
        };
        bool page = route is "html" or "html-direct" or "file";
        int changed = 0;
        await using var source = new PipelineHttpSource(files, contentType: name =>
        {
            if (page && (target is "removed" or "blocked") && Interlocked.Exchange(ref changed, 1) == 0)
                ChangeDestination();
            return name == "page" ? "text/html" : name == "get?file=sample" ? "application/pdf" : "application/octet-stream";
        });
        string url = source.Url("example.zip");
        string label = route == "html-direct" ? "Download" : "example.zip";
        files["page"] = Encoding.UTF8.GetBytes($"<title>Example</title><a href=\"{url}\">{label}</a>");
        var hoster = new HosterInfo { Name = "fixture", DisplayName = "Fixture",
            DomainPattern = "^" + System.Text.RegularExpressions.Regex.Escape(url) + "$" };
        string input = route switch
        {
            "html" or "html-direct" => source.Url("page"),
            "file" => source.Url("get?file=sample"),
            "multiple" => url + "\n" + source.Url("other.bin"),
            _ => url
        };
        if (!page && target == "blocked") ChangeDestination();
        using var client = new HttpClient();
        string? warning = null;
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client),
            RenameFailureNotification = message => warning = message };
        var settings = SettingsService.Instance.Settings;
        string previous = settings.DefaultDownloadDirectory;
        if (route == "html") HosterInfo.KnownHosters.Add(hoster);
        try
        {
            settings.DefaultDownloadDirectory = fallback;
            Assert.Equal(page, WebPageLinkExtractor.FindExtractablePageUrl(input) != null);
            model.AddLinksFromText(input, "Example", customDownloadDir: target == "blank" ? "  " : destination);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (model.IsBusy) await Task.Delay(20, timeout.Token);
            await model.ResolvePackageSizesAsync(model.Packages.ToArray()).WaitAsync(timeout.Token);
            if (page && target is "removed" or "blocked") Assert.Equal(1, changed);
            if (target == "blocked")
            {
                Assert.Empty(model.Packages);
                Assert.Equal(Loc.Get("Status_DownloadTargetCannotBeReserved"), warning);
                Assert.Equal(warning, model.StatusSummary);
                Assert.Equal(foreign, File.ReadAllBytes(destination));
                Assert.False(Directory.Exists(fallback));
                return;
            }

            Assert.Null(warning);
            var package = Assert.Single(model.Packages);
            string expected = Path.Combine(target == "blank" ? fallback : destination, "Example");
            Assert.Equal(expected, package.SaveDirectory);
            Assert.False(Directory.Exists(expected));
            if (target is "new" or "removed") Assert.False(Directory.Exists(destination));
            using var storage = new DownloadPersistenceService(Path.Combine(directory.Root, "downloads.json"));
            storage.SaveDownloads(model.Packages, sync: true);
            var restored = Assert.Single(storage.LoadDownloads());
            Assert.Equal(expected, restored.SaveDirectory);
            Assert.Equal(route == "multiple" ? 2 : 1, restored.Items.Count);
            model.Packages.Clear();
            model.Packages.Add(restored);
            var engine = new DownloadEngine(client);
            foreach (var item in restored.Items)
            {
                Assert.Equal(Path.Combine(expected, item.FileName), item.SaveFilePath);
                await engine.StartDownloadAsync(item, item.OriginalUrl, null, null, null, null).WaitAsync(timeout.Token);
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Equal(files[route == "file" ? "get?file=sample" : item.FileName], File.ReadAllBytes(item.SaveFilePath!));
            }
            if (target != "blank") Assert.False(Directory.Exists(fallback));
        }
        finally
        {
            settings.DefaultDownloadDirectory = previous;
            if (route == "html") HosterInfo.KnownHosters.Remove(hoster);
        }
    }

    [Fact]
    public void MissingChosenParent_DoesNotRecoverAnUnrelatedDefaultFolder()
    {
        using var directory = new IsolatedDownloads();
        var settings = SettingsService.Instance.Settings;
        string previous = settings.DefaultDownloadDirectory;
        try
        {
            settings.DefaultDownloadDirectory = Path.Combine(directory.Root, "default");
            string other = Directory.CreateDirectory(Path.Combine(settings.DefaultDownloadDirectory, "Example")).FullName;
            byte[] foreign = [8, 3, 5];
            File.WriteAllBytes(Path.Combine(other, "sample.zip"), foreign);
            string selected = Path.Combine(directory.Root, "new", "Example");
            var package = new DownloadPackage { Name = "Example", SaveDirectory = selected };
            package.Items.Add(new DownloadItem { FileName = "sample.zip", SaveFilePath = Path.Combine(selected, "sample.zip"),
                Status = DownloadStatus.Paused });
            Assert.False(package.RefreshAndCheckExistsOnDisk());
            Assert.Equal(selected, package.SaveDirectory);
            Assert.Equal(Path.Combine(selected, "sample.zip"), package.Items[0].SaveFilePath);
            Assert.False(package.RequiresRecoveredPathConfirmation);
            Assert.Equal(foreign, File.ReadAllBytes(Path.Combine(other, "sample.zip")));
        }
        finally { settings.DefaultDownloadDirectory = previous; }
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("invalid?name")]
    [InlineData("NUL.txt")]
    [InlineData("ends.")]
    [InlineData("file-parent")]
    [InlineData("package-file")]
    public async Task AddLinksFromText_InvalidDestinationShowsWarningWithoutFallback(string kind)
    {
        using var directory = new IsolatedDownloads();
        string destination = kind == "relative" ? kind : Path.Combine(directory.Root, kind);
        if (kind == "file-parent")
        {
            File.WriteAllBytes(destination, [1]);
            destination = Path.Combine(destination, "nested");
        }
        if (kind == "package-file")
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(destination).FullName, "Example"), [2]);
        var settings = SettingsService.Instance.Settings;
        string previous = settings.DefaultDownloadDirectory;
        string? warning = null;
        using var client = new HttpClient(new TestMockHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent([1]) })));
        var model = new MainViewModel { RenameFailureNotification = message => warning = message,
            MetadataResolver = new LinkMetadataResolverService(client) };
        try
        {
            settings.DefaultDownloadDirectory = Path.Combine(directory.Root, "default");
            model.AddLinksFromText("https://example.test/data.zip", "Example", customDownloadDir: destination);
            await model.ResolvePackageSizesAsync(model.Packages.ToArray());
            Assert.Empty(model.Packages);
            Assert.Equal(Loc.Get("Status_DownloadTargetCannotBeReserved"), warning);
            Assert.Equal(warning, model.StatusSummary);
            Assert.False(Directory.Exists(settings.DefaultDownloadDirectory));
        }
        finally { settings.DefaultDownloadDirectory = previous; }
    }

    private sealed class IsolatedDownloads : IDisposable
    {
        private readonly QueueManager _queue = QueueManager.Instance;
        private readonly DownloadPackage[] _previousPackages;
        private readonly bool _wasRunning;
        internal string Root { get; } = Directory.CreateTempSubdirectory("DownloadTargets_").FullName;

        internal IsolatedDownloads()
        {
            _previousPackages = _queue.Packages.ToArray();
            _wasRunning = _queue.IsRunning;
            _queue.StopQueue();
            _queue.Packages.Clear();
        }

        public void Dispose()
        {
            _queue.StopQueue();
            _queue.Packages.Clear();
            foreach (var package in _previousPackages) _queue.Packages.Add(package);
            if (_wasRunning) _queue.StartQueue();
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), Path.GetDirectoryName(Root));
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class CountingUrlComparer : IEqualityComparer<string>
    {
        public int Comparisons { get; private set; }
        public int Hashes { get; private set; }

        public bool Equals(string? x, string? y)
        {
            Comparisons++;
            return DownloadUrlComparer.Instance.Equals(x, y);
        }

        public int GetHashCode(string url)
        {
            Hashes++;
            return DownloadUrlComparer.Instance.GetHashCode(url);
        }
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(1000, false)]
    [InlineData(100, true)]
    [InlineData(1000, true)]
    public async Task PackageLinks_MatchExistingUrlsWithLinearWork(int count, bool append)
    {
        using var directory = new IsolatedDownloads();
        var comparer = new CountingUrlComparer();
        var model = new MainViewModel { PackageUrlComparer = comparer };
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory.Root, LowResourceExtraction = false };
        var items = Enumerable.Range(0, count).Select(i => new DownloadItem
        {
            PackageId = package.Id, OriginalUrl = $"https://files.example.invalid/file-{i}.bin",
            FileName = $"file-{i}.bin", SaveFilePath = Path.Combine(directory.Root, $"file-{i}.bin"),
            Status = DownloadStatus.Paused, DownloadedBytes = i, TotalBytes = count
        }).ToArray();
        package.AddItems(items);
        model.Packages.Add(package);
        string text = string.Join(Environment.NewLine, items.Select(item => item.OriginalUrl));

        if (append)
        {
            model.AddLinksToPackage(package, text);
            Assert.Equal(Loc.Get("Status_AllLinksAlreadyInPackage"), model.StatusSummary);
        }
        else
        {
            await model.EditPackageAsync(package, text, package.Name, directory.Root, false, true, false, false);
            Assert.True(package.LowResourceExtraction);
        }

        Assert.Equal(items, package.Items);
        Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), package.Items.Select(item => item.DownloadedBytes));
        Assert.All(package.Items, item => Assert.Equal(DownloadStatus.Paused, item.Status));
        // Equality builds two identity keys, hashing builds one. Count only the package matching step.
        int keys = 2 * comparer.Comparisons + comparer.Hashes;
        output.WriteLine($"Comparisons={comparer.Comparisons}, hashes={comparer.Hashes}, keys={keys}");
        Assert.InRange(keys, count, 10 * count);
    }

    [Fact]
    public void EditPackage_MatchesDirectUrlsOnlyInTheAllowedDirectionsAndKeepsListOrder()
    {
        using var directory = new IsolatedDownloads();
        var model = new MainViewModel();
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory.Root };
        const string host = "https://files.example.invalid/";
        const string shared = host + "shared.bin?token=Ab1";
        var originalOnly = new DownloadItem { OriginalUrl = host + "original.bin" };
        var differentCase = new DownloadItem { OriginalUrl = host + "old.bin", DirectDownloadUrl = host + "old.bin?token=A" };
        package.AddItems([
            new DownloadItem { OriginalUrl = host + "first", DirectDownloadUrl = shared },
            originalOnly,
            new DownloadItem { OriginalUrl = host + "second", DirectDownloadUrl = shared },
            differentCase,
            new DownloadItem { OriginalUrl = host + "page", DirectDownloadUrl = host + "payload.bin" }
        ]);
        var links = new List<ExtractedLink>
        {
            new() { Url = host + "payload.bin" },
            new() { Url = host + "z.bin", RawFileName = "z.bin", DirectDownloadUrl = host + "old.bin?token=a" },
            new() { Url = host + "alias", DirectDownloadUrl = "HTTPS://FILES.EXAMPLE.INVALID/shared.bin?token=Ab1" },
            new() { Url = host + "a.bin", RawFileName = "a.bin", DirectDownloadUrl = originalOnly.OriginalUrl }
        };

        var (removed, added) = model.PreparePackageLinks(package, links, package.Name, directory.Root);

        Assert.Equal(new[] { originalOnly, differentCase }, removed);
        Assert.Equal(new[] { links[1].Url, links[3].Url }, added.Select(item => item.OriginalUrl));
        Assert.Equal(new[] { links[1].DirectDownloadUrl, links[3].DirectDownloadUrl }, added.Select(item => item.DirectDownloadUrl));
    }

    [Fact]
    public async Task AddLinksToPackage_OnlyOriginalUrlsBlockAppendingAndFirstSpellingWins()
    {
        using var directory = new IsolatedDownloads();
        using var client = new HttpClient(new StaticMetadataHandler());
        var model = new MainViewModel { MetadataResolver = new LinkMetadataResolverService(client) };
        var package = new DownloadPackage { Name = "Example", SaveDirectory = directory.Root };
        const string direct = "https://files.example.invalid/payload.bin";
        var existing = new DownloadItem
        {
            PackageId = package.Id, OriginalUrl = "https://files.example.invalid/page.bin", DirectDownloadUrl = direct,
            FileName = "partial.bin", SaveFilePath = Path.Combine(directory.Root, "partial.bin"),
            Status = DownloadStatus.Paused, DownloadedBytes = 2, TotalBytes = 10, IsMetadataResolved = true
        };
        package.Items.Add(existing);
        model.Packages.Add(package);
        byte[] bytes = [17, 19];
        File.WriteAllBytes(existing.SaveFilePath + ".part", bytes);

        const string last = "https://files.example.invalid/another.bin";
        model.AddLinksToPackage(package, string.Join("\n", "HTTPS://FILES.EXAMPLE.INVALID/page.bin",
            direct, last, "HTTPS://FILES.EXAMPLE.INVALID/payload.bin", last));
        await model.ResolvePackageSizesAsync([package]);

        Assert.Equal(new[] { existing.OriginalUrl, direct, last }, package.Items.Select(item => item.OriginalUrl));
        Assert.Same(existing, package.Items[0]);
        Assert.Equal(DownloadStatus.Paused, existing.Status);
        Assert.Equal(2, existing.DownloadedBytes);
        Assert.Equal(bytes, File.ReadAllBytes(existing.SaveFilePath + ".part"));
    }

    [Fact]
    public async Task AddLinksToPackage_PreservesExistingDataAndDistinctUrlsDespiteFilenameCollisions()
    {
        string root = Directory.CreateTempSubdirectory("UrlIdentity_").FullName;
        var model = new MainViewModel();
        var previous = model.Packages.ToArray();
        var queue = QueueManager.Instance;
        bool queueWasRunning = queue.IsRunning;
        model.Packages.Clear();
        queue.StopQueue();
        Assert.False(queue.IsRunning);
        var files = new Dictionary<string, byte[]>
        {
            ["Payload.bin?token=Ab1"] = new byte[] { 2, 3, 5 },
            ["Payload.bin?token=aB1"] = new byte[] { 7, 11, 13 },
            ["payload.bin?token=Ab1"] = new byte[] { 17, 19, 23 }
        };
        await using var source = new PipelineHttpSource(files);
        using var client = new HttpClient();
        model.MetadataResolver = new LinkMetadataResolverService(client);
        var package = new DownloadPackage { Name = "Example", SaveDirectory = root, AutoPar2Repair = false, AutoResolveHostLinks = true };
        var existing = new DownloadItem { OriginalUrl = source.Url(files.Keys.First()), FileName = "Payload.bin",
            SaveFilePath = Path.Combine(root, "Payload.bin"), Status = DownloadStatus.Completed,
            DownloadedBytes = 3, TotalBytes = 3, IsMetadataResolved = true,
            ExpectedChecksum = Convert.ToHexString(SHA256.HashData(files.Values.First())),
            CalculatedChecksum = Convert.ToHexString(SHA256.HashData(files.Values.First())) };
        package.Items.Add(existing);
        model.Packages.Add(package);
        File.WriteAllBytes(existing.SaveFilePath, files.Values.First());
        byte[] foreign = new byte[] { 41, 43 };
        File.WriteAllBytes(Path.Combine(root, "Payload_1.bin"), foreign);
        try
        {
            model.AddLinksToPackage(package, string.Join("\n", files.Keys.Select(source.Url).Append(existing.OriginalUrl)));
            await model.ResolvePackageSizesAsync(new[] { package });

            Assert.Equal(files.Count, package.Items.Count);
            Assert.True(package.AutoResolveHostLinks);
            Assert.Same(existing, package.Items[0]);
            Assert.Equal(DownloadStatus.Completed, existing.Status);
            Assert.Equal(existing.ExpectedChecksum, existing.CalculatedChecksum);
            Assert.Equal(files.Values.First(), File.ReadAllBytes(existing.SaveFilePath));
            Assert.Equal(foreign, File.ReadAllBytes(Path.Combine(root, "Payload_1.bin")));
            Assert.Equal(files.Count, package.Items.Select(item => item.SaveFilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var item in package.Items.Skip(1))
            {
                Assert.Equal(DownloadStatus.Paused, item.Status);
                Assert.Equal(3, item.TotalBytes);
                Assert.False(File.Exists(item.SaveFilePath));
                Assert.Equal(files[new Uri(item.OriginalUrl).PathAndQuery.TrimStart('/')],
                    await client.GetByteArrayAsync(item.OriginalUrl));
            }
            using var storage = new DownloadPersistenceService(Path.Combine(root, "downloads.json"));
            storage.SaveDownloads(new[] { package }, sync: true);
            Assert.Equal(package.Items.Select(item => item.OriginalUrl), Assert.Single(storage.LoadDownloads()).Items.Select(item => item.OriginalUrl));
        }
        finally
        {
            queue.StopQueue();
            model.Packages.Clear();
            if (queueWasRunning) queue.StartQueue();
            foreach (var saved in previous) model.Packages.Add(saved);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("/Payload.bin", "/payload.bin", false)]
    [InlineData("/payload.bin?token=Ab1", "/payload.bin?token=aB1", false)]
    [InlineData("/payload.bin#KeyAb1", "/payload.bin#KeyaB1", false)]
    [InlineData("/payload.bin?token=Ab1", "/payload.bin?token=aB1", true)]
    [InlineData("/payload", "/payload/", false)]
    [InlineData("/payload.bin?token=Ab1", "/payload.bin?token=Ab1/", false)]
    public async Task EditPackage_ReplacesDistinctResourceWithoutChangingOriginalOrUnrelatedFiles(string first, string second, bool direct)
    {
        await CheckEditAsync(first, second, direct, preserve: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditPackage_EquivalentSchemeAndHostPreserveState(bool direct)
    {
        await CheckEditAsync("/payload.bin?token=Ab1", "/payload.bin?token=Ab1", direct, preserve: true);
    }

    [Theory]
    [InlineData(true, false, "Example", "", true)]
    [InlineData(true, true, "Example", "", true)]
    [InlineData(false, true, "Example", "", false)]
    [InlineData(true, true, "Example - Updates", "", false)]
    [InlineData(true, true, "Example", "Example Update", false)]
    public async Task EditPackage_ResolverModeSurvivesImportEditAndReload(
        bool automatic, bool changeOption, string name, string heading, bool expectedAutomatic)
    {
        using var directory = new IsolatedDownloads();
        var model = new MainViewModel();
        var url = $"https://{FastHostResolver.CanonicalDomain}/example/payload.zip";
        var package = PackageExportImportService.ImportFromJson($$"""
            {
              "format": "repx", "name": "{{name}}",
              "autoResolveHostLinks": {{(automatic ? "true" : "false")}},
              "items": [{ "fileName": "payload.zip", "originalUrl": "{{url}}" }]
            }
            """);
        Assert.Equal(automatic, package.AutoResolveHostLinks);
        var item = Assert.Single(package.Items);
        package.SaveDirectory = directory.Root;
        item.SaveFilePath = Path.Combine(directory.Root, item.FileName);
        model.Packages.Add(package);

        var text = heading.Length == 0 ? url : heading + Environment.NewLine + url;
        await model.EditPackageAsync(package, text, name, directory.Root, false, changeOption, false, false);

        Assert.Same(item, Assert.Single(package.Items));
        using var storage = new DownloadPersistenceService(Path.Combine(directory.Root, "downloads.json"));
        storage.SaveDownloads(model.Packages, sync: true);
        var restored = Assert.Single(storage.LoadDownloads());
        Assert.Equal(changeOption, restored.LowResourceExtraction);
        var pending = Assert.Single(restored.Items);
        Assert.Equal(item.Id, pending.Id);
        Assert.True(pending.IsFastHost);
        Assert.True(string.IsNullOrEmpty(pending.DirectDownloadUrl));

        var host = new QueueManagerTests.FakeBrowserWindowHost();
        var queue = new QueueManager(subscribeToDownloadEvents: false)
        {
            BrowserHost = host, ActiveDownloadsCountOverride = () => 0
        };
        queue.Packages.Add(restored);
        try
        {
            queue.StartQueue();
            Assert.Same(pending, Assert.Single(host.Windows.Values));
            Assert.Equal((expectedAutomatic, expectedAutomatic, expectedAutomatic),
                (package.AutoResolveHostLinks, restored.AutoResolveHostLinks, Assert.Single(host.WindowHidden.Values)));
        }
        finally { queue.StopQueue(); }
    }

    [Theory]
    [InlineData("https://example.invalid/abruf/42", false, false)]
    [InlineData("https://example.invalid/abruf/42", true, false)]
    [InlineData("https://example.invalid/abruf/42", true, true)]
    [InlineData("https://example.invalid/abruf/42?token=Example.", false, false)]
    public async Task EditPackage_MixedImportedLinksPreserveProgressUntilExplicitlyRemoved(
        string originalUrl, bool changeOption, bool useDirectUrl)
    {
        const string archiveUrl = "https://example.invalid/archive.zip";
        const string directUrl = "https://example.invalid/download/42?token=MixedCase";
        using var directory = new IsolatedDownloads();
        string root = directory.Root;
        var model = new MainViewModel();
        var package = PackageExportImportService.ImportFromJson($$"""
            {
              "format": "repx",
              "name": "Example",
              "items": [
                { "fileName": "archive.zip", "originalUrl": "{{archiveUrl}}", "totalBytes": 3 },
                { "fileName": "payload.bin", "originalUrl": "{{originalUrl}}", "totalBytes": 10 }
              ]
            }
            """);
        package.SaveDirectory = root;
        var archive = package.Items[0];
        var partial = package.Items[1];
        archive.SaveFilePath = Path.Combine(root, archive.FileName);
        partial.SaveFilePath = Path.Combine(root, partial.FileName);
        archive.Status = DownloadStatus.Completed;
        archive.DownloadedBytes = 3;
        partial.Status = DownloadStatus.Paused;
        partial.DownloadedBytes = 2;
        partial.DirectDownloadUrl = directUrl;
        model.Packages.Add(package);
        byte[] archiveBytes = [2, 3, 5];
        byte[] partialBytes = [7, 11];
        File.WriteAllBytes(archive.SaveFilePath, archiveBytes);
        File.WriteAllBytes(partial.SaveFilePath + ".part", partialBytes);
        PartialDownloadFixture.Bind(partial);

        var editedUrl = useDirectUrl ? "HTTPS://EXAMPLE.INVALID/download/42?token=MixedCase" : originalUrl;
        var input = string.Join(Environment.NewLine, archiveUrl, editedUrl);
        if (useDirectUrl)
            input += Environment.NewLine + "https://example.invalid/unrelated";
        await model.EditPackageAsync(package, input, package.Name, root, false, changeOption, false, false);

        Assert.Collection(package.Items, item => Assert.Same(archive, item), item => Assert.Same(partial, item));
        using var storage = new DownloadPersistenceService(Path.Combine(root, "downloads.json"));
        storage.SaveDownloads(model.Packages, sync: true);
        var restored = Assert.Single(storage.LoadDownloads());
        Assert.Equal(package.Id, restored.Id);
        Assert.Equal(changeOption, restored.LowResourceExtraction);
        Assert.Equal(2, restored.Items.Count);
        Assert.Equal(archive.Id, restored.Items[0].Id);
        Assert.Equal(archiveUrl, restored.Items[0].OriginalUrl);
        Assert.Equal(DownloadStatus.Completed, restored.Items[0].Status);
        Assert.Equal(3, restored.Items[0].DownloadedBytes);
        Assert.Equal(archive.SaveFilePath, restored.Items[0].SaveFilePath);
        Assert.Equal(partial.Id, restored.Items[1].Id);
        Assert.Equal(originalUrl, restored.Items[1].OriginalUrl);
        Assert.Equal(directUrl, restored.Items[1].DirectDownloadUrl);
        Assert.Equal(DownloadStatus.Paused, restored.Items[1].Status);
        Assert.Equal(2, restored.Items[1].DownloadedBytes);
        Assert.Equal(partial.SaveFilePath, restored.Items[1].SaveFilePath);

        await model.EditPackageAsync(package, archiveUrl, package.Name, root, false, changeOption, false, false);

        Assert.Same(archive, Assert.Single(package.Items));
        storage.SaveDownloads(model.Packages, sync: true);
        Assert.Equal(archive.Id, Assert.Single(Assert.Single(storage.LoadDownloads()).Items).Id);
        Assert.Equal(archiveBytes, File.ReadAllBytes(archive.SaveFilePath));
        Assert.Equal(partialBytes, File.ReadAllBytes(partial.SaveFilePath + ".part"));
    }

    private static async Task CheckEditAsync(string first, string second, bool direct, bool preserve)
    {
        string root = Directory.CreateTempSubdirectory("UrlEdit_").FullName;
        var model = new MainViewModel();
        var previous = model.Packages.ToArray();
        var queue = QueueManager.Instance;
        bool queueWasRunning = queue.IsRunning;
        model.Packages.Clear();
        queue.StopQueue();
        Assert.False(queue.IsRunning);
        using var handler = new StaticMetadataHandler();
        using var client = new HttpClient(handler);
        model.MetadataResolver = new LinkMetadataResolverService(client);
        var package = new DownloadPackage { Name = "Example", SaveDirectory = root, AutoPar2Repair = false };
        byte[] original = new byte[] { 2, 3, 5 };
        string hash = Convert.ToHexString(SHA256.HashData(original));
        string oldUrl = "https://files.example.invalid" + first;
        var item = new DownloadItem { OriginalUrl = direct ? "https://files.example.invalid/page" : oldUrl,
            DirectDownloadUrl = direct ? oldUrl : null, FileName = "payload.bin", SaveFilePath = Path.Combine(root, "payload.bin"),
            Status = DownloadStatus.Completed, TotalBytes = 3, DownloadedBytes = 3, IsMetadataResolved = true,
            ExpectedChecksum = hash, CalculatedChecksum = hash };
        var other = new DownloadItem { OriginalUrl = "https://files.example.invalid/other.bin", FileName = "other.bin",
            SaveFilePath = Path.Combine(root, "other.bin"), Status = DownloadStatus.Paused, DownloadedBytes = 2,
            TotalBytes = 10, IsMetadataResolved = true };
        package.AddItems(new[] { item, other });
        model.Packages.Add(package);
        File.WriteAllBytes(item.SaveFilePath, original);
        byte[] partial = new byte[] { 7, 11 };
        File.WriteAllBytes(other.SaveFilePath + ".part", partial);
        File.WriteAllText(other.SaveFilePath + ".part.segments", "checkpoint-fixture");
        var localHost = new HosterInfo { Name = "fixture", DomainPattern = @"^https?://files\.example\.invalid/" };
        HosterInfo.KnownHosters.Add(localHost);
        try
        {
            string edited = (preserve ? "HTTPS://FILES.EXAMPLE.INVALID" : "https://files.example.invalid") + second;
            await model.EditPackageAsync(package, edited + "\n" + other.OriginalUrl, package.Name, root, false, false, false, false);
            await model.ResolvePackageSizesAsync(new[] { package });

            Assert.Equal(2, package.Items.Count);
            Assert.Contains(other, package.Items);
            Assert.Equal(DownloadStatus.Paused, other.Status);
            Assert.Equal(2, other.DownloadedBytes);
            Assert.Equal(partial, File.ReadAllBytes(other.SaveFilePath + ".part"));
            Assert.Equal("checkpoint-fixture", File.ReadAllText(other.SaveFilePath + ".part.segments"));
            Assert.Equal(original, File.ReadAllBytes(item.SaveFilePath));
            if (preserve)
            {
                Assert.Same(item, package.Items[0]);
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Equal(hash, item.ExpectedChecksum);
                Assert.Equal(hash, item.CalculatedChecksum);
            }
            else
            {
                var added = Assert.Single(package.Items, candidate => candidate != other);
                Assert.DoesNotContain(item, package.Items);
                Assert.Equal(edited, added.OriginalUrl);
                Assert.NotEqual(item.SaveFilePath, added.SaveFilePath, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(DownloadStatus.Paused, added.Status);
                Assert.Equal(0, added.DownloadedBytes);
                Assert.True(string.IsNullOrEmpty(added.ExpectedChecksum));
                Assert.True(string.IsNullOrEmpty(added.CalculatedChecksum));
            }
        }
        finally
        {
            HosterInfo.KnownHosters.Remove(localHost);
            queue.StopQueue();
            model.Packages.Clear();
            if (queueWasRunning) queue.StartQueue();
            foreach (var saved in previous) model.Packages.Add(saved);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StaticMetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new ByteArrayContent(new byte[] { 2, 3, 5 }) });
    }
}
