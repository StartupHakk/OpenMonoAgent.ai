using System.Text.RegularExpressions;

namespace OpenMono.Llm;

public sealed class ContextOverflowException : Exception
{
    public ContextOverflowException(string message) : base(message) { }

    public static bool IsOverflow(string? message, int? statusCode = null)
    {
        if (!string.IsNullOrWhiteSpace(message) && OverflowPatterns.IsMatch(message))
            return true;

        return statusCode == 413;
    }

    /// <summary>
    /// Overflow check for an HTTP error response: the message patterns above, a 413, or a
    /// structured error type/code naming a context overflow (llama.cpp
    /// <c>exceed_context_size_error</c>, OpenAI <c>context_length_exceeded</c>).
    /// </summary>
    public static bool IsOverflowResponse(string? body, int statusCode)
    {
        if (IsOverflow(body, statusCode)) return true;
        return !string.IsNullOrEmpty(body) && OverflowErrorTypes.IsMatch(body);
    }

    private static readonly Regex OverflowErrorTypes = new(
        @"exceed_context_size_error|context_length_exceeded|request_too_large",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OverflowPatterns = new(
        @"(context\s+length|maximum\s+context|context\s+window|exceeds?[^.\n]{0,40}(context|token|length)" +
        @"|prompt\s+(is\s+)?too\s+long|too\s+many\s+tokens|out\s+of\s+context|kv\s+cache\s+(full|overflow|exceed)" +
        @"|does\s+not\s+fit|insufficient\s+(context|space)|context\s+overflow|exceed_context_size)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
