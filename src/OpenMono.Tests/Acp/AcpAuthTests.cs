using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.HostBridge;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Acp;

/// <summary>
/// The ACP HTTP API used to accept any caller. These cover the bearer, Host,
/// Origin, and JSON content-type checks, including a text/plain POST (a CORS
/// simple request) and a DNS-rebind Host.
/// </summary>
public sealed class AcpAuthTests : IAsyncLifetime
{
    private const string Token = "acp-test-token-0123456789abcdef";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "openmono-acp-auth-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private string? _origWorkspace;
    private WebApplication _app = null!;
    private int _port;
    private string _base = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _port = FreePort();
        _base = $"http://127.0.0.1:{_port}";
        _origWorkspace = Environment.GetEnvironmentVariable("HOST_WORKSPACE_PATH");
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _tempDir);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", "agt_auth_test");

        var cfg = new AppConfig { DataDirectory = _tempDir };
        var settings = new AcpServerSettings
        {
            Port = _port,
            AuthToken = Token,
            SessionsDirectory = Path.Combine(_tempDir, "acp-sessions"),
            BindAllInterfaces = true,
        };
        var services = new ServiceCollection();
        services.AddSingleton(cfg);
        services.AddSingleton(settings);
        services.AddSingleton<ILlmClient>(new OpenAiCompatClient(cfg.Llm));
        services.AddSingleton(new ToolRegistry());
        var renderer = new TerminalRenderer();
        services.AddSingleton<IOutputSink>(renderer);
        services.AddSingleton<IInputReader>(renderer);
        services.AddSingleton<ILiveFeedback>(renderer);
        services.AddSingleton(new BackendRegistry());
        services.AddSingleton(new LlmClientPool());
        services.AddSingleton(sp => new AcpSessionStore(
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<AcpServerSettings>(),
            startReaper: false));
        services.AddSingleton(new AcpLockFileWriter(settings, _tempDir));
        services.AddSingleton(sp => new ConversationLoopFactory(
            sp.GetRequiredService<ToolRegistry>(),
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<IOutputSink>(),
            sp.GetRequiredService<IInputReader>(),
            sp.GetRequiredService<ILiveFeedback>()));
        services.AddSingleton<AcpTurnRunnerFactory>();

        _app = AcpServer.Build(settings, services);
        await _app.StartAsync(_cts.Token);
    }

    public async Task DisposeAsync()
    {
        await _cts.CancelAsync();
        try { await _app.StopAsync(); } catch { }
        await _app.DisposeAsync();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _origWorkspace);
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task TextPlainPost_WithoutToken_IsRejected()
    {
        using var res = await Send(HttpMethod.Post, "/api/v1/backends", token: null,
            content: JsonBody("text/plain"));
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await res.Content.ReadAsStringAsync()).Should().NotContain(Token);
    }

    [Fact]
    public async Task TextPlainPost_WithToken_IsRejected()
    {
        using var res = await Send(HttpMethod.Post, "/api/v1/backends", Token,
            content: JsonBody("text/plain"));
        res.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task ForeignOrigin_IsRejected()
    {
        using var res = await Send(HttpMethod.Get, "/api/v1/discovery", Token,
            origin: "https://evil.example");
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await res.Content.ReadAsStringAsync()).Should().Contain("forbidden_origin");
    }

    [Fact]
    public async Task RebindHost_IsRejected()
    {
        using var res = await Send(HttpMethod.Get, "/api/v1/discovery", Token,
            host: "attacker-rebind.example");
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await res.Content.ReadAsStringAsync()).Should().Contain("forbidden_host");
    }

    [Fact]
    public async Task OptionsPreflight_DoesNotGrantCors()
    {
        using var res = await Send(HttpMethod.Options, "/api/v1/backends", token: null,
            origin: "https://evil.example");
        res.Headers.TryGetValues("Access-Control-Allow-Origin", out _).Should().BeFalse();
        res.Content.Headers.TryGetValues("Access-Control-Allow-Origin", out _).Should().BeFalse();
        ((int)res.StatusCode).Should().NotBe(204);
        res.StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ValidToken_Json_Loopback_Works_AndKeyStaysOutOfBackendsFile()
    {
        using var res = await Send(HttpMethod.Post, "/api/v1/backends", Token,
            content: new StringContent(
                """{"name":"remote","endpoint":"https://example.invalid/v1","api_key":"sk-live-secret"}""",
                Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        using var client = new AcpClient(Token);
        var discovery = await client.GetDiscoveryAsync(_base, CancellationToken.None);
        discovery.GetProperty("agent_id").GetString().Should().Be("agt_auth_test");

        var backends = Path.Combine(_tempDir, "backends.json");
        File.Exists(backends).Should().BeTrue();
        File.ReadAllText(backends).Should().NotContain("sk-live-secret");
    }

    [Fact]
    public async Task BindAll_StillRequiresToken()
    {
        using var missing = await Send(HttpMethod.Get, "/api/v1/discovery", token: null);
        missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var ok = await Send(HttpMethod.Get, "/api/v1/discovery", Token);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AcpClient_WithoutToken_IsRejected()
    {
        using var client = new AcpClient();
        var act = async () => await client.GetDiscoveryAsync(_base, CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public void InstallToken_IsOwnerOnly_AndStable()
    {
        var saved = Environment.GetEnvironmentVariable(AcpInstallToken.EnvVar);
        Environment.SetEnvironmentVariable(AcpInstallToken.EnvVar, null);
        try
        {
            var dir = Path.Combine(_tempDir, "data");
            var first = AcpInstallToken.Ensure(dir);
            var second = AcpInstallToken.Ensure(dir);
            second.Should().Be(first);
            var path = Path.Combine(dir, AcpInstallToken.FileName);
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                mode.HasFlag(UnixFileMode.GroupRead).Should().BeFalse();
                mode.HasFlag(UnixFileMode.OtherRead).Should().BeFalse();
                mode.HasFlag(UnixFileMode.UserRead).Should().BeTrue();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AcpInstallToken.EnvVar, saved);
        }
    }

    private async Task<HttpResponseMessage> Send(
        HttpMethod method, string path, string? token,
        string? host = null, string? origin = null, HttpContent? content = null)
    {
        using var http = new HttpClient();
        var req = new HttpRequestMessage(method, _base + path) { Content = content };
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (host is not null)
            req.Headers.Host = host;
        if (origin is not null)
            req.Headers.TryAddWithoutValidation("Origin", origin);
        return await http.SendAsync(req);
    }

    private static StringContent JsonBody(string mediaType) =>
        new("""{"name":"x","endpoint":"http://127.0.0.1:9"}""", Encoding.UTF8, mediaType);

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
