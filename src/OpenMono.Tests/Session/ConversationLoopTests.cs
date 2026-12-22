using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using OpenMono.Acp;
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
    public async Task Request_MaxTokens_IsClampedToWhatTheWindowLeaves()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "ok", IsComplete = true },
        ]);
        var session = new SessionState
        {
            EffectiveContext = new EffectiveContext(8192, ContextSizeSource.Server, "http://x/v1", "m", 1, null, DateTime.UtcNow),
        };
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        config.Llm.MaxOutputTokens = 16384;
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync(new string('w', 12_000), null, CancellationToken.None);

        var sent = llm.RoundOptions.First();
        sent.MaxTokens.Should().BeLessThan(16384);
        sent.MaxTokens.Should().BeGreaterThanOrEqualTo(ContextBudget.MinMaxTokens);
        (sent.MaxTokens + OpenMono.Utils.TokenEstimate.EstimatePayload(llm.RoundMessages.First(), null, config.Llm.Model))
            .Should().BeLessThanOrEqualTo(8192, "prompt + max_tokens must fit the window");
    }

    [Fact]
    public async Task RunManualCompactionAsync_ResetsStaleCheckpointState()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "summary of old turns", IsComplete = true },
        ]);

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        // Enough turns after the checkpoint cutoff that the window (checkpoint summary +
        // messages after the cutoff) still has compactable content beyond the kept 4 turns.
        for (var i = 0; i < 10; i++)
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
            "compaction rewrites the message list, so a checkpoint " +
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
    public async Task RunTurn_ThinkingOnlyTruncation_SurfacesStallAndRetries()
    {
        // Round 1: thinking-only stream that exhausts the output budget — no tool call ever
        // reaches the parser. Round 2: a short text-only completion so the turn can finish.
        var llm = new FakeLlmClient(
        [
            new StreamChunk { ThinkingDelta = "thinking hard about this...", IsComplete = false },
            new StreamChunk { ThinkingDelta = "still thinking...", IsComplete = false },
            new StreamChunk { IsComplete = true, OutputTruncated = true },
        ],
        [
            new StreamChunk { TextDelta = "Done.", IsComplete = true },
        ]);

        var sink = Substitute.For<IAcpEventSink>();
        var output = Substitute.For<IOutputSink>();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            output, renderer, null, config, session, sink: sink);

        await loop.RunTurnAsync("think about it", null, CancellationToken.None);

        // The sink is told about output_truncated with tool name "unknown" + the thinking-only reason.
        await sink.Received(1).OnOutputTruncatedAsync("unknown", "thinking_only", Arg.Is<int>(c => c > 0));

        // A user-visible warning says the budget was exhausted with no parsed tool call
        // (thinking-only) — not merely that incomplete tool calls were dropped.
        output.Received(1).WriteWarning(Arg.Is<string>(m =>
            m.Contains("no parsed tool call", StringComparison.OrdinalIgnoreCase)
            || m.Contains("thinking-only", StringComparison.OrdinalIgnoreCase)));

        // The retry round finished the turn with the text-only response.
        session.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content == "Done.");
    }

    [Fact]
    public async Task RunTurn_TruncationWithSurvivingToolCall_IsNotThinkingOnly()
    {
        // Control: a truncated stream that still carries a valid parsed tool call is NOT
        // thinking-only — the tool executes and the event names the tool without the
        // thinking-only reason.
        var llm = new FakeLlmClient(
        [
            new StreamChunk { ToolCallDelta = new ToolCall { Id = "t1", Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new StreamChunk { IsComplete = true, OutputTruncated = true },
        ],
        [
            new StreamChunk { TextDelta = "Done.", IsComplete = true },
        ]);

        var sink = Substitute.For<IAcpEventSink>();
        var output = Substitute.For<IOutputSink>();
        var tools = new ToolRegistry();
        tools.Register(new TestTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            output, renderer, null, config, session, sink: sink);

        await loop.RunTurnAsync("run test tool", null, CancellationToken.None);

        // The surviving tool call was still executed.
        session.Messages.Should().Contain(m => m.Role == MessageRole.Tool);

        // Event names the tool, and the thinking-only variant must not fire.
        await sink.Received(1).OnOutputTruncatedAsync("TestTool");
        await sink.DidNotReceive().OnOutputTruncatedAsync("unknown", "thinking_only", Arg.Any<int>());
    }

    [Fact]
    public async Task RunTurn_ThinkingOnlyTruncation_RetriesWithNudgeAndDisabledReasoning()
    {
        // Round 1: thinking-only stall (output budget exhausted, no tool call ever produced).
        // Round 2: a normal text completion finishes the turn.
        var llm = new FakeLlmClient(
        [
            new StreamChunk { ThinkingDelta = "thinking hard about this...", IsComplete = false },
            new StreamChunk { ThinkingDelta = "still thinking...", IsComplete = false },
            new StreamChunk { IsComplete = true, OutputTruncated = true },
        ],
        [
            new StreamChunk { TextDelta = "Done.", IsComplete = true },
        ]);

        var sink = Substitute.For<IAcpEventSink>();
        var output = Substitute.For<IOutputSink>();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            output, renderer, null, config, session, sink: sink);

        await loop.RunTurnAsync("think about it", null, CancellationToken.None);

        llm.RoundOptions.Should().HaveCount(2);

        // The retry round's history carries a thinking-only nudge telling the model to stop
        // reasoning and emit the tool call now — NOT the generic dropped-tool-call message.
        var retryMsgs = llm.RoundMessages[1];
        retryMsgs.Should().Contain(m => m.Role == MessageRole.User &&
            m.Content!.Contains("stop reasoning", StringComparison.OrdinalIgnoreCase) &&
            m.Content!.Contains("tool call", StringComparison.OrdinalIgnoreCase));
        retryMsgs.Should().NotContain(m => m.Role == MessageRole.User &&
            m.Content!.Contains("incomplete tool call", StringComparison.OrdinalIgnoreCase));

        // The retry round runs with reasoning budget downgraded: thinking off / effort none,
        // or (if thinking was already off) a lower MaxTokens than round 1.
        var first = llm.RoundOptions[0];
        var retry = llm.RoundOptions[1];
        var reasoningReduced = retry.EnableThinking == false
            || (retry.ReasoningEffort is { Length: > 0 } eff && eff.Equals("none", StringComparison.OrdinalIgnoreCase))
            || retry.MaxTokens < first.MaxTokens;
        reasoningReduced.Should().BeTrue();
        retry.MaxTokens.Should().BeLessThan(first.MaxTokens);
    }

    [Fact]
    public async Task RunTurn_ThinkingOnlyTruncations_CappedByStallRecoveryRetries()
    {
        // Every round is a thinking-only stall. With the default cap (2), exactly two
        // recoveries may run: rounds = 1 initial + 2 recoveries = 3 calls, no 4th.
        List<StreamChunk> StallRound() =>
        [
            new StreamChunk { ThinkingDelta = "thinking...", IsComplete = false },
            new StreamChunk { IsComplete = true, OutputTruncated = true },
        ];

        var llm = new FakeLlmClient(StallRound(), StallRound(), StallRound(), StallRound());
        var sink = Substitute.For<IAcpEventSink>();
        var output = Substitute.For<IOutputSink>();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        config.Llm.StallRecoveryRetries.Should().Be(2);
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            output, renderer, null, config, session, sink: sink);

        await loop.RunTurnAsync("stall please", null, CancellationToken.None);

        llm.RoundOptions.Should().HaveCount(3);

        // Exactly two thinking-only stall events (recoveries), never a third.
        await sink.Received(2).OnOutputTruncatedAsync("unknown", "thinking_only", Arg.Any<int>());

        // Exhaustion surfaced as a warning mentioning stall recovery.
        output.Received(1).WriteWarning(Arg.Is<string>(m =>
            m.Contains("stall recovery", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public async Task RunTurn_StallRecoveryRetriesOverride_EndsRecoveriesSooner()
    {
        List<StreamChunk> StallRound() =>
        [
            new StreamChunk { ThinkingDelta = "thinking...", IsComplete = false },
            new StreamChunk { IsComplete = true, OutputTruncated = true },
        ];

        var llm = new FakeLlmClient(StallRound(), StallRound(), StallRound(), StallRound());
        var sink = Substitute.For<IAcpEventSink>();
        var output = Substitute.For<IOutputSink>();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        config.Llm.StallRecoveryRetries = 1;
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            output, renderer, null, config, session, sink: sink);

        await loop.RunTurnAsync("stall please", null, CancellationToken.None);

        // Cap 1: initial round + exactly one recovery, then the turn ends.
        llm.RoundOptions.Should().HaveCount(2);
        await sink.Received(1).OnOutputTruncatedAsync("unknown", "thinking_only", Arg.Any<int>());
        output.Received(1).WriteWarning(Arg.Is<string>(m =>
            m.Contains("stall recovery", StringComparison.OrdinalIgnoreCase)));
    }

    private static LlmOptions RunTurnCaptureOptions(AppConfig config, bool thinking)
    {
        var llm = new FakeLlmClient([new StreamChunk { TextDelta = "ok", IsComplete = true }]);
        var tools = new ToolRegistry();
        var session = new SessionState();
        session.Meta.ThinkingEnabled = thinking;
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session);
        loop.RunTurnAsync("hi", null, CancellationToken.None).GetAwaiter().GetResult();
        return llm.RoundOptions.Single();
    }

    [Fact]
    public async Task RunTurn_NoSamplingOverrides_OptionsMatchLegacyFormula()
    {
        // Byte-identical default: non-thinking uses config values, thinking uses
        // presence 0.0 / profile values / config fallbacks — exactly as before
        // sampling_overrides existed.
        var config = new AppConfig();
        config.Llm.Temperature = 0.6;
        config.Llm.TopP = 0.9;
        config.Llm.TopK = 33;
        config.Llm.PresencePenalty = 1.1;
        config.Llm.MinP = 0.05;
        config.Llm.RepetitionPenalty = 1.07;

        var plain = RunTurnCaptureOptions(config, thinking: false);
        plain.Temperature.Should().Be(0.6);
        plain.TopP.Should().Be(0.9);
        plain.TopK.Should().Be(33);
        plain.PresencePenalty.Should().Be(1.1);
        plain.MinP.Should().Be(0.05);
        plain.RepetitionPenalty.Should().Be(1.07);

        var thinkingOpts = RunTurnCaptureOptions(config, thinking: true);
        thinkingOpts.PresencePenalty.Should().Be(0.0);
        thinkingOpts.TopK.Should().Be(33);
        thinkingOpts.MinP.Should().Be(0.05);
        thinkingOpts.RepetitionPenalty.Should().Be(1.07);
        await Task.CompletedTask;
    }

    [Fact]
    public void RunTurn_NonThinkingPresenceOverride_AppliedOnTopOfConfig()
    {
        var config = new AppConfig();
        config.Llm.PresencePenalty = 1.5;
        config.Llm.SamplingOverrides = new SamplingOverridesConfig
        {
            NonThinking = new SamplingConfig { PresencePenalty = 0 },
        };

        var plain = RunTurnCaptureOptions(config, thinking: false);
        plain.PresencePenalty.Should().Be(0);

        // Thinking turns ignore the non_thinking override: still hard 0.0.
        var thinkingOpts = RunTurnCaptureOptions(config, thinking: true);
        thinkingOpts.PresencePenalty.Should().Be(0.0);
    }

    [Fact]
    public void RunTurn_ThinkingOverrides_AppliedOnTopOfThinkingLogic()
    {
        var config = new AppConfig();
        config.Llm.PresencePenalty = 1.5;
        config.Llm.Temperature = 0.7;
        config.Llm.SamplingOverrides = new SamplingOverridesConfig
        {
            Thinking = new SamplingConfig { PresencePenalty = 0.4, Temperature = 1.0 },
        };

        var thinkingOpts = RunTurnCaptureOptions(config, thinking: true);
        thinkingOpts.PresencePenalty.Should().Be(0.4);
        thinkingOpts.Temperature.Should().Be(1.0);

        // Non-thinking turns ignore the thinking override.
        var plain = RunTurnCaptureOptions(config, thinking: false);
        plain.PresencePenalty.Should().Be(1.5);
        plain.Temperature.Should().Be(0.7);
    }

    [Fact]
    public void RunTurn_PartialOverride_KeepsOtherFieldsFromToday()
    {
        var config = new AppConfig();
        config.Llm.TopK = 20;
        config.Llm.SamplingOverrides = new SamplingOverridesConfig
        {
            NonThinking = new SamplingConfig { TopK = 0 },
        };

        var plain = RunTurnCaptureOptions(config, thinking: false);
        plain.TopK.Should().Be(0);
        plain.PresencePenalty.Should().Be(1.5); // untouched default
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

    private static async Task<LlmOptions> RunConfiguredEffortTurnAsync(bool thinking, string? level, bool probed)
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "ok", IsComplete = false },
            new StreamChunk { IsComplete = true },
        ]);
        var tools = new ToolRegistry();
        var session = new SessionState();
        session.Meta.ThinkingEnabled = thinking;
        session.Meta.ThinkingLevel = level;
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        config.Llm.ReasoningEffort = "medium";
        var permissions = new PermissionEngine(config, renderer, renderer);
        var profile = probed
            ? OpenMono.Utils.ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B",
                new OpenMono.Utils.ServerReasoningInfo
                {
                    EffortLevels = ["low", "medium", "high", "xhigh"],
                    EffortSource = "server_caps",
                    HasThinkingTemplate = true,
                })
            : OpenMono.Utils.ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session,
            reasoningProfile: () => profile);
        await loop.RunTurnAsync("Hi", null, CancellationToken.None);
        llm.LastOptions.Should().NotBeNull();
        return llm.LastOptions!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunTurn_ConfiguredEffort_ThinkOff_DisablesThinking(bool probed)
    {
        var options = await RunConfiguredEffortTurnAsync(thinking: false, level: "off", probed);

        options.EnableThinking.Should().Be(false);
        options.ReasoningEffort.Should().BeNull();
    }

    [Theory]
    [InlineData(true, "high")]
    [InlineData(true, "low")]
    [InlineData(false, "high")]
    [InlineData(false, "low")]
    public async Task RunTurn_ConfiguredEffort_SessionLevelWins(bool probed, string level)
    {
        var options = await RunConfiguredEffortTurnAsync(thinking: true, level, probed);

        options.EnableThinking.Should().Be(true);
        options.ReasoningEffort.Should().Be(level);
        options.ReasoningEffortVerified.Should().Be(probed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunTurn_ConfiguredEffort_FreshSessionKeepsDefault(bool probed)
    {
        var profile = probed
            ? OpenMono.Utils.ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B",
                new OpenMono.Utils.ServerReasoningInfo
                {
                    EffortLevels = ["low", "medium", "high", "xhigh"],
                    EffortSource = "server_caps",
                    HasThinkingTemplate = true,
                })
            : OpenMono.Utils.ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        var seeded = OpenMono.Utils.ModelReasoningProfile.SessionThinking(profile, "medium");
        seeded.Enabled.Should().BeTrue();
        seeded.Level.Should().Be("medium");

        var options = await RunConfiguredEffortTurnAsync(seeded.Enabled, seeded.Level, probed);

        options.EnableThinking.Should().Be(true);
        options.ReasoningEffort.Should().Be("medium");
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _roundIndex;

        // LlmOptions captured for every StreamChatAsync round, plus the exact message list
        // that was sent — lets tests assert on retry-round options (reasoning budget) and
        // injected nudge text without exposing loop internals.
        public List<LlmOptions> RoundOptions { get; } = [];
        public List<IReadOnlyList<Message>> RoundMessages { get; } = [];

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
            RoundOptions.Add(options);
            RoundMessages.Add(messages);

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
