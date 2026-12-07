using FluentAssertions;
using Microsoft.AspNetCore.Http;
using OpenMono.Acp;

namespace OpenMono.Tests.Acp;

public sealed class AcpRequestGuardTests : IDisposable
{
    private const int Port = 7475;
    private static readonly IReadOnlySet<int> Ports = new HashSet<int> { Port };
    private readonly string _dir;
    private readonly AcpAuthToken _token;

    public AcpRequestGuardTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"openmono-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _token = AcpAuthToken.CreateForRun(Port, _dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private HttpRequest Request(string method, string host, string? contentType = null, long? contentLength = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Host = HostString.FromUriComponent(host);
        ctx.Request.Headers.Authorization = $"Bearer {_token.Value}";
        if (contentType is not null) ctx.Request.ContentType = contentType;
        if (contentLength is not null) ctx.Request.ContentLength = contentLength;
        return ctx.Request;
    }

    [Theory]
    [InlineData("POST", null, null, true)]
    [InlineData("POST", null, 0L, true)]
    [InlineData("PUT", null, null, false)]
    [InlineData("PUT", null, 0L, false)]
    [InlineData("PATCH", null, null, false)]
    [InlineData("DELETE", null, null, false)]
    [InlineData("DELETE", "text/plain", 0L, false)]
    [InlineData("PUT", "text/plain", 2L, true)]
    [InlineData("PATCH", "text/plain", 2L, true)]
    [InlineData("DELETE", "text/plain", 2L, true)]
    [InlineData("GET", null, null, false)]
    public void Content_type_rules(string method, string? contentType, long? length, bool rejected)
    {
        var rejection = AcpRequestGuard.Evaluate(Request(method, $"127.0.0.1:{Port}", contentType, length), _token, Ports);
        if (rejected)
            rejection!.Value.Status.Should().Be(StatusCodes.Status415UnsupportedMediaType);
        else
            rejection.Should().BeNull();
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public void Json_body_passes(string method)
        => AcpRequestGuard.Evaluate(
                Request(method, $"127.0.0.1:{Port}", "application/json; charset=utf-8", 2), _token, Ports)
            .Should().BeNull();

    [Fact]
    public void Chunked_body_counts_as_a_body()
    {
        var req = Request("DELETE", $"127.0.0.1:{Port}", "text/plain");
        req.Headers.TransferEncoding = "chunked";
        AcpRequestGuard.Evaluate(req, _token, Ports)!.Value.Status
            .Should().Be(StatusCodes.Status415UnsupportedMediaType);
    }

    [Fact]
    public void ParseAllowedHosts_merges_settings_and_env_and_skips_invalid_entries()
    {
        var warnings = new List<string>();
        var hosts = AcpRequestGuard.ParseAllowedHosts(
            ["oma_abc123", " Agent-1.internal ", "*.example.com", "host:7475", "http://x"],
            "ctr-2, ,*,bad host,10.0.0.5",
            warnings.Add);

        hosts.Should().BeEquivalentTo(["oma_abc123", "Agent-1.internal", "ctr-2", "10.0.0.5"]);
        hosts.Contains("OMA_ABC123").Should().BeTrue("matching is case-insensitive");
        warnings.Should().HaveCount(5);
    }

    [Fact]
    public void ParseAllowedHosts_is_empty_by_default()
        => AcpRequestGuard.ParseAllowedHosts(null, null).Should().BeEmpty();

    [Theory]
    [InlineData("oma_x", true)]
    [InlineData("a.b-c", true)]
    [InlineData("*.example", false)]
    [InlineData("exa*mple", false)]
    [InlineData(".example", false)]
    [InlineData("example.", false)]
    [InlineData("a..b", false)]
    [InlineData("-lead", false)]
    [InlineData("[::1]", false)]
    public void IsValidHostName_accepts_exact_names_only(string name, bool expected)
        => AcpRequestGuard.IsValidHostName(name).Should().Be(expected);

    [Fact]
    public void Loopback_is_always_allowed_and_port_still_applies()
    {
        var extra = AcpRequestGuard.ParseAllowedHosts(["oma_one"], null);
        AcpRequestGuard.IsAllowedHost(new HostString("127.0.0.1", Port), Ports, extra).Should().BeTrue();
        AcpRequestGuard.IsAllowedHost(new HostString("localhost", Port), Ports, extra).Should().BeTrue();
        AcpRequestGuard.IsAllowedHost(new HostString("oma_one", Port), Ports, extra).Should().BeTrue();
        AcpRequestGuard.IsAllowedHost(new HostString("oma_one", 1), Ports, extra).Should().BeFalse();
        AcpRequestGuard.IsAllowedHost(new HostString("oma_one"), Ports, extra).Should().BeFalse("a Host without a port is rejected");
    }

    [Theory]
    [InlineData("attacker-rebind.example")]
    [InlineData("oma_one.attacker.example")]
    [InlineData("xoma_one")]
    public void Rebinding_style_hosts_are_rejected(string host)
    {
        var extra = AcpRequestGuard.ParseAllowedHosts(["oma_one", "*.example"], null);
        var rejection = AcpRequestGuard.Evaluate(Request("GET", $"{host}:{Port}"), _token, Ports, extra);
        rejection.Should().NotBeNull();
        rejection!.Value.Status.Should().Be(StatusCodes.Status403Forbidden);
    }
}
