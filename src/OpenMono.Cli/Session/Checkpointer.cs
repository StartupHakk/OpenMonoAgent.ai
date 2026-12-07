using System.Text;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Session;

public sealed class Checkpointer
{
    private readonly ILlmClient _llm;
    private readonly Func<int> _contextSizeProvider;

    private const int KeepRecentTurns = 4;
    private const int KeepRecentGroups = 3;

    /// <summary>
    /// Source of max_output_tokens and the context.* percentages. Null = defaults
    /// (16384 max output, checkpoint at 85% of the window, below the compaction trigger).
    /// </summary>
    public AppConfig? Config { get; init; }

    private int MaxOutputTokens => Config?.Llm.MaxOutputTokens ?? 16384;
    private double CheckpointPct => Config?.Context.CheckpointPctValue ?? ContextConfig.DefaultCheckpointPct;
    private double? CompactPct => Config?.Context.CompactPctCap;

    /// <summary>Absolute checkpoint threshold (forward-estimate tokens) for the current window.</summary>
    public int CheckpointThreshold(int toolDefTokens = 0)
        => ContextBudget.CheckpointAt(ContextSize, MaxOutputTokens, toolDefTokens, CheckpointPct, CompactPct);

    public Checkpointer(ILlmClient llm, int contextSize)
        : this(llm, () => contextSize)
    {
    }

    public Checkpointer(ILlmClient llm, Func<int> contextSizeProvider)
    {
        _llm = llm;
        _contextSizeProvider = contextSizeProvider;
    }

    /// <summary>Current resolved context size — re-read per call so a later re-detection is honored.</summary>
    private int ContextSize => _contextSizeProvider();

    /// <param name="lastPromptTokens">Forward estimate (conversation + tool definitions), or 0 to estimate the window.</param>
    /// <param name="toolDefTokens">Tool-definition tokens included in <paramref name="lastPromptTokens"/>.</param>
    public bool NeedsCheckpoint(SessionState session, int lastPromptTokens = 0, int toolDefTokens = 0)
    {
        if (!HasCompressibleContent(session))
            return false;

        int tokens;
        if (lastPromptTokens > 0)
        {
            tokens = lastPromptTokens;
        }
        else
        {
            var effective = BuildContextWindow(session);
            tokens = TokenEstimator.EstimateMessages(effective);
            toolDefTokens = 0;
        }
        return tokens > CheckpointThreshold(toolDefTokens);
    }

    public bool HasCompressibleContent(SessionState session)
        => FindCutoff(session) is not null;

    private int MinFoldTokens => (int)(ContextSize * 0.02);

    /// <summary>
    /// Share of the window a checkpoint folds down to. Keeping a fixed number of recent turns
    /// verbatim lets the kept set grow with the turns: once a few recent turns fill most of the
    /// window, each checkpoint frees only the oldest turn and the next one fires a turn later.
    /// Folding down to a target fill instead keeps as many recent turns verbatim as fit under it.
    /// </summary>
    public const double FoldTargetPct = 0.60;

    /// <summary>Forward-estimate tokens a checkpoint aims to leave: 60% of the window, at most ¾ of the checkpoint trigger.</summary>
    public int FoldTarget(int toolDefTokens = 0)
    {
        var at = CheckpointThreshold(toolDefTokens);
        return Math.Max(1, Math.Min((int)(ContextSize * FoldTargetPct), at * 3 / 4));
    }

    private record struct CutoffPlan(int Cutoff, int[] Pinned);

    /// <summary>Maps a message estimate to the forward estimate: <c>messages × Factor + Fixed</c> (tool definitions, server ratio).</summary>
    private readonly record struct EstimateScale(double Factor, int Fixed)
    {
        public static readonly EstimateScale Identity = new(1.0, 0);
    }

    private static EstimateScale ScaleFor(SessionState session, int forwardEstimate, int toolDefTokens)
    {
        if (forwardEstimate <= 0) return EstimateScale.Identity;
        var fixedTokens = Math.Max(0, toolDefTokens);
        var messages = TokenEstimator.EstimateMessages(BuildWindow(session));
        if (messages <= 0) return new EstimateScale(1.0, fixedTokens);
        var factor = Math.Clamp((double)(forwardEstimate - fixedTokens) / messages, 1.0, 4.0);
        return new EstimateScale(factor, fixedTokens);
    }

    /// <summary>Room the new (merged) summary is expected to take: the previous one plus 1K, between 1K and the summary output cap.</summary>
    private static int SummaryAllowance(SessionState session)
    {
        var previous = session.Checkpoints.LastOrDefault()?.Summary;
        var previousTokens = previous is null ? 0 : TokenEstimator.EstimateForChars(previous.Length);
        return Math.Min(ContextBudget.SummaryOutputReserve, Math.Max(1024, previousTokens + 1024));
    }

    /// <summary>Estimated forward size of the window <paramref name="plan"/> would leave (mirrors <see cref="BuildWindow"/>).</summary>
    private static int PostFoldEstimate(SessionState session, CutoffPlan plan, EstimateScale scale)
    {
        var messages = session.Messages;
        var tokens = SummaryAllowance(session) + 48; // + the checkpoint header and acknowledgement
        foreach (var m in messages)
            if (m.Role == MessageRole.System) tokens += TokenEstimator.EstimateMessage(m);
        foreach (var i in plan.Pinned)
            if (i >= 0 && i < messages.Count) tokens += TokenEstimator.EstimateMessage(messages[i]);
        for (var i = plan.Cutoff; i < messages.Count; i++)
            tokens += TokenEstimator.EstimateMessage(messages[i]);
        return (int)(tokens * scale.Factor) + scale.Fixed;
    }

    private CutoffPlan? FindCutoff(SessionState session)
        => FindCutoff(session, EstimateScale.Identity, toolDefTokens: 0);

    /// <summary>
    /// The fold to make: the recent-turns fold that keeps the most turns verbatim while leaving at
    /// most <see cref="FoldTarget"/>; when no recent-turns fold gets there, whichever of the
    /// smallest recent-turns fold and the in-turn fold leaves less.
    /// </summary>
    private CutoffPlan? FindCutoff(SessionState session, EstimateScale scale, int toolDefTokens)
    {
        var target = FoldTarget(toolDefTokens);
        var recent = FindRecentTurnCutoff(session, target, scale);
        if (recent is { } r && PostFoldEstimate(session, r, scale) <= target) return recent;

        var inTurn = FindInTurnCutoff(session, target, scale);
        if (recent is null) return inTurn;
        if (inTurn is null) return recent;
        return PostFoldEstimate(session, inTurn.Value, scale) < PostFoldEstimate(session, recent.Value, scale) ? inTurn : recent;
    }

    private CutoffPlan? FindRecentTurnCutoff(SessionState session, int target, EstimateScale scale)
    {
        var prevCutoff = session.CheckpointCutoffIndex;
        CutoffPlan? best = null;
        for (var keep = KeepRecentTurns; keep >= 1; keep--)
        {
            var candidate = FindRecentStartIndex(session.Messages, keep);
            if (candidate <= prevCutoff) continue;
            if (best is { } b && b.Cutoff == candidate) continue;

            var foldable = session.Messages
                .Skip(prevCutoff)
                .Take(candidate - prevCutoff)
                .Where(m => m.Role != MessageRole.System)
                .ToList();
            if (foldable.Count == 0) continue;
            if (TokenEstimate.EstimatePayload(foldable) < MinFoldTokens) continue;

            var plan = new CutoffPlan(candidate, Array.Empty<int>());
            best = plan;
            if (PostFoldEstimate(session, plan, scale) <= target) return plan;
        }
        return best;
    }

    /// <summary>
    /// A user message inside the in-flight turn that stays verbatim across an in-turn fold: the
    /// task, mid-turn input and mode notices. Harness steering notes are folded like the rest —
    /// pinning every one of them would grow the kept set for as long as the turn runs.
    /// </summary>
    private static bool IsPinnedInTurn(Message m)
        => m.Role == MessageRole.User && !m.IsInternal && !InternalNotices.LooksLikeSystemNote(m.Content);

    /// <summary>
    /// Folds messages inside the in-flight turn (one user message followed by many
    /// assistant/tool messages). The recent-turns path cannot fold anything there, so a
    /// long turn would grow unbounded until the next user message.
    /// </summary>
    private CutoffPlan? FindInTurnCutoff(SessionState session, int target, EstimateScale scale)
    {
        var prevCutoff = session.CheckpointCutoffIndex;
        var messages = session.Messages;

        // The in-flight turn starts after the previous turn's final answer: the first
        // Assistant message with no tool calls following the last Assistant message.
        var turnStart = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != MessageRole.Assistant) continue;
            if (messages[i].ToolCalls is not { Count: > 0 })
            {
                turnStart = i + 1;
                break;
            }
        }
        if (turnStart < 0)
        {
            // No completed final answer yet — the turn starts after the leading System messages.
            turnStart = 0;
            while (turnStart < messages.Count && messages[turnStart].Role == MessageRole.System)
                turnStart++;
        }
        if (turnStart >= messages.Count) return null;

        // Exchange groups: each Assistant message begins a group extending over the Tool
        // messages directly following it. The message at the cutoff is always an Assistant.
        var groupStarts = new List<int>();
        for (var i = turnStart; i < messages.Count; i++)
        {
            if (messages[i].Role == MessageRole.Assistant)
                groupStarts.Add(i);
        }
        if (groupStarts.Count < KeepRecentGroups + 1) return null;

        var pendingIndex = FindEarliestUnansweredToolCallIndex(messages);
        CutoffPlan? best = null;
        for (var keep = KeepRecentGroups; keep >= 1; keep--)
        {
            var cutoff = groupStarts[groupStarts.Count - keep];
            // Never fold past a pending tool call: resolving it later needs the message in history.
            if (pendingIndex is int p && cutoff > p)
                cutoff = groupStarts.Where(g => g <= p).Last();
            if (cutoff <= prevCutoff) continue;
            if (best is { } b && b.Cutoff == cutoff) continue;

            // User messages inside the in-flight turn (the task, mid-turn input, mode notices)
            // are pinned verbatim — they must survive the fold.
            var pinned = new List<int>();
            for (var i = turnStart; i < cutoff; i++)
                if (IsPinnedInTurn(messages[i])) pinned.Add(i);
            var pinnedSet = pinned.ToHashSet();

            var foldable = new List<Message>();
            for (var i = prevCutoff; i < cutoff; i++)
            {
                if (messages[i].Role == MessageRole.System) continue;
                if (pinnedSet.Contains(i)) continue;
                foldable.Add(messages[i]);
            }

            if (foldable.Count == 0) continue;
            if (TokenEstimate.EstimatePayload(foldable) < MinFoldTokens) continue;

            var plan = new CutoffPlan(cutoff, pinned.ToArray());
            best = plan;
            if (PostFoldEstimate(session, plan, scale) <= target) return plan;
        }
        return best;
    }

    /// <param name="forwardEstimate">The loop's forward estimate for the current window (0 = unknown); sizes the fold.</param>
    /// <param name="toolDefTokens">Tool-definition tokens included in <paramref name="forwardEstimate"/>.</param>
    public async Task<CheckpointEntry> CreateCheckpointAsync(SessionState session, CancellationToken ct,
        int forwardEstimate = 0, int toolDefTokens = 0)
    {
        var prevCutoff = session.CheckpointCutoffIndex;

        var plan = FindCutoff(session, ScaleFor(session, forwardEstimate, toolDefTokens), toolDefTokens);

        if (plan is null || plan.Value.Cutoff <= prevCutoff)
            throw new InvalidOperationException(
                "Nothing to compress: all messages are within the recent-turns window.");

        var cutoff = plan.Value.Cutoff;
        var pinnedSet = plan.Value.Pinned.ToHashSet();

        var toSummarise = new List<Message>();
        for (var i = prevCutoff; i < cutoff; i++)
        {
            if (session.Messages[i].Role == MessageRole.System) continue;
            if (pinnedSet.Contains(i)) continue;
            toSummarise.Add(session.Messages[i]);
        }

        // Carry earlier summaries forward and keep the task in view, so consecutive
        // checkpoints don't silently drop what the previous one already summarised.
        // An in-turn fold keeps the active task pinned, so the summary is taken in the
        // middle of a still-running task — the prompt must reflect that.
        var inTurn = plan.Value.Pinned.Length > 0;

        // An in-turn fold pins the active task verbatim in context; the summariser still
        // sees it (framed so it is not listed as a separate user message).
        var summariserInput = new List<Message>();
        if (pinnedSet.Count > 0)
        {
            var pinnedText = string.Join("\n", pinnedSet
                .OrderBy(i => i)
                .Select(i => session.Messages[i].Content ?? "(tool call/result)"));
            if (pinnedText.Length > 4000) pinnedText = pinnedText[..4000];
            summariserInput.Add(new Message
            {
                Role = MessageRole.User,
                Content = "[ACTIVE TASK - the user's current request, still in progress and kept verbatim in context. It is not a new request and must not be listed as a separate user message.]\n" + pinnedText,
            });
        }
        summariserInput.AddRange(toSummarise);

        var (evictedMessages, _, _) = SummarySafety.EvictLargeToolOutputs(summariserInput);

        // Rolling checkpoint: the latest summary is the only one BuildContextWindow injects,
        // so it must also carry everything the previous summary covered. Feed the previous
        // summary in as "Earlier summary" and ask for one merged summary.
        var previous = session.Checkpoints.LastOrDefault();
        var earlierSummary = previous is not null
                             && previous.CutoffMessageIndex == prevCutoff
                             && !string.IsNullOrWhiteSpace(previous.Summary)
            ? previous.Summary
            : null;
        var summary = SummarySafety.WithArtifactIds(
            await GenerateSummaryAsync(evictedMessages, earlierSummary, ct, inTurn), toSummarise, earlierSummary);

        var entry = new CheckpointEntry
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            CreatedAt = DateTime.UtcNow,
            TurnIndex = session.TurnCount,
            CutoffMessageIndex = cutoff,
            Summary = summary,
            MessagesCompressed = toSummarise.Count,
            MergedPrevious = earlierSummary is not null,
            Model = session.Model,
            Backend = session.ActiveBackend,
            ContextSize = ContextSize > 0 ? ContextSize : null,
            CutoffAnchor = cutoff < session.Messages.Count ? CheckpointEntry.AnchorFor(session.Messages[cutoff]) : null,
            PinnedMessageIndices = plan.Value.Pinned.Length > 0 ? plan.Value.Pinned : null,
        };

        session.Checkpoints.Add(entry);
        session.CheckpointCutoffIndex = cutoff;
        return entry;
    }

    public List<Message> BuildContextWindow(SessionState session) => BuildWindow(session);

    /// <summary>
    /// The messages actually sent for this session: system messages, the latest checkpoint
    /// summary (as a user/assistant pair) and everything after its cutoff — or the raw
    /// history when there is no usable checkpoint. Needs no LLM; shared with the compactor.
    /// </summary>
    public static List<Message> BuildWindow(SessionState session)
    {
        var latest = session.Checkpoints.LastOrDefault();
        if (latest is null)
            return session.Messages;

        if (latest.CutoffMessageIndex < 0 || latest.CutoffMessageIndex > session.Messages.Count)
            return session.Messages;

        var system = session.Messages.Where(m => m.Role == MessageRole.System).ToList();
        var recent = session.Messages.Skip(latest.CutoffMessageIndex).ToList();

        // Pinned in-flight user messages (the task etc.) are replayed verbatim between the
        // checkpoint acknowledgement and the folded-away tail.
        var pinned = new List<Message>();
        if (latest.PinnedMessageIndices is { Length: > 0 } indices)
        {
            foreach (var i in indices)
            {
                if (i >= 0 && i < latest.CutoffMessageIndex && i < session.Messages.Count)
                    pinned.Add(session.Messages[i]);
            }
        }

        var window = new List<Message>(system.Count + 2 + pinned.Count + recent.Count);
        window.AddRange(system);
        window.Add(new Message
        {
            Role = MessageRole.User,
            Content = $"[Checkpoint #{session.Checkpoints.Count} — {latest.CreatedAt:yyyy-MM-dd HH:mm} UTC, turn {latest.TurnIndex}]\n\n{latest.Summary}",
        });
        window.Add(new Message
        {
            Role = MessageRole.Assistant,
            Content = "Understood. I have the full context from the checkpoint. Continuing from where we left off.",
        });
        window.AddRange(pinned);
        window.AddRange(recent);
        return window;
    }

    private async Task<string> GenerateSummaryAsync(List<Message> messages, string? earlierSummary, CancellationToken ct, bool inTurn = false)
    {
        // One request when it fits; otherwise chunk (a smaller window after a switch or a
        // resume must not make the fold itself overflow).
        var request = BuildSummaryRequest(messages, earlierSummary, inTurn);
        var texts = new List<string>(messages.Count + 1);
        if (earlierSummary is not null)
            texts.Add($"{SummaryPrompt.EarlierSummaryHeading}\n{earlierSummary.Trim()}\n\n{SummaryPrompt.NewMessagesHeading}\n\n");
        texts.AddRange(messages.Select(m => BuildConversationText([m])));

        var (raw, _) = await ChunkedSummary.SummarizeAsync(
            _llm, ContextSize, request[0].Content!, SummaryPrompt.BuildPrompt(mergeChunks: true, inTurn: inTurn), texts, ct);
        return SummaryPrompt.FormatSummary(raw);
    }

    private static int FindRecentStartIndex(List<Message> messages, int keepTurns)
    {
        var userTurnsSeen = 0;
        var startIndex = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            // Harness notes and mode notices are User-role but are not turns.
            if (messages[i].Role == MessageRole.User && !InternalNotices.IsInternal(messages[i]))
            {
                userTurnsSeen++;
                if (userTurnsSeen >= keepTurns)
                {
                    startIndex = i;
                    break;
                }
            }
        }

        // A pending tool call awaiting a permission decision can outlive several user turns
        // (queued permissions). Never let it fall before the checkpoint cutoff — resolving it
        // later needs to find this exact message still in history.
        var pendingIndex = FindEarliestUnansweredToolCallIndex(messages);
        return pendingIndex is int p && p < startIndex ? p : startIndex;
    }

    private static int? FindEarliestUnansweredToolCallIndex(List<Message> messages)
    {
        var answered = messages
            .Where(m => m.Role == MessageRole.Tool && m.ToolCallId is not null)
            .Select(m => m.ToolCallId!)
            .ToHashSet();

        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == MessageRole.Assistant
                && messages[i].ToolCalls is { Count: > 0 } calls
                && calls.Any(c => !answered.Contains(c.Id)))
                return i;
        }
        return null;
    }

    /// <summary>
    /// The summary request: system prompt + one user message holding the conversation text,
    /// prefixed with the earlier summary block when this is a rolling (merged) checkpoint.
    /// </summary>
    internal static List<Message> BuildSummaryRequest(List<Message> messages, string? earlierSummary, bool inTurn = false)
    {
        var conversationText = BuildConversationText(messages);
        string userContent;
        if (earlierSummary is null)
        {
            userContent = conversationText;
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine(SummaryPrompt.EarlierSummaryHeading);
            sb.AppendLine(earlierSummary.Trim());
            sb.AppendLine();
            sb.AppendLine(SummaryPrompt.NewMessagesHeading);
            sb.AppendLine();
            sb.Append(conversationText);
            userContent = sb.ToString();
        }

        return
        [
            new() { Role = MessageRole.System, Content = SummaryPrompt.BuildPrompt(mergeWithEarlier: earlierSummary is not null, inTurn: inTurn) },
            new() { Role = MessageRole.User,   Content = userContent },
        ];
    }

    internal static int EstimateTokens(IReadOnlyList<Message> messages)
        => TokenEstimate.EstimatePayload(messages);

    private static string BuildConversationText(List<Message> messages)
    {
        var sb = new StringBuilder();
        foreach (var msg in messages)
        {
            var role = msg.Role.ToString().ToUpperInvariant();

            if (msg.Role == MessageRole.Assistant && msg.ToolCalls is { Count: > 0 } calls)
            {
                if (!string.IsNullOrEmpty(msg.Content))
                    sb.AppendLine($"[{role}]: {msg.Content}\n");
                foreach (var call in calls)
                {
                    var args = call.Arguments.Length > 400
                        ? call.Arguments[..400] + "..."
                        : call.Arguments;
                    sb.AppendLine($"  -> tool call {call.Name} {args}\n");
                }
                continue;
            }

            if (msg.Role == MessageRole.Tool)
            {
                sb.AppendLine($"[TOOL RESULT {msg.ToolCallId}]: {msg.Content}\n");
                continue;
            }

            sb.AppendLine($"[{role}]: {msg.Content}\n");
        }
        return sb.ToString();
    }
}
