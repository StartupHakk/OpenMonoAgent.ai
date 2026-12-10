using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Acp;

/// <summary>
/// On session create/resume, aligns the session's context window and model with
/// the backend it actually runs on: probes the backend's <c>/props</c> for the
/// advertised context window and <c>/v1/models</c> for the advertised model ids,
/// then adopts what the server reports. Best-effort — an unreachable backend
/// leaves the persisted state untouched.
/// </summary>
public static class SessionBackendSync
{
    /// <summary>
    /// The model a session should use on a backend it is switching to: the backend's
    /// <c>default_model</c> when the server serves it, else the first model the server
    /// advertises, else <c>default_model</c> as configured (null when none). Never the
    /// previous backend's model.
    /// </summary>
    public static async Task<string?> PickServedModelAsync(
        string endpoint, string? key, string? defaultModel, CancellationToken ct,
        Func<string, string?, CancellationToken, Task<IReadOnlyList<string>>>? probeModels = null)
    {
        probeModels ??= ModelCatalog.FetchAsync;
        try
        {
            var models = await probeModels(endpoint, key, ct);
            if (models.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(defaultModel)
                    && models.Any(m => string.Equals(m, defaultModel, StringComparison.OrdinalIgnoreCase)))
                    return defaultModel;
                return models[0];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug($"[SESSION] model probe of {endpoint} failed ({ex.GetType().Name})");
        }
        return string.IsNullOrWhiteSpace(defaultModel) ? null : defaultModel;
    }

    public static async Task<bool> SyncAsync(
        SessionState state,
        AppConfig config,
        BackendRegistry? backends,
        CancellationToken ct,
        Func<string, string?, CancellationToken, Task<ServerReasoningInfo?>>? probeProps = null,
        Func<string, string?, CancellationToken, Task<IReadOnlyList<string>>>? probeModels = null)
    {
        probeProps ??= ReasoningCapabilityCache.ProbeAsync;
        probeModels ??= ModelCatalog.FetchAsync;

        string? endpoint = backends?.ResolveEndpoint(state.ActiveBackend);
        var key = config.Llm.ApiKey;
        if (backends is not null && !string.IsNullOrWhiteSpace(endpoint))
        {
            var name = string.IsNullOrWhiteSpace(state.ActiveBackend)
                ? backends.DefaultName
                : state.ActiveBackend;
            key = backends.GetKey(name);
        }
        if (string.IsNullOrWhiteSpace(endpoint))
            endpoint = config.Llm.Endpoint;

        var changed = false;
        ServerReasoningInfo? probed = null;

        try
        {
            var props = await probeProps(endpoint, key, ct);
            if (props is not null)
            {
                probed = props;
                if (props.ContextWindow is > 0)
                {
                    // A fresh measurement of the window this backend serves right now. It
                    // feeds the same per-session EffectiveContext the switch pipeline uses
                    // (the server's answer wins; the backend's context_size is only the
                    // fallback when the server reports nothing), and flags a reconcile so the
                    // loop compares it with the window the session last ran with and folds
                    // history before the next request when it shrank. Never a stored value.
                    var activeName = string.IsNullOrWhiteSpace(state.ActiveBackend) ? backends?.DefaultName : state.ActiveBackend;
                    var (capExplicit, capValue) = ContextSizeResolver.CapForMeasured(
                        config.Llm,
                        activeName is null ? null : backends?.Get(activeName),
                        backends is null || string.Equals(activeName, backends.DefaultName, StringComparison.OrdinalIgnoreCase));
                    var (size, source) = ContextSizeResolver.Resolve(props.ContextWindow, capExplicit, capValue);
                    var ep = endpoint.TrimEnd('/');
                    var prev = state.EffectiveContext;
                    if (size > 0 && (prev is null || prev.Size != size || prev.Source != source
                        || !string.Equals(prev.Endpoint, ep, StringComparison.OrdinalIgnoreCase)))
                    {
                        state.EffectiveContext = new EffectiveContext(
                            size, source, ep, state.Model, null, prev?.BackendKind, DateTime.UtcNow);
                        state.Meta.WindowReconcilePending = true;
                        changed = true;
                    }
                }

                config.Capabilities.Set(endpoint, state.Model, props);
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[SESSION] {state.Id}: props probe failed ({ex.GetType().Name}) — keeping persisted state");
        }

        try
        {
            var models = await probeModels(endpoint, key, ct);
            if (models.Count > 0)
            {
                var current = state.Model;
                var matches = !string.IsNullOrWhiteSpace(current)
                    && models.Any(m => string.Equals(m, current, StringComparison.OrdinalIgnoreCase));
                if (!matches)
                {
                    var defaultModel = backends is null
                        ? null
                        : backends.Get(string.IsNullOrWhiteSpace(state.ActiveBackend)
                            ? backends.DefaultName
                            : state.ActiveBackend)?.DefaultModel;
                    var adopted = !string.IsNullOrWhiteSpace(defaultModel)
                        && models.Any(m => string.Equals(m, defaultModel, StringComparison.OrdinalIgnoreCase))
                        ? defaultModel
                        : models[0];
                    Log.Info($"[SESSION] {state.Id}: adopted backend model '{adopted}' (was '{current}')");
                    state.Model = adopted;
                    if (state.EffectiveContext is { } eff)
                        state.EffectiveContext = eff with { Model = adopted };
                    changed = true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[SESSION] {state.Id}: model probe failed ({ex.GetType().Name}) — keeping persisted state");
        }

        // The probe was stored under the model name at probe time; if the models
        // block adopted a different model, re-key the entry so it is found.
        if (probed is not null)
            config.Capabilities.Set(endpoint, state.Model, probed);

        return changed;
    }
}