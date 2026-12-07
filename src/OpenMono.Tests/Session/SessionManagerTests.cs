using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class SessionManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SessionManager _manager;

    public SessionManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var config = new AppConfig { DataDirectory = _tempDir };
        _manager = new SessionManager(config);
    }

    [Fact]
    public void CreateSession_ReturnsNewSession()
    {
        var session = SessionManager.CreateSession();
        session.Should().NotBeNull();
        session.Id.Should().StartWith("sess_");
        session.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveAndLoad_RoundTrips()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "Hello" });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "Hi there!" });

        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.Messages.Should().HaveCount(2);
        loaded.Messages[0].Role.Should().Be(MessageRole.User);
        loaded.Messages[0].Content.Should().Be("Hello");
        loaded.Messages[1].Role.Should().Be(MessageRole.Assistant);
        loaded.Messages[1].Content.Should().Be("Hi there!");
    }

    [Fact]
    public async Task SaveAndLoad_RoundTripsContextFieldsOnHeaderAndCheckpoints()
    {
        var session = SessionManager.CreateSession();
        session.Model = "m1";
        session.ActiveBackend = "gpu2";
        session.EffectiveContext = new EffectiveContext(32768, ContextSizeSource.Server, "http://x/v1", "m1", 1, null, DateTime.UtcNow);
        for (var i = 0; i < 4; i++)
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"m{i}" });
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "c1", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 2, Summary = "s",
            Model = "m1", Backend = "gpu2", ContextSize = 32768,
            CutoffAnchor = CheckpointEntry.AnchorFor(session.Messages[2]),
        });
        session.CheckpointCutoffIndex = 2;

        await _manager.SaveAsync(session, CancellationToken.None);
        var loaded = (await _manager.LoadAsync(session.Id, CancellationToken.None))!;

        loaded.Meta.PersistedContextSize.Should().Be(32768);
        loaded.Meta.PersistedContextSizeSource.Should().Be("server");
        loaded.Meta.WindowReconcilePending.Should().BeTrue();
        loaded.EffectiveContext.Should().BeNull("the live window is re-resolved per process");
        var cp = loaded.Checkpoints.Should().ContainSingle().Subject;
        cp.Model.Should().Be("m1");
        cp.Backend.Should().Be("gpu2");
        cp.ContextSize.Should().Be(32768);
        loaded.CheckpointCutoffIndex.Should().Be(2);
    }

    [Fact]
    public async Task Load_OldFormatFilesWithoutNewFields_LoadUnchanged()
    {
        var sessionsDir = Path.Combine(_tempDir, "sessions");
        const string id = "sess_oldformat01";
        var ts = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.WriteAllLines(Path.Combine(sessionsDir, $"2026-01-02_{id}.jsonl"),
        [
            $"{{\"session_id\":\"{id}\",\"started_at\":\"2026-01-02T03:04:05Z\",\"working_directory\":\"/w\",\"model\":\"old\",\"turn_count\":2,\"revision\":3}}",
            $"{{\"role\":\"user\",\"content\":\"a\",\"timestamp\":\"{ts:o}\"}}",
            $"{{\"role\":\"assistant\",\"content\":\"b\",\"timestamp\":\"{ts.AddSeconds(1):o}\"}}",
            $"{{\"role\":\"user\",\"content\":\"c\",\"timestamp\":\"{ts.AddSeconds(2):o}\"}}",
        ]);
        File.WriteAllText(Path.Combine(sessionsDir, $"2026-01-02_{id}.checkpoints.json"),
            $"[{{\"id\":\"c\",\"created_at\":\"{ts.AddSeconds(3):o}\",\"turn_index\":1,\"cutoff_message_index\":2,\"summary\":\"sum\",\"messages_compressed\":2}}]");

        var loaded = (await _manager.LoadAsync(id, CancellationToken.None))!;

        loaded.Model.Should().Be("old");
        loaded.Messages.Should().HaveCount(3);
        loaded.Meta.PersistedContextSize.Should().BeNull();
        var cp = loaded.Checkpoints.Should().ContainSingle().Subject;
        cp.Model.Should().BeNull();
        cp.CutoffAnchor.Should().BeNull();
        cp.MergedPrevious.Should().BeNull();
        loaded.CheckpointCutoffIndex.Should().Be(2);
    }

    [Fact]
    public async Task Load_DropsStaleCheckpoints_OutOfRange_AnchorMismatch_OrOlderThanCompaction()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys", Timestamp = DateTime.UtcNow.AddMinutes(-10) });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "[Conversation summary — 10 messages compacted, 0 large tool outputs evicted]\n\nS", Timestamp = DateTime.UtcNow.AddMinutes(-5) });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "Understood.", Timestamp = DateTime.UtcNow.AddMinutes(-5) });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "q", Timestamp = DateTime.UtcNow.AddMinutes(-4) });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "a", Timestamp = DateTime.UtcNow.AddMinutes(-3) });
        session.Checkpoints.AddRange(
        [
            // Taken before the compaction summary was written (pre-fix stale file).
            new CheckpointEntry { Id = "pre", CreatedAt = DateTime.UtcNow.AddMinutes(-8), TurnIndex = 1, CutoffMessageIndex = 3, Summary = "x" },
            // Cutoff beyond the message list (truncated file).
            new CheckpointEntry { Id = "range", CreatedAt = DateTime.UtcNow, TurnIndex = 2, CutoffMessageIndex = 50, Summary = "x" },
            // Anchor no longer matches the message at the cutoff.
            new CheckpointEntry { Id = "anchor", CreatedAt = DateTime.UtcNow, TurnIndex = 2, CutoffMessageIndex = 3, Summary = "x", CutoffAnchor = "9:1:1" },
            // Still valid.
            new CheckpointEntry { Id = "ok", CreatedAt = DateTime.UtcNow, TurnIndex = 3, CutoffMessageIndex = 3, Summary = "x", CutoffAnchor = CheckpointEntry.AnchorFor(session.Messages[3]) },
        ]);

        await _manager.SaveAsync(session, CancellationToken.None);
        var loaded = (await _manager.LoadAsync(session.Id, CancellationToken.None))!;

        loaded.Checkpoints.Select(c => c.Id).Should().Equal("ok");
        loaded.CheckpointCutoffIndex.Should().Be(3);
    }

    [Fact]
    public async Task CompactThenSave_RemovesCheckpointFile_AndReloadRestoresNoCheckpoints()
    {
        var session = SessionManager.CreateSession();
        for (var i = 0; i < 4; i++)
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"m{i}" });
        session.Checkpoints.Add(new CheckpointEntry { Id = "c", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 2, Summary = "s" });
        session.CheckpointCutoffIndex = 2;
        await _manager.SaveAsync(session, CancellationToken.None);
        Directory.GetFiles(Path.Combine(_tempDir, "sessions"), $"*_{session.Id}.checkpoints.json").Should().ContainSingle();

        // What the loop does after a compaction.
        session.Checkpoints.Clear();
        session.CheckpointCutoffIndex = 0;
        await _manager.SaveAsync(session, CancellationToken.None);

        Directory.GetFiles(Path.Combine(_tempDir, "sessions"), $"*_{session.Id}.checkpoints.json").Should().BeEmpty();
        var loaded = (await _manager.LoadAsync(session.Id, CancellationToken.None))!;
        loaded.Checkpoints.Should().BeEmpty();
        loaded.CheckpointCutoffIndex.Should().Be(0);
    }

    [Fact]
    public async Task LoadNonExistent_ReturnsNull()
    {
        var loaded = await _manager.LoadAsync("nonexistent", CancellationToken.None);
        loaded.Should().BeNull();
    }

    [Fact]
    public async Task ListSessions_OnlyReturnsSessionsFromSameDirectory()
    {

        var managerA = new SessionManager(new AppConfig
        {
            DataDirectory = _tempDir,
            WorkingDirectory = "/project/alpha"
        });
        var managerB = new SessionManager(new AppConfig
        {
            DataDirectory = _tempDir,
            WorkingDirectory = "/project/beta"
        });

        var sessionA = SessionManager.CreateSession();
        sessionA.AddMessage(new Message { Role = MessageRole.User, Content = "From alpha" });
        await managerA.SaveAsync(sessionA, CancellationToken.None);

        var sessionB = SessionManager.CreateSession();
        sessionB.AddMessage(new Message { Role = MessageRole.User, Content = "From beta" });
        await managerB.SaveAsync(sessionB, CancellationToken.None);

        var listA = await managerA.ListSessionsAsync(10, CancellationToken.None);
        var listB = await managerB.ListSessionsAsync(10, CancellationToken.None);

        listA.Should().HaveCount(1);
        listA[0].Id.Should().Be(sessionA.Id);

        listB.Should().HaveCount(1);
        listB[0].Id.Should().Be(sessionB.Id);
    }

    [Fact]
    public async Task ListSessions_HostWorkingDirectoryTakesPrecedenceOverWorkingDirectory()
    {

        var containerManager = new SessionManager(new AppConfig
        {
            DataDirectory = _tempDir,
            WorkingDirectory = "/workspace",
            HostWorkingDirectory = "/Users/dev/myproject"
        });
        var hostManager = new SessionManager(new AppConfig
        {
            DataDirectory = _tempDir,
            WorkingDirectory = "/workspace",
            HostWorkingDirectory = "/Users/dev/other"
        });

        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "Docker session" });
        await containerManager.SaveAsync(session, CancellationToken.None);

        var listContainer = await containerManager.ListSessionsAsync(10, CancellationToken.None);
        var listOther = await hostManager.ListSessionsAsync(10, CancellationToken.None);

        listContainer.Should().HaveCount(1);
        listContainer[0].WorkingDirectory.Should().Be("/Users/dev/myproject");
        listOther.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveAsync_PopulatesDigestFieldsInIndex()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "Refactor the parser" });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "ok" });
        session.TurnCount = 1;

        await _manager.SaveAsync(session, CancellationToken.None);

        var list = await _manager.ListSessionsAsync(10, CancellationToken.None);
        list.Should().HaveCount(1);
        var summary = list[0];
        summary.Title.Should().Be("Refactor the parser");
        summary.MessageCount.Should().Be(3);
        summary.LastActivityAt.Should().BeAfter(default);
        summary.LatestSummary.Should().BeNull();
    }

    [Fact]
    public async Task SaveAsync_PopulatesLatestSummaryFromCheckpoint()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "do x" });
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "c1",
            CreatedAt = DateTime.UtcNow,
            TurnIndex = 1,
            CutoffMessageIndex = 1,
            Summary = "did x",
        });

        await _manager.SaveAsync(session, CancellationToken.None);

        var list = await _manager.ListSessionsAsync(10, CancellationToken.None);
        list[0].LatestSummary.Should().Be("did x");
    }

    [Fact]
    public async Task LoadAsync_PreservesIdAndStartedAt_ForContinuousFile()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "first" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var reloaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        reloaded.Should().NotBeNull();
        reloaded!.Id.Should().Be(session.Id);
        reloaded.StartedAt.Should().Be(session.StartedAt);

        // Continuing the resumed session must append to the SAME file, not fork a new one.
        reloaded.AddMessage(new Message { Role = MessageRole.Assistant, Content = "second" });
        await _manager.SaveAsync(reloaded, CancellationToken.None);

        var files = Directory.GetFiles(Path.Combine(_tempDir, "sessions"), "*.jsonl");
        files.Should().HaveCount(1);

        var finalLoad = await _manager.LoadAsync(session.Id, CancellationToken.None);
        finalLoad!.Messages.Should().HaveCount(2);
    }

    [Fact]
    public async Task SaveAndLoad_RestoresModel()
    {
        var session = new SessionState { Model = "claude-opus-4" };
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Model.Should().Be("claude-opus-4");

        var list = await _manager.ListSessionsAsync(10, CancellationToken.None);
        list[0].Model.Should().Be("claude-opus-4");
    }

    [Fact]
    public async Task SaveAndLoad_RestoresSessionLevelState()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.TurnCount = 5;
        session.TotalTokensUsed = 1234;
        session.Meta.PlanMode = true;
        session.Todos.Add(new TodoItem { Content = "do x", Status = "in_progress" });

        await _manager.SaveAsync(session, CancellationToken.None);
        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);

        loaded!.TurnCount.Should().Be(5);
        loaded.TotalTokensUsed.Should().Be(1234);
        loaded.Meta.PlanMode.Should().BeTrue();
        loaded.Todos.Should().ContainSingle().Which.Content.Should().Be("do x");
    }

    [Fact]
    public async Task SaveAndLoad_RestoresGitProfileSelection()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.Meta.GitProfileName = "work";
        session.Meta.GitProfileTouched = true;
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Meta.GitProfileName.Should().Be("work");
        loaded.Meta.GitProfileTouched.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAndLoad_RestoresExplicitGitProfileOff()
    {
        // A null name + touched=true ("explicitly off") must survive the round
        // trip — that is what keeps /git off from silently re-enabling git.default
        // on resume.
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.Meta.GitProfileTouched = true; // GitProfileName stays null
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Meta.GitProfileName.Should().BeNull();
        loaded.Meta.GitProfileTouched.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAndLoad_UnsetGitProfile_StaysUnset()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Meta.GitProfileName.Should().BeNull();
        loaded.Meta.GitProfileTouched.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_RemovesSessionFilesAndIndexEntry()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "x" });
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "c", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 1, Summary = "s",
        });
        await _manager.SaveAsync(session, CancellationToken.None);

        await _manager.DeleteAsync(session.Id, CancellationToken.None);

        (await _manager.LoadAsync(session.Id, CancellationToken.None)).Should().BeNull();
        (await _manager.ListSessionsAsync(10, CancellationToken.None)).Should().BeEmpty();
        Directory.GetFiles(Path.Combine(_tempDir, "sessions"), $"*_{session.Id}*").Should().BeEmpty();
    }

    [Fact]
    public async Task LoadAsync_SkipsCorruptMessageLines()
    {
        var sessionsDir = Path.Combine(_tempDir, "sessions");
        Directory.CreateDirectory(sessionsDir);
        const string id = "deadbeef1234";
        var path = Path.Combine(sessionsDir, $"2026-01-01_{id}.jsonl");
        var lines = new[]
        {
            "{\"session_id\":\"" + id + "\",\"started_at\":\"2026-01-01T00:00:00Z\",\"working_directory\":\"\"}",
            "{\"role\":\"user\",\"content\":\"hello\"}",
            "{ this is not valid json",
            "{\"role\":\"assistant\",\"content\":\"hi\"}",
        };
        await File.WriteAllTextAsync(path, string.Join("\n", lines) + "\n");

        var loaded = await _manager.LoadAsync(id, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Messages.Should().HaveCount(2);
        loaded.Messages[0].Content.Should().Be("hello");
        loaded.Messages[1].Content.Should().Be("hi");
    }

    [Fact]
    public async Task LoadAsync_IgnoresCorruptCheckpointsSidecar()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "x" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var jsonl = Directory.GetFiles(Path.Combine(_tempDir, "sessions"), $"*_{session.Id}.jsonl")[0];
        await File.WriteAllTextAsync(jsonl.Replace(".jsonl", ".checkpoints.json"), "{ broken");

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Messages.Should().HaveCount(1);
        loaded.Checkpoints.Should().BeEmpty();
    }

    [Fact]
    public async Task ListSessionsAsync_ReturnsEmpty_OnCorruptIndex()
    {
        var sessionsDir = Path.Combine(_tempDir, "sessions");
        Directory.CreateDirectory(sessionsDir);
        await File.WriteAllTextAsync(Path.Combine(sessionsDir, "index.json"), "{ not valid json");

        var list = await _manager.ListSessionsAsync(10, CancellationToken.None);

        list.Should().BeEmpty();
    }

    [Fact]
    public async Task ListSessionsAsync_SkipsOrphanedIndexEntries()
    {
        var a = SessionManager.CreateSession();
        a.AddMessage(new Message { Role = MessageRole.User, Content = "a" });
        await _manager.SaveAsync(a, CancellationToken.None);
        var b = SessionManager.CreateSession();
        b.AddMessage(new Message { Role = MessageRole.User, Content = "b" });
        await _manager.SaveAsync(b, CancellationToken.None);

        // Delete b's jsonl directly, leaving its index entry orphaned.
        foreach (var f in Directory.GetFiles(Path.Combine(_tempDir, "sessions"), $"*_{b.Id}.jsonl"))
            File.Delete(f);

        var list = await _manager.ListSessionsAsync(10, CancellationToken.None);

        list.Select(s => s.Id).Should().Contain(a.Id).And.NotContain(b.Id);
    }

    [Fact]
    public async Task SaveAndLoad_RoundTrips_AllMutableSettings()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.Meta.ThinkingEnabled = true;
        session.Meta.ThinkingLevel = "medium";
        session.Meta.HostEnabled = true;
        session.Meta.AutoApproveWrites = true;
        session.Meta.Revision = 7;
        session.Meta.LastWriter = "acp";

        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.Meta.ThinkingEnabled.Should().BeTrue();
        loaded.Meta.ThinkingLevel.Should().Be("medium");
        loaded.Meta.HostEnabled.Should().BeTrue();
        loaded.Meta.AutoApproveWrites.Should().BeTrue();
        loaded.Meta.Revision.Should().Be(7);
        loaded.Meta.LastWriter.Should().Be("acp");
    }

    [Fact]
    public async Task Load_LegacyFileWithoutNewFields_DefaultsSafely()
    {
        // A pre-revision session file must load with defaults (null thinking =
        // profile default, revision 0), not throw.
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "old" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Meta.Revision.Should().Be(0);
        loaded.Meta.LastWriter.Should().BeNull();
    }

    [Fact]
    public async Task SaveAndLoad_LastWindowIsPersisted_ButNeverUsedAsTheLiveSize_AndReconcileIsFlagged()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.EffectiveContext = new EffectiveContext(65536, ContextSizeSource.Server, "http://test", null, null, null, DateTime.UtcNow);
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Meta.PersistedContextSize.Should().Be(65536);
        loaded.EffectiveContext.Should().BeNull("the window is re-measured per process, never read back as live");
        loaded.ContextSizeOr(1234).Should().Be(1234);
        loaded.Meta.WindowReconcilePending.Should().BeTrue();
    }

    [Fact]
    public async Task SaveAndLoad_NoResolvedWindow_PersistsNoSize()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        await _manager.SaveAsync(session, CancellationToken.None);

        var loaded = await _manager.LoadAsync(session.Id, CancellationToken.None);
        loaded!.Meta.PersistedContextSize.Should().BeNull();
        loaded.EffectiveContext.Should().BeNull();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
