using OpenMono.Config;
using OpenMono.Llm;

namespace OpenMono.Utils;

public static class ContextSizeResolver
{
    public const int MinimumPlausibleContextSize = ContextProbeRules.MinimumPlausibleContextSize;

    /// <summary>
    /// Shown when the server never reported a context size and the user never configured one.
    /// Used for both the startup warning and the end-of-turn error so the wording matches.
    /// </summary>
    public const string UnknownContextGuidance =
        "The inference server did not report its context size and none is configured, so no context-size " +
        "assumption was made (model calls are refused until this is resolved). Set it either way: " +
        "llm.context_size in settings.json, or the OPENMONO_CONTEXT_SIZE environment variable. " +
        "Restart afterwards so compaction/checkpointing thresholds use it.";

    public static bool IsPlausible(int? ctx) => ContextProbeRules.IsPlausible(ctx);

    /// <summary>
    /// Resolves the effective context size and where it came from. An explicitly configured
    /// value (llm.context_size / OPENMONO_CONTEXT_SIZE) is a CAP: with a server value the
    /// result is min(server, explicit) — source <see cref="ContextSizeSource.Server"/> when the
    /// server value is the smaller one, <see cref="ContextSizeSource.Configured"/> when the cap
    /// applies. With no server value the explicit value is used (Configured). When neither is
    /// available the result is <see cref="ContextSizeSource.Unknown"/> with size 0 — the
    /// built-in configuration default must never be applied silently.
    /// </summary>
    public static (int ContextSize, ContextSizeSource Source) Resolve(
        int? serverCtx, bool contextSizeExplicit, int configuredCtx)
    {
        int? cap = contextSizeExplicit && IsPlausible(configuredCtx) ? configuredCtx : null;
        if (IsPlausible(serverCtx))
        {
            var server = serverCtx!.Value;
            return cap is { } c && c < server
                ? (c, ContextSizeSource.Configured)
                : (server, ContextSizeSource.Server);
        }
        if (cap is { } only)
            return (only, ContextSizeSource.Configured);
        return (0, ContextSizeSource.Unknown);
    }

    /// <summary>
    /// The configured cap that applies to one backend. A backend's own <c>context_size</c>
    /// caps that backend (and is the fallback when its server reports nothing). Without
    /// one, only the default backend (or no registry at all) falls back to the process-wide
    /// <c>llm.context_size</c>; another backend is never clamped by a value that was set
    /// for the default one.
    /// </summary>
    public static (bool Explicit, int Configured) CapFor(LlmConfig llm, BackendDefinition? backend, bool isDefaultBackend)
    {
        if (IsPlausible(backend?.ContextSize))
            return (true, backend!.ContextSize!.Value);
        return isDefaultBackend ? (llm.ContextSizeExplicit, llm.ExplicitContextSizeForResolve) : (false, 0);
    }

    /// <summary>
    /// The cap for a backend whose server has just answered for this session: a
    /// backend's own <c>context_size</c> is a fallback for when the server reports
    /// nothing, never a cap — what the server reports IS what the slot actually
    /// serves, so a stale registry value must not clamp it. Only a process-wide
    /// <c>llm.context_size</c> explicitly configured for the default backend caps.
    /// </summary>
    public static (bool Explicit, int Configured) CapForMeasured(LlmConfig llm, BackendDefinition? backend, bool isDefaultBackend)
        => isDefaultBackend ? (llm.ContextSizeExplicit, llm.ExplicitContextSizeForResolve) : (false, 0);

    /// <summary>
    /// Applies a startup detection result to the LLM config and emits the matching warning.
    /// A null detection (server unreachable or the probe itself failed) is treated as "no
    /// server value" — with no explicit configuration the source becomes Unknown and the
    /// built-in ContextSize default is discarded, never applied silently.
    /// </summary>
    public static void ApplyDetection(ContextSizeDetection? detection, LlmConfig llm, Action<string>? warn = null)
    {
        if (llm.ContextSizeExplicit)
            llm.ConfiguredContextCap ??= llm.ContextSize;
        var configuredCtx = llm.ExplicitContextSizeForResolve;
        var (resolved, source) = Resolve(detection?.ContextSize, llm.ContextSizeExplicit, configuredCtx);
        llm.ContextSize = resolved;
        llm.ContextSizeSource = source;
        switch (source)
        {
            case ContextSizeSource.Server:
                Log.Info($"Context size {resolved} detected from server via {detection!.Source}"
                    + (detection.TotalSlots is > 1 ? $" (per slot; {detection.TotalSlots} slots)" : "")
                    + $"; backend kind {detection.BackendKind}"
                    + (detection.BuildInfo is { } build ? $" (build {build})" : ""));
                break;
            case ContextSizeSource.Configured when ContextSizeResolver.IsPlausible(detection?.ContextSize):
                Log.Info($"Context size {resolved} from the configured cap (server reports {detection!.ContextSize} via {detection.Source}"
                    + $"; backend kind {detection.BackendKind})");
                break;
            case ContextSizeSource.Configured:
                var cfgWarn = $"The inference server did not report its context size — using the configured ContextSize={configuredCtx}.";
                Log.Warn(cfgWarn);
                warn?.Invoke(cfgWarn);
                break;
            default:
                Log.Warn("Context size unknown: neither the server nor the configuration provides one.");
                warn?.Invoke(UnknownContextGuidance);
                break;
        }
    }
}
