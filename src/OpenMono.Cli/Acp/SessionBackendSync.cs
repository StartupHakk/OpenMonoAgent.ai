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
                    if (config.Llm.ContextSizeExplicit)
                    {
                        // An explicit llm.context_size always wins; the session
                        // stops tracking the server's window.
                        if (state.Meta.ContextWindow is not null)
                        {
                            state.Meta.ContextWindow = null;
                            changed = true;
                        }
                    }
                    else
                    {
                        var newCtx = ContextSizeResolver.ResolveContextSize(
                            props.ContextWindow, config.Llm.ContextSize);
                        if (state.Meta.ContextWindow != newCtx)
                        {
                            state.Meta.ContextWindow = newCtx;
                            changed = true;
                        }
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