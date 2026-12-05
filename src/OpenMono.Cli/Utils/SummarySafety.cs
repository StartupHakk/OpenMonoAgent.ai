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
