using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Config;
using OpenMono.Permissions;

namespace OpenMono.Tools;

public sealed partial class WebSearchTool : ToolBase
{
    public override string Name => "WebSearch";
    public override string Description =>
        "Search the web. Returns titles, URLs, and snippets for the top results. " +
        "If the web search is blocked or returns no results, keyless Wikipedia results are " +
        "automatically appended (tagged '(wikipedia)') so you still get a real answer. " +
        "For stable reference/encyclopedic content, you can also fetch a specific article " +
        "directly with WebFetch (e.g. https://en.wikipedia.org/wiki/<topic>).";
    public override bool IsConcurrencySafe => true;
    public override bool IsReadOnly => true;

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddString("query", "The search query")
        .AddInteger("max_results", "Maximum number of results (default: 8, max: 20)")
        .Require("query");

    private readonly HttpClient _http;

    public WebSearchTool()
        : this(new SocketsHttpHandler())
    {
    }

    // Allows tests to inject a fake HttpMessageHandler to drive the blocked / empty /
    // success paths deterministically without hitting the network.
    internal WebSearchTool(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            // No default User-Agent: it is set per-request (SearxngSearchAsync and
            // TryEndpointAsync each choose their own), because mixing a default with a
            // per-request header would emit a duplicate User-Agent line.
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    // Identifying UA for our own gateway traffic.
    private const string AgentUserAgent = "OpenMono.ai/0.1 (coding-agent)";

    // Browser-like UA used for the DuckDuckGo fallback endpoints. DDG flags the
    // agent UA ("OpenMono.ai/0.1 (coding-agent)") and, when its IP-level
    // rate-limiting kicks in, returns a bot-challenge page. A standard browser UA
    // is less likely to be flagged and is what most public parsers send.
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private static readonly (string Name, string Url)[] DuckDuckGoEndpoints =
    [
        ("html", "https://html.duckduckgo.com/html/"),
        ("lite", "https://lite.duckduckgo.com/lite/"),
    ];

    public override IReadOnlyList<Capability> RequiredCapabilities(JsonElement input) =>
    [
        new NetworkEgressCap("duckduckgo.com", 443, "https"),
        new NetworkEgressCap("html.duckduckgo.com", 443, "https"),
        new NetworkEgressCap("lite.duckduckgo.com", 443, "https"),
        new NetworkEgressCap("www.mojeek.com", 443, "https"),
        new NetworkEgressCap("api.search.brave.com", 443, "https"),
        new NetworkEgressCap("en.wikipedia.org", 443, "https"),
    ];

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
    {
        var query = input.GetProperty("query").GetString()!;
        var maxResults = input.TryGetProperty("max_results", out var mr) ? Math.Min(mr.GetInt32(), 20) : 8;

        // Gateway routes are resolved per call from the session's active backend
        // (backend web_gateway → global web.gateway → legacy llm.endpoint). Each route
        // is tried in order; when none answers, the direct providers run as before.
        var routes = await GatewayCapabilities.EnabledRoutesAsync(context, GatewayCapabilities.WebService.Search, ct);
        if (routes.Count > 0)
        {
            string? lastError = null;
            foreach (var route in routes)
            {
                try
                {
                    var hits = await SearxngFetchHitsAsync(route.Url, route.ApiKey, query, maxResults, ct);
                    var weakReason = ClassifySearxngWeakness(hits, query, context.Config.Web);
                    if (weakReason is null)
                    {
                        context.OnDebug?.Invoke($"WebSearch: SearXNG via {route} returned a good answer; fallback not triggered.");
                        return RenderWithProvenance(query, hits, ["SearXNG"], fallbackRan: false, reason: null);
                    }

                    context.OnDebug?.Invoke($"WebSearch: SearXNG via {route} answer weak ({weakReason}); running fallback chain.");
                    return await FallbackMergeFromSearxngAsync(query, maxResults, context, ct, hits, weakReason);
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) throw;
                    lastError = ex.Message;
                    context.OnDebug?.Invoke($"WebSearch: SearXNG gateway {route} unavailable ({ex.Message}); trying next route");
                }
            }

            context.OnDebug?.Invoke($"WebSearch: no gateway route answered ({lastError}); falling back to DuckDuckGo");
            return await FallbackMergeFromSearxngAsync(query, maxResults, context, ct, [], "gateway error");
        }

        return await FallbackWithWikipediaAnchorAsync(query, maxResults, context, ct);
    }

    /// <summary>
    /// The no-key fallback path. Runs the DuckDuckGo search, and — when it yields
    /// nothing useful (blocked / error / true-empty) — merges a few keyless Wikipedia
    /// REST results so the model still gets a real answer instead of a dead end. The
    /// anchor is best-effort: any failure is swallowed and the original (honest) result
    /// is returned, so it can never turn an error into a false success.
    /// </summary>
    private async Task<ToolResult> FallbackWithWikipediaAnchorAsync(
        string query, int maxResults, ToolContext context, CancellationToken ct)
    {
        var result = await DuckDuckGoSearchAsync(query, maxResults, context.OnDebug, ct);

        if (result.Class == ResultClass.Success)
            return result;

        // DuckDuckGo gave nothing useful — try keyless/tertiary engines before
        // declaring failure. Best-effort: any exception is swallowed and the honest
        // DDG outcome is kept.
        var tertiary = await TertiarySearchAsync(query, maxResults, context, ct);
        if (tertiary is not null)
            return tertiary;

        // Only merge the anchor into a genuine web-search failure/empty — never into a
        // success. A success already has real results to surface.
        if (result.Class is not (ResultClass.Empty or ResultClass.InvalidInput))
            return result;

        if (!context.Config.Web.WikipediaAnchorEnabled)
            return result;

        List<SearchResult>? wiki;
        try
        {
            wiki = await WikipediaSearchAsync(query, WikiResultLimit, ct);
        }
        catch
        {
            // The anchor is optional enrichment; a failure must not mask the real result.
            context.OnDebug?.Invoke("WebSearch: Wikipedia anchor unavailable");
            return result;
        }

        if (wiki is { Count: > 0 })
        {
            // Keep the honest web-search outcome (blocked/empty message) and append the
            // anchor results below it, so the model still sees a real answer.
            var combined = new System.Text.StringBuilder()
                .Append(result.ModelPreview.TrimEnd())
                .AppendLine()
                .AppendLine()
                .Append(RenderResults(query, wiki).ModelPreview)
                .AppendLine()
                .Append("(Wikipedia results are added because the web search returned no usable results; they are a reliable keyless fallback.)");
            return ToolResult.Success(combined.ToString().TrimEnd());
        }

        return result;
    }

    private static int WikiResultLimit => 3;

    private async Task<ToolResult> FallbackMergeFromSearxngAsync(
        string query,
        int maxResults,
        ToolContext context,
        CancellationToken ct,
        List<SearchResult> keptHits,
        string fallbackReason)
    {
        var providers = new List<string>();
        if (keptHits.Count > 0)
            providers.Add("SearXNG");

        List<SearchResult> fallbackHits = [];
        ToolResult? honest = null;

        try
        {
            var (ddgResult, ddgHits) = await DuckDuckGoSearchWithHitsAsync(query, maxResults, context.OnDebug, ct);
            honest = ddgResult;
            if (ddgHits.Count > 0)
            {
                providers.Add("DuckDuckGo");
                fallbackHits = ddgHits;
            }
            else
            {
                try
                {
                    var braveKey = context.Config.Web.BraveApiKey;
                    if (!string.IsNullOrWhiteSpace(braveKey))
                    {
                        var brave = await BraveSearchAsync(braveKey, query, maxResults, ct);
                        if (brave.Count > 0)
                        {
                            providers.Add("Brave");
                            fallbackHits = brave;
                            context.OnDebug?.Invoke("WebSearch: DuckDuckGo chain failed; Brave API returned results.");
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    context.OnDebug?.Invoke($"WebSearch: Brave fallback failed ({ex.Message})");
                }

                if (fallbackHits.Count == 0)
                {
                    try
                    {
                        var mojeek = await MojeekSearchAsync(query, maxResults, ct);
                        if (mojeek.Count > 0)
                        {
                            providers.Add("Mojeek");
                            fallbackHits = mojeek;
                            context.OnDebug?.Invoke("WebSearch: DuckDuckGo chain failed; Mojeek returned results.");
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        context.OnDebug?.Invoke($"WebSearch: Mojeek fallback failed ({ex.Message})");
                    }
                }

                if (fallbackHits.Count == 0
                    && context.Config.Web.WikipediaAnchorEnabled
                    && ddgResult.Class is ResultClass.Empty or ResultClass.InvalidInput)
                {
                    try
                    {
                        var wiki = await WikipediaSearchAsync(query, WikiResultLimit, ct);
                        if (wiki.Count > 0)
                        {
                            providers.Add("Wikipedia");
                            fallbackHits = wiki;
                        }
                    }
                    catch
                    {
                        context.OnDebug?.Invoke("WebSearch: Wikipedia anchor unavailable");
                    }
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            context.OnDebug?.Invoke($"WebSearch: fallback chain failed ({ex.Message})");
        }

        var merged = MergeByNormalizedUrl(keptHits, fallbackHits, maxResults);
        context.OnDebug?.Invoke(
            $"WebSearch: fallback triggered ({fallbackReason}); providers: [{string.Join(", ", providers)}]; results: {merged.Count}.");

        if (merged.Count > 0)
            return RenderWithProvenance(query, merged, providers, fallbackRan: true, reason: fallbackReason);

        // Nothing usable from SearXNG or fallback. Keep the honest DDG/empty outcome
        // when we have one, plus provenance; never hide a partial SearXNG list (merged
        // already covered that case).
        var provenance = FormatProvenance(providers, fallbackRan: true, reason: fallbackReason);
        if (honest is { Class: ResultClass.InvalidInput })
            return ToolResult.Error($"{honest.ModelPreview.TrimEnd()}\n\n{provenance}");

        return ToolResult.Success($"No results found for: {query}\n\n{provenance}");
    }

    internal static string? ClassifySearxngWeakness(IReadOnlyList<SearchResult> hits, string query, WebConfig web)
    {
        if (hits.Count == 0)
            return "empty";

        if (hits.Count < web.SearchMinResultsOrDefault)
            return "below minimum result count";

        // A usable answer whose results all sit on one registrable host is weak even
        // when the hit count is high — guard requires enough hits for the signal to
        // be meaningful (a focused 3-hit docs answer must not trip this).
        if (hits.Count >= 4)
        {
            var topShare = hits
                .GroupBy(h => RegistrableDomain(h.Url), StringComparer.Ordinal)
                .Select(g => (double)g.Count() / hits.Count)
                .Max();
            if (topShare + 1e-9 >= web.SearchWeakSameHostRatioOrDefault)
                return "dominated by a single host";
        }

        var terms = MeaningfulQueryTerms(query);
        if (terms.Count == 0)
            return null;

        var zeroOverlap = hits.Count(h => !HasTermOverlap(h, terms));
        var fraction = (double)zeroOverlap / hits.Count;
        if (fraction + 1e-9 >= web.SearchWeakOverlapThresholdOrDefault)
            return "low term overlap";

        return null;
    }

    internal static string RegistrableDomain(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url.Trim().ToLowerInvariant();

        var host = uri.Host.ToLowerInvariant();
        var labels = host.Split('.');
        return labels.Length <= 2 ? host : string.Join(".", labels[^2..]);
    }

    internal static HashSet<string> MeaningfulQueryTerms(string query)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in System.Text.RegularExpressions.Regex.Split(query.ToLowerInvariant(), @"[^a-z0-9]+"))
        {
            if (raw.Length < 3 || QueryStopwords.Contains(raw))
                continue;
            terms.Add(raw);
        }
        return terms;
    }

    private static bool HasTermOverlap(SearchResult hit, HashSet<string> terms)
    {
        var haystack = $"{hit.Title} {hit.Snippet} {hit.Url}".ToLowerInvariant();
        foreach (var term in terms)
        {
            if (haystack.Contains(term, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> QueryStopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "but", "if", "then", "else", "when", "at", "by", "for",
        "in", "of", "on", "to", "up", "via", "as", "is", "it", "its", "be", "from", "with",
        "without", "this", "that", "these", "those", "into", "over", "after", "before", "about",
        "between", "through", "during", "under", "again", "further", "once", "here", "there",
        "all", "any", "both", "each", "few", "more", "most", "other", "some", "such", "no",
        "nor", "not", "only", "own", "same", "so", "than", "too", "very", "can", "will", "just",
        "should", "now", "how", "what", "which", "who", "whom", "why", "where", "vs", "using",
        // Generic words that match huge numbers of off-topic pages (dictionary,
        // control-panel, marketing, encyclopedia hits). Distinctive identifiers
        // like JsonDocument, TryGetProperty, cpp or CUDA stay meaningful.
        "system", "llama", "use", "text", "server", "open", "windows", "guide", "news",
        "home", "page", "official", "wikipedia",
    };

    internal static List<SearchResult> MergeByNormalizedUrl(
        IEnumerable<SearchResult> primary, IEnumerable<SearchResult> secondary, int maxResults)
    {
        var merged = new List<SearchResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in primary.Concat(secondary))
        {
            if (merged.Count >= maxResults) break;
            var key = NormalizeUrl(hit.Url);
            if (!seen.Add(key)) continue;
            merged.Add(hit);
        }
        return merged;
    }

    internal static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url.Trim().TrimEnd('/').ToLowerInvariant();

        var builder = new UriBuilder(uri) { Fragment = "" };
        var path = builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (!string.IsNullOrEmpty(uri.Query))
            path += uri.Query;
        return path.ToLowerInvariant();
    }

    private static ToolResult RenderWithProvenance(
        string query, List<SearchResult> results, IReadOnlyList<string> providers, bool fallbackRan, string? reason)
    {
        var rendered = RenderResults(query, results).ModelPreview.TrimEnd();
        return ToolResult.Success($"{rendered}\n\n{FormatProvenance(providers, fallbackRan, reason)}");
    }

    internal static string FormatProvenance(IReadOnlyList<string> providers, bool fallbackRan, string? reason)
    {
        var source = providers.Count == 0 ? "none" : string.Join(", ", providers);
        if (!fallbackRan)
            return $"Sources: {source}. Fallback not triggered.";
        var why = string.IsNullOrEmpty(reason) ? "weak or empty primary answer" : reason;
        return $"Sources: {source}. Fallback triggered ({why}).";
    }


    /// <summary>
    /// Tertiary fallback engines, tried only when the DuckDuckGo chain failed:
    /// Brave (keyed, if configured) then Mojeek (keyless, often captcha-walled from
    /// datacenter IPs — hence best-effort). Returns null when neither yields results.
    /// </summary>
    private async Task<ToolResult?> TertiarySearchAsync(
        string query, int maxResults, ToolContext context, CancellationToken ct)
    {
        var braveKey = context.Config.Web.BraveApiKey;
        if (!string.IsNullOrWhiteSpace(braveKey))
        {
            try
            {
                var brave = await BraveSearchAsync(braveKey!, query, maxResults, ct);
                if (brave.Count > 0)
                {
                    context.OnDebug?.Invoke("WebSearch: DuckDuckGo chain failed; Brave API returned results.");
                    return RenderResults(query, brave);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                context.OnDebug?.Invoke($"WebSearch: Brave fallback failed ({ex.Message})");
            }
        }

        try
        {
            var mojeek = await MojeekSearchAsync(query, maxResults, ct);
            if (mojeek.Count > 0)
            {
                context.OnDebug?.Invoke("WebSearch: DuckDuckGo chain failed; Mojeek returned results.");
                return RenderResults(query, mojeek);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            context.OnDebug?.Invoke($"WebSearch: Mojeek fallback failed ({ex.Message})");
        }

        return null;
    }

    private async Task<List<SearchResult>> BraveSearchAsync(
        string apiKey, string query, int maxResults, CancellationToken ct)
    {
        var url = $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(query)}&count={maxResults}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-Subscription-Token", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("User-Agent", AgentUserAgent);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var results = new List<SearchResult>();
        if (!doc.RootElement.TryGetProperty("web", out var web) ||
            !web.TryGetProperty("results", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var r in arr.EnumerateArray())
        {
            if (results.Count >= maxResults) break;
            var title = r.TryGetProperty("title", out var t) ? t.GetString() : null;
            var resultUrl = r.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(resultUrl)) continue;
            var desc = r.TryGetProperty("description", out var d) ? d.GetString() : null;
            results.Add(new SearchResult { Title = title!, Url = resultUrl!, Snippet = desc });
        }
        return results;
    }

    /// <summary>
    /// Keyless Mojeek HTML search. Mojeek frequently captcha-walls datacenter IPs,
    /// so this is strictly best-effort: a challenge page, non-2xx, or parse miss all
    /// yield zero results (the caller then falls through to the Wikipedia anchor).
    /// </summary>
    private async Task<List<SearchResult>> MojeekSearchAsync(
        string query, int maxResults, CancellationToken ct)
    {
        var url = $"https://www.mojeek.com/search?q={Uri.EscapeDataString(query)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Accept", "text/html");
        request.Headers.Add("User-Agent", BrowserUserAgent);

        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return [];

        var html = await response.Content.ReadAsStringAsync(ct);
        if (html.Contains("<title>Captcha</title>", StringComparison.OrdinalIgnoreCase))
            return [];

        var results = new List<SearchResult>();
        foreach (Match m in MojeekResultPattern().Matches(html))
        {
            if (results.Count >= maxResults) break;
            var title = WebUtility.HtmlDecode(StripTags().Replace(m.Groups["title"].Value, "")).Trim();
            var href = ExtractHref(m.Groups["tag"].Value);
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(href)) continue;
            if (!href.StartsWith("http", StringComparison.Ordinal)) continue;
            results.Add(new SearchResult { Title = title, Url = href });
        }

        // Mojeek snippets sit in <p class="s"> blocks, positionally paired with results.
        var snippets = MojeekSnippetPattern().Matches(html);
        for (var i = 0; i < Math.Min(snippets.Count, results.Count); i++)
        {
            var snippet = WebUtility.HtmlDecode(StripTags().Replace(snippets[i].Groups[1].Value, "")).Trim();
            results[i] = results[i] with { Snippet = snippet };
        }
        return results;
    }

    /// <summary>
    /// Keyless Wikipedia REST search. The only no-key general source that is never
    /// bot-walled from a datacenter IP, so it anchors the fallback. Returns real
    /// article titles, canonical URLs, and short excerpts (HTML match spans stripped).
    /// </summary>
    private async Task<List<SearchResult>> WikipediaSearchAsync(string query, int maxResults, CancellationToken ct)
    {
        var url = "https://en.wikipedia.org/w/rest.php/v1/search/page?q=" +
                  Uri.EscapeDataString(query) + "&limit=" + maxResults;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("User-Agent", AgentUserAgent);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
            return [];

        var results = new List<SearchResult>();
        foreach (var page in pages.EnumerateArray())
        {
            if (results.Count >= maxResults) break;

            var title = page.TryGetProperty("title", out var t) ? t.GetString() : null;
            var key = page.TryGetProperty("key", out var k) ? k.GetString() : null;
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(key)) continue;

            var excerpt = page.TryGetProperty("excerpt", out var e) ? e.GetString() : null;
            var clean = string.IsNullOrWhiteSpace(excerpt) ? null
                : WebUtility.HtmlDecode(StripTags().Replace(excerpt, "")).Trim();

            var urlValue = $"https://en.wikipedia.org/wiki/{key}";
            results.Add(new SearchResult { Title = $"{title} (wikipedia)", Url = urlValue, Snippet = clean });
        }

        return results;
    }

    private async Task<List<SearchResult>> SearxngFetchHitsAsync(
        string gateway, string? apiKey, string query, int maxResults, CancellationToken ct)
    {
        var url = $"{gateway.TrimEnd('/')}/search?q={Uri.EscapeDataString(query)}&format=json";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("User-Agent", AgentUserAgent);
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        return ParseSearxngResults(json, maxResults);
    }

    internal static List<SearchResult> ParseSearxngResults(string json, int maxResults)
    {
        var results = new List<SearchResult>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var resultsEl) ||
            resultsEl.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var r in resultsEl.EnumerateArray())
        {
            if (results.Count >= maxResults) break;
            var title = r.TryGetProperty("title", out var t) ? t.GetString() : null;
            var resultUrl = r.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(resultUrl)) continue;
            var snippet = r.TryGetProperty("content", out var c) ? c.GetString() : null;
            results.Add(new SearchResult { Title = title!, Url = resultUrl!, Snippet = snippet });
        }

        return results;
    }

    /// <summary>
    /// Fallback search path. Tries each DuckDuckGo endpoint in order and returns
    /// the first one that yields real results.
    ///
    /// Outcomes are reported by <see cref="ResultClass"/>:
    /// <see cref="ToolResult.Success"/> ONLY when >= 1 real result was parsed;
    /// <see cref="ToolResult.Error"/> when the provider refused the request (bot
    /// challenge, HTTP 4xx/5xx, 401/403/429, timeout, network failure) — this fixes
    /// the old bug where a 202 bot-challenge page (202 is a 2xx, so it passed
    /// <c>EnsureSuccessStatusCode</c>) was silently reported as "No results found";
    /// and <see cref="ToolResult.Empty"/> when the request succeeded and the page was
    /// clean but contained zero results — a true empty, distinct from an error.
    /// </summary>
    private async Task<ToolResult> DuckDuckGoSearchAsync(
        string query, int maxResults, Action<string>? onDebug, CancellationToken ct)
    {
        var (result, _) = await DuckDuckGoSearchWithHitsAsync(query, maxResults, onDebug, ct);
        return result;
    }

    private async Task<(ToolResult Result, List<SearchResult> Hits)> DuckDuckGoSearchWithHitsAsync(
        string query, int maxResults, Action<string>? onDebug, CancellationToken ct)
    {
        var failureNotes = new List<string>();
        var blocked = false;
        var hardFailure = false;

        foreach (var (name, baseUrl) in DuckDuckGoEndpoints)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await TryEndpointAsync(baseUrl, query, maxResults, ct);

            if (outcome.Results.Count > 0)
            {
                if (name != DuckDuckGoEndpoints[0].Name)
                    // The primary endpoint failed and a fallback succeeded — note it for debuggability.
                    onDebug?.Invoke($"WebSearch: primary DDG endpoint unavailable; fell back to '{name}' endpoint.");
                return (RenderResults(query, outcome.Results), outcome.Results);
            }

            switch (outcome.Failure)
            {
                case EndpointFailure.Blocked:
                    blocked = true;
                    failureNotes.Add($"'{name}' endpoint blocked ({outcome.Detail ?? "bot challenge"})");
                    break;
                case EndpointFailure.HttpError:
                    hardFailure = true;
                    failureNotes.Add($"'{name}' endpoint failed ({outcome.Detail})");
                    break;
                case EndpointFailure.Timeout:
                    hardFailure = true;
                    failureNotes.Add($"'{name}' endpoint timed out");
                    break;
                case EndpointFailure.Network:
                    hardFailure = true;
                    failureNotes.Add($"'{name}' endpoint unreachable ({outcome.Detail})");
                    break;
                // EndpointFailure.None: the request succeeded and the page was clean
                // but contained no parseable results — a true empty. Nothing to note;
                // it is not an error.
            }
        }

        if (blocked)
            return (ToolResult.Error(
                $"Web search returned no results — {string.Join("; ", failureNotes)}. The DuckDuckGo " +
                "fallback is rate-limited or blocked from this network (or its markup changed). " +
                "Try again, or configure a search gateway (SearXNG) via 'openmono setup search' for a reliable result."), []);

        if (hardFailure)
            return (ToolResult.Error(
                $"Web search returned no results — {string.Join("; ", failureNotes)}. The DuckDuckGo " +
                "fallback could not be reached or returned an error. Try again, or configure a " +
                "search gateway (SearXNG) via 'openmono setup search'."), []);

        // Every endpoint returned a clean, parseable page with zero results.
        return (ToolResult.Empty($"No results found for: {query}."), []);
    }

    private async Task<EndpointOutcome> TryEndpointAsync(
        string baseUrl, string query, int maxResults, CancellationToken ct)
    {
        try
        {
            var url = $"{baseUrl}?q={Uri.EscapeDataString(query)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Accept", "text/html");
            request.Headers.Add("User-Agent", BrowserUserAgent);

            using var response = await _http.SendAsync(request, ct);
            var statusCode = (int)response.StatusCode;
            var html = await response.Content.ReadAsStringAsync(ct);

            if (IsBotBlocked(statusCode, html))
                return new EndpointOutcome(Results: [], StatusCode: statusCode, Failure: EndpointFailure.Blocked,
                    Detail: statusCode is 401 or 403 ? $"HTTP {statusCode}" : "bot challenge");

            if (!response.IsSuccessStatusCode)
                // Non-2xx response (e.g. 401/403/429/5xx) — the provider rejected the request.
                return new EndpointOutcome(Results: [], StatusCode: statusCode, Failure: EndpointFailure.HttpError, Detail: $"HTTP {statusCode}");

            // Try the class-based parser (result__a / result__snippet — the "lite"
            // endpoint and the older "html" markup) first, then fall back to a
            // structural parser (h2 > a — the current "html" markup, which dropped
            // the result__a class). This keeps the parser working across DDG's
            // markup changes.
            var results = ParseResultsClassBased(html, maxResults);
            if (results.Count == 0)
                results = ParseResultsStructural(html, maxResults);

            // The request succeeded and the page is clean; zero results is a true empty.
            return new EndpointOutcome(Results: results, StatusCode: statusCode, Failure: EndpointFailure.None, Detail: null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout elapsed (15s) — a per-endpoint timeout, not user cancellation.
            return new EndpointOutcome(Results: [], StatusCode: 0, Failure: EndpointFailure.Timeout, Detail: "15s timeout");
        }
        catch (HttpRequestException ex)
        {
            return new EndpointOutcome(Results: [], StatusCode: 0, Failure: EndpointFailure.Network, Detail: ex.Message);
        }
    }

    /// <summary>
    /// Detects DDG's bot-challenge page. The challenge is returned as HTTP 202
    /// (a 2xx) so a plain <c>IsSuccessStatusCode</c> check cannot catch it — the
    /// body is the only reliable signal. The page contains "bots use DuckDuckGo",
    /// "Select all squares containing a duck", "challenge", "square" and — critically —
    /// none of the <c>result__*</c> result classes.
    /// </summary>
    internal static bool IsBotBlocked(int statusCode, string html)
    {
        if (statusCode == 401 || statusCode == 403)
            return true;

        // 2xx status with a challenge/captcha body. 202 is DDG's canonical
        // bot-challenge status; 400/429 are defensive catches for other gating
        // states.
        if (statusCode is not (>= 200 and <= 299) and not (400 or 429))
            return false;

        // A page that has real result markup is a genuine result page, not a
        // challenge — even if it happens to mention "challenge" in text.
        if (html.Contains("result__a", StringComparison.Ordinal) ||
            html.Contains("result__snippet", StringComparison.Ordinal) ||
            html.Contains("result__title", StringComparison.Ordinal) ||
            html.Contains("result__body", StringComparison.Ordinal))
            return false;

        return html.Contains("bots use DuckDuckGo", StringComparison.OrdinalIgnoreCase)
            || html.Contains("select all squares", StringComparison.OrdinalIgnoreCase)
            || html.Contains("containing a duck", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge to confirm", StringComparison.OrdinalIgnoreCase);
    }

    private static ToolResult RenderResults(string query, List<SearchResult> results)
    {
        var output = new System.Text.StringBuilder();
        output.AppendLine($"Search results for: {query}\n");

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            output.AppendLine($"{i + 1}. {r.Title}");
            output.AppendLine($"   {r.Url}");
            if (!string.IsNullOrEmpty(r.Snippet))
                output.AppendLine($"   {r.Snippet}");
            output.AppendLine();
        }

        return ToolResult.Success(output.ToString().TrimEnd());
    }

    // ---- Class-based parser (result__a / result__snippet — "lite" + older "html") ----
    // Attribute-order-independent: the opening tag is captured whole, then href is
    // extracted from it separately, so it works whether class= or href= comes first.

    internal static List<SearchResult> ParseResultsClassBased(string html, int maxResults)
    {
        var results = new List<SearchResult>();

        foreach (Match match in ResultLinkPattern().Matches(html))
        {
            if (results.Count >= maxResults) break;

            var title = WebUtility.HtmlDecode(StripTags().Replace(match.Groups["title"].Value, "")).Trim();
            var url = ResolveResultUrl(ExtractHref(match.Groups["tag"].Value));
            if (string.IsNullOrEmpty(title) || url is null) continue;

            results.Add(new SearchResult { Title = title, Url = url });
        }

        return AttachSnippets(results, html);
    }

    // ---- Structural parser (h2 > a — current "html" markup per ddgs v9.16.1) ----

    internal static List<SearchResult> ParseResultsStructural(string html, int maxResults)
    {
        var results = new List<SearchResult>();

        foreach (Match match in StructuredResultPattern().Matches(html))
        {
            if (results.Count >= maxResults) break;

            var title = WebUtility.HtmlDecode(StripTags().Replace(match.Groups["title"].Value, "")).Trim();
            var url = ResolveResultUrl(ExtractHref(match.Groups["tag"].Value));
            if (string.IsNullOrEmpty(title) || url is null) continue;

            results.Add(new SearchResult { Title = title, Url = url });
        }

        return AttachSnippets(results, html);
    }

    /// <summary>
    /// Snippets are not nested inside the result block in either markup, so they are
    /// paired positionally in document order — a safe approximation that matches DDG's
    /// one-snippet-per-result layout.
    /// </summary>
    private static List<SearchResult> AttachSnippets(List<SearchResult> results, string html)
    {
        var snippetMatches = SnippetPattern().Matches(html);
        for (var i = 0; i < Math.Min(snippetMatches.Count, results.Count); i++)
        {
            var snippet = WebUtility.HtmlDecode(
                StripTags().Replace(snippetMatches[i].Groups[1].Value, "")).Trim();
            results[i] = results[i] with { Snippet = snippet };
        }
        return results;
    }

    private static string? ExtractHref(string openingTag)
    {
        var m = HrefPattern().Match(openingTag);
        return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
    }

    private static string DecodeUddg(string href) =>
        href.StartsWith("//duckduckgo.com/l/?uddg=", StringComparison.Ordinal)
            ? Uri.UnescapeDataString(href.Split("uddg=")[^1].Split('&')[0])
            : href;

    /// <summary>
    /// Resolves a raw result href to its real target URL, or null when the link should
    /// be skipped. Crucially the DuckDuckGo-internal filter runs AFTER uddg decoding —
    /// uddg redirect links (//duckduckgo.com/l/?uddg=...) live on duckduckgo.com but
    /// point at genuine results, so filtering before decoding would drop them.
    /// </summary>
    private static string? ResolveResultUrl(string? href)
    {
        if (string.IsNullOrEmpty(href)) return null;
        var url = DecodeUddg(href);
        if (url.Contains("duckduckgo.com")) return null;
        if (!url.StartsWith("http", StringComparison.Ordinal)) return null;
        return url;
    }

    // <a ...> where the tag carries class="result__a"; captures the tag and the inner text.
    [GeneratedRegex(@"<a\b(?<tag>[^>]*\bclass=""result__a""[^>]*)>(?<title>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex ResultLinkPattern();

    [GeneratedRegex(@"<a\b[^>]*\bclass=""result__snippet""[^>]*>(?<text>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex SnippetPattern();

    // <h2> ... <a href=...>title</a> — the current "html" result block.
    [GeneratedRegex(@"<h2[^>]*>\s*<a\b(?<tag>[^>]*>)(?<title>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex StructuredResultPattern();

    [GeneratedRegex(@"href=""([^""]*)""")]
    private static partial Regex HrefPattern();

    // Mojeek result block: <a class="title" href=...>title</a> inside a result <li>.
    [GeneratedRegex(@"<a\b(?<tag>[^>]*\bclass=""title""[^>]*)>(?<title>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex MojeekResultPattern();

    [GeneratedRegex(@"<p\b[^>]*\bclass=""s""[^>]*>(?<snippet>.*?)</p>", RegexOptions.Singleline)]
    private static partial Regex MojeekSnippetPattern();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex StripTags();

    internal sealed record SearchResult
    {
        public required string Title { get; init; }
        public required string Url { get; init; }
        public string? Snippet { get; init; }
    }

    private enum EndpointFailure { None, Blocked, HttpError, Timeout, Network }

    private sealed record EndpointOutcome(
        List<SearchResult> Results,
        int StatusCode,
        EndpointFailure Failure,
        string? Detail);
}
