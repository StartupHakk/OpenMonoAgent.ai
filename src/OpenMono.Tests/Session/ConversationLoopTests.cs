using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

public class ConversationLoopTests
{
    [Fact]
    public async Task RunTurn_TextOnly_AddsMessages()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "Hello!", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 10, CompletionTokens = 5 } },
        ]);

        var tools = new ToolRegistry();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System prompt" });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Hi there", null, CancellationToken.None);

        session.Messages.Should().HaveCount(4);
        session.Messages[0].Role.Should().Be(MessageRole.System);
        session.Messages[1].Role.Should().Be(MessageRole.User);
        session.Messages[1].Content.Should().Be("Hi there");
        ModeInstructions.IsStateNotice(session.Messages[2].Content).Should().BeTrue();
        session.Messages[3].Role.Should().Be(MessageRole.Assistant);
        session.Messages[3].Content.Should().Be("Hello!");
    }

    [Fact]
    public async Task RunTurn_WithToolCall_ExecutesTool()
    {
        var toolCallChunks = new List<StreamChunk>
        {
            new()
            {
                ToolCallDelta = new ToolCall { Id = "t1", Name = "TestTool", Arguments = "{}" },
                IsComplete = false
            },
            new() { IsComplete = true },
        };
        var textChunks = new List<StreamChunk>
        {
            new() { TextDelta = "Done!", IsComplete = false },
            new() { IsComplete = true },
        };

        var llm = new FakeLlmClient(toolCallChunks, textChunks);
        var tools = new ToolRegistry();
        tools.Register(new TestTool());

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("run test tool", null, CancellationToken.None);

        session.Messages.Count.Should().BeGreaterThanOrEqualTo(5);
        session.Messages.Any(m => m.Role == MessageRole.Tool).Should().BeTrue();
    }

    [Fact]
    public async Task RunTurn_InjectsQueuedFollowUpMidTurn_WithoutWaitingForTurnEnd()
    {
        var toolCallChunks = new List<StreamChunk>
        {
            new() { ToolCallDelta = new ToolCall { Id = "t1", Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        };
        var textChunks = new List<StreamChunk>
        {
            new() { TextDelta = "Done!", IsComplete = false },
            new() { IsComplete = true },
        };

        var llm = new FakeLlmClient(toolCallChunks, textChunks);
        var tools = new ToolRegistry();
        tools.Register(new TestTool());

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);

        var dequeueCalls = 0;
        var injected = new List<string>();
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session,
            dequeuePendingUserInput: () =>
            {
                dequeueCalls++;
                return dequeueCalls == 1 ? "follow-up while working" : null;
            },
            onPendingUserInputInjected: text => injected.Add(text));

        await loop.RunTurnAsync("run test tool", null, CancellationToken.None);

        injected.Should().ContainSingle().Which.Should().Be("follow-up while working");
        session.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content == "follow-up while working");
    }

    [Fact]
    public async Task RunTurn_IncrementsTokens()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "Hi", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 50, CompletionTokens = 20 } },
        ]);

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var tracker = new TokenTracker();
        session.Meta.TokenTracker = tracker;

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Hello", null, CancellationToken.None);

        tracker.TotalPromptTokens.Should().Be(50);
        tracker.TotalCompletionTokens.Should().Be(20);
    }

    [Fact]
    public async Task RunManualCompactionAsync_ResetsStaleCheckpointState()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "summary of old turns", IsComplete = true },
        ]);

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"user {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"assistant {i}" });
        }

        // A checkpoint left over from earlier in the session, pointing into the message
        // list as it exists *before* this compaction rewrites it.
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "stale", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 5, Summary = "stale summary",
        });
        session.CheckpointCutoffIndex = 5;

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunManualCompactionAsync(null, CancellationToken.None);

        session.Checkpoints.Should().BeEmpty(
            "a full compaction re-summarises everything from raw history, so a checkpoint " +
            "pointing into the pre-compaction message list is stale and must be dropped");
        session.CheckpointCutoffIndex.Should().Be(0);
    }

    [Fact]
    public async Task DoomLoop_DoesNotFireAcrossUserTurns()
    {
        static List<StreamChunk> ToolRound(string id) =>
        [
            new() { ToolCallDelta = new ToolCall { Id = id, Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        ];
        static List<StreamChunk> TextRound() =>
        [
            new() { TextDelta = "Done.", IsComplete = false },
            new() { IsComplete = true },
        ];

        var llm = new FakeLlmClient(
            ToolRound("t1"), TextRound(),
            ToolRound("t2"), TextRound(),
            ToolRound("t3"), TextRound()
        );

        var tools = new ToolRegistry();
        tools.Register(new TestTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Turn 1", null, CancellationToken.None);
        await loop.RunTurnAsync("Turn 2", null, CancellationToken.None);

        await loop.RunTurnAsync("Completely different prompt after checkpoint", null, CancellationToken.None);

        session.Messages
            .Where(m => m.Role == MessageRole.User)
            .Should().NotContain(m => m.Content != null && m.Content.Contains("Doom loop detected"));
    }

    [Fact]
    public async Task DoomLoop_FiresOnAlternatingPattern_PeriodTwo()
    {
        static List<StreamChunk> Round(string toolName) =>
        [
            new() { ToolCallDelta = new ToolCall { Id = toolName, Name = toolName, Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        ];

        // A,B,A,B is a period-2 loop. The detector needs 2 full periods (4 rounds) to fire, so
        // it first fires at round 4; detections continue rounds 5..8 → Nudge,Nudge,StrongNudge,
        // StrongNudge,Escalate,Escalate, ending the turn at round 8.
        var llm = new FakeLlmClient(
            Round("ToolA"), Round("ToolB"),
            Round("ToolA"), Round("ToolB"),
            Round("ToolA"), Round("ToolB"),
            Round("ToolA"), Round("ToolB"), Round("ToolA")
        );

        var tools = new ToolRegistry();
        tools.Register(new TestTool("ToolA"));
        tools.Register(new TestTool("ToolB"));
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Do the thing", null, CancellationToken.None);

        // The tiered nudges (Tiers 1 & 2) and the final escalation all surface "Doom loop".
        session.Messages
            .Where(m => m.Role == MessageRole.User)
            .Should().Contain(m => m.Content != null && m.Content.Contains("Doom loop"));
    }

    [Fact]
    public async Task DoomLoop_Tiers1To4_NudgeThenEscalatesOnFifth()
    {
        // Identical tool call every round. The detector first fires on the 3rd identical round, so
        // the tiered state escalates Nudge (hits 1-2) → StrongNudge (hits 3-4) → Escalate (hit 5),
        // which ends the turn at the 7th round.
        static List<StreamChunk> Round(string id) =>
        [
            new() { ToolCallDelta = new ToolCall { Id = id, Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        ];

        var llm = new FakeLlmClient(
            Round("1"), Round("2"), Round("3"), Round("4"), Round("5"), Round("6"), Round("7"), Round("8")
        );

        var tools = new ToolRegistry();
        tools.Register(new TestTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Loop forever", null, CancellationToken.None);

        var userMsgs = session.Messages.Where(m => m.Role == MessageRole.User).Select(m => m.Content).ToList();

        // Tier 1 (hit 3) and Tier 2 (hit 4) are nudges that let the turn continue.
        userMsgs.Should().Contain(m => m != null && m.Contains("Doom loop (1st)"));
        userMsgs.Should().Contain(m => m != null && m.Contains("Doom loop (escalated)"));

        // Tier 3 (hit 5) ends the turn with a distinct escalation message.
        userMsgs.Should().Contain(m => m != null && m.Contains("Doom loop (max)"));
    }

    [Fact]
    public async Task RunTurn_AppliesParkedModeToggleAtToolSeam_NotJustTurnEnd()
    {
        // Round 1 emits a tool call (creating a tool-call seam); round 2 is the
        // closing text. The parked toggle must apply at the seam — after the
        // tool, before round 2 — not only at end of turn.
        var toolCallChunks = new List<StreamChunk>
        {
            new() { ToolCallDelta = new ToolCall { Id = "t1", Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        };
        var textChunks = new List<StreamChunk>
        {
            new() { TextDelta = "Done!", IsComplete = false },
            new() { IsComplete = true },
        };

        var llm = new FakeLlmClient(toolCallChunks, textChunks);
        var tools = new ToolRegistry();
        tools.Register(new TestTool());

        var session = new SessionState();
        session.Meta.PlanMode = true; // parked toggle will target build
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);

        var pops = 0;
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session,
            popPendingModeAction: () => ++pops == 1 ? "build" : null);

        await loop.RunTurnAsync("do work", null, CancellationToken.None);

        // The seam applied the flip: mode is build, and the SwitchedToBuild
        // notice is in history (so the model itself sees the new mode).
        session.Meta.PlanMode.Should().BeFalse("the parked toggle applied at the tool-call seam mid-turn");
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content == ModeInstructions.SwitchedToBuild,
            "the seam appends the mode-change notice like the turn-end fallback does");
        // Popped exactly once — the seam consumed it (no double-apply).
        pops.Should().Be(1);
    }

    [Fact]
    public async Task RunTurn_WithProbedProfile_SendsVerifiedSessionEffort()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "ok", IsComplete = false },
            new StreamChunk { IsComplete = true },
        ]);

        var tools = new ToolRegistry();
        var session = new SessionState();
        session.Meta.ThinkingEnabled = true;
        session.Meta.ThinkingLevel = "medium";

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var profile = OpenMono.Utils.ModelReasoningProfile.Resolve("test-model",
            new OpenMono.Utils.ServerReasoningInfo
            {
                EffortLevels = ["low", "high", "xhigh"],
                EffortSource = "server_caps",
                HasThinkingTemplate = true,
            });
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session,
            reasoningProfile: () => profile);

        await loop.RunTurnAsync("Hi", null, CancellationToken.None);

        llm.LastOptions.Should().NotBeNull();
        llm.LastOptions!.ReasoningEffort.Should().Be("low");
        llm.LastOptions.ReasoningEffortVerified.Should().BeTrue();
        llm.LastOptions.EnableThinking.Should().BeTrue();
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _roundIndex;

        public FakeLlmClient(params List<StreamChunk>[] rounds)
        {
            _rounds = [.. rounds];
        }

        public LlmOptions? LastOptions { get; private set; }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            LastOptions = options;
            var chunks = _roundIndex < _rounds.Count ? _rounds[_roundIndex] : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _roundIndex++;

            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }

    private sealed class TestTool(string name = "TestTool") : ITool
    {
        public string Name => name;
        public string Description => "A test tool";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;

        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success("test result"));
    }
}
