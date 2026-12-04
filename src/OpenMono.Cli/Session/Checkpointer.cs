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
        => FindCutoff(session) >= 0;

    private int MinFoldTokens => (int)(_contextSize() * 0.02);

    private int FindCutoff(SessionState session)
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

            return candidate;
        }
        return -1;
    }

    public async Task<CheckpointEntry> CreateCheckpointAsync(SessionState session, CancellationToken ct)
    {
        var prevCutoff = session.CheckpointCutoffIndex;

        var cutoff = FindCutoff(session);

        if (cutoff <= prevCutoff)
            throw new InvalidOperationException(
                "Nothing to compress: all messages are within the recent-turns window.");

        var toSummarise = session.Messages
            .Skip(prevCutoff)
            .Take(cutoff - prevCutoff)
            .Where(m => m.Role != MessageRole.System)
            .ToList();

        var (evictedMessages, _, _) = SummarySafety.EvictLargeToolOutputs(toSummarise);
        var summary = await GenerateSummaryAsync(evictedMessages, ct);

        var entry = new CheckpointEntry
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            CreatedAt = DateTime.UtcNow,
            TurnIndex = session.TurnCount,
            CutoffMessageIndex = cutoff,
            Summary = summary,
            MessagesCompressed = toSummarise.Count,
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

        var window = new List<Message>(system.Count + 2 + recent.Count);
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
        window.AddRange(recent);
        return window;
    }

    private async Task<string> GenerateSummaryAsync(List<Message> messages, CancellationToken ct)
    {
        var systemPrompt = SummaryPrompt.BuildPrompt();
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
            var content = msg.Content ?? "(tool call/result)";
            sb.AppendLine($"[{role}]: {content}\n");
        }
        return sb.ToString();
    }
}
