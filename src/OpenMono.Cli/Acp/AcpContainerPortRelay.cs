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
    /// <summary>Set to 1/true/yes/on to run the relay when container detection misses.</summary>
    public const string InContainerEnvVar = "OPENMONO_IN_CONTAINER";

    /// <summary>
    /// True inside Docker (<c>/.dockerenv</c>), Podman (<c>/run/.containerenv</c>), or when
    /// <see cref="InContainerEnvVar"/> opts in.
    /// </summary>
    public static bool IsInContainer(Func<string, bool>? fileExists = null, Func<string, string?>? getEnv = null)
    {
        fileExists ??= File.Exists;
        getEnv ??= Environment.GetEnvironmentVariable;
        var flag = getEnv(InContainerEnvVar)?.Trim();
        if (flag is { Length: > 0 }
            && (flag == "1"
                || flag.Equals("true", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("yes", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("on", StringComparison.OrdinalIgnoreCase)))
            return true;
        return fileExists("/.dockerenv") || fileExists("/run/.containerenv");
    }

    /// <summary>
    /// Binds the public port now and throws <see cref="InvalidOperationException"/> when it
    /// cannot, so a port conflict fails server startup. Call <see cref="Relay.StartAccepting"/>
    /// once the loopback server is listening.
    /// </summary>
    public static Relay Bind(int publicPort, int loopbackPort)
    {
        var listener = new TcpListener(IPAddress.Any, publicPort);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            try { listener.Stop(); } catch (Exception) { }
            throw new InvalidOperationException(
                $"ACP relay could not bind port {publicPort} ({ex.SocketErrorCode}).", ex);
        }
        return new Relay(listener, loopbackPort);
    }

    /// <summary>Bind and start accepting in one step.</summary>
    public static IDisposable Start(int publicPort, int loopbackPort)
    {
        var relay = Bind(publicPort, loopbackPort);
        relay.StartAccepting();
        return relay;
    }

    internal sealed class Relay : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly int _loopbackPort;
        private readonly CancellationTokenSource _cts = new();
        private int _started;
        private int _disposed;

        internal Relay(TcpListener listener, int loopbackPort)
        {
            _listener = listener;
            _loopbackPort = loopbackPort;
        }

        public void StartAccepting()
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _started, 1) != 0)
                return;
            _ = AcceptLoopAsync(_listener, _loopbackPort, _cts.Token);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { _listener.Stop(); } catch (Exception) { }
            _cts.Dispose();
        }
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

    /// <summary>
    /// Copies both directions. When the client half-closes (finishes sending), the
    /// half-close is passed on to the server and the response keeps flowing until the
    /// server is done. When the server side ends, or either side fails, the connection
    /// is closed.
    /// </summary>
    private static async Task PumpAsync(TcpClient incoming, int loopbackPort, CancellationToken ct)
    {
        using (incoming)
        using (var outbound = new TcpClient())
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            try
            {
                await outbound.ConnectAsync(IPAddress.Loopback, loopbackPort, linked.Token);
                var fromClient = incoming.GetStream();
                var toServer = outbound.GetStream();
                var upload = CopyAsync(fromClient, toServer, outbound.Client, linked);
                var download = CopyAsync(toServer, fromClient, incoming.Client, linked);

                var first = await Task.WhenAny(upload, download);
                if (first == download || !await upload)
                    linked.Cancel();
                await Task.WhenAll(upload, download);
            }
            catch (Exception)
            {
                // Peer closed or the loopback server went away.
            }
        }
    }

    /// <summary>
    /// Copies until the source ends, then half-closes the destination. Returns false
    /// (after cancelling the other direction) when the copy failed.
    /// </summary>
    private static async Task<bool> CopyAsync(Stream source, Stream destination, Socket destinationSocket, CancellationTokenSource linked)
    {
        try
        {
            await source.CopyToAsync(destination, linked.Token);
            await destination.FlushAsync(linked.Token);
            try { destinationSocket.Shutdown(SocketShutdown.Send); } catch (Exception) { }
            return true;
        }
        catch (Exception)
        {
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
            return false;
        }
    }
}
