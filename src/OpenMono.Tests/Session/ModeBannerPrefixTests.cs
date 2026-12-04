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
/// The per-request mode banner is sent once per request and never stored in the session,
/// so the system message is identical across LLM calls.
/// </summary>
public class ModeBannerPrefixTests
{
    private const string SystemPrompt = "You are OpenMono.ai, test system prompt.";
    private const string HostOff = "[HOST MODE: OFF — test host banner.]";

    private static string StackedUnit(bool plan) =>
        ModeInstructions.CurrentModeBanner(plan, ["FileRead", "Glob"]) + HostOff + "\n\n";

    // ---------------------------------------------------------------- loop

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunTurn_MultipleLlmCalls_SystemMessageUnchangedAndBannersDoNotStack(bool planMode)
    {
        const int toolRounds = 4;
        var rounds = new List<List<StreamChunk>>();
        for (var i = 0; i < toolRounds; i++)
        {
            rounds.Add([
                new StreamChunk { ToolCallDelta = new ToolCall { Id = $"t{i}", Name = "TestTool", Arguments = "{}" } },
                new StreamChunk { IsComplete = true },
            ]);
        }
        rounds.Add([new StreamChunk { TextDelta = "Done!" }, new StreamChunk { IsComplete = true }]);

        var llm = new RecordingLlmClient(rounds);
        var tools = new ToolRegistry();
        tools.Register(new ReadOnlyTestTool());

        var session = new SessionState();
        session.Meta.PlanMode = planMode;
        session.AddMessage(new Message { Role = MessageRole.System, Content = SystemPrompt });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("do things", null, CancellationToken.None);

        llm.SystemContents.Should().HaveCount(toolRounds + 1, "one LLM call per round");

        // The persisted session system message is never touched by the per-call banner.
        session.Messages[0].Role.Should().Be(MessageRole.System);
        session.Messages[0].Content.Should().Be(SystemPrompt);

        // Every request carries exactly one banner, and the system message is identical on every call.
        foreach (var sys in llm.SystemContents)
        {
            CountOccurrences(sys, "ACTIVE MODE:").Should().Be(1);
            CountOccurrences(sys, "[HOST MODE:").Should().Be(1);
            sys.Should().EndWith(SystemPrompt);
        }
        llm.SystemContents.Distinct().Should().ContainSingle("the start of the prompt must not change between calls");
    }

    // --------------------------------------------------------------- strip

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void StripLeadingBanners_RemovesStackedPlanBanners(int count)
    {
        var stacked = string.Concat(Enumerable.Repeat(StackedUnit(plan: true), count)) + SystemPrompt;
        ModeInstructions.StripLeadingBanners(stacked).Should().Be(SystemPrompt);
    }

    [Fact]
    public void StripLeadingBanners_RemovesStackedBuildBanners()
    {
        var stacked = string.Concat(Enumerable.Repeat(StackedUnit(plan: false), 3)) + SystemPrompt;
        ModeInstructions.StripLeadingBanners(stacked).Should().Be(SystemPrompt);
    }

    [Fact]
    public void StripLeadingBanners_RemovesMixedPlanAndBuildBanners_AndKeepsBodyIntact()
    {
        var body = SystemPrompt + "\n\n# Memory\n- a ⚠ ACTIVE MODE: PLAN mentioned later in the body is kept.\n";
        var stacked = StackedUnit(true) + StackedUnit(false) + StackedUnit(true) + body;
        ModeInstructions.StripLeadingBanners(stacked).Should().Be(body);
    }

    [Fact]
    public void StripLeadingBanners_LeavesNormalSystemPromptUnchanged()
    {
        ModeInstructions.StripLeadingBanners(SystemPrompt).Should().Be(SystemPrompt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void StripLeadingBanners_HandlesNullAndEmpty(string? input)
    {
        ModeInstructions.StripLeadingBanners(input).Should().Be("");
    }

    [Fact]
    public async Task SessionManager_LoadAsync_StripsStackedBannersFromSystemMessage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oma-banner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var manager = new SessionManager(new AppConfig { DataDirectory = dir });
            var stacked = string.Concat(Enumerable.Repeat(StackedUnit(plan: true), 5)) + SystemPrompt;
            var session = SessionManager.CreateSession();
            session.AddMessage(new Message { Role = MessageRole.System, Content = stacked });
            session.AddMessage(new Message { Role = MessageRole.User, Content = "hello" });
            await manager.SaveAsync(session, CancellationToken.None);

            var loaded = await manager.LoadAsync(session.Id, CancellationToken.None);

            loaded.Should().NotBeNull();
            loaded!.Messages.First(m => m.Role == MessageRole.System).Content.Should().Be(SystemPrompt);
            loaded.Messages.First(m => m.Role == MessageRole.User).Content.Should().Be("hello");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------- helpers

    private static int CountOccurrences(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private sealed class RecordingLlmClient(List<List<StreamChunk>> rounds) : ILlmClient
    {
        private int _round;
        public List<string> SystemContents { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            SystemContents.Add(messages.First(m => m.Role == MessageRole.System).Content ?? "");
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
        public string Description => "A test tool";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success("test result"));
    }
}
