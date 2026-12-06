using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tools;

/// <summary>
/// One web gateway the web tools may call: its base URL, the bearer key sent to it and
/// where the pair came from (for debug output; never contains the key).
/// </summary>
public sealed record WebGatewayRoute(string Url, string? ApiKey, string Source)
{
    public override string ToString() => $"{Source} {Url}";
}

/// <summary>
/// Resolves which web gateway(s) WebSearch / WebFetch use and whether each offers the
/// search / scrape services.
/// <para>
/// Routing is resolved per call from the session's ACTIVE backend, so concurrent sessions
/// on different backends route independently. Order:
/// <list type="number">
/// <item>The active backend's <c>web_gateway</c> with its gateway key
///   (<c>backend-secrets.json</c> entry <c>&lt;name&gt;@web_gateway</c>), or the backend's own
///   model key when no separate gateway key is stored.</item>
/// <item>The global <c>web.gateway</c> with the global gateway key (secrets entry
///   <c>@web_gateway</c>); without one, the default backend key (<c>llm.api_key</c>), as before.</item>
/// <item>Legacy implicit gateway: when <c>web.gateway</c> is unset, <c>llm.endpoint</c> is
///   tried as a gateway with the default key, because the bundled stack serves the model
///   and the web services behind the same proxy. Logged once; disable with
///   <c>web.endpoint_as_gateway=false</c>.</item>
/// </list>
/// When no route succeeds the tools use their direct providers.
/// </para>
/// Capabilities (<c>GET /services</c>) are probed once per gateway URL and cached.
/// </summary>
public static class GatewayCapabilities
{
    public enum WebService { Search, Scrape }

    private readonly record struct Capabilities(bool Search, bool Scrape);

    internal static HttpMessageHandler? HandlerOverride { get; set; }

    private static HttpClient? _http;
    private static HttpClient Http => _http ??= HandlerOverride is null
        ? new HttpClient { Timeout = TimeSpan.FromSeconds(5) }
        : new HttpClient(HandlerOverride, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };

    private sealed record CacheEntry(Task<Capabilities> Probe, DateTimeOffset At);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    // A probe that found no services (gateway down, 401, bad JSON) is retried after this
    // long, so a gateway that comes up later is picked up without a restart.
    internal static TimeSpan NegativeCacheTtl { get; set; } = TimeSpan.FromSeconds(60);

    private static int _endpointFallbackLogged;

    /// <summary>Process-wide registry used when a tool context carries none (set at startup).</summary>
    public static BackendRegistry? SharedRegistry => ContextResolver.Shared.Registry;

    /// <summary>Clears the per-gateway capability cache (tests; config reloads).</summary>
    public static void ResetCache()
    {
        Cache.Clear();
        _http = null;
    }

    /// <summary>Legacy single-gateway view: the first route for the default backend.</summary>
    public static string? ResolveGateway(AppConfig config) =>
        ResolveRoutes(config, null, null).FirstOrDefault()?.Url;

    /// <summary>Ordered gateway routes for a session on <paramref name="activeBackend"/>.</summary>
    public static IReadOnlyList<WebGatewayRoute> ResolveRoutes(
        AppConfig config, string? activeBackend, BackendRegistry? registry)
    {
        var routes = new List<WebGatewayRoute>();
        void AddRoute(string? url, string? key, string source)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            // Inside a container a loopback gateway (as stored in a host-mounted
            // backends.json/settings.json) means the Docker host, like LLM endpoints.
            var trimmed = LoopbackAlias.Apply(url.Trim()).TrimEnd('/');
            if (routes.Any(r => string.Equals(r.Url, trimmed, StringComparison.OrdinalIgnoreCase))) return;
            routes.Add(new WebGatewayRoute(trimmed, string.IsNullOrEmpty(key) ? null : key, source));
        }

        var defaultKey = DefaultKey(config, registry);

        if (registry is not null)
        {
            var name = !string.IsNullOrWhiteSpace(activeBackend) && registry.Has(activeBackend)
                ? activeBackend!
                : registry.DefaultName;
            var def = registry.Get(name);
            if (!string.IsNullOrWhiteSpace(def?.WebGateway))
            {
                var key = registry.GetWebGatewayKey(name) ?? registry.GetKey(name);
                if (string.IsNullOrEmpty(key) && name.Equals(BackendRegistry.DefaultBackendName, StringComparison.OrdinalIgnoreCase))
                    key = defaultKey;
                AddRoute(def!.WebGateway, key, $"backend:{name}");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.Web.Gateway))
        {
            var globalKey = registry?.GetWebGatewayKey(null) ?? defaultKey;
            AddRoute(config.Web.Gateway, globalKey, "global");
        }
        else if (config.Web.EndpointAsGatewayEnabled && !string.IsNullOrWhiteSpace(config.Llm.Endpoint))
        {
            if (Interlocked.Exchange(ref _endpointFallbackLogged, 1) == 0)
                Log.Info("Web gateway: web.gateway is unset, so llm.endpoint is tried as the gateway " +
                         "(set web.gateway, or web.endpoint_as_gateway=false to use direct providers only).");
            AddRoute(config.Llm.Endpoint, defaultKey, "endpoint");
        }

        return routes;
    }

    private static string? DefaultKey(AppConfig config, BackendRegistry? registry)
    {
        var key = registry?.GetKey(BackendRegistry.DefaultBackendName);
        return string.IsNullOrEmpty(key) ? config.Llm.ApiKey : key;
    }

    /// <summary>
    /// Routes (in order) that offer <paramref name="service"/> for this tool call. An explicit
    /// <c>web.search</c> / <c>web.scrape</c> override wins: false → none, true → every route
    /// without probing.
    /// </summary>
    public static async Task<IReadOnlyList<WebGatewayRoute>> EnabledRoutesAsync(
        ToolContext context, WebService service, CancellationToken ct)
    {
        var registry = context.Backends ?? SharedRegistry;
        // Pick up backends.json / backend-secrets.json edits made by another process
        // (CLI, extension) since the last call; two stat calls when nothing changed.
        registry?.RefreshFromDisk();
        return await EnabledRoutesAsync(context.Config, context.Session?.ActiveBackend, registry, service, ct);
    }

    public static async Task<IReadOnlyList<WebGatewayRoute>> EnabledRoutesAsync(
        AppConfig config, string? activeBackend, BackendRegistry? registry, WebService service, CancellationToken ct)
    {
        var configOverride = service == WebService.Search
            ? config.Web.SearchEnabled
            : config.Web.ScrapeEnabled;
        if (configOverride == false)
            return [];

        var routes = ResolveRoutes(config, activeBackend, registry);
        if (configOverride == true)
            return routes;

        var enabled = new List<WebGatewayRoute>();
        foreach (var route in routes)
        {
            var caps = await ProbeAsync(route).WaitAsync(ct);
            if (service == WebService.Search ? caps.Search : caps.Scrape)
                enabled.Add(route);
        }
        return enabled;
    }

    /// <summary>Legacy check against the default backend's routes.</summary>
    public static async Task<bool> IsEnabledAsync(
        AppConfig config, WebService service, CancellationToken ct)
        => (await EnabledRoutesAsync(config, null, null, service, ct)).Count > 0;

    private static Task<Capabilities> ProbeAsync(WebGatewayRoute route)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = Cache.GetOrAdd(route.Url, _ => new CacheEntry(FetchAsync(route.Url, route.ApiKey), now));
        if (entry.Probe.IsCompletedSuccessfully
            && entry.Probe.Result == default
            && now - entry.At > NegativeCacheTtl)
        {
            var fresh = new CacheEntry(FetchAsync(route.Url, route.ApiKey), now);
            entry = Cache.TryUpdate(route.Url, fresh, entry) ? fresh : Cache[route.Url];
        }
        return entry.Probe;
    }

    private static async Task<Capabilities> FetchAsync(string gateway, string? apiKey)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{gateway}/services");
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                return default;

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new Capabilities(
                Search: IsTrue(root, "search"),
                Scrape: IsTrue(root, "scrape"));
        }
        catch
        {
            return default;
        }
    }

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => el.GetString()?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on",
            _ => false,
        };
}
