using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class AcpEventSinkTests
{
    [Fact]
    public async Task Null_sink_runs_turn_to_completion_without_error()
    {
        var (loop, session) = BuildLoop(sink: null, llm: new FakeLlm([
            new StreamChunk { TextDelta = "hi", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 5, CompletionTokens = 3 } },
        ]));

        Func<Task> act = () => loop.RunTurnAsync("hello", null, CancellationToken.None);
        await act.Should().NotThrowAsync();

        session.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content == "hi");
    }

    [Fact]
    public async Task Text_delta_events_fire_in_order_with_streamed_content()
    {
        var sink = new RecordingSink();
        var (loop, _) = BuildLoop(sink, new FakeLlm([
            new StreamChunk { TextDelta = "Hel", IsComplete = false },
            new StreamChunk { TextDelta = "lo, ", IsComplete = false },
            new StreamChunk { TextDelta = "world!", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 10, CompletionTokens = 5 } },
        ]));

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        sink.TextDeltas.Should().Equal("Hel", "lo, ", "world!");
    }

    [Fact]
    public async Task Thinking_delta_events_fire_when_llm_emits_thinking_chunks()
    {
        var sink = new RecordingSink();
        var (loop, _) = BuildLoop(sink, new FakeLlm([
            new StreamChunk { ThinkingDelta = "Reasoning...", IsComplete = false },
            new StreamChunk { ThinkingDelta = "more...", IsComplete = false },
            new StreamChunk { TextDelta = "done", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 8, CompletionTokens = 4 } },
        ]));

        await loop.RunTurnAsync("explain", null, CancellationToken.None);

        sink.ThinkingDeltas.Should().Equal("Reasoning...", "more...");
    }

    [Fact]
    public async Task Usage_event_fires_once_with_token_tracker_totals_on_text_only_turn()
    {
        var sink = new RecordingSink();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.TokenTracker = new TokenTracker();

        var (loop, _) = BuildLoop(sink, new FakeLlm([
            new StreamChunk { TextDelta = "ok", IsComplete = false },
            new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 42, CompletionTokens = 7 } },
        ]), session);

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        sink.UsageEvents.Should().HaveCount(1);
        sink.UsageEvents[0].input.Should().Be(42);
        sink.UsageEvents[0].output.Should().Be(7);
        sink.UsageEvents[0].total.Should().Be(49);
        // context_tokens reflects the most recent prompt size (current context occupancy);
        // context_window is the model's n_ctx (positive denominator for the usage gauge).
        sink.UsageEvents[0].contextTokens.Should().Be(42);
        sink.UsageEvents[0].contextWindow.Should().BePositive();
    }

    [Fact]
    public async Task TotalTokensUsed_is_single_sourced_not_double_counted_across_calls()
    {
        var sink = new RecordingSink();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.TokenTracker = new TokenTracker();

        // Two API calls (a tool round-trip) each reporting prompt+completion tokens. The session
        // total must equal the sum of each call's usage — NOT double-counted (the old bug added
        // chunk.Usage.TotalTokens in the loop AND again via the tracker).
        var tools = new ToolRegistry();
        tools.Register(new PreviewTool());

        var (loop, _) = BuildLoop(sink, new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "c1", Name = "PreviewTool", Arguments = "{}" }, IsComplete = false },
                new() { IsComplete = true, Usage = new UsageInfo { PromptTokens = 100, CompletionTokens = 20 } },
            },
            new List<StreamChunk>
            {
                new() { TextDelta = "done", IsComplete = false },
                new() { IsComplete = true, Usage = new UsageInfo { PromptTokens = 150, CompletionTokens = 30 } },
            }),
            session: session, tools: tools);

        await loop.RunTurnAsync("go", null, CancellationToken.None);

        // 100+20 + 150+30 = 300 total across both calls, counted exactly once.
        session.TotalTokensUsed.Should().Be(300);
        session.Meta.TokenTracker.TotalTokens.Should().Be(300);
    }

    [Fact]
    public async Task Compaction_emits_start_event_and_result_with_before_after_tokens()
    {
        var sink = new RecordingSink();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.TokenTracker = new TokenTracker();

        // 20 user/assistant messages → more than the 4-turn keep window, so the compactor
        // actually summarizes (not the empty-report fast path).
        for (var i = 0; i < 20; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"question {i} " + new string('a', 40) });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"answer {i} " + new string('b', 40) });
        }

        // CompactAsync streams a summary from the LLM; this round supplies it.
        var (loop, _) = BuildLoop(sink, new FakeLlm(new List<StreamChunk>
        {
            new() { TextDelta = "Summary: the conversation covered many things.", IsComplete = false },
            new() { IsComplete = true },
        }), session: session);

        await loop.RunManualCompactionAsync(null, CancellationToken.None);

        sink.CompactionStarted.Should().ContainSingle();
        sink.CompactionStarted[0].reason.Should().Be("manual");

        // …followed by exactly one compaction result carrying before/after message + token counts.
        sink.Compactions.Should().ContainSingle();
        var c = sink.Compactions[0];
        c.messagesBefore.Should().Be(41);          // 1 system + 40 msgs
        c.messagesAfter.Should().BeLessThan(c.messagesBefore);
        c.messagesAfter.Should().BeGreaterThan(0);
        c.tokensBefore.Should().BeGreaterThan(c.tokensAfter);
        c.messagesCompressed.Should().Be(32); // 40 msgs − 4 kept recent turns − 4 system/summary = summarized set
        c.checkpointIndex.Should().BeGreaterThanOrEqualTo(0);

        // History shrank to exactly the post-compaction count and the flag cleared.
        session.Messages.Count.Should().Be(c.messagesAfter);
        session.Meta.IsCompacting.Should().BeFalse();
    }

    [Fact]
    public async Task Tool_result_preview_fires_for_each_executed_tool_with_call_id_and_preview()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new PreviewTool());

        var (loop, _) = BuildLoop(sink, new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "call_42", Name = "PreviewTool", Arguments = "{}" }, IsComplete = false },
                new() { IsComplete = true },
            },
            new List<StreamChunk>
            {
                new() { TextDelta = "all done", IsComplete = false },
                new() { IsComplete = true, Usage = new UsageInfo { PromptTokens = 3, CompletionTokens = 1 } },
            }),
            tools: tools);

        await loop.RunTurnAsync("invoke", null, CancellationToken.None);

        sink.ToolPreviews.Should().HaveCount(1);
        sink.ToolPreviews[0].callId.Should().Be("call_42");
        sink.ToolPreviews[0].preview.Should().Be("preview-payload");
        sink.ToolPreviews[0].artifactId.Should().BeNull();
    }

    [Fact]
    public async Task Tool_start_and_end_fire_around_each_tool_execution()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new PreviewTool());

        var (loop, _) = BuildLoop(sink, new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "call_99", Name = "PreviewTool", Arguments = "{\"file_path\":\"src/foo.ts\"}" }, IsComplete = false },
                new() { IsComplete = true },
            },
            new List<StreamChunk>
            {
                new() { TextDelta = "ok", IsComplete = false },
                new() { IsComplete = true, Usage = new UsageInfo { PromptTokens = 1, CompletionTokens = 1 } },
            }),
            tools: tools);

        await loop.RunTurnAsync("invoke", null, CancellationToken.None);

        sink.ToolStarts.Should().ContainSingle();
        sink.ToolStarts[0].callId.Should().Be("call_99");
        sink.ToolStarts[0].name.Should().Be("PreviewTool");
        sink.ToolStarts[0].summary.Should().Be("src/foo.ts",
            "a file-path tool's tool_start summary is the clean path, not the raw JSON " +
            "(the full arguments are still passed separately for the diff card)");

        sink.ToolEnds.Should().ContainSingle();
        sink.ToolEnds[0].callId.Should().Be("call_99");
        sink.ToolEnds[0].name.Should().Be("PreviewTool");
        sink.ToolEnds[0].ok.Should().BeTrue("PreviewTool returns ToolResult.Success");
        sink.ToolEnds[0].durationMs.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task Tool_end_reports_ok_false_when_tool_returns_error()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new AlwaysErrorTool());

        var (loop, _) = BuildLoop(sink, new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "call_err", Name = "AlwaysErrorTool", Arguments = "{}" }, IsComplete = false },
                new() { IsComplete = true },
            },
            new List<StreamChunk>
            {
                new() { TextDelta = "noted", IsComplete = false },
                new() { IsComplete = true, Usage = new UsageInfo { PromptTokens = 1, CompletionTokens = 1 } },
            }),
            tools: tools);

        await loop.RunTurnAsync("invoke", null, CancellationToken.None);

        sink.ToolEnds.Should().ContainSingle();
        sink.ToolEnds[0].ok.Should().BeFalse();
    }



    [Fact]
    public async Task Agent_calling_ImplementPlan_emits_OnModeChanged_to_frontend()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new ImplementPlanTool());

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.PlanMode = true;

        var (loop, _) = BuildLoop(sink, new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "call_impl", Name = "ImplementPlan", Arguments = "{}" }, IsComplete = false },
                new() { IsComplete = true },
            }),
            session: session, tools: tools);

        await loop.RunTurnAsync("go ahead and implement", null, CancellationToken.None);

        // The agent flipped its own mode (Plan→Build) — the frontend MUST be told so the toggle stays in sync.
        sink.ModeChanges.Should().Equal("build");
        session.Meta.PlanMode.Should().BeFalse();
    }

    [Fact]
    public async Task AutoApproveWrites_runs_write_tool_without_a_permission_prompt()
    {
        var tools = new ToolRegistry();
        var writeTool = new RecordingWriteTool();
        tools.Register(writeTool);

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        // Build mode (PlanMode false by default) + Auto implement chosen → writes pre-approved.
        session.Meta.AutoApproveWrites = true;

        var (loop, _) = BuildLoop(new RecordingSink(), new FakeLlm(
            new List<StreamChunk>
            {
                new() { ToolCallDelta = new ToolCall { Id = "w1", Name = "RecordingWrite", Arguments = "{}" }, IsComplete = false },
                new() { IsComplete = true },
            }),
            session: session, tools: tools);

        await loop.RunTurnAsync("do it", null, CancellationToken.None);

        // Without AutoApproveWrites this Ask-permission write tool would block on a prompt.
        writeTool.Executed.Should().BeTrue("AutoApproveWrites must let writes run without prompting");
    }

    private static List<StreamChunk> OneCall(string id, string name, string args) =>
    [
        new() { ToolCallDelta = new ToolCall { Id = id, Name = name, Arguments = args }, IsComplete = false },
        new() { IsComplete = true },
    ];

    [Fact]
    public async Task Plan_mode_refusal_ends_the_row_with_plan_mode_blocked_and_a_reason()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new BashTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.PlanMode = true;

        var (loop, _) = BuildLoop(sink, new FakeLlm(OneCall("p1", "Bash", """{"command":"touch x"}""")), session, tools);
        await loop.RunTurnAsync("go", null, CancellationToken.None);

        var end = sink.ToolEnds.Should().ContainSingle(e => e.callId == "p1").Subject;
        end.ok.Should().BeFalse();
        end.errorCode.Should().Be(ToolEndCodes.PlanModeBlocked);
        end.reason.Should().Contain("Plan mode");
    }

    [Fact]
    public async Task Policy_denial_sends_tool_end_with_capability_blocked()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new BashTool());

        var (loop, _) = BuildLoop(sink, new FakeLlm(OneCall("d1", "Bash", """{"command":"sudo ls"}""")), tools: tools);
        await loop.RunTurnAsync("go", null, CancellationToken.None);

        // Previously no tool_end was sent here and the row stayed pending.
        var end = sink.ToolEnds.Should().ContainSingle(e => e.callId == "d1").Subject;
        end.ok.Should().BeFalse();
        end.errorCode.Should().Be(ToolEndCodes.CapabilityBlocked);
        end.reason.Should().Contain("Blocked binary: sudo");
        sink.ToolStatuses.Should().Contain(("d1", "failed"));
    }

    [Fact]
    public async Task Non_zero_exit_sends_exit_nonzero_with_the_exit_code()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new BashTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.Meta.AutoApproveWrites = true;

        var (loop, _) = BuildLoop(sink, new FakeLlm(OneCall("x1", "Bash", """{"command":"echo hi; exit 3"}""")), session, tools);
        await loop.RunTurnAsync("go", null, CancellationToken.None);

        var idx = sink.ToolEnds.FindIndex(e => e.callId == "x1");
        idx.Should().BeGreaterThanOrEqualTo(0);
        sink.ToolEnds[idx].ok.Should().BeFalse();
        sink.ToolEnds[idx].errorCode.Should().Be(ToolEndCodes.ExitNonZero);
        sink.ExitCodes[idx].Should().Be(3);
        sink.ToolEnds[idx].reason.Should().StartWith("Exit code: 3");
    }

    [Fact]
    public async Task User_denied_permission_on_resume_ends_the_row_with_permission_denied()
    {
        var sink = new RecordingSink();
        var tools = new ToolRegistry();
        tools.Register(new RecordingWriteTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = new() { new ToolCall { Id = "r1", Name = "RecordingWrite", Arguments = "{}" } },
        });

        var (loop, _) = BuildLoop(sink, new FakeLlm(new List<StreamChunk> { new() { IsComplete = true } }), session, tools);
        await loop.ResolvePendingToolCallsAsync(granted: false, CancellationToken.None);

        var end = sink.ToolEnds.Should().ContainSingle(e => e.callId == "r1").Subject;
        end.ok.Should().BeFalse();
        end.errorCode.Should().Be(ToolEndCodes.PermissionDenied);
        end.reason.Should().Be("Permission denied by user.");
    }

    private static (ConversationLoop loop, SessionState session) BuildLoop(
        IAcpEventSink? sink,
        FakeLlm llm,
        SessionState? session = null,
        ToolRegistry? tools = null)
    {
        session ??= new SessionState();
        if (session.Messages.Count == 0)
            session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        tools ??= new ToolRegistry();
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var loop = new ConversationLoop(
            llm, tools, permissions, renderer, renderer, renderer, config, session,
            sink: sink);
        return (loop, session);
    }

    private sealed class FakeLlm : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _i;
        public FakeLlm(params List<StreamChunk>[] rounds) { _rounds = [.. rounds]; }
        public FakeLlm(IEnumerable<StreamChunk> singleRound) { _rounds = [singleRound.ToList()]; }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var chunks = _i < _rounds.Count ? _rounds[_i] : [new StreamChunk { IsComplete = true }];
            _i++;
            foreach (var c in chunks) { yield return c; await Task.Yield(); }
        }

        public void Dispose() { }
    }

    private sealed class RecordingSink : IAcpEventSink
    {
        public List<string> TextDeltas { get; } = new();
        public List<string> ThinkingDeltas { get; } = new();
        public List<(string callId, string name, string summary)> ToolStarts { get; } = new();
        public List<(string callId, string name, bool ok, double durationMs, string? reason, string? errorCode)> ToolEnds { get; } = new();
        public List<(string callId, string preview, string? artifactId)> ToolPreviews { get; } = new();
        public List<(int input, int output, int total, int contextTokens, int contextWindow)> UsageEvents { get; } = new();
        public List<(int messagesCompressed, double durationSeconds, int checkpointIndex, string? reason, int messagesBefore, int messagesAfter, int tokensBefore, int tokensAfter)> Compactions { get; } = new();
        public List<(string reason, int promptTokens)> CompactionStarted { get; } = new();
        public List<(int messagesCompressed, int checkpointIndex, string? trigger, int messagesKept)> Checkpoints { get; } = new();
        public List<(string trigger, int promptTokens)> CheckpointStarted { get; } = new();
        public List<string> ModeChanges { get; } = new();

        public List<string?> PlanReady { get; } = new();

        public Task OnTextDeltaAsync(string content) { TextDeltas.Add(content); return Task.CompletedTask; }
        public Task OnModeChangedAsync(string mode) { ModeChanges.Add(mode); return Task.CompletedTask; }
        public Task OnPlanReadyAsync(string planContent, string? planPath, string planId) { PlanReady.Add(planPath); return Task.CompletedTask; }
        public Task OnThinkingDeltaAsync(string content) { ThinkingDeltas.Add(content); return Task.CompletedTask; }
        public List<(string callId, string status)> ToolStatuses { get; } = new();
        public Task OnToolStartAsync(string callId, string name, string summary, string? arguments = null)
        { ToolStarts.Add((callId, name, summary)); return Task.CompletedTask; }
        public Task OnToolStatusAsync(string callId, string status)
        { ToolStatuses.Add((callId, status)); return Task.CompletedTask; }
        public Task OnToolEndAsync(string callId, string name, bool ok, double durationMs, string? reason = null, string? errorCode = null, int? exitCode = null)
        { ToolEnds.Add((callId, name, ok, durationMs, reason, errorCode)); ExitCodes.Add(exitCode); return Task.CompletedTask; }
        public List<int?> ExitCodes { get; } = new();
        public Task OnCompactionStartedAsync(string reason, int promptTokens)
        { CompactionStarted.Add((reason, promptTokens)); return Task.CompletedTask; }
        public Task OnCompactionAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? reason = null, int messagesBefore = 0, int messagesAfter = 0, int tokensBefore = 0, int tokensAfter = 0, int chunks = 1)
        { Compactions.Add((messagesCompressed, durationSeconds, checkpointIndex, reason, messagesBefore, messagesAfter, tokensBefore, tokensAfter)); return Task.CompletedTask; }
        public Task OnCheckpointStartedAsync(string trigger, int promptTokens)
        { CheckpointStarted.Add((trigger, promptTokens)); return Task.CompletedTask; }
        public Task OnCheckpointAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? trigger = null, int messagesKept = 0, int tokensAfter = 0, bool mergedPrevious = false)
        { Checkpoints.Add((messagesCompressed, checkpointIndex, trigger, messagesKept)); return Task.CompletedTask; }
        public Task OnUsageAsync(int i, int o, int t, int ctx, int win, double genTps, double avgTps) { UsageEvents.Add((i, o, t, ctx, win)); return Task.CompletedTask; }
        public Task OnToolResultPreviewAsync(string callId, string preview, string? artifactId)
        { ToolPreviews.Add((callId, preview, artifactId)); return Task.CompletedTask; }
        public Task OnThinkingChangedAsync(string level, bool enabled, string[] levels, string description) => Task.CompletedTask;
        public Task OnSubAgentLogAsync(string line) => Task.CompletedTask;
        public List<string> OutputTruncated { get; } = new();
        public Task OnOutputTruncatedAsync(string toolName) { OutputTruncated.Add(toolName); return Task.CompletedTask; }
    }

    private sealed class RecordingWriteTool : ITool
    {
        public bool Executed { get; private set; }
        public string Name => "RecordingWrite";
        public string Description => "A write tool that records whether it executed";
        public bool IsConcurrencySafe => false;
        public bool IsReadOnly => false; // write tool — would normally prompt for permission
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.Ask;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
        {
            Executed = true;
            return Task.FromResult(ToolResult.Success("wrote"));
        }
    }

    private sealed class PreviewTool : ITool
    {
        public string Name => "PreviewTool";
        public string Description => "Returns a fixed preview";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
            => Task.FromResult(ToolResult.Success("preview-payload"));
    }

    private sealed class AlwaysErrorTool : ITool
    {
        public string Name => "AlwaysErrorTool";
        public string Description => "Returns ToolResult.Error to verify tool_end ok=false";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
            => Task.FromResult(ToolResult.Error("nope"));
    }
}
