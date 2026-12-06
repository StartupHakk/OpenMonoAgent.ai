using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using OpenMono.Acp;
using OpenMono.HostBridge;

namespace OpenMono.Tests.HostBridge;

/// <summary>
/// The host bridge (the ACP wrapper) reads the token of the agent it talks to from that
/// agent's per-port token directory — never the retired shared file — and follows a
/// restart's new token. Its container launch mounts only its own token directory.
/// </summary>
[Collection("AcpTokenEnv")]
public sealed class AcpClientTokenTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "openmono-acpclient-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string? _savedXdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _savedDir = Environment.GetEnvironmentVariable(AcpAuthToken.DirEnvVar);

    public AcpClientTokenTests()
    {
        Directory.CreateDirectory(_state);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _state);
        Environment.SetEnvironmentVariable(AcpAuthToken.DirEnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _savedXdg);
        Environment.SetEnvironmentVariable(AcpAuthToken.DirEnvVar, _savedDir);
        try { Directory.Delete(_state, recursive: true); } catch { }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>A loopback "agent" that answers 200 only to its current token.</summary>
    private sealed class FakeAgent : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Token { get; set; } = "";
        public string BaseUrl { get; }

        public FakeAgent(int port)
        {
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch { return; }
                    var ok = ctx.Request.Headers["Authorization"] == $"Bearer {Token}";
                    ctx.Response.StatusCode = ok ? 200 : 401;
                    var bytes = Encoding.UTF8.GetBytes(ok ? """{"host_workspace":"/w"}""" : """{"error":"unauthorized"}""");
                    ctx.Response.ContentType = "application/json";
                    try { await ctx.Response.OutputStream.WriteAsync(bytes); ctx.Response.Close(); } catch { }
                }
            });
        }

        public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
    }

    [Fact]
    public async Task Client_UsesThatPortsToken_AndFollowsARestart()
    {
        var port = FreePort();
        using var agent = new FakeAgent(port);
        AcpAuthToken.PrepareHostDirForPort(port);
        agent.Token = AcpAuthToken.CreateForRun(port).Value; // the agent's start

        using var acp = new AcpClient();
        var info = await acp.GetDiscoveryAsync(agent.BaseUrl, CancellationToken.None);
        info.GetProperty("host_workspace").GetString().Should().Be("/w");

        // Restart: a new token replaces the old one; the old one no longer works,
        // and the same client picks the new one up from the file.
        var oldToken = agent.Token;
        agent.Token = AcpAuthToken.CreateForRun(port).Value;
        using (var stale = new AcpClient(oldToken))
        {
            var act = () => stale.GetDiscoveryAsync(agent.BaseUrl, CancellationToken.None);
            await act.Should().ThrowAsync<HttpRequestException>();
        }
        (await acp.GetDiscoveryAsync(agent.BaseUrl, CancellationToken.None))
            .GetProperty("host_workspace").GetString().Should().Be("/w");
    }

    [Fact]
    public async Task OtherContainersToken_IsRejected()
    {
        int portA = FreePort(), portB = FreePort();
        using var agentA = new FakeAgent(portA);
        using var agentB = new FakeAgent(portB);
        agentA.Token = AcpAuthToken.CreateForRun(portA).Value;
        agentB.Token = AcpAuthToken.CreateForRun(portB).Value;

        using var withA = new AcpClient(agentA.Token);
        var act = () => withA.GetDiscoveryAsync(agentB.BaseUrl, CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();
        (await withA.GetDiscoveryAsync(agentA.BaseUrl, CancellationToken.None)).ValueKind
            .Should().Be(System.Text.Json.JsonValueKind.Object);
    }

    [Fact]
    public void ContainerLaunch_MountsOnlyItsOwnTokenDir_AndPassesNoToken()
    {
        var args = AgentContainer.BuildAcpTokenMountArgs(47555);
        var dir = AcpAuthToken.HostDirForPort(47555);

        args.Should().Contain($"-v \"{dir}:{AcpAuthToken.ContainerMountPath}\"");
        args.Should().Contain($"-e {AcpAuthToken.DirEnvVar}={AcpAuthToken.ContainerMountPath}");
        args.Should().NotContain(AcpAuthToken.LegacyEnvVar + "=");
        args.Should().NotContain(".openmono");
        Directory.Exists(dir).Should().BeTrue("the mount source is created owner-only before docker sees it");
    }
}
