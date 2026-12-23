using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OpenMono.Mcp;

/// <summary>
/// MCP client for a remote server over streamable HTTP (the transport modern MCP servers use:
/// one endpoint that accepts POSTed JSON-RPC and answers with either a JSON body or an SSE
/// stream). Also speaks the legacy HTTP+SSE transport (protocol 2024-11-05) when the server
/// config asks for it.
/// </summary>
public sealed class McpHttpStreamableClient : IMcpClient
{
    internal const string SseContentType = "text/event-stream";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly McpServerConfig _config;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly McpTokenProvider? _tokens;

    // Session id from the Mcp-Session-Id response header (streamable HTTP).
    private string? _sessionId;
    // Legacy HTTP+SSE: the message endpoint announced by the server over the SSE stream.
    private Uri? _messageUrl;
    // Per-request timeout in seconds; <= 0 disables the timeout.
    private readonly TimeSpan _requestTimeout;

    // Responses from the transport keyed by request id, filled by whichever path delivers the
    // response (direct JSON body, or the SSE stream for the legacy transport).
    private readonly Dictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private int _requestId;

    public string ServerName { get; }
    public bool IsRunning => !_disposeCts.IsCancellationRequested;

    private McpHttpStreamableClient(HttpClient http, Uri endpoint, McpServerConfig config, McpTokenProvider? tokens)
    {
        _http = http;
        _endpoint = endpoint;
        _config = config;
        _tokens = tokens;
        ServerName = config.Name;
        _requestTimeout = config.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(config.TimeoutSeconds) : Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// Connects, authenticates (static token, OAuth or nothing, per config) and performs the MCP
    /// initialize handshake. Throws when the server cannot be reached or rejects the handshake.
    /// </summary>
    public static Task<McpHttpStreamableClient> ConnectAsync(McpServerConfig config, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Url))
            throw new InvalidOperationException($"MCP server '{config.Name}' has no url");
        if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException(
                $"MCP server '{config.Name}' url must be an absolute http(s) URL: {config.Url}");

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return ConnectCoreAsync(config, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, endpoint, ct);
    }

    /// <summary>Test seam: the same connection over an injected HTTP handler.</summary>
    internal static Task<McpHttpStreamableClient> ConnectAsync(McpServerConfig config, HttpMessageHandler handler, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.Url))
            throw new InvalidOperationException($"MCP server '{config.Name}' has no url");
        if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException(
                $"MCP server '{config.Name}' url must be an absolute http(s) URL: {config.Url}");

        return ConnectCoreAsync(config, new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, endpoint, ct);
    }

    private static async Task<McpHttpStreamableClient> ConnectCoreAsync(
        McpServerConfig config, HttpClient http, Uri endpoint, CancellationToken ct)
    {
        var isLegacySse = string.Equals(config.Transport?.Trim(), "sse", StringComparison.OrdinalIgnoreCase);

        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(SseContentType));

        // OAuth: discovery, registration, token fetch and refresh all happen here, before the
        // MCP handshake. Failures throw with an actionable message.
        McpTokenProvider? tokens = null;
        if (config.OAuth)
        {
            tokens = new McpTokenProvider(endpoint, config.Name);
            await tokens.EnsureTokenAsync(ct);
        }

        var client = new McpHttpStreamableClient(http, endpoint, config, tokens);
        ApplyStaticAuth(client, config);

        try
        {
            if (isLegacySse)
                await client.ConnectLegacySseAsync(ct);
            else
                await client.InitializeStreamableAsync(ct);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return client;
    }

    private static void ApplyStaticAuth(McpHttpStreamableClient client, McpServerConfig config)
    {
        // token_env wins over a literal bearer_token so secrets stay out of settings files.
        if (!string.IsNullOrEmpty(config.TokenEnv)
            && Environment.GetEnvironmentVariable(config.TokenEnv) is { Length: > 0 } fromEnv)
            client.SetBearer(fromEnv);
        else if (config.BearerToken is { Length: > 0 } literal)
            client.SetBearer(literal);
    }

    private void SetBearer(string token)
    {
        if (_http.DefaultRequestHeaders.Authorization?.Parameter == token) return;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>Streamable HTTP: initialize against the endpoint itself, then notify.</summary>
    private async Task InitializeStreamableAsync(CancellationToken ct)
    {
        await SendRequestAsync("initialize", new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { },
            clientInfo = new { name = "OpenMono.ai", version = "0.1.0" }
        }, ct);

        await SendNotificationAsync("notifications/initialized", new { }, ct);
    }

    /// <summary>
    /// Legacy HTTP+SSE (protocol 2024-11-05): open the SSE stream, wait for the server to
    /// announce the message endpoint, then run the handshake over POSTs to it. The SSE reader
    /// keeps running for the life of the connection and delivers responses.
    /// </summary>
    private async Task ConnectLegacySseAsync(CancellationToken ct)
    {
        var response = await _http.GetAsync(_endpoint, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(response, "SSE handshake");

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!string.Equals(contentType, SseContentType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"MCP server '{ServerName}' did not answer the SSE handshake with {SseContentType} (got \"{contentType}\"). "
                + "If this server uses streamable HTTP, remove transport: \"sse\" from its config.");

        var stream = await response.Content.ReadAsStreamAsync(ct);
        var reader = new StreamReader(stream);

        string? messageEndpoint = null;
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        while (!handshakeTimeout.Token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(handshakeTimeout.Token);
            if (line is null) break;

            if (line.StartsWith("event:", StringComparison.Ordinal) && line[6..].Trim() == "endpoint")
            {
                while (true)
                {
                    var dataLine = await reader.ReadLineAsync(handshakeTimeout.Token);
                    if (dataLine is null) break;
                    if (dataLine.StartsWith("data:", StringComparison.Ordinal))
                    {
                        messageEndpoint = dataLine[5..].Trim();
                        break;
                    }
                }
                break;
            }
        }

        if (string.IsNullOrEmpty(messageEndpoint))
            throw new InvalidOperationException($"MCP server '{ServerName}' SSE handshake failed: no endpoint event received");

        _messageUrl = new Uri(_endpoint, messageEndpoint);

        // Background reader: delivers responses to pending requests and server notifications.
        _ = Task.Run(() => ReadLegacySseLoopAsync(reader, _disposeCts.Token));

        await SendRequestAsync("initialize", new
        {
            protocolVersion = "2024-11-05",
            capabilities = new { },
            clientInfo = new { name = "OpenMono.ai", version = "0.1.0" }
        }, ct);

        await SendNotificationAsync("notifications/initialized", new { }, ct);
    }

    private async Task ReadLegacySseLoopAsync(StreamReader reader, CancellationToken ct)
    {
        try
        {
            string? currentEvent = null;
            var data = new StringBuilder();
            var hasData = false;

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;

                if (line.Length == 0)
                {
                    if (hasData && currentEvent is null or "message")
                    {
                        // A complete event. With no event: field it is a response or a
                        // server-initiated message; both are handled the same way.
                        HandleServerMessage(data.ToString());
                    }
                    currentEvent = null;
                    data.Clear();
                    hasData = false;
                    continue;
                }

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    currentEvent = line[6..].Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (hasData) data.Append('\n');
                    data.Append(line[5..].TrimStart(' '));
                    hasData = true;
                }
                // Other fields (id:, retry:, comments) are ignored.
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Connection lost; fail anything still pending below.
        }
        finally
        {
            lock (_pending)
            {
                foreach (var tcs in _pending.Values)
                    tcs.TrySetException(new InvalidOperationException($"MCP server '{ServerName}' SSE connection closed"));
                _pending.Clear();
            }
        }
    }

    /// <summary>Handles one JSON-RPC payload arriving from the server (response or notification).</summary>
    private void HandleServerMessage(string json)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        if (!root.TryGetProperty("id", out var idElement))
            return; // server-initiated notifications are not surfaced by this client yet

        var id = IdToString(idElement);
        if (id is null) return;

        TaskCompletionSource<JsonElement>? tcs;
        lock (_pending)
        {
            if (!_pending.TryGetValue(id, out tcs)) return;
            _pending.Remove(id);
        }

        if (root.TryGetProperty("error", out var error))
        {
            var msg = error.TryGetProperty("message", out var m) ? m.GetString() : "MCP error";
            tcs.TrySetException(new InvalidOperationException(msg));
            return;
        }

        if (root.TryGetProperty("result", out var result))
            tcs.TrySetResult(result.Clone());
        else
            tcs.TrySetException(new InvalidOperationException("MCP response carried neither result nor error"));
    }

    private static string? IdToString(JsonElement idElement) => idElement.ValueKind switch
    {
        JsonValueKind.Number => idElement.TryGetInt32(out var i) ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : idElement.ToString(),
        JsonValueKind.String => idElement.GetString(),
        _ => null,
    };

    public async Task<JsonElement> ListToolsAsync(CancellationToken ct)
    {
        return await SendRequestAsync("tools/list", new { }, ct);
    }

    public async Task<JsonElement> CallToolAsync(string name, JsonElement arguments, CancellationToken ct)
    {
        return await SendRequestAsync("tools/call", new { name, arguments }, ct);
    }

    public async Task<JsonElement> ListResourcesAsync(CancellationToken ct)
    {
        return await SendRequestAsync("resources/list", new { }, ct);
    }

    public async Task<JsonElement> ReadResourceAsync(string uri, CancellationToken ct)
    {
        return await SendRequestAsync("resources/read", new { uri }, ct);
    }

    /// <summary>
    /// Sends one JSON-RPC request and waits for its response. The per-request timeout applies
    /// from send until the response arrives; it is configurable per server via the timeout
    /// setting (0 or less disables it).
    /// </summary>
    private async Task<JsonElement> SendRequestAsync(string method, object @params, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var id = Interlocked.Increment(ref _requestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_pending)
                _pending[id] = tcs;

            var payload = new Dictionary<string, object>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params,
            };

            try
            {
                await PostJsonAsync(payload, ct);

                using var timeoutCts = _requestTimeout == Timeout.InfiniteTimeSpan
                    ? null
                    : new CancellationTokenSource(_requestTimeout);
                using var linked = timeoutCts is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token, timeoutCts.Token);

                try
                {
                    return await tcs.Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true })
                {
                    throw new TimeoutException(
                        $"MCP server '{ServerName}' did not answer '{method}' within {_requestTimeout.TotalSeconds:0.#}s "
                        + "(raise the server's timeout setting, or set it to 0 to wait indefinitely)");
                }
            }
            catch
            {
                lock (_pending)
                    _pending.Remove(id);
                throw;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SendNotificationAsync(string method, object @params, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params,
        };
        await PostJsonAsync(payload, ct);
    }

    /// <summary>
    /// POSTs one JSON-RPC message. Streamable HTTP: to the server endpoint, remembering any
    /// Mcp-Session-Id the server hands back. Legacy SSE: to the announced message endpoint.
    /// </summary>
    private async Task PostJsonAsync(object payload, CancellationToken ct)
    {
        var target = _messageUrl ?? _endpoint;
        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = content };

        if (_sessionId is { Length: > 0 } sid && ReferenceEquals(target, _endpoint))
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sid);

        if (_tokens is not null)
        {
            var token = await _tokens.GetAccessTokenAsync(ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        // A server that lost our session expects a fresh initialize; the manager reports the
        // failure and the server reconnects on the next run.
        if (response.StatusCode == HttpStatusCode.NotFound && _sessionId is { Length: > 0 })
            throw new InvalidOperationException(
                $"MCP server '{ServerName}' rejected the session (404). The server may have restarted.");

        EnsureSuccess(response, method: "MCP request");

        // Remember the session id for subsequent requests (streamable HTTP).
        if (ReferenceEquals(target, _endpoint)
            && response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            var returnedSession = sessionValues.FirstOrDefault();
            if (!string.IsNullOrEmpty(returnedSession)) _sessionId = returnedSession;
        }

        if (_messageUrl is not null)
            return; // legacy SSE: the response arrives on the SSE stream, not in this body

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (response.StatusCode == HttpStatusCode.Accepted)
            return; // notification accepted, no body to read

        if (string.Equals(contentType, SseContentType, StringComparison.OrdinalIgnoreCase))
        {
            // Streamable HTTP may answer a request with an SSE stream carrying the response.
            await ReadResponseFromSseStreamAsync(response, ct);
            return;
        }

        if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            HandleServerMessage(body);
            return;
        }

        // 202/204 or an unparseable body for a request: nothing to deliver.
    }

    /// <summary>Reads one JSON-RPC response out of a streamable-HTTP SSE response body.</summary>
    private async Task ReadResponseFromSseStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? currentEvent = null;
        var data = new StringBuilder();
        var hasData = false;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;

            if (line.Length == 0)
            {
                if (hasData && currentEvent is null or "message")
                    HandleServerMessage(data.ToString());
                currentEvent = null;
                data.Clear();
                hasData = false;
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
                currentEvent = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (hasData) data.Append('\n');
                data.Append(line[5..].TrimStart(' '));
                hasData = true;
            }
        }
    }

    private void EnsureSuccess(HttpResponseMessage response, string method)
    {
        if (response.IsSuccessStatusCode) return;

        var body = "";
        try { body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult(); }
        catch { /* best effort */ }
        if (body.Length > 500) body = body[..500] + "...";

        var detail = string.IsNullOrWhiteSpace(body) ? "" : $": {body}";

        if (response.StatusCode == HttpStatusCode.Unauthorized && _config.OAuth)
            throw new InvalidOperationException(
                $"MCP server '{ServerName}' rejected the OAuth token (401){detail}. "
                + "Delete the cached token under ~/.openmono/mcp-oauth to sign in again.");

        throw new InvalidOperationException($"MCP server '{ServerName}' {method} failed with HTTP {(int)response.StatusCode}{detail}");
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _http.Dispose();
        _lock.Dispose();
        _tokens?.Dispose();
    }
}