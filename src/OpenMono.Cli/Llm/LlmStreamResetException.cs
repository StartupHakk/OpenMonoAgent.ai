namespace OpenMono.Llm;

/// <summary>
/// Thrown when the SSE response body dies mid-stream (connection reset / truncated stream /
/// premature EOF) AFTER partial output has already been yielded to the caller. Retrying the
/// same request would duplicate side effects (tool calls may already be dispatched from the
/// partial stream), so the client refuses to silently retry and lets the caller decide —
/// ConversationLoop recovers the turn exactly once.
/// When nothing had been yielded yet the failure stays retryable and this exception is NOT thrown.
/// </summary>
public sealed class LlmStreamResetException : IOException
{
    public LlmStreamResetException(string message, bool partialOutputReceived, Exception? inner = null)
        : base(message, inner)
    {
        PartialOutputReceived = partialOutputReceived;
    }

    /// <summary>True when chunks were already streamed to the caller before the reset.</summary>
    public bool PartialOutputReceived { get; }
}
