using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Tools;

/// <summary>
/// Per-backend web gateway routing: route order, key selection, independent routing for
/// concurrent sessions, per-URL capability caching and secrets-file persistence.
/// </summary>
[Collection("WebGatewayProbe")]
public sealed class WebGatewayRoutingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-webgw-{Guid.NewGuid():N}");

    public WebGatewayRoutingTests()
    {
        Directory.CreateDirectory(_dir);
        GatewayCapabilities.ResetCache();
    }

    public void Dispose()
    {
        GatewayCapabilities.HandlerOverride = null;
        GatewayCapabilities.ResetCache();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(f(r));
    }

    private static BackendRegistry Registry()
    {
        var reg = new BackendRegistry();
        reg.Add(new BackendDefinition { Name = "default", Endpoint = "http://default.test:1" });
        reg.Add(new BackendDefinition { Name = "relay", Endpoint = "http://relay.test:1", WebGateway = "http://gw-relay.test:2/" });
        reg.Add(new BackendDefinition { Name = "local", Endpoint = "http://local.test:1" });
        reg.Add(new BackendDefinition { Name = "solo", Endpoint = "http://solo.test:1", WebGateway = "http://gw-solo.test:2" });
        reg.SetKey("relay", "relay-model-key");
        reg.SetWebGatewayKey("relay", "relay-gw-key");
        reg.SetKey("solo", "solo-model-key");
        return reg;
    }

    private static AppConfig Config(string? gateway = "http://gw-global.test:3")
    {
        var c = new AppConfig { WorkingDirectory = "/tmp" };
        c.Llm.Endpoint = "http://default.test:1";
        c.Llm.ApiKey = "default-key";
        c.Web.Gateway = gateway;
        return c;
    }

    [Fact]
    public void BackendGateway_UsesItsGatewayKey_ThenGlobal()
    {
        var routes = GatewayCapabilities.ResolveRoutes(Config(), "relay", Registry());
        routes.Select(r => r.Url).Should().Equal("http://gw-relay.test:2", "http://gw-global.test:3");
        routes[0].ApiKey.Should().Be("relay-gw-key");
        routes[0].Source.Should().Be("backend:relay");
        routes[1].ApiKey.Should().Be("default-key", "no global gateway key is stored, so the default key is kept (compat)");
    }

    [Fact]
    public void BackendGateway_WithoutGatewayKey_UsesBackendKey()
    {
        var routes = GatewayCapabilities.ResolveRoutes(Config(), "solo", Registry());
        routes[0].ApiKey.Should().Be("solo-model-key");
    }

    [Fact]
    public void GlobalGatewayKey_WinsOverDefaultKey()
    {
        var reg = Registry();
        reg.SetWebGatewayKey(null, "global-gw-key");
        var routes = GatewayCapabilities.ResolveRoutes(Config(), "local", reg);
        routes.Should().ContainSingle();
        routes[0].Url.Should().Be("http://gw-global.test:3");
        routes[0].ApiKey.Should().Be("global-gw-key");
    }

    [Fact]
    public void NoGateway_FallsBackToEndpoint_UnlessDisabled()
    {
        var cfg = Config(gateway: null);
        var routes = GatewayCapabilities.ResolveRoutes(cfg, "local", Registry());
        routes.Should().ContainSingle().Which.Source.Should().Be("endpoint");
        routes[0].Url.Should().Be("http://default.test:1");

        cfg.Web.EndpointAsGateway = "false";
        GatewayCapabilities.ResolveRoutes(cfg, "local", Registry()).Should().BeEmpty();
    }

    [Fact]
    public void UnknownBackend_UsesRegistryDefault()
    {
        var routes = GatewayCapabilities.ResolveRoutes(Config(), "nope", Registry());
        routes.Select(r => r.Source).Should().Equal("global");
    }

    private static ToolContext Ctx(AppConfig cfg, BackendRegistry reg, string? backend) => new()
    {
        ToolRegistry = new ToolRegistry(),
        Session = new SessionState { ActiveBackend = backend },
        Permissions = new PermissionEngine(cfg, new TerminalRenderer(), new TerminalRenderer()),
        Config = cfg,
        WorkingDirectory = "/tmp",
        WriteOutput = _ => { },
        AskUser = (_, _) => Task.FromResult(""),
        Backends = reg,
    };

    private static string Hits(string tag) =>
        JsonSerializer.Serialize(new
        {
            results = new[]
            {
                new { title = $"alpha beta {tag} one", url = $"https://a.example/{tag}", content = "alpha beta" },
                new { title = $"alpha beta {tag} two", url = $"https://b.example/{tag}", content = "alpha beta" },
                new { title = $"alpha beta {tag} three", url = $"https://c.example/{tag}", content = "alpha beta" },
                new { title = $"alpha beta {tag} four", url = $"https://d.example/{tag}", content = "alpha beta" },
            },
        });

    private static JsonElement Query() => JsonDocument.Parse("""{"query":"alpha beta"}""").RootElement;

    [Fact]
    public async Task ConcurrentSessions_RouteIndependently_WithTheirOwnKeys()
    {
        var cfg = Config();
        cfg.Web.Search = "true";
        cfg.Web.WikipediaAnchor = "false";
        var reg = Registry();
        var seen = new ConcurrentBag<(string Host, string? Auth)>();
        var tool = new WebSearchTool(new Handler(req =>
        {
            seen.Add((req.RequestUri!.Host, req.Headers.Authorization?.Parameter));
            var body = Hits(req.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));

        var relay = tool.ExecuteAsync(Query(), Ctx(cfg, reg, "relay"), CancellationToken.None);
        var local = tool.ExecuteAsync(Query(), Ctx(cfg, reg, "local"), CancellationToken.None);
        var results = await Task.WhenAll(relay, local);

        results[0].Content.Should().Contain("gw-relay.test");
        results[1].Content.Should().Contain("gw-global.test");
        seen.Should().Contain(("gw-relay.test", "relay-gw-key"));
        seen.Should().Contain(("gw-global.test", "default-key"));
        seen.Should().NotContain(s => s.Host == "gw-relay.test" && s.Auth != "relay-gw-key");
    }

    [Fact]
    public async Task BackendGatewayRejected_FallsThroughToGlobalGateway()
    {
        var cfg = Config();
        cfg.Web.Search = "true";
        cfg.Web.WikipediaAnchor = "false";
        var calls = new List<string>();
        var tool = new WebSearchTool(new Handler(req =>
        {
            lock (calls) calls.Add(req.RequestUri!.Host);
            if (req.RequestUri!.Host == "gw-relay.test")
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(Hits("global"), Encoding.UTF8, "application/json") };
        }));

        var result = await tool.ExecuteAsync(Query(), Ctx(cfg, Registry(), "relay"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("alpha beta global one");
        calls.Should().StartWith(["gw-relay.test", "gw-global.test"]);
    }

    [Fact]
    public async Task Capabilities_AreProbedOncePerGatewayUrl()
    {
        var probes = new ConcurrentDictionary<string, int>();
        GatewayCapabilities.HandlerOverride = new Handler(req =>
        {
            probes.AddOrUpdate(req.RequestUri!.Host, 1, (_, n) => n + 1);
            var body = req.RequestUri!.Host == "gw-relay.test"
                ? """{"search":true,"scrape":false}"""
                : """{"search":false,"scrape":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        GatewayCapabilities.ResetCache();
        var cfg = Config();
        var reg = Registry();

        for (var i = 0; i < 3; i++)
        {
            var search = await GatewayCapabilities.EnabledRoutesAsync(cfg, "relay", reg, GatewayCapabilities.WebService.Search, CancellationToken.None);
            search.Select(r => r.Url).Should().Equal("http://gw-relay.test:2");
            var scrape = await GatewayCapabilities.EnabledRoutesAsync(cfg, "relay", reg, GatewayCapabilities.WebService.Scrape, CancellationToken.None);
            scrape.Select(r => r.Url).Should().Equal("http://gw-global.test:3");
        }

        probes["gw-relay.test"].Should().Be(1);
        probes["gw-global.test"].Should().Be(1);
    }

    [Fact]
    public async Task ExplicitSearchOff_SkipsAllGateways()
    {
        var cfg = Config();
        cfg.Web.Search = "false";
        (await GatewayCapabilities.EnabledRoutesAsync(cfg, "relay", Registry(), GatewayCapabilities.WebService.Search, CancellationToken.None))
            .Should().BeEmpty();
    }

    [Fact]
    public void Persistence_GatewayUrlInBackendsJson_KeyOnlyInSecrets()
    {
        var file = Path.Combine(_dir, "backends.json");
        Registry().SaveToFile(file);

        var backends = File.ReadAllText(file);
        backends.Should().Contain("\"web_gateway\": \"http://gw-relay.test:2/\"");
        backends.Should().NotContain("relay-gw-key").And.NotContain("relay-model-key");

        var secrets = BackendSecretsFile.Load(BackendSecretsFile.PathFor(file));
        secrets["relay@web_gateway"].Should().Be("relay-gw-key");
        secrets["relay"].Should().Be("relay-model-key");
        secrets.Should().NotContainKey("solo@web_gateway");

        var loaded = new BackendRegistry();
        loaded.LoadFromFile(file);
        loaded.Get("relay")!.WebGateway.Should().Be("http://gw-relay.test:2/");
        loaded.GetWebGatewayKey("relay").Should().Be("relay-gw-key");
        loaded.GetKey("relay").Should().Be("relay-model-key");
        loaded.Has("relay@web_gateway").Should().BeFalse();

        loaded.Remove("relay");
        loaded.SaveToFile(file);
        BackendSecretsFile.Load(BackendSecretsFile.PathFor(file)).Should().NotContainKey("relay@web_gateway");
    }

    [Fact]
    public void Persistence_GlobalGatewayKey_RoundTrips()
    {
        var file = Path.Combine(_dir, "backends.json");
        var reg = Registry();
        reg.SetWebGatewayKey(null, "global-gw-key");
        reg.SaveToFile(file);
        BackendSecretsFile.Load(BackendSecretsFile.PathFor(file))["@web_gateway"].Should().Be("global-gw-key");

        var loaded = new BackendRegistry();
        loaded.LoadFromFile(file);
        loaded.GetWebGatewayKey(null).Should().Be("global-gw-key");
    }

    [Fact]
    public void Loopback_gateway_urls_get_the_container_host_alias_at_use_time()
    {
        var config = new AppConfig();
        config.Web.Gateway = "http://127.0.0.1:47480";
        var registry = new BackendRegistry();
        registry.Add(new BackendDefinition { Name = "local", Endpoint = "http://localhost:7474", WebGateway = "http://localhost:8088/" });
        try
        {
            LoopbackAlias.Set("host.docker.internal");
            var routes = GatewayCapabilities.ResolveRoutes(config, "local", registry);
            routes.Select(r => r.Url).Should().StartWith(["http://host.docker.internal:8088", "http://host.docker.internal:47480"]);
            registry.Get("local")!.WebGateway.Should().Be("http://localhost:8088/", "stored config stays canonical");
        }
        finally
        {
            LoopbackAlias.Set(null);
        }
        GatewayCapabilities.ResolveRoutes(config, "local", registry)[0].Url.Should().Be("http://localhost:8088");
    }

    [Fact]
    public void RefreshFromDisk_picks_up_external_gateway_edits_but_keeps_in_memory_edits_when_unchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"om-gw-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "backends.json");
            File.WriteAllText(file, """{ "relay": { "endpoint": "http://relay.test:1", "web_gateway": "http://gw-a.test:1" } }""");
            var reg = new BackendRegistry();
            reg.LoadFromFile(file);

            reg.Add(reg.Get("relay")! with { WebGateway = "http://gw-mem.test:1" });
            reg.RefreshFromDisk();
            reg.Get("relay")!.WebGateway.Should().Be("http://gw-mem.test:1", "an unchanged file must not reset in-memory edits");

            File.WriteAllText(file, """{ "relay": { "endpoint": "http://relay.test:1", "web_gateway": "http://gw-b.test:1" } }""");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            reg.RefreshFromDisk();
            reg.Get("relay")!.WebGateway.Should().Be("http://gw-b.test:1");

            File.WriteAllText(file, """{ "relay": { "endpoint": "http://relay.test:1" } }""");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(10));
            reg.RefreshFromDisk();
            reg.Get("relay")!.WebGateway.Should().BeNull();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RefreshFromDisk_is_a_no_op_for_in_memory_registries()
    {
        var reg = Registry();
        var before = reg.All.Select(b => b.Name).OrderBy(n => n).ToList();
        reg.RefreshFromDisk();
        reg.All.Select(b => b.Name).OrderBy(n => n).Should().Equal(before);
    }
}

[CollectionDefinition("WebGatewayProbe", DisableParallelization = true)]
public sealed class WebGatewayProbeCollection { }
