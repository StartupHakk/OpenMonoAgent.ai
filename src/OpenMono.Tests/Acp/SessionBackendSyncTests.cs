using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Utils;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class SessionBackendSyncTests
{
    private static AppConfig MakeConfig(int contextSize = 196608, bool contextSizeExplicit = false)
    {
        var cfg = new AppConfig { DataDirectory = Path.Combine(Path.GetTempPath(), "openmono-sync-tests-" + Guid.NewGuid().ToString("N")[..8]) };
        cfg.Llm.ContextSize = contextSize;
        cfg.Llm.ContextSizeExplicit = contextSizeExplicit;
        return cfg;
    }

    private static SessionState MakeState(string? model = null, int? ctx = null)
    {
        var state = new SessionState { Id = "sess_test123", Model = model };
        if (ctx is { } size)
            state.EffectiveContext = new EffectiveContext(size, ContextSizeSource.Server, "http://localhost:8080", model, null, null, DateTime.UtcNow);
        return state;
    }

    private static ServerReasoningInfo Props(int? contextWindow) => new() { ContextWindow = contextWindow };

    [Fact]
    public async Task Sync_adopts_server_context_window()
    {
        var cfg = MakeConfig(contextSize: 131072);
        var state = MakeState();

        var changed = await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(65536)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        changed.Should().BeTrue();
        state.EffectiveContext!.Size.Should().Be(65536);
        state.EffectiveContext.Source.Should().Be(ContextSizeSource.Server);
        state.Meta.WindowReconcilePending.Should().BeTrue("the loop compares the fresh window with the last one before the next request");
    }

    [Fact]
    public async Task Sync_same_window_again_is_not_a_change()
    {
        var cfg = MakeConfig(contextSize: 131072);
        cfg.Llm.Endpoint = "http://localhost:8080";
        var state = MakeState(ctx: 65536);

        var changed = await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(65536)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        changed.Should().BeFalse();
        state.Meta.WindowReconcilePending.Should().BeFalse();
    }

    [Fact]
    public async Task Sync_server_window_change_replaces_the_session_window()
    {
        var cfg = MakeConfig(contextSize: 131072);
        cfg.Llm.Endpoint = "http://localhost:8080";
        var state = MakeState(ctx: 131072);

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(32768)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        state.ContextSizeOr(999).Should().Be(32768);
        state.Meta.WindowReconcilePending.Should().BeTrue();
    }

    [Fact]
    public async Task Sync_explicit_context_size_caps_the_server_window()
    {
        var cfg = MakeConfig(contextSize: 32768, contextSizeExplicit: true);
        var state = MakeState();

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(65536)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        state.EffectiveContext!.Size.Should().Be(32768);
        state.EffectiveContext.Source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public async Task Sync_unreachable_backend_keeps_persisted_context_window()
    {
        var cfg = MakeConfig();
        var state = MakeState(ctx: 65536);

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(null),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        state.EffectiveContext!.Size.Should().Be(65536);
        state.Meta.WindowReconcilePending.Should().BeFalse();
    }

    [Fact]
    public async Task Sync_adopts_backend_model_when_session_model_not_advertised()
    {
        var cfg = MakeConfig();
        var state = MakeState(model: "Old-Model-Q4");

        var changed = await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(null),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["Live-Model-Q2"]));

        changed.Should().BeTrue();
        state.Model.Should().Be("Live-Model-Q2");
    }

    [Fact]
    public async Task Sync_rekeys_probed_capabilities_when_model_adopted()
    {
        var cfg = MakeConfig();
        cfg.Llm.Endpoint = "http://test-backend";
        var state = MakeState(model: "Old-Model-Q4");
        var probed = new ServerReasoningInfo { EffortLevels = ["low", "high"] };

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(probed),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["Live-Model-Q2"]));

        state.Model.Should().Be("Live-Model-Q2");
        cfg.Capabilities.Get("http://test-backend", "Live-Model-Q2").Should().Be(probed);
    }

    [Fact]
    public async Task Sync_adopted_model_moves_the_session_window_with_it()
    {
        var cfg = MakeConfig();
        cfg.Llm.Endpoint = "http://test-backend";
        var state = MakeState(model: "Old-Model-Q4");

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(65536)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["Live-Model-Q2"]));

        state.EffectiveContext!.Model.Should().Be("Live-Model-Q2");
        state.EffectiveContext.Endpoint.Should().Be("http://test-backend");
    }

    [Fact]
    public async Task Sync_keeps_model_when_advertised_case_insensitively()
    {
        var cfg = MakeConfig();
        var state = MakeState(model: "live-model-q2");

        var changed = await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(null),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["Live-Model-Q2"]));

        changed.Should().BeFalse();
        state.Model.Should().Be("live-model-q2");
    }

    [Fact]
    public async Task Sync_empty_model_list_leaves_model_unchanged()
    {
        var cfg = MakeConfig();
        var state = MakeState(model: "Old-Model-Q4");

        var changed = await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(null),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        changed.Should().BeFalse();
        state.Model.Should().Be("Old-Model-Q4");
    }
}