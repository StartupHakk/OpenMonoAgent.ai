using System.Security.Cryptography;
using System.Text;

namespace OpenMono.HostBridge;

/// <summary>
/// Request checks for the host daemon, in the spirit of the ACP server's guard. The daemon's
/// clients are the agent container and the host CLI, neither of which sends an Origin, so:
/// a browser Origin other than loopback (a web page, a DNS-rebinding page) or a cross-site
/// fetch is refused, and every POST must be application/json, which a page cannot send
/// cross-site without a CORS preflight the daemon never answers (text/plain, form and
/// multipart posts are refused). Secrets and tokens compare in constant time.
/// </summary>
internal static class HostDaemonRequestGuard
{
    internal readonly record struct Rejection(int Status, string Error);

    public static Rejection? Evaluate(string method, string? origin, string? secFetchSite, string? contentType)
    {
        if (!IsAllowedOrigin(origin))
            return new Rejection(403, "forbidden");
        if (!string.IsNullOrEmpty(secFetchSite) && secFetchSite.Trim().Equals("cross-site", StringComparison.OrdinalIgnoreCase))
            return new Rejection(403, "forbidden");
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) && !IsJsonContentType(contentType))
            return new Rejection(415, "unsupported_media_type");
        return null;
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
