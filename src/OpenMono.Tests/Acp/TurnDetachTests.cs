using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Acp;

[Collection("AcpHttp")]
public sealed class TurnDetachTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "openmono-detach-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private readonly PausingLlm _llm = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _port = GetFreePort();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _tempDir);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", "agt_detach_test");

        var cfg = new AppConfig { DataDirectory = _tempDir };
        cfg.Llm.Model = "test-model";
        var settings = new AcpServerSettings
        {
            Port = _port,
            SessionTtlHours = 1,
            SessionsDirectory = Path.Combine(_tempDir, "acp-sessions"),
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
        services.AddSingleton(sp => new AcpSessionStore(sp.GetRequiredService<AppConfig>(), sp.GetRequiredService<AcpServerSettings>(), startReaper: false));
        services.AddSingleton(sp => new AcpLockFileWriter(sp.GetRequiredService<AcpServerSettings>(), "/workspace"));
        services.AddSingleton(sp => new ConversationLoopFactory(
            sp.GetRequiredService<ILlmClient>(),
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<IOutputSink>(),
            sp.GetRequiredService<IInputReader>(),
            sp.GetRequiredService<ILiveFeedback>()));
        services.AddSingleton<AcpTurnRunnerFactory>();

        _app = AcpServer.Build(settings, services);
        await _app.StartAsync(_cts.Token);
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        _llm.Release();
        _client.Dispose();
        await _cts.CancelAsync();
        try { await _app.StopAsync(); } catch { }
        await _app.DisposeAsync();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", null);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", null);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Slash_help_without_detach_has_no_id_lines()
    {
        var sid = await CreateSessionAsync();
        var raw = await ReadCompletedTurnAsync(sid, new { message = "/help" }, detach: false);

        raw.Should().Contain("event: text_delta");
        raw.Should().Contain("event: done");
        raw.Should().NotContain("id:");
    }

    [Fact]
    public async Task Slash_help_with_detach_numbers_each_event()
    {
        var sid = await CreateSessionAsync();
        var raw = await ReadCompletedTurnAsync(sid, new { message = "/help" }, detach: true);

        raw.Should().Contain("id: 1\n");
        raw.Should().Contain("event: text_delta");
        raw.Should().Contain("event: done");
    }

    [Fact]
    public async Task Dropping_the_response_cancels_when_detach_is_absent()
    {
        var sid = await CreateSessionAsync();
        await StartTurnAndWaitUntilModelAsync(sid, detach: false);
        await CancelOpenPostAsync();

        await WaitUntilAsync(() => _llm.Cancelled, TimeSpan.FromSeconds(5));
        _llm.Cancelled.Should().BeTrue();
    }

    [Fact]
    public async Task Dropping_the_response_does_not_cancel_when_detach_is_set_and_events_follow()
    {
        var sid = await CreateSessionAsync();
        await StartTurnAndWaitUntilModelAsync(sid, detach: true);
        await CancelOpenPostAsync();
        await Task.Delay(300);
        _llm.Cancelled.Should().BeFalse();

        using var followCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var res = await _client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"/api/v1/sessions/{sid}/events?after=0"),
            HttpCompletionOption.ResponseHeadersRead,
            followCts.Token);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var stream = await res.Content.ReadAsStreamAsync(followCts.Token);

        var text = await ReadUntilAsync(stream, "hello", followCts.Token);
        text.Should().Contain("id:");
        var turn = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{sid}/turn");
        turn.GetProperty("busy").GetBoolean().Should().BeTrue();

        _llm.Release();
        if (!text.Contains("world", StringComparison.Ordinal))
            text += await ReadUntilAsync(stream, "world", followCts.Token);
        text.Should().Contain("world");
        followCts.Cancel();
    }

    [Fact]
    public async Task Abort_cancels_a_detached_turn()
    {
        var sid = await CreateSessionAsync();
        await StartTurnAndWaitUntilModelAsync(sid, detach: true);

        var abort = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { abort = true });
        abort.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await WaitUntilAsync(() => _llm.Cancelled, TimeSpan.FromSeconds(5));
        _llm.Cancelled.Should().BeTrue();
        await CancelOpenPostAsync();
    }

    [Fact]
    public async Task Events_routes_reject_unknown_session_and_bad_after()
    {
        var missing = await _client.GetAsync("/api/v1/sessions/sess_missing/events");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var sid = await CreateSessionAsync();
        var bad = await _client.GetAsync($"/api/v1/sessions/{sid}/events?after=nope");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await bad.Content.ReadAsStringAsync()).Should().Contain("invalid_after");

        var turn = await _client.GetAsync("/api/v1/sessions/sess_missing/turn");
        turn.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Events_after_below_the_ring_is_409()
    {
        var sid = await CreateSessionAsync();
        var session = _app.Services.GetRequiredService<AcpSessionStore>().TryGet(sid)!;
        for (var i = 0; i < TurnEventLog.Capacity + 1; i++)
            session.Events.Append("text_delta", "{\"content\":\"x\"}");

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/events?after=0");
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("error").GetString().Should().Be("events_expired");
        doc.RootElement.GetProperty("oldest_seq").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task Get_turn_reports_pending_pause()
    {
        var sid = await CreateSessionAsync();
        var session = _app.Services.GetRequiredService<AcpSessionStore>().TryGet(sid)!;
        session.RegisterPause("perm_abc", PendingResponseKind.Permission, "Bash");

        var res = await _client.GetAsync($"/api/v1/sessions/{sid}/turn");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("busy").GetBoolean().Should().BeFalse();
        var pending = doc.RootElement.GetProperty("pending").EnumerateArray().ToArray();
        pending.Should().ContainSingle();
        pending[0].GetProperty("id").GetString().Should().Be("perm_abc");
        pending[0].GetProperty("kind").GetString().Should().Be("permission");
    }

    [Fact]
    public async Task Last_event_id_is_used_when_after_is_absent()
    {
        var sid = await CreateSessionAsync();
        var raw = await ReadCompletedTurnAsync(sid, new { message = "/help" }, detach: true);
        var last = LastId(raw);

        var previous = AcpEndpoints.EventStreamHeartbeat;
        AcpEndpoints.EventStreamHeartbeat = TimeSpan.FromMilliseconds(200);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/sessions/{sid}/events");
            req.Headers.TryAddWithoutValidation("Last-Event-ID", last.ToString());
            using var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            var text = await ReadUntilAsync(stream, "ping", cts.Token);
            text.Should().Contain(": ping");
            text.Should().NotContain("event: text_delta");
            cts.Cancel();
        }
        finally
        {
            AcpEndpoints.EventStreamHeartbeat = previous;
        }
    }

    private HttpResponseMessage? _openPost;
    private CancellationTokenSource? _openPostCts;

    private async Task StartTurnAndWaitUntilModelAsync(string sid, bool detach)
    {
        await _llm.ArmAsync();
        _openPostCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sessions/{sid}/turn");
        if (detach)
            req.Headers.TryAddWithoutValidation("X-OpenMono-Detach", "1");
        req.Content = JsonContent.Create(new { message = "hi" });
        _openPost = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _openPostCts.Token);
        _ = DrainAsync(_openPost, _openPostCts.Token);
        await _llm.Started.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private async Task CancelOpenPostAsync()
    {
        if (_openPostCts is not null)
        {
            await _openPostCts.CancelAsync();
            _openPostCts.Dispose();
            _openPostCts = null;
        }
        _openPost?.Dispose();
        _openPost = null;
        await Task.Delay(50);
    }

    private static async Task DrainAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var buf = new byte[4096];
            while (await stream.ReadAsync(buf, ct) > 0) { }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private async Task<string> ReadCompletedTurnAsync(string sid, object body, bool detach)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sessions/{sid}/turn");
        if (detach)
            req.Headers.TryAddWithoutValidation("X-OpenMono-Detach", "1");
        req.Content = JsonContent.Create(body);
        using var res = await _client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync();
    }

    private async Task<string> CreateSessionAsync()
    {
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", new { });
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("session_id").GetString()!;
    }

    private static async Task<string> ReadUntilAsync(Stream stream, string needle, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1024];
        while (!sb.ToString().Contains(needle, StringComparison.Ordinal))
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n == 0) break;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return sb.ToString();
    }

    private static async Task WaitUntilAsync(Func<bool> ready, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!ready() && DateTime.UtcNow < deadline)
            await Task.Delay(50);
    }

    private static long LastId(string sse)
    {
        long last = 0;
        foreach (var line in sse.Split('\n'))
        {
            if (line.StartsWith("id: ", StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(4), out var id))
                last = id;
        }
        last.Should().BeGreaterThan(0);
        return last;
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class PausingLlm : ILlmClient
    {
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;

        public Task Started => _started.Task;
        public bool Cancelled { get; private set; }

        public void Release() => _release.TrySetResult();

        public async Task ArmAsync()
        {
            _release.TrySetResult();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Cancelled = false;
        }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref _inFlight);
            try
            {
                yield return new StreamChunk { TextDelta = "hello" };
                _started.TrySetResult();
                var gate = _release;
                var cancelled = false;
                try
                {
                    await gate.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }

                if (cancelled)
                {
                    Cancelled = true;
                    yield break;
                }

                yield return new StreamChunk { TextDelta = " world" };
                yield return new StreamChunk { IsComplete = true };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public void Dispose() => Release();
    }
}
