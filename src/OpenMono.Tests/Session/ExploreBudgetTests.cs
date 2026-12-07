using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

/// <summary>
/// Covers the explore/read budget (nudge after N consecutive non-act tools, finish after N+M)
/// and the post-success wrap-up guard (nudge then finish when the model keeps wandering after a
/// successful edit + passing targeted test).
/// </summary>
public class ExploreBudgetTests : IDisposable
{
    private readonly string _tempDir;

    public ExploreBudgetTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-explore-budget-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ─── Explore/read budget ────────────────────────────────────────────────────

    [Fact]
    public async Task ExploreBudget_15NonActTools_InjectsNudge_ToolsStillRun()
    {
        var config = new AppConfig { ExploreNudgeAfter = 15, ExploreFinishAfter = 15, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 15; i++) rounds.Add(ReadRound(i));
        rounds.Add(TextRound());

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "Bash"]);
        await loop.RunTurnAsync("explore the repo", null, CancellationToken.None);

        // The 15th call still executed, and the nudge fired.
        session.Messages.Count(m => m.Role == MessageRole.Tool).Should().Be(15);
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Explore budget"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public async Task ExploreBudget_30NonActTools_FinishesTurn()
    {
        var config = new AppConfig { ExploreNudgeAfter = 15, ExploreFinishAfter = 15, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 30; i++) rounds.Add(ReadRound(i));
        rounds.Add(TextRound("Here is what I found."));   // the tool-less stop reply

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "Bash"]);
        await loop.RunTurnAsync("explore the repo", null, CancellationToken.None);

        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Explore budget"));
        session.Messages.Count(m => m.Role == MessageRole.Tool).Should().Be(30);
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("explore_without_act");

        // The guard notes are model-only: flagged internal, so a reload never shows them as chat.
        var notes = session.Messages.Where(m => m.Role == MessageRole.User && m.Content!.Contains("Explore budget")).ToList();
        notes.Should().NotBeEmpty().And.OnlyContain(m => m.IsInternal);
        OpenMono.Acp.AcpEndpoints.ProjectMessages(session.Messages)
            .Should().NotContain(h => h.Content.Contains("Explore budget"));

        // The turn ends with a final assistant reply, produced with no tools offered.
        var last = session.Messages[^1];
        last.Role.Should().Be(MessageRole.Assistant);
        last.Content.Should().Be("Here is what I found.");
        last.ToolCalls.Should().BeNull();
        _llm!.ToolsSeen[^1].Should().BeNull();
        _llm.ToolsSeen[0].Should().NotBeNull();
    }

    [Fact]
    public async Task ExploreBudget_Finish_StopReplyFails_EmitsFallbackReply()
    {
        var config = new AppConfig { ExploreNudgeAfter = 2, ExploreFinishAfter = 2, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 4; i++) rounds.Add(ReadRound(i));
        rounds.Add(null);   // the stop-reply call throws

        var (session, journal, loop) = Build(config, rounds, ["FileRead"]);
        await loop.RunTurnAsync("explore the repo", null, CancellationToken.None);

        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("explore_without_act");
        var last = session.Messages[^1];
        last.Role.Should().Be(MessageRole.Assistant);
        last.ToolCalls.Should().BeNull();
        last.Content.Should().Contain("explore_without_act").And.Contain("server unavailable");
    }

    [Fact]
    public async Task ExploreBudget_Finish_StopReplyEmpty_EmitsFallbackReply()
    {
        var config = new AppConfig { ExploreNudgeAfter = 2, ExploreFinishAfter = 2, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 4; i++) rounds.Add(ReadRound(i));
        rounds.Add(ReadRound(99));   // the model tries a tool call anyway — ignored, no text

        var (session, journal, loop) = Build(config, rounds, ["FileRead"]);
        await loop.RunTurnAsync("explore the repo", null, CancellationToken.None);

        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("explore_without_act");
        session.Messages.Count(m => m.Role == MessageRole.Tool).Should().Be(4);
        var last = session.Messages[^1];
        last.Role.Should().Be(MessageRole.Assistant);
        last.ToolCalls.Should().BeNull();
        last.Content.Should().StartWith("I stopped this turn (explore_without_act)");
    }

    [Fact]
    public async Task ExploreBudget_WritingShellCommands_DoNotTriggerBudget()
    {
        // Old thresholds on purpose: 40 writing Bash/HostExec calls must never count as exploring.
        var config = new AppConfig { ExploreNudgeAfter = 15, ExploreFinishAfter = 15, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 40; i++)
        {
            rounds.Add(i % 2 == 0
                ? BashRound($"b{i}", $"cd /workspace/server && dotnet ef database update --verbose{i}")
                : Round($"h{i}", "HostExec", $"{{\"command\":\"sed -i '' s/a/b/ file{i}.env\"}}"));
        }
        rounds.Add(TextRound());

        var (session, journal, loop) = Build(config, rounds, ["Bash", "HostExec"]);
        session.Meta.HostEnabled = true;
        await loop.RunTurnAsync("set up the database", null, CancellationToken.None);

        session.Messages.Count(m => m.Role == MessageRole.Tool).Should().Be(40);
        session.Messages.Should().NotContain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Explore budget"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public async Task ExploreBudget_ReadOnlyShellCommands_FinishAtDefaultThreshold()
    {
        var config = new AppConfig { PostSuccessFinishAfter = 0 };   // defaults: 25 + 25
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 50; i++)
            rounds.Add(BashRound($"b{i}", $"grep -rn needle{i} src | head -20"));
        rounds.Add(TextRound("Summary."));

        var (session, journal, loop) = Build(config, rounds, ["Bash"]);
        await loop.RunTurnAsync("look around", null, CancellationToken.None);

        session.Messages.Count(m => m.Role == MessageRole.Tool).Should().Be(50);
        session.Messages.Count(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Explore budget")).Should().Be(2);
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("explore_without_act");
        session.Messages[^1].Content.Should().Be("Summary.");
    }

    [Fact]
    public async Task ExploreBudget_ReadOnlyShellCommands_49DoNotFinish()
    {
        var config = new AppConfig { PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 49; i++)
            rounds.Add(BashRound($"b{i}", $"git log --oneline -n {i + 1}"));
        rounds.Add(TextRound());

        var (session, journal, loop) = Build(config, rounds, ["Bash"]);
        await loop.RunTurnAsync("look around", null, CancellationToken.None);

        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public async Task ExploreBudget_SuccessfulWrite_ResetsCounter()
    {
        // Nudge at 3, finish at 3+3=6 consecutive non-act tools. Interleaved successful
        // FileWrites keep the streak at 2 so neither fires.
        var config = new AppConfig { ExploreNudgeAfter = 3, ExploreFinishAfter = 3, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>
        {
            ReadRound(0), ReadRound(1),
            WriteRound("w1", "/src/a.cs"),
            ReadRound(2), ReadRound(3),
            WriteRound("w2", "/src/b.cs"),
            ReadRound(4), ReadRound(5),
            TextRound(),
        };

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "FileWrite"]);
        await loop.RunTurnAsync("do the thing", null, CancellationToken.None);

        session.Messages.Should().NotContain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Explore budget"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public async Task ExploreBudget_CreatePlanCountsAsAct()
    {
        var config = new AppConfig { ExploreNudgeAfter = 3, ExploreFinishAfter = 3, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>
        {
            ReadRound(0), ReadRound(1),
            Round("p1", "CreatePlan", "{}"),
            ReadRound(2), ReadRound(3),
            TextRound(),
        };

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "CreatePlan"]);
        await loop.RunTurnAsync("plan the thing", null, CancellationToken.None);

        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public void AppConfig_ExploreBudget_Defaults()
    {
        var config = new AppConfig();
        config.ExploreNudgeAfterValue.Should().Be(25);
        config.ExploreFinishAfterValue.Should().Be(25);
        config.PostSuccessFinishAfterValue.Should().Be(8);
    }

    [Fact]
    public void AppConfig_MergeFrom_AllowsZeroToDisable()
    {
        var config = new AppConfig();
        var source = new AppConfig { ExploreNudgeAfter = 0, ExploreFinishAfter = 0, PostSuccessFinishAfter = 0 };

        config.MergeFrom(source);

        config.ExploreNudgeAfterValue.Should().Be(0);
        config.ExploreFinishAfterValue.Should().Be(0);
        config.PostSuccessFinishAfterValue.Should().Be(0);
    }

    [Fact]
    public void ConfigLoader_SettingsFile_AcceptsZeroForExploreBudget()
    {
        var projectDir = Path.Combine(_tempDir, "proj", ".openmono");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "settings.json"),
            """{ "explore_nudge_after": 0, "explore_finish_after": 0, "post_success_finish_after": 0 }""");

        var config = LoadIsolated(Path.Combine(_tempDir, "proj"));

        config.ExploreNudgeAfterValue.Should().Be(0);
        config.ExploreFinishAfterValue.Should().Be(0);
        config.PostSuccessFinishAfterValue.Should().Be(0);
    }

    [Fact]
    public void ConfigLoader_EnvVars_AcceptZeroForExploreBudget()
    {
        Environment.SetEnvironmentVariable("OPENMONO_EXPLORE_NUDGE_AFTER", "0");
        Environment.SetEnvironmentVariable("OPENMONO_EXPLORE_FINISH_AFTER", "0");
        Environment.SetEnvironmentVariable("OPENMONO_POST_SUCCESS_FINISH_AFTER", "0");
        try
        {
            var config = LoadIsolated(_tempDir);

            config.ExploreNudgeAfterValue.Should().Be(0);
            config.ExploreFinishAfterValue.Should().Be(0);
            config.PostSuccessFinishAfterValue.Should().Be(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_EXPLORE_NUDGE_AFTER", null);
            Environment.SetEnvironmentVariable("OPENMONO_EXPLORE_FINISH_AFTER", null);
            Environment.SetEnvironmentVariable("OPENMONO_POST_SUCCESS_FINISH_AFTER", null);
        }
    }

    // ─── Post-success wrap-up ───────────────────────────────────────────────────

    [Fact]
    public async Task PostSuccess_WanderingAfterPassingTest_NudgesThenFinishes()
    {
        // K=1: first extra non-act call after (act + passing targeted test) nudges,
        // the second finishes the turn.
        var config = new AppConfig { ExploreNudgeAfter = 0, ExploreFinishAfter = 0, PostSuccessFinishAfter = 1 };
        var rounds = new List<List<StreamChunk>?>
        {
            WriteRound("w1", "/src/a.cs"),
            BashRound("b1", "dotnet test"),          // passes → arms the guard
            ReadRound(0),                              // extra #1 → wrap-up nudge
            EditRound("e1", "/src/a.cs"),             // in-scope edit → not an extra
            ReadRound(1),                              // extra #2 → finish
            TextRound(),
        };

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "FileWrite", "FileEdit", "Bash"]);
        await loop.RunTurnAsync("fix and test", null, CancellationToken.None);

        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Post-success wrap-up"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("post_success_wander");
    }

    [Fact]
    public async Task PostSuccess_OutOfScopeEditAttempt_CountsAsWander()
    {
        var config = new AppConfig { ExploreNudgeAfter = 0, ExploreFinishAfter = 0, PostSuccessFinishAfter = 1 };
        var rounds = new List<List<StreamChunk>?>
        {
            WriteRound("w1", "/src/a.cs"),
            BashRound("b1", "dotnet test src/OpenMono.Tests"), // passes → armed
            EditRound("e1", "/outside/x.cs"),                  // out-of-scope → extra #1 → nudge
            EditRound("e2", "/outside/y.cs"),                  // out-of-scope → extra #2 → finish
            TextRound(),
        };

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "FileWrite", "FileEdit", "Bash"]);
        await loop.RunTurnAsync("fix and test", null, CancellationToken.None);

        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Post-success wrap-up"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("post_success_wander");
    }

    [Fact]
    public async Task PostSuccess_DisabledByZero_NoNudgeNoFinish()
    {
        var config = new AppConfig { ExploreNudgeAfter = 0, ExploreFinishAfter = 0, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>
        {
            WriteRound("w1", "/src/a.cs"),
            BashRound("b1", "dotnet test"),
            ReadRound(0),
            ReadRound(1),
            ReadRound(2),
            TextRound(),
        };

        var (session, journal, loop) = Build(config, rounds, ["FileRead", "FileWrite", "Bash"]);
        await loop.RunTurnAsync("fix and test", null, CancellationToken.None);

        session.Messages.Should().NotContain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("Post-success wrap-up"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    // ─── Harness ────────────────────────────────────────────────────────────────

    private FakeLlmClient? _llm;

    private (SessionState session, TurnJournal journal, ConversationLoop loop) Build(
        AppConfig config, List<List<StreamChunk>?> rounds, params string[] toolNames)
    {
        var llm = _llm = new FakeLlmClient([.. rounds]);
        var tools = new ToolRegistry();
        foreach (var name in toolNames) tools.Register(new NamedTool(name));

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var journal = new TurnJournal(Path.Combine(_tempDir, $"{Guid.NewGuid():N}.journal.jsonl"));
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer,
            config, session, journal: journal);
        return (session, journal, loop);
    }

    private static AppConfig LoadIsolated(string workingDirectory)
    {
        var savedDataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        var isolated = Path.Combine(Path.GetTempPath(), $"openmono-explore-budget-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolated);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", isolated);
        try
        {
            return ConfigLoader.Load(workingDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", savedDataDir);
            try { Directory.Delete(isolated, recursive: true); } catch { }
        }
    }

    // ─── Round builders ─────────────────────────────────────────────────────────

    private static List<StreamChunk> TextRound(string text = "Done.") =>
    [
        new() { TextDelta = text, IsComplete = false },
        new() { IsComplete = true },
    ];

    private static List<StreamChunk> Round(string id, string tool, string args) =>
    [
        new() { ToolCallDelta = new ToolCall { Id = id, Name = tool, Arguments = args }, IsComplete = false },
        new() { IsComplete = true },
    ];

    // Unique args per round so the doom-loop detector (identical-signature repeat) does
    // not fire — this test targets the explore budget only.
    private static List<StreamChunk> ReadRound(int i) =>
        Round($"r{i}", "FileRead", $"{{\"file_path\":\"/f{i}.txt\"}}");

    private static List<StreamChunk> WriteRound(string id, string path) =>
        Round(id, "FileWrite", $"{{\"file_path\":\"{path}\",\"content\":\"x\"}}");

    private static List<StreamChunk> EditRound(string id, string path) =>
        Round(id, "FileEdit", $"{{\"file_path\":\"{path}\",\"old_string\":\"a\",\"new_string\":\"b\"}}");

    private static List<StreamChunk> BashRound(string id, string command) =>
        Round(id, "Bash", $"{{\"command\":\"{command}\"}}");

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<List<StreamChunk>?> _rounds;
        private int _roundIndex;

        /// <summary>The tool definitions passed on each call (null = no tools offered).</summary>
        public List<JsonElement?> ToolsSeen { get; } = [];

        /// <summary>A null round throws, simulating a failed request.</summary>
        public FakeLlmClient(List<List<StreamChunk>?> rounds) => _rounds = rounds;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ToolsSeen.Add(tools);
            var chunks = _roundIndex < _rounds.Count
                ? _rounds[_roundIndex]
                : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _roundIndex++;
            if (chunks is null)
                throw new InvalidOperationException("server unavailable");

            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }

    private sealed class NamedTool(string name) : ITool
    {
        public string Name => name;
        public string Description => "A named test tool";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => false;

        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success($"{name} ok"));
    }
}
