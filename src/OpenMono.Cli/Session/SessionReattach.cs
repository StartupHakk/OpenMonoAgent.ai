namespace OpenMono.Session;

public static class SessionReattach
{
    public static void Apply(SessionState live, SessionState loaded)
    {
        var liveSystems = live.Messages.Where(m => m.Role == MessageRole.System).ToList();
        var systemMessages = liveSystems.Count > 0
            ? liveSystems
            : loaded.Messages.Where(m => m.Role == MessageRole.System).ToList();

        live.Id = loaded.Id;
        live.StartedAt = loaded.StartedAt;
        live.Model = loaded.Model;

        live.Messages.Clear();
        foreach (var sys in systemMessages)
            live.Messages.Add(sys);
        foreach (var msg in loaded.Messages.Where(m => m.Role != MessageRole.System))
            live.Messages.Add(msg);

        live.TurnCount = loaded.TurnCount;
        live.TotalTokensUsed = loaded.TotalTokensUsed;

        live.Checkpoints.Clear();
        foreach (var cp in loaded.Checkpoints)
            live.Checkpoints.Add(cp);
        live.CheckpointCutoffIndex = loaded.CheckpointCutoffIndex;

        live.Todos.Clear();
        foreach (var todo in loaded.Todos)
            live.Todos.Add(todo);

        SessionMetaMerger.Merge(live, loaded);

        // The resumed session may run on another backend/model than the live one: drop the
        // live window so it is re-resolved for the resumed backend, and remember the window
        // the resumed session last ran with so a smaller one triggers a fold.
        live.EffectiveContext = null;
        live.Meta.PersistedContextSize = loaded.Meta.PersistedContextSize;
        live.Meta.PersistedContextSizeSource = loaded.Meta.PersistedContextSizeSource;
        live.Meta.WindowReconcilePending = true;

        SessionConsistency.Repair(live);
    }
}
