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

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
