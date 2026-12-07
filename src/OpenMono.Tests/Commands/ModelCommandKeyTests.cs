using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Commands;

/// <summary>
/// Probing a keyed NON-default backend must send that backend's key — the default
/// backend's (config) key never travels to a remote server. The local stub below
/// records every Authorization header it receives.
/// </summary>
public sealed class ModelCommandKeyTests : IDisposable
{
    private readonly HttpListener _listener;
    private readonly int _port;
    private readonly List<string?> _bearers = [];
    private readonly object _gate = new();

    public ModelCommandKeyTests()
    {
        var probe = new TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        _port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                lock (_gate) _bearers.Add(ctx.Request.Headers["Authorization"]);
                var body = ctx.Request.Url!.AbsolutePath == "/props" ? "{\"n_ctx\":100000,\"total_slots\":1}" : "{\"data\":[]}";
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
    }

    [Fact]
    public async Task SwitchOnKeyedNonDefaultBackend_ProbesWithBackendKeyOnly()
    {
        var cfg = new AppConfig();
        cfg.Llm.Endpoint = "http://127.0.0.1:1"; // the default backend is never contacted
        cfg.Llm.ApiKey = "config-key";
        cfg.Llm.Model = "start-model";

        var registry = new BackendRegistry();
        registry.Add(new BackendDefinition
        {
            Name = "keyhub",
            Endpoint = $"http://127.0.0.1:{_port}",
            DefaultModel = "start-model",
            IsLocal = false,
        });
        registry.SetKey("keyhub", "backend-key");

        var session = new SessionState { Id = "s1", ActiveBackend = "keyhub", Model = "start-model" };
        var ctx = new CommandContext
        {
            Session = session,
            ToolRegistry = new ToolRegistry(),
            CommandRegistry = new CommandRegistry(),
            Config = cfg,
            Renderer = new TerminalRenderer(),
            WorkingDirectory = "/tmp",
            Llm = new NoopLlm(),
            BackendRegistry = registry,
        };

        await new ModelCommand().ExecuteAsync(["other-model"], ctx, CancellationToken.None);

        lock (_gate)
        {
            _bearers.Should().NotBeEmpty("the capability + context probes must reach the backend");
            _bearers.Should().AllSatisfy(b => b.Should().Be("Bearer backend-key"));
        }
        _bearers.Should().NotContain(b => b == "Bearer config-key",
            "the default backend's key must never be sent to a keyed remote backend");
    }

    private sealed class NoopLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            CancellationToken ct)
            => throw new NotImplementedException();
        public void Dispose() { }
    }
}
