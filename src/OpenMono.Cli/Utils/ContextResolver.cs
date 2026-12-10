using System.Collections.Concurrent;
using System.Net.Http.Headers;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Utils;

/// <summary>
/// Resolves the effective context for a single session: which backend serves it, that
/// backend's API key, and the context size that backend actually reports — so every
/// session compacts and checkpoints against its own window instead of a process-global
/// number. Probe results are cached per (endpoint, model) for <see cref="CacheTtl"/>
/// so switching back and forth does not re-probe a server that was just asked.
///
/// <para>
/// Key selection follows the backend switch rules: the chosen backend's own key from
/// the registry is used, and <see cref="LlmConfig.ApiKey"/> is only ever a fallback for
/// the default backend (or when there is no registry) — a keyed non-default backend
/// must never be probed with the config key, and a keyless non-default backend is
/// probed without a key.
/// </para>
/// </summary>
public sealed class ContextResolver
{
    /// <summary>How long a probe result stays fresh for a given (endpoint, model).</summary>
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock;
    private readonly Func<HttpMessageHandler>? _handlerFactory;

    private readonly ConcurrentDictionary<(string Endpoint, string? Model), CachedContext> _cache = new();

    /// <summary>
    /// The process-wide resolver (one cache per process). Frontends set <see cref="Registry"/>
    /// once at startup so callers without a registry handle still pick the session backend.
    /// </summary>
    public static ContextResolver Shared { get; } = new();

    /// <summary>Backend registry used by the registry-less overload; null = default endpoint only.</summary>
    public BackendRegistry? Registry { get; set; }

    /// <summary>Resolves using <see cref="Registry"/>.</summary>
    public Task<EffectiveContext> ResolveForSessionAsync(SessionState session, AppConfig config, CancellationToken ct = default)
        => ResolveForSessionAsync(session, Registry, config, ct);

    /// <summary>
    /// Seeds the session's effective context from the startup detection (no network) when the
    /// session runs on the default backend and has none yet; for a non-default backend it
    /// resolves (probes) that backend. Returns the session's effective size, or 0 if unknown.
    /// </summary>
    public async Task<int> EnsureSessionContextAsync(SessionState session, AppConfig config, CancellationToken ct = default)
    {
        if (session.EffectiveContext is { Size: > 0 } known)
            return known.Size;
        var registry = Registry;
        var onDefault = registry is null
            || string.IsNullOrWhiteSpace(session.ActiveBackend)
            || !registry.Has(session.ActiveBackend)
            || string.Equals(session.ActiveBackend, registry.DefaultName, StringComparison.OrdinalIgnoreCase);
        if (session.EffectiveContext is null && onDefault
            && (config.Llm.ContextSizeSource is ContextSizeSource.Configured or ContextSizeSource.Unresolved)
            && config.Llm.ContextSize > 0)
        {
            // An EXPLICITLY configured size seeds the session without a probe, and so does an
            // Unresolved one: startup resolution never ran (a host driving the loop directly),
            // so the config value is the only size this host has. A detection-overwritten
            // Llm.ContextSize (source Server) is a measurement of the DEFAULT backend at
            // startup — seeding a session from it would pass a stale number off as this
            // session's own measurement, so it probes (results are cached per endpoint and
            // model for CacheTtl, so sessions opened together share one probe).
            session.EffectiveContext = new EffectiveContext(
                config.Llm.ContextSize, config.Llm.ContextSizeSource, config.Llm.Endpoint.TrimEnd('/'),
                session.Model ?? NullIfEmpty(config.Llm.Model), null, null, _clock.GetUtcNow().UtcDateTime);
            return config.Llm.ContextSize;
        }
        if (session.EffectiveContext is { } stale)
            Invalidate(stale.Endpoint, stale.Model);
        var resolved = await ResolveForSessionAsync(session, registry, config, ct);
        return resolved.Size;
    }

    /// <summary>Lower-case wire name of a context source ("server" | "configured" | "unknown").</summary>
    public static string SourceName(ContextSizeSource source) => source.ToString().ToLowerInvariant();

    /// <param name="clock">Time source for cache expiry (injectable for tests).</param>
    /// <param name="handlerFactory">
    /// Optional factory for the <see cref="HttpMessageHandler"/> used to probe, following
    /// the same handler-injection style as the <see cref="ContextSizeDetector"/> tests.
    /// </param>
    public ContextResolver(TimeProvider? clock = null, Func<HttpMessageHandler>? handlerFactory = null)
    {
        _clock = clock ?? TimeProvider.System;
        _handlerFactory = handlerFactory;
    }

    /// <summary>
    /// Resolves the session's effective context (from cache when fresh) and assigns it to
    /// <see cref="SessionState.EffectiveContext"/>. Never throws on network errors: an
    /// unreachable backend yields Size 0 / <see cref="ContextSizeSource.Unknown"/> unless
    /// an explicit configured size provides the fallback.
    /// </summary>
    public async Task<EffectiveContext> ResolveForSessionAsync(
        SessionState session, BackendRegistry? registry, AppConfig config, CancellationToken ct = default)
    {
        var (backendName, isDefault, definition) = PickBackend(session, registry);
        var endpoint = (definition?.Endpoint is { Length: > 0 } ep ? ep : config.Llm.Endpoint).TrimEnd('/');
        var model = session.Model ?? definition?.DefaultModel;
        if (model is null && (registry is null || isDefault))
            model = NullIfEmpty(config.Llm.Model);

        var cacheKey = (endpoint, model);
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue(cacheKey, out var cached) && now - cached.CachedAtUtc < CacheTtl)
        {
            session.EffectiveContext = cached.Context;
            return cached.Context;
        }

        var context = await ProbeAsync(endpoint, model, backendName, definition, isDefault, registry, config, now, ct);
        _cache[cacheKey] = new CachedContext(context, now);
        session.EffectiveContext = context;
        return context;
    }

    /// <summary>Drops one cached probe result so the next resolve re-reads that server.</summary>
    public void Invalidate(string endpoint, string? model)
        => _cache.TryRemove((endpoint.TrimEnd('/'), model), out _);

    /// <summary>
    /// Picks the backend serving this session: the session's ActiveBackend when it names a
    /// known registry entry, else the registry default, else the bare config endpoint
    /// (no registry).
    /// </summary>
    private static (string Name, bool IsDefault, BackendDefinition? Definition) PickBackend(
        SessionState session, BackendRegistry? registry)
    {
        if (registry is null)
            return (BackendRegistry.DefaultBackendName, true, null);

        var name = !string.IsNullOrWhiteSpace(session.ActiveBackend) && registry.Has(session.ActiveBackend)
            ? session.ActiveBackend
            : registry.DefaultName;
        var isDefault = string.Equals(name, registry.DefaultName, StringComparison.OrdinalIgnoreCase);
        return (name, isDefault, registry.Get(name));
    }

    private static string? ResolveApiKey(
        string backendName, bool isDefault, BackendRegistry? registry, AppConfig config)
    {
        var key = registry?.GetKey(backendName);
        if (string.IsNullOrWhiteSpace(key) && (registry is null || isDefault))
            return config.Llm.ApiKey;
        return key;
    }

    private async Task<EffectiveContext> ProbeAsync(
        string endpoint, string? model, string backendName, BackendDefinition? definition,
        bool isDefault, BackendRegistry? registry, AppConfig config, DateTimeOffset now, CancellationToken ct)
    {
        var apiKey = ResolveApiKey(backendName, isDefault, registry, config);

        ContextSizeDetection? detection = null;
        try
        {
            var handler = _handlerFactory?.Invoke();
            if (handler is null && InferenceProbeGuard.IsBlocked(endpoint))
                throw new HttpRequestException("probe blocked"); // same as an unreachable server
            using var http = handler is null
                ? new HttpClient { Timeout = ProbeTimeout }
                : new HttpClient(handler) { Timeout = ProbeTimeout };
            if (!string.IsNullOrWhiteSpace(apiKey))
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            detection = await new ContextSizeDetector(http, endpoint).DetectAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The detector already swallows per-endpoint failures; anything reaching here
            // (bad handler, DNS on client creation) must still not break the session.
            Log.Debug($"Context probe failed for {endpoint} ({ex.GetType().Name})");
        }

        // The server's own answer wins; the backend's context_size is only the fallback
        // when the server reports nothing, never a cap on a measured value (see
        // ContextSizeResolver.CapForMeasured).
        var (capExplicit, capValue) = ContextSizeResolver.CapForMeasured(config.Llm, definition, isDefault || registry is null);
        var fallback = ContextSizeResolver.IsPlausible(definition?.ContextSize)
            ? definition!.ContextSize!.Value
            : 0;
        var (size, source) = detection?.ContextSize is { } server
            ? ContextSizeResolver.Resolve(server, capExplicit, capValue)
            : fallback is > 0
                ? (fallback, ContextSizeSource.Configured)
                : ContextSizeResolver.Resolve(null, capExplicit, capValue);

        return new EffectiveContext(
            size, source, endpoint, model, detection?.TotalSlots,
            detection?.BackendKind ?? ContextProbeRules.KindUnknown, now.UtcDateTime);
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed record CachedContext(EffectiveContext Context, DateTimeOffset CachedAtUtc);
}
