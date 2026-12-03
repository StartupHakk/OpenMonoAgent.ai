using Microsoft.AspNetCore.Http;

namespace OpenMono.Acp;

/// <summary>
/// Host and Origin checks for <c>/api</c>. A request with no Origin is not a browser
/// page: it skips the Origin and custom-header checks, and the peer address is not
/// inspected. That is how the extension, curl, and the host bridge keep working,
/// including from the Docker bridge network.
/// </summary>
public sealed class LoopbackGuardMiddleware
{
    public const string RequestHeader = "X-OpenMono-Request";

    private readonly RequestDelegate _next;
    private readonly AcpServerSettings _settings;

    public LoopbackGuardMiddleware(RequestDelegate next, AcpServerSettings settings)
    {
        _next = next;
        _settings = settings;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
        {
            await _next(ctx).ConfigureAwait(false);
            return;
        }

        if (!HostAllowed(ctx.Request.Host, _settings.Port))
        {
            ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return;
        }

        if (ctx.Request.Headers.ContainsKey("Origin"))
        {
            var origin = ctx.Request.Headers["Origin"].ToString();
            if (!OriginAllowed(origin, _settings.Port))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "bad_origin" }).ConfigureAwait(false);
                return;
            }

            if (IsMutation(ctx.Request.Method)
                && ctx.Request.Headers[RequestHeader].ToString() != "1")
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "missing_request_header" }).ConfigureAwait(false);
                return;
            }
        }

        await _next(ctx).ConfigureAwait(false);
    }

    internal static bool HostAllowed(HostString host, int port)
    {
        if (!host.HasValue || host.Port is null || host.Port != port)
            return false;
        var name = host.Host;
        if (name.Length >= 2 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name == "127.0.0.1"
            || name == "::1";
    }

    internal static bool OriginAllowed(string origin, int port)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;
        var originPort = uri.IsDefaultPort
            ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80)
            : uri.Port;
        if (originPort != port)
            return false;
        var host = uri.Host;
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1";
    }

    private static bool IsMutation(string method)
        => HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method);
}
