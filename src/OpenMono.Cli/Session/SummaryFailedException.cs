namespace OpenMono.Session;

/// <summary>
/// A summary (checkpoint or compaction) could not be produced: the model returned an empty or
/// cut-off summary, or the request failed, on every attempt. Nothing in the session has been
/// changed when this is thrown — callers keep the full history and decide whether the turn can
/// continue without the fold.
/// </summary>
public sealed class SummaryFailedException : Exception
{
    public SummaryFailedException(string message, Exception? inner = null) : base(message, inner) { }
}
