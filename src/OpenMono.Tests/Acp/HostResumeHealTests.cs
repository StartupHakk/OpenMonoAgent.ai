using System.Text.Json;
using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Tests.HostBridge;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class HostResumeHealTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppConfig _cfg;
    private readonly AcpServerSettings _settings;

    public HostResumeHealTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "openmono-host-heal-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        _cfg = new AppConfig { DataDirectory = _tempDir };
        _cfg.Llm.Model = "test-model";
        _settings = new AcpServerSettings { SessionTtlHours = 24, SessionsDirectory = Path.Combine(_tempDir, "acp-sessions") };
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private (AcpSessionStore store, AcpSession session) NewStoreAndSession()
    {
        var store = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = store.Create(model: "test-model", _cfg);
        return (store, session);
    }

    private static List<(string Kind, object? Payload)> AttachSink(AcpSession session)
    {
        var events = new List<(string, object?)>();
        session.CurrentEventSink = (kind, payload) =>
        {
            events.Add((kind, payload));
            return Task.CompletedTask;
        };
        return events;
    }

    private static bool? HostEnabledOf(object? payload)
    {
        var el = JsonSerializer.SerializeToElement(payload);
        if (!el.TryGetProperty("payload", out var inner)) return null;
        return inner.TryGetProperty("host_enabled", out var v) ? v.GetBoolean() : null;
    }

    private static string? InnerKind(object? payload)
    {
        var el = JsonSerializer.SerializeToElement(payload);
        return el.TryGetProperty("kind", out var v) ? v.GetString() : null;
    }

    [Fact]
    public async Task Host_on_and_pairing_succeeds_keeps_flag_on_and_broadcasts_host_event()
    {
        var (store, session) = NewStoreAndSession();
        using var daemon = new FakeHostDaemon("correct-horse");
        var gateway = new HostGateway(daemon.BaseUrl, session.Id, "/tmp", daemon.Secret);
        HostGatewayRegistry.Register(session.Id, gateway);
        try
        {
            session.State.Meta.HostEnabled = true;
            var events = AttachSink(session);

            var result = await AcpEndpoints.EnsureHostRestoredAsync(
                session, store, CancellationToken.None,
                pair: (_, _) => Task.FromResult<HostGateway?>(gateway),
                lockHeld: false);

            result.Should().BeTrue();
            session.State.Meta.HostEnabled.Should().BeTrue();
            events.Should().ContainSingle(e => e.Kind == "state_changed" && InnerKind(e.Payload) == "host");
            HostEnabledOf(events[0].Payload).Should().BeTrue();
        }
        finally
        {
            HostGatewayRegistry.Unregister(session.Id);
            gateway.Dispose();
        }
    }

    [Fact]
    public async Task Host_on_but_pairing_fails_turns_flag_off_and_broadcasts_host_event()
    {
        var (store, session) = NewStoreAndSession();
        session.State.Meta.HostEnabled = true;
        var events = AttachSink(session);
        int pairCalls = 0;

        var result = await AcpEndpoints.EnsureHostRestoredAsync(
            session, store, CancellationToken.None,
            pair: (_, _) => { pairCalls++; return Task.FromResult<HostGateway?>(null); },
            lockHeld: false);

        result.Should().BeFalse();
        session.State.Meta.HostEnabled.Should().BeFalse();
        pairCalls.Should().Be(1);
        events.Should().ContainSingle(e => e.Kind == "state_changed" && InnerKind(e.Payload) == "host");
        HostEnabledOf(events[0].Payload).Should().BeFalse();
    }

    [Fact]
    public async Task Host_off_never_pairs_and_never_broadcasts()
    {
        var (store, session) = NewStoreAndSession();
        session.State.Meta.HostEnabled = false;
        var events = AttachSink(session);
        int pairCalls = 0;

        var result = await AcpEndpoints.EnsureHostRestoredAsync(
            session, store, CancellationToken.None,
            pair: (_, _) => { pairCalls++; return Task.FromResult<HostGateway?>(null); },
            lockHeld: false);

        result.Should().BeFalse();
        pairCalls.Should().Be(0);
        events.Should().BeEmpty();
    }

    [Fact]
    public async Task Turn_lock_held_elsewhere_makes_heal_a_noop()
    {
        var (store, session) = NewStoreAndSession();
        session.State.Meta.HostEnabled = true;
        var events = AttachSink(session);
        int pairCalls = 0;
        session.TurnLock.Wait();
        try
        {
            var result = await AcpEndpoints.EnsureHostRestoredAsync(
                session, store, CancellationToken.None,
                pair: (_, _) => { pairCalls++; return Task.FromResult<HostGateway?>(null); },
                lockHeld: false);

            result.Should().BeFalse("no pairing exists in the registry, so the live value stays off");
            pairCalls.Should().Be(0);
            events.Should().BeEmpty();
        }
        finally
        {
            session.TurnLock.Release();
        }
    }

    [Fact]
    public async Task Second_call_after_a_failed_heal_does_not_pair_again()
    {
        var (store, session) = NewStoreAndSession();
        session.State.Meta.HostEnabled = true;
        AttachSink(session);
        int pairCalls = 0;

        await AcpEndpoints.EnsureHostRestoredAsync(
            session, store, CancellationToken.None,
            pair: (_, _) => { pairCalls++; return Task.FromResult<HostGateway?>(null); },
            lockHeld: false);

        // Re-arm the flag as if a client turned it back on; the heal must not re-pair.
        session.State.Meta.HostEnabled = true;

        await AcpEndpoints.EnsureHostRestoredAsync(
            session, store, CancellationToken.None,
            pair: (_, _) => { pairCalls++; return Task.FromResult<HostGateway?>(null); },
            lockHeld: false);

        pairCalls.Should().Be(1);
    }
}