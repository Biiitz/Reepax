using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Xunit;

namespace Reepax.Tests;

public class LinkMetadataResolverTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RateLimitedProbe_StopsBeforeAnyFurtherFallback(int limitedRequest)
    {
        int calls = 0;
        using var client = new HttpClient(new MockHttpHandler(_ =>
            new HttpResponseMessage(++calls == limitedRequest ? HttpStatusCode.TooManyRequests : HttpStatusCode.MethodNotAllowed)));
        var resolver = new LinkMetadataResolverService(client);
        var item = new DownloadItem { OriginalUrl = "https://example.invalid/data.bin", FileName = "data.bin" };
        Assert.False(await resolver.ResolveItemMetadataAsync(item));
        Assert.Equal(limitedRequest, calls);
        Assert.True(item.IsMetadataResolved);
        Assert.Null(item.DirectDownloadUrl);
        Assert.Equal(0, item.TotalBytes);
    }

    [Fact]
    public async Task IsolatedProbe_StartsImmediatelyAndHonorsCancellation()
    {
        int calls = 0;
        using var client = new HttpClient(new MockHttpHandler(request =>
        {
            Assert.Equal(HttpMethod.Head, request.Method);
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8]) };
        }));
        var resolver = new LinkMetadataResolverService(client);
        var item = new DownloadItem { OriginalUrl = "https://example.invalid/data.bin", FileName = "data.bin" };
        bool jitter = HttpJitterHelper.IsEnabled;
        try
        {
            HttpJitterHelper.IsEnabled = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                resolver.ResolveItemMetadataAsync(item, new CancellationToken(canceled: true)));
            Assert.Equal(0, calls);
            var pending = resolver.ResolveItemMetadataAsync(item);
            int callsBeforeYield = calls;
            Assert.True(await pending);
            Assert.Equal(1, callsBeforeYield);
            Assert.Equal(8, item.TotalBytes);
        }
        finally { HttpJitterHelper.IsEnabled = jitter; }
    }

    [Theory]
    [InlineData("en", "Analyzing metadata (0 of 3)", "Analyzing metadata (3 of 3)")]
    [InlineData("de", "Metadaten werden analysiert (0 von 3)", "Metadaten werden analysiert (3 von 3)")]
    public async Task MetadataProgress_ReportsOrderedCountsAndLocalizedText(string language, string initial, string final)
    {
        var localization = LocalizationService.Instance;
        var previousLanguage = localization.CurrentLanguage;
        try
        {
            localization.CurrentLanguage = language;
            using var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[8])
            });
            using var client = new HttpClient(handler);
            var resolver = new LinkMetadataResolverService(client);
            var package = new DownloadPackage { Name = "Collection", IsCustomName = true, AutoPar2Repair = false };
            for (int index = 0; index < 3; index++)
                package.Items.Add(new DownloadItem { OriginalUrl = $"https://example.invalid/{index}.bin", FileName = $"data{index}.bin" });
            package.Items.Add(new DownloadItem { FileName = "resolved.bin", IsMetadataResolved = true, TotalBytes = 8 });
            var messages = new System.Collections.Generic.List<string>();
            var states = new System.Collections.Generic.List<MetadataAnalysisProgress>();
            await resolver.ResolvePackageMetadataAsync(package, new InlineProgress<string>(messages.Add),
                analysisProgress: new InlineProgress<MetadataAnalysisProgress>(states.Add));
            Assert.Equal(initial, messages[0]);
            Assert.Equal(final, messages[^1]);
            Assert.Equal(new[] { 0, 1, 2, 3 }, states.Select(state => state.Completed));
            Assert.All(states, state => Assert.Equal(3, state.Total));
        }
        finally { localization.CurrentLanguage = previousLanguage; }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Theory]
    [InlineData("24.5 GB", 26306674688)]
    [InlineData("24.5GB", 26306674688)]
    [InlineData("500 MB", 524288000)]
    [InlineData("500MB", 524288000)]
    [InlineData("1.5 GiB", 1610612736)]
    [InlineData("750 KB", 768000)]
    [InlineData("1024 Bytes", 1024)]
    [InlineData("2 TB", 2199023255552)]
    [InlineData("0 MB", 0)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("InvalidString", 0)]
    public void ParseSizeToBytes_CorrectlyParsesVariousUnitsAndDecimals(string? input, long expectedBytes)
    {
        var result = LinkMetadataResolverService.ParseSizeToBytes(input);
        Assert.Equal(expectedBytes, result);
    }

    private class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_WithHeadRequest_ExtractsContentLengthAndDisposition()
    {
        var mockHandler = new MockHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content.Headers.ContentLength = 1048576000; // 1000 MB
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "\"data.part01.rar\""
                };
                response.Headers.ETag = new EntityTagHeaderValue("\"a1b2c3d4e5f60718293a4b5c6d7e8f90\"");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = "https://cdn.example.com/downloads/data.part01.rar",
            FileName = "download_file"
        };

        var success = await resolver.ResolveItemMetadataAsync(item);

        Assert.True(success);
        Assert.Equal(1048576000, item.TotalBytes);
        Assert.Equal("data.part01.rar", item.FileName);
        Assert.Null(item.ExpectedChecksum);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_WithRangeFallback_ExtractsContentRangeLength()
    {
        var mockHandler = new MockHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                // Simulate hoster rejecting HEAD request
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            if (req.Method == HttpMethod.Get && req.Headers.Range != null)
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent);
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 524288000); // 500 MB
                response.Content.Headers.ContentMD5 = new byte[16];
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = "https://hoster.example.com/file/12345",
            FileName = "part1.rar"
        };

        var success = await resolver.ResolveItemMetadataAsync(item);

        Assert.True(success);
        Assert.Equal(524288000, item.TotalBytes);
        Assert.Null(item.ExpectedChecksum);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_StillReadsGzipHosterPage()
    {
        using var encoded = new MemoryStream();
        using (var gzip = new GZipStream(encoded, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write("<html><span data-file-size=\"4096\"></span></html>"u8);

        await using var source = new PipelineHttpSource(new Dictionary<string, byte[]> { ["page"] = encoded.ToArray() },
            responseHeaders: new Dictionary<string, string> { ["Content-Encoding"] = "gzip" },
            contentType: _ => "text/html", supportsRanges: false);
        var item = new DownloadItem { OriginalUrl = source.Url("page"), FileName = "download_file" };

        var resolution = LinkMetadataResolverService.Instance.ResolveItemMetadataAsync(item);
        Assert.True(await resolution.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(4096, item.TotalBytes);
        Assert.Null(item.DirectDownloadUrl);
        Assert.Equal(3, source.Requests["page"]);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_RecognizesAFileEvenWhenTheServerOmitsItsLength()
    {
        var item = new DownloadItem { OriginalUrl = "https://files.example.invalid/example.pdf", FileName = "example.pdf" };
        bool requestedBody = false;
        using var client = new HttpClient(new MockHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            if (request.Headers.Range == null)
                requestedBody = true;

            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            return response;
        }));

        var resolver = new LinkMetadataResolverService(client);
        Assert.True(await resolver.ResolveItemMetadataAsync(item));
        Assert.Equal(item.OriginalUrl, item.DirectDownloadUrl);
        Assert.Equal(0, item.TotalBytes);
        Assert.False(requestedBody);
    }

    [Fact]
    public async Task ResolvePackageMetadataAsync_ResolvesAllItemsAndRecalculatesPackageAggregates()
    {
        var mockHandler = new MockHttpHandler(req =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content.Headers.ContentLength = 500 * 1024 * 1024; // 500 MB per item
            return response;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var package = new DownloadPackage
        {
            Name = "MultiPart Project"
        };

        for (int i = 1; i <= 3; i++)
        {
            package.Items.Add(new DownloadItem
            {
                OriginalUrl = $"https://example.com/part{i}.rar",
                FileName = $"part{i}.rar"
            });
        }

        Assert.Equal(0, package.TotalBytes);

        var reportedMessages = new System.Collections.Generic.List<string>();
        var progress = new Progress<string>(msg => reportedMessages.Add(msg));

        await resolver.ResolvePackageMetadataAsync(package, progress);

        // 3 items of 500 MB = 1500 MB
        Assert.Equal(1500L * 1024 * 1024, package.TotalBytes);
        Assert.Equal(3 * (1500L * 1024 * 1024), package.RequiredDiskSpaceBytes);
        Assert.NotEmpty(reportedMessages);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_WithHtmlHosterPage_ExtractsSizeFromHtmlBody()
    {
        var mockHandler = new MockHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                var headRes = new HttpResponseMessage(HttpStatusCode.OK);
                headRes.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                headRes.Content.Headers.ContentLength = 8192; // HTML page length, not file size!
                return headRes;
            }

            var htmlContent = @"
                <html>
                    <body>
                        <div class=""file-info"">
                            <span class=""filename"">Game_Setup.iso</span>
                            <span class=""file-size"">2.5 GB</span>
                        </div>
                    </body>
                </html>";

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(htmlContent, System.Text.Encoding.UTF8, "text/html")
            };
            return response;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = "https://customhoster.com/file/98765",
            FileName = "download_item"
        };

        var success = await resolver.ResolveItemMetadataAsync(item);

        Assert.True(success);
        // 2.5 GB = 2.5 * 1024 * 1024 * 1024 = 2684354560
        Assert.Equal(2684354560, item.TotalBytes);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_DirectFileResponse_MarksItemAsDirectDownload()
    {
        // Scenario A: Server responds with file content (attachment) instead of HTML page
        var mockHandler = new MockHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content.Headers.ContentLength = 1048576;
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "\"setup.exe\""
                };
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = "https://cdn.example.com/files/setup.exe",
            FileName = "setup.exe"
        };

        var success = await resolver.ResolveItemMetadataAsync(item);

        Assert.True(success);
        Assert.Equal(item.OriginalUrl, item.DirectDownloadUrl);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_KnownHosterPage_IsNotMarkedAsDirectDownload()
    {
        // Known hoster web pages must never be marked as direct download
        var mockHandler = new MockHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                var headRes = new HttpResponseMessage(HttpStatusCode.OK);
                headRes.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                return headRes;
            }

            if (req.Method == HttpMethod.Get && req.Headers.Range != null)
            {
                var rangeRes = new HttpResponseMessage(HttpStatusCode.OK);
                rangeRes.Content = new StringContent("<html></html>", System.Text.Encoding.UTF8, "text/html");
                return rangeRes;
            }

            var html = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"<html><body><span class=""file-size"">100 MB</span></body></html>", System.Text.Encoding.UTF8, "text/html")
            };
            return html;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = "https://1fichier.com/?abc123",
            FileName = "file.rar"
        };

        await resolver.ResolveItemMetadataAsync(item);

        Assert.Null(item.DirectDownloadUrl);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_FastHost_AutoResolveDisabled_DoesNotResolveDirectUrl()
    {
        // Toggle OFF: Page is scanned for size, but NO direct link is extracted
        var mockHandler = new MockHttpHandler(req =>
        {
            var html = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($@"<html><body>
                    <span class=""file-size"">500 MB</span>
                    <script>window.open(""https://dl.{FastHostResolver.CanonicalDomain}/dl/abcdef#secret"")</script>
                    </body></html>", System.Text.Encoding.UTF8, "text/html")
            };
            html.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return html;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = $"https://{FastHostResolver.CanonicalDomain}/abc123/file.rar",
            FileName = "file.rar"
        };

        await resolver.ResolveItemMetadataAsync(item, cancellationToken: default, allowFastHostResolve: false);

        Assert.Null(item.DirectDownloadUrl);
        Assert.Equal($"https://{FastHostResolver.CanonicalDomain}/abc123/file.rar", item.OriginalUrl);
    }

    [Fact]
    public async Task ResolveItemMetadataAsync_FastHost_AutoResolveEnabled_ResolvesDirectUrl()
    {
        // Toggle ON: Direct link is extracted
        var mockHandler = new MockHttpHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("/dl/"))
            {
                var fileRes = new HttpResponseMessage(HttpStatusCode.OK);
                fileRes.Content.Headers.ContentLength = 524288000;
                fileRes.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "\"file.rar\""
                };
                return fileRes;
            }

            var html = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($@"<html><body>
                    <script>window.open(""https://dl.{FastHostResolver.CanonicalDomain}/dl/abcdef#secret"")</script>
                    </body></html>", System.Text.Encoding.UTF8, "text/html")
            };
            html.Content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return html;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var item = new DownloadItem
        {
            OriginalUrl = $"https://{FastHostResolver.CanonicalDomain}/abc123/file.rar",
            FileName = "file.rar"
        };

        await resolver.ResolveItemMetadataAsync(item, cancellationToken: default, allowFastHostResolve: true);

        Assert.Equal($"https://dl.{FastHostResolver.CanonicalDomain}/dl/abcdef#secret", item.DirectDownloadUrl);
    }

    [Fact]
    public async Task ResolvePackageMetadataAsync_WithTargetItems_ResolvesOnlySpecifiedTargetItems()
    {
        int probedCount = 0;
        var mockHandler = new MockHttpHandler(req =>
        {
            Interlocked.Increment(ref probedCount);
            var res = new HttpResponseMessage(HttpStatusCode.OK);
            res.Content.Headers.ContentLength = 1000;
            return res;
        });

        using var httpClient = new HttpClient(mockHandler);
        var resolver = new LinkMetadataResolverService(httpClient);

        var existingItem = new DownloadItem
        {
            OriginalUrl = "https://example.com/existing.bin",
            FileName = "existing.bin",
            TotalBytes = 500,
            IsMetadataResolved = true
        };

        var newItem = new DownloadItem
        {
            OriginalUrl = "https://example.com/new.bin",
            FileName = "new.bin",
            TotalBytes = 0,
            IsMetadataResolved = false
        };

        var package = new DownloadPackage
        {
            Name = "Example Package"
        };
        package.Items.Add(existingItem);
        package.Items.Add(newItem);

        await resolver.ResolvePackageMetadataAsync(package, targetItems: new[] { newItem });

        Assert.Equal(1, probedCount);
        Assert.True(newItem.IsMetadataResolved);
        Assert.Equal(1000, newItem.TotalBytes);
    }
}
