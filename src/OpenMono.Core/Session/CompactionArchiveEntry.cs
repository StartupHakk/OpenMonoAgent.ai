namespace OpenMono.Session;

/// <summary>
/// What one compaction removed from the live history: the original messages it replaced (with
/// their index in the history before the compaction), the checkpoints it folded, the summary that
/// replaced them and the saved tool outputs (artifacts) they referenced. Appended to the session's
/// archive file on the next save, so a compaction never destroys conversation history.
/// </summary>
public sealed record CompactionArchiveEntry
{
    public DateTime ArchivedAt { get; init; } = DateTime.UtcNow;
    public string Reason { get; init; } = "auto";
    public int TurnIndex { get; init; }
    public int MessagesBefore { get; init; }
    public int MessagesAfter { get; init; }
    public string? Summary { get; init; }
    public List<ArchivedMessage> Messages { get; init; } = [];
    public List<CheckpointEntry> Checkpoints { get; init; } = [];
    public List<string> ArtifactIds { get; init; } = [];
}

/// <summary>An archived message and its index in the history before the compaction.</summary>
public sealed record ArchivedMessage(int Index, Message Message);
