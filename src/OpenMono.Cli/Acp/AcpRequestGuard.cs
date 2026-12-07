using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace OpenMono.Acp;

/// <summary>
/// Request checks for the ACP server: loopback (or explicitly allowed) Host,
/// loopback (or editor) Origin, per-install bearer token, and JSON content type
/// on writes: always on POST, and on PUT, PATCH and DELETE when they carry a body.
/// </summary>
internal static class AcpRequestGuard
{
    internal readonly record struct Rejection(int Status, string Error);

    private static readonly string[] EditorOriginPrefixes =
    [
        "vscode-webview:",
        "vscode-file:",
    ];

    /// <summary>Environment variable with extra allowed Host names (comma-separated).</summary>
    public const string AllowedHostsEnvVar = "OPENMONO_ACP_ALLOWED_HOSTS";

    private static readonly IReadOnlySet<string> NoExtraHosts =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static Rejection? Evaluate(HttpRequest request, AcpAuthToken token, IReadOnlySet<int> allowedPorts)
        => Evaluate(request, token, allowedPorts, NoExtraHosts);

    public static Rejection? Evaluate(
        HttpRequest request, AcpAuthToken token, IReadOnlySet<int> allowedPorts, IReadOnlySet<string> extraHosts)
    {
        if (!IsAllowedHost(request.Host, allowedPorts, extraHosts))
            return new Rejection(StatusCodes.Status403Forbidden, "forbidden");

        if (!IsAllowedOrigin(request.Headers.Origin.ToString()))
            return new Rejection(StatusCodes.Status403Forbidden, "forbidden");

        if (!TryGetBearer(request, out var presented) || !token.Matches(presented))
            return new Rejection(StatusCodes.Status401Unauthorized, "unauthorized");

        if (RequiresJsonContentType(request) && !IsJsonContentType(request.ContentType))
            return new Rejection(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");

        return null;
    }

    internal static bool IsAllowedHost(HostString host, IReadOnlySet<int> allowedPorts)
        => IsAllowedHost(host, allowedPorts, NoExtraHosts);

    /// <summary>
    /// The port must be one the server answers on. The name must be loopback or an
    /// exact (case-insensitive) match for a configured extra host name.
    /// </summary>
    internal static bool IsAllowedHost(HostString host, IReadOnlySet<int> allowedPorts, IReadOnlySet<string> extraHosts)
    {
        if (!host.Port.HasValue || !allowedPorts.Contains(host.Port.Value))
            return false;
        if (IsLoopbackName(host.Host))
            return true;
        return extraHosts.Count > 0 && extraHosts.Contains(host.Host);
    }

    /// <summary>
    /// Builds the extra Host name set from settings and the environment variable value.
    /// Entries are exact host names: letters, digits, '.', '-' and '_', starting with a
    /// letter or digit. Anything else (wildcards, ports, schemes, paths, whitespace inside
    /// a name) is skipped and reported through <paramref name="warn"/>.
    /// </summary>
    public static IReadOnlySet<string> ParseAllowedHosts(
        IEnumerable<string>? configured, string? envValue, Action<string>? warn = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddEntry(string? raw)
        {
            var entry = raw?.Trim();
            if (string.IsNullOrEmpty(entry))
                return;
            if (!IsValidHostName(entry))
            {
                warn?.Invoke($"ACP allowed host '{entry}' ignored: only exact host names are accepted (no wildcards, ports or schemes).");
                return;
            }
            result.Add(entry);
        }

        if (configured is not null)
            foreach (var entry in configured)
                AddEntry(entry);
        if (!string.IsNullOrWhiteSpace(envValue))
            foreach (var entry in envValue.Split(','))
                AddEntry(entry);
        return result;
    }

    internal static bool IsValidHostName(string name)
    {
        if (name.Length is 0 or > 253)
            return false;
        if (!char.IsAsciiLetterOrDigit(name[0]) || name[^1] == '.')
            return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                return false;
        }
        return !name.Contains("..", StringComparison.Ordinal);
    }

    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true;
        if (origin.Equals("null", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var prefix in EditorOriginPrefixes)
        {
            if (origin.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is not ("http" or "https"))
            return false;
        return IsLoopbackName(uri.IdnHost);
    }

    internal static bool IsLoopbackName(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (host == "127.0.0.1")
            return true;
        if (host is "::1" or "[::1]")
            return true;
        return false;
    }

    internal static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsed) || parsed is null)
            return false;
        return parsed.MediaType?.Equals("application/json", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// POST always needs <c>application/json</c>: a browser can send a cross-site POST
    /// with a simple content type and no preflight. PUT, PATCH and DELETE are always
    /// preflighted cross-site, so they need JSON only when a body is present.
    /// </summary>
    internal static bool RequiresJsonContentType(HttpRequest request)
    {
        if (HttpMethods.IsPost(request.Method))
            return true;
        if (HttpMethods.IsPut(request.Method)
            || HttpMethods.IsPatch(request.Method)
            || HttpMethods.IsDelete(request.Method))
            return HasBody(request);
        return false;
    }

    /// <summary>A body is present when Content-Length is above zero, the body is chunked,
    /// or the server reports that the request can have a body.</summary>
    internal static bool HasBody(HttpRequest request)
    {
        if (request.ContentLength is > 0)
            return true;
        foreach (var value in request.Headers.TransferEncoding)
        {
            if (value?.Contains("chunked", StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        if (request.ContentLength is null
            && request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true })
            return true;
        return false;
    }

    private static bool TryGetBearer(HttpRequest request, out string token)
    {
        token = "";
        var header = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
            return false;

        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        token = header[prefix.Length..].Trim();
        return token.Length > 0;
    }
}
