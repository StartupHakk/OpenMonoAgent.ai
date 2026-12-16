using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Tools;

/// <summary>
/// WebFetch's private-address guard must run before any Scrapling route.
/// A blocked URL is refused for both render=true (scrape first) and the
/// plain-fetch fallback. A non-blocked URL still uses the direct fetch, and
/// still falls back to Scrapling when that fetch is not a success.
/// </summary>
[Collection("WebGatewayProbe")]
public class WebFetchToolTests
{
    public WebFetchToolTests()
    {
        LoopbackAlias.Set(null);
        GatewayCapabilities.ResetCache();
    }

    [Theory]
    [InlineData("http://127.0.0.1/secret", false)]
    [InlineData("http://127.0.0.1/secret", true)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", true)]
    [InlineData("http://10.1.2.3/internal", false)]
    [InlineData("http://10.1.2.3/internal", true)]
    [InlineData("http://[::1]/secret", false)]
    [InlineData("http://[::1]/secret", true)]
    public async Task BlockedUrl_WithScrapeRoute_IsRefusedBeforeScrapling(string url, bool render)
    {
        await using var scrape = new ScrapeGateway();
        var result = await new WebFetchTool().ExecuteAsync(
            Input(url, render), Context(scrape.BaseUrl, scrape: true), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Class.Should().Be(ResultClass.InvalidInput);
        result.Content.Should().Contain("SSRF protection");
        result.Content.Should().NotContain("SCRAPED-BODY");
        scrape.Hits.Should().Be(0, because: "a blocked URL must not be sent to Scrapling");
    }

    [Fact]
    public async Task Localhost_WithScrapeRoute_IsRefusedBeforeScrapling()
    {
        // DNS, not a literal: localhost resolves to loopback and must still
        // be refused before the scrape route sees it.
        await using var scrape = new ScrapeGateway();
        var result = await new WebFetchTool().ExecuteAsync(
            Input("http://localhost/secret", render: false),
            Context(scrape.BaseUrl, scrape: true), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("SSRF protection");
        scrape.Hits.Should().Be(0);
    }

    [Fact]
    public async Task BlockedUrl_WithoutScrapeRoute_IsStillRefused()
    {
        await using var scrape = new ScrapeGateway();
        var result = await new WebFetchTool().ExecuteAsync(
            Input("http://169.254.169.254/latest/meta-data", render: false),
            Context(scrape.BaseUrl, scrape: false), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("SSRF protection");
        scrape.Hits.Should().Be(0);
    }

    [Fact]
    public async Task PublicUrl_DirectFailure_FallsBackToScrapling()
    {
        // 192.0.2.1 is TEST-NET-1: not private, loopback, or link-local, so
        // the guard must let it through. The direct fetch is a non-success;
        // Scrapling is the fallback and must still run.
        await using var scrape = new ScrapeGateway();
        var direct = new StubHandler(_ => Response(HttpStatusCode.ServiceUnavailable, "nope"));
        var tool = new WebFetchTool(direct);
        const string url = "http://192.0.2.1/page";

        var result = await tool.ExecuteAsync(
            Input(url, render: false), Context(scrape.BaseUrl, scrape: true), CancellationToken.None);

        direct.Calls.Should().Be(1);
        scrape.Hits.Should().Be(1);
        scrape.LastUrl.Should().Be(url);
        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("SCRAPED-BODY");
    }

    [Fact]
    public async Task PublicUrl_DirectSuccess_DoesNotCallScrapling()
    {
        await using var scrape = new ScrapeGateway();
        var direct = new StubHandler(_ => Response(HttpStatusCode.OK, "PUBLIC-PAGE", "text/plain"));
        var tool = new WebFetchTool(direct);

        var result = await tool.ExecuteAsync(
            Input("http://192.0.2.1/page", render: false),
            Context(scrape.BaseUrl, scrape: true), CancellationToken.None);

        direct.Calls.Should().Be(1);
        scrape.Hits.Should().Be(0);
        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("PUBLIC-PAGE");
        result.Content.Should().NotContain("SCRAPED-BODY");
    }

    [Fact]
    public async Task PublicUrl_RenderTrue_UsesScraplingFirst()
    {
        await using var scrape = new ScrapeGateway();
        var direct = new StubHandler(_ => Response(HttpStatusCode.OK, "PUBLIC-PAGE", "text/plain"));
        var tool = new WebFetchTool(direct);
        const string url = "http://192.0.2.1/rendered";

        var result = await tool.ExecuteAsync(
            Input(url, render: true), Context(scrape.BaseUrl, scrape: true), CancellationToken.None);

        direct.Calls.Should().Be(0, because: "render=true goes to Scrapling before the direct fetch");
        scrape.Hits.Should().Be(1);
        scrape.LastUrl.Should().Be(url);
        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("SCRAPED-BODY");
    }

    private static JsonElement Input(string url, bool render)
    {
        var json = JsonSerializer.Serialize(new { url, render });
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static ToolContext Context(string gateway, bool scrape)
    {
        var config = new AppConfig { WorkingDirectory = "/tmp" };
        config.Web.Gateway = gateway;
        config.Web.Scrape = scrape ? "true" : "false";
        config.Web.EndpointAsGateway = "false";
        return new ToolContext
        {
            ToolRegistry = new ToolRegistry(),
            Session = new SessionState(),
            Permissions = new PermissionEngine(config, new TerminalRenderer(), new TerminalRenderer()),
            Config = config,
            WorkingDirectory = "/tmp",
            WriteOutput = _ => { },
            AskUser = (_, _) => Task.FromResult(""),
        };
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body, string mediaType = "text/plain")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class ScrapeGateway : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly object _gate = new();
        private int _hits;
        private string? _lastUrl;

        public string BaseUrl { get; }
        public int Hits { get { lock (_gate) return _hits; } }
        public string? LastUrl { get { lock (_gate) return _lastUrl; } }

        public ScrapeGateway()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }

                if (!ctx.Request.Url?.AbsolutePath.Equals("/scrape", StringComparison.Ordinal) ?? true)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }

                string raw;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    raw = await reader.ReadToEndAsync();

                string? url = null;
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                        url = u.GetString();
                }
                catch (JsonException)
                {
                    // Count the hit anyway: a scrape request that we cannot parse
                    // is still a request the guard failed to stop.
                }

                lock (_gate)
                {
                    _hits++;
                    _lastUrl = url;
                }

                var body = """{"status":200,"content":"SCRAPED-BODY"}""";
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _loop; } catch { /* listener stopped */ }
            _listener.Close();
            _stop.Dispose();
        }
    }
}
