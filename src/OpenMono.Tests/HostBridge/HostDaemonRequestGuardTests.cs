using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using OpenMono.HostBridge;
using OpenMono.Session;

namespace OpenMono.Tests.HostBridge;

/// <summary>
/// Host daemon request checks: browser Origins and cross-site fetches are refused, every POST
/// must be application/json (so a page cannot send a simple cross-site text/plain or form post),
/// and secret / token comparisons are constant-time. Unit cases plus the real daemon.
/// </summary>
public class HostDaemonRequestGuardTests
{
    private const string Secret = "guard-test-pair-secret-5c2a";

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("http://localhost:3000", true)]
    [InlineData("http://127.0.0.1:7476", true)]
    [InlineData("http://[::1]:8080", true)]
    [InlineData("https://evil.example", false)]
    [InlineData("http://evil.example:7476", false)]      // DNS-rebinding page: its own name
    [InlineData("http://127.0.0.1.evil.example", false)]
    [InlineData("null", false)]
    [InlineData("vscode-webview://abc", false)]
    [InlineData("file://", false)]
    public void Origin(string? origin, bool allowed)
        => HostDaemonRequestGuard.IsAllowedOrigin(origin).Should().Be(allowed);

    [Theory]
    [InlineData("POST", "application/json", null)]
    [InlineData("POST", "application/json; charset=utf-8", null)]
    [InlineData("POST", "text/plain", 415)]
    [InlineData("POST", "text/plain;charset=UTF-8", 415)]
    [InlineData("POST", "application/x-www-form-urlencoded", 415)]
    [InlineData("POST", "multipart/form-data; boundary=x", 415)]
    [InlineData("POST", null, 415)]
    [InlineData("GET", null, null)]
    public void ContentType(string method, string? contentType, int? status)
        => (HostDaemonRequestGuard.Evaluate(method, null, null, contentType)?.Status).Should().Be(status);

    [Theory]
    [InlineData("127.0.0.1:7476", 7476, true)]
    [InlineData("localhost:7476", 7476, true)]
    [InlineData("[::1]:7476", 7476, true)]
    [InlineData("172.17.0.1:7476", 7476, true)]
    [InlineData("evil.example:7476", 7476, false)]
    [InlineData("127.0.0.1.evil.example:7476", 7476, false)]
    [InlineData("127.0.0.1:1", 7476, false)]
    [InlineData("127.0.0.1", 7476, false)]
    [InlineData(null, 7476, false)]
    public void Host_AllowsLoopbackAndBoundAddressesOnly(string? host, int port, bool allowed)
    {
        IReadOnlyCollection<string> bound = ["127.0.0.1", "172.17.0.1"];
        HostDaemonRequestGuard.IsAllowedHost(host, port, bound).Should().Be(allowed);
    }

    [Fact]
    public void Evaluate_RefusesAForeignHostBeforeOtherChecks()
    {
        HostDaemonRequestGuard.Evaluate("GET", null, null, null, "evil.example:7476", 7476, ["127.0.0.1"])!
            .Value.Status.Should().Be(403);
        HostDaemonRequestGuard.Evaluate("GET", null, null, null, "127.0.0.1:7476", 7476, ["127.0.0.1"])
            .Should().BeNull();
    }

    [Fact]
    public void CrossSiteFetch_IsRefused_EvenWithoutAnOrigin()
    {
        HostDaemonRequestGuard.Evaluate("GET", null, "cross-site", null)!.Value.Status.Should().Be(403);
        HostDaemonRequestGuard.Evaluate("GET", null, "same-origin", null).Should().BeNull();
        HostDaemonRequestGuard.Evaluate("GET", null, "none", null).Should().BeNull();
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "abcd", false)]
    [InlineData("", "", false)]
    [InlineData(null, "abc", false)]
    [InlineData("abc", null, false)]
    public void SecretEquals(string? a, string? b, bool equal)
        => HostDaemonRequestGuard.SecretEquals(a, b).Should().Be(equal);

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static string TempWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "openmono-guard-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<(HttpStatusCode Status, string Body)> Send(int port, string path, string? body, string? contentType,
        string? origin = null, bool secret = true)
    {
        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}");
        if (secret) req.Headers.TryAddWithoutValidation("X-Pair-Secret", Secret);
        if (origin is not null) req.Headers.TryAddWithoutValidation("Origin", origin);
        if (body is not null)
        {
            req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            if (contentType is not null) req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        using var resp = await http.SendAsync(req);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RealDaemon_RefusesCrossSiteShapes_AndAcceptsTheLauncherAndAgentShapes()
    {
        await using var daemon = new HostDaemon(new BridgeConfig { PairSecret = Secret },
            new HostIdentity("", SudoPolicy.Ask, null), TempWorkDir(), FreePort());
        daemon.Start();
        var port = daemon.Port;

        // A page's simple cross-site posts.
        (await Send(port, "/pair", """{"session_id":"s","workdir":"/w"}""", "text/plain")).Status
            .Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await Send(port, "/admin/invite", "", "application/x-www-form-urlencoded")).Status
            .Should().Be(HttpStatusCode.UnsupportedMediaType);
        // A JSON post from a foreign Origin (a DNS-rebinding page posting same-origin).
        (await Send(port, "/admin/invite", "{}", "application/json", origin: "http://evil.example:" + port)).Status
            .Should().Be(HttpStatusCode.Forbidden);
        // Wrong secret is still refused.
        (await Send(port, "/admin/invite", "{}", "application/json", secret: false)).Status
            .Should().Be(HttpStatusCode.Forbidden);

        // The launcher's shape: POST, application/json, '{}' body, the secret header.
        var ok = await Send(port, "/admin/invite", "{}", "application/json");
        ok.Status.Should().Be(HttpStatusCode.OK);
        ok.Body.Should().Contain("invite");

        // The agent's client still pairs (JSON posts, no Origin, loopback Host).
        var gw = new HostGateway($"http://127.0.0.1:{port}", "guard-session", TempWorkDir(), pairSecret: Secret);
        (await gw.PairAsync()).Should().BeNull("the agent client's request shape is accepted");

        using var http = new HttpClient();
        using var okPing = await http.GetAsync($"http://127.0.0.1:{port}/ping");
        okPing.StatusCode.Should().Be(HttpStatusCode.OK);

        // A rebinding page sends its own name in Host. HttpListener often answers 404
        // when that name matches no prefix, before the handler runs; when the request
        // is delivered, the guard answers 403. Either way it is not a successful read.
        using var ping = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/ping");
        ping.Headers.Host = $"evil.example:{port}";
        using var resp = await http.SendAsync(ping);
        resp.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        resp.IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public void Launcher_PostsJson_ToEveryDaemonEndpoint()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "openmono"))) root = Path.GetDirectoryName(root);
        if (root is null) return; // not running from a checkout
        var lines = File.ReadAllLines(Path.Combine(root, "openmono"));
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("curl") || !lines[i].Contains("-X POST")) continue;
            var block = string.Join("\n", lines.Skip(i).Take(5));
            if (!block.Contains("HOST_DAEMON_PORT")) continue;
            block.Should().MatchRegex("(?i)content-type: application/json", $"launcher line {i + 1} posts to the daemon");
        }
    }
}
