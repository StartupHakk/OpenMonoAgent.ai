using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenMono.Mcp;

/// <summary>
/// OAuth 2.1 authorization-code flow with PKCE for a remote MCP server, including dynamic
/// client registration (RFC 7591) and refresh-token renewal. The client is a native app: no
/// client secret, a loopback redirect, and the user signs in through a browser window.
/// Tokens are cached under ~/.openmono/mcp-oauth/&lt;server&gt;/token.json.
/// </summary>
public sealed class McpTokenProvider : IDisposable
{
    private const string ClientName = "OpenMono.ai";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Uri _serverUrl;
    private readonly string _serverName;
    private readonly string _storeDir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private TokenRecord? _token;
    private AuthorizationServerMetadata? _serverMetadata;
    private ProtectedResourceMetadata? _resourceMetadata;
    private ClientRegistration? _registration;
    private bool _disposed;

    public McpTokenProvider(Uri serverUrl, string serverName)
        : this(serverUrl, serverName, DefaultStoreDir(serverName))
    {
    }

    /// <summary>Test seam: the same provider with an explicit token-storage directory.</summary>
    internal McpTokenProvider(Uri serverUrl, string serverName, string storeDir)
    {
        _serverUrl = serverUrl;
        _serverName = serverName;
        _storeDir = storeDir;
        _http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static string DefaultStoreDir(string serverName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".openmono", "mcp-oauth", Sanitize(serverName));

    /// <summary>
    /// Makes sure a valid access token exists: loads the cached record, refreshes it when
    /// possible, and otherwise runs the full browser sign-in. Safe to call repeatedly.
    /// </summary>
    public async Task<string> EnsureTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await EnsureTokenCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns a valid access token, refreshing through the browser when needed.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is null)
            {
                LoadCached();
                if (_token is null)
                    throw new InvalidOperationException($"MCP server '{_serverName}': no cached OAuth token; call EnsureTokenAsync first");
            }

            if (!IsExpired(_token))
                return _token.AccessToken;

            try
            {
                await RefreshAsync(ct);
                return _token!.AccessToken;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"MCP server '{_serverName}': the OAuth token could not be refreshed ({ex.Message}). "
                    + $"Delete {_storeDir} and reconnect to sign in again.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> EnsureTokenCoreAsync(CancellationToken ct)
    {
        LoadCached();
        if (_token is { } cached && !IsExpired(cached))
            return cached.AccessToken;

        if (_token is { } stale && !string.IsNullOrEmpty(stale.RefreshToken))
        {
            try
            {
                await RefreshAsync(ct);
                return _token!.AccessToken;
            }
            catch
            {
                // Refresh failed (revoked, expired, server changed); fall through to sign-in.
            }
        }

        await AuthorizeAsync(ct);
        return _token!.AccessToken;
    }

    private void LoadCached()
    {
        if (_token is not null) return;

        var path = TokenPath;
        if (!File.Exists(path)) return;

        try
        {
            var record = JsonSerializer.Deserialize<TokenRecord>(File.ReadAllText(path), Json);
            if (record is not null && !string.IsNullOrEmpty(record.AccessToken))
                _token = record;
        }
        catch
        {
            // A corrupt cache file is treated as no cache; the next sign-in overwrites it.
        }
    }

    private async Task AuthorizeAsync(CancellationToken ct)
    {
        _serverMetadata = await DiscoverServerMetadataAsync(ct);
        _resourceMetadata = await DiscoverResourceMetadataAsync(ct);

        var scopes = ResolveScopes();
        var (verifier, challenge) = PkcePair();
        // Start the loopback listener BEFORE registering the client: some authorization
        // servers (e.g. MeroFoundry) require the redirect_uri in the authorize request to
        // exactly match a registered one, and the port is only known once the listener binds.
        var (redirectUri, listener) = await LoopbackListener.StartAsync(ct);
        _registration = await LoadOrRegisterClientAsync(redirectUri, ct);

        try
        {
            var authorizeUrl = BuildAuthorizeUrl(redirectUri, challenge, scopes);
            if (TryOpenBrowser(authorizeUrl.AbsoluteUri))
            {
                Console.WriteLine($"[mcp:{_serverName}] Waiting for the browser to complete sign-in to {_serverMetadata.Issuer ?? Origin(_serverUrl)}...");
                var code = await listener.AwaitCodeAsync(ct);
                await ExchangeCodeAsync(code, verifier, redirectUri, scopes, ct);
                return;
            }

            // No browser could be launched (headless container, no BROWSER set).
            // Fall back to manual paste-back: print the URL, let the user open it on
            // any machine with a browser, and have them paste the final redirect URL
            // back here. The redirect carries the code; this process exchanges it.
            // This works across network boundaries where the loopback listener is
            // unreachable (containers, SSH sessions, remote hosts).
            var codeFromUser = await AwaitCodeManuallyAsync(authorizeUrl, ct);
            await ExchangeCodeAsync(codeFromUser, verifier, redirectUri, scopes, ct);
        }
        finally
        {
            listener.Dispose();
        }
    }

    /// <summary>
    /// Headless sign-in fallback: prints the authorize URL and reads the redirect URL (or
    /// bare code) the user pastes back after signing in on another machine. Returns the
    /// authorization code. Throws when input is closed or the paste carries no code.
    /// </summary>
    private async Task<string> AwaitCodeManuallyAsync(Uri authorizeUrl, CancellationToken ct)
    {
        Console.WriteLine();
        Console.WriteLine($"[mcp:{_serverName}] No browser available. To sign in to {_serverMetadata?.Issuer ?? Origin(_serverUrl)}:");
        Console.WriteLine();
        Console.WriteLine("  1. Open this URL on any machine with a browser:");
        Console.WriteLine();
        // AbsoluteUri keeps %20 encoded; Uri.ToString() would decode it back to a
        // literal space, which breaks copy-paste into terminals and browsers.
        Console.WriteLine($"     {authorizeUrl.AbsoluteUri}");
        Console.WriteLine();
        Console.WriteLine("  2. Sign in. The browser will be redirected to a localhost address that fails to load.");
        Console.WriteLine("  3. Copy the FULL address from the browser's address bar and paste it below, then press Enter.");
        Console.WriteLine();
        Console.Write($"[mcp:{_serverName}] Paste the redirect URL (or just the code): ");
        Console.Out.Flush();

        var line = await Console.In.ReadLineAsync(ct);
        if (line is null)
            throw new InvalidOperationException(
                $"MCP server '{_serverName}': no browser available and no input to paste the sign-in redirect into "
                + "(stdin is closed). Run interactively, or set BROWSER to a command that can open URLs.");

        line = line.Trim();
        if (line.Length == 0)
            throw new InvalidOperationException($"MCP server '{_serverName}': empty input; the sign-in was not completed.");

        // Accept either the full redirect URL or a bare code. Extract ?code=... when it's a URL.
        var code = line;
        var qIndex = line.IndexOf('?');
        if (qIndex >= 0)
        {
            foreach (var pair in line[(qIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = eq < 0 ? pair : pair[..eq];
                var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (key == "code" && value.Length > 0) code = value;
                if (key == "error" && value.Length > 0)
                    throw new InvalidOperationException($"MCP server '{_serverName}': the sign-in was refused: {value}");
            }
        }

        if (string.IsNullOrEmpty(code))
            throw new InvalidOperationException(
                $"MCP server '{_serverName}': the pasted input carried no authorization code. "
                + "Paste the full redirect URL from the browser's address bar.");

        return code;
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        if (_token is null) throw new InvalidOperationException("no token to refresh");

        _serverMetadata ??= await DiscoverServerMetadataAsync(ct);
        // Refresh uses the cached registration; if none exists, re-register with the
        // current loopback redirect (the listener is started by the caller for sign-in).
        _registration ??= await LoadOrRegisterClientAsync(LoopbackListener.RedirectUriPlaceholder, ct);

        var tokenEndpoint = _serverMetadata.TokenEndpoint
            ?? throw new InvalidOperationException("the authorization server publishes no token endpoint");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _token.RefreshToken!,
            ["client_id"] = _registration.ClientId,
        };

        using var response = await PostFormAsync(tokenEndpoint, form, ct);
        var body = await ReadBodyAsync(response, "token refresh");
        ApplyTokenResponse(body);
    }

    private async Task ExchangeCodeAsync(string code, string verifier, string redirectUri, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        _serverMetadata ??= await DiscoverServerMetadataAsync(ct);
        _registration ??= await LoadOrRegisterClientAsync(redirectUri, ct);

        var tokenEndpoint = _serverMetadata.TokenEndpoint
            ?? throw new InvalidOperationException("the authorization server publishes no token endpoint");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = _registration.ClientId,
            ["code_verifier"] = verifier,
        };
        if (scopes.Count > 0) form["scope"] = string.Join(' ', scopes);

        using var response = await PostFormAsync(tokenEndpoint, form, ct);
        var body = await ReadBodyAsync(response, "token exchange");
        ApplyTokenResponse(body);
    }

    private void ApplyTokenResponse(string body)
    {
        JsonElement doc;
        try
        {
            doc = JsonDocument.Parse(body).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"the token endpoint returned a non-JSON body: {Truncate(body)}");
        }

        if (!doc.TryGetProperty("access_token", out var accessToken) || accessToken.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"the token response carried no access_token: {Truncate(body)}");

        var record = new TokenRecord
        {
            AccessToken = accessToken.GetString()!,
            TokenType = doc.TryGetProperty("token_type", out var tt) ? tt.GetString() ?? "Bearer" : "Bearer",
            RefreshToken = doc.TryGetProperty("refresh_token", out var rt) && rt.ValueKind == JsonValueKind.String
                ? rt.GetString()
                : _token?.RefreshToken,
            ExpiresAtUtc = doc.TryGetProperty("expires_in", out var ei) && ei.TryGetInt64(out var seconds)
                ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                : null,
            Scope = doc.TryGetProperty("scope", out var sc) && sc.ValueKind == JsonValueKind.String
                ? sc.GetString()
                : _token?.Scope,
        };

        _token = record;
        SaveCached(record);
    }

    private async Task<AuthorizationServerMetadata> DiscoverServerMetadataAsync(CancellationToken ct)
    {
        // RFC 8414: the authorization-server metadata lives at the origin's well-known path.
        var origin = Origin(_serverUrl);
        var url = $"{origin}/.well-known/oauth-authorization-server";

        var doc = await GetJsonAsync(url, ct)
            ?? await GetJsonAsync($"{_serverUrl.GetLeftPart(UriPartial.Path).TrimEnd('/')}/.well-known/oauth-authorization-server", ct);

        if (doc is null)
            throw new InvalidOperationException(
                $"MCP server '{_serverName}': OAuth discovery failed; no authorization-server metadata at {url}");

        return ParseServerMetadata(doc.Value);
    }

    private async Task<ProtectedResourceMetadata?> DiscoverResourceMetadataAsync(CancellationToken ct)
    {
        // RFC 9728: the protected-resource metadata may be published by the MCP server itself.
        var path = _serverUrl.AbsolutePath.TrimEnd('/');
        var candidate = $"{Origin(_serverUrl)}/.well-known/oauth-protected-resource{path}";

        var doc = await GetJsonAsync(candidate, ct);
        return doc is null ? null : ParseResourceMetadata(doc.Value);
    }

    private async Task<ClientRegistration> LoadOrRegisterClientAsync(string redirectUri, CancellationToken ct)
    {
        var registrationPath = Path.Combine(_storeDir, "client.json");
        if (File.Exists(registrationPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<ClientRegistration>(File.ReadAllText(registrationPath), Json);
                if (existing is not null && !string.IsNullOrEmpty(existing.ClientId))
                    return existing;
            }
            catch { /* fall through and re-register */ }
        }

        var registerEndpoint = _serverMetadata?.RegistrationEndpoint
            ?? throw new InvalidOperationException(
                $"MCP server '{_serverName}': the authorization server publishes no registration endpoint and no client is cached");

        // Register with the ACTUAL loopback redirect URI (including its ephemeral port),
        // not a placeholder: some authorization servers (e.g. MeroFoundry) require the
        // redirect_uri in the authorize request to exactly match a registered one.
        var payload = new Dictionary<string, object>
        {
            ["client_name"] = ClientName,
            ["redirect_uris"] = new[] { redirectUri },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = "none",
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, registerEndpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        using var response = await _http.SendAsync(request, ct);
        var body = await ReadBodyAsync(response, "client registration");

        JsonElement doc;
        try { doc = JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException)
        {
            throw new InvalidOperationException($"client registration returned a non-JSON body: {Truncate(body)}");
        }

        var clientId = doc.TryGetProperty("client_id", out var cid) && cid.ValueKind == JsonValueKind.String
            ? cid.GetString()
            : null;
        if (string.IsNullOrEmpty(clientId))
            throw new InvalidOperationException($"client registration returned no client_id: {Truncate(body)}");

        var registration = new ClientRegistration
        {
            ClientId = clientId,
            ClientIdIssuedAt = doc.TryGetProperty("client_id_issued_at", out var issued) && issued.ValueKind == JsonValueKind.Number
                ? issued.GetInt64()
                : null,
            RegistrationAccessToken = doc.TryGetProperty("registration_access_token", out var rat) && rat.ValueKind == JsonValueKind.String
                ? rat.GetString()
                : null,
        };

        Directory.CreateDirectory(_storeDir);
        File.WriteAllText(registrationPath, JsonSerializer.Serialize(registration, Json));
        return registration;
    }

    private Uri BuildAuthorizeUrl(string redirectUri, string challenge, IReadOnlyList<string> scopes)
    {
        var authorizeEndpoint = _serverMetadata?.AuthorizationEndpoint
            ?? throw new InvalidOperationException(
                $"MCP server '{_serverName}': the authorization server publishes no authorization endpoint");

        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = _registration?.ClientId
                ?? throw new InvalidOperationException("no client id registered"),
            ["redirect_uri"] = redirectUri,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = RandomState(),
            ["resource"] = _resourceMetadata?.Resource ?? Origin(_serverUrl),
        };
        if (scopes.Count > 0) query["scope"] = string.Join(' ', scopes);

        var builder = new UriBuilder(authorizeEndpoint);
        builder.Query = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return builder.Uri;
    }

    private IReadOnlyList<string> ResolveScopes()
    {
        // The MCP authorization spec lets the client ask for the scopes the resource metadata
        // advertises; with nothing advertised, ask for nothing and let the server decide.
        if (_resourceMetadata?.ScopesSupported is { Count: > 0 } scopes)
            return scopes;
        return [];
    }

    private async Task<JsonElement?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return null;
            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
        catch (JsonException) { return null; }
    }

    private async Task<HttpResponseMessage> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form),
        };
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response;
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, string what)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode) return body;

        var error = "";
        var description = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e)) error = e.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("error_description", out var d)) description = d.GetString() ?? "";
        }
        catch { /* not JSON; report the raw body */ }

        var detail = string.IsNullOrEmpty(error) ? Truncate(body) : $"{error}{(description.Length > 0 ? $": {description}" : "")}";
        throw new InvalidOperationException($"MCP OAuth {what} failed with HTTP {(int)response.StatusCode}: {detail}");
    }

    private static AuthorizationServerMetadata ParseServerMetadata(JsonElement doc) => new()
    {
        Issuer = GetString(doc, "issuer"),
        AuthorizationEndpoint = GetString(doc, "authorization_endpoint"),
        TokenEndpoint = GetString(doc, "token_endpoint"),
        RegistrationEndpoint = GetString(doc, "registration_endpoint"),
        ScopesSupported = doc.TryGetProperty("scopes_supported", out var sc) && sc.ValueKind == JsonValueKind.Array
            ? sc.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList()
            : null,
    };

    private static ProtectedResourceMetadata ParseResourceMetadata(JsonElement doc) => new()
    {
        Resource = GetString(doc, "resource"),
        AuthorizationServers = doc.TryGetProperty("authorization_servers", out var servers) && servers.ValueKind == JsonValueKind.Array
            ? servers.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList()
            : null,
        ScopesSupported = doc.TryGetProperty("scopes_supported", out var sc) && sc.ValueKind == JsonValueKind.Array
            ? sc.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => s.Length > 0).ToList()
            : null,
    };

    private static string? GetString(JsonElement doc, string name) =>
        doc.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Origin(Uri url) =>
        $"{url.Scheme}://{url.Host}{(url.IsDefaultPort ? "" : ":" + url.Port)}";

    private static void TryRestrictToOwner(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// True when the access token is at or past its expiry, allowing a 30-second
    /// skew so a token that is about to lapse is refreshed before it is used.
    /// A token with no expiry never expires.
    /// </summary>
    private static bool IsExpired(TokenRecord record) =>
        record.ExpiresAtUtc is { } expires && DateTimeOffset.UtcNow >= expires.AddSeconds(-30);

    private static (string Verifier, string Challenge) PkcePair()
    {
        var verifier = Base64Url(RandomBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RandomState() => Base64Url(RandomBytes(16));

    /// <summary>
    /// Maps a server name to a safe directory name: invalid characters become '_',
    /// everything else is kept as-is (so "mock-oauth" stays "mock-oauth").
    /// </summary>
    private static string Sanitize(string name)
    {
        var buffer = new char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            buffer[i] = char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_';
        }
        return new string(buffer);
    }

    private static string Truncate(string text) =>
        text.Length <= 300 ? text : text[..300] + "...";

    /// <summary>
    /// Opens <paramref name="url"/> in a browser. Honors the BROWSER environment variable
    /// (a command line, the URL appended) before falling back to the platform default.
    /// Returns false when no browser could be launched, so the caller can decide what to do
    /// (print the URL, fail, etc.) instead of blocking on a loopback nobody can reach.
    /// </summary>
    private static bool TryOpenBrowser(string url)
    {
        var browserEnv = Environment.GetEnvironmentVariable("BROWSER");
        if (!string.IsNullOrWhiteSpace(browserEnv))
        {
            try
            {
                var parts = browserEnv.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var psi = new ProcessStartInfo
                {
                    FileName = parts[0],
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                for (var i = 1; i < parts.Length; i++) psi.ArgumentList.Add(parts[i]);
                psi.ArgumentList.Add(url);
                Process.Start(psi);
                return true;
            }
            catch
            {
                // BROWSER set but unusable; fall through to the platform default.
            }
        }

        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
                psi = new("cmd", $"/c start \"\" \"{url}\"") { UseShellExecute = false };
            else if (OperatingSystem.IsMacOS())
                psi = new("open", url) { UseShellExecute = false };
            else
                psi = new("xdg-open", url) { UseShellExecute = false };
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string TokenPath => Path.Combine(_storeDir, "token.json");

    private void SaveCached(TokenRecord record)
    {
        Directory.CreateDirectory(_storeDir);
        File.WriteAllText(TokenPath, JsonSerializer.Serialize(record, Json));
        TryRestrictToOwner(TokenPath);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
        _gate.Dispose();
    }

    private sealed record AuthorizationServerMetadata
    {
        public string? Issuer { get; init; }
        public string? AuthorizationEndpoint { get; init; }
        public string? TokenEndpoint { get; init; }
        public string? RegistrationEndpoint { get; init; }
        public List<string>? ScopesSupported { get; init; }
    }

    private sealed record ProtectedResourceMetadata
    {
        public string? Resource { get; init; }
        public List<string>? AuthorizationServers { get; init; }
        public List<string>? ScopesSupported { get; init; }
    }

    private sealed record ClientRegistration
    {
        public string ClientId { get; init; } = "";
        public long? ClientIdIssuedAt { get; init; }
        public string? RegistrationAccessToken { get; init; }
    }

    private sealed record TokenRecord
    {
        public string AccessToken { get; init; } = "";
        public string TokenType { get; init; } = "Bearer";
        public string? RefreshToken { get; init; }
        public DateTimeOffset? ExpiresAtUtc { get; init; }
        public string? Scope { get; init; }
    }
}

/// <summary>A loopback HTTP listener that captures one OAuth redirect and hands over the code.</summary>
internal sealed class LoopbackListener : IDisposable
{
    public const string RedirectUriPlaceholder = "http://127.0.0.1/callback";

    private readonly HttpListener _listener;
    private readonly TaskCompletionSource<string> _code = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LoopbackListener(HttpListener listener)
    {
        _listener = listener;
    }

    public static async Task<(string RedirectUri, LoopbackListener Listener)> StartAsync(CancellationToken ct)
    {
        // Bind an ephemeral port on the loopback interface, then learn which port the OS picked.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var redirectUri = $"http://127.0.0.1:{port}/callback";
        var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri.TrimEnd('/') + "/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"could not start the OAuth loopback listener on {redirectUri}: {ex.Message}", ex);
        }

        var instance = new LoopbackListener(listener);
        _ = Task.Run(() => instance.AcceptAsync(ct), CancellationToken.None);
        return (redirectUri, instance);
    }

    public Task<string> AwaitCodeAsync(CancellationToken ct) => _code.Task.WaitAsync(ct);

    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            using var registration = ct.Register(() => { try { _listener.Stop(); } catch { } });
            var context = await _listener.GetContextAsync();
            var query = context.Request.QueryString;

            var code = query["code"];
            var error = query["error"];

            if (!string.IsNullOrEmpty(error))
            {
                _code.TrySetException(new InvalidOperationException($"the sign-in was refused: {error}"));
                Respond(context, "Sign-in refused. You can close this window.");
                return;
            }

            if (string.IsNullOrEmpty(code))
            {
                _code.TrySetException(new InvalidOperationException("the redirect carried no authorization code"));
                Respond(context, "No authorization code received. You can close this window.");
                return;
            }

            Respond(context, "Sign-in complete. You can close this window and return to OpenMono.");
            _code.TrySetResult(code);
        }
        catch (Exception ex)
        {
            _code.TrySetException(ex);
        }
    }

    private static void Respond(HttpListenerContext context, string message)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes($"<!doctype html><html><body><p>{message}</p></body></html>");
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes);
            context.Response.OutputStream.Close();
        }
        catch { /* the browser may already be gone */ }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }
}