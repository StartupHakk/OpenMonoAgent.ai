using System.Text;
using System.Text.Json;
using OpenMono.Config;

namespace OpenMono.Session;

public sealed class SessionManager
{
    private readonly string _sessionDir;
    private readonly string _workingDirectory;

    public SessionManager(AppConfig config)
    {
        _sessionDir = Path.Combine(config.DataDirectory, "sessions");
        _workingDirectory = config.HostWorkingDirectory ?? config.WorkingDirectory;
        Directory.CreateDirectory(_sessionDir);
    }

    public static SessionState CreateSession() => new();

    public async Task SaveAsync(SessionState session, CancellationToken ct)
    {
        var fileName = $"{session.StartedAt:yyyy-MM-dd}_{session.Id}.jsonl";
        var filePath = Path.Combine(_sessionDir, fileName);

        // Messages a compaction removed go to the append-only archive first; if that write
        // fails, the session file is not rewritten either, so nothing is lost.
        if (session.PendingArchive.Count > 0)
        {
            await SessionArchive.AppendAsync(ArchivePath(session), session.PendingArchive.ToList(), ct);
            session.PendingArchive.Clear();
        }

        var header = BuildHeader(session);

        var sb = new StringBuilder();
        sb.Append(JsonSerializer.Serialize(header, JsonOptions.Default)).Append('\n');
        foreach (var msg in session.Messages)
            sb.Append(JsonSerializer.Serialize(msg, JsonOptions.Default)).Append('\n');

        await WriteAllTextAtomicAsync(filePath, sb.ToString(), ct);

        var cpPath = Path.Combine(_sessionDir, $"{session.StartedAt:yyyy-MM-dd}_{session.Id}.checkpoints.json");
        if (session.Checkpoints.Count > 0)
        {
            await WriteAllTextAtomicAsync(cpPath,
                JsonSerializer.Serialize(session.Checkpoints, JsonOptions.Indented), ct);
        }
        else if (File.Exists(cpPath))
        {
            // No checkpoints (e.g. after a compaction): a leftover file would resurrect stale
            // checkpoints that point into the discarded message list on the next load.
            File.Delete(cpPath);
        }

        await UpdateIndexAsync(session, ct);
    }

    /// <summary>The session's compaction archive (see <see cref="SessionArchive"/>), next to its session file.</summary>
    public string ArchivePath(SessionState session) => Path.Combine(_sessionDir, SessionArchive.FileName(session));

    /// <summary>Archived compactions of a session, oldest first (empty when it was never compacted).</summary>
    public async Task<List<SessionArchive.Compaction>> LoadArchiveAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return [];
        var files = Directory.GetFiles(_sessionDir, $"*_{sessionId}{SessionArchive.FileSuffix}");
        return files.Length == 0 ? [] : await SessionArchive.ReadAsync(files[0], ct);
    }

    public async Task AppendMessageAsync(SessionState session, Message message, CancellationToken ct)
    {
        var fileName = $"{session.StartedAt:yyyy-MM-dd}_{session.Id}.jsonl";
        var filePath = Path.Combine(_sessionDir, fileName);

        if (!File.Exists(filePath) || new FileInfo(filePath).Length == 0)
        {
            var header = BuildHeader(session);
            await File.AppendAllTextAsync(filePath, JsonSerializer.Serialize(header, JsonOptions.Default) + "\n", ct);
        }

        var json = JsonSerializer.Serialize(message, JsonOptions.Default);
        await File.AppendAllTextAsync(filePath, json + "\n", ct);
    }

    public async Task<SessionState?> LoadAsync(string sessionId, CancellationToken ct)
    {

        if (string.IsNullOrWhiteSpace(sessionId) ||
            sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        var files = Directory.GetFiles(_sessionDir, $"*_{sessionId}.jsonl");
        if (files.Length == 0) return null;

        var lines = await File.ReadAllLinesAsync(files[0], ct);

        var headerLine = lines.FirstOrDefault(l => l.Contains("\"session_id\""));
        SessionHeader? header = headerLine is not null
            ? JsonSerializer.Deserialize<SessionHeader>(headerLine, JsonOptions.Default)
            : null;
        var session = header is not null
            ? new SessionState { Id = header.SessionId, StartedAt = header.StartedAt, Model = header.Model, ActiveBackend = header.ActiveBackend }
            : new SessionState { Id = sessionId };

        if (header is not null)
        {
            session.TurnCount = header.TurnCount;
            session.TotalTokensUsed = header.TotalTokens;
            session.Meta.PlanMode = header.PlanMode;
            session.Meta.GitProfileName = header.GitProfileName;
            session.Meta.GitProfileTouched = header.GitProfileTouched;
            session.Meta.ThinkingEnabled = header.ThinkingEnabled;
            session.Meta.ThinkingLevel = header.ThinkingLevel;
            session.Meta.HostEnabled = header.HostEnabled;
            session.Meta.AutoApproveWrites = header.AutoApproveWrites;
            session.Meta.Revision = header.Revision;
            session.Meta.LastWriter = header.LastWriter;
            session.Meta.PersistedContextSize = header.ContextSize;
            session.Meta.PersistedContextSizeSource = header.ContextSizeSource;
            if (header.Todos.Count > 0) session.Todos.AddRange(header.Todos);
            if (header.Plans.Count > 0)
            {
                session.Meta.Plans.Clear();
                session.Meta.Plans.AddRange(header.Plans);
                var lastPending = session.Meta.Plans.LastOrDefault(p => p.Status == PlanStatus.Pending);
                if (lastPending is not null)
                {
                    session.Meta.LastPlanId = lastPending.Id;
                    session.Meta.LastPlanContent = lastPending.Content;
                    session.Meta.LastPlanPath = lastPending.Path;
                }
            }

            // Restore the token tracker so compaction/checkpoint thresholds work
            // correctly after an ACP session reload, and mirror restored totals back into the
            // session-level counter exactly like ConversationLoop does on new turns.
            if (header.ApiCalls > 0 || header.TotalPromptTokens > 0)
            {
                session.Meta.TokenTracker = new TokenTracker();
                var tracker = session.Meta.TokenTracker;
                tracker.Restore(
                    header.TotalPromptTokens,
                    header.TotalCompletionTokens,
                    header.MaxPromptTokens,
                    header.ApiCalls,
                    header.LastPromptTokens);
                tracker.OnTotalsChanged = totals => session.TotalTokensUsed = totals;
            }
        }

        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            if (line.Contains("\"session_id\"")) continue;

            try
            {
                var msg = JsonSerializer.Deserialize<Message>(line, JsonOptions.Default);
                if (msg is not null)
                {
                    // Mode, Host state and host standing orders are carried by session-state
                    // notices in the conversation; system messages are kept without them.
                    if (msg.Role == MessageRole.System && msg.Content is not null)
                        msg = msg with { Content = HostStandingOrders.StripFrom(ModeInstructions.StripLeadingBanners(msg.Content)) };
                    session.AddMessage(msg);
                }
            }
            catch (JsonException ex)
            {
                OpenMono.Utils.Log.Warn($"Dropped a corrupt session message while loading: {ex.Message}");
            }
        }

        var cpPath = files[0].Replace(".jsonl", ".checkpoints.json");
        if (File.Exists(cpPath))
        {
            try
            {
                var cpJson = await File.ReadAllTextAsync(cpPath, ct);
                var checkpoints = JsonSerializer.Deserialize<List<CheckpointEntry>>(cpJson, JsonOptions.Default) ?? [];
                foreach (var cp in ValidCheckpoints(checkpoints, session.Messages, session.Id))
                    session.Checkpoints.Add(cp);

                if (session.Checkpoints.Count > 0)
                    session.CheckpointCutoffIndex = session.Checkpoints[^1].CutoffMessageIndex;
            }
            catch (JsonException ex)
            {
                OpenMono.Utils.Log.Warn($"Failed to load session checkpoints: {ex.Message}");
            }
        }

        session.Meta.WindowReconcilePending = true;
        return session;
    }

    /// <summary>Prefix of the summary message a compaction writes (see <see cref="Compactor"/>).</summary>
    private const string CompactionSummaryPrefix = "[Conversation summary";

    /// <summary>
    /// Keeps only checkpoints that still describe <paramref name="messages"/>: cutoff in range,
    /// recorded anchor still matching, and not older than the latest compaction summary
    /// (older files kept checkpoints across a compaction and would splice a stale summary).
    /// </summary>
    internal static List<CheckpointEntry> ValidCheckpoints(
        IReadOnlyList<CheckpointEntry> checkpoints, IReadOnlyList<Message> messages, string sessionId)
    {
        var lastCompaction = messages
            .Where(m => m.Role == MessageRole.User && m.Content?.StartsWith(CompactionSummaryPrefix, StringComparison.Ordinal) == true)
            .Select(m => (DateTime?)m.Timestamp)
            .LastOrDefault();

        var valid = new List<CheckpointEntry>(checkpoints.Count);
        foreach (var cp in checkpoints)
        {
            string? reason = null;
            if (!cp.LinesUpWith(messages))
                reason = $"cutoff {cp.CutoffMessageIndex} does not line up with {messages.Count} messages";
            else if (lastCompaction is { } t && cp.CreatedAt < t)
                reason = "taken before the latest compaction";

            if (reason is null)
                valid.Add(cp);
            else
                OpenMono.Utils.Log.Warn($"Session {sessionId}: dropped stale checkpoint {cp.Id} ({reason}).");
        }
        return valid;
    }

    public async Task DeleteAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId) ||
            sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return;

        foreach (var f in Directory.GetFiles(_sessionDir, $"*_{sessionId}.jsonl"))
            File.Delete(f);
        foreach (var f in Directory.GetFiles(_sessionDir, $"*_{sessionId}.checkpoints.json"))
            File.Delete(f);
        foreach (var f in Directory.GetFiles(_sessionDir, $"*_{sessionId}{SessionArchive.FileSuffix}"))
            File.Delete(f);

        ContentCache.DeleteForSession(Path.GetDirectoryName(_sessionDir)!, sessionId);

        var indexPath = Path.Combine(_sessionDir, "index.json");
        if (!File.Exists(indexPath)) return;

        var json = await File.ReadAllTextAsync(indexPath, ct);
        var sessions = JsonSerializer.Deserialize<List<SessionSummary>>(json, JsonOptions.Default) ?? [];
        if (sessions.RemoveAll(s => s.Id == sessionId) > 0)
            await WriteAllTextAtomicAsync(indexPath,
                JsonSerializer.Serialize(sessions, JsonOptions.Indented), ct);
    }

    public async Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(int limit, CancellationToken ct)
    {
        var indexPath = Path.Combine(_sessionDir, "index.json");
        if (!File.Exists(indexPath)) return [];

        List<SessionSummary> sessions;
        try
        {
            var json = await File.ReadAllTextAsync(indexPath, ct);
            sessions = JsonSerializer.Deserialize<List<SessionSummary>>(json, JsonOptions.Default) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }

        return sessions
            .Where(s => s.WorkingDirectory == _workingDirectory)
            .Where(s => Directory.GetFiles(_sessionDir, $"*_{s.Id}.jsonl").Length > 0)
            .OrderByDescending(s => s.LastActivityAt)
            .ThenByDescending(s => s.StartedAt)
            .Take(limit)
            .ToList();
    }

    private async Task UpdateIndexAsync(SessionState session, CancellationToken ct)
    {
        var indexPath = Path.Combine(_sessionDir, "index.json");
        List<SessionSummary> sessions = [];

        if (File.Exists(indexPath))
        {
            var json = await File.ReadAllTextAsync(indexPath, ct);
            sessions = JsonSerializer.Deserialize<List<SessionSummary>>(json, JsonOptions.Default) ?? [];
        }

        var existing = sessions.FindIndex(s => s.Id == session.Id);
        var firstUser = session.Messages.FirstOrDefault(m => m.Role == MessageRole.User)?.Content;
        var summary = new SessionSummary
        {
            Id = session.Id,
            StartedAt = session.StartedAt,
            LastActivityAt = session.Messages.Count > 0
                ? session.Messages[^1].Timestamp
                : session.StartedAt,
            TurnCount = session.TurnCount,
            TotalTokens = session.TotalTokensUsed,
            WorkingDirectory = _workingDirectory,
            FirstMessage = firstUser is { } c ? c[..Math.Min(100, c.Length)] : "",
            Title = SessionDigest.DeriveTitle(session.Messages),
            Model = session.Model ?? "",
            MessageCount = session.Messages.Count,
            LatestSummary = SessionDigest.DeriveLatestSummary(session.Checkpoints),
        };

        if (existing >= 0)
            sessions[existing] = summary;
        else
            sessions.Add(summary);

        await WriteAllTextAtomicAsync(indexPath,
            JsonSerializer.Serialize(sessions, JsonOptions.Indented), ct);
    }

    private SessionHeader BuildHeader(SessionState session)
    {
        var tracker = session.Meta.TokenTracker;
        return new SessionHeader
        {
            SessionId = session.Id,
            StartedAt = session.StartedAt,
            WorkingDirectory = _workingDirectory,
            Model = session.Model,
            ActiveBackend = session.ActiveBackend,
            TurnCount = session.TurnCount,
            TotalTokens = session.TotalTokensUsed,
            PlanMode = session.Meta.PlanMode,
            GitProfileName = session.Meta.GitProfileName,
            GitProfileTouched = session.Meta.GitProfileTouched,
            Todos = session.Todos,
            LastPromptTokens = tracker?.LastPromptTokens ?? 0,
            TotalPromptTokens = tracker?.TotalPromptTokens ?? 0,
            TotalCompletionTokens = tracker?.TotalCompletionTokens ?? 0,
            MaxPromptTokens = tracker?.MaxPromptTokens ?? 0,
            ApiCalls = tracker?.ApiCalls ?? 0,
            Plans = session.Meta.Plans.Count > 0 ? session.Meta.Plans.ToList() : new(),
            ThinkingEnabled = session.Meta.ThinkingEnabled,
            ThinkingLevel = session.Meta.ThinkingLevel,
            HostEnabled = session.Meta.HostEnabled,
            AutoApproveWrites = session.Meta.AutoApproveWrites,
            Revision = session.Meta.Revision,
            LastWriter = session.Meta.LastWriter,
            ContextSize = session.EffectiveContext?.Size ?? session.Meta.PersistedContextSize,
            ContextSizeSource = session.EffectiveContext is { } eff
                ? eff.Source.ToString().ToLowerInvariant()
                : session.Meta.PersistedContextSizeSource,
        };
    }

    private static async Task WriteAllTextAtomicAsync(string path, string content, CancellationToken ct)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tmp, content, ct);
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed record SessionSummary
{
    public required string Id { get; init; }
    public required DateTime StartedAt { get; init; }
    public DateTime LastActivityAt { get; init; }
    public int TurnCount { get; init; }
    public int TotalTokens { get; init; }
    public string WorkingDirectory { get; init; } = "";
    public string FirstMessage { get; init; } = "";
    public string Title { get; init; } = "";
    public string Model { get; init; } = "";
    public int MessageCount { get; init; }
    public string? LatestSummary { get; init; }
}

public sealed record SessionHeader
{
    public required string SessionId { get; init; }
    public required DateTime StartedAt { get; init; }
    public required string WorkingDirectory { get; init; }
    public string? Model { get; init; }

    /// <summary>Name of the inference backend the session points at (see
    /// <c>BackendRegistry</c>). Null → the "default" backend.</summary>
    public string? ActiveBackend { get; init; }

    public int TurnCount { get; init; }
    public int TotalTokens { get; init; }
    public bool PlanMode { get; init; }
    public string? GitProfileName { get; init; }
    public bool GitProfileTouched { get; init; }
    public List<TodoItem> Todos { get; init; } = new();

    // TokenTracker persistence — restored on load so compaction/checkpoint
    // thresholds work correctly in ACP sessions that resume from disk.
    public int LastPromptTokens { get; init; }
    public int TotalPromptTokens { get; init; }
    public int TotalCompletionTokens { get; init; }
    public int MaxPromptTokens { get; init; }
    public int ApiCalls { get; init; }

    /// <summary>Plan history (see <see cref="PlanRecord"/>). Empty for sessions
    /// saved before plan persistence existed.</summary>
    public List<PlanRecord> Plans { get; init; } = new();

    public bool ThinkingEnabled { get; init; }
    public string? ThinkingLevel { get; init; }
    public bool HostEnabled { get; init; }
    public bool AutoApproveWrites { get; init; }

    /// <summary>Monotonic revision counter for cross-process conflict detection.
    /// Bumped by SessionSettings on every mutation; higher revision wins on merge.</summary>
    public int Revision { get; init; }

    /// <summary>Which writer last bumped <see cref="Revision"> ("tui" or "acp"). Informational.</summary>
    public string? LastWriter { get; init; }

    /// <summary>Context window the session last ran with (null in older files).</summary>
    public int? ContextSize { get; init; }

    /// <summary>Where <see cref="ContextSize"/> came from: "server" | "configured" | "unknown".</summary>
    public string? ContextSizeSource { get; init; }
}
