using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Panel;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Panel;

[Collection("AcpHttp")]
public sealed class PanelHttpTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "openmono-panel-http-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationTokenSource _cts = new();
    private readonly ToggleEnv _env = new();
    private readonly RecordingFactory _factory = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private PanelRuntime _runtime = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _port = GetFreePort();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", _dir);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", "agt_panel_test");

        var cfg = new AppConfig { DataDirectory = _dir };
        cfg.Llm.Model = "test-model";
        cfg.Llm.Endpoint = "http://127.0.0.1:7474";
        var settings = new AcpServerSettings
        {
            Port = _port,
            SessionTtlHours = 1,
            SessionsDirectory = Path.Combine(_dir, "acp-sessions"),
            ServePanel = true,
            PanelWebRoot = FindWebRoot(),
        };

        var services = new ServiceCollection();
        services.AddSingleton(cfg);
        services.AddSingleton(settings);
        services.AddSingleton<ILlmClient>(new SilentLlm());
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

        _env.HomeDirectory = _dir;
        _runtime = new PanelRuntime();
        services.AddSingleton<IPanelEnvironment>(_env);
        services.AddSingleton(new PanelStateStore(_dir));
        services.AddSingleton(_runtime);
        services.AddSingleton(new PanelHealthService(new ModelsHandler()));
        services.AddSingleton(new PanelCommandRunner(_env, _factory, () => "/opt/openmono/openmono"));

        _app = AcpServer.Build(settings, services);
        await _app.StartAsync(_cts.Token);
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}"), Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _cts.CancelAsync();
        try { await _app.StopAsync(); } catch { }
        await _app.DisposeAsync();
        Environment.SetEnvironmentVariable("HOST_WORKSPACE_PATH", null);
        Environment.SetEnvironmentVariable("ACP_AGENT_ID", null);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Bootstrap_and_index_are_served()
    {
        var page = await _client.GetAsync("/");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain("OpenMono Control Panel");

        var setup = await _client.GetAsync("/setup");
        (await setup.Content.ReadAsStringAsync()).Should().Contain("OpenMono Control Panel");

        var missing = await _client.GetAsync("/assets/missing.js");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var boot = await _client.GetAsync("/api/v1/panel/bootstrap");
        boot.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await boot.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("role").GetString().Should().Be("unknown");
        doc.RootElement.GetProperty("port").GetInt32().Should().Be(_port);
        doc.RootElement.GetProperty("bind").GetString().Should().Be("loopback");
        doc.RootElement.GetProperty("cli_present").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("wizard_complete").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("version").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Health_uses_the_model_probe_and_leaves_gpu_null()
    {
        var res = await _client.GetAsync("/api/v1/panel/health");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("agent").GetProperty("state").GetString().Should().Be("up");
        doc.RootElement.GetProperty("model").GetProperty("state").GetString().Should().Be("up");
        doc.RootElement.GetProperty("model").GetProperty("model_id").GetString().Should().Be("qwen");
        doc.RootElement.GetProperty("gpu").ValueKind.Should().Be(JsonValueKind.Null);
        doc.RootElement.GetProperty("inference_process").GetProperty("state").GetString().Should().Be("absent");
    }

    [Fact]
    public async Task Model_put_writes_the_key_and_get_omits_it()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), """{"custom":"keep","llm":{"endpoint":"http://127.0.0.1:7474","model":"old"}}""");
        var put = await _client.PutAsync("/api/v1/panel/model", Json(new
        {
            source = "remote",
            endpoint = "https://models.example/v1",
            model = "qwen",
            api_key = "super-secret-key",
        }));
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await put.Content.ReadAsStringAsync();
        body.Should().NotContain("super-secret-key");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("api_key_set").GetBoolean().Should().BeTrue();

        var get = await _client.GetStringAsync("/api/v1/panel/model");
        get.Should().NotContain("super-secret-key");
        File.ReadAllText(Path.Combine(_dir, "settings.json")).Should().Contain("super-secret-key").And.Contain("keep");
    }

    [Fact]
    public async Task Project_home_needs_confirm_and_agent_start_waits_for_the_wizard()
    {
        var start = await _client.PostAsync("/api/v1/panel/agent/start", Json(new { }));
        start.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await start.Content.ReadAsStringAsync()).Should().Contain("wizard_incomplete");

        var broad = await _client.PutAsync("/api/v1/panel/project", Json(new { path = _dir, mode = "folder" }));
        broad.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await broad.Content.ReadAsStringAsync()).Should().Contain("broad_folder");

        var project = Path.Combine(_dir, "proj");
        Directory.CreateDirectory(project);
        var saved = await _client.PutAsync("/api/v1/panel/project", Json(new { path = project, mode = "folder" }));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        var early = await _client.PutAsync("/api/v1/panel/bootstrap", Json(new { wizard_complete = true }));
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var test = await _client.PostAsync("/api/v1/panel/model/test", Json(new { }));
        test.StatusCode.Should().Be(HttpStatusCode.OK);
        (await test.Content.ReadAsStringAsync()).Should().Contain("\"ok\":true");

        var done = await _client.PutAsync("/api/v1/panel/bootstrap", Json(new { role = "agent", wizard_complete = true }));
        done.StatusCode.Should().Be(HttpStatusCode.OK);
        var started = await _client.PostAsync("/api/v1/panel/agent/start", Json(new { }));
        started.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Stop_rejects_a_new_turn_and_still_accepts_abort()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/sessions", new { });
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var sid = doc.RootElement.GetProperty("session_id").GetString();

        var stop = await _client.PostAsync("/api/v1/panel/agent/stop", Json(new { }));
        stop.StatusCode.Should().Be(HttpStatusCode.OK);
        _runtime.Accepting.Should().BeFalse();

        var turn = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { message = "hi" });
        turn.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await turn.Content.ReadAsStringAsync()).Should().Contain("agent_stopped");

        var abort = await _client.PostAsJsonAsync($"/api/v1/sessions/{sid}/turn", new { abort = true });
        abort.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Jobs_ignore_extra_arguments_and_stream_a_redacted_log()
    {
        _factory.Child = new ScriptedChild("\u001b[32mready\u001b[0m api_key=sekret\n", "");
        var res = await _client.PostAsync("/api/v1/panel/jobs", Json(new { command = "upgrade-check", args = new[] { "--evil" } }));
        res.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("job_id").GetString();
        _factory.Last!.ArgumentList.Should().Equal("upgrade", "--check");

        var log = await _client.GetAsync($"/api/v1/panel/jobs/{id}/logs?after=0");
        log.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await log.Content.ReadAsStringAsync();
        text.Should().Contain("event: log");
        text.Should().Contain("ready api_key=[redacted]");
        text.Should().NotContain("sekret");
        text.Should().Contain("event: job");
    }

    [Fact]
    public async Task Phase_two_routes_are_not_ready_and_windows_commands_are_rejected()
    {
        var pairing = await _client.PostAsync("/api/v1/panel/pairing/codes", Json(new { }));
        pairing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await pairing.Content.ReadAsStringAsync()).Should().Contain("not_ready");

        var files = await _client.GetAsync("/api/v1/panel/files");
        files.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var bad = await _client.GetAsync("/api/v1/panel/logs?source=nope");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _env.IsWindows = true;
        try
        {
            var role = await _client.PutAsync("/api/v1/panel/bootstrap", Json(new { role = "inference" }));
            role.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await role.Content.ReadAsStringAsync()).Should().Contain("not_on_windows");

            var logs = await _client.GetAsync("/api/v1/panel/logs?source=inference");
            logs.StatusCode.Should().Be(HttpStatusCode.NotImplemented);

            var job = await _client.PostAsync("/api/v1/panel/jobs", Json(new { command = "start-inference" }));
            job.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        }
        finally
        {
            _env.IsWindows = false;
        }
    }

    private static StringContent Json(object body)
        => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindWebRoot()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            var candidate = Path.Combine(dir, "src", "cc", "OpenMono.Panel", "wwwroot");
            if (File.Exists(Path.Combine(candidate, "index.html")))
                return candidate;
            dir = Path.GetDirectoryName(dir) ?? "";
        }
        throw new InvalidOperationException("panel wwwroot was not found from " + AppContext.BaseDirectory);
    }

    private sealed class ToggleEnv : IPanelEnvironment
    {
        public bool IsWindows { get; set; }
        public bool DockerAvailable => false;
        public string HomeDirectory { get; set; } = "/tmp";
    }

    private sealed class ModelsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = """{"data":[{"id":"qwen"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class SilentLlm : ILlmClient
    {
        public void Dispose() { }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class RecordingFactory : IPanelProcessFactory
    {
        public ProcessStartInfo? Last { get; private set; }
        public ScriptedChild? Child { get; set; }

        public IPanelChild Start(ProcessStartInfo info)
        {
            Last = info;
            var child = Child ?? new ScriptedChild("", "");
            child.Complete(0);
            return child;
        }
    }

    private sealed class ScriptedChild : IPanelChild
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }

        public ScriptedChild(string stdout, string stderr)
        {
            StandardOutput = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stdout)));
            StandardError = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stderr)));
        }

        public void Complete(int code) => _exit.TrySetResult(code);
        public Task<int> WaitForExitAsync(CancellationToken ct) => _exit.Task.WaitAsync(ct);
        public void Kill() => _exit.TrySetResult(-1);
        public void Dispose() { }
    }
}
