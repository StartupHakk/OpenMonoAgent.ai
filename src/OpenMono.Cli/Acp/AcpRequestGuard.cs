using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace OpenMono.Acp;

/// <summary>
/// Closes the unauthenticated ACP HTTP surface. Every <c>/api/v1</c> request
/// must present the per-install bearer, a loopback Host for this port, and no
/// Origin unless it is explicitly allowed. POST requires
/// <c>Content-Type: application/json</c> so a cross-origin <c>text/plain</c>
/// simple request cannot carry a body. No CORS headers are written: a browser
/// preflight is not granted.
/// </summary>
public sealed class AcpRequestGuard
{
    private readonly RequestDelegate _next;
    private readonly AcpServerSettings _settings;

    public AcpRequestGuard(RequestDelegate next, AcpServerSettings settings)
    {
        _next = next;
        _settings = settings;
    }

    public Task InvokeAsync(HttpContext ctx) => InvokeCore(ctx);

    private async Task InvokeCore(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            await _next(ctx);
            return;
        }

        if (!HostIsLoopback(ctx.Request, _settings.Port))
        {
            await Write(ctx, StatusCodes.Status403Forbidden, "forbidden_host");
            return;
        }

        if (!OriginAllowed(ctx.Request, _settings.AllowedOrigins))
        {
            await Write(ctx, StatusCodes.Status403Forbidden, "forbidden_origin");
            return;
        }

        if (!BearerOk(ctx.Request, _settings.AuthToken))
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            await Write(ctx, StatusCodes.Status401Unauthorized, "unauthorized");
            return;
        }

        if (!ContentTypeOk(ctx.Request))
        {
            await Write(ctx, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");
            return;
        }

        await _next(ctx);
    }

    internal static bool HostIsLoopback(HttpRequest req, int expectedPort)
    {
        var host = req.Host;
        if (!host.HasValue || string.IsNullOrWhiteSpace(host.Host))
            return false;
        var name = host.Host.Trim();
        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];
        var loopback = name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name == "127.0.0.1"
            || name.Equals("::1", StringComparison.OrdinalIgnoreCase);
        if (!loopback)
            return false;
        var port = host.Port ?? (string.Equals(req.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        return port == expectedPort;
    }

    /// <summary>Missing Origin is a non-browser client and is allowed. Any
    /// present Origin, including the literal <c>null</c>, must be listed.</summary>
    internal static bool OriginAllowed(HttpRequest req, IReadOnlyList<string>? allowed)
    {
        if (!req.Headers.TryGetValue("Origin", out var values))
            return true;
        var origin = values.ToString().Trim();
        if (origin.Length == 0)
            return true;
        if (allowed is null || allowed.Count == 0)
            return false;
        foreach (var entry in allowed)
        {
            if (string.Equals(entry.Trim(), origin, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool BearerOk(HttpRequest req, string? expected)
    {
        if (string.IsNullOrEmpty(expected))
            return false;
        var header = req.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var presented = header[prefix.Length..].Trim();
        return FixedEquals(expected, presented);
    }

    /// <summary>POST always needs <c>application/json</c> (a <c>text/plain</c>
    /// POST is a CORS simple request). PUT needs it when a body or a
    /// content-type is present; a bodyless PUT is not a simple request.</summary>
    internal static bool ContentTypeOk(HttpRequest req)
    {
        var method = req.Method;
        var isPost = HttpMethods.IsPost(method);
        var isPut = HttpMethods.IsPut(method);
        if (!isPost && !isPut)
            return true;
        var hasType = !string.IsNullOrWhiteSpace(req.ContentType);
        var hasBody = req.ContentLength is > 0
            || req.Headers.ContainsKey("Transfer-Encoding");
        if (isPut && !hasType && !hasBody)
            return true;
        return IsJson(req.ContentType);
    }

    private static bool IsJson(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        var semi = contentType.IndexOf(';');
        var media = (semi >= 0 ? contentType[..semi] : contentType).Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool FixedEquals(string expected, string presented)
    {
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static Task Write(HttpContext ctx, int status, string error)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { error });
    }
}
