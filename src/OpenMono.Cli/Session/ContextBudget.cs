using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// Output-aware context arithmetic shared by the checkpointer, the compactor and the
/// conversation loop. All numbers are tokens for the window that serves the session.
/// <list type="bullet">
/// <item><c>reserve = min(maxOutput, max(4096, ctx/8))</c> — room kept for the response.</item>
/// <item><c>headroom = min(max(reserve, 4096), ctx/2)</c> — room every trigger leaves free for
/// the reply and for the checkpoint/summary call's own output.</item>
/// <item>compaction at <c>min(compact_pct × ctx, ctx − headroom)</c>.</item>
/// <item>checkpoint at <c>checkpoint_pct × ctx</c>; when the headroom clamp moved compaction,
/// the checkpoint moves down with it in proportion, so it still fires first.</item>
/// </list>
/// The percentages are shares of the whole window — the same denominator as the context
/// gauge — and the thresholds are in "forward estimate" units (conversation + tool
/// definitions), so they compare directly with the payload estimate the loop computes and
/// with the server-reported prompt_tokens.
/// </summary>
public static class ContextBudget
{
    public const int MinReserve = 4096;
    public const int SummaryOutputReserve = 4096;
    public const int MinMaxTokens = 1024;

    public static int Reserve(int contextSize, int maxOutputTokens)
    {
        var floor = Math.Max(MinReserve, contextSize / 8);
        return maxOutputTokens > 0 ? Math.Min(maxOutputTokens, floor) : floor;
    }

    /// <summary>
    /// Tokens kept free above both triggers: the response reserve, never less than the
    /// summary call's output, and never more than half the window so small windows still work.
    /// </summary>
    public static int Headroom(int contextSize, int maxOutputTokens)
        => contextSize <= 0
            ? 0
            : Math.Min(Math.Max(Reserve(contextSize, maxOutputTokens), SummaryOutputReserve), contextSize / 2);

    /// <summary>Highest prompt size either trigger may use: <c>ctx − headroom</c>.</summary>
    public static int Ceiling(int contextSize, int maxOutputTokens)
        => Math.Max(0, contextSize - Headroom(contextSize, maxOutputTokens));

    public static int Budget(int contextSize, int maxOutputTokens, int toolDefTokens)
        => Math.Max(0, contextSize - Reserve(contextSize, maxOutputTokens) - Math.Max(0, toolDefTokens));

    /// <param name="toolDefTokens">Unused: tool definitions are part of the measured prompt, like on the gauge.</param>
    public static int CompactAt(int contextSize, int maxOutputTokens, int toolDefTokens, double compactPct)
        => Math.Min(Share(contextSize, compactPct), Ceiling(contextSize, maxOutputTokens));

    /// <param name="toolDefTokens">Unused: tool definitions are part of the measured prompt, like on the gauge.</param>
    /// <param name="compactPct">Compaction share, so a clamped compaction drags the checkpoint down with it.</param>
    public static int CheckpointAt(int contextSize, int maxOutputTokens, int toolDefTokens, double checkpointPct,
        double compactPct = ContextConfig.DefaultCompactPct)
    {
        var compactAt = CompactAt(contextSize, maxOutputTokens, toolDefTokens, compactPct);
        var at = Share(contextSize, checkpointPct);
        if (compactAt < Share(contextSize, compactPct) && checkpointPct < compactPct)
            at = Math.Min(at, (int)(compactAt * (checkpointPct / compactPct)));
        return Math.Min(at, compactAt);
    }

    public static (int CheckpointAt, int CompactAt) Thresholds(int contextSize, AppConfig config, int toolDefTokens)
        => (CheckpointAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens,
                config.Context.CheckpointPctValue, config.Context.CompactPctValue),
            CompactAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens, config.Context.CompactPctValue));

    private static int Share(int contextSize, double pct) => Math.Max(0, (int)(contextSize * pct));

    /// <summary>
    /// max_tokens for one request: never more than what is left of the window after the
    /// prompt, never below <see cref="MinMaxTokens"/>, never above the configured maximum.
    /// </summary>
    public static int ClampMaxTokens(int contextSize, int estimatedPromptTokens, int configuredMaxTokens)
    {
        if (contextSize <= 0) return configuredMaxTokens;
        var left = contextSize - Math.Max(0, estimatedPromptTokens);
        var clamped = configuredMaxTokens > 0 ? Math.Min(configuredMaxTokens, left) : left;
        return Math.Max(MinMaxTokens, clamped);
    }

    /// <summary>Token budget for a summary request: 80% of the window and always 4096 left for the summary itself.</summary>
    public static int SummaryBudget(int contextSize)
        => Math.Max(0, Math.Min((int)(contextSize * 0.80), contextSize - SummaryOutputReserve));

    /// <summary>Estimated tokens of the tool definitions sent with each request.</summary>
    public static int ToolDefTokens(JsonElement? tools)
        => tools is { ValueKind: JsonValueKind.Array } t ? t.GetRawText().Length / 4 : 0;

    /// <summary>
    /// Forward estimate that prefers the server's own count: when the last response's
    /// prompt_tokens was measured on a prefix of the current history (no message removed or
    /// rewritten since), use it plus an estimate of only the messages added afterwards;
    /// otherwise fall back to the chars/4 estimate.
    /// </summary>
    public static int PreferReported(int charEstimate, PromptSnapshot? snapshot, SessionState session)
    {
        if (snapshot is null || snapshot.PromptTokens <= 0) return charEstimate;
        if (snapshot.CheckpointCount != session.Checkpoints.Count) return charEstimate;
        if (snapshot.MessageCount > session.Messages.Count) return charEstimate;
        if (snapshot.MessageCount > 0
            && !ReferenceEquals(session.Messages[snapshot.MessageCount - 1], snapshot.LastMessage))
            return charEstimate;

        var added = session.Messages.Skip(snapshot.MessageCount).ToList();
        return snapshot.PromptTokens + (added.Count == 0 ? 0 : TokenEstimator.EstimateMessages(added));
    }
}

/// <summary>
/// The server-reported prompt size of the last request and the history it was measured on
/// (message count, last message instance, checkpoint count).
/// </summary>
public sealed record PromptSnapshot(int PromptTokens, int MessageCount, Message? LastMessage, int CheckpointCount);
