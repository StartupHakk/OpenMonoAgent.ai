using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using OpenMono.Acp;

namespace OpenMono.Tests.Acp;

public sealed class AcpContainerPortRelayTests
{
    [Fact]
    public async Task Relay_forwards_http_to_the_loopback_listener()
    {
        var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var loopback = ((IPEndPoint)backend.LocalEndpoint).Port;

        var served = Task.Run(async () =>
        {
            using var client = await backend.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buf = new byte[4096];
            var received = 0;
            while (received < buf.Length)
            {
                var n = await stream.ReadAsync(buf.AsMemory(received));
                if (n == 0)
                    break;
                received += n;
                if (Encoding.ASCII.GetString(buf, 0, received).Contains("\r\n\r\n", StringComparison.Ordinal))
                    break;
            }
            var response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
            await stream.WriteAsync(response);
        });

        var publish = FreePort();
        using var relay = AcpContainerPortRelay.Start(publish, loopback);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var body = await http.GetStringAsync($"http://127.0.0.1:{publish}/");
        body.Should().Be("ok");
        await served;
        backend.Stop();
    }

    [Fact]
    public async Task Relay_keeps_the_response_after_the_client_half_closes()
    {
        var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var loopback = ((IPEndPoint)backend.LocalEndpoint).Port;

        // The server only answers after it sees the end of the request stream.
        var served = Task.Run(async () =>
        {
            using var client = await backend.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buf = new byte[4096];
            var received = 0;
            int n;
            while ((n = await stream.ReadAsync(buf.AsMemory(received))) > 0)
                received += n;
            await Task.Delay(100);
            var reply = Encoding.ASCII.GetBytes($"got {received} bytes;" + new string('x', 64 * 1024));
            await stream.WriteAsync(reply);
        });

        var publish = FreePort();
        using var relay = AcpContainerPortRelay.Start(publish, loopback);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, publish);
        var ns = tcp.GetStream();
        await ns.WriteAsync(Encoding.ASCII.GetBytes("request-body"));
        tcp.Client.Shutdown(SocketShutdown.Send);

        using var ms = new MemoryStream();
        var copy = ns.CopyToAsync(ms);
        (await Task.WhenAny(copy, Task.Delay(TimeSpan.FromSeconds(10)))).Should().Be(copy);
        var text = Encoding.ASCII.GetString(ms.ToArray());
        text.Should().StartWith("got 12 bytes;");
        text.Length.Should().Be("got 12 bytes;".Length + 64 * 1024);
        await served;
        backend.Stop();
    }

    [Fact]
    public void Bind_failure_throws_instead_of_running_without_a_relay()
    {
        var holder = new TcpListener(IPAddress.Any, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            var bind = () => AcpContainerPortRelay.Bind(port, 1);
            bind.Should().Throw<InvalidOperationException>().WithMessage($"*{port}*");
        }
        finally
        {
            holder.Stop();
        }
    }

    [Theory]
    [InlineData("/.dockerenv", null, true)]
    [InlineData("/run/.containerenv", null, true)]
    [InlineData(null, "1", true)]
    [InlineData(null, "true", true)]
    [InlineData(null, "0", false)]
    [InlineData(null, null, false)]
    public void IsInContainer_checks_docker_podman_and_the_env_opt_in(string? file, string? env, bool expected)
        => AcpContainerPortRelay.IsInContainer(
                path => path == file,
                name => name == AcpContainerPortRelay.InContainerEnvVar ? env : null)
            .Should().Be(expected);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
