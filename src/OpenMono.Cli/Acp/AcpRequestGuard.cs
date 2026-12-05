using Microsoft.AspNetCore.Http;

namespace OpenMono.Acp;

/// <summary>
/// Request checks for the ACP server: loopback Host, loopback (or editor) Origin,
/// per-install bearer token, and JSON content type on state-changing methods.
/// </summary>
internal static class AcpRequestGuard
{
    internal readonly record struct Rejection(int Status, string Error);

    private static readonly string[] EditorOriginPrefixes =
    [
        "vscode-webview:",
        "vscode-file:",
    ];

    public static Rejection? Evaluate(HttpRequest request, AcpAuthToken token, IReadOnlySet<int> allowedPorts)
    {
        if (!IsAllowedHost(request.Host, allowedPorts))
            return new Rejection(StatusCodes.Status403Forbidden, "forbidden");

        if (!IsAllowedOrigin(request.Headers.Origin.ToString()))
            return new Rejection(StatusCodes.Status403Forbidden, "forbidden");

        if (!TryGetBearer(request, out var presented) || !token.Matches(presented))
            return new Rejection(StatusCodes.Status401Unauthorized, "unauthorized");

        if (IsStateChanging(request.Method) && !IsJsonContentType(request.ContentType))
            return new Rejection(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");

        return null;
    }

    internal static bool IsAllowedHost(HostString host, IReadOnlySet<int> allowedPorts)
    {
        if (!host.Port.HasValue || !allowedPorts.Contains(host.Port.Value))
            return false;
        return IsLoopbackName(host.Host);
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

    private static bool IsStateChanging(string method)
        => HttpMethods.IsPost(method)
           || HttpMethods.IsPut(method)
           || HttpMethods.IsPatch(method)
           || HttpMethods.IsDelete(method);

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
