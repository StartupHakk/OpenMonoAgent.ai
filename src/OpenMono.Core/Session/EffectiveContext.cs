using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// The context window a session should plan against: the size the backend actually
/// serves (or the explicitly configured fallback), where that number came from, and
/// which endpoint/model the probe was aimed at. Attached per-session by
/// <c>ContextResolver</c>; not persisted on the session header.
/// </summary>
public sealed record EffectiveContext(
    int Size,
    ContextSizeSource Source,
    string Endpoint,
    string? Model,
    int? Slots,
    string? BackendKind,
    DateTime ProbedAtUtc);
