namespace OpenMono.Utils;

/// <summary>
/// Process-wide seam that lets a host (the test suite) stop the background server
/// probes (<c>/props</c>, <c>/v1/models</c>, <c>/slots</c>, TCP reachability) from reaching
/// a given endpoint. A blocked probe behaves exactly like an unreachable server.
/// Null by default, so production behaviour is unchanged.
/// </summary>
public static class InferenceProbeGuard
{
    /// <summary>Returns true for endpoints that must not be probed.</summary>
    public static Func<string, bool>? Blocks { get; set; }

    public static bool IsBlocked(string? endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint) && Blocks?.Invoke(endpoint) == true;
}
