using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.SystemIntegration;
using Xunit;

namespace Reepax.Tests;

public class DownloadCookieRedirectTests
{
    [Fact]
    public async Task ProbeThenDownload_ReusesConnectionWithoutSharingItemCookies()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var url = $"http://{listener.LocalEndpoint}/data.bin";
        var directory = Directory.CreateTempSubdirectory("ProbeTransfer_");
        var path = Path.Combine(directory.FullName, "data.bin");
        var engine = new DownloadEngine { MaxConnectionsPerDownload = 1 };
        var probe = new DownloadItem { OriginalUrl = url, FileName = "data.bin", Cookies = "probe=one" };
        var item = new DownloadItem
        {
            OriginalUrl = url, DirectDownloadUrl = url, FileName = "data.bin",
            SaveFilePath = path, Cookies = "download=two", IsCustomName = true
        };
        async Task<string?> ReplyAsync(TcpClient socket, string method)
        {
            var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            Assert.StartsWith(method + " ", await reader.ReadLineAsync(token));
            string? cookie = null;
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
                if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                    cookie = line[7..].Trim();
            string response = "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nContent-Type: application/octet-stream\r\n" +
                (method == "HEAD" ? "Set-Cookie: extra=one\r\n\r\n" : "Connection: close\r\n\r\ndata");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
            return cookie;
        }
        try
        {
            var analysis = new LinkMetadataResolverService().ResolveItemMetadataAsync(probe, token);
            using var socket = await listener.AcceptTcpClientAsync(token);
            Assert.Equal("probe=one", await ReplyAsync(socket, "HEAD"));
            Assert.True(await analysis);
            Assert.Equal(4, probe.TotalBytes);

            var second = listener.AcceptTcpClientAsync(token).AsTask();
            var reuse = ReplyAsync(socket, "GET");
            var transfer = engine.ResumeDownloadAsync(item);
            if (await Task.WhenAny(second, reuse) == second)
            {
                using var extra = await second;
                await ReplyAsync(extra, "GET");
            }
            await transfer.WaitAsync(token);
            Assert.Equal(DownloadStatus.Completed, item.Status);
            Assert.Equal("data", File.ReadAllText(path));
            Assert.False(second.IsCompletedSuccessfully, "The file transfer opened another connection.");
            Assert.Equal("download=two", await reuse);
        }
        finally
        {
            timeout.Cancel();
            await engine.PauseAllAsync();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("https://source.invalid/object", HttpVersionPolicy.RequestVersionOrLower, 2)]
    [InlineData("https://source.invalid/object", HttpVersionPolicy.RequestVersionExact, 1)]
    [InlineData("http://source.invalid/object", HttpVersionPolicy.RequestVersionOrLower, 1)]
    public async Task Protocol_NegotiatesOnlyForFlexibleSecureTransfers(string url, HttpVersionPolicy policy, int major)
    {
        using var client = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            Assert.Equal(major == 2 ? HttpVersion.Version20 : HttpVersion.Version11, request.Version);
            Assert.Equal(policy, request.VersionPolicy);
            Assert.False(request.Headers.Contains("Referer"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })));
        using var message = new HttpRequestMessage(HttpMethod.Get, url) { VersionPolicy = policy };
        using var response = await client.SendAsync(message);
    }

    [Fact]
    public async Task Redirect_ReturningToOriginalHost_DoesNotRestorePrivateReferrer()
    {
        var observed = new List<string?>();
        using var client = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            observed.Add(request.Headers.Referrer?.AbsoluteUri);
            if (observed.Count == 3) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            redirect.Headers.Location = new Uri(observed.Count == 1 ? "https://other.invalid/file" : "https://source.invalid/end");
            return Task.FromResult(redirect);
        })));
        using var message = new HttpRequestMessage(HttpMethod.Get, "https://source.invalid/object");
        message.Headers.Referrer = new Uri("https://source.invalid/private?q=sample");
        using var response = await client.SendAsync(message);
        Assert.Equal(new[] { "https://source.invalid/private?q=sample", "https://source.invalid/", "https://source.invalid/" }, observed);
    }

    [Theory]
    [InlineData("https://source.invalid/file", "https://source.invalid:443/page?q=1#fragment", "https://source.invalid/page?q=1")]
    [InlineData("https://source.invalid/file", "https://user:example@source.invalid/path#fragment", "https://source.invalid/path")]
    [InlineData("https://source.invalid/file", "https://other.invalid/private?id=1", "https://other.invalid/")]
    [InlineData("https://source.invalid/file", "https://source.invalid:8443/private", "https://source.invalid:8443/")]
    [InlineData("http://source.invalid/file", "https://source.invalid/private", null)]
    [InlineData("https://source.invalid/file", "file:///private", null)]
    [InlineData("https://source.invalid/file", "invalid value", null)]
    public async Task Referrer_ExcludesCredentialsFragmentsAndCrossOriginPaths(string url, string value, string? expected)
    {
        string? actual = null;
        using var client = new HttpClient(new CookieRedirectHandler(new TestMockHttpMessageHandler((request, _) =>
        {
            actual = request.Headers.TryGetValues("Referer", out var headers) ? Assert.Single(headers) : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })));
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        message.Headers.TryAddWithoutValidation("Referer", value);
        using var response = await client.SendAsync(message);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferRequest_RedirectToDifferentHost_DoesNotForwardSourceCookies(bool metadata)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var source = new Uri($"http://localhost:{port}/download");
        var target = new Uri($"http://127.0.0.1:{port}/payload");
        var receivedCookies = new List<string?>();
        var receivedReferrers = new List<string?>();
        var receivedEncodings = new List<string?>();
        var directory = Directory.CreateTempSubdirectory("RedirectTransfer_");
        var server = Task.Run(async () =>
        {
            for (int hop = 0; hop < 2; hop++)
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                Assert.StartsWith(metadata ? "HEAD " : "GET ", await reader.ReadLineAsync(timeout.Token));
                string? cookie = null;
                string? referrer = null;
                string? encoding = null;
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
                {
                    if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                        cookie = line[7..].Trim();
                    if (line.StartsWith("Referer:", StringComparison.OrdinalIgnoreCase))
                        referrer = line[8..].Trim();
                    if (line.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase))
                        encoding = line[16..].Trim();
                }
                receivedCookies.Add(cookie);
                receivedReferrers.Add(referrer);
                receivedEncodings.Add(encoding);
                var response = hop == 0
                    ? $"HTTP/1.1 302 Found\r\nLocation: {target}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\n" + (metadata ? "" : "data");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
            }
        }, timeout.Token);
        try
        {
            string path = Path.Combine(directory.FullName, "payload.bin");
            var item = new DownloadItem
            {
                OriginalUrl = source.AbsoluteUri,
                DirectDownloadUrl = source.AbsoluteUri,
                Cookies = "session=synthetic",
                Referer = new Uri(source, "/page?ticket=synthetic#local").AbsoluteUri,
                FileName = "payload.bin",
                SaveFilePath = path,
                IsCustomName = true
            };
            if (metadata)
            {
                Assert.True(await LinkMetadataResolverService.Instance.ResolveItemMetadataAsync(item, timeout.Token));
                Assert.Equal(4, item.TotalBytes);
                Assert.False(File.Exists(path));
            }
            else
            {
                var engine = new DownloadEngine { MaxConnectionsPerDownload = 1 };
                try { await engine.ResumeDownloadAsync(item).WaitAsync(timeout.Token); }
                finally { await engine.PauseAllAsync(); }
                Assert.Equal(DownloadStatus.Completed, item.Status);
                Assert.Equal("data", File.ReadAllText(path));
            }
            await server;
            Assert.Equal("session=synthetic", receivedCookies[0]);
            Assert.Null(receivedCookies[1]);
            Assert.Equal(new Uri(source, "/page?ticket=synthetic").AbsoluteUri, receivedReferrers[0]);
            Assert.Equal(new Uri(source, "/").AbsoluteUri, receivedReferrers[1]);
            Assert.Equal(new[] { "identity", "identity" }, receivedEncodings);
        }
        finally
        {
            timeout.Cancel();
            listener.Stop();
            try { await server; } catch { }
            directory.Delete(recursive: true);
        }
    }
}
