using System.Security.Cryptography;
using System.Text;

namespace OpenMono.HostBridge;

/// <summary>
/// Request checks for the host daemon, in the spirit of the ACP server's guard. The daemon's
/// clients are the agent container and the host CLI, neither of which sends an Origin, so:
/// a browser Origin other than loopback (a web page, a DNS-rebinding page) or a cross-site
/// fetch is refused, the Host header must name loopback or an address the daemon bound
/// (DNS-rebinding protection; the port must be the daemon's port), and every POST must be
/// application/json, which a page cannot send cross-site without a CORS preflight the daemon
/// never answers (text/plain, form and multipart posts are refused). Secrets and tokens
/// compare in constant time.
/// </summary>
internal static class HostDaemonRequestGuard
{
    internal readonly record struct Rejection(int Status, string Error);

    /// <param name="listenPort">When greater than zero, <paramref name="hostHeader"/> is checked.
    /// Zero skips the Host check (callers that only exercise origin and content type).</param>
    /// <param name="boundHosts">Addresses the daemon is listening on besides the loopback names.
    /// A DNS-rebinding name is not in this set.</param>
    public static Rejection? Evaluate(string method, string? origin, string? secFetchSite, string? contentType,
        string? hostHeader = null, int listenPort = 0, IReadOnlyCollection<string>? boundHosts = null)
    {
        if (listenPort > 0 && !IsAllowedHost(hostHeader, listenPort, boundHosts))
            return new Rejection(403, "forbidden");
        if (!IsAllowedOrigin(origin))
            return new Rejection(403, "forbidden");
        if (!string.IsNullOrEmpty(secFetchSite) && secFetchSite.Trim().Equals("cross-site", StringComparison.OrdinalIgnoreCase))
            return new Rejection(403, "forbidden");
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) && !IsJsonContentType(contentType))
            return new Rejection(415, "unsupported_media_type");
        return null;
    }

    /// <summary>
    /// Host must carry this daemon's port. The name must be loopback
    /// (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>) or one of
    /// <paramref name="boundHosts"/> (the docker bridge addresses the daemon
    /// actually bound). A rebinding page's own domain matches neither.
    /// </summary>
    internal static bool IsAllowedHost(string? hostHeader, int listenPort, IReadOnlyCollection<string>? boundHosts)
    {
        if (listenPort is <= 0 or > 65535)
            return false;
        if (!TryParseHostHeader(hostHeader, out var name, out var port) || port != listenPort)
            return false;
        if (IsLoopbackName(name))
            return true;
        if (boundHosts is null)
            return false;
        foreach (var bound in boundHosts)
        {
            if (bound.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool TryParseHostHeader(string? hostHeader, out string name, out int port)
    {
        name = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(hostHeader))
            return false;
        var h = hostHeader.Trim();
        if (h.Contains('/') || h.Contains(' ') || h.Contains('@'))
            return false;
        if (h[0] == '[')
        {
            var end = h.IndexOf(']');
            if (end <= 1 || end + 1 >= h.Length || h[end + 1] != ':')
                return false;
            name = h[1..end];
            return name.Length > 0
                && int.TryParse(h[(end + 2)..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out port)
                && port is > 0 and <= 65535;
        }
        var colon = h.LastIndexOf(':');
        if (colon <= 0 || colon != h.IndexOf(':') || colon == h.Length - 1)
            return false;
        name = h[..colon];
        return int.TryParse(h[(colon + 1)..], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    internal static bool IsLoopbackName(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (host == "127.0.0.1")
            return true;
        return host is "::1" or "[::1]";
    }

    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false; // includes "null" (sandboxed frames, file pages) and editor/webview schemes
        var host = uri.IdnHost;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]" or "::1";
    }

    internal static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsed) || parsed is null)
            return false;
        return parsed.MediaType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>Constant-time comparison (no early exit on the first differing byte or on length).</summary>
    public static bool SecretEquals(string? presented, string? expected)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expected))
            return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
