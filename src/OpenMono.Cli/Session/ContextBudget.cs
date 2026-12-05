using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// Output-aware context arithmetic shared by the checkpointer, the compactor and the
/// conversation loop. All numbers are tokens for the window that serves the session.
/// <list type="bullet">
/// <item><c>reserve = min(maxOutput, max(4096, ctx/8))</c> — room kept for the response.</item>
/// <item><c>budget = ctx − reserve − toolDefTokens</c> — room for the conversation itself.</item>
/// <item>checkpoint at <c>checkpoint_pct</c> (0.65) and compaction at <c>compact_pct</c> (0.80) of the budget.</item>
/// </list>
/// Thresholds returned here are in "forward estimate" units (conversation + tool
/// definitions), i.e. <c>toolDefTokens + pct × budget</c>, so they compare directly with the
/// payload estimate the loop computes and with the server-reported prompt_tokens.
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

    public static int Budget(int contextSize, int maxOutputTokens, int toolDefTokens)
        => Math.Max(0, contextSize - Reserve(contextSize, maxOutputTokens) - Math.Max(0, toolDefTokens));

    public static int CheckpointAt(int contextSize, int maxOutputTokens, int toolDefTokens, double checkpointPct)
        => Math.Max(0, toolDefTokens) + (int)(Budget(contextSize, maxOutputTokens, toolDefTokens) * checkpointPct);

    public static int CompactAt(int contextSize, int maxOutputTokens, int toolDefTokens, double compactPct)
        => Math.Max(0, toolDefTokens) + (int)(Budget(contextSize, maxOutputTokens, toolDefTokens) * compactPct);

    public static (int CheckpointAt, int CompactAt) Thresholds(int contextSize, AppConfig config, int toolDefTokens)
        => (CheckpointAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens, config.Context.CheckpointPctValue),
            CompactAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens, config.Context.CompactPctValue));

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
