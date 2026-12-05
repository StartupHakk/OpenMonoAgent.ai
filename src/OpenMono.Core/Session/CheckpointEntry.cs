namespace OpenMono.Session;

public sealed record CheckpointEntry
{
    public required string Id { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required int TurnIndex { get; init; }

    public required int CutoffMessageIndex { get; init; }

    public required string Summary { get; init; }

    public int MessagesCompressed { get; init; }

    /// <summary>
    /// True when this checkpoint's summary was produced by merging the previous checkpoint's
    /// summary with the newly folded messages (rolling checkpoint). Null in older files.
    /// </summary>
    public bool? MergedPrevious { get; init; }

    /// <summary>Model that produced the summary (null in older files).</summary>
    public string? Model { get; init; }

    /// <summary>Backend the session was on when the checkpoint was taken (null = default / older files).</summary>
    public string? Backend { get; init; }

    /// <summary>Context window the checkpoint was planned against (null in older files).</summary>
    public int? ContextSize { get; init; }

    /// <summary>
    /// Fingerprint of the first message after the cutoff (<see cref="AnchorFor"/>), or null when
    /// the cutoff was at the end of the history / in older files. Lets a loader detect a
    /// checkpoint file that no longer lines up with the message list it describes.
    /// </summary>
    public string? CutoffAnchor { get; init; }

    /// <summary>Stable fingerprint of a persisted message: role, timestamp and content length.</summary>
    public static string AnchorFor(Message message)
        => $"{(int)message.Role}:{message.Timestamp.Ticks}:{message.Content?.Length ?? 0}";

    /// <summary>
    /// True when this checkpoint still describes <paramref name="messages"/>: the cutoff is in
    /// range and, when an anchor was recorded, the message at the cutoff still matches it.
    /// </summary>
    public bool LinesUpWith(IReadOnlyList<Message> messages)
    {
        if (CutoffMessageIndex < 0 || CutoffMessageIndex > messages.Count) return false;
        if (CutoffAnchor is null) return true;
        return CutoffMessageIndex < messages.Count
            && string.Equals(AnchorFor(messages[CutoffMessageIndex]), CutoffAnchor, StringComparison.Ordinal);
    }

    /// <summary>Indices of messages kept verbatim (in-flight task user messages) rather than folded into the summary.</summary>
    public int[]? PinnedMessageIndices { get; init; }
}
