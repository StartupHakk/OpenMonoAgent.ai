namespace OpenMono.Utils;

/// <summary>
/// Docker host-gateway alias applied to loopback endpoints at HTTP call sites when
/// the agent runs inside a container (signalled by <c>OPENMONO_HOST_WORKSPACE</c>).
///
/// <para>
/// Stored configuration (<c>settings.json</c> / <c>backends.json</c>) always keeps the
/// canonical host (e.g. <c>localhost</c>) — the file is often host-mounted, and baking
/// <c>host.docker.internal</c> into it breaks host-side runs. Only the actual outbound
/// request rewrites <c>localhost</c>/<c>127.0.0.1</c> to the alias. Idempotent: an
/// already-aliased endpoint passes through unchanged.
/// </para>
/// </summary>
public static class LoopbackAlias
{
    private static volatile string? _alias;

    /// <summary>The configured host alias, or null outside a container.</summary>
    public static string? Alias => _alias;

    /// <summary>Sets the alias (called once at startup when running in a container).</summary>
    public static void Set(string? hostAlias) => _alias = hostAlias;

    /// <summary>
    /// Rewrites the host of a loopback endpoint to the alias (keeping scheme, port and
    /// path). Returns the endpoint unchanged when no alias is set, the URL doesn't
    /// parse, or the host is not <c>localhost</c>/<c>127.0.0.1</c>.
    /// </summary>
    public static string Apply(string endpoint)
    {
        var alias = _alias;
        if (alias is null || string.IsNullOrWhiteSpace(endpoint))
            return endpoint.TrimEnd('/');
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return endpoint.TrimEnd('/');
        if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && uri.Host != "127.0.0.1")
            return endpoint.TrimEnd('/');
        var builder = new UriBuilder(uri) { Host = alias };
        return builder.Uri.ToString().TrimEnd('/');
    }

    /// <summary>
    /// True when the endpoint's host is this machine: localhost, a 127.x address, ::1 or
    /// the Docker host alias. The one definition of "local" for endpoint-derived flags.
    /// </summary>
    public static bool IsLoopbackEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));
    }
}
