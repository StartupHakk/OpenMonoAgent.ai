using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Acp;

/// <summary>
/// <c>GET|PUT /api/v1/context-thresholds</c>: read and change the checkpoint and compaction
/// thresholds of the running agent without a restart. Behind the same bearer-token, Host and
/// Origin checks as every other ACP route.
///
/// <para>PUT body: <c>{"checkpoint_pct": 90, "compact_pct": null, "reset": false, "session": "&lt;id&gt;"}</c>.
/// Only the fields present change. A value is a percentage (<c>90</c>, <c>"90%"</c>) or a fraction
/// (<c>0.9</c>); <c>null</c> or <c>"default"</c>/<c>"none"</c> resets that field; <c>"reset": true</c>
/// resets both. Validation is the CLI's: checkpoint 50–95%, cap 50–99%; nothing changes unless every
/// field passes. The change is written to the user preferences file (preferences.json) and held as a live value that
/// outranks environment variables (see <see cref="ContextThresholdsLive"/>); the running loop
/// switches at its next safe point. <c>session</c> (also accepted as a query parameter) selects the
/// window the trigger tokens are computed for and the stream that gets a <c>usage</c> event.</para>
/// </summary>
public static class AcpContextThresholdEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/context-thresholds", Get);
        app.MapPut("/api/v1/context-thresholds", Put);
    }

    private static IResult Get(HttpContext ctx, AppConfig config, AcpSessionStore store)
    {
        var session = ctx.Request.Query.TryGetValue("session", out var sid) ? store.TryGet(sid.ToString()) : null;
        return Results.Ok(Payload(config, session, ok: true, messages: []));
    }

    private static async Task<IResult> Put(HttpContext ctx, AppConfig config, AcpSessionStore store, CancellationToken ct)
    {
        JsonElement body;
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            body = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new { ok = false, error = "invalid_json", detail = ex.Message });
        }
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { ok = false, error = "invalid_body", detail = "expected a JSON object" });

        var sessionId = body.TryGetProperty("session", out var sEl) && sEl.ValueKind == JsonValueKind.String
            ? sEl.GetString()
            : ctx.Request.Query.TryGetValue("session", out var q) ? q.ToString() : null;
        var session = sessionId is null ? null : store.TryGet(sessionId);

        // Collect first, validate everything, then apply: a bad second field must not leave the first changed.
        var edits = new List<(string Name, string Raw)>();
        if (body.TryGetProperty("reset", out var r) && r.ValueKind == JsonValueKind.True)
        {
            edits.Add(("checkpoint", "default"));
            edits.Add(("compact", "default"));
        }
        foreach (var (field, name) in new[] { ("checkpoint_pct", "checkpoint"), ("compact_pct", "compact") })
        {
            if (!body.TryGetProperty(field, out var el)) continue;
            edits.RemoveAll(e => e.Name == name);
            var raw = el.ValueKind switch
            {
                JsonValueKind.Null => "default",
                JsonValueKind.Number => el.GetRawText(),
                JsonValueKind.String => el.GetString() ?? "default",
                _ => null,
            };
            if (raw is null)
                return Results.BadRequest(new { ok = false, error = "invalid_value", detail = $"{field} must be a number, a string or null" });
            edits.Add((name, raw));
        }
        if (edits.Count == 0)
            return Results.BadRequest(new { ok = false, error = "nothing_to_change", detail = "send checkpoint_pct, compact_pct or reset" });

        foreach (var (name, raw) in edits)
        {
            var key = ContextThresholdsConfig.KeyFor(name)!;
            if (!ContextThresholdsConfig.IsClearWord(raw) && !ContextThresholdsConfig.TryParse(key, raw, out _, out var error))
                return Results.BadRequest(new { ok = false, error = "out_of_range", detail = error, field = name == "checkpoint" ? "checkpoint_pct" : "compact_pct" });
        }

        var live = ContextThresholdsLive.For(config);
        var messages = new List<string>();
        foreach (var (name, raw) in edits)
        {
            var change = live.Set(name, raw);
            if (!change.Ok)
                return Results.Json(new { ok = false, error = "write_failed", detail = change.Error }, statusCode: StatusCodes.Status500InternalServerError);
            messages.AddRange(change.Messages);
        }

        var payload = Payload(config, session, ok: true, messages);
        if (session?.CurrentEventSink is { } sink)
            _ = sink("usage", UsageEvent(config, session));
        return Results.Ok(payload);
    }

    private static (int Window, int ToolDefs) WindowOf(AppConfig config, AcpSession? session)
        => session is null
            ? (config.Llm.ContextSize, 0)
            : (session.State.ContextSizeOr(config.Llm.ContextSize), session.State.Meta.ToolDefTokens);

    private static object Field(ThresholdValue v, double? shown, int min, int max, double? defaultPct)
        => new
        {
            percent = shown is { } f ? Math.Round(f * 100, 2) : (double?)null,
            fraction = shown,
            source = v.Kind,
            source_detail = v.Detail,
            valid = v.Valid,
            is_default = v.Kind == "default",
            min_percent = min,
            max_percent = max,
            default_percent = defaultPct is { } d ? Math.Round(d * 100, 2) : (double?)null,
        };

    internal static object Payload(AppConfig config, AcpSession? session, bool ok, IReadOnlyList<string> messages)
    {
        var (window, toolDefs) = WindowOf(config, session);
        var report = ContextThresholdsLive.For(config).Report(window, toolDefs);
        var s = report.State;
        return new
        {
            ok,
            checkpoint = Field(s.Checkpoint, s.CheckpointPct, ContextThresholdsConfig.CheckpointMinPct, ContextThresholdsConfig.CheckpointMaxPct, ContextConfig.DefaultCheckpointPct),
            compact = Field(s.Compact, s.CompactCap, ContextThresholdsConfig.CompactMinPct, ContextThresholdsConfig.CompactMaxPct, null),
            context_window = window,
            checkpoint_at_tokens = report.CheckpointAtTokens,
            compact_at_tokens = report.CompactAtTokens,
            applied = new { checkpoint_at_tokens = report.AppliedCheckpointAtTokens, compact_at_tokens = report.AppliedCompactAtTokens },
            pending_apply = report.PendingApply,
            settings_file = report.UserSettingsFile,
            warnings = report.Warnings,
            messages,
            precedence = new[] { "live", "env", "project", "user", "default" },
        };
    }

    /// <summary>The same <c>usage</c> event the turn runner emits, so the ring and trigger marks redraw.</summary>
    private static object UsageEvent(AppConfig config, AcpSession session)
    {
        var (window, toolDefs) = WindowOf(config, session);
        var (checkpointAt, compactAt) = ContextBudget.Thresholds(window, config, toolDefs);
        var tracker = session.State.Meta.TokenTracker;
        var effective = session.State.EffectiveContext;
        return new
        {
            input_tokens = tracker?.TotalPromptTokens ?? 0,
            output_tokens = tracker?.TotalCompletionTokens ?? 0,
            total_tokens = tracker?.TotalTokens ?? 0,
            context_tokens = tracker?.LastPromptTokens ?? 0,
            context_window = window,
            context_source = OpenMono.Utils.ContextResolver.SourceName(effective?.Source ?? ContextSizeSource.Unknown),
            checkpoint_at_tokens = checkpointAt,
            compact_at_tokens = compactAt,
            gen_tps = tracker?.LastGenTokensPerSecond ?? 0,
            avg_tps = tracker?.AvgGenTokensPerSecond ?? 0,
        };
    }
}
