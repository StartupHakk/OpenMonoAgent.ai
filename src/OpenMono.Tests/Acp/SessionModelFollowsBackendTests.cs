using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Acp;

/// <summary>
/// A session's model name must belong to the backend serving it: a backend switch without
/// an explicit model, and a session created on a backend that cannot be probed (e.g. it
/// rejects the key), must not keep reporting the previous / process-default model.
/// </summary>
public sealed class SessionModelFollowsBackendTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-smfb-{Guid.NewGuid():N}");
    public SessionModelFollowsBackendTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task Backend_switch_without_model_clears_the_previous_model()
    {
        var session = new SessionState { Model = "relay-model", ActiveBackend = "relay" };
        var kinds = new List<StateChangeKind>();
        var settings = SessionSettings.Attach(session, "tui", persist: _ => Task.CompletedTask, onChanged: e => kinds.Add(e.Kind));

        await settings.ApplyBackendModelAsync("local", null);

        session.ActiveBackend.Should().Be("local");
        session.Model.Should().BeNull();
        kinds.Should().Contain(StateChangeKind.Model);
    }

    [Fact]
    public async Task Same_backend_without_model_keeps_the_model()
    {
        var session = new SessionState { Model = "m1", ActiveBackend = "local" };
        var settings = SessionSettings.Attach(session, "tui", persist: _ => Task.CompletedTask);

        (await settings.ApplyBackendModelAsync("local", null)).Should().BeNull();
        session.Model.Should().Be("m1");
    }

    [Theory]
    [InlineData(new[] { "a", "wanted" }, "wanted", "wanted")]
    [InlineData(new[] { "served-1", "served-2" }, "not-served", "served-1")]
    [InlineData(new string[0], "configured", "configured")]
    [InlineData(new string[0], null, null)]
    public async Task PickServedModel_prefers_served_default_then_first_then_configured(
        string[] served, string? configured, string? expected)
    {
        var picked = await SessionBackendSync.PickServedModelAsync(
            "http://x.test", "k", configured, CancellationToken.None,
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>(served));
        picked.Should().Be(expected);
    }

    [Fact]
    public async Task PickServedModel_probe_failure_falls_back_to_configured()
    {
        var picked = await SessionBackendSync.PickServedModelAsync(
            "http://x.test", "bad-key", "configured", CancellationToken.None,
            probeModels: (_, _, _) => throw new HttpRequestException("401"));
        picked.Should().Be("configured");
    }

    [Fact]
    public void New_session_on_named_backend_starts_from_that_backends_model()
    {
        var cfg = new AppConfig { DataDirectory = _dir };
        cfg.Llm.Model = "process-default-model";
        var reg = new BackendRegistry();
        reg.Add(new BackendDefinition { Name = "default", Endpoint = "http://d.test" });
        reg.Add(new BackendDefinition { Name = "local", Endpoint = "http://l.test", DefaultModel = "local-model" });
        reg.Add(new BackendDefinition { Name = "bare", Endpoint = "http://b.test" });
        using var store = new AcpSessionStore(cfg, new AcpServerSettings { SessionTtlHours = 1 }, startReaper: false, backends: reg);

        store.Create(null, cfg, backendName: "local").State.Model.Should().Be("local-model");
        store.Create(null, cfg, backendName: "bare").State.Model.Should().BeNull("the process default model belongs to another endpoint");
        store.Create(null, cfg, backendName: null).State.Model.Should().Be("process-default-model");
        store.Create("explicit", cfg, backendName: "local").State.Model.Should().Be("explicit");
    }
}
