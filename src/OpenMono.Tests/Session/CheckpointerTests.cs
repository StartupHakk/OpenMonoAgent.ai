using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class CheckpointerTests
{
    [Fact]
    public void BuildContextWindow_IgnoresCheckpoint_WhenCutoffExceedsMessageCount()
    {
        var cp = new Checkpointer(new UnusedLlm(), contextSizeProvider: () => 100_000);
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "c", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 100, Summary = "s",
        });

        var window = cp.BuildContextWindow(session);

        // A stale/out-of-range checkpoint (truncated file) must be ignored — fall back
        // to the full transcript rather than emit a summary with zero recent context.
        window.Should().BeEquivalentTo(session.Messages, o => o.WithStrictOrdering());
    }

    [Fact]
    public void BuildContextWindow_UsesCheckpoint_WhenCutoffInRange()
    {
        var cp = new Checkpointer(new UnusedLlm(), contextSizeProvider: () => 100_000);
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "old" });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "old-reply" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "recent" });
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "c", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 3, Summary = "summary-of-old",
        });

        var window = cp.BuildContextWindow(session);

        window.Should().Contain(m => m.Content == "recent");
        window.Should().Contain(m => m.Content != null && m.Content.Contains("summary-of-old"));
        window.Should().NotContain(m => m.Content == "old-reply");
    }

    [Fact]
    public async Task CreateCheckpointAsync_KeepsPendingToolCall_VisibleInContextWindow()
    {
        var cp = new Checkpointer(new SummaryLlm(), contextSizeProvider: () => 100_000);
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });

        // Give the early turns enough substance to cross the checkpoint's min-fold token
        // threshold (2% of context), so a checkpoint actually forms and the pending-call
        // visibility rule below is exercised rather than short-circuited.
        var filler = new string('x', 6000);
        for (var i = 0; i < 2; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"pre {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"pre-reply {i} {filler}" });
        }

        session.AddMessage(new Message { Role = MessageRole.User, Content = "delete the prod table" });
        session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = [new ToolCall { Id = "call_pending", Name = "DangerousTool", Arguments = "{}" }],
        });

        for (var i = 0; i < 5; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"meanwhile {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"ok {i}" });
        }

        await cp.CreateCheckpointAsync(session, CancellationToken.None);
        var window = cp.BuildContextWindow(session);

        window.Should().Contain(m => m.ToolCalls != null && m.ToolCalls.Any(c => c.Id == "call_pending"),
            "a tool call still awaiting a permission decision must stay visible in context — hiding it " +
            "behind a checkpoint summary would desync the model's view of pending tool_use/tool_result pairs");
    }

    [Fact]
    public async Task RollingCheckpoints_CarryEarliestFactIntoThirdSummaryInput()
    {
        var llm = new CapturingSummaryLlm();
        var cp = new Checkpointer(llm, contextSizeProvider: () => 20_000);
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });

        var entries = new List<CheckpointEntry>();
        for (var round = 1; round <= 3; round++)
        {
            AddTurns(session, round, fact: round == 1 ? "FACT-ALPHA: the build uses port 7474" : null);
            entries.Add(await cp.CreateCheckpointAsync(session, CancellationToken.None));
        }

        llm.Requests.Should().HaveCount(3);

        // First checkpoint: plain summary, no earlier-summary block.
        var first = llm.Requests[0];
        first[1].Content.Should().NotContain(SummaryPrompt.EarlierSummaryHeading);
        first[0].Content.Should().NotContain("Earlier summary");
        entries[0].MergedPrevious.Should().BeFalse();

        // Third checkpoint: earlier summary is included, and it still carries the fact that
        // was only in the messages folded by checkpoint 1.
        var third = llm.Requests[2];
        third[1].Content.Should().StartWith(SummaryPrompt.EarlierSummaryHeading);
        third[1].Content.Should().Contain(SummaryPrompt.NewMessagesHeading);
        third[1].Content.Should().Contain("FACT-ALPHA");
        third[0].Content.Should().Contain("ONE merged summary");
        entries[1].MergedPrevious.Should().BeTrue();
        entries[2].MergedPrevious.Should().BeTrue();

        // The injected window still uses only the latest summary (BuildContextWindow unchanged).
        var window = cp.BuildContextWindow(session);
        window.Count(m => m.Content?.StartsWith("[Checkpoint #") == true).Should().Be(1);
        window.Should().Contain(m => m.Content != null && m.Content.Contains("FACT-ALPHA"));
    }

    [Fact]
    public void BuildSummaryRequest_WithoutEarlierSummary_HasNoMergeBlock()
    {
        var req = Checkpointer.BuildSummaryRequest(
            [new Message { Role = MessageRole.User, Content = "hello" }], earlierSummary: null);

        req.Should().HaveCount(2);
        req[1].Content.Should().NotContain(SummaryPrompt.EarlierSummaryHeading);
        req[1].Content.Should().Contain("hello");
    }

    private static void AddTurns(SessionState session, int round, string? fact)
    {
        var filler = new string('y', 2000);
        for (var i = 0; i < 5; i++)
        {
            var text = i == 0 && fact is not null ? $"{fact}\n{filler}" : $"r{round} q{i} {filler}";
            session.AddMessage(new Message { Role = MessageRole.User, Content = text });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"r{round} a{i} {filler}" });
        }
    }

    // Echoes the summary input back (inside <summary> tags) so facts flow through summaries the
    // way a faithful summarizer would carry them; records every summary request.
    private sealed class CapturingSummaryLlm : ILlmClient
    {
        public readonly List<List<Message>> Requests = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(messages.ToList());
            var input = messages.Last(m => m.Role == MessageRole.User).Content ?? "";
            var facts = string.Join("\n", input.Split('\n').Where(l => l.Contains("FACT-")).Distinct());
            yield return new StreamChunk { TextDelta = $"<summary>condensed\n{facts}</summary>", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Fact]
    public void CheckpointThreshold_FollowsTheSessionsLiveWindow()
    {
        var session = new SessionState();
        var checkpointer = new Checkpointer(new UnusedLlm(), contextSizeProvider: () => session.ContextSizeOr(131072));
        var before = checkpointer.CheckpointThreshold();

        // A backend/model switch or a resume re-measures the window.
        session.EffectiveContext = new EffectiveContext(32768, ContextSizeSource.Server, "http://x", "m", null, null, DateTime.UtcNow);
        var after = checkpointer.CheckpointThreshold();

        after.Should().BeLessThan(before);
        after.Should().BeLessThan(32768);
    }

    [Fact]
    public void NeedsCheckpoint_FiresInsideSingleLongTurn()
    {
        var cp = new Checkpointer(new UnusedLlm(), contextSize: 100_000);

        var longTurn = BuildLongTurn(12, 6000);
        cp.NeedsCheckpoint(longTurn, 86_000).Should().BeTrue(
            "a single long turn with many tool groups must be foldable even though no turn boundary exists");
        cp.NeedsCheckpoint(longTurn, 10_000).Should().BeFalse();

        var shortTurn = BuildLongTurn(3, 6000);
        cp.NeedsCheckpoint(shortTurn, 86_000).Should().BeFalse(
            "fewer than KeepRecentGroups+1 groups leaves nothing to fold inside the turn");
    }

    [Fact]
    public async Task CreateCheckpoint_InTurn_KeepsTaskAndLastThreeGroups_NoOrphans()
    {
        var cp = new Checkpointer(new SummaryLlm(), contextSize: 100_000);
        var session = BuildLongTurn(12, 6000);

        var entry = await cp.CreateCheckpointAsync(session, CancellationToken.None);
        var window = cp.BuildContextWindow(session);

        entry.PinnedMessageIndices.Should().NotBeNull();
        entry.PinnedMessageIndices.Should().Contain(1,
            "the in-flight task user message must be pinned verbatim, not folded into the summary");

        window[0].Role.Should().Be(MessageRole.System);
        window[0].Content.Should().Be("sys");
        window.Should().Contain(m => m.Content != null && m.Content.Contains("summary of old turns"));
        window.Should().Contain(m => m.Role == MessageRole.User
            && m.Content == "TASK: refactor the billing module");

        for (var i = 9; i <= 11; i++)
            window.Should().Contain(m => m.Role == MessageRole.Tool && m.ToolCallId == $"call_{i}",
                $"the last {12 - 9} groups must stay in context");
        for (var i = 0; i <= 8; i++)
            window.Should().NotContain(m => m.Role == MessageRole.Tool && m.ToolCallId == $"call_{i}",
                $"call_{i} was folded into the summary and must not linger in context");

        foreach (var tool in window.Where(m => m.Role == MessageRole.Tool))
        {
            var toolIdx = window.IndexOf(tool);
            window.Take(toolIdx).Should().Contain(a => a.Role == MessageRole.Assistant
                && a.ToolCalls != null && a.ToolCalls.Any(c => c.Id == tool.ToolCallId),
                "no orphan tool result may appear without its preceding assistant tool call");
        }

        window.Count.Should().BeLessThan(session.Messages.Count,
            "the fold must actually shrink the context window");
    }

    [Fact]
    public async Task SecondInTurnCheckpoint_CarriesPreviousSummaryAndKeepsPin()
    {
        var llm = new RecordingSummaryLlm();
        var cp = new Checkpointer(llm, contextSize: 100_000);
        var session = BuildLongTurn(12, 6000);

        var entry1 = await cp.CreateCheckpointAsync(session, CancellationToken.None);

        for (var i = 12; i <= 19; i++)
        {
            session.AddMessage(new Message
            {
                Role = MessageRole.Assistant,
                ToolCalls = [new ToolCall { Id = $"call_{i}", Name = "Read", Arguments = "{}" }],
            });
            session.AddMessage(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = $"call_{i}",
                Content = new string('x', 6000),
            });
        }

        var entry2 = await cp.CreateCheckpointAsync(session, CancellationToken.None);

        llm.Calls.Should().HaveCount(2);
        llm.Calls[1].Count.Should().BeGreaterThan(1);
        llm.Calls[1][1].Content.Should().Contain("summary 1",
            "the second checkpoint must carry the previous summary forward instead of silently dropping it");
        llm.Calls[1][1].Content.Should().Contain(SummaryPrompt.EarlierSummaryHeading,
            "the carried-forward summary is framed as the earlier summary of a rolling checkpoint, not a user message");
        llm.Calls[1][0].Content.Should().Contain("Completed steps",
            "an in-turn fold asks for the cumulative completed-steps list");

        entry2.CutoffMessageIndex.Should().BeGreaterThan(entry1.CutoffMessageIndex);
        entry2.PinnedMessageIndices.Should().NotBeNull();
        entry2.PinnedMessageIndices.Should().Contain(1);

        var window = cp.BuildContextWindow(session);
        window.Should().Contain(m => m.Role == MessageRole.User
            && m.Content == "TASK: refactor the billing module");
        window.Count(m => m.Role == MessageRole.User && m.Content == "TASK: refactor the billing module")
            .Should().Be(1, "the pinned task must appear exactly once");

        for (var i = 17; i <= 19; i++)
            window.Should().Contain(m => m.Role == MessageRole.Tool && m.ToolCallId == $"call_{i}");
        for (var i = 0; i <= 16; i++)
            window.Should().NotContain(m => m.Role == MessageRole.Tool && m.ToolCallId == $"call_{i}");

        foreach (var tool in window.Where(m => m.Role == MessageRole.Tool))
        {
            var toolIdx = window.IndexOf(tool);
            window.Take(toolIdx).Should().Contain(a => a.Role == MessageRole.Assistant
                && a.ToolCalls != null && a.ToolCalls.Any(c => c.Id == tool.ToolCallId),
                "no orphan tool result may appear without its preceding assistant tool call");
        }
    }

    [Fact]
    public void CheckpointEntry_RoundTripsPinnedIndices_AndOldJsonLoads()
    {
        var entry = new CheckpointEntry
        {
            Id = "c",
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            TurnIndex = 1,
            CutoffMessageIndex = 3,
            Summary = "s",
            MessagesCompressed = 2,
            PinnedMessageIndices = [1, 2],
        };

        var json = JsonSerializer.Serialize(entry, JsonOptions.Default);
        var roundTripped = JsonSerializer.Deserialize<CheckpointEntry>(json, JsonOptions.Default);

        roundTripped.Should().BeEquivalentTo(entry);
        roundTripped!.PinnedMessageIndices.Should().Equal(1, 2);

        // Old on-disk entries have no pinned_message_indices field (JsonOptions.Default
        // uses SnakeCaseLower naming) — they must still load with the field left null.
        var oldJson = """
            {"id":"c","created_at":"2026-01-01T00:00:00Z","turn_index":1,"cutoff_message_index":3,"summary":"s","messages_compressed":2}
            """;
        var old = JsonSerializer.Deserialize<CheckpointEntry>(oldJson, JsonOptions.Default);

        old.Should().NotBeNull();
        old!.PinnedMessageIndices.Should().BeNull();
    }

    [Fact]
    public async Task FoldingNeverSplitsPendingToolCall_InTurn()
    {
        var cp = new Checkpointer(new SummaryLlm(), contextSize: 100_000);
        var session = BuildLongTurn(12, 6000);

        // Drop call_3's tool result so call_3 is left unanswered (pending).
        var pendingToolIndex = session.Messages
            .FindIndex(m => m.Role == MessageRole.Tool && m.ToolCallId == "call_3");
        pendingToolIndex.Should().Be(9);
        session.Messages.RemoveAt(pendingToolIndex);

        await cp.CreateCheckpointAsync(session, CancellationToken.None);
        var window = cp.BuildContextWindow(session);

        window.Should().Contain(m => m.Role == MessageRole.Assistant
            && m.ToolCalls != null && m.ToolCalls.Any(c => c.Id == "call_3"),
            "the cutoff must not fold past a pending tool call — resolving it later needs the message in history");
    }

    [Fact]
    public async Task InTurnCheckpoint_SummariserSeesToolCalls_NotOpaquePlaceholder()
    {
        var llm = new RecordingSummaryLlm();
        var cp = new Checkpointer(llm, contextSize: 100_000);
        var session = BuildLongTurn(12, 6000);

        await cp.CreateCheckpointAsync(session, CancellationToken.None);

        var conversationText = llm.Calls[0][1].Content!;
        conversationText.Should().Contain("tool call Read",
            "the summariser must see which tool calls ran so it can enumerate completed steps");
        conversationText.Should().NotContain("(tool call/result)",
            "assistant messages with tool calls must never render as an opaque placeholder");
    }

    [Fact]
    public async Task InTurnCheckpoint_PromptRequiresCompletedSteps_NormalCheckpointDoesNot()
    {
        var inTurnLlm = new RecordingSummaryLlm();
        var inTurnCp = new Checkpointer(inTurnLlm, contextSize: 100_000);
        var inTurnSession = BuildLongTurn(12, 6000);

        await inTurnCp.CreateCheckpointAsync(inTurnSession, CancellationToken.None);

        inTurnLlm.Calls[0][0].Content.Should().Contain("Completed steps",
            "an in-turn fold happens mid-task, so the prompt must demand a cumulative completed-steps list");

        // Same session shape as CreateCheckpointAsync_KeepsPendingToolCall_VisibleInContextWindow:
        // a multi-turn fold via the recent-turns path, which must keep the original prompt.
        var normalLlm = new RecordingSummaryLlm();
        var normalCp = new Checkpointer(normalLlm, contextSize: 100_000);
        var normalSession = SessionManager.CreateSession();
        normalSession.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });

        var filler = new string('x', 6000);
        for (var i = 0; i < 2; i++)
        {
            normalSession.AddMessage(new Message { Role = MessageRole.User, Content = $"pre {i}" });
            normalSession.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"pre-reply {i} {filler}" });
        }
        normalSession.AddMessage(new Message { Role = MessageRole.User, Content = "delete the prod table" });
        normalSession.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = [new ToolCall { Id = "call_pending", Name = "DangerousTool", Arguments = "{}" }],
        });
        for (var i = 0; i < 5; i++)
        {
            normalSession.AddMessage(new Message { Role = MessageRole.User, Content = $"meanwhile {i}" });
            normalSession.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"ok {i}" });
        }

        await normalCp.CreateCheckpointAsync(normalSession, CancellationToken.None);

        normalLlm.Calls[0][0].Content.Should().NotContain("Completed steps",
            "a turn-boundary fold is not mid-task; the in-turn addendum must not leak into it");
    }

    private static SessionState BuildLongTurn(int groups, int fillerChars)
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "TASK: refactor the billing module" });
        for (var i = 0; i < groups; i++)
        {
            session.AddMessage(new Message
            {
                Role = MessageRole.Assistant,
                ToolCalls = [new ToolCall { Id = $"call_{i}", Name = "Read", Arguments = "{}" }],
            });
            session.AddMessage(new Message
            {
                Role = MessageRole.Tool,
                ToolCallId = $"call_{i}",
                Content = new string('x', fillerChars),
            });
        }
        return session;
    }

    private sealed class UnusedLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options, CancellationToken ct)
            => throw new InvalidOperationException("LLM must not be called by BuildContextWindow");

        public void Dispose() { }
    }

    private sealed class SummaryLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            yield return new StreamChunk { TextDelta = "summary of old turns", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class RecordingSummaryLlm : ILlmClient
    {
        private int _calls;

        public List<List<Message>> Calls { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Calls.Add(messages.ToList());
            _calls++;
            yield return new StreamChunk { TextDelta = $"summary {_calls}", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
