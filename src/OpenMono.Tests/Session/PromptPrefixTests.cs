using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

/// <summary>
/// Requests keep an append-only prefix: the system message and the tool list are the same on
/// every call, and mode and Host state reach the model as session-state notices appended to the
/// conversation.
/// </summary>
public class PromptPrefixTests
{
    private const string SystemText = "You are OpenMono.ai, test system prompt.";
    private const string Rule = "─────────────────────────────────────────────────────────────\n\n";
    private const string HostOffBanner = "[HOST MODE: OFF — test host banner.]";

    private static string BannerBlock(bool plan) =>
        (plan
            ? "⚠ ACTIVE MODE: PLAN (read-only). Test banner.\nTools you CAN use right now (read-only): FileRead, Glob.\n" + Rule
            : "✅ ACTIVE MODE: BUILD — test banner.\n" + Rule)
        + HostOffBanner + "\n\n";

    // ------------------------------------------------------------ requests

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunTurn_MultipleLlmCalls_EachRequestExtendsThePreviousOne(bool planMode)
    {
        const int toolRounds = 4;
        var rounds = Enumerable.Range(0, toolRounds).Select(i => Call($"t{i}", "TestTool")).ToList();
        rounds.Add(Text("Done!"));
        var h = Harness(rounds, planMode);

        await h.Loop.RunTurnAsync("do things", null, CancellationToken.None);

        h.Llm.Requests.Should().HaveCount(toolRounds + 1);
        h.Session.Messages[0].Content.Should().Be(SystemText);
        foreach (var r in h.Llm.Requests)
        {
            r.Messages[0].Content.Should().Be(SystemText);
            r.ToolsJson.Should().Be(h.Llm.Requests[0].ToolsJson);
        }
        for (var i = 1; i < h.Llm.Requests.Count; i++)
        {
            var prev = h.Llm.Requests[i - 1].Messages;
            h.Llm.Requests[i].Messages.Take(prev.Count).Should().Equal(prev, "each request only appends to the previous one");
        }
        Notices(h.Session).Should().ContainSingle();
        h.Session.Messages[1].Content.Should().Be("do things");
        ModeInstructions.IsStateNotice(h.Session.Messages[2].Content).Should().BeTrue();
    }

    [Fact]
    public async Task ModeSwitch_AppendsNotice_AndKeepsToolsAndHistoryPrefix()
    {
        var h = Harness([Text("a"), Text("b")], planMode: true);

        await h.Loop.RunTurnAsync("one", null, CancellationToken.None);
        h.Session.Meta.PlanMode = false;
        await h.Loop.RunTurnAsync("two", null, CancellationToken.None);

        AssertSwitchKeepsPrefix(h);
        var notices = Notices(h.Session);
        notices.Should().HaveCount(2);
        notices[0].Should().Contain("mode=plan");
        notices[1].Should().Contain("mode=build");
        h.Llm.Requests[1].Messages[^1].Content.Should().Be(notices[1]);
    }

    [Fact]
    public async Task HostToggle_AppendsNotice_AndKeepsToolsAndHistoryPrefix()
    {
        var h = Harness([Text("a"), Text("b"), Text("c")], planMode: false);

        await h.Loop.RunTurnAsync("one", null, CancellationToken.None);
        h.Session.Meta.HostEnabled = true;
        await h.Loop.RunTurnAsync("two", null, CancellationToken.None);
        h.Session.Meta.HostEnabled = false;
        await h.Loop.RunTurnAsync("three", null, CancellationToken.None);

        AssertSwitchKeepsPrefix(h);
        var notices = Notices(h.Session);
        notices.Should().HaveCount(3);
        notices[0].Should().Contain("host=off");
        notices[1].Should().Contain("host=on");
        notices[2].Should().Contain("host=off");
    }

    [Fact]
    public async Task UnchangedState_DoesNotAppendAnotherNotice()
    {
        var h = Harness([Text("a"), Text("b")], planMode: true);

        await h.Loop.RunTurnAsync("one", null, CancellationToken.None);
        await h.Loop.RunTurnAsync("two", null, CancellationToken.None);

        Notices(h.Session).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ToolList_IsTheFullSortedSet_InEveryModeAndHostState(bool planMode, bool hostEnabled)
    {
        var h = Harness([Text("a")], planMode, hostEnabled);

        await h.Loop.RunTurnAsync("one", null, CancellationToken.None);

        var names = JsonDocument.Parse(h.Llm.Requests[0].ToolsJson).RootElement.EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToList();
        names.Should().Equal("HostExec", "TestTool", "WriteTool");
    }

    // --------------------------------------------------------------- gates

    [Fact]
    public async Task PlanMode_WriteToolCall_IsRejectedWithoutRunning()
    {
        var h = Harness([Call("w1", "WriteTool"), Text("done")], planMode: true);

        await h.Loop.RunTurnAsync("write it", null, CancellationToken.None);

        h.WriteTool.Executed.Should().BeFalse();
        ToolResultFor(h.Session, "w1").Should().Contain("not available in Plan mode");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostOff_HostExecCall_IsRejectedWithoutRunning(bool planMode)
    {
        var h = Harness([Call("h1", "HostExec", """{"command":"ls"}"""), Text("done")], planMode, hostEnabled: false);

        await h.Loop.RunTurnAsync("list the host", null, CancellationToken.None);

        ToolResultFor(h.Session, "h1").Should().Contain("Host mode is OFF");
    }

    // -------------------------------------------------------------- notice

    [Fact]
    public void StateNotice_DescribesModeAndHost_WithStandingOrdersOnlyWhileHostIsOn()
    {
        var on = ModeInstructions.StateNotice(true, ["FileRead", "HostExec"], true, "[HOST MODE — test orders]");
        var off = ModeInstructions.StateNotice(false, ["FileRead"], false, "[HOST MODE — test orders]");

        ModeInstructions.IsStateNotice(on).Should().BeTrue();
        ModeInstructions.IsStateNotice(off).Should().BeTrue();
        on.Should().Contain("mode=plan; host=on").And.Contain("ACTIVE MODE: PLAN").And.Contain("[HOST MODE — test orders]");
        off.Should().Contain("mode=build; host=off").And.Contain("ACTIVE MODE: BUILD").And.NotContain("test orders");
        ModeInstructions.IsStateNotice("hello").Should().BeFalse();
        ModeInstructions.IsStateNotice(null).Should().BeFalse();
    }

    [Fact]
    public void ProjectMessages_HidesStateNotices()
    {
        var notice = ModeInstructions.StateNotice(true, ["FileRead"], false, null);
        var history = AcpEndpoints.ProjectMessages(
        [
            new Message { Role = MessageRole.System, Content = SystemText },
            new Message { Role = MessageRole.User, Content = "hi" },
            new Message { Role = MessageRole.User, Content = notice },
            new Message { Role = MessageRole.Assistant, Content = "hello" },
        ]);

        history.Should().HaveCount(2);
    }

    // -------------------------------------------------------- system prompt

    [Fact]
    public async Task SystemPrompt_PutsStaticSectionsFirst_AndGitAndEnvironmentLast()
    {
        var work = Path.Combine(Path.GetTempPath(), "oma-order-" + Guid.NewGuid().ToString("N"));
        var data = work + "-data";
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        try
        {
            File.WriteAllText(Path.Combine(work, "OPENMONO.md"), "Project rule for the test.");
            var playbooks = new PlaybookRegistry();
            playbooks.Register(new PlaybookDefinition { Name = "pb-test", Description = "test playbook" });

            var prompt = await OpenMono.Utils.SystemPrompt.BuildAsync(
                new AppConfig { WorkingDirectory = work, DataDirectory = data }, null, playbooks);

            var baseEnd = OpenMono.Utils.SystemPrompt.Base.Length;
            var playbookAt = prompt.IndexOf("\n# Available Playbooks", baseEnd, StringComparison.Ordinal);
            var projectAt = prompt.IndexOf("\n# Project Instructions", baseEnd, StringComparison.Ordinal);
            var envAt = prompt.IndexOf("\n# Environment", baseEnd, StringComparison.Ordinal);
            prompt.Should().StartWith(OpenMono.Utils.SystemPrompt.Base);
            playbookAt.Should().BePositive();
            projectAt.Should().BeGreaterThan(playbookAt);
            envAt.Should().BeGreaterThan(projectAt);
            var stackAt = prompt.IndexOf("\n# Project Stack", baseEnd, StringComparison.Ordinal);
            if (stackAt >= 0)
                stackAt.Should().BeInRange(playbookAt, projectAt);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
            Directory.Delete(data, recursive: true);
        }
    }

    // --------------------------------------------------- stored system messages

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void StripLeadingBanners_RemovesStackedPlanBanners(int count)
    {
        var stacked = string.Concat(Enumerable.Repeat(BannerBlock(plan: true), count)) + SystemText;
        ModeInstructions.StripLeadingBanners(stacked).Should().Be(SystemText);
    }

    [Fact]
    public void StripLeadingBanners_RemovesMixedPlanAndBuildBanners_AndKeepsBodyIntact()
    {
        var body = SystemText + "\n\n# Memory\n- a ⚠ ACTIVE MODE: PLAN mentioned later in the body is kept.\n";
        var stacked = BannerBlock(true) + BannerBlock(false) + BannerBlock(true) + body;
        ModeInstructions.StripLeadingBanners(stacked).Should().Be(body);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData(SystemText, SystemText)]
    public void StripLeadingBanners_LeavesOtherContentUnchanged(string? input, string expected)
    {
        ModeInstructions.StripLeadingBanners(input).Should().Be(expected);
    }

    [Fact]
    public async Task SessionManager_LoadAsync_StripsBannersAndStandingOrdersFromSystemMessage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oma-banner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manager = new SessionManager(new AppConfig { DataDirectory = dir });
            var stored = string.Concat(Enumerable.Repeat(BannerBlock(plan: true), 3)) + SystemText +
                         "\n\n[HOST MODE — standing orders for this test]\n- use HostExec";
            var session = SessionManager.CreateSession();
            session.AddMessage(new Message { Role = MessageRole.System, Content = stored });
            session.AddMessage(new Message { Role = MessageRole.User, Content = "hello" });
            await manager.SaveAsync(session, CancellationToken.None);

            var loaded = await manager.LoadAsync(session.Id, CancellationToken.None);

            loaded.Should().NotBeNull();
            loaded!.Messages.First(m => m.Role == MessageRole.System).Content.Should().Be(SystemText);
            loaded.Messages.First(m => m.Role == MessageRole.User).Content.Should().Be("hello");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------- helpers

    private sealed record HarnessParts(
        ConversationLoop Loop, SessionState Session, RecordingLlmClient Llm, WriteTestTool WriteTool);

    private static HarnessParts Harness(List<List<StreamChunk>> rounds, bool planMode, bool hostEnabled = false)
    {
        var llm = new RecordingLlmClient(rounds);
        var write = new WriteTestTool();
        var tools = new ToolRegistry();
        tools.Register(new ReadOnlyTestTool());
        tools.Register(write);
        tools.Register(new HostExecTool());

        var session = new SessionState();
        session.Meta.PlanMode = planMode;
        session.Meta.HostEnabled = hostEnabled;
        session.AddMessage(new Message { Role = MessageRole.System, Content = SystemText });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session);
        return new HarnessParts(loop, session, llm, write);
    }

    private static void AssertSwitchKeepsPrefix(HarnessParts h)
    {
        for (var i = 1; i < h.Llm.Requests.Count; i++)
        {
            var prev = h.Llm.Requests[i - 1];
            var next = h.Llm.Requests[i];
            next.ToolsJson.Should().Be(prev.ToolsJson, "the tool list does not change on a switch");
            next.Messages[0].Content.Should().Be(SystemText);
            next.Messages.Take(prev.Messages.Count).Should().Equal(prev.Messages, "a switch only appends");
        }
    }

    private static List<string> Notices(SessionState session) =>
        session.Messages
            .Where(m => m.Role == MessageRole.User && ModeInstructions.IsStateNotice(m.Content))
            .Select(m => m.Content!)
            .ToList();

    private static string ToolResultFor(SessionState session, string callId) =>
        session.Messages.Single(m => m.Role == MessageRole.Tool && m.ToolCallId == callId).Content ?? "";

    private static List<StreamChunk> Call(string id, string name, string args = "{}") =>
    [
        new StreamChunk { ToolCallDelta = new ToolCall { Id = id, Name = name, Arguments = args } },
        new StreamChunk { IsComplete = true },
    ];

    private static List<StreamChunk> Text(string text) =>
        [new StreamChunk { TextDelta = text }, new StreamChunk { IsComplete = true }];

    private sealed record RecordedRequest(List<Message> Messages, string ToolsJson);

    private sealed class RecordingLlmClient(List<List<StreamChunk>> rounds) : ILlmClient
    {
        private int _round;
        public List<RecordedRequest> Requests { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(new RecordedRequest(messages.ToList(), tools?.GetRawText() ?? ""));
            var chunks = _round < rounds.Count ? rounds[_round] : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _round++;
            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }

    private sealed class ReadOnlyTestTool : ITool
    {
        public string Name => "TestTool";
        public string Description => "A read-only test tool";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success("test result"));
    }

    private sealed class WriteTestTool : ITool
    {
        public bool Executed { get; private set; }
        public string Name => "WriteTool";
        public string Description => "A write test tool";
        public bool IsConcurrencySafe => false;
        public bool IsReadOnly => false;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            Executed = true;
            return Task.FromResult(ToolResult.Success("written"));
        }
    }
}
