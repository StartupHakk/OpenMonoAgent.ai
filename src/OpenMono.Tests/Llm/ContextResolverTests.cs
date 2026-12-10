using System.Net;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

public class ContextResolverTests
{
    // A fake handler that answers by request path and records the bearer token sent,
    // so tests can assert which key reached which endpoint and how often it was probed.
    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<string, Func<HttpResponseMessage>> _responders;

        public CapturingHandler(Func<string, Func<HttpResponseMessage>> responders) => _responders = responders;

        public List<string> Paths { get; } = [];
        public List<string?> Bearers { get; } = [];

        public int PropsProbes => Paths.Count(p => p == "/props");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            Bearers.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(_responders(path)());
        }
    }

    private static Func<HttpResponseMessage> Json(string body)
        => () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static Func<HttpResponseMessage> Status(HttpStatusCode code)
        => () => new HttpResponseMessage(code);

    private static Func<string, Func<HttpResponseMessage>> Props(string body)
        => path => path == "/props" ? Json(body) : Status(HttpStatusCode.NotFound);

    private static Func<string, Func<HttpResponseMessage>> NothingUseful
        => _ => Status(HttpStatusCode.NotFound);

    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static AppConfig Config(
        string endpoint = "http://test-host:7474", string? apiKey = null,
        int ctx = 196_608, bool explicitCtx = false)
        => new()
        {
            Llm =
            {
                Endpoint = endpoint,
                ApiKey = apiKey,
                ContextSize = ctx,
                ContextSizeExplicit = explicitCtx,
            },
        };

    private static BackendRegistry Registry(params BackendDefinition[] defs)
    {
        var registry = new BackendRegistry();
        foreach (var def in defs) registry.Add(def);
        return registry;
    }

    private static readonly BackendDefinition DefaultBackend = new()
    {
        Name = BackendRegistry.DefaultBackendName,
        Endpoint = "http://test-host:7474",
        DefaultModel = "default-model",
        ProviderType = "openai-compat",
    };

    private static readonly BackendDefinition OtherBackend = new()
    {
        Name = "remote",
        Endpoint = "http://other-host:8080",
        DefaultModel = "remote-model",
        ProviderType = "anthropic",
    };

    private const string PropsBody = """{"default_generation_settings":{"n_ctx":65536},"total_slots":2}""";

    [Fact]
    public async Task NonDefaultBackend_UsesItsOwnKeyAsBearer()
    {
        var registry = Registry(DefaultBackend, OtherBackend);
        registry.SetKey("remote", "remote-key");
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState { ActiveBackend = "remote" };

        var ctx = await resolver.ResolveForSessionAsync(session, registry, Config(apiKey: "config-key"), CancellationToken.None);

        handler.Bearers.Should().OnlyContain(b => b == "remote-key");
        ctx.Endpoint.Should().Be("http://other-host:8080");
        ctx.Model.Should().Be("remote-model");
        ctx.Slots.Should().Be(2);
        // Kind comes from what the server exposes, not the provider type; this fixture has no build_info.
        ctx.BackendKind.Should().Be(ContextProbeRules.KindUnknown);
        ctx.Source.Should().Be(ContextSizeSource.Server);
        ctx.Size.Should().Be(65536);
        session.EffectiveContext.Should().Be(ctx);
    }

    [Fact]
    public async Task BackendKind_FromBuildInfo()
    {
        var handler = new CapturingHandler(Props("""{"default_generation_settings":{"n_ctx":65536},"build_info":"b6200-1a2b3c4d"}"""));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);

        var ctx = await resolver.ResolveForSessionAsync(new SessionState(), Registry(DefaultBackend), Config(), CancellationToken.None);

        ctx.BackendKind.Should().Be(ContextProbeRules.KindLlamaCpp);
    }

    [Fact]
    public async Task BackendContextSize_IsTheFallback_AndNeverCapsAMeasuredValue()
    {
        var withSize = OtherBackend with { ProviderType = "openai-compat", ContextSize = 40_960 };
        var registry = Registry(DefaultBackend, withSize);

        var silent = new ContextResolver(new FakeTimeProvider(), () => new CapturingHandler(NothingUseful));
        var fallback = await silent.ResolveForSessionAsync(new SessionState { ActiveBackend = "remote" }, registry, Config(), CancellationToken.None);
        fallback.Size.Should().Be(40_960);
        fallback.Source.Should().Be(ContextSizeSource.Configured);

        // The server reports 65536: what it actually serves wins over the backend's
        // (stale) context_size — a registry value never clamps a measured window.
        var reporting = new ContextResolver(new FakeTimeProvider(), () => new CapturingHandler(Props(PropsBody)));
        var measured = await reporting.ResolveForSessionAsync(new SessionState { ActiveBackend = "remote" }, registry, Config(), CancellationToken.None);
        measured.Size.Should().Be(65536);
        measured.Source.Should().Be(ContextSizeSource.Server);

        // Same for a backend context_size above what the server reports.
        var roomy = OtherBackend with { ProviderType = "openai-compat", ContextSize = 200_000 };
        var fresh = new ContextResolver(new FakeTimeProvider(), () => new CapturingHandler(Props(PropsBody)));
        var server = await fresh.ResolveForSessionAsync(new SessionState { ActiveBackend = "remote" }, Registry(DefaultBackend, roomy), Config(), CancellationToken.None);
        server.Size.Should().Be(65536);
        server.Source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public async Task GlobalContextCap_ClampsTheDefaultBackend_ButNotAnotherBackend()
    {
        // llm.context_size = 32768 is explicit (set for the default backend). The other
        // backend has no cap of its own and its server reports 65536: it keeps that.
        var registry = Registry(DefaultBackend, OtherBackend);
        var resolver = new ContextResolver(new FakeTimeProvider(), () => new CapturingHandler(Props(PropsBody)));
        var config = Config(ctx: 32_768, explicitCtx: true);

        var other = await resolver.ResolveForSessionAsync(new SessionState { ActiveBackend = "remote" }, registry, config, CancellationToken.None);
        other.Size.Should().Be(65536);
        other.Source.Should().Be(ContextSizeSource.Server);

        var defaulted = await resolver.ResolveForSessionAsync(new SessionState(), registry, config, CancellationToken.None);
        defaulted.Size.Should().Be(32_768);
        defaulted.Source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public async Task DefaultBackend_FallsBackToConfigKey()
    {
        var registry = Registry(DefaultBackend);
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState(); // no ActiveBackend → registry default

        await resolver.ResolveForSessionAsync(session, registry, Config(apiKey: "config-key"), CancellationToken.None);

        handler.Bearers.Should().OnlyContain(b => b == "config-key");
    }

    [Fact]
    public async Task NoRegistry_UsesConfigEndpointAndConfigKey()
    {
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState { Model = "session-model" };

        var ctx = await resolver.ResolveForSessionAsync(session, registry: null, Config(apiKey: "config-key"), CancellationToken.None);

        handler.Bearers.Should().OnlyContain(b => b == "config-key");
        ctx.Endpoint.Should().Be("http://test-host:7474");
        ctx.Model.Should().Be("session-model");
        ctx.Source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public async Task NonDefaultBackend_NeverReceivesConfigKey()
    {
        // Registry knows the backend but holds no key for it: the probe runs WITHOUT a
        // bearer — the config key belongs to the default backend only.
        var registry = Registry(DefaultBackend, OtherBackend);
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState { ActiveBackend = "remote" };

        await resolver.ResolveForSessionAsync(session, registry, Config(apiKey: "config-key"), CancellationToken.None);

        handler.Bearers.Should().NotBeEmpty();
        handler.Bearers.Should().OnlyContain(b => b == null);
    }

    [Fact]
    public async Task UnknownActiveBackend_FallsBackToRegistryDefault()
    {
        var registry = Registry(DefaultBackend);
        registry.SetKey(BackendRegistry.DefaultBackendName, "default-key");
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState { ActiveBackend = "no-such-backend" };

        var ctx = await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);

        handler.Bearers.Should().OnlyContain(b => b == "default-key");
        ctx.Endpoint.Should().Be("http://test-host:7474");
    }

    [Fact]
    public async Task CacheHitWithin60s_DoesNotReprobe_ExpiryReprobes()
    {
        var clock = new FakeTimeProvider();
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(clock, () => handler);
        var registry = Registry(DefaultBackend);
        var session = new SessionState();

        var first = await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);
        clock.Now = clock.Now + TimeSpan.FromSeconds(59);

        var second = await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);

        second.Should().BeSameAs(first);
        handler.PropsProbes.Should().Be(1);

        clock.Now = clock.Now + TimeSpan.FromSeconds(2); // now 61 s old

        var third = await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);

        handler.PropsProbes.Should().Be(2);
        third.Should().NotBeSameAs(first);
        third.Size.Should().Be(first.Size);
        third.Source.Should().Be(first.Source);
        third.Endpoint.Should().Be(first.Endpoint);
        third.Model.Should().Be(first.Model);
        third.Slots.Should().Be(first.Slots);
        third.BackendKind.Should().Be(first.BackendKind);
        third.ProbedAtUtc.Should().BeAfter(first.ProbedAtUtc);
    }

    [Fact]
    public async Task InvalidateForcesReprobe()
    {
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var registry = Registry(DefaultBackend);
        var session = new SessionState();

        await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);
        resolver.Invalidate("http://test-host:7474", "default-model");
        await resolver.ResolveForSessionAsync(session, registry, Config(), CancellationToken.None);

        handler.PropsProbes.Should().Be(2);
    }

    [Fact]
    public async Task UnreachableServer_NoExplicitConfig_IsUnknownWithZeroSize()
    {
        var handler = new CapturingHandler(NothingUseful);
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState();

        var ctx = await resolver.ResolveForSessionAsync(session, Registry(DefaultBackend), Config(), CancellationToken.None);

        ctx.Size.Should().Be(0);
        ctx.Source.Should().Be(ContextSizeSource.Unknown);
        session.EffectiveContext.Should().Be(ctx);
    }

    [Fact]
    public async Task UnreachableServer_ExplicitConfig_UsesConfigured()
    {
        var handler = new CapturingHandler(NothingUseful);
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);
        var session = new SessionState();

        var ctx = await resolver.ResolveForSessionAsync(
            session, Registry(DefaultBackend), Config(ctx: 32_000, explicitCtx: true), CancellationToken.None);

        ctx.Size.Should().Be(32_000);
        ctx.Source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public async Task ExplicitConfig_CapsALargerServerValue()
    {
        var handler = new CapturingHandler(Props(PropsBody)); // server reports 65536
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler);

        var capped = await resolver.ResolveForSessionAsync(
            new SessionState(), Registry(DefaultBackend), Config(ctx: 32_768, explicitCtx: true), CancellationToken.None);

        capped.Size.Should().Be(32_768);
        capped.Source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public async Task ExplicitCap_SurvivesStartupDetectionOfASmallerDefaultServer()
    {
        // Startup: explicit 131072, default server reports 32768 -> llm.ContextSize becomes 32768.
        var config = Config(ctx: 131_072, explicitCtx: true);
        ContextSizeResolver.ApplyDetection(new ContextSizeDetection(32_768, "props.n_ctx", 1), config.Llm);
        config.Llm.ContextSize.Should().Be(32_768);

        // Another backend reporting 65536 is capped by the configured 131072, not by 32768.
        var resolver = new ContextResolver(new FakeTimeProvider(), () => new CapturingHandler(Props(PropsBody)));
        var ctx = await resolver.ResolveForSessionAsync(new SessionState(), Registry(DefaultBackend), config, CancellationToken.None);

        ctx.Size.Should().Be(65_536);
        ctx.Source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public async Task HandlerThatThrows_IsNotFatal_IsUnknown()
    {
        var resolver = new ContextResolver(
            new FakeTimeProvider(),
            () => throw new HttpRequestException("boom"));
        var session = new SessionState();

        var ctx = await resolver.ResolveForSessionAsync(session, Registry(DefaultBackend), Config(), CancellationToken.None);

        ctx.Size.Should().Be(0);
        ctx.Source.Should().Be(ContextSizeSource.Unknown);
    }

    [Fact]
    public void ContextSizeOr_FallsBackWhenMissingOrZero()
    {
        var session = new SessionState();
        session.ContextSizeOr(196_608).Should().Be(196_608);

        session.EffectiveContext = new EffectiveContext(
            0, ContextSizeSource.Unknown, "http://x", null, null, null, DateTime.UtcNow);
        session.ContextSizeOr(196_608).Should().Be(196_608);

        session.EffectiveContext = new EffectiveContext(
            65_536, ContextSizeSource.Server, "http://x", null, null, null, DateTime.UtcNow);
        session.ContextSizeOr(196_608).Should().Be(65_536);
    }

    [Fact]
    public async Task EnsureSessionContext_DefaultBackend_ExplicitlyConfigured_SeedsWithoutProbing()
    {
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = Registry(DefaultBackend, OtherBackend) };
        var config = Config(ctx: 131_072);
        config.Llm.ContextSizeSource = ContextSizeSource.Configured;
        var session = new SessionState();

        var size = await resolver.EnsureSessionContextAsync(session, config, CancellationToken.None);

        size.Should().Be(131_072);
        handler.Paths.Should().BeEmpty();
        session.EffectiveContext!.Source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public async Task EnsureSessionContext_DefaultBackend_Unresolved_SeedsFromConfigWithoutProbing()
    {
        // Startup resolution never ran (a host driving the loop directly): the configured
        // size is the only one this host has, so it seeds the session without a probe.
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = Registry(DefaultBackend, OtherBackend) };
        var config = Config(ctx: 131_072);
        config.Llm.ContextSizeSource = ContextSizeSource.Unresolved;
        var session = new SessionState();

        var size = await resolver.EnsureSessionContextAsync(session, config, CancellationToken.None);

        size.Should().Be(131_072);
        handler.Paths.Should().BeEmpty();
        session.EffectiveContext!.Source.Should().Be(ContextSizeSource.Unresolved);
    }

    [Fact]
    public async Task EnsureSessionContext_DefaultBackend_UnknownStartupValue_IsNotSeeded_ProbesInstead()
    {
        // Startup resolution ran and found nothing: there is no value to reuse, so it probes.
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = Registry(DefaultBackend, OtherBackend) };
        var config = Config(ctx: 131_072);
        config.Llm.ContextSizeSource = ContextSizeSource.Unknown;
        var session = new SessionState();

        var size = await resolver.EnsureSessionContextAsync(session, config, CancellationToken.None);

        size.Should().Be(65536);
        handler.Paths.Should().NotBeEmpty();
    }

    [Fact]
    public async Task EnsureSessionContext_DefaultBackend_ServerSourcedStartupValue_IsNotSeeded_ProbesInstead()
    {
        // A detection-overwritten Llm.ContextSize is a measurement of the DEFAULT backend at
        // startup — it must not be passed off as this session's own measurement without a probe.
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = Registry(DefaultBackend, OtherBackend) };
        var config = Config(ctx: 131_072);
        config.Llm.ContextSizeSource = ContextSizeSource.Server;
        var session = new SessionState();

        var size = await resolver.EnsureSessionContextAsync(session, config, CancellationToken.None);

        size.Should().Be(65536); // the probed value, not the startup value
        handler.Paths.Should().NotBeEmpty();
        session.EffectiveContext!.Source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public async Task EnsureSessionContext_NonDefaultBackend_ProbesThatBackend()
    {
        var registry = Registry(DefaultBackend, OtherBackend);
        registry.SetKey("remote", "remote-key");
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = registry };
        var config = Config(ctx: 131_072, apiKey: "config-key");
        config.Llm.ContextSizeSource = ContextSizeSource.Server;
        var session = new SessionState { ActiveBackend = "remote" };

        var size = await resolver.EnsureSessionContextAsync(session, config, CancellationToken.None);

        size.Should().Be(65536);
        handler.Bearers.Should().OnlyContain(b => b == "remote-key");
    }

    [Fact]
    public async Task SwitchingOneSession_DoesNotChangeAnotherSessionOrTheGlobal()
    {
        var registry = Registry(DefaultBackend, OtherBackend);
        registry.SetKey("remote", "remote-key");
        var handler = new CapturingHandler(Props(PropsBody));
        var resolver = new ContextResolver(new FakeTimeProvider(), () => handler) { Registry = registry };
        var config = Config(ctx: 131_072);
        // Explicitly configured: the default-backend sessions seed from it without probing,
        // so the test isolates the switch behavior from the probe path.
        config.Llm.ContextSizeSource = ContextSizeSource.Configured;
        var a = new SessionState();
        var b = new SessionState();
        await resolver.EnsureSessionContextAsync(a, config, CancellationToken.None);
        await resolver.EnsureSessionContextAsync(b, config, CancellationToken.None);

        a.ActiveBackend = "remote";
        resolver.Invalidate("http://other-host:8080", a.Model);
        await resolver.ResolveForSessionAsync(a, config, CancellationToken.None);

        a.ContextSizeOr(config.Llm.ContextSize).Should().Be(65536);
        b.ContextSizeOr(config.Llm.ContextSize).Should().Be(131_072);
        config.Llm.ContextSize.Should().Be(131_072);
    }

    [Fact]
    public void CompactorProvider_FollowsSessionEffectiveContext()
    {
        var session = new SessionState();
        for (var i = 0; i < 10; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"question {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"answer {i}" });
        }
        var compactor = new OpenMono.Session.Compactor(null!, () => session.ContextSizeOr(196_608));

        compactor.NeedsCompaction(session, lastPromptTokens: 100_000).Should().BeFalse();

        session.EffectiveContext = new EffectiveContext(65_536, ContextSizeSource.Server, "http://x", null, null, null, DateTime.UtcNow);
        compactor.NeedsCompaction(session, lastPromptTokens: 100_000).Should().BeTrue();
    }

    [Fact]
    public void SourceName_IsLowerCase()
    {
        ContextResolver.SourceName(ContextSizeSource.Server).Should().Be("server");
        ContextResolver.SourceName(ContextSizeSource.Configured).Should().Be("configured");
        ContextResolver.SourceName(ContextSizeSource.Unknown).Should().Be("unknown");
    }
}
