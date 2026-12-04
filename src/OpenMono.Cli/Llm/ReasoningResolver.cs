using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// Single entry point for resolving what an inference server advertises about
/// reasoning for a (endpoint, model) pair. Capability cache first (shared
/// across processes and refreshed on /model switches); the startup probe result
/// on <c>config.Llm.ServerReasoning</c> is only trusted when the endpoint IS
/// the default endpoint — a non-default backend's startup probe result would
/// otherwise leak its capabilities onto every other endpoint.
/// </summary>
public static class ReasoningResolver
{
    /// <summary>Server-advertised reasoning info for this endpoint+model, or
    /// null when nothing is known (callers then fall back to name heuristics).</summary>
    public static ServerReasoningInfo? Info(AppConfig config, string? endpoint, string? model)
    {
        var ep = string.IsNullOrWhiteSpace(endpoint) ? config.Llm.Endpoint : endpoint;
        var cached = config.Capabilities.Get(ep, model);
        if (cached is not null) return cached;
        return IsDefaultEndpoint(config, ep) ? config.Llm.ServerReasoning : null;
    }

    /// <summary>The reasoning profile of this endpoint+model: probed levels when
    /// known, name heuristics otherwise.</summary>
    public static ModelReasoningProfile Profile(AppConfig config, string? endpoint, string? model)
        => ModelReasoningProfile.Resolve(model, Info(config, endpoint ?? config.Llm.Endpoint, model));

    private static bool IsDefaultEndpoint(AppConfig config, string endpoint)
        => string.Equals(endpoint.TrimEnd('/'), config.Llm.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}