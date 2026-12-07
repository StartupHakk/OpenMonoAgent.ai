namespace OpenMono.Session;

public sealed class SessionState
{
    public string Id { get; set; } = "sess_" + Guid.NewGuid().ToString("N")[..16];
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public string? Model { get; set; }

    /// <summary>
    /// Name of the inference backend this session is pointing at (see
    /// <c>BackendRegistry</c>). When null, the session falls back to the
    /// "default" backend. Persisted in the session header so a reloaded
    /// session keeps its backend choice.
    /// </summary>
    public string? ActiveBackend { get; set; }
    public List<Message> Messages { get; } = [];
    public SessionMetadata Meta { get; } = new();
    public List<TodoItem> Todos { get; } = [];
    public int TotalTokensUsed { get; set; }
    public int TurnCount { get; set; }

    /// <summary>
    /// Id of the tool call currently executing. Set by the tool dispatcher before a
    /// tool runs so a tool can stamp per-call state (e.g. diff staging). Not persisted.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CurrentToolCallId { get; set; }

    /// <summary>
    /// Lazy per-session diff stager. Created on first access from the session's
    /// <c>AppConfig.DataDirectory</c> and reused for the session's lifetime, so a
    /// write tool can persist a staged diff without every ToolContext wiring site
    /// being updated. Not persisted (reloaded from history.json on resume).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SessionDiffStager? DiffStager { get; set; }

    public SessionDiffStager GetDiffStager(string dataDir)
    {
        if (DiffStager is null)
            DiffStager = new SessionDiffStager(dataDir, Id);
        return DiffStager;
    }

    public List<CheckpointEntry> Checkpoints { get; } = [];

    /// <summary>
    /// Compactions whose removed messages are not yet in the session archive. The session
    /// manager appends them to the archive file before it rewrites the session file. Not persisted.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<CompactionArchiveEntry> PendingArchive { get; } = [];

    public int CheckpointCutoffIndex { get; set; }

    /// <summary>
    /// The single mutation-pipeline owner for this session's mutable settings
    /// (see <see cref="SessionSettings"/>). Null until a frontend attaches one
    /// at startup/reattach; frontends must mutate settings through it so
    /// validation, revision bumping, write-through persistence and change
    /// broadcasting happen in one place.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SessionSettings? Settings { get; set; }

    /// <summary>
    /// The context window resolved for the backend this session points at (see
    /// <c>ContextResolver</c>). Null until resolved; each session carries its own so
    /// sessions on different backends compact at their own thresholds. Not persisted.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public EffectiveContext? EffectiveContext { get; set; }

    /// <summary>
    /// The session's effective context size, or <paramref name="fallback"/> when no
    /// effective context has been resolved yet (or it reported size 0).
    /// </summary>
    public int ContextSizeOr(int fallback)
        => EffectiveContext is { Size: > 0 } ctx ? ctx.Size : fallback;

    public void AddMessage(Message message) => Messages.Add(message);
}

public sealed record TodoItem
{
    public required string Content { get; init; }
    public required string Status { get; init; }
    public string? ActiveForm { get; init; }
}
