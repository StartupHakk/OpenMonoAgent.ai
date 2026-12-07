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
/// Guards the cache-friendly prompt layout: the system message and the tool
/// definitions form the prompt PREFIX that llama.cpp-family servers KV-cache, so they
/// must be byte-identical across Plan/Build and across iterations. The authoritative
/// mode banner is appended EPHEMERALLY at the END of the request instead of prepended
/// to the system message, and is never persisted to the session.
/// </summary>
public class ModePromptTests : IDisposable
{
    private readonly string _tempDir;

    public ModePromptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-mode-prompt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ─── System message is byte-identical (and banner-free) ──────────────────────

    [Fact]
    public async Task SystemMessage_IsIdentical_PlanVsBuild()
    {
        var plan = await Capture(BuildRounds(TextRound()), planMode: true, hostEnabled: false);
        var build = await Capture(BuildRounds(TextRound()), planMode: false, hostEnabled: false);

        // Both requests must carry exactly the seeded system prompt, unchanged.
        plan.SystemContents.Should().OnlyContain(s => s == "SYSTEM");
        build.SystemContents.Should().OnlyContain(s => s == "SYSTEM");
        plan.SystemContents.Single().Should().Be(build.SystemContents.Single());
    }

    [Fact]
    public async Task SystemMessage_IsStableAcrossIterations()
    {
        // Two read rounds then text → three LLM requests; the system message must not
        // drift between them (this is what keeps the KV-cache prefix hot).
        var cap = await Capture(
            BuildRounds(ReadRound(0), ReadRound(1), TextRound()),
            planMode: false, hostEnabled: false);

        cap.SystemContents.Should().HaveCountGreaterThan(1);
        cap.SystemContents.Distinct().Should().HaveCount(1,
            "the system message must be byte-identical across every iteration");
        cap.SystemContents.Should().OnlyContain(s => !s.Contains("ACTIVE MODE") && !s.Contains("<current_mode>"),
            "the mode banner must never be prepended to the system message");
    }

    [Fact]
    public async Task TwoTurns_NoBannerLeaksIntoSession_AndSystemStable()
    {
        var (session, harness, _) = Build(BuildRounds(TextRound()), planMode: true, hostEnabled: false);

        await harness.RunTurnToken("one");
        var systemAfter1 = session.Messages.Single(m => m.Role == MessageRole.System).Content;

        await harness.RunTurnToken("two");
        var systemAfter2 = session.Messages.Single(m => m.Role == MessageRole.System).Content;

        systemAfter1.Should().Be("SYSTEM", "the seeded system prompt must never be modified");
        systemAfter2.Should().Be(systemAfter1, "the system prompt must be stable across turns");
        session.Messages.Should().NotContain(m =>
            m.Content != null && m.Content.Contains("<current_mode>"),
            "the ephemeral mode banner must never be persisted to the session");
    }

    // ─── Tool definitions are identical in Plan and Build ────────────────────────

    [Fact]
    public async Task ToolDefinitions_AreIdentical_PlanVsBuild()
    {
        var plan = await Capture(BuildRounds(TextRound()), planMode: true, hostEnabled: false);
        var build = await Capture(BuildRounds(TextRound()), planMode: false, hostEnabled: false);

        plan.ToolDefs.Should().NotBeNullOrEmpty();
        plan.ToolDefs.Should().Be(build.ToolDefs,
            "offering a different tool set per mode breaks the prompt prefix; plan mode is gated at dispatch");
    }

    // ─── Session-state notice: at the tail, appended only when the state changes ──

    [Fact]
    public async Task StateNotice_CarriesPlanMode_AtTheTail_AndIsStoredOnce()
    {
        var cap = await Capture(BuildRounds(TextRound()), planMode: true, hostEnabled: false);

        cap.LastContent.Should().StartWith(ModeInstructions.StateNoticePrefix);
        cap.LastContent.Should().Contain("ACTIVE MODE: PLAN");
        cap.SessionContents.Count(ModeInstructions.IsStateNotice).Should().Be(1,
            "the notice is appended to the conversation only when the state changes");
    }

    [Fact]
    public async Task StateNotice_CarriesBuildMode_AtTheTail_AndIsStoredOnce()
    {
        var cap = await Capture(BuildRounds(TextRound()), planMode: false, hostEnabled: false);

        cap.LastContent.Should().StartWith(ModeInstructions.StateNoticePrefix);
        cap.LastContent.Should().Contain("ACTIVE MODE: BUILD");
        cap.SessionContents.Count(ModeInstructions.IsStateNotice).Should().Be(1);
    }

    [Fact]
    public async Task StateNotice_IsNotRepeated_WhenTheStateIsUnchanged_AcrossTurns()
    {
        var (session, harness, _) = Build(BuildRounds(TextRound(), TextRound()), planMode: false, hostEnabled: false);

        await harness.RunTurnToken("one");
        await harness.RunTurnToken("two");

        session.Messages.Count(m => ModeInstructions.IsStateNotice(m.Content)).Should().Be(1,
            "an unchanged state must not add a new message (it would grow the prompt every turn)");
    }

    [Fact]
    public async Task AssistantLast_AppendsOneUserNotice_AndNoSecondSystem()
    {
        var (session, harness, llm) = Build([TextRound()], planMode: false, hostEnabled: false);
        // Seed so the last message is Assistant (no trailing user), then continue.
        session.Messages.Clear();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "SYSTEM" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "earlier" });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "earlier reply" });

        await harness.ContinueTurnToken();

        var req = llm.Requests.Last();
        req.SystemCount.Should().Be(1, "no second System message may ever be inserted");
        req.LastRole.Should().Be("User", "the session-state notice is a User message");
        req.LastContent.Should().StartWith(ModeInstructions.StateNoticePrefix);
        req.LastContent.Should().Contain("ACTIVE MODE: BUILD");
    }

    [Fact]
    public async Task UserLast_NeverAddsASecondSystemMessage()
    {
        var cap = await Capture(BuildRounds(TextRound()), planMode: false, hostEnabled: false);
        cap.SystemCounts.Should().OnlyContain(n => n == 1);
    }

    // ─── Plan mode blocks FileWrite at dispatch ──────────────────────────────────

    [Fact]
    public async Task PlanMode_FileWrite_IsRejected_AtDispatch_AndNoFileIsWritten()
    {
        var sentinel = Path.Combine(_tempDir, "should_not_exist.txt");
        var (session, harness, llm) = Build(BuildRounds(WriteRound(sentinel), TextRound()),
            planMode: true, hostEnabled: false);

        await harness.RunTurnToken();

        File.Exists(sentinel).Should().BeFalse("the plan-mode gate must prevent the tool from executing");
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.Tool &&
            m.Content != null &&
            m.Content.Contains(PlanModePolicy.BlockedMessage("FileWrite")),
            "the model must see the plan-mode blocked message as the tool result");
    }

    // ─── Harness ─────────────────────────────────────────────────────────────────

    private sealed record CapturedRequest(int SystemCount, string SystemContent, string LastRole, string LastContent, string ToolDefs);

    private sealed class CapturingLlm : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _roundIndex;

        public CapturingLlm(List<List<StreamChunk>> rounds) => _rounds = rounds;
        public List<CapturedRequest> Requests { get; } = new();

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var sys = messages.FirstOrDefault(m => m.Role == MessageRole.System);
            var last = messages[^1];
            Requests.Add(new CapturedRequest(
                messages.Count(m => m.Role == MessageRole.System),
                sys?.Content ?? "",
                last.Role.ToString(),
                last.Content ?? "",
                tools?.GetRawText() ?? "<null>"));

            var chunks = _roundIndex < _rounds.Count
                ? _rounds[_roundIndex]
                : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _roundIndex++;

            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }

    private (SessionState session, Harness harness, CapturingLlm llm) Build(
        List<List<StreamChunk>> rounds, bool planMode, bool hostEnabled)
    {
        // 0 disables each explore-budget stage. int.MaxValue would overflow the
        // NudgeAfter+FinishAfter sum in ExploreBudgetTracker and end the turn after
        // the first non-act tool batch, so the multi-round requests never happen.
        var config = new AppConfig
        {
            ExploreNudgeAfter = 0,
            ExploreFinishAfter = 0,
            PostSuccessFinishAfter = 0,
        };
        var llm = new CapturingLlm(rounds);

        var tools = new ToolRegistry();
        tools.Register(new NamedTool("FileRead", isReadOnly: true));
        tools.Register(new NamedTool("FileWrite", isReadOnly: false));

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "SYSTEM" });
        session.Meta.PlanMode = planMode;
        session.Meta.HostEnabled = hostEnabled;

        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var journal = new TurnJournal(Path.Combine(_tempDir, $"{Guid.NewGuid():N}.journal.jsonl"));
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer,
            config, session, journal: journal);
        return (session, new Harness(loop), llm);
    }

    private sealed class Harness(ConversationLoop loop)
    {
        public Task RunTurnToken(string prompt = "hi") => loop.RunTurnAsync(prompt, null, CancellationToken.None);
        public Task ContinueTurnToken() => loop.ContinueTurnAsync(CancellationToken.None);
    }

    private async Task<RequestCapture> Capture(List<List<StreamChunk>> rounds, bool planMode, bool hostEnabled)
    {
        var (session, harness, llm) = Build(rounds, planMode, hostEnabled);
        await harness.RunTurnToken();

        var req = llm.Requests.Last();
        return new RequestCapture(
            llm.Requests.Select(r => r.SystemContent).ToList(),
            llm.Requests.Select(r => r.SystemCount).ToList(),
            req.LastContent,
            req.ToolDefs,
            session.Messages.Select(m => m.Content ?? "").ToList());
    }

    private static List<List<StreamChunk>> BuildRounds(params List<StreamChunk>[] rounds) => [.. rounds];

    private static List<StreamChunk> TextRound() =>
        [new() { TextDelta = "Done.", IsComplete = false }, new() { IsComplete = true }];

    private static List<StreamChunk> Round(string id, string tool, string args) =>
        [new() { ToolCallDelta = new ToolCall { Id = id, Name = tool, Arguments = args }, IsComplete = false },
         new() { IsComplete = true }];

    private static List<StreamChunk> ReadRound(int i) =>
        Round($"r{i}", "FileRead", $"{{\"file_path\":\"/f{i}.txt\"}}");

    private static List<StreamChunk> WriteRound(string path) =>
        Round("w1", "FileWrite", $"{{\"file_path\":\"{path}\",\"content\":\"x\"}}");

    private sealed record RequestCapture(
        List<string> SystemContents,
        List<int> SystemCounts,
        string LastContent,
        string ToolDefs,
        List<string> SessionContents);

    private sealed class NamedTool(string name, bool isReadOnly) : ITool
    {
        public string Name => name;
        public string Description => "A named test tool";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => isReadOnly;

        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            if (name == "FileWrite" &&
                input.TryGetProperty("file_path", out var p) && p.GetString() is { } path)
            {
                try { File.WriteAllText(path, "written"); } catch { /* test sentinel */ }
            }
            return Task.FromResult(ToolResult.Success($"{name} ok"));
        }
    }
}
