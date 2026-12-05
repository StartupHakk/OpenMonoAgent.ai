using System.Net;
using System.Net.Sockets;

namespace OpenMono.Acp;

/// <summary>
/// TCP forwarder from the public ACP port to the loopback Kestrel listener.
/// Docker port publishing delivers connections to the container's non-loopback
/// address, which cannot reach a socket bound only to 127.0.0.1. The relay
/// does not authenticate or rewrite requests; the loopback server does.
/// Started only when the process is inside a container.
/// </summary>
internal static class AcpContainerPortRelay
{
    public static IDisposable Start(int publicPort, int loopbackPort)
    {
        var listener = new TcpListener(IPAddress.Any, publicPort);
        listener.Start();
        var cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(listener, loopbackPort, cts.Token);
        return new Stopper(listener, cts);
    }

    private static async Task AcceptLoopAsync(TcpListener listener, int loopbackPort, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var incoming = await listener.AcceptTcpClientAsync(ct);
                _ = PumpAsync(incoming, loopbackPort, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task PumpAsync(TcpClient incoming, int loopbackPort, CancellationToken ct)
    {
        using (incoming)
        using (var outbound = new TcpClient())
        {
            try
            {
                await outbound.ConnectAsync(IPAddress.Loopback, loopbackPort, ct);
                await using var fromClient = incoming.GetStream();
                await using var toServer = outbound.GetStream();
                var upload = fromClient.CopyToAsync(toServer, ct);
                var download = toServer.CopyToAsync(fromClient, ct);
                await Task.WhenAny(upload, download);
            }
            catch (Exception)
            {
                // Peer closed or the loopback server went away.
            }
        }
    }

    private sealed class Stopper : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts;

        public Stopper(TcpListener listener, CancellationTokenSource cts)
        {
            _listener = listener;
            _cts = cts;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _listener.Stop(); } catch (Exception) { }
            _cts.Dispose();
        }
    }
}
