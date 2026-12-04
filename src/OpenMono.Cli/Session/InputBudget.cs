namespace OpenMono.Session;

/// <summary>
/// Budget rules for user input that is too large to fit in a single request.
/// </summary>
public static class InputBudget
{
    public const string SpillPrefix = "[Large input saved to file";

    public static bool IsSpilled(string? content) => content is not null && content.StartsWith(SpillPrefix, StringComparison.Ordinal);

    public static int ResponseReserve(int contextSize, int maxOutputTokens) => Math.Clamp(maxOutputTokens, 0, contextSize / 4);

    /// <summary>
    /// One user message may use at most half the window, and never more than
    /// what is left after the system prompt, tool definitions and the response reserve.
    /// </summary>
    public static int MaxSingleMessageTokens(int contextSize, int baseTokens, int maxOutputTokens) =>
        Math.Max(256, Math.Min(contextSize / 2, contextSize - baseTokens - ResponseReserve(contextSize, maxOutputTokens)));

    public static string BuildPointer(string original, string path, int estimatedTokens, int maxTokens)
    {
        var lines = original.Split('\n');
        var lineCount = lines.Length;
        var longestLine = 0;
        foreach (var line in lines)
            if (line.Length > longestLine)
                longestLine = line.Length;

        var headLength = Math.Min(4000, maxTokens);
        var tailLength = Math.Min(1500, maxTokens / 2);
        var head = original[..Math.Min(headLength, original.Length)];
        var tail = original.Length > head.Length + tailLength
            ? original[^Math.Min(tailLength, original.Length)..]
            : "";

        var text = $"{SpillPrefix} — the user's message is {original.Length} characters " +
            $"(~{estimatedTokens} tokens), more than fits in one request " +
            $"(limit ~{maxTokens} tokens for a single message). " +
            $"The full text is at: {path} ({lineCount} lines, longest line {longestLine} characters). " +
            "Read it in parts with FileRead using offset/limit (for example 300 lines at a time), " +
            "or search it with Grep or Bash (grep -n, sed -n); never read the whole file at once. " +
            "Its beginning and end are below.]";

        text += "\n--- beginning ---\n" + head;
        if (tail.Length > 0)
            text += "\n--- end ---\n" + tail;

        return text;
    }

    public static string NoticeForUser(int chars, int estimatedTokens, string path) =>
        $"⚠ Your message is {chars:N0} characters (~{estimatedTokens:N0} tokens), too large to send to the model in one request. " +
        $"It was saved to {path}; the agent gets the beginning and end plus the file path and reads the rest in parts.";
}