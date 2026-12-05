using System.Text;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Session;

public sealed class Checkpointer
{
    private readonly ILlmClient _llm;
    private readonly Func<int> _contextSize;

    private const double TriggerThreshold = 0.65;
    private const int KeepRecentTurns = 4;
    private const int KeepRecentGroups = 3;

    public Checkpointer(ILlmClient llm, int contextSize)
        : this(llm, () => contextSize)
    {
    }

    public Checkpointer(ILlmClient llm, Func<int> contextSize)
    {
        _llm = llm;
        _contextSize = contextSize;
    }

    public bool NeedsCheckpoint(SessionState session, int lastPromptTokens = 0)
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
        }
        var threshold = (int)(_contextSize() * TriggerThreshold);
        return tokens > threshold;
    }

    public bool HasCompressibleContent(SessionState session)
        => FindCutoff(session) is not null;

    private int MinFoldTokens => (int)(_contextSize() * 0.02);

    private record struct CutoffPlan(int Cutoff, int[] Pinned);

    private CutoffPlan? FindCutoff(SessionState session)
    {
        var recent = FindRecentTurnCutoff(session);
        if (recent is not null) return recent;
        return FindInTurnCutoff(session);
    }

    private CutoffPlan? FindRecentTurnCutoff(SessionState session)
    {
        var prevCutoff = session.CheckpointCutoffIndex;
        for (var keep = KeepRecentTurns; keep >= 1; keep--)
        {
            var candidate = FindRecentStartIndex(session.Messages, keep);
            if (candidate <= prevCutoff) continue;

            var foldable = session.Messages
                .Skip(prevCutoff)
                .Take(candidate - prevCutoff)
                .Where(m => m.Role != MessageRole.System)
                .ToList();

            if (foldable.Count == 0) continue;
            if (TokenEstimate.EstimatePayload(foldable) < MinFoldTokens) continue;

            return new CutoffPlan(candidate, Array.Empty<int>());
        }
        return null;
    }

    /// <summary>
    /// Folds messages inside the in-flight turn (one user message followed by many
    /// assistant/tool messages). The recent-turns path cannot fold anything there, so a
    /// long turn would grow unbounded until the next user message.
    /// </summary>
    private CutoffPlan? FindInTurnCutoff(SessionState session)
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
        var cutoff = groupStarts[groupStarts.Count - KeepRecentGroups];
        // Never fold past a pending tool call: resolving it later needs the message in history.
        if (pendingIndex is int p && cutoff > p)
            cutoff = groupStarts.Where(g => g <= p).Last();

        if (cutoff <= prevCutoff) return null;

        var foldable = new List<Message>();
        for (var i = prevCutoff; i < cutoff; i++)
        {
            if (messages[i].Role == MessageRole.System) continue;
            if (messages[i].Role == MessageRole.User && i >= turnStart) continue; // pinned
            foldable.Add(messages[i]);
        }

        if (foldable.Count == 0) return null;
        if (TokenEstimate.EstimatePayload(foldable) < MinFoldTokens) return null;

        // User messages inside the in-flight turn (the task, mid-turn input, mode notices)
        // are pinned verbatim — they must survive the fold.
        var pinned = messages
            .Select((m, idx) => (m, idx))
            .Where(x => x.m.Role == MessageRole.User && x.idx >= turnStart && x.idx < cutoff)
            .Select(x => x.idx)
            .ToArray();

        return new CutoffPlan(cutoff, pinned);
    }

    public async Task<CheckpointEntry> CreateCheckpointAsync(SessionState session, CancellationToken ct)
    {
        var prevCutoff = session.CheckpointCutoffIndex;

        var plan = FindCutoff(session);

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

        var summariserInput = new List<Message>();
        var previous = session.Checkpoints.LastOrDefault();
        if (previous is not null)
            summariserInput.Add(new Message
            {
                Role = MessageRole.User,
                Content = "[PRIOR CHECKPOINT SUMMARY - authoritative record of everything done before the messages below. This is NOT a user message and NOT a previous session. Carry every completed step forward.]\n" + previous.Summary,
            });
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
        var summary = await GenerateSummaryAsync(evictedMessages, ct, inTurn: inTurn);

        var entry = new CheckpointEntry
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            CreatedAt = DateTime.UtcNow,
            TurnIndex = session.TurnCount,
            CutoffMessageIndex = cutoff,
            Summary = summary,
            MessagesCompressed = toSummarise.Count,
            PinnedMessageIndices = plan.Value.Pinned.Length > 0 ? plan.Value.Pinned : null,
        };

        session.Checkpoints.Add(entry);
        session.CheckpointCutoffIndex = cutoff;
        return entry;
    }

    public List<Message> BuildContextWindow(SessionState session)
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

    private async Task<string> GenerateSummaryAsync(List<Message> messages, CancellationToken ct, bool inTurn = false)
    {
        var systemPrompt = SummaryPrompt.BuildPrompt(customInstructions: null, inTurn: inTurn);
        var conversationText = SummarySafety.FitConversationText(BuildConversationText(messages), systemPrompt, _contextSize());

        var summaryMessages = new List<Message>
        {
            new() { Role = MessageRole.System, Content = systemPrompt },
            new() { Role = MessageRole.User,   Content = conversationText },
        };

        SummarySafety.EnsureSummaryFits(summaryMessages, _contextSize());

        var sb = new StringBuilder();
        var opts = new LlmOptions { MaxTokens = 4096, Temperature = 0.1, EnableThinking = false };

        await foreach (var chunk in _llm.StreamChatAsync(summaryMessages, tools: null, opts, ct))
        {
            if (chunk.TextDelta is not null)
                sb.Append(chunk.TextDelta);
        }

        return SummaryPrompt.FormatSummary(sb.ToString());
    }

    private static int FindRecentStartIndex(List<Message> messages, int keepTurns)
    {
        var userTurnsSeen = 0;
        var startIndex = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == MessageRole.User)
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
