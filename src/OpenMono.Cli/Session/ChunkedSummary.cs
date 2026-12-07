using System.Text;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Session;

/// <summary>
/// Summarization that never fails just because the input is long: one request when the
/// input fits the summary budget, otherwise consecutive chunks that each fit are summarized
/// separately and the chunk summaries are merged (re-chunked if they still don't fit).
/// Shared by the compactor and the checkpointer.
/// </summary>
internal static class ChunkedSummary
{
    private const int MaxMergeRounds = 4;

    /// <param name="texts">Consecutive pieces of the input (e.g. one per message); concatenated for the single request.</param>
    /// <returns>Raw summary text and the number of first-level chunks (1 = not chunked).</returns>
    public static async Task<(string Summary, int Chunks)> SummarizeAsync(
        ILlmClient llm,
        int contextSize,
        string systemPrompt,
        string mergePrompt,
        IReadOnlyList<string> texts,
        CancellationToken ct)
    {
        var single = Request(systemPrompt, string.Concat(texts));
        if (TokenEstimate.EstimatePayload(single) <= SummarySafety.SummaryBudget(contextSize))
            return (await RunAsync(llm, contextSize, single, ct), 1);

        var chunkTexts = PackIntoChunks(texts, systemPrompt, contextSize);
        var summaries = new List<string>(chunkTexts.Count);
        for (var i = 0; i < chunkTexts.Count; i++)
        {
            var content = $"{SummaryPrompt.ChunkHeading(i + 1, chunkTexts.Count)}\n\n{chunkTexts[i]}";
            summaries.Add(SummaryPrompt.FormatSummary(await RunAsync(llm, contextSize, Request(systemPrompt, content), ct)));
        }
        var firstLevelChunks = chunkTexts.Count;

        for (var round = 0; round < MaxMergeRounds; round++)
        {
            var parts = summaries.Select((s, i) => $"## Partial summary {i + 1} of {summaries.Count}\n{s}\n").ToList();
            var merged = Request(mergePrompt, string.Join("\n", parts));
            if (TokenEstimate.EstimatePayload(merged) <= SummarySafety.SummaryBudget(contextSize) || summaries.Count == 1)
                return (await RunAsync(llm, contextSize, merged, ct), firstLevelChunks);

            // Still too large: merge neighbouring summaries in groups that fit, then retry.
            var groups = PackIntoChunks(parts, mergePrompt, contextSize);
            var next = new List<string>(groups.Count);
            foreach (var g in groups)
                next.Add(SummaryPrompt.FormatSummary(await RunAsync(llm, contextSize, Request(mergePrompt, g), ct)));
            summaries = next;
        }

        throw new ContextOverflowException(
            $"Chunk summaries still exceed the summary budget after {MaxMergeRounds} merge rounds.");
    }

    public static List<Message> Request(string systemPrompt, string content) =>
    [
        new() { Role = MessageRole.System, Content = systemPrompt },
        new() { Role = MessageRole.User, Content = content },
    ];

    /// <summary>
    /// Greedily packs consecutive texts into chunks whose summary request fits the budget.
    /// A single text larger than a whole chunk is cut to fit (its head is kept).
    /// </summary>
    public static List<string> PackIntoChunks(IReadOnlyList<string> texts, string systemPrompt, int contextSize)
    {
        var budget = SummarySafety.SummaryBudget(contextSize);
        // Leave room for the chunk heading.
        var overhead = TokenEstimate.EstimatePayload(Request(systemPrompt, SummaryPrompt.ChunkHeading(999, 999))) + 16;
        var room = Math.Max(256, budget - overhead);

        var chunks = new List<string>();
        var current = new StringBuilder();
        var currentTokens = 0;
        foreach (var raw in texts)
        {
            var text = raw;
            var tokens = EstimateTextTokens(text);
            if (tokens > room)
            {
                // ~4 chars/token; shrink until it fits the room on its own.
                var keep = Math.Max(256, room * 4);
                while (keep > 256 && EstimateTextTokens(text[..Math.Min(keep, text.Length)]) > room) keep = keep * 3 / 4;
                text = text[..Math.Min(keep, text.Length)] + $"\n[… {raw.Length - Math.Min(keep, raw.Length)} chars cut to fit the summary window]\n";
                tokens = EstimateTextTokens(text);
            }
            if (currentTokens + tokens > room && current.Length > 0)
            {
                chunks.Add(current.ToString());
                current.Clear();
                currentTokens = 0;
            }
            current.Append(text);
            currentTokens += tokens;
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    private static int EstimateTextTokens(string text)
        => TokenEstimate.EstimatePayload([new Message { Role = MessageRole.User, Content = text }]);

    /// <summary>Attempts per summary request: the first one plus one retry.</summary>
    internal const int MaxAttempts = 2;

    /// <summary>
    /// One summary request, validated: an empty or whitespace-only summary, or one the server cut
    /// off at the output limit (finish_reason=length), is rejected and retried once — a cut-off
    /// summary is retried with an instruction to write a shorter one. A failed request (stream
    /// reset, dropped connection, timeout) is retried once as well. Throws
    /// <see cref="SummaryFailedException"/> when no attempt produced a usable summary.
    /// </summary>
    private static async Task<string> RunAsync(ILlmClient llm, int contextSize, List<Message> summaryMessages, CancellationToken ct)
    {
        SummarySafety.EnsureSummaryFits(summaryMessages, contextSize);

        string? problem = null;
        Exception? lastError = null;
        var askShorter = false;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var request = askShorter ? WithShorterRetry(summaryMessages) : summaryMessages;
            var sb = new StringBuilder();
            var truncated = false;
            var options = new LlmOptions { MaxTokens = ContextBudget.SummaryOutputReserve, Temperature = 0.1, EnableThinking = false };
            try
            {
                await foreach (var chunk in llm.StreamChatAsync(request, tools: null, options, ct))
                {
                    if (chunk.TextDelta is not null)
                        sb.Append(chunk.TextDelta);
                    if (chunk.OutputTruncated)
                        truncated = true;
                }
            }
            catch (Exception ex) when (IsRetryable(ex, ct))
            {
                lastError = ex;
                problem = $"the summary request failed ({ex.Message})";
                Log.Warn($"[Summary] attempt {attempt}/{MaxAttempts} failed: {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            var raw = sb.ToString();
            if (truncated)
            {
                problem = "the summary was cut off at the output limit";
                askShorter = true;
                Log.Warn($"[Summary] attempt {attempt}/{MaxAttempts} rejected: cut off at the output limit ({raw.Length} chars)");
                continue;
            }
            if (IsEmptySummary(raw))
            {
                problem = "the model returned an empty summary";
                Log.Warn($"[Summary] attempt {attempt}/{MaxAttempts} rejected: empty summary");
                continue;
            }
            return raw;
        }

        throw new SummaryFailedException($"No usable summary after {MaxAttempts} attempts: {problem}.", lastError);
    }

    /// <summary>True when the text has no summary content once analysis and tags are removed.</summary>
    internal static bool IsEmptySummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var formatted = SummaryPrompt.FormatSummary(raw).Trim();
        if (formatted.StartsWith("Summary:", StringComparison.Ordinal))
            formatted = formatted["Summary:".Length..];
        formatted = formatted.Replace("<summary>", "").Replace("</summary>", "")
            .Replace("<analysis>", "").Replace("</analysis>", "");
        return string.IsNullOrWhiteSpace(formatted);
    }

    private static bool IsRetryable(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (ex is NonRetryableHttpException or ContextOverflowException) return false;
        return ex is IOException or HttpRequestException or TimeoutException or OperationCanceledException;
    }

    private static List<Message> WithShorterRetry(List<Message> summaryMessages)
    {
        var copy = new List<Message>(summaryMessages);
        var sys = copy.FindIndex(m => m.Role == MessageRole.System);
        if (sys >= 0)
            copy[sys] = copy[sys] with { Content = copy[sys].Content + SummaryPrompt.ShorterRetryInstruction };
        else
            copy.Insert(0, new Message { Role = MessageRole.System, Content = SummaryPrompt.ShorterRetryInstruction.Trim() });
        return copy;
    }
}
