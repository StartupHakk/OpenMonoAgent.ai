using System.Reflection;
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

public class ConversationLoopMidTurnTests
{
    private const string TaskText = "TASK: refactor the billing module";

    [Fact]
    public async Task MidTurn_Checkpoint_FiresWhenLongTurnCrossesThreshold()
    {
        var (llm, session, sink) = await RunLongTurnAsync(20000, 12, 1.0);

        session.Checkpoints.Count.Should().BeGreaterThanOrEqualTo(1);
        await sink.Received().OnCheckpointStartedAsync("mid-turn", Arg.Any<int>());

        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("All done.");
        llm.MainCalls.Count.Should().Be(13);
    }

    [Fact]
    public async Task MidTurn_NextRequestAfterFold_IsSmaller_KeepsTaskAndSystemFirst_NoOrphans()
    {
        var (llm, session, _) = await RunLongTurnAsync(20000, 12, 1.0);

        llm.SummaryCalls.Count.Should().BeGreaterThanOrEqualTo(1);

        var foldIndex = -1;
        for (var i = 1; i < llm.MainCalls.Count; i++)
        {
            if (llm.MainCalls[i].Count < llm.MainCalls[i - 1].Count)
            {
                foldIndex = i;
                break;
            }
        }

        foldIndex.Should().BeGreaterThan(0, "a post-fold request must exist after the mid-turn checkpoint");
        var snap = llm.MainCalls[foldIndex];
        var prev = llm.MainCalls[foldIndex - 1];

        snap[0].Role.Should().Be(MessageRole.System);
        snap[0].Content.Should().Be("System prompt");
        snap.Should().Contain(m => m.Role == MessageRole.User && m.Content == TaskText);
        snap.Should().Contain(m => m.Role == MessageRole.User && m.Content!.Contains("Checkpoint"));

        foreach (var tool in snap.Where(m => m.Role == MessageRole.Tool))
        {
            var idx = snap.IndexOf(tool);
            snap.Take(idx).Any(a => a.Role == MessageRole.Assistant &&
                a.ToolCalls?.Any(c => c.Id == tool.ToolCallId) == true)
                .Should().BeTrue($"tool result {tool.ToolCallId} must have a matching earlier assistant tool call");
        }

        var answered = snap
            .Where(m => m.Role == MessageRole.Tool && m.ToolCallId is not null)
            .Select(m => int.Parse(m.ToolCallId!.Substring("call_".Length)))
            .DefaultIfEmpty(0)
            .Max();
        snap.Should().Contain(m => m.Role == MessageRole.Tool && m.ToolCallId == $"call_{answered}");

        TotalChars(snap).Should().BeLessThan(TotalChars(prev));
    }

    [Fact]
    public async Task MidTurn_AllFinalRequests_RespectOrdering()
    {
        var (llm, _, _) = await RunLongTurnAsync(20000, 12, 1.0);

        llm.MainCalls.Should().NotBeEmpty();
        foreach (var snap in llm.MainCalls)
        {
            snap[0].Role.Should().Be(MessageRole.System);

            foreach (var tool in snap.Where(m => m.Role == MessageRole.Tool))
            {
                var idx = snap.IndexOf(tool);
                snap.Take(idx).Any(a => a.Role == MessageRole.Assistant &&
                    a.ToolCalls?.Any(c => c.Id == tool.ToolCallId) == true)
                    .Should().BeTrue($"no orphan tool result {tool.ToolCallId}");
            }

            snap.Should().Contain(m => m.Role == MessageRole.User && m.Content == TaskText);
        }
    }

    [Fact]
    public async Task NoFoldBelowThreshold()
    {
        var (llm, session, sink) = await RunLongTurnAsync(200000, 6, 1.0);

        session.Checkpoints.Count.Should().Be(0);
        await sink.DidNotReceive().OnCheckpointStartedAsync("mid-turn", Arg.Any<int>());
        llm.MainCalls.Count.Should().Be(7);
    }

    [Fact]
    public async Task ServerRatioCalibration_FoldsEarlier()
    {
        // Run A: server reports 1x the local estimate — the raw estimate never crosses the 85% checkpoint trigger.
        var (_, sessionA, _) = await RunLongTurnAsync(100000, 16, 1.0);
        var foldA = sessionA.Checkpoints.Count;

        // Run B: server reports 3x — the calibrated trigger must fire even though the
        // raw estimate alone would not cross the threshold.
        var (_, sessionB, _) = await RunLongTurnAsync(100000, 16, 3.0);

        if (foldA > 0)
        {
            // The local estimator is larger than chars/4; widen both runs and keep the contrast.
            var (_, sessionA2, _) = await RunLongTurnAsync(200000, 40, 1.0);
            var (_, sessionB2, _) = await RunLongTurnAsync(200000, 40, 3.0);
            sessionA2.Checkpoints.Count.Should().Be(0);
            sessionB2.Checkpoints.Count.Should().BeGreaterThanOrEqualTo(1);
        }
        else
        {
            foldA.Should().Be(0);
            sessionB.Checkpoints.Count.Should().BeGreaterThanOrEqualTo(1);
        }
    }

    [Fact]
    public async Task MidTurnFolds_AreCappedPerTurn()
    {
        // Past the per-turn fold cap the loop stops folding and the window is allowed to
        // overflow, so we do NOT assert the turn runs to completion — only that folding
        // stays capped at MaxMidTurnFolds (32) per turn.
        var (_, session, sink) = await RunLongTurnAsync(20000, 50, 2.0);

        session.Checkpoints.Count.Should().BeLessThanOrEqualTo(32);
        var folds = sink.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "OnCheckpointStartedAsync");
        folds.Should().BeLessThanOrEqualTo(32);
    }

    private static async Task<(ScriptedLlm Llm, SessionState Session, IAcpEventSink Sink)> RunLongTurnAsync(
        int contextSize, int toolRounds, double usageMultiplier)
    {
        var llm = new ScriptedLlm(toolRounds, usageMultiplier);
        var tools = new ToolRegistry();
        tools.Register(new BigTool());

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System prompt" });

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        config.Llm.ContextSize = contextSize;
        var permissions = new PermissionEngine(config, renderer, renderer);
        var sink = Substitute.For<IAcpEventSink>();
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session, sink: sink);

        await loop.RunTurnAsync(TaskText, null, CancellationToken.None);
        return (llm, session, sink);
    }

    private static int TotalChars(IReadOnlyList<Message> messages) =>
        messages.Sum(m => m.Content?.Length ?? 0);

    private sealed class BigTool : ITool
    {
        private int _counter;

        public string Name => "BigRead";
        public string Description => "Returns a large read result";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;

        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            var content = $"call#{++_counter} " + new string('a', 8000);
            return Task.FromResult(ToolResult.Success(content));
        }
    }

    private sealed class ScriptedLlm : ILlmClient
    {
        private readonly int _toolRounds;
        private readonly double _usageMultiplier;

        public List<List<Message>> MainCalls { get; } = [];
        public List<List<Message>> SummaryCalls { get; } = [];

        public ScriptedLlm(int toolRounds, double usageMultiplier)
        {
            _toolRounds = toolRounds;
            _usageMultiplier = usageMultiplier;
        }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var snapshot = messages.ToList();

            if (tools is null)
            {
                SummaryCalls.Add(snapshot);
                yield return new StreamChunk { TextDelta = "mid-turn summary", IsComplete = false };
                await Task.Yield();
                yield return new StreamChunk { IsComplete = true };
                yield break;
            }

            MainCalls.Add(snapshot);
            var callNo = MainCalls.Count;

            if (callNo <= _toolRounds)
            {
                yield return new StreamChunk
                {
                    ToolCallDelta = new ToolCall { Id = $"call_{callNo}", Name = "BigRead", Arguments = $"{{\"n\":{callNo}}}" },
                    IsComplete = false,
                };
                await Task.Yield();
                yield return new StreamChunk { IsComplete = true, Usage = BuildUsage(snapshot) };
            }
            else
            {
                yield return new StreamChunk { TextDelta = "All done.", IsComplete = false };
                await Task.Yield();
                yield return new StreamChunk { IsComplete = true, Usage = BuildUsage(snapshot) };
            }
        }

        private UsageInfo BuildUsage(List<Message> snapshot)
        {
            var promptTokens = (int)(_usageMultiplier * snapshot.Sum(m => (m.Content?.Length ?? 0) / 4));
            return new UsageInfo { PromptTokens = promptTokens, CompletionTokens = 20 };
        }

        public void Dispose() { }
    }
}