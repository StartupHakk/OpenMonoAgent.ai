using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Session;

public sealed class Compactor
{
    private readonly ILlmClient _llm;
    private readonly Func<int> _contextSizeProvider;

    private static readonly HashSet<string> FileToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FileRead", "FileEdit", "FileWrite", "Read", "Edit", "Write",
    };

    public Compactor(ILlmClient llm, int contextSize)
        : this(llm, () => contextSize)
    {
    }

    public Compactor(ILlmClient llm, Func<int> contextSizeProvider)
    {
        _llm = llm;
        _contextSizeProvider = contextSizeProvider;
    }

    /// <summary>Current resolved context size — re-read per call so a later re-detection is honored.</summary>
    private int ContextSize => _contextSizeProvider();

    /// <summary>
    /// Source of max_output_tokens and the context.* percentages. Null = defaults
    /// (16384 max output, compaction at 87% of the window, clamped to leave the headroom).
    /// </summary>
    public AppConfig? Config { get; init; }

    private int MaxOutputTokens => Config?.Llm.MaxOutputTokens ?? 16384;
    private double CompactPct => Config?.Context.CompactPctValue ?? ContextConfig.DefaultCompactPct;

    /// <summary>Absolute compaction threshold (forward-estimate tokens) for the current window.</summary>
    public int CompactionThreshold(int toolDefTokens = 0)
        => ContextBudget.CompactAt(ContextSize, MaxOutputTokens, toolDefTokens, CompactPct);

    public bool NeedsCompaction(SessionState session, int lastPromptTokens = 0)
        => NeedsCompaction(session.Messages, lastPromptTokens);

    /// <param name="lastPromptTokens">Forward estimate (conversation + tool definitions), or 0 to estimate the messages.</param>
    /// <param name="toolDefTokens">Tool-definition tokens included in <paramref name="lastPromptTokens"/>.</param>
    public bool NeedsCompaction(IReadOnlyList<Message> effectiveMessages, int lastPromptTokens = 0, int toolDefTokens = 0)
    {
        if (!HasCompactableContent(effectiveMessages))
            return false;

        var tokens = lastPromptTokens;
        if (tokens <= 0)
        {
            tokens = TokenEstimator.EstimateMessages(effectiveMessages);
            toolDefTokens = 0;
        }
        return tokens > CompactionThreshold(toolDefTokens);
    }

    public static bool HasCompactableContent(IReadOnlyList<Message> messages)
    {
        var nonSystem = messages.Where(m => m.Role != MessageRole.System).ToList();
        return GetRecentStartIndex(nonSystem, keepTurns: 4) >= 4;
    }

    public async Task<(SessionState Session, CompactionReport Report)> CompactAsync(
        SessionState session,
        string? customInstructions = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var messagesBefore = session.Messages.Count;

        // Summarize what is actually sent: the latest checkpoint summary + messages after its
        // cutoff (or raw history without a checkpoint). Re-sending pre-checkpoint raw history
        // could exceed a window that has since shrunk (e.g. after a model switch).
        var window = Checkpointer.BuildWindow(session);
        var tokensBefore = TokenEstimator.EstimateMessages(window);

        var systemMessages = window.Where(m => m.Role == MessageRole.System).ToList();
        var nonSystem = window.Where(m => m.Role != MessageRole.System).ToList();
        var recentStart = GetRecentStartIndex(nonSystem, keepTurns: 4);
        var recentTurns = nonSystem.Skip(recentStart).ToList();
        var toSummarize = nonSystem.Take(recentStart).ToList();

        if (toSummarize.Count < 4)
        {
            sw.Stop();
            return (session, EmptyReport(messagesBefore, tokensBefore, sw.Elapsed));
        }

        var compressedByRole = toSummarize
            .GroupBy(m => m.Role)
            .ToDictionary(g => g.Key, g => g.Count());

        var compressedToolCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var filesTouched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var msg in toSummarize)
        {
            if (msg.ToolCalls is not null)
            {
                foreach (var call in msg.ToolCalls)
                {
                    compressedToolCalls.TryGetValue(call.Name, out var count);
                    compressedToolCalls[call.Name] = count + 1;

                    if (FileToolNames.Contains(call.Name))
                    {
                        var path = TryExtractFilePath(call.Arguments);
                        if (path is not null) filesTouched.Add(path);
                    }
                }
            }
        }

        var (evictedMessages, evictedCount, evictedBytes) = SummarySafety.EvictLargeToolOutputs(toSummarize);

        var (summary, chunks) = await GenerateSummaryAsync(evictedMessages, customInstructions, ct);
        var formatted = SummarySafety.WithArtifactIds(SummaryPrompt.FormatSummary(summary), toSummarize);

        var compacted = new SessionState();
        foreach (var msg in systemMessages)
            compacted.AddMessage(msg);

        compacted.AddMessage(new Message
        {
            Role = MessageRole.User,
            Content = $"[Conversation summary — {toSummarize.Count} messages compacted, {evictedCount} large tool outputs evicted]\n\n{formatted}",
        });

        compacted.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            Content = "Understood. I have the context from the summarized conversation. Continuing from where we left off.",
        });

        foreach (var msg in recentTurns)
            compacted.AddMessage(msg);

        compacted.TotalTokensUsed = session.TotalTokensUsed;
        compacted.TurnCount = session.TurnCount;

        sw.Stop();
        var tokensAfter = TokenEstimator.EstimateMessages(compacted.Messages);

        var report = new CompactionReport
        {
            MessagesBefore = messagesBefore,
            MessagesAfter = compacted.Messages.Count,
            MessagesCompressed = toSummarize.Count,
            TokensBefore = tokensBefore,
            TokensAfter = tokensAfter,
            CompressedByRole = compressedByRole,
            CompressedToolCalls = compressedToolCalls,
            FilesTouched = filesTouched.OrderBy(p => p).ToList(),
            ToolOutputsEvicted = evictedCount,
            EvictedBytes = evictedBytes,
            Duration = sw.Elapsed,
            ContextWindowSize = ContextSize,
            SummaryText = formatted,
            Chunks = chunks,
        };

        return (compacted, report);
    }

    /// <summary>
    /// Summarizes <paramref name="messages"/> in one request when it fits the summary budget;
    /// otherwise chunks it (see <see cref="ChunkedSummary"/>). Returns the raw summary text and
    /// the number of first-level chunks (1 = not chunked).
    /// </summary>
    private Task<(string Summary, int Chunks)> GenerateSummaryAsync(
        List<Message> messages,
        string? customInstructions,
        CancellationToken ct)
        => ChunkedSummary.SummarizeAsync(
            _llm, ContextSize,
            SummaryPrompt.BuildPrompt(customInstructions),
            SummaryPrompt.BuildPrompt(customInstructions, mergeChunks: true),
            messages.Select(m => BuildConversationText([m])).ToList(),
            ct);

    internal static List<string> PackIntoChunks(IReadOnlyList<string> texts, string systemPrompt, int contextSize)
        => ChunkedSummary.PackIntoChunks(texts, systemPrompt, contextSize);

    private static string? TryExtractFilePath(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            foreach (var key in new[] { "file_path", "path", "filePath", "filename" })
            {
                if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    internal static int EstimateTokens(IReadOnlyList<Message> messages)
        => TokenEstimate.EstimatePayload(messages);

    /// <summary>Index into <paramref name="nonSystem"/> where the kept recent turns start.</summary>
    private static int GetRecentStartIndex(List<Message> nonSystem, int keepTurns)
    {
        var turns = 0;
        var startIndex = nonSystem.Count;

        for (var i = nonSystem.Count - 1; i >= 0 && turns < keepTurns; i--)
        {
            startIndex = i;
            if (nonSystem[i].Role == MessageRole.User)
                turns++;
        }

        // A pending tool call awaiting a permission decision can outlive several user turns
        // (queued permissions). Never let it fall into the summarized portion — resolving it
        // later needs to find this exact message still in history.
        var pendingIndex = FindEarliestUnansweredToolCallIndex(nonSystem);
        if (pendingIndex is int p && p < startIndex)
            startIndex = p;

        return startIndex;
    }

    private static int? FindEarliestUnansweredToolCallIndex(List<Message> nonSystem)
    {
        var answered = nonSystem
            .Where(m => m.Role == MessageRole.Tool && m.ToolCallId is not null)
            .Select(m => m.ToolCallId!)
            .ToHashSet();

        for (var i = 0; i < nonSystem.Count; i++)
        {
            if (nonSystem[i].Role == MessageRole.Assistant
                && nonSystem[i].ToolCalls is { Count: > 0 } calls
                && calls.Any(c => !answered.Contains(c.Id)))
                return i;
        }
        return null;
    }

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

    private CompactionReport EmptyReport(int messagesBefore, int tokensBefore, TimeSpan duration) =>
        new()
        {
            MessagesBefore = messagesBefore,
            MessagesAfter = messagesBefore,
            MessagesCompressed = 0,
            TokensBefore = tokensBefore,
            TokensAfter = tokensBefore,
            CompressedByRole = new(),
            CompressedToolCalls = new(),
            FilesTouched = new(),
            ToolOutputsEvicted = 0,
            EvictedBytes = 0,
            Duration = duration,
            ContextWindowSize = ContextSize,
        };
}
