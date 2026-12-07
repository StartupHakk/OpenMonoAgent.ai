namespace OpenMono.Llm;

/// <summary>Validation shared by every path that sets a backend's <c>web_gateway</c>.</summary>
public static class WebGatewayUrl
{
    /// <summary>
    /// Empty / "none" / "off" → cleared (true, null). An absolute http(s) URL → trimmed,
    /// without trailing slash. Anything else → false.
    /// </summary>
    public static bool TryNormalize(string? raw, out string? normalized)
    {
        normalized = null;
        var v = raw?.Trim();
        if (string.IsNullOrEmpty(v) || v.Equals("none", StringComparison.OrdinalIgnoreCase)
            || v.Equals("off", StringComparison.OrdinalIgnoreCase))
            return true;
        if (Uri.TryCreate(v, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && !string.IsNullOrEmpty(uri.Host))
        {
            normalized = v.TrimEnd('/');
            return true;
        }
        return false;
    }

    /// <summary>A backend name that would collide with a gateway-key entry in the secrets file.</summary>
    public static bool IsReservedName(string name) => BackendSecretsFile.IsWebGatewayKeyName(name, out _);
}
