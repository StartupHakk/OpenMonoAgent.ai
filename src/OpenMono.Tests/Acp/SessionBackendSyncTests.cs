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
        state.Meta.ContextWindow = ctx;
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
        state.Meta.ContextWindow.Should().Be(65536);
    }

    [Fact]
    public async Task Sync_explicit_context_size_wins_and_clears_persisted_window()
    {
        var cfg = MakeConfig(contextSize: 131072, contextSizeExplicit: true);
        var state = MakeState(ctx: 65536);

        await SessionBackendSync.SyncAsync(
            state, cfg, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<ServerReasoningInfo?>(Props(65536)),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));

        state.Meta.ContextWindow.Should().BeNull();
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

        state.Meta.ContextWindow.Should().Be(65536);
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