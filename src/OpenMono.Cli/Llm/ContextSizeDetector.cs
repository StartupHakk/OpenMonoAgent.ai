using System.Text.Json;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// Outcome of a context-size probe: the per-slot context the backend advertises,
/// where it was found, and (when known) how many slots the backend exposes.
/// </summary>
public sealed record ContextSizeDetection(
    int? ContextSize,
    string? Source,
    int? TotalSlots,
    string BackendKind = ContextProbeRules.KindUnknown,
    string? BuildInfo = null);

/// <summary>
/// Probes an inference backend for the context size it actually serves, so compaction and
/// checkpointing thresholds follow the real server instead of a config default.
///
/// Probe order (first plausible value wins):
///   1. /props    default_generation_settings.n_ctx — PER-SLOT context on llama.cpp-style
///                  servers (the server splits --ctx-size across slots unless kv-unified), so
///                  it is used as-is and NEVER multiplied by total_slots.
///   2. /props    top-level n_ctx — Strata-style servers where every slot gets the full engine context.
///   3. /slots    minimum n_ctx across all slots — llama.cpp forks that only expose slots.
///   4. /health   max_context — Strata (every slot gets the full context).
///   5. /v1/models per-model context_length, max_model_len, meta.n_ctx, then meta.n_ctx_train
///                  (the trained maximum is a true last resort only).
///
/// Values below <see cref="ContextSizeResolver.MinimumPlausibleContextSize"/> are ignored.
/// The backend kind (<see cref="ContextProbeRules.Classify"/>) comes from <c>/props</c>
/// <c>build_info</c> and the <c>/health</c> shape; <c>/health</c> is only asked when the
/// earlier endpoints left the size or the kind open.
/// All requests use the caller's HttpClient (bearer key already configured there), so servers
/// that protect their management endpoints with the API key work too.
/// </summary>
public sealed class ContextSizeDetector
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public ContextSizeDetector(HttpClient http, string baseUrl)
    {
        _http = http;
        // Outbound requests only: a loopback endpoint goes through the container host alias.
        _baseUrl = LoopbackAlias.Apply(baseUrl.TrimEnd('/'));
    }

    public async Task<ContextSizeDetection> DetectAsync(CancellationToken ct = default)
    {
        int? totalSlots = null;
        int? ctx = null;
        string? source = null;
        string? buildInfo = null;
        var propsTopLevelOnly = false;

        try
        {
            var json = await _http.GetStringAsync($"{_baseUrl}/props", ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("total_slots", out var slotsEl)
                && slotsEl.TryGetInt32(out var slots))
            {
                totalSlots = slots;
            }

            buildInfo = ContextProbeRules.ReadBuildInfo(root);
            if (ContextProbeRules.TryReadPropsContext(root, out var propsCtx, out var propsSource))
            {
                ctx = propsCtx;
                source = propsSource;
                propsTopLevelOnly = propsSource == "props.n_ctx";
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"/props unavailable ({ex.GetType().Name})");
        }

        if (ctx is null)
        {
            (ctx, source) = await DetectFromSlotsAsync(ct);
        }

        var healthMaxContext = false;
        var kind = ContextProbeRules.Classify(buildInfo, propsTopLevelOnly, healthMaxContext: false);
        if (ctx is null || kind == ContextProbeRules.KindUnknown)
        {
            var health = await DetectFromHealthAsync(ct);
            if (health is not null)
            {
                healthMaxContext = true;
                if (ctx is null)
                {
                    ctx = health;
                    source = "health.max_context";
                }
            }
            kind = ContextProbeRules.Classify(buildInfo, propsTopLevelOnly, healthMaxContext);
        }

        if (ctx is null)
        {
            (ctx, source) = await DetectFromModelsAsync(ct);
        }

        return new ContextSizeDetection(ctx, source, totalSlots, kind, buildInfo);
    }

    /// <summary>
    /// Per-slot context windows from <c>/slots</c> with the slot's model field when present
    /// (for per-model rows). When the backend has no <c>/slots</c>, falls back to the single
    /// <see cref="DetectAsync"/> value with no model, so every backend kind follows one rule.
    /// </summary>
    public async Task<IReadOnlyList<(string? Model, int NCtx)>> DetectSlotWindowsAsync(CancellationToken ct = default)
    {
        var results = new List<(string? Model, int NCtx)>();
        try
        {
            var json = await _http.GetStringAsync($"{_baseUrl}/slots", ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var slot in doc.RootElement.EnumerateArray())
                {
                    if (slot.ValueKind != JsonValueKind.Object) continue;
                    if (!slot.TryGetProperty("n_ctx", out var nCtx)
                        || !nCtx.TryGetInt32(out var slotCtx)
                        || !ContextSizeResolver.IsPlausible(slotCtx))
                        continue;
                    string? model = null;
                    foreach (var field in new[] { "model", "model_path", "model_alias" })
                    {
                        if (slot.TryGetProperty(field, out var mEl)
                            && mEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(mEl.GetString()))
                        {
                            model = mEl.GetString();
                            break;
                        }
                    }
                    results.Add((model, slotCtx));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"/slots unavailable ({ex.GetType().Name})");
        }

        if (results.Count > 0) return results;

        var detection = await DetectAsync(ct);
        if (detection.ContextSize is { } single)
            results.Add((null, single));
        return results;
    }

    private async Task<int?> DetectFromHealthAsync(CancellationToken ct)
    {
        try
        {
            var json = await _http.GetStringAsync($"{_baseUrl}/health", ct);
            using var doc = JsonDocument.Parse(json);
            return ContextProbeRules.TryReadHealthContext(doc.RootElement, out var healthCtx) ? healthCtx : null;
        }
        catch (Exception ex)
        {
            Log.Debug($"/health unavailable ({ex.GetType().Name})");
            return null;
        }
    }

    private async Task<(int? Ctx, string? Source)> DetectFromSlotsAsync(CancellationToken ct)
    {
        try
        {
            var json = await _http.GetStringAsync($"{_baseUrl}/slots", ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return (null, null);

            int? min = null;
            foreach (var slot in doc.RootElement.EnumerateArray())
            {
                if (slot.ValueKind != JsonValueKind.Object) continue;
                if (slot.TryGetProperty("n_ctx", out var nCtx)
                    && nCtx.TryGetInt32(out var ctx)
                    && ContextSizeResolver.IsPlausible(ctx))
                {
                    min = min is null ? ctx : Math.Min(min.Value, ctx);
                }
            }

            if (min is not null)
                return (min, "slots.n_ctx");
        }
        catch (Exception ex)
        {
            Log.Debug($"/slots unavailable ({ex.GetType().Name})");
        }

        return (null, null);
    }

    private async Task<(int? Ctx, string? Source)> DetectFromModelsAsync(CancellationToken ct)
    {
        // Ordered last-resort fields — most authoritative (served limit) first.
        string[][] fieldPaths =
        [
            ["context_length"],
            ["max_model_len"],
            ["meta", "n_ctx"],
            ["meta", "n_ctx_train"],
        ];

        try
        {
            var json = await _http.GetStringAsync($"{_baseUrl}/v1/models", ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
                return (null, null);

            foreach (var path in fieldPaths)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (!TryNavigate(item, path, out var value)) continue;
                    if (value.ValueKind != JsonValueKind.Number) continue;
                    if (!value.TryGetInt32(out var ctx) || !ContextSizeResolver.IsPlausible(ctx)) continue;
                    return (ctx, $"models.{string.Join(".", path)}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"/v1/models unavailable ({ex.GetType().Name})");
        }

        return (null, null);
    }

    private static bool TryNavigate(JsonElement root, string[] path, out JsonElement value)
    {
        value = root;
        foreach (var key in path)
        {
            if (value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty(key, out value))
                return false;
        }
        return true;
    }
}
