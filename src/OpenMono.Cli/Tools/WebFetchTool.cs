using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Permissions;

namespace OpenMono.Tools;

public sealed partial class WebFetchTool : ToolBase
{
    public override string Name => "WebFetch";
    public override string Description => "Fetch a web page and extract its text content. Returns the page text with HTML tags stripped.";
    public override bool IsConcurrencySafe => true;
    public override bool IsReadOnly => true;

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddString("url", "The URL to fetch")
        .AddInteger("max_length", "Maximum characters to return (default: 20000)")
        .AddBoolean("render", "Force a real browser instead of a plain HTTP fetch (slower; for JS-heavy or bot-protected pages). Only applies when the Scrapling gateway is enabled. Default: false")
        .AddBoolean("headless", "When the browser is used, run it headless. Set false for headed mode (requires a display on the scrape host). Default: true")
        .AddProperty("headers", new
        {
            type = "object",
            description = "Optional HTTP headers to send",
            additionalProperties = new { type = "string" }
        })
        .Require("url");

    private static readonly HttpClient Http = CreateGuardedClient();

    private static HttpClient CreateGuardedClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectCallback = GuardedConnectAsync,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        // Browser-like headers so bot walls don't reject the fast path outright;
        // the Scrapling browser retry is the fallback when this still gets blocked.
        client.DefaultRequestHeaders.Add("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add(
            "Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
        client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
        return client;
    }

    private static async ValueTask<Stream> GuardedConnectAsync(
        SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        var target = addresses.FirstOrDefault(a => !IsBlockedAddress(a));
        if (target is null)
            throw new HttpRequestException(
                $"Blocked: '{host}' resolves to a private, loopback, or link-local address — " +
                "refusing to connect (SSRF protection).");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(target, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static readonly HttpClient ScrapeHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(90),
    };

    // Test seam: stub the direct fetch so a non-blocked URL can fail fast
    // without dialing it. Null in production — the guarded static client is used.
    // The scrape client stays real; tests point it at a local gateway.
    private readonly HttpClient? _directOverride;

    public WebFetchTool()
        : this(null)
    {
    }

    internal WebFetchTool(HttpMessageHandler? directHandler)
    {
        _directOverride = directHandler is null
            ? null
            : new HttpClient(directHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public override IReadOnlyList<Capability> RequiredCapabilities(JsonElement input)
    {
        var url = input.TryGetProperty("url", out var u) ? u.GetString() : null;
        if (string.IsNullOrEmpty(url))
            return [];
        return [NetworkEgressCap.FromUrl(url)];
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
    {
        var url = input.GetProperty("url").GetString()!;
        var maxLength = input.TryGetProperty("max_length", out var ml) ? ml.GetInt32() : 20_000;
        var render = input.TryGetProperty("render", out var r) && r.ValueKind == JsonValueKind.True;
        var headless = !input.TryGetProperty("headless", out var h) || h.ValueKind != JsonValueKind.False;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "http" && uri.Scheme != "https"))
            return ToolResult.Error($"Invalid URL: {url}");

        // Scrape routes come from the session's active backend (backend web_gateway →
        // global web.gateway → legacy llm.endpoint), resolved per call.
        var routes = await GatewayCapabilities.EnabledRoutesAsync(context, GatewayCapabilities.WebService.Scrape, ct);
        var canScrape = routes.Count > 0;

        // The scrape gateway fetches on our behalf. Apply the same address
        // guard before any scrape route (render=true goes there first; a
        // non-success direct fetch, including this guard's own refusal, would
        // otherwise fall through to it). A blocked URL is never re-sent.
        if (canScrape && await ResolvesToBlockedAddressAsync(uri, ct))
            return ToolResult.Error(
                $"Blocked: {url} resolves to a private, loopback, or link-local address — " +
                "refusing to fetch (SSRF protection).");

        // Explicit render=true with a browser available: go straight to Scrapling
        // (the caller already asked for a browser) and fall back to plain HTTP on error.
        if (render && canScrape)
        {
            var viaGateway = await TryScraplingRoutesAsync(routes, url, maxLength, render, headless, context, ct);
            if (viaGateway is not null)
                return viaGateway;
            context.OnDebug?.Invoke("WebFetch: no Scrapling gateway route answered; falling back to direct fetch");
            return await DirectFetchAsync(uri, url, input, maxLength, ct);
        }

        // Plain HTTP first (fast path). When it fails and a Scrapling browser is
        // available, route the URL through the browser (bot walls and JS-heavy pages
        // typically reject plain HTTP but succeed rendered) instead of returning the
        // plain-fetch error directly.
        var direct = await DirectFetchAsync(uri, url, input, maxLength, ct);
        if (direct.Class == ResultClass.Success || !canScrape)
            return direct;

        context.OnDebug?.Invoke($"WebFetch: plain fetch failed ({direct.ModelPreview.Split('\n')[0]}); retrying via Scrapling browser");
        var retried = await TryScraplingRoutesAsync(routes, url, maxLength, render, headless, context, ct);
        if (retried is not null)
            return retried;
        context.OnDebug?.Invoke("WebFetch: Scrapling retry failed on every route; returning plain-fetch result");
        return direct;
    }

    private static async Task<ToolResult?> TryScraplingRoutesAsync(
        IReadOnlyList<WebGatewayRoute> routes, string url, int maxLength, bool render, bool headless,
        ToolContext context, CancellationToken ct)
    {
        foreach (var route in routes)
        {
            try
            {
                return await ScraplingFetchAsync(route.Url, route.ApiKey, url, maxLength, render, headless, ct);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) throw;
                context.OnDebug?.Invoke($"WebFetch: Scrapling gateway {route} unavailable ({ex.Message})");
            }
        }
        return null;
    }

    private static async Task<ToolResult> ScraplingFetchAsync(
        string gateway, string? apiKey, string url, int maxLength, bool render, bool headless, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            url,
            max_length = maxLength,
            format = "markdown",
            render,
            headless,
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{gateway.TrimEnd('/')}/scrape")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await ScrapeHttp.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number
            ? s.GetInt32() : 200;

        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            throw new HttpRequestException($"scrape error: {errEl.GetString()}");

        var content = root.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        if (content.Length > maxLength)
            content = content[..maxLength] + $"\n\n... (truncated at {maxLength} chars)";

        return ToolResult.Success($"[{status}] {url} ({content.Length} chars)\n\n{content}");
    }

    private async Task<ToolResult> DirectFetchAsync(
        Uri uri, string url, JsonElement input, int maxLength, CancellationToken ct)
    {
        try
        {
            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return ToolResult.Error($"Could not resolve host for {url}: {ex.Message}");
            }

            if (addresses.Length == 0 || addresses.Any(IsBlockedAddress))
                return ToolResult.Error(
                    $"Blocked: {url} resolves to a private, loopback, or link-local address — " +
                    "refusing to fetch (SSRF protection).");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);

            if (input.TryGetProperty("headers", out var headers))
            {
                foreach (var header in headers.EnumerateObject())
                    request.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
            }

            using var response = await (_directOverride ?? Http).SendAsync(request, ct);
            var statusCode = (int)response.StatusCode;

            if (!response.IsSuccessStatusCode)
                return ToolResult.Error($"HTTP {statusCode} {response.StatusCode} for {url}");

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var body = await response.Content.ReadAsStringAsync(ct);

            string text;
            if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
                text = ExtractTextFromHtml(body);
            else
                text = body;

            if (text.Length > maxLength)
                text = text[..maxLength] + $"\n\n... (truncated at {maxLength} chars, total: {text.Length})";

            return ToolResult.Success($"[{statusCode}] {url} ({text.Length} chars)\n\n{text}");
        }
        catch (TaskCanceledException)
        {
            return ToolResult.Error($"Request timed out (30s): {url}");
        }
        catch (HttpRequestException ex)
        {
            return ToolResult.Error($"HTTP error fetching {url}: {ex.Message}");
        }
    }

    /// <summary>
    /// True when <paramref name="uri"/> is a literal private/loopback/link-local
    /// address, or DNS resolves it to one. A resolution failure is not a hit:
    /// the direct fetch reports that, and a scrape route may still resolve a
    /// public name this process cannot.
    /// </summary>
    private static async Task<bool> ResolvesToBlockedAddressAsync(Uri uri, CancellationToken ct)
    {
        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal))
            return IsBlockedAddress(literal);

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            return addresses.Length == 0 || addresses.Any(IsBlockedAddress);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0) return true;
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;

        return false;
    }

    private static string ExtractTextFromHtml(string html)
    {

        var cleaned = ScriptPattern().Replace(html, " ");
        cleaned = StylePattern().Replace(cleaned, " ");

        cleaned = TagPattern().Replace(cleaned, " ");

        cleaned = WebUtility.HtmlDecode(cleaned);

        cleaned = WhitespacePattern().Replace(cleaned, " ");

        var lines = cleaned.Split('\n', StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0);

        return string.Join('\n', lines).Trim();
    }

    [GeneratedRegex(@"<script[^>]*>[\s\S]*?</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptPattern();

    [GeneratedRegex(@"<style[^>]*>[\s\S]*?</style>", RegexOptions.IgnoreCase)]
    private static partial Regex StylePattern();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex WhitespacePattern();
}
