namespace OpenMono.Session;

public sealed record CheckpointEntry
{
    public required string Id { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required int TurnIndex { get; init; }

    public required int CutoffMessageIndex { get; init; }

    public required string Summary { get; init; }

    public int MessagesCompressed { get; init; }

    /// <summary>Indices of messages kept verbatim (in-flight task user messages) rather than folded into the summary.</summary>
    public int[]? PinnedMessageIndices { get; init; }
}
