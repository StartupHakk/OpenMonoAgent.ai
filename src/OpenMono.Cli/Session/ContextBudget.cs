using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// Output-aware context arithmetic shared by the checkpointer, the compactor and the
/// conversation loop. All numbers are tokens for the window that serves the session.
/// <list type="bullet">
/// <item><c>headroom = min(4096, ctx/2)</c> — room every trigger leaves free for the reply and
/// for the checkpoint/summary call's own output. The per-request <c>max_tokens</c> is clamped to
/// what is left of the window (<see cref="ClampMaxTokens"/>), so a larger configured maximum
/// output does not need to be reserved up front.</item>
/// <item><c>toolBuffer = min(one maximum inline tool result, ctx/8)</c> — the artifact threshold
/// (<see cref="ArtifactStore.DefaultLargeOutputThreshold"/> chars) in tokens; anything larger is
/// spilled to an artifact, so one more tool result can always land after the trigger.</item>
/// <item>compaction at <c>ctx − headroom − toolBuffer</c> (never below half the window); the
/// optional <c>context.compact_pct</c> only caps it lower. No percentage applies by default.</item>
/// <item>checkpoint at <c>checkpoint_pct × ctx</c>, always at least a gap below compaction so
/// it fires first.</item>
/// </list>
/// The thresholds are in "forward estimate" units (conversation + tool definitions), so they
/// compare directly with the payload estimate the loop computes, with the server-reported
/// prompt_tokens and with the context gauge.
/// </summary>
public static class ContextBudget
{
    public const int MinReserve = 4096;
    public const int SummaryOutputReserve = 4096;
    public const int MinMaxTokens = 1024;
    public const int MinCheckpointGap = 1024;

    public static int Reserve(int contextSize, int maxOutputTokens)
    {
        var floor = Math.Max(MinReserve, contextSize / 8);
        return maxOutputTokens > 0 ? Math.Min(maxOutputTokens, floor) : floor;
    }

    /// <summary>
    /// Tokens kept free above both triggers for the reply and the summary call's output;
    /// never more than half the window so small windows still work.
    /// </summary>
    /// <param name="maxOutputTokens">Unused: <c>max_tokens</c> is clamped per request to what is left of the window.</param>
    public static int Headroom(int contextSize, int maxOutputTokens)
        => contextSize <= 0 ? 0 : Math.Min(SummaryOutputReserve, contextSize / 2);

    /// <summary>
    /// Room for one more maximum-size inline tool result: the artifact threshold in tokens
    /// (same estimator as the loop), at most an eighth of the window.
    /// </summary>
    public static int ToolResultBuffer(int contextSize)
        => contextSize <= 0
            ? 0
            : Math.Min(TokenEstimator.EstimateForChars(ArtifactStore.DefaultLargeOutputThreshold), contextSize / 8);

    /// <summary>Highest prompt size either trigger may use: <c>ctx − headroom − toolBuffer</c>, at least half the window.</summary>
    public static int Ceiling(int contextSize, int maxOutputTokens)
        => contextSize <= 0
            ? 0
            : Math.Max(contextSize / 2, contextSize - Headroom(contextSize, maxOutputTokens) - ToolResultBuffer(contextSize));

    public static int Budget(int contextSize, int maxOutputTokens, int toolDefTokens)
        => Math.Max(0, contextSize - Reserve(contextSize, maxOutputTokens) - Math.Max(0, toolDefTokens));

    /// <param name="toolDefTokens">Unused: tool definitions are part of the measured prompt, like on the gauge.</param>
    /// <param name="compactPctCap">Optional cap as a share of the window; null = no percentage cap.</param>
    public static int CompactAt(int contextSize, int maxOutputTokens, int toolDefTokens, double? compactPctCap = null)
    {
        var ceiling = Ceiling(contextSize, maxOutputTokens);
        return compactPctCap is > 0 and < 1 ? Math.Min(ceiling, Math.Max(1, Share(contextSize, compactPctCap.Value))) : ceiling;
    }

    /// <summary>
    /// Checkpoint trigger: <c>checkpoint_pct × ctx</c>, pulled down to leave a gap
    /// (<c>max(1024, ctx/64)</c>, at most a quarter of compaction) below compaction.
    /// </summary>
    /// <param name="toolDefTokens">Unused: tool definitions are part of the measured prompt, like on the gauge.</param>
    public static int CheckpointAt(int contextSize, int maxOutputTokens, int toolDefTokens, double checkpointPct,
        double? compactPctCap = null)
    {
        var compactAt = CompactAt(contextSize, maxOutputTokens, toolDefTokens, compactPctCap);
        var gap = Math.Min(Math.Max(MinCheckpointGap, contextSize / 64), compactAt / 4);
        return Math.Max(1, Math.Min(Share(contextSize, checkpointPct), compactAt - gap));
    }

    /// <summary>
    /// The triggers to show on a gauge: from the thresholds as they are now, including a change
    /// the loop has not reached a safe point for yet (see <see cref="ContextThresholdsLive"/>).
    /// </summary>
    public static (int CheckpointAt, int CompactAt) Thresholds(int contextSize, AppConfig config, int toolDefTokens)
    {
        var state = ContextThresholdsLive.For(config).Pending;
        return (CheckpointAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens, state.CheckpointPct, state.CompactCap),
            CompactAt(contextSize, config.Llm.MaxOutputTokens, toolDefTokens, state.CompactCap));
    }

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
