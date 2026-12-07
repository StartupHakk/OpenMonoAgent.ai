using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class AcpSessionStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _legacyDir;
    private readonly string _sessionsDir;
    private readonly AppConfig _cfg;
    private readonly AcpServerSettings _settings;

    public AcpSessionStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "openmono-acp-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        // legacy blobs (pre-unification) live here; the unified store writes under sessions/.
        _legacyDir = Path.Combine(_tempDir, "acp-sessions");
        _sessionsDir = Path.Combine(_tempDir, "sessions");
        _cfg = new AppConfig { DataDirectory = _tempDir };
        _cfg.Llm.Model = "test-model";

        // TTL > 0 keeps the existing expiry tests meaningful; never-expire is tested separately.
        _settings = new AcpServerSettings { SessionTtlHours = 24, SessionsDirectory = _legacyDir };
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch {  }
    }

    [Fact]
    public void Create_assigns_id_and_model_and_persists_to_disk()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var session = store.Create(model: "gpt-4o", _cfg);

        session.Id.Should().StartWith("sess_");
        session.Model.Should().Be("gpt-4o");

        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().HaveCount(1);
    }

    [Fact]
    public void Create_uses_cfg_default_model_when_model_arg_null()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var session = store.Create(model: null, _cfg);

        session.Model.Should().Be("test-model");
    }

    [Fact]
    public void Directory_is_the_unified_sessions_directory()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);
        store.Directory.Should().Be(_sessionsDir);
        Directory.Exists(store.Directory).Should().BeTrue();
    }

    [Fact]
    public void Round_trip_persistence_reloads_session_after_store_restart()
    {
        string id;
        DateTime started;
        using (var store = new AcpSessionStore(_cfg, _settings, startReaper: false))
        {
            var session = store.Create("gpt-4o", _cfg);
            session.TurnCount = 3;
            session.PlanMode = true;
            session.Messages.Add(new Message { Role = MessageRole.User, Content = "Hello" });
            session.Todos.Add(new TodoItem { Content = "Refactor auth", Status = "in_progress" });
            store.Save(session);
            id = session.Id;
            started = session.StartedAt;
        }

        using var reloaded = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var got = reloaded.TryGet(id);

        got.Should().NotBeNull();
        got!.Id.Should().Be(id);
        got.Model.Should().Be("gpt-4o");
        got.TurnCount.Should().Be(3);
        got.PlanMode.Should().BeTrue();
        got.Messages.Should().HaveCount(1);
        got.Messages[0].Content.Should().Be("Hello");
        got.Todos.Should().HaveCount(1);
        got.Todos[0].Content.Should().Be("Refactor auth");
        got.StartedAt.Should().BeCloseTo(started, TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public void TryGet_returns_null_for_unknown_id()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        store.TryGet("sess_doesnotexist").Should().BeNull();
        store.TryGet("not-a-valid-id").Should().BeNull();
        store.TryGet("").Should().BeNull();
    }

    [Fact]
    public void Default_session_id_uses_sess_prefix_format()
    {
        var state = new SessionState();
        state.Id.Should().StartWith("sess_");
    }

    [Fact]
    public void TryGet_accepts_legacy_bare_hex_session_id()
    {
        // Pre-standardization TUI sessions used a bare 12-hex id; the extension
        // must still be able to join them ("That session is no longer available" bug).
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var legacyId = Guid.NewGuid().ToString("N")[..12];
        var session = new AcpSession
        {
            State = new SessionState { Id = legacyId, StartedAt = DateTime.UtcNow, Model = "gpt-4o" },
            LastActivityAt = DateTime.UtcNow,
        };
        store.Save(session);

        var got = store.TryGet(legacyId);
        got.Should().NotBeNull();
        got!.Model.Should().Be("gpt-4o");
    }

    [Fact]
    public void Never_expires_when_ttl_is_zero()
    {
        var neverExpire = new AcpServerSettings { SessionTtlHours = 0, SessionsDirectory = _legacyDir };
        using var store = new AcpSessionStore(_cfg, neverExpire, startReaper: false);

        var session = store.Create("gpt-4o", _cfg);
        session.LastActivityAt = DateTime.UtcNow - TimeSpan.FromDays(365);
        store.Save(session);

        store.TryGet(session.Id).Should().NotBeNull("TTL=0 means sessions never expire");
        store.PurgeExpired(Timeout.InfiniteTimeSpan);
        store.TryGet(session.Id).Should().NotBeNull();
    }

    [Fact]
    public void PurgeExpired_deletes_live_session()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = store.Create("gpt-4o", _cfg);

        session.LastActivityAt = DateTime.UtcNow - TimeSpan.FromHours(1);
        store.Save(session);

        store.PurgeExpired(TimeSpan.FromMilliseconds(1));

        store.TryGet(session.Id).Should().BeNull();
        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().BeEmpty();
    }

    [Fact]
    public void TryGet_returns_null_and_deletes_when_live_session_past_ttl()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var session = store.Create("gpt-4o", _cfg);
        session.LastActivityAt = DateTime.UtcNow - TimeSpan.FromDays(30);
        store.Save(session);

        store.TryGet(session.Id).Should().BeNull();
        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().BeEmpty();
    }

    [Fact]
    public void Save_is_idempotent_and_updates_disk_on_each_call()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var session = store.Create("gpt-4o", _cfg);
        session.TurnCount = 1;
        store.Save(session);
        session.TurnCount = 2;
        store.Save(session);

        using var reloaded = new AcpSessionStore(_cfg, _settings, startReaper: false);
        reloaded.TryGet(session.Id)!.TurnCount.Should().Be(2);
    }

    [Fact]
    public void Concurrent_Create_produces_unique_ids_and_no_loss()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var ids = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.For(0, 100, _ => ids.Add(store.Create(null, _cfg).Id));

        ids.Should().HaveCount(100);
        ids.Distinct().Should().HaveCount(100);

        using var reloaded = new AcpSessionStore(_cfg, _settings, startReaper: false);
        foreach (var id in ids)
            reloaded.TryGet(id).Should().NotBeNull("session {0} must round-trip", id);
    }

    [Fact]
    public async Task Concurrent_Save_on_same_session_does_not_corrupt_disk()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = store.Create("gpt-4o", _cfg);
        session.Messages.Add(new Message { Role = MessageRole.User, Content = "hi" });

        var t1 = Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                session.TurnCount = i;
                store.Save(session);
            }
        });
        var t2 = Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                session.LastActivityAt = DateTime.UtcNow;
                store.Save(session);
            }
        });
        await Task.WhenAll(t1, t2);

        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().HaveCount(1);

        using var reloaded = new AcpSessionStore(_cfg, _settings, startReaper: false);
        reloaded.TryGet(session.Id).Should().NotBeNull();
    }

    [Fact]
    public void Round_trip_preserves_assistant_tool_calls_and_tool_results()
    {
        string id;
        using (var store = new AcpSessionStore(_cfg, _settings, startReaper: false))
        {
            var session = store.Create("gpt-4o", _cfg);
            session.Messages.Add(new Message { Role = MessageRole.User, Content = "delete /tmp/x" });
            session.Messages.Add(new Message
            {
                Role = MessageRole.Assistant,
                Content = "Sure.",
                ToolCalls = new()
                {
                    new ToolCall { Id = "call_1", Name = "Bash", Arguments = "{\"command\":\"rm /tmp/x\"}" },
                },
            });
            session.Messages.Add(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = "call_1",
                ToolName = "Bash",
                Content = "exit:0",
            });
            store.Save(session);
            id = session.Id;
        }

        using var reloaded = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var got = reloaded.TryGet(id)!;

        got.Messages.Should().HaveCount(3);

        var assistant = got.Messages[1];
        assistant.Role.Should().Be(MessageRole.Assistant);
        assistant.ToolCalls.Should().NotBeNull().And.HaveCount(1);
        assistant.ToolCalls![0].Id.Should().Be("call_1");
        assistant.ToolCalls[0].Name.Should().Be("Bash");
        assistant.ToolCalls[0].Arguments.Should().Be("{\"command\":\"rm /tmp/x\"}");

        var toolMsg = got.Messages[2];
        toolMsg.Role.Should().Be(MessageRole.Tool);
        toolMsg.ToolCallId.Should().Be("call_1");
        toolMsg.ToolName.Should().Be("Bash");
        toolMsg.Content.Should().Be("exit:0");
    }

    [Fact]
    public void Delete_removes_session_from_memory_and_disk()
    {
        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = store.Create("gpt-4o", _cfg);
        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().HaveCount(1);

        store.Delete(session.Id);

        store.TryGet(session.Id).Should().BeNull();
        Directory.GetFiles(_sessionsDir, $"*_{session.Id}.jsonl").Should().BeEmpty();
    }

    [Fact]
    public void Migrates_legacy_blob_into_unified_format_on_construction()
    {
        Directory.CreateDirectory(_legacyDir);
        var legacyPath = Path.Combine(_legacyDir, "sess_deadbeef.json");
        File.WriteAllText(legacyPath, """
            {"Id":"sess_deadbeef","StartedAt":"2026-01-01T00:00:00Z","Model":"gpt-4o",
             "TurnCount":2,"PlanMode":true,
             "Messages":[{"Role":"user","Content":"hello legacy"}]}
            """);

        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        var got = store.TryGet("sess_deadbeef");
        got.Should().NotBeNull();
        got!.Model.Should().Be("gpt-4o");
        got.TurnCount.Should().Be(2);
        got.PlanMode.Should().BeTrue();
        got.Messages.Should().ContainSingle().Which.Content.Should().Be("hello legacy");

        File.Exists(legacyPath).Should().BeFalse("the original blob is moved aside after migration");
        File.Exists(Path.Combine(_legacyDir, "migrated", "sess_deadbeef.json")).Should().BeTrue();
    }

    [Fact]
    public void Migration_quarantines_unparseable_legacy_blob()
    {
        Directory.CreateDirectory(_legacyDir);
        var bogusPath = Path.Combine(_legacyDir, "sess_garbage.json");
        File.WriteAllText(bogusPath, "{ this is not valid JSON");

        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        File.Exists(bogusPath).Should().BeFalse("the corrupt file must be renamed");
        File.Exists(bogusPath + ".corrupt").Should().BeTrue("renamed sidecar should appear");
        store.TryGet("sess_garbage").Should().BeNull();
    }

    [Fact]
    public void Migration_quarantines_blob_with_invalid_id()
    {
        Directory.CreateDirectory(_legacyDir);
        var p = Path.Combine(_legacyDir, "sess_badid.json");
        File.WriteAllText(p, "{\"Id\":\"sess_zzz!!!\",\"StartedAt\":\"2026-01-01T00:00:00Z\",\"Messages\":[]}");

        using var store = new AcpSessionStore(_cfg, _settings, startReaper: false);

        File.Exists(p).Should().BeFalse("a blob with an invalid id must be quarantined, not migrated");
        File.Exists(p + ".corrupt").Should().BeTrue();
        Directory.GetFiles(_sessionsDir, "*.jsonl").Should().BeEmpty("nothing should be migrated for an invalid id");
    }

    [Fact]
    public void Migration_skips_corrupt_files_without_throwing()
    {
        Directory.CreateDirectory(_legacyDir);
        File.WriteAllText(Path.Combine(_legacyDir, "sess_bad1.json"), "not json");
        File.WriteAllText(Path.Combine(_legacyDir, "sess_bad2.json"), "{ \"id\": broken }");

        Action ctor = () => { using var _ = new AcpSessionStore(_cfg, _settings, startReaper: false); };
        ctor.Should().NotThrow();
    }

    [Fact]
    public async Task RegisterPause_and_TryResolvePause_complete_the_TCS_with_response()
    {
        var session = NewBareSession();
        var tcs = session.RegisterPause("perm_abc", PendingResponseKind.Permission, "Bash|rm /tmp/x");

        session.TryResolvePause("perm_abc", new AcpPermissionResponse(Allow: true)).Should().BeTrue();
        tcs.Task.IsCompletedSuccessfully.Should().BeTrue();

        var response = await tcs.Task;
        response.Should().BeOfType<AcpPermissionResponse>().Which.Allow.Should().BeTrue();
    }

    [Fact]
    public void RegisterPause_with_duplicate_id_throws()
    {
        var session = NewBareSession();
        session.RegisterPause("perm_abc", PendingResponseKind.Permission, "Bash|rm /tmp/x");

        Action act = () => session.RegisterPause("perm_abc", PendingResponseKind.Permission, "Bash|something else");
        act.Should().Throw<InvalidOperationException>().WithMessage("*Duplicate pause id*");
    }

    [Fact]
    public void TryResolvePause_returns_false_for_unknown_id()
    {
        var session = NewBareSession();
        session.TryResolvePause("nope", new AcpCancelledResponse()).Should().BeFalse();
    }

    [Fact]
    public void CancelAllPending_cancels_outstanding_TCS_and_clears_registry()
    {
        var session = NewBareSession();
        var tcs1 = session.RegisterPause("perm_1", PendingResponseKind.Permission, "Bash|x");
        var tcs2 = session.RegisterPause("ask_1", PendingResponseKind.UserInput, "Which algorithm?");
        session.PendingIds.Should().BeEquivalentTo("perm_1", "ask_1");

        session.CancelAllPending();

        tcs1.Task.IsCanceled.Should().BeTrue();
        tcs2.Task.IsCanceled.Should().BeTrue();
        session.PendingIds.Should().BeEmpty();
    }

    [Fact]
    public void LookupPauseContext_returns_kind_and_contextKey_for_registered_pauses()
    {
        var session = NewBareSession();
        session.RegisterPause("perm_xyz", PendingResponseKind.Permission, "Bash|rm node_modules");
        session.RegisterPause("ask_xyz", PendingResponseKind.UserInput, "Which encryption?");

        session.LookupPauseContext("perm_xyz").Should().Be((PendingResponseKind.Permission, "Bash|rm node_modules"));
        session.LookupPauseContext("ask_xyz").Should().Be((PendingResponseKind.UserInput, "Which encryption?"));
        session.LookupPauseContext("missing").Should().BeNull();
    }

    [Fact]
    public void Session_exposes_a_shared_PermissionStore()
    {
        var session = NewBareSession();
        session.Store.Should().NotBeNull();
        session.Store.TryResolve("Bash|x").Should().BeNull();

        session.Store.Remember("Bash|x", allow: true, OpenMono.Permissions.GrantScope.Session);
        session.Store.Remember("Bash|y", allow: false, OpenMono.Permissions.GrantScope.Session);

        session.Store.TryResolve("Bash|x")!.Allow.Should().BeTrue();
        session.Store.TryResolve("Bash|y")!.Allow.Should().BeFalse();
        session.Store.TryResolve("Bash|never-asked").Should().BeNull();
    }

    [Fact]
    public void Session_has_no_general_user_input_cache()
    {
        // Free-form answers resolve the pause but are never remembered:
        // the store holds permission grants only.
        var session = NewBareSession();
        session.Store.TryResolve("which algorithm?").Should().BeNull();
    }

    [Fact]
    public void TryGet_DiskNewerThanLive_MergesNewerSettingsIntoCache()
    {
        // Simulates the cross-process divergence defect: a long-lived ACP store
        // holds a live session, while a *second* process (here, a second store
        // over the same data dir) mutates + saves newer settings. The next
        // TryGet on the first store must reload the newer on-disk state, not
        // hand back the stale cached copy.
        using var acp = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = acp.Create(model: "test-model", _cfg);
        var id = session.Id;

        // Second "process": load the same session, change thinking, bump revision, save.
        var sessionFile = Directory.GetFiles(_sessionsDir, $"*_{id}.jsonl")[0];
        using (var other = new AcpSessionStore(_cfg, _settings, startReaper: false))
        {
            var reloaded = other.TryGet(id)!;
            reloaded.State.Meta.ThinkingLevel = "medium";
            reloaded.State.Meta.ThinkingEnabled = true;
            reloaded.State.Meta.BumpRevision("tui");
            other.Save(reloaded);
        }

        // Filesystem mtimes have 1s granularity on some platforms — force a
        // strictly-newer stamp so the freshness probe fires deterministically.
        File.SetLastWriteTimeUtc(sessionFile, DateTime.UtcNow.AddSeconds(2));

        var after = acp.TryGet(id)!;

        after.State.Meta.ThinkingLevel.Should().Be("medium");
        after.State.Meta.ThinkingEnabled.Should().BeTrue();
    }

    [Fact]
    public void TryGet_DiskWithMoreCheckpointsButOlderRevision_DoesNotResurrectThem()
    {
        using var acp = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = acp.Create(model: "test-model", _cfg);
        var id = session.Id;
        for (var i = 0; i < 4; i++)
            session.State.AddMessage(new Message { Role = MessageRole.User, Content = $"m{i}" });
        session.State.Checkpoints.Add(new CheckpointEntry
        {
            Id = "old", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 2, Summary = "old summary",
        });
        session.State.CheckpointCutoffIndex = 2;
        acp.Save(session);
        var sessionFile = Directory.GetFiles(_sessionsDir, $"*_{id}.jsonl")[0];
        var cpFile = sessionFile.Replace(".jsonl", ".checkpoints.json");
        var staleCheckpoints = File.ReadAllText(cpFile);

        // Live process compacts: checkpoints dropped, revision bumped, saved.
        session.State.Checkpoints.Clear();
        session.State.CheckpointCutoffIndex = 0;
        session.State.Meta.BumpRevision("acp");
        acp.Save(session);
        File.Exists(cpFile).Should().BeFalse("saving with no checkpoints removes the file");

        // Another writer drops an older copy (lower revision) with the checkpoints back on disk.
        File.WriteAllText(cpFile, staleCheckpoints);
        var lines = File.ReadAllLines(sessionFile);
        lines[0] = lines[0].Replace($"\"revision\":{session.State.Meta.Revision}", "\"revision\":0");
        File.WriteAllLines(sessionFile, lines);
        File.SetLastWriteTimeUtc(sessionFile, DateTime.UtcNow.AddSeconds(2));

        var after = acp.TryGet(id)!;

        after.State.Checkpoints.Should().BeEmpty("a lower-revision copy must not resurrect checkpoints dropped by compaction");
    }

    [Fact]
    public void TryGet_DiskWithNewerRevision_AdoptsItsCheckpoints()
    {
        using var acp = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = acp.Create(model: "test-model", _cfg);
        var id = session.Id;
        for (var i = 0; i < 4; i++)
            session.State.AddMessage(new Message { Role = MessageRole.User, Content = $"m{i}" });
        acp.Save(session);
        var sessionFile = Directory.GetFiles(_sessionsDir, $"*_{id}.jsonl")[0];

        using (var other = new AcpSessionStore(_cfg, _settings, startReaper: false))
        {
            var reloaded = other.TryGet(id)!;
            reloaded.State.Checkpoints.Add(new CheckpointEntry
            {
                Id = "new", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 2, Summary = "s",
                CutoffAnchor = CheckpointEntry.AnchorFor(reloaded.State.Messages[2]),
            });
            reloaded.State.CheckpointCutoffIndex = 2;
            reloaded.State.Meta.BumpRevision("tui");
            other.Save(reloaded);
        }
        File.SetLastWriteTimeUtc(sessionFile, DateTime.UtcNow.AddSeconds(2));

        var after = acp.TryGet(id)!;

        after.State.Checkpoints.Should().ContainSingle(c => c.Id == "new");
    }

    [Fact]
    public async Task TryGet_CacheFresherThanDisk_ReturnsCachedUnchanged()
    {
        using var acp = new AcpSessionStore(_cfg, _settings, startReaper: false);
        var session = acp.Create(model: "test-model", _cfg);
        await session.Settings!.SetPlanModeAsync(false);
        var id = session.Id;

        // Even if an old file lingers, a live copy with a fresh stamp is returned
        // without a spurious reload overwriting the newer in-memory value.
        var after = acp.TryGet(id)!;
        ReferenceEquals(after, session).Should().BeTrue();
        after.PlanMode.Should().BeFalse();
    }

    private static AcpSession NewBareSession() => new()
    {
        State = new SessionState
        {
            Id = "sess_test",
            StartedAt = DateTime.UtcNow,
            Model = "test-model",
        },
    };

    // #10: a session bound to a non-default backend must resolve its reasoning
    // profile from THAT backend's advertised capability, not the default endpoint.
    // Seed a capability cache keyed to the 'active' backend's endpoint only, so a
    // wrong (default) lookup yields the generic test-model profile instead.
    private (AppConfig cfg, BackendRegistry backends) ReasoningBackendFixture()
    {
        const string activeEndpoint = "http://active-backend:8080/v1";
        const string defaultEndpoint = "http://default-backend:11434/v1";
        var backends = new BackendRegistry(new BackendDefinition { Name = "default", Endpoint = defaultEndpoint });
        backends.Add(new BackendDefinition { Name = "active", Endpoint = activeEndpoint });
        // Only the active backend advertises levels; the default resolves to none.
        _cfg.Capabilities.Set(activeEndpoint, "test-model", new ServerReasoningInfo
        {
            EffortLevels = ["low", "medium", "high"],
            EffortDefaultLevel = "medium",
        });
        _cfg.Llm.ReasoningEffort = null; // force the profile default, not an override
        return (_cfg, backends);
    }

    [Fact]
    public void Create_seeds_thinking_from_active_backend_profile()
    {
        var (cfg, backends) = ReasoningBackendFixture();
        using var store = new AcpSessionStore(cfg, _settings, startReaper: false, backends);

        var session = store.Create(model: "test-model", cfg, backendName: "active");

        // Active backend advertises default "medium"; the default backend has none.
        session.State.Meta.ThinkingLevel.Should().Be("medium");
        session.State.Meta.ThinkingEnabled.Should().BeTrue();
    }

    [Fact]
    public void TryGet_seeds_legacy_thinking_from_active_backend_profile()
    {
        // Save() caches in _live, so the load-path seed only runs after a
        // store restart — same pattern as the round-trip persistence test.
        var (cfg, backends) = ReasoningBackendFixture();
        string id;
        using (var store = new AcpSessionStore(cfg, _settings, startReaper: false, backends))
        {
            id = Guid.NewGuid().ToString("N")[..12];
            // A persisted session with no ThinkingLevel (legacy) bound to 'active'.
            store.Save(new AcpSession
            {
                State = new SessionState { Id = id, StartedAt = DateTime.UtcNow, Model = "test-model", ActiveBackend = "active" },
                LastActivityAt = DateTime.UtcNow,
            });
        }

        var (_, backends2) = ReasoningBackendFixture();
        using var reloaded = new AcpSessionStore(cfg, _settings, startReaper: false, backends2);
        var got = reloaded.TryGet(id);

        got.Should().NotBeNull();
        got!.State.Meta.ThinkingLevel.Should().Be("medium");
        got!.State.Meta.ThinkingEnabled.Should().BeTrue();
    }

    [Fact]
    public void AttachSettings_reasoning_profile_follows_active_backend()
    {
        var (cfg, backends) = ReasoningBackendFixture();
        using var store = new AcpSessionStore(cfg, _settings, startReaper: false, backends);
        var session = store.Create(model: "test-model", cfg, backendName: "active");

        // The live settings profile must carry the active backend's advertised
        // levels; a default-endpoint lookup yields none for test-model.
        session.Settings!.ReasoningProfile.Levels.Should().Contain("medium");
    }
}
