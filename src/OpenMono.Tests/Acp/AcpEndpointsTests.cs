using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class AcpEndpointsTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "openmono-endpoint-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private readonly HangingLlm _llm = new();
    private string? _origWorkspaceEnv;
    private string? _origAgentIdEnv;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private readonly List<HttpListener> _extraListeners = [];
    private string _token = "";
    private int _port;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _port = GetFreePort();



        _origWorkspaceEnv = Environment.GetEnvironmentVariable("HOST_WORKSPACE_PATH");
        _origAgentIdEnv = Environment.GetEnvironmentVariable("ACP_AGENT_ID");
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _tempDir);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", "agt_endpoint_test");

        var cfg = new AppConfig { DataDirectory = _tempDir };
        cfg.Llm.Model = "test-model";
        cfg.Git.Profiles["work"] = new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519" };
        cfg.Git.Profiles["personal"] = new GitProfile { Type = "https", Token = "ghp_test" };
        cfg.ProjectTrust = new ProjectTrustStatus
        {
            WorkspacePath = "/host/repo",
            SettingsPath = Path.Combine(cfg.WorkingDirectory, ".openmono", "settings.json"),
            Digest = "sha256:" + new string('f', 64),
            Summary = ["MCP server 'x' starts: /bin/echo hi"],
            Items = [new ProjectHeldItem(ProjectHeldKinds.McpServer, "MCP server 'x' starts: /bin/echo hi")],
            Applied = false,
        };
        var settings = new AcpServerSettings
        {
            Port = _port,
            SessionTtlHours = 1,
            AllowedHosts = ["oma-endpoint-test"],
            SessionsDirectory = Path.Combine(_tempDir, "acp-sessions"),
            TokenDirectory = _tempDir,
        };

        var services = new ServiceCollection();
        services.AddSingleton(cfg);
        services.AddSingleton(settings);
        services.AddSingleton<ILlmClient>(_llm);
        services.AddSingleton(new ToolRegistry());

        var renderer = new TerminalRenderer();
        services.AddSingleton<IOutputSink>(renderer);
        services.AddSingleton<IInputReader>(renderer);
        services.AddSingleton<ILiveFeedback>(renderer);
        services.AddSingleton(new OpenMono.Llm.BackendRegistry(new BackendDefinition
        {
            Name = OpenMono.Llm.BackendRegistry.DefaultBackendName,
            Endpoint = "http://127.0.0.1:1",
            ProviderType = "openai-compat",
            DefaultModel = "test-model",
        }));
        var pool = new OpenMono.Llm.LlmClientPool();
        // Inject the fake LLM into the pool under "default" — the pool trusts
        // entries with no signature, so a message turn streams through the
        // HangingLlm gate instead of trying real HTTP to the seeded endpoint.
        pool.Set(OpenMono.Llm.BackendRegistry.DefaultBackendName, _llm);
        services.AddSingleton(pool);

        services.AddSingleton(sp => new AcpSessionStore(sp.GetRequiredService<AppConfig>(), sp.GetRequiredService<AcpServerSettings>(), startReaper: false));
        services.AddSingleton(sp => new AcpLockFileWriter(sp.GetRequiredService<AcpServerSettings>(), "/workspace"));
        services.AddSingleton(sp => new ConversationLoopFactory(
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<IOutputSink>(),
            sp.GetRequiredService<IInputReader>(),
            sp.GetRequiredService<ILiveFeedback>()));
        services.AddSingleton<AcpTurnRunnerFactory>();

        // The agent image defaults ASPNETCORE_URLS to a wildcard. The server must
        // still come up on loopback only.
        var previousUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://0.0.0.0:{_port}");
        try
        {
            _app = AcpServer.Build(settings, services);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", previousUrls);
        }
        await _app.StartAsync(_cts.Token);

        _token = File.ReadAllText(Path.Combine(_tempDir, AcpAuthToken.FileName)).Trim();
        _client = new HttpClient(new JsonPostContentHandler())
        {
            BaseAddress = new Uri($"http://localhost:{_port}"),
        };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
    }

    public async Task DisposeAsync()
    {
        foreach (var l in _extraListeners)
            try { l.Stop(); } catch { }
        _llm.Release();
        _client.Dispose();
        await _cts.CancelAsync();
        try { await _app.StopAsync(); } catch {  }
        await _app.DisposeAsync();

        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _origWorkspaceEnv);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", _origAgentIdEnv);

        try { Directory.Delete(_tempDir, recursive: true); } catch {  }
    }



    // ── live context thresholds ─────────────────────────────────────────────

    private async Task<JsonDocument> PutThresholds(object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var res = await _client.PutAsJsonAsync("/api/v1/context-thresholds", body);
        res.StatusCode.Should().Be(expected);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ContextThresholds_get_reports_defaults_sources_and_trigger_tokens()
    {
        var res = await _client.GetAsync("/api/v1/context-thresholds");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("checkpoint").GetProperty("percent").GetDouble().Should().Be(85);
        root.GetProperty("checkpoint").GetProperty("source").GetString().Should().Be("default");
        root.GetProperty("checkpoint").GetProperty("min_percent").GetInt32().Should().Be(50);
        root.GetProperty("checkpoint").GetProperty("max_percent").GetInt32().Should().Be(95);
        root.GetProperty("compact").GetProperty("percent").ValueKind.Should().Be(JsonValueKind.Null);
        root.GetProperty("compact").GetProperty("max_percent").GetInt32().Should().Be(99);
        root.GetProperty("checkpoint_at_tokens").GetInt32().Should().BeGreaterThan(0);
        root.GetProperty("compact_at_tokens").GetInt32().Should().BeGreaterThan(root.GetProperty("checkpoint_at_tokens").GetInt32());
    }

    [Fact]
    public async Task ContextThresholds_put_applies_live_writes_the_file_and_updates_the_triggers()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var before = (await (await _client.GetAsync("/api/v1/context-thresholds")).Content.ReadAsStringAsync());
        using var beforeDoc = JsonDocument.Parse(before);
        var beforeAt = beforeDoc.RootElement.GetProperty("checkpoint_at_tokens").GetInt32();

        using var doc = await PutThresholds(new { checkpoint_pct = 92 });
        var root = doc.RootElement;
        root.GetProperty("ok").GetBoolean().Should().BeTrue();
        root.GetProperty("checkpoint").GetProperty("percent").GetDouble().Should().Be(92);
        root.GetProperty("checkpoint").GetProperty("source").GetString().Should().Be("live");
        root.GetProperty("checkpoint_at_tokens").GetInt32().Should().BeGreaterThan(beforeAt);
        root.GetProperty("pending_apply").GetBoolean().Should().BeTrue("the loop switches at its next safe point");

        File.ReadAllText(Path.Combine(_tempDir, "preferences.json")).Should().Contain("0.92");
        root.GetProperty("settings_file").GetString().Should().EndWith("preferences.json");

        // The loop's own numbers move at the safe point, not before.
        cfg.Context.CheckpointPct.Should().BeNull();
        OpenMono.Session.ContextThresholdsLive.For(cfg).Refresh().Should().BeTrue();
        cfg.Context.CheckpointPct.Should().Be(0.92);
    }

    [Fact]
    public async Task ContextThresholds_put_accepts_strings_and_fractions_and_resets_with_null()
    {
        using (var d1 = await PutThresholds(new { checkpoint_pct = "90%", compact_pct = 0.95 }))
        {
            d1.RootElement.GetProperty("checkpoint").GetProperty("percent").GetDouble().Should().Be(90);
            d1.RootElement.GetProperty("compact").GetProperty("percent").GetDouble().Should().Be(95);
        }
        using (var d2 = await PutThresholds(new { compact_pct = (string?)null }))
        {
            d2.RootElement.GetProperty("compact").GetProperty("percent").ValueKind.Should().Be(JsonValueKind.Null);
            d2.RootElement.GetProperty("checkpoint").GetProperty("percent").GetDouble().Should().Be(90);
        }
        using var d3 = await PutThresholds(new { reset = true });
        d3.RootElement.GetProperty("checkpoint").GetProperty("percent").GetDouble().Should().Be(85);
        d3.RootElement.GetProperty("checkpoint").GetProperty("is_default").GetBoolean().Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"checkpoint_pct": 96}""")]
    [InlineData("""{"checkpoint_pct": 49}""")]
    [InlineData("""{"compact_pct": 100}""")]
    [InlineData("""{"checkpoint_pct": "lots"}""")]
    [InlineData("""{"checkpoint_pct": true}""")]
    [InlineData("""{}""")]
    [InlineData("""[1]""")]
    public async Task ContextThresholds_put_rejects_bad_input_and_changes_nothing(string json)
    {
        var res = await _client.PutAsync("/api/v1/context-thresholds",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        File.Exists(Path.Combine(_tempDir, "settings.json")).Should().BeFalse();
    }

    [Fact]
    public async Task ContextThresholds_put_is_all_or_nothing()
    {
        using var _ = await PutThresholds(new { checkpoint_pct = 90, compact_pct = 100 }, HttpStatusCode.BadRequest);
        File.Exists(Path.Combine(_tempDir, "settings.json")).Should().BeFalse();
    }

    [Fact]
    public async Task ContextThresholds_put_warns_when_the_checkpoint_is_not_below_the_cap()
    {
        using var doc = await PutThresholds(new { checkpoint_pct = 90, compact_pct = 80 });
        doc.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString())
            .Should().Contain(w => w!.Contains("at or above the compaction cap"));
    }

    [Fact]
    public async Task ContextThresholds_use_the_selected_sessions_window()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var window = store.TryGet(sid)!.State.ContextSizeOr(_app.Services.GetRequiredService<AppConfig>().Llm.ContextSize);
        var res = await _client.GetAsync($"/api/v1/context-thresholds?session={sid}");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("context_window").GetInt32().Should().Be(window);
    }

    [Fact]
    public async Task ContextThresholds_require_the_token()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        (await raw.GetAsync("/api/v1/context-thresholds")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var put = await raw.PutAsync("/api/v1/context-thresholds",
            new StringContent("""{"checkpoint_pct":90}""", System.Text.Encoding.UTF8, "application/json"));
        put.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        File.Exists(Path.Combine(_tempDir, "settings.json")).Should().BeFalse();
    }

    [Fact]
    public async Task GetDiscovery_returns_agent_metadata()
    {
        var res = await _client.GetAsync("/api/v1/discovery");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("version").GetString().Should().Be("1.0.0");
        root.GetProperty("agent_id").GetString().Should().Be("agt_endpoint_test");
        root.GetProperty("host_workspace").GetString().Should().Be(_tempDir);
        root.GetProperty("container_workspace").GetString().Should().Be("/workspace");
        root.GetProperty("status").GetString().Should().Be("ready");
        root.GetProperty("uptime_seconds").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    // ── workspace trust status (read-only) ───────────────────────────────────

    [Fact]
    public async Task Discovery_reports_project_trust_summary()
    {
        using var doc = JsonDocument.Parse(await _client.GetStringAsync("/api/v1/discovery"));
        var pt = doc.RootElement.GetProperty("project_trust");
        pt.GetProperty("state").GetString().Should().Be("held");
        pt.GetProperty("held_count").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task GetWorkspaceTrust_returns_held_status()
    {
        var res = await _client.GetAsync("/api/v1/workspace/trust");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("state").GetString().Should().Be("held");
        root.GetProperty("applied").GetBoolean().Should().BeFalse();
        root.GetProperty("workspace_key").GetString().Should().Be("/host/repo");
        root.GetProperty("digest").GetString().Should().Be("sha256:" + new string('f', 64));
        root.GetProperty("kinds")[0].GetString().Should().Be("mcp_server");
        root.GetProperty("items")[0].GetProperty("kind").GetString().Should().Be("mcp_server");
        root.GetProperty("read_only").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task GetWorkspaceTrust_requires_token()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://localhost:{_port}") };
        var res = await raw.GetAsync("/api/v1/workspace/trust");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task WorkspaceTrust_has_no_write_method(string method)
    {
        foreach (var path in new[] { "/api/v1/workspace/trust", "/api/v1/workspace/trust/grant", "/api/v1/trust" })
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), path)
            {
                Content = new StringContent(
                    "{ \"workspace_key\": \"/host/repo\", \"digest\": \"sha256:" + new string('f', 64) + "\" }",
                    System.Text.Encoding.UTF8, "application/json"),
            };
            var res = await _client.SendAsync(req);
            ((int)res.StatusCode).Should().BeOneOf([404, 405], $"{method} {path} must not exist");
        }
        File.Exists(Path.Combine(_tempDir, WorkspaceTrust.FileName)).Should().BeFalse("nothing may write the trust store over ACP");
    }

    [Fact]
    public void No_route_other_than_the_GET_status_mentions_trust()
    {
        var sources = _app.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>();
        var trustRoutes = sources.SelectMany(s => s.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => (e.RoutePattern.RawText ?? "").Contains("trust", StringComparison.OrdinalIgnoreCase))
            .ToList();
        trustRoutes.Should().ContainSingle();
        trustRoutes[0].RoutePattern.RawText.Should().Be("/api/v1/workspace/trust");
        trustRoutes[0].Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods
            .Should().Equal("GET");
    }

    [Fact]
    public async Task MissingToken_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var res = await raw.GetAsync("/api/v1/discovery");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("unauthorized");
        body.Should().NotContain(_token);
    }

    [Fact]
    public async Task WrongToken_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        raw.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('a', _token.Length));
        var res = await raw.GetAsync("/api/v1/discovery");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await res.Content.ReadAsStringAsync()).Should().NotContain(_token);
    }

    [Fact]
    public async Task ForeignHost_is_rejected()
    {
        using var raw = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/v1/discovery");
        req.Headers.Host = $"evil.example:{_port}";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfiguredAllowedHost_is_accepted_case_insensitively()
    {
        using var raw = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/v1/discovery");
        req.Headers.Host = $"OMA-Endpoint-Test:{_port}";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("attacker-rebind.example")]
    [InlineData("oma-endpoint-test.attacker.example")]
    [InlineData("attacker.oma-endpoint-test")]
    public async Task RebindingStyleHost_is_rejected_even_with_allowed_hosts(string host)
    {
        using var raw = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/v1/discovery");
        req.Headers.Host = $"{host}:{_port}";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfiguredAllowedHost_on_wrong_port_is_rejected()
    {
        using var raw = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/v1/discovery");
        req.Headers.Host = "oma-endpoint-test:1";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task HostWithoutExpectedPort_is_rejected()
    {
        using var raw = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/v1/discovery");
        req.Headers.Host = "localhost:1";
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ForeignOrigin_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/discovery");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LocalhostLookalikeOrigin_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/discovery");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.TryAddWithoutValidation("Origin", "http://localhost.evil.example");
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task NonJsonContentType_on_write_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task BodylessDelete_needs_no_content_type()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/sessions/sess_missing");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.NoContent, "closing an unknown session is a no-op");
    }

    [Fact]
    public async Task DeleteWithNonJsonBody_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/sessions/sess_missing")
        {
            Content = new StringContent("x", System.Text.Encoding.UTF8, "text/plain"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task BodylessPut_needs_no_content_type()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/backends/default/default");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().NotBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task PutWithNonJsonBody_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/backends/default/default")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task BodylessPost_without_json_content_type_is_rejected()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task ValidRequest_with_token_localhost_origin_and_json_succeeds()
    {
        using var raw = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions")
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.TryAddWithoutValidation("Origin", $"http://localhost:{_port}");
        var res = await raw.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var editor = new HttpRequestMessage(HttpMethod.Get, "/api/v1/discovery");
        editor.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        editor.Headers.TryAddWithoutValidation("Origin", "vscode-webview://openmono");
        var editorRes = await raw.SendAsync(editor);
        editorRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void Server_binds_loopback_only()
    {
        AssertLoopbackListeners(_port);
        var tokenPath = Path.Combine(_tempDir, AcpAuthToken.FileName);
        File.Exists(tokenPath).Should().BeTrue();
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(tokenPath);
            mode.HasFlag(UnixFileMode.GroupRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.OtherRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.UserRead).Should().BeTrue();
        }
    }

    [Fact]
    public async Task PostBackend_does_not_write_api_key_into_backends_json()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/backends", new
        {
            name = "relay-secret",
            endpoint = "https://example.invalid/v1",
            api_key = "sk-should-not-be-in-backends",
            is_local = false,
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var backendsPath = Path.Combine(_tempDir, "backends.json");
        File.Exists(backendsPath).Should().BeTrue();
        var backends = File.ReadAllText(backendsPath);
        backends.Should().NotContain("sk-should-not-be-in-backends");
        backends.Should().NotContain("api_key");

        var secrets = File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json"));
        secrets.Should().Contain("sk-should-not-be-in-backends");
    }

    [Fact]
    public async Task Backend_write_routes_are_refused_read_only_with_the_host_command_and_listing_stays_key_free()
    {
        // Host mode first: a keyed backend saved normally.
        (await _client.PostAsJsonAsync("/api/v1/backends", new
        {
            name = "keyed",
            endpoint = "https://keyed.example.invalid/v1",
            api_key = "sk-listing-must-hide",
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var backendsPath = Path.Combine(_tempDir, "backends.json");
        var before = File.ReadAllText(backendsPath);
        var secretsBefore = File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json"));

        var prev = Environment.GetEnvironmentVariable("OPENMONO_SETTINGS_READONLY");
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", "1");
        try
        {
            var post = await _client.PostAsJsonAsync("/api/v1/backends", new
            {
                name = "ro-box",
                endpoint = "https://box.example.invalid/v1",
                api_key = "sk-ro-not-echoed",
                default_model = "m",
            });
            post.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var postBody = await post.Content.ReadAsStringAsync();
            postBody.Should().Contain("backends_read_only")
                .And.Contain("openmono config backend add ro-box --endpoint https://box.example.invalid/v1 --model m --key-stdin")
                .And.NotContain("sk-ro-not-echoed");

            // Changing a key is the same route: refused, key not echoed.
            var rekey = await _client.PostAsJsonAsync("/api/v1/backends", new
            {
                name = "keyed",
                endpoint = "https://keyed.example.invalid/v1",
                api_key = "sk-new-not-echoed",
            });
            rekey.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await rekey.Content.ReadAsStringAsync()).Should().NotContain("sk-new-not-echoed").And.Contain("--key-stdin");

            var del = await _client.DeleteAsync("/api/v1/backends/keyed");
            del.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await del.Content.ReadAsStringAsync()).Should().Contain("openmono config backend remove keyed");

            var put = await _client.PutAsync("/api/v1/backends/keyed/default", null);
            put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await put.Content.ReadAsStringAsync()).Should().Contain("openmono config backend default keyed");

            File.ReadAllText(backendsPath).Should().Be(before);
            File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json")).Should().Be(secretsBefore);

            var list = await _client.GetAsync("/api/v1/backends");
            list.StatusCode.Should().Be(HttpStatusCode.OK);
            var listBody = await list.Content.ReadAsStringAsync();
            listBody.Should().Contain("\"keyed\"").And.Contain("\"has_key\":true");
            listBody.Should().NotContain("sk-listing-must-hide").And.NotContain("api_key");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", prev);
        }
    }

    [Fact]
    public async Task PostBackend_web_gateway_url_is_listed_but_its_key_is_write_only()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/backends", new
        {
            name = "relay-gw",
            endpoint = "https://example.invalid/v1",
            web_gateway = "https://gw.example.invalid/",
            web_gateway_key = "gw-key-should-stay-secret",
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var postBody = await res.Content.ReadAsStringAsync();
        postBody.Should().NotContain("gw-key-should-stay-secret");

        var list = await _client.GetStringAsync("/api/v1/backends");
        list.Should().NotContain("gw-key-should-stay-secret");
        using (var doc = System.Text.Json.JsonDocument.Parse(list))
        {
            var entry = doc.RootElement.GetProperty("backends").EnumerateArray()
                .Single(b => b.GetProperty("name").GetString() == "relay-gw");
            entry.GetProperty("web_gateway").GetString().Should().Be("https://gw.example.invalid");
            entry.GetProperty("has_web_gateway_key").GetBoolean().Should().BeTrue();
        }

        var backends = File.ReadAllText(Path.Combine(_tempDir, "backends.json"));
        backends.Should().Contain("https://gw.example.invalid").And.NotContain("gw-key-should-stay-secret");
        File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json"))
            .Should().Contain("relay-gw@web_gateway").And.Contain("gw-key-should-stay-secret");

        // An update that omits the fields keeps them; an explicit empty value clears them.
        (await _client.PostAsJsonAsync("/api/v1/backends", new { name = "relay-gw", endpoint = "https://example.invalid/v2" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        File.ReadAllText(Path.Combine(_tempDir, "backends.json")).Should().Contain("https://gw.example.invalid");
        (await _client.PostAsJsonAsync("/api/v1/backends", new { name = "relay-gw", endpoint = "https://example.invalid/v2", web_gateway = "", web_gateway_key = "" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        File.ReadAllText(Path.Combine(_tempDir, "backends.json")).Should().NotContain("gw.example.invalid");
        File.ReadAllText(Path.Combine(_tempDir, "backend-secrets.json")).Should().NotContain("relay-gw@web_gateway");
    }

    [Fact]
    public async Task PostBackend_rejects_a_non_http_web_gateway()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/backends", new
        {
            name = "bad-gw",
            endpoint = "https://example.invalid/v1",
            web_gateway = "file:///etc/passwd",
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static void AssertLoopbackListeners(int port)
    {
        var portHex = port.ToString("X4");
        var saw = false;
        foreach (var (proc, loopback) in new[]
        {
            ("/proc/net/tcp", "0100007F"),
            ("/proc/net/tcp6", "00000000000000000000000001000000"),
        })
        {
            if (!File.Exists(proc))
                continue;
            foreach (var line in File.ReadAllLines(proc).Skip(1))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                    continue;
                var local = parts[1];
                if (!local.EndsWith(":" + portHex, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!parts[3].Equals("0A", StringComparison.OrdinalIgnoreCase))
                    continue;
                saw = true;
                var addr = local.Split(':')[0];
                addr.Should().Be(loopback, $"ACP port {port} must bind loopback ({line.Trim()})");
            }
        }

        if (OperatingSystem.IsLinux())
            saw.Should().BeTrue($"expected a loopback listener on port {port}");
    }



    [Fact]
    public async Task PostSessions_returns_session_id_and_resolved_model()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", new { model = "gpt-4o" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("session_id").GetString().Should().StartWith("sess_");
        doc.RootElement.GetProperty("model").GetString().Should().Be("gpt-4o");
    }

    [Fact]
    public async Task PostSessions_falls_back_to_config_default_model_for_empty_body()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("model").GetString().Should().Be("test-model");
    }

    [Fact]
    public async Task PostSessions_ignores_extra_fields_like_client_tools_silently()
    {


        var body = new { model = "gpt-4o", client_tools = new[] { "FileRead", "Bash" } };
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }



    [Fact]
    public async Task GetSession_returns_404_for_missing_id()
    {
        var res = await _client.GetAsync("/api/v1/sessions/sess_missing");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }



    [Fact]
    public async Task PostHost_returns_404_for_unknown_session()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions/sess_missing/host", new { action = "on" });
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostHost_rejects_bad_body_and_unknown_action()
    {
        var sid = await CreateSessionAsync();

        var raw = await _client.PostAsync($"/api/v1/sessions/{sid}/host",
            new StringContent("not json", System.Text.Encoding.UTF8, "application/json"));
        raw.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var bad = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/host", new { action = "sideways" });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PostHost_on_without_daemon_answers_gracefully_not_4xx()
    {
        var sid = await CreateSessionAsync();

        // No host daemon env/secret in the test fixture: pairing must fail
        // closed as ok:false with guidance, never a crash or a 4xx.
        var origMode = Environment.GetEnvironmentVariable("OPENMONO_HOST_MODE");
        var origSecret = Environment.GetEnvironmentVariable("OPENMONO_HOST_PAIR_SECRET");
        var origUrl = Environment.GetEnvironmentVariable("OPENMONO_HOST_DAEMON_URL");
        Environment.SetEnvironmentVariable("OPENMONO_HOST_MODE", null);
        Environment.SetEnvironmentVariable("OPENMONO_HOST_PAIR_SECRET", null);
        // Dead port: even if the machine has a real pair secret on disk,
        // pairing deterministically fails on connect instead of racing a
        // developer's actually-running daemon.
        Environment.SetEnvironmentVariable("OPENMONO_HOST_DAEMON_URL", "http://127.0.0.1:1");
        try
        {
            var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/host", new { action = "on" });
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
            doc.RootElement.GetProperty("host_enabled").GetBoolean().Should().BeFalse();
            doc.RootElement.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_HOST_MODE", origMode);
            Environment.SetEnvironmentVariable("OPENMONO_HOST_PAIR_SECRET", origSecret);
            Environment.SetEnvironmentVariable("OPENMONO_HOST_DAEMON_URL", origUrl);
        }
    }

    [Fact]
    public async Task PostGit_returns_404_for_unknown_session()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions/sess_missing/git", new { profile = "work" });
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostGit_sets_profile_and_reflects_in_session()
    {
        var sid = await CreateSessionAsync();

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/git", new { profile = "work" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("git_profile").GetString().Should().Be("work");

        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.Meta.GitProfileName.Should().Be("work");
    }

    [Fact]
    public async Task PostGit_null_profile_clears_to_host_passthrough()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.Meta.GitProfileName = "work";

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/git", new { profile = (string?)null });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("git_profile").ValueKind.Should().Be(JsonValueKind.Null);

        store.TryGet(sid)!.State.Meta.GitProfileName.Should().BeNull();
    }

    [Fact]
    public async Task PostGit_profile_persists_and_survives_store_recreation()
    {
        var sid = await CreateSessionAsync();
        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/git", new { profile = "personal" });
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        // Simulate a restart: a brand-new store with an empty live cache must
        // re-resolve the session (and its git profile choice) from disk.
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var settings = _app.Services.GetRequiredService<AcpServerSettings>();
        var freshStore = new AcpSessionStore(cfg, settings, startReaper: false);
        try
        {
            var reloaded = freshStore.TryGet(sid);
            reloaded!.State.Meta.GitProfileName.Should().Be("personal");
            reloaded.State.Meta.GitProfileTouched.Should().BeTrue();
        }
        finally
        {
            freshStore.Dispose();
        }
    }

    [Fact]
    public void CreateSession_inheritsResolvedGitProfile()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var settings = _app.Services.GetRequiredService<AcpServerSettings>();

        try
        {
            var store = new AcpSessionStore(cfg, settings, startReaper: false);

            // OPENMONO_GIT_PROFILE (SessionProfile) wins over git.default and marks
            // the session touched.
            cfg.Git.SessionProfile = "personal";
            cfg.Git.Default = "work";
            var s1 = store.Create(null, cfg);
            s1.State.Meta.GitProfileName.Should().Be("personal");
            s1.State.Meta.GitProfileTouched.Should().BeTrue();

            // No env var → git.default, but not touched (still overridable on next launch).
            cfg.Git.SessionProfile = null;
            var s2 = store.Create(null, cfg);
            s2.State.Meta.GitProfileName.Should().Be("work");
            s2.State.Meta.GitProfileTouched.Should().BeFalse();

            // Nothing configured → host pass-through.
            cfg.Git.Default = null;
            var s3 = store.Create(null, cfg);
            s3.State.Meta.GitProfileName.Should().BeNull();
            s3.State.Meta.GitProfileTouched.Should().BeFalse();
        }
        finally
        {
            cfg.Git.SessionProfile = null;
            cfg.Git.Default = null;
        }
    }

    [Fact]
    public async Task PostGit_unknown_profile_returns_ok_false_with_error_not_4xx()
    {
        var sid = await CreateSessionAsync();

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/git", new { profile = "nope" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().Contain("nope");

        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.Meta.GitProfileName.Should().BeNull();
    }

    [Fact]
    public async Task PostGit_rejects_bad_json_with_400()
    {
        var sid = await CreateSessionAsync();

        var res = await _client.PostAsync($"/api/v1/sessions/{sid}/git",
            new StringContent("not json", System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }



    [Fact]
    public async Task PostHost_off_is_idempotent_for_unpaired_session()
    {
        var sid = await CreateSessionAsync();

        for (var i = 0; i < 2; i++)
        {
            var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/host", new { action = "off" });
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("host_enabled").GetBoolean().Should().BeFalse();
        }

        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.Meta.HostEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task GetSession_returns_200_with_metadata_for_existing_session()
    {
        var sid = await CreateSessionAsync();

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("session_id").GetString().Should().Be(sid);
        root.GetProperty("model").GetString().Should().Be("test-model");
        root.GetProperty("turn_count").GetInt32().Should().Be(0);
        root.GetProperty("plan_mode").GetBoolean().Should().BeTrue("new sessions default to plan mode (read-only)");
        root.GetProperty("host_enabled").GetBoolean().Should().BeFalse("new sessions are sandboxed; the extension reads this for the Host button state");
    }



    [Fact]
    public async Task GetSession_reports_context_size_and_source()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.EffectiveContext =
            new EffectiveContext(32768, ContextSizeSource.Server, "http://x/v1", "test-model", 1, null, DateTime.UtcNow);

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}");

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("context_size").GetInt32().Should().Be(32768);
        doc.RootElement.GetProperty("context_size_source").GetString().Should().Be("server");
    }

    [Fact]
    public async Task GetMessages_returns_camelCase_history_with_toolCalls_folded_in()
    {
        var sid = await CreateSessionAsync();



        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        session.Messages.Add(new Message { Role = MessageRole.User, Content = "list files" });
        session.Messages.Add(new Message
        {
            Role = MessageRole.Assistant,
            Content = "Sure.",
            ToolCalls = new() { new ToolCall { Id = "call_1", Name = "ListDirectory", Arguments = "{\"path\":\".\"}" } },
        });
        session.Messages.Add(new Message
        {
            Role = MessageRole.Tool,
            ToolCallId = "call_1",
            ToolName = "ListDirectory",
            Content = "file1\nfile2",
        });
        store.Save(session);

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/messages");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var raw = await res.Content.ReadAsStringAsync();
        raw.Should().Contain("\"toolCalls\":", "MUST be camelCase to match the extension's HistoryMessage type");
        raw.Should().NotContain("\"tool_calls\":");

        using var doc = JsonDocument.Parse(raw);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();

        messages.Should().HaveCount(2, "the Tool message must be folded into the assistant's toolCalls, not surfaced separately");
        messages[0].GetProperty("role").GetString().Should().Be("user");
        messages[0].GetProperty("content").GetString().Should().Be("list files");

        messages[1].GetProperty("role").GetString().Should().Be("assistant");
        messages[1].GetProperty("content").GetString().Should().Be("Sure.");
        var calls = messages[1].GetProperty("toolCalls").EnumerateArray().ToArray();
        calls.Should().HaveCount(1);
        calls[0].GetProperty("id").GetString().Should().Be("call_1");
        calls[0].GetProperty("name").GetString().Should().Be("ListDirectory");
        calls[0].GetProperty("ok").GetBoolean().Should().BeTrue();
        calls[0].GetProperty("preview").GetString().Should().Be("file1\nfile2");
    }

    [Fact]
    public async Task GetMessages_returns_404_for_missing_session()
    {
        var res = await _client.GetAsync("/api/v1/sessions/sess_missing/messages");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }



    [Fact]
    public async Task GetMessages_limit_returns_last_window_with_hasMore_and_start()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        for (var i = 0; i < 10; i++)
            session.Messages.Add(new Message { Role = MessageRole.User, Content = $"m{i}" });
        store.Save(session);

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/messages?limit=4");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        msgs.Should().HaveCount(4);
        msgs[0].GetProperty("content").GetString().Should().Be("m6");
        msgs[^1].GetProperty("content").GetString().Should().Be("m9");
        doc.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("start").GetInt32().Should().Be(6);
    }



    [Fact]
    public async Task GetMessages_before_returns_earlier_page_with_hasMore_false_at_start()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        for (var i = 0; i < 10; i++)
            session.Messages.Add(new Message { Role = MessageRole.User, Content = $"m{i}" });
        store.Save(session);

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/messages?limit=4&before=6");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        msgs.Should().HaveCount(4);
        msgs[0].GetProperty("content").GetString().Should().Be("m2");
        msgs[^1].GetProperty("content").GetString().Should().Be("m5");
        doc.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue("m0-m1 still sit before this page");
        doc.RootElement.GetProperty("start").GetInt32().Should().Be(2);

        var tail = await _client.GetAsync($"/api/v1/sessions/{sid}/messages?limit=4&before=2");
        using var tailDoc = JsonDocument.Parse(await tail.Content.ReadAsStringAsync());
        var tailMsgs = tailDoc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        tailMsgs.Should().HaveCount(2, "only m0-m1 precede index 2");
        tailDoc.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        tailDoc.RootElement.GetProperty("start").GetInt32().Should().Be(0);
    }



    [Fact]
    public async Task GetMessages_without_params_returns_full_history_without_hasMore()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        for (var i = 0; i < 5; i++)
            session.Messages.Add(new Message { Role = MessageRole.User, Content = $"m{i}" });
        store.Save(session);

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/messages");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("messages").EnumerateArray().ToArray().Should().HaveCount(5);
        doc.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse("legacy full return never pages");
    }



    [Fact]
    public async Task PostTurn_returns_409_when_session_lock_held()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;


        await session.TurnLock.WaitAsync();
        try
        {
            var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { message = "hi" });
            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var raw = await res.Content.ReadAsStringAsync();
            raw.Should().Contain("session_busy");
        }
        finally
        {
            session.TurnLock.Release();
        }
    }

    [Fact]
    public async Task PostTurn_mode_midturn_is_queued_and_applied_at_turn_end()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        session.PlanMode.Should().BeTrue("new sessions default to plan mode");

        // A real streaming turn: the LLM is the HangingLlm gate, so the turn
        // holds TurnLock until Release(). This is the exact race the mode
        // toggle used to hit — it must now park instead of 409'ing.
        var turnTask = Task.Run(async () =>
        {
            var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { message = "go" }, _cts.Token);
            return res;
        });

        await WaitUntilTurnStreamingAsync(sid);

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { mode = "build" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, "a mid-turn mode toggle is parked, not refused with 409");
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("mode").GetString().Should().Be("plan",
                "the parked answer reports the CURRENT unchanged mode, not the requested one");
            doc.RootElement.GetProperty("queued").GetBoolean().Should().BeTrue();
        }
        session.PendingModeAction.Should().Be("build", "the request parked on the session");
        session.PlanMode.Should().BeTrue("parking must not flip the mode mid-turn");

        _llm.Release();
        var turnRes = await turnTask;
        turnRes.StatusCode.Should().Be(HttpStatusCode.OK);
        // The turn handler pushes mode_changed on the STILL-OPEN stream the
        // instant it applies the parked toggle in its finally, so the client
        // clears its pending pill live instead of waiting on a post-done poll.
        var sseBody = await turnRes.Content.ReadAsStringAsync();
        sseBody.Should().Contain("event: mode_changed", "the applied mode is pushed live on the turn stream");
        sseBody.Should().Contain("\"mode\":\"build\"");

        // The turn's finally applied the parked toggle before saving.
        var got = await session.TurnLock.WaitAsync(TimeSpan.FromSeconds(5));
        got.Should().BeTrue("the completed turn must release TurnLock");
        if (got) session.TurnLock.Release();
        session.PlanMode.Should().BeFalse("the queued toggle applied at end of turn");
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content == ModeInstructions.SwitchedToBuild);

        // GET reports the truth the extension re-pulls after done.
        var got2 = await _client.GetAsync($"/api/v1/sessions/{sid}");
        using (var doc = JsonDocument.Parse(await got2.Content.ReadAsStringAsync()))
            doc.RootElement.GetProperty("plan_mode").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task PostTurn_mode_when_idle_applies_immediately()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { mode = "build" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("mode").GetString().Should().Be("build");
            doc.RootElement.TryGetProperty("queued", out _).Should().BeFalse(
                "an idle toggle answers immediately — queued only exists for parked requests");
        }
        session.PlanMode.Should().BeFalse();
        session.PendingModeAction.Should().BeNull();
    }

    [Fact]
    public async Task PostTurn_mode_midturn_with_tool_call_applies_at_tool_seam_before_done()
    {
        // A multi-tool turn (round 1 emits a tool call → a tool-call seam exists,
        // round 2 closes with text). The parked toggle must apply at the seam —
        // mid-turn — so mode_changed lands BEFORE done on the live stream, not
        // only in the end-of-turn finally fallback. This is the wiring test for
        // AcpTurnRunner passing session.PopPendingModeAction into the loop.
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        session.PlanMode.Should().BeTrue("new sessions default to plan mode");

        // Swap the pool's "default" client (per-test fixture instance) so this
        // turn streams the two-round fake instead of the HangingLlm gate.
        var pool = _app.Services.GetRequiredService<OpenMono.Llm.LlmClientPool>();
        pool.Set(OpenMono.Llm.BackendRegistry.DefaultBackendName, new TwoRoundToolLlm());

        // Park the toggle the way a mid-turn request would (the seam — and only
        // the seam — gets a chance to consume it before this turn's finally).
        session.PendingModeAction = "build";

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { message = "go" }, _cts.Token);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var sseBody = await res.Content.ReadAsStringAsync();

        // The seam applied the toggle while the turn was still streaming:
        // mode_changed was pushed before the runner wrote `done`. (With the seam
        // unwired, the end-of-turn fallback pushes it only AFTER done — the
        // ordering below is what pins mid-turn application.)
        sseBody.Should().Contain("event: mode_changed", "the seam applies the parked toggle mid-turn");
        sseBody.IndexOf("event: mode_changed", StringComparison.Ordinal)
            .Should().BeLessThan(sseBody.IndexOf("event: done", StringComparison.Ordinal),
                "the mode flip is pushed at the tool-call seam, not in the end-of-turn fallback after done");
        sseBody.Should().Contain("\"mode\":\"build\"");
        session.PlanMode.Should().BeFalse("the parked toggle applied at the tool-call seam mid-turn");
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content == ModeInstructions.SwitchedToBuild);
        session.Messages.Should().Contain(m => m.Role == MessageRole.Tool, "the turn actually made a tool call (a seam existed)");
        session.PendingModeAction.Should().BeNull("the seam consumed the parked toggle");
    }

    private async Task WaitUntilTurnStreamingAsync(string sid)
    {
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        // Poll until the turnTask has taken TurnLock (the streaming turn is live).
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var acquired = await session.TurnLock.WaitAsync(0);
            if (!acquired) return; // lock held by the streaming turn
            session.TurnLock.Release();
            await Task.Delay(50);
        }
        throw new TimeoutException("streaming turn never took TurnLock");
    }

    [Fact]
    public async Task PostTurn_releases_lock_when_host_heal_save_throws()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;

        // A session resumed with HostEnabled but no live pairing runs the
        // re-pair heal right after TurnLock is taken. If anything there throws
        // (here: store.Save on a read-only sessions dir), the lock must still
        // be released — otherwise the session is 409 session_busy forever.
        // Point the daemon URL at a closed port so any pairing attempt fails
        // instantly instead of touching a real local daemon.
        var origUrl = Environment.GetEnvironmentVariable(HostGatewayBootstrap.UrlEnv);
        Environment.SetEnvironmentVariable(HostGatewayBootstrap.UrlEnv, "http://127.0.0.1:1");
        session.State.Meta.HostEnabled = true;
        var dir = new DirectoryInfo(store.Directory);
        dir.Attributes |= FileAttributes.ReadOnly;
        try
        {
            var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { mode = "build" });
            // 500 proves the heal path actually threw (a silent 200 would
            // mean Save never failed and the test verified nothing).
            res.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }
        finally
        {
            dir.Attributes &= ~FileAttributes.ReadOnly;
            Environment.SetEnvironmentVariable(HostGatewayBootstrap.UrlEnv, origUrl);
        }

        var got = await session.TurnLock.WaitAsync(TimeSpan.FromSeconds(2));
        got.Should().BeTrue("the failed turn must release TurnLock");
        if (got) session.TurnLock.Release();
    }

    [Fact]
    public async Task PostTurn_returns_400_for_unknown_body_shape()
    {
        var sid = await CreateSessionAsync();
        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { greeting = "hello?" });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var raw = await res.Content.ReadAsStringAsync();
        raw.Should().Contain("invalid_body");
    }

    [Fact]
    public async Task PostTurn_with_abort_true_cancels_pending_pauses_and_returns_204()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        session.RegisterPause("perm_x", PendingResponseKind.Permission, "Bash|x");
        session.PendingIds.Should().NotBeEmpty();

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { abort = true });

        res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        session.PendingIds.Should().BeEmpty();
    }



    [Fact]
    public async Task DeleteSession_removes_session_from_store_and_returns_204()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid).Should().NotBeNull();

        var res = await _client.DeleteAsync($"/api/v1/sessions/{sid}");

        res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        store.TryGet(sid).Should().BeNull();
    }

    [Fact]
    public async Task DeleteSession_is_idempotent_for_missing_session()
    {
        var res = await _client.DeleteAsync("/api/v1/sessions/sess_missing");
        res.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task GetModels_returns_flat_menu_with_expected_shape()
    {
        var sid = await CreateSessionAsync();
        var registry = _app.Services.GetRequiredService<OpenMono.Llm.BackendRegistry>();
        registry.Add(new OpenMono.Llm.BackendDefinition
        {
            Name = "default",
            Endpoint = "http://127.0.0.1:1",
            DefaultModel = "gpt-4o",
            IsLocal = true,
        });
        registry.SetKey("default", "sk-test");

        // Make the session's model match the backend default so the active row is well-defined.
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var sess = store.TryGet(sid)!;
        sess.State.Model = "gpt-4o";
        store.Save(sess);

        var res = await _client.GetAsync($"/api/v1/models?session={sid}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("session_id").GetString().Should().Be(sid);
        root.GetProperty("default_backend").GetString().Should().Be("default");
        root.GetProperty("default_model").GetString().Should().Be("gpt-4o");

        var rows = root.GetProperty("models").EnumerateArray().ToList();
        rows.Should().NotBeEmpty();
        var defRow = rows.First(r => r.GetProperty("backend").GetString() == "default");
        defRow.GetProperty("has_key").GetBoolean().Should().BeTrue();
        defRow.GetProperty("is_default").GetBoolean().Should().BeTrue();
        defRow.GetProperty("is_active").GetBoolean().Should().BeTrue();
        defRow.GetProperty("rendered").GetString().Should().Contain("gpt-4o");
    }

    [Fact]
    public async Task GetModels_works_without_a_session_for_the_standalone_tab()
    {
        // The Models tab is unified: with no active session it still returns the full
        // flat menu (one row per backend/model) with the registry default marked active,
        // so managing/adding/default-setting works identically in and out of a session.
        var registry = _app.Services.GetRequiredService<OpenMono.Llm.BackendRegistry>();
        registry.Add(new OpenMono.Llm.BackendDefinition
        {
            Name = "default",
            Endpoint = "http://127.0.0.1:1",
            DefaultModel = "gpt-4o",
            IsLocal = true,
        });

        var res = await _client.GetAsync("/api/v1/models");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        // No session → empty session id, but the registry default is reported active.
        root.GetProperty("session_id").GetString().Should().BeEmpty();
        root.GetProperty("active_backend").GetString().Should().Be("default");
        root.GetProperty("active_model").GetString().Should().Be("gpt-4o");

        var rows = root.GetProperty("models").EnumerateArray().ToList();
        rows.Should().NotBeEmpty();
        var defRow = rows.First(r => r.GetProperty("backend").GetString() == "default");
        defRow.GetProperty("is_active").GetBoolean().Should().BeTrue();
        defRow.GetProperty("is_default").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task GetModels_normalizes_active_backend_and_model_for_fresh_session()
    {
        // A brand-new session has no explicit backend and adopts the config default model;
        // the menu must still report the EFFECTIVE pair so the extension's model chip renders.
        var sid = await CreateSessionAsync();

        var res = await _client.GetAsync($"/api/v1/models?session={sid}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("active_backend").GetString().Should().Be(OpenMono.Llm.BackendRegistry.DefaultBackendName);
        root.GetProperty("active_model").GetString().Should().Be("test-model");
    }

    [Fact]
    public async Task SetSessionBackend_honors_explicit_model_in_body()
    {
        var sid = await CreateSessionAsync();
        var registry = _app.Services.GetRequiredService<OpenMono.Llm.BackendRegistry>();
        registry.Add(new OpenMono.Llm.BackendDefinition
        {
            Name = "testhub",
            Endpoint = "http://127.0.0.1:1",
            DefaultModel = "gpt-4o-mini",
            IsLocal = true,
        });

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/backend",
            new { backend = "testhub", model = "gpt-4o-turbo" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("model").GetString().Should().Be("gpt-4o-turbo");

        var session = _app.Services.GetRequiredService<AcpSessionStore>().TryGet(sid);
        session!.State.ActiveBackend.Should().Be("testhub");
        session.State.Model.Should().Be("gpt-4o-turbo");
    }

    /// <summary>Starts a local inference stub advertising <c>n_ctx</c> on /props
    /// (plus an empty /v1/models) and records nothing else. Returns its port.</summary>
    private int StartWindowStub(int nCtx)
    {
        var port = GetFreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _extraListeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var path = ctx.Request.Url!.AbsolutePath;
                var body = path == "/props" ? $"{{\"n_ctx\":{nCtx},\"total_slots\":1}}" : "{\"data\":[]}";
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
        return port;
    }

    [Fact]
    public async Task SetSessionBackend_windowShrink_responseCarriesNotice()
    {
        var port = StartWindowStub(nCtx: 2048);
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        // ~3000 estimated tokens of history — well over 0.65x the 2048 stub window.
        session.State.Messages.Add(new Message { Role = MessageRole.User, Content = new string('x', 12000) });

        var registry = _app.Services.GetRequiredService<OpenMono.Llm.BackendRegistry>();
        registry.Add(new OpenMono.Llm.BackendDefinition
        {
            Name = "tinyhub",
            Endpoint = $"http://127.0.0.1:{port}",
            DefaultModel = "m-tiny",
            IsLocal = true,
        });

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/backend",
            new { backend = "tinyhub" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("context_window").GetInt32().Should().Be(2048);
        doc.RootElement.GetProperty("pending_context_shrink").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("notice").GetString().Should()
            .Be("Context window is now 2048 tokens; the conversation will be checkpointed or compacted before the next request.");
    }

    [Fact]
    public async Task SetSessionBackend_noShrink_noticeIsNull()
    {
        var sid = await CreateSessionAsync();

        var registry = _app.Services.GetRequiredService<OpenMono.Llm.BackendRegistry>();
        registry.Add(new OpenMono.Llm.BackendDefinition
        {
            Name = "deadhub",
            Endpoint = "http://127.0.0.1:1", // unreachable: window falls back to the configured size
            DefaultModel = "m-dead",
            IsLocal = true,
        });

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/backend",
            new { backend = "deadhub" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("pending_context_shrink").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("notice").ValueKind.Should().Be(JsonValueKind.Null);
    }



    [Fact]
    public async Task GetSessions_lists_workspace_sessions_with_digests()
    {
        var sid1 = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var s1 = store.TryGet(sid1)!;
        s1.Messages.Add(new Message { Role = MessageRole.User, Content = "Fix the parser bug" });
        s1.TurnCount = 1;
        store.Save(s1);

        await CreateSessionAsync();

        var res = await _client.GetAsync("/api/v1/sessions");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var sessions = doc.RootElement.GetProperty("sessions").EnumerateArray().ToArray();
        sessions.Length.Should().BeGreaterThanOrEqualTo(2);

        var first = sessions.Single(e => e.GetProperty("session_id").GetString() == sid1);
        first.GetProperty("title").GetString().Should().Be("Fix the parser bug");
        first.GetProperty("turn_count").GetInt32().Should().Be(1);
        first.GetProperty("model").GetString().Should().Be("test-model");
        first.GetProperty("message_count").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        first.GetProperty("started_at").GetString().Should().NotBeNullOrEmpty();
        first.GetProperty("last_activity_at").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GetPlans_returns_newest_first_with_expected_shape()
    {
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        session.State.Meta.Plans.Add(new PlanRecord { Id = "plan_a", Content = "first plan", CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        session.State.Meta.Plans.Add(new PlanRecord { Id = "plan_b", Content = "second plan", CreatedAtUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), Status = PlanStatus.Completed, DecidedAtUtc = new DateTime(2026, 1, 2, 1, 0, 0, DateTimeKind.Utc), ImplementationSummary = "Done: all steps shipped." });

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/plans");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var plans = doc.RootElement.EnumerateArray().ToList();
        plans.Should().HaveCount(2);
        plans[0].GetProperty("id").GetString().Should().Be("plan_b", "newest first");
        plans[0].GetProperty("status").GetString().Should().Be("Completed");
        plans[0].GetProperty("content").GetString().Should().Be("second plan");
        plans[0].GetProperty("implementation_summary").GetString().Should().Be("Done: all steps shipped.");
        plans[0].GetProperty("decided_at").GetDateTime().Should().Be(new DateTime(2026, 1, 2, 1, 0, 0, DateTimeKind.Utc));
        plans[1].GetProperty("id").GetString().Should().Be("plan_a");
        plans[1].GetProperty("status").GetString().Should().Be("Pending");
        plans[1].GetProperty("implementation_summary").ValueKind.Should().Be(JsonValueKind.Null, "a plan without a summary serializes the field as null");
    }

    [Fact]
    public async Task GetPlans_unknown_session_returns_404()
    {
        var res = await _client.GetAsync("/api/v1/sessions/sess_missing/plans");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostThinking_sets_level_and_persists()
    {
        // test-model has no advertised reasoning by default; make the store's
        // resolved profile effort-based so /thinking has real levels to set.
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        cfg.Llm.ServerReasoning = new OpenMono.Utils.ServerReasoningInfo
        {
            EffortLevels = ["low", "medium", "xhigh"],
            EffortDefaultLevel = "low",
        };

        var sid = await CreateSessionAsync();

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/thinking", new { level = "medium" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("level").GetString().Should().Be("medium");
        doc.RootElement.GetProperty("enabled").GetBoolean().Should().BeTrue();

        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var after = store.TryGet(sid)!;
        after.State.Meta.ThinkingLevel.Should().Be("medium");
        after.State.Meta.ThinkingEnabled.Should().BeTrue();
        // The pipeline bumped the revision (cross-process sync marker).
        after.State.Meta.Revision.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task PostThinking_cycles_when_no_level_given()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        cfg.Llm.ServerReasoning = new OpenMono.Utils.ServerReasoningInfo
        {
            EffortLevels = ["low", "medium", "xhigh"],
            EffortDefaultLevel = "low",
        };
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        store.TryGet(sid)!.State.Meta.ThinkingLevel = "low";

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/thinking", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("level").GetString().Should().Be("medium");
    }

    [Fact]
    public async Task PostThinking_survives_store_recreation()
    {
        // The whole point of the change: thinking now persists across process restarts.
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        cfg.Llm.ServerReasoning = new OpenMono.Utils.ServerReasoningInfo
        {
            EffortLevels = ["low", "medium", "xhigh"],
            EffortDefaultLevel = "low",
        };
        var sid = await CreateSessionAsync();
        await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/thinking", new { level = "xhigh" });

        var settings = _app.Services.GetRequiredService<AcpServerSettings>();
        var freshStore = new AcpSessionStore(cfg, settings, startReaper: false);
        try
        {
            var reloaded = freshStore.TryGet(sid)!;
            reloaded.State.Meta.ThinkingLevel.Should().Be("xhigh");
            reloaded.State.Meta.ThinkingEnabled.Should().BeTrue();
        }
        finally
        {
            freshStore.Dispose();
        }
    }

    [Fact]
    public async Task PostThinking_unknown_session_returns_404()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions/sess_missing/thinking", new { level = "low" });
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PostThinking_returns_level_description_for_tooltips()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        cfg.Llm.ServerReasoning = new OpenMono.Utils.ServerReasoningInfo
        {
            EffortLevels = ["low", "medium", "xhigh"],
            EffortDefaultLevel = "low",
        };
        var sid = await CreateSessionAsync();

        var res = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/thinking", new { level = "medium" });
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        // The extension renders the tooltip straight from this — without it the
        // badge loses its description after a user-initiated cycle.
        doc.RootElement.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task StateChanged_fires_snake_case_wire_shape_with_string_kind()
    {
        // Settings mutations during a live stream broadcast state_changed so the
        // extension can re-pull truth (e.g. thinking silently clamped by a model
        // switch). The wire shape must be stable JSON — kind as a snake_case
        // string, payload passthrough — not the raw C# record (PascalCase +
        // int enum) the sink used to receive.
        var sid = await CreateSessionAsync();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;

        var events = new List<(string Name, string Json)>();
        session.CurrentEventSink = (evt, payload) =>
        {
            events.Add((evt, JsonSerializer.Serialize(payload)));
            return Task.CompletedTask;
        };
        try
        {
            await session.Settings!.SetPlanModeAsync(false);
        }
        finally
        {
            session.CurrentEventSink = null;
        }

        events.Should().ContainSingle(e => e.Name == "state_changed");
        using var doc = JsonDocument.Parse(events.Single(e => e.Name == "state_changed").Json);
        doc.RootElement.GetProperty("kind").GetString().Should().Be("mode");
        doc.RootElement.GetProperty("payload").GetProperty("mode").GetString().Should().Be("build");
        // Guard against the old raw-record shape reappearing.
        doc.RootElement.TryGetProperty("Kind", out _).Should().BeFalse();
    }

    // --- POST /api/v1/git/profiles (create a profile from the extension) ---

    // Git profiles are written to preferences.json (settings.json is read-only in containers).
    private string SettingsPath() =>
        ConfigStore.PreferencesPath(_app.Services.GetRequiredService<AppConfig>());

    /// <summary>Run <paramref name="body"/> against a temp HOME containing an existing
    /// <c>~/.ssh/id_test</c> key so the server-side SSH path check passes.</summary>
    private async Task<(HttpStatusCode, JsonDocument)> PostProfileAsync(
        object body, string? sshKeyName = "id_test")
    {
        var (home, _) = await CreateHomeAsync(_tempDir, sshKeyName);
        OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = home;
        try
        {
            var res = await _client.PostAsJsonAsync("/api/v1/git/profiles", body);
            return (res.StatusCode, JsonDocument.Parse(await res.Content.ReadAsStringAsync()));
        }
        finally
        {
            OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = null;
        }
    }

    /// <summary>Same as <see cref="PostProfileAsync"/> but pins the profile to an
    /// <paramref name="existingHome"/> the caller already created, so several profiles
    /// can be written into one settings.json file.</summary>
    private async Task<JsonDocument> PostProfileInHomeAsync(string existingHome, object body)
    {
        OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = existingHome;
        try
        {
            var res = await _client.PostAsJsonAsync("/api/v1/git/profiles", body);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }
        finally
        {
            OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = null;
        }
    }

    private static Task<(string home, string sshDir)> CreateHomeAsync(
        string tempDir, string? sshKeyName = "id_test")
    {
        var home = Path.Combine(tempDir, $"home-{Guid.NewGuid():N}");
        var ssh = Path.Combine(home, ".ssh");
        Directory.CreateDirectory(ssh);
        if (sshKeyName is not null)
            File.WriteAllText(Path.Combine(ssh, sshKeyName), "fake-key");
        return Task.FromResult((home, ssh));
    }

    [Fact]
    public async Task CreateGitProfile_ssh_persists_normalized_key_and_never_a_token()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var path = SettingsPath();
        var existedBefore = File.Exists(path);

        var (status, doc) = await PostProfileAsync(new
        {
            name = "corp", type = "ssh", ssh_key = "~/.ssh/id_test",
            user = "Jane", email = "j@e.com",
        });

        status.Should().Be(HttpStatusCode.OK);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("name").GetString().Should().Be("corp");

        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        var p = saved.RootElement.GetProperty("git").GetProperty("profiles").GetProperty("corp");
        p.GetProperty("type").GetString().Should().Be("ssh");
        p.GetProperty("ssh_key").GetString().Should().Be("~/.ssh/id_test");
        p.TryGetProperty("token", out _).Should().BeFalse();
        p.TryGetProperty("token_env", out _).Should().BeFalse();

        // New settings file (this fixture's dir starts without one) is locked to 0600.
        if (!existedBefore && !OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            mode.HasFlag(UnixFileMode.GroupRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.OtherRead).Should().BeFalse();
        }
    }

    [Fact]
    public async Task CreateGitProfile_https_stores_host_only_no_secret()
    {
        var (_, doc) = await PostProfileAsync(new
        {
            name = "gh", type = "https", host = "gitlab.example.com", email = "j@e.com",
        });
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var p = saved.RootElement.GetProperty("git").GetProperty("profiles").GetProperty("gh");
        p.GetProperty("host").GetString().Should().Be("gitlab.example.com");
        p.TryGetProperty("token", out _).Should().BeFalse();
        p.TryGetProperty("token_env", out _).Should().BeFalse();
    }

    [Fact]
    public async Task CreateGitProfile_rejects_ssh_key_outside_dot_ssh()
    {
        var (status, doc) = await PostProfileAsync(
            new { name = "bad", type = "ssh", ssh_key = "/etc/passwd" },
            sshKeyName: null);

        status.Should().Be(HttpStatusCode.OK); // guidance style, not 4xx
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().Contain("~/.ssh");
    }

    [Fact]
    public async Task CreateGitProfile_set_default_updates_git_default()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();

        var (_, doc) = await PostProfileAsync(new
        {
            name = "dflt", type = "https", host = "github.com", set_default = true,
        });
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        saved.RootElement.GetProperty("git").GetProperty("default").GetString().Should().Be("dflt");
        cfg.Git.Default.Should().Be("dflt");
    }

    [Fact]
    public async Task CreateGitProfile_rejects_invalid_label_and_type()
    {
        // A friendly label is now allowed to contain spaces; a label with no letters/
        // numbers (cannot derive an id) is the invalid case.
        var (_, badName) = await PostProfileAsync(new { name = "???", type = "ssh", ssh_key = "id_test" });
        badName.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();

        var (_, badType) = await PostProfileAsync(new { name = "ok", type = "ftp", ssh_key = "id_test" });
        badType.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task CreateGitProfile_accepts_friendly_label_and_derives_id()
    {
        var (status, doc) = await PostProfileAsync(new
        {
            name = "Work key", type = "https", host = "github.com",
        });

        status.Should().Be(HttpStatusCode.OK);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        // The id (storage key) is the slug; the response also echoes the friendly label.
        doc.RootElement.GetProperty("name").GetString().Should().Be("work-key");
        doc.RootElement.GetProperty("label").GetString().Should().Be("Work key");

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var p = saved.RootElement.GetProperty("git").GetProperty("profiles").GetProperty("work-key");
        p.GetProperty("label").GetString().Should().Be("Work key");

        // GET /git exposes the label so the UI never has to show the slug.
        var list = await _client.GetAsync("/api/v1/git");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = listDoc.RootElement.GetProperty("profiles")
            .EnumerateArray().First(e => e.GetProperty("name").GetString() == "work-key");
        row.GetProperty("label").GetString().Should().Be("Work key");
    }

    [Fact]
    public async Task CreateGitProfile_rejects_duplicate_labels_that_slug_to_one_id()
    {
        var first = await PostProfileAsync(new { name = "Work key", type = "https", host = "github.com" });
        first.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        // "work-key" slugs to the same id as "Work key" — treated as a duplicate, not
        // silently overwriting the first profile.
        var dup = await PostProfileAsync(new { name = "work-key", type = "https", host = "github.com" });
        dup.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        dup.Item2.RootElement.GetProperty("error").GetString().Should().Contain("already exists");
    }

    // --- Edit an existing profile (POST /api/v1/git/profiles with an explicit id) ---

    [Fact]
    public async Task EditGitProfile_updates_label_and_keeps_existing_ssh_key_when_no_new_key_picked()
    {
        var created = await PostProfileAsync(new
        {
            name = "Corp key", type = "ssh", ssh_key = "~/.ssh/id_test", email = "old@e.com",
        });
        created.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        created.Item2.RootElement.GetProperty("name").GetString().Should().Be("corp-key");

        // The UI never receives key paths, so an edit resends nothing for ssh_key and
        // the stored path must survive; label + email move.
        var edited = await PostProfileAsync(new { name = "Corp key (new)", id = "corp-key", type = "ssh" });
        edited.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        edited.Item2.RootElement.GetProperty("name").GetString().Should().Be("corp-key");
        edited.Item2.RootElement.GetProperty("label").GetString().Should().Be("Corp key (new)");

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var p = saved.RootElement.GetProperty("git").GetProperty("profiles").GetProperty("corp-key");
        p.GetProperty("label").GetString().Should().Be("Corp key (new)");
        p.GetProperty("ssh_key").GetString().Should().Be("~/.ssh/id_test");
        p.TryGetProperty("email", out _).Should().BeFalse();
    }

    [Fact]
    public async Task EditGitProfile_renames_label_without_changing_id()
    {
        var created = await PostProfileAsync(new { name = "Typo key", type = "https", host = "github.com" });
        created.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        created.Item2.RootElement.GetProperty("name").GetString().Should().Be("typo-key");

        var edited = await PostProfileAsync(new { name = "Work key", id = "typo-key", type = "https", host = "gitlab.com" });
        edited.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        // The id is fixed on edit — it keys the container mount and the key dir.
        edited.Item2.RootElement.GetProperty("name").GetString().Should().Be("typo-key");
        edited.Item2.RootElement.GetProperty("label").GetString().Should().Be("Work key");

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var profiles = saved.RootElement.GetProperty("git").GetProperty("profiles");
        profiles.TryGetProperty("work-key", out _).Should().BeFalse();
        profiles.GetProperty("typo-key").GetProperty("host").GetString().Should().Be("gitlab.com");
    }

    [Fact]
    public async Task EditGitProfile_rejects_unknown_id()
    {
        var res = await PostProfileAsync(new { name = "Nope", id = "ghost", type = "https", host = "github.com" });
        res.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        res.Item2.RootElement.GetProperty("error").GetString().Should().Contain("to edit");
    }

    [Fact]
    public async Task EditGitProfile_rejects_rename_that_collides_with_existing_profile()
    {
        // "work" already exists in the fixture config.
        var created = await PostProfileAsync(new { name = "Mine", type = "https", host = "github.com" });
        created.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        created.Item2.RootElement.GetProperty("name").GetString().Should().Be("mine");

        var res = await PostProfileAsync(new { name = "Work", id = "mine", type = "https", host = "github.com" });
        res.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        res.Item2.RootElement.GetProperty("error").GetString().Should().Contain("already exists");

        // The collided-with profile is untouched.
        var list = await _client.GetAsync("/api/v1/git");
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        listDoc.RootElement.GetProperty("profiles")
            .EnumerateArray().Count(e => e.GetProperty("name").GetString() == "work").Should().Be(1);
    }

    // --- PUT /api/v1/git/profiles/{name}/default + DELETE /api/v1/git/profiles/{name} ---

    [Fact]
    public async Task SetDefaultGitProfile_updates_git_default()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        // Dedicated profile so the shared fixture profiles are never mutated.
        var created = await PostProfileAsync(new { name = "Set Def", type = "https", host = "github.com" });
        created.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        var res = await _client.PutAsync("/api/v1/git/profiles/set-def/default", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("default").GetString().Should().Be("set-def");

        cfg.Git.Default.Should().Be("set-def");
        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        saved.RootElement.GetProperty("git").GetProperty("default").GetString().Should().Be("set-def");
        // The profile itself is untouched by a default change.
        saved.RootElement.GetProperty("git").GetProperty("profiles").GetProperty("set-def")
            .GetProperty("host").GetString().Should().Be("github.com");
    }

    [Fact]
    public async Task SetDefaultGitProfile_rejects_unknown_name()
    {
        var res = await _client.PutAsync("/api/v1/git/profiles/ghost/default", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK); // guidance style, not 4xx
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task DeleteGitProfile_removes_profile_and_clears_dangling_default()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        // Same-home helper so both profiles land in one settings.json file.
        var (home, _) = await CreateHomeAsync(_tempDir);
        await PostProfileInHomeAsync(home, new
        {
            name = "Del Me", type = "https", host = "github.com", set_default = true,
        });
        var kept = await PostProfileInHomeAsync(home, new { name = "Keep Key", type = "https", host = "github.com" });
        kept.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        cfg.Git.Default.Should().Be("del-me");

        var res = await _client.DeleteAsync("/api/v1/git/profiles/del-me");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        cfg.Git.Profiles.ContainsKey("del-me").Should().BeFalse();
        cfg.Git.Default.Should().BeNull();

        using var saved = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var git = saved.RootElement.GetProperty("git");
        git.GetProperty("profiles").TryGetProperty("del-me", out _).Should().BeFalse();
        git.TryGetProperty("default", out _).Should().BeFalse();
        // Everything else survives.
        git.GetProperty("profiles").TryGetProperty("keep-key", out _).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteGitProfile_rejects_unknown_name()
    {
        var res = await _client.DeleteAsync("/api/v1/git/profiles/ghost");
        res.StatusCode.Should().Be(HttpStatusCode.OK); // guidance style, not 4xx
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task DeleteGitProfile_refused_while_session_uses_profile()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var store = _app.Services.GetRequiredService<AcpSessionStore>();

        var created = await PostProfileAsync(new { name = "Busy Key", type = "https", host = "github.com" });
        created.Item2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        var sid = await CreateSessionAsync();
        store.TryGet(sid)!.State.Meta.GitProfileName = "busy-key";

        var res = await _client.DeleteAsync("/api/v1/git/profiles/busy-key");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().Contain("session");

        cfg.Git.Profiles.ContainsKey("busy-key").Should().BeTrue();
    }

    // --- GET /api/v1/git/ssh-keys (dropdown source for the extension form) ---

    [Fact]
    public async Task ListGitSshKeys_returns_only_private_keys_tilde_prefixed()
    {
        var home = Path.Combine(_tempDir, $"home-{Guid.NewGuid():N}");
        var ssh = Path.Combine(home, ".ssh");
        Directory.CreateDirectory(ssh);
        File.WriteAllText(Path.Combine(ssh, "id_ed25519"), "fake");
        File.WriteAllText(Path.Combine(ssh, "id_ed25519.pub"), "pub");
        File.WriteAllText(Path.Combine(ssh, "known_hosts"), "hosts");
        File.WriteAllText(Path.Combine(ssh, ".keep"), "dot");
        File.WriteAllText(Path.Combine(ssh, "deploy.key"), "fake");

        OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = home;
        try
        {
            var res = await _client.GetAsync("/api/v1/git/ssh-keys");
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var keys = doc.RootElement.GetProperty("keys").EnumerateArray()
                .Select(e => e.GetString()).ToList();
            keys.Should().BeEquivalentTo(["~/.ssh/deploy.key", "~/.ssh/id_ed25519"]);
        }
        finally
        {
            OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = null;
        }
    }

    [Fact]
    public async Task ListGitSshKeys_missing_dot_ssh_returns_empty_list()
    {
        OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests =
            Path.Combine(_tempDir, $"none-{Guid.NewGuid():N}");
        try
        {
            var res = await _client.GetAsync("/api/v1/git/ssh-keys");
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("keys").GetArrayLength().Should().Be(0);
        }
        finally
        {
            OpenMono.Cli.Git.GitProfileValidator.HomeOverrideForTests = null;
        }
    }

    [Fact]
    public async Task GetSession_caps_probe_in_cache_reports_levels_and_server_caps_source()
    {
        var cfg = _app.Services.GetRequiredService<AppConfig>();
        var sid = await CreateSessionAsync();

        // The create-time SessionBackendSync probe can't reach a real server, so
        // the cache is empty; seed it for the session's endpoint+model.
        var store = _app.Services.GetRequiredService<AcpSessionStore>();
        var session = store.TryGet(sid)!;
        var endpoint = cfg.Llm.Endpoint;
        cfg.Capabilities.Set(endpoint, session.Model, new OpenMono.Utils.ServerReasoningInfo
        {
            EffortLevels = ["low", "high", "xhigh"],
            EffortSource = "server_caps",
            HasThinkingTemplate = true,
        });

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var levels = doc.RootElement.GetProperty("thinking_levels").EnumerateArray()
            .Select(e => e.GetString()).ToArray();
        levels.Should().Equal("off", "low", "high", "xhigh");
        doc.RootElement.GetProperty("thinking_source").GetString().Should().Be("server_caps");
    }

    private async Task<string> CreateSessionAsync()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", new { });
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("session_id").GetString()!;
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }





    /// <summary>
    /// The shared fixture client stands in for a compliant client: a POST always
    /// carries JSON, so bodyless POSTs (undo, redo, cancel) get an empty JSON body.
    /// Bodyless PUT and DELETE go out unchanged; the server accepts them without a
    /// content type. Content-type tests use a raw client to assert the rules.
    /// </summary>
    private sealed class JsonPostContentHandler : DelegatingHandler
    {
        public JsonPostContentHandler() : base(new HttpClientHandler()) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                request.Content ??= new ByteArrayContent([]);
                request.Content.Headers.ContentType ??= new MediaTypeHeaderValue("application/json");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class HangingLlm : ILlmClient
    {
        private readonly TaskCompletionSource _gate = new();

        public void Release() => _gate.TrySetResult();

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await _gate.Task.WaitAsync(ct);
            yield return new StreamChunk { IsComplete = true };
        }

        public void Dispose() => _gate.TrySetResult();
    }

    /// <summary>
    /// Round 1: a tool call (creates a tool-call seam). Round 2: closing text.
    /// The tool name is not registered, so the loop feeds "Unknown tool" back and
    /// re-enters — the seam check runs at the top of that next iteration.
    /// </summary>
    private sealed class TwoRoundToolLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var round = messages.Any(m => m.Role == MessageRole.Tool);
            var chunks = round
                ? new[] { new StreamChunk { TextDelta = "Done!", IsComplete = false }, new StreamChunk { IsComplete = true } }
                : [new StreamChunk { ToolCallDelta = new ToolCall { Id = "t1", Name = "TestTool", Arguments = "{}" }, IsComplete = false }, new StreamChunk { IsComplete = true }];
            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }
}
