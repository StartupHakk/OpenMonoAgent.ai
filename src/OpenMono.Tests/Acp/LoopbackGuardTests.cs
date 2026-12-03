using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Acp;

[Collection("AcpHttp")]
public sealed class LoopbackGuardTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "openmono-guard-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _port = GetFreePort();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _tempDir);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", "agt_guard_test");

        var cfg = new AppConfig { DataDirectory = _tempDir, Llm = { Model = "test-model" } };
        var settings = new AcpServerSettings
        {
            Port = _port,
            SessionTtlHours = 1,
            SessionsDirectory = Path.Combine(_tempDir, "acp-sessions"),
        };

        var services = new ServiceCollection();
        services.AddSingleton(cfg);
        services.AddSingleton(settings);
        services.AddSingleton<ILlmClient>(new ImmediateLlm());
        services.AddSingleton(new ToolRegistry());
        var renderer = new TerminalRenderer();
        services.AddSingleton<IOutputSink>(renderer);
        services.AddSingleton<IInputReader>(renderer);
        services.AddSingleton<ILiveFeedback>(renderer);
        services.AddSingleton(sp => new AcpSessionStore(
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<AcpServerSettings>(),
            startReaper: false));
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
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _cts.CancelAsync();
        try { await _app.StopAsync(); } catch { }
        await _app.DisposeAsync();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", null);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", null);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void HostAllowed_accepts_loopback_names_with_the_listening_port()
    {
        LoopbackGuardMiddleware.HostAllowed(new HostString("localhost", 7475), 7475).Should().BeTrue();
        LoopbackGuardMiddleware.HostAllowed(new HostString("127.0.0.1", 7475), 7475).Should().BeTrue();
        LoopbackGuardMiddleware.HostAllowed(HostString.FromUriComponent("[::1]:7475"), 7475).Should().BeTrue();
        LoopbackGuardMiddleware.HostAllowed(new HostString("evil.example", 7475), 7475).Should().BeFalse();
        LoopbackGuardMiddleware.HostAllowed(new HostString("localhost", 80), 7475).Should().BeFalse();
        LoopbackGuardMiddleware.HostAllowed(new HostString("localhost"), 7475).Should().BeFalse();
    }

    [Fact]
    public void OriginAllowed_accepts_only_the_panel_origin()
    {
        LoopbackGuardMiddleware.OriginAllowed("http://127.0.0.1:7475", 7475).Should().BeTrue();
        LoopbackGuardMiddleware.OriginAllowed("http://localhost:7475", 7475).Should().BeTrue();
        LoopbackGuardMiddleware.OriginAllowed("http://[::1]:7475", 7475).Should().BeTrue();
        LoopbackGuardMiddleware.OriginAllowed("https://localhost:7475", 7475).Should().BeTrue();
        LoopbackGuardMiddleware.OriginAllowed("http://evil.example:7475", 7475).Should().BeFalse();
        LoopbackGuardMiddleware.OriginAllowed("http://localhost:80", 7475).Should().BeFalse();
        LoopbackGuardMiddleware.OriginAllowed("file:///etc/passwd", 7475).Should().BeFalse();
    }

    [Fact]
    public async Task Bad_host_is_421_with_an_empty_body()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/discovery");
        req.Headers.Host = "evil.example";

        var res = await _client.SendAsync(req);

        res.StatusCode.Should().Be((HttpStatusCode)421);
        (await res.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Bad_origin_is_403()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/discovery");
        req.Headers.TryAddWithoutValidation("Origin", "http://evil.example");

        var res = await _client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await res.Content.ReadAsStringAsync()).Should().Contain("bad_origin");
    }

    [Fact]
    public async Task Browser_post_without_the_custom_header_is_403()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions");
        req.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{_port}");
        req.Content = JsonContent.Create(new { });

        var res = await _client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await res.Content.ReadAsStringAsync()).Should().Contain("missing_request_header");
    }

    [Fact]
    public async Task Browser_post_with_the_custom_header_creates_a_session()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sessions");
        req.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{_port}");
        req.Headers.TryAddWithoutValidation(LoopbackGuardMiddleware.RequestHeader, "1");
        req.Content = JsonContent.Create(new { });

        var res = await _client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("session_id").GetString().Should().StartWith("sess_");
    }

    [Fact]
    public async Task Post_without_origin_creates_a_session()
    {
        // Extension, curl, and the host bridge send no Origin. The peer address
        // is not checked, so the same request is allowed from the Docker bridge.
        var res = await _client.PostAsJsonAsync("/api/v1/sessions", new { });

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("session_id").GetString().Should().StartWith("sess_");
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class ImmediateLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<OpenMono.Session.Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new StreamChunk { IsComplete = true };
        }

        public void Dispose() { }
    }
}
