using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using OpenMono.HostBridge;

namespace OpenMono.Tests.HostBridge;

/// <summary>
/// The host-bridge CLI (--task / --acp) must turn host mode on through the ACP host
/// toggle, and report failure plainly when the agent does not enable it.
/// </summary>
public sealed class HostModeEnablerTests
{
    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static (HttpListener Listener, string BaseUrl, Task<(string Path, string Body, string? Auth)> Seen)
        Serve(int status, string body, int delayMs = 0)
    {
        var port = FreePort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var seen = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using var reader = new StreamReader(ctx.Request.InputStream);
            var reqBody = await reader.ReadToEndAsync();
            var auth = ctx.Request.Headers["Authorization"];
            if (delayMs > 0) await Task.Delay(delayMs);
            try
            {
                ctx.Response.StatusCode = status;
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
            catch { }
            return (ctx.Request.Url!.AbsolutePath, reqBody, auth);
        });
        return (listener, $"http://127.0.0.1:{port}", seen);
    }

    [Fact]
    public async Task Enables_host_through_the_acp_toggle_with_the_bearer_token()
    {
        var (listener, url, seen) = Serve(200, """{"ok":true,"host_enabled":true,"queued":false,"run_as":"op","sudo":"ask"}""");
        using var _ = listener;
        using var acp = new AcpClient("test-token");

        var (enabled, error) = await HostModeEnabler.EnableAsync(acp, url, "sess_abc", 10, CancellationToken.None);

        enabled.Should().BeTrue();
        error.Should().BeEmpty();
        var (path, body, auth) = await seen;
        path.Should().Be("/api/v1/sessions/sess_abc/host");
        body.Should().Contain("\"action\"").And.Contain("\"on\"");
        auth.Should().Be("Bearer test-token");
    }

    [Fact]
    public async Task Pairing_failure_is_reported_not_hidden()
    {
        var (listener, url, _) = Serve(200, """{"ok":false,"host_enabled":false,"error":"host daemon not reachable"}""");
        using var __ = listener;
        using var acp = new AcpClient("t");

        var (enabled, error) = await HostModeEnabler.EnableAsync(acp, url, "sess_abc", 10, CancellationToken.None);

        enabled.Should().BeFalse();
        error.Should().Contain("host daemon not reachable");
    }

    [Fact]
    public async Task Unauthorized_is_a_failure()
    {
        var (listener, url, _) = Serve(401, "");
        using var __ = listener;
        using var acp = new AcpClient("wrong");

        var (enabled, error) = await HostModeEnabler.EnableAsync(acp, url, "sess_abc", 10, CancellationToken.None);

        enabled.Should().BeFalse();
        error.Should().Contain("401");
    }

    [Fact]
    public async Task Waiting_past_the_timeout_fails_with_an_approval_hint()
    {
        var (listener, url, _) = Serve(200, """{"ok":true,"host_enabled":true}""", delayMs: 3000);
        using var __ = listener;
        using var acp = new AcpClient("t");

        var (enabled, error) = await HostModeEnabler.EnableAsync(acp, url, "sess_abc", 1, CancellationToken.None);

        enabled.Should().BeFalse();
        error.Should().Contain("not approved");
    }

    [Fact]
    public void Preamble_in_host_tool_mode_points_at_the_HostExec_tool()
    {
        var preamble = OperatorPreamble.Build("/w", "operator", "/home/operator/.openmono/logs", SudoPolicy.Deny, hostTool: true);
        preamble.Should().Contain("HostExec tool");
        preamble.Should().NotContain("call AskUser with a question");

        var legacy = OperatorPreamble.Build("/w", "operator", "/home/operator/.openmono/logs", SudoPolicy.Deny);
        legacy.Should().Contain("call AskUser with a question");
    }
}
