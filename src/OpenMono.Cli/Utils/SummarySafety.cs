using System.Text.RegularExpressions;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Utils;

public static class SummarySafety
{
    public const int LargeToolOutputThreshold = 2000;

    public static (List<Message> Messages, int Count, int Bytes) EvictLargeToolOutputs(List<Message> messages, int threshold = LargeToolOutputThreshold)
    {
        var evictedCount = 0;
        var evictedBytes = 0;
        var result = new List<Message>(messages.Count);

        foreach (var msg in messages)
        {
            if (msg.Role == MessageRole.Tool && (msg.Content?.Length ?? 0) > threshold)
            {
                var originalLen = msg.Content!.Length;
                evictedBytes += originalLen;
                evictedCount++;
                result.Add(msg with { Content = EvictionPlaceholder(msg.Content, msg.ToolName) });
            }
            else
            {
                result.Add(msg);
            }
        }

        return (result, evictedCount, evictedBytes);
    }

    private static readonly Regex ArtifactIdPattern = new(
        @"\bartifact\s+([A-Za-z0-9_\-]+)", RegexOptions.Compiled);

    /// <summary>The artifact id a spilled tool result points at ("saved as artifact &lt;id&gt;"), if any.</summary>
    public static string? TryExtractArtifactId(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        var m = ArtifactIdPattern.Match(content);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// Placeholder for an evicted tool result. Keeps the artifact id when the result has one so
    /// the model can still re-read the full output after summarization.
    /// </summary>
    public static string EvictionPlaceholder(string content, string? toolName)
    {
        var from = toolName ?? "unknown";
        return TryExtractArtifactId(content) is { } id
            ? $"[Tool result evicted — was {content.Length} chars from {from}; artifact {id}, use ReadOutput]"
            : $"[Tool result evicted — was {content.Length} chars from {from}]";
    }

    /// <summary>Heading of the line a summary ends with, listing the saved outputs ReadOutput can still read.</summary>
    public const string SavedOutputsHeading = "Saved tool outputs (read with ReadOutput):";

    private const int MaxListedArtifactIds = 30;

    private const string ArtifactIdShape = @"[a-z][a-z0-9_-]*_\d{14}_[0-9a-f]{8}";

    private static readonly Regex SpilledArtifactPattern = new(
        @"\bartifact\s+(" + ArtifactIdShape + ")", RegexOptions.Compiled);

    private static readonly Regex SavedOutputsLinePattern = new(
        @"^" + Regex.Escape(SavedOutputsHeading) + @"(.*)$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex ArtifactIdInLine = new(ArtifactIdShape, RegexOptions.Compiled);

    /// <summary>
    /// Ends a checkpoint or compaction summary with the artifact ids the summarised messages
    /// referenced (spilled tool results, plus any list an earlier summary already carried).
    /// Artifacts stay on disk for the whole session; without this the id lives only in a tool
    /// result that is about to be folded away, and the model forgets it can still read the output.
    /// The model's own summary text is never trusted to keep them.
    /// </summary>
    public static string WithArtifactIds(string summary, IEnumerable<Message> summarised, string? earlierSummary = null)
    {
        var ids = new List<string>();
        void Add(string id) { ids.Remove(id); ids.Add(id); }

        if (earlierSummary is not null) foreach (var id in SavedOutputIds(earlierSummary)) Add(id);
        foreach (var msg in summarised)
        {
            if (string.IsNullOrEmpty(msg.Content)) continue;
            if (msg.Role == MessageRole.Tool)
            {
                foreach (Match m in SpilledArtifactPattern.Matches(msg.Content)) Add(m.Groups[1].Value);
            }
            else
            {
                foreach (var id in SavedOutputIds(msg.Content)) Add(id);
            }
        }

        if (ids.Count == 0) return summary;

        var body = SavedOutputsLinePattern.Replace(summary, "").TrimEnd();
        var kept = ids.Skip(Math.Max(0, ids.Count - MaxListedArtifactIds));
        return $"{body}\n\n{SavedOutputsHeading} {string.Join(", ", kept)}";
    }

    /// <summary>Artifact ids <paramref name="messages"/> reference (spilled tool results and saved-output lists), in order, once each.</summary>
    public static List<string> ArtifactIdsIn(IEnumerable<Message> messages)
    {
        var ids = new List<string>();
        foreach (var msg in messages)
        {
            if (string.IsNullOrEmpty(msg.Content)) continue;
            var found = msg.Role == MessageRole.Tool
                ? SpilledArtifactPattern.Matches(msg.Content).Select(m => m.Groups[1].Value)
                : SavedOutputIds(msg.Content);
            foreach (var id in found)
                if (!ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    private static IEnumerable<string> SavedOutputIds(string text) =>
        SavedOutputsLinePattern.Matches(text)
            .SelectMany(line => ArtifactIdInLine.Matches(line.Groups[1].Value).Select(m => m.Value));

    /// <summary>Token budget for a summary request (the rule <see cref="EnsureSummaryFits"/> enforces).</summary>
    public static int SummaryBudget(int contextSize) => ContextBudget.SummaryBudget(contextSize);

    /// <summary>
    /// Trims the conversation text so the summary request fits the context window.
    /// The most recent part of the range is kept in full because it matters most
    /// for continuing.
    /// </summary>
    public static string FitConversationText(string conversationText, string systemPrompt, int contextSize)
    {
        var budgetChars = (int)(contextSize * 0.70) * 4 - systemPrompt.Length - 200;
        if (budgetChars < 2000)
            budgetChars = 2000;

        if (conversationText.Length <= budgetChars)
            return conversationText;

        var headLength = budgetChars * 30 / 100;
        var tailLength = budgetChars - headLength;
        var head = conversationText[..headLength];
        var tail = conversationText[^tailLength..];
        var omitted = conversationText.Length - head.Length - tail.Length;

        return head + $"\n\n[… {omitted} characters of older conversation omitted so the summary request fits the context window …]\n\n" + tail;
    }

    public static void EnsureSummaryFits(IReadOnlyList<Message> summaryMessages, int contextSize)
    {
        var tokens = TokenEstimate.EstimatePayload(summaryMessages);
        var threshold = ContextBudget.SummaryBudget(contextSize);
        if (tokens > threshold)
        {
            throw new ContextOverflowException(
                $"Summary prompt ({tokens} est. tokens) exceeds the context window " +
                $"({contextSize}); cannot summarize. {tokens - threshold} tokens over threshold.");
        }
    }
}
