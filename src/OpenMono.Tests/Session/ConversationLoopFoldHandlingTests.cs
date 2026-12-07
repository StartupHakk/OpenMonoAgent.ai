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
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

/// <summary>Checkpoint/compaction failure handling and ordering in the conversation loop.</summary>
public class ConversationLoopFoldHandlingTests
{
    private const int Ctx = 100_000;

    private static int CheckpointAt(AppConfig c) => ContextBudget.CheckpointAt(Ctx, c.Llm.MaxOutputTokens, 0, c.Context.CheckpointPctValue, c.Context.CompactPctCap);
    private static int CompactAt(AppConfig c) => ContextBudget.CompactAt(Ctx, c.Llm.MaxOutputTokens, 0, c.Context.CompactPctCap);

    [Fact]
    public async Task PreTurn_CheckpointSummaryFails_TurnContinues_HistoryUntouched()
    {
        var config = Config();
        var session = SessionFilledTo(CheckpointAt(config) + 1000);
        var before = session.Messages.ToList();
        var llm = new FoldLlm(_ => null); // every summary empty
        var (loop, sink) = Loop(llm, session, config);

        await loop.RunTurnAsync("Hi", null, CancellationToken.None);

        session.Messages.Last().Content.Should().Be("Done.");
        session.Messages.Take(before.Count).Should().Equal(before, "a failed summary removes nothing");
        session.Checkpoints.Should().BeEmpty();
        llm.SummaryCalls.Should().Be(2, "one attempt plus one retry, and no further attempts this turn");
        await sink.Received().OnSubAgentLogAsync(Arg.Is<string>(s => s.StartsWith("Checkpoint failed")));
    }

    [Fact]
    public async Task PreTurn_CheckpointFails_StillOverCompactionThreshold_CompactsBeforeSending()
    {
        // The pre-turn checkpoint and compaction used to be either/or: once a checkpoint was
        // attempted, compaction was not considered even when the window stayed over its threshold.
        var config = Config();
        var session = SessionFilledTo(CompactAt(config) + 1000);
        var llm = new FoldLlm(i => i < 2 ? null : "<summary>short</summary>"); // checkpoint fails twice, compaction works
        var (loop, sink) = Loop(llm, session, config);

        await loop.RunTurnAsync("Hi", null, CancellationToken.None);

        await sink.Received().OnCheckpointStartedAsync("pre-turn", Arg.Any<int>());
        await sink.Received().OnCompactionStartedAsync("auto", Arg.Any<int>());
        session.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content!.StartsWith("[Conversation summary"));
        session.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content == "Hi", "the user's message must survive");
        session.Messages.Last().Content.Should().Be("Done.");
        llm.MainCalls.Should().ContainSingle();
        TokenEstimate.EstimatePayload(llm.MainCalls[0]).Should().BeLessThan(CompactAt(config));
    }

    [Fact]
    public async Task PreTurn_CompactionFails_ButWindowStillFits_TurnContinues()
    {
        var config = Config();
        var session = SessionFilledTo(CompactAt(config) + 1000);
        var before = session.Messages.ToList();
        var llm = new FoldLlm(_ => "   ");
        var (loop, sink) = Loop(llm, session, config);

        var act = () => loop.RunTurnAsync("Hi", null, CancellationToken.None);

        await act.Should().NotThrowAsync();
        session.Messages.Take(before.Count).Should().Equal(before);
        session.Messages.Last().Content.Should().Be("Done.");
        await sink.Received().OnSubAgentLogAsync(Arg.Is<string>(s => s.StartsWith("Compaction failed")));
    }

    [Fact]
    public async Task ManualCompaction_Failure_DoesNotThrow_AndKeepsHistory()
    {
        var config = Config();
        var session = SessionFilledTo(20_000);
        var before = session.Messages.ToList();
        var (loop, _) = Loop(new FoldLlm(_ => null), session, config);

        var act = () => loop.RunManualCompactionAsync(null, CancellationToken.None);

        await act.Should().NotThrowAsync();
        session.Messages.Should().Equal(before);
    }

    [Fact]
    public async Task Compaction_ReportsTheCheckpointsItFolded()
    {
        var config = Config();
        var session = SessionFilledTo(20_000);
        session.Checkpoints.Add(new CheckpointEntry { Id = "a", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 3, Summary = "s1" });
        session.Checkpoints.Add(new CheckpointEntry { Id = "b", CreatedAt = DateTime.UtcNow, TurnIndex = 2, CutoffMessageIndex = 5, Summary = "s2" });
        session.CheckpointCutoffIndex = 5;
        var (loop, sink) = Loop(new FoldLlm(_ => "<summary>merged</summary>"), session, config);

        await loop.RunManualCompactionAsync(null, CancellationToken.None);

        session.Checkpoints.Should().BeEmpty();
        await sink.Received().OnCompactionAsync(Arg.Any<int>(), Arg.Any<double>(), 2, Arg.Any<string?>(), "manual",
            Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>());
    }

    [Fact]
    public async Task MidTurn_StillOverflowingAfterCompaction_EndsTheTurn_InsteadOfSending()
    {
        var config = new AppConfig();
        config.Llm.ContextSize = 30_000;
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System prompt" });
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"old request {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"old reply {i} " + new string('o', 3000) });
        }
        var llm = new FoldLlm(_ => "<summary>short</summary>", toolCallsFirst: 9);
        var tools = new ToolRegistry();
        tools.Register(new WideTool());
        var renderer = new TerminalRenderer();
        var sink = Substitute.For<IAcpEventSink>();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session, sink: sink);

        var act = () => loop.RunTurnAsync("read everything", null, CancellationToken.None);

        await act.Should().NotThrowAsync();
        llm.MainCalls.Should().ContainSingle("a window that still overflows after compaction must not be sent");
        session.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content == "read everything",
            "ending the turn on a known overflow must not go through the overflow ladder, which drops the user's message");
    }

    private static AppConfig Config()
    {
        var config = new AppConfig();
        config.Llm.ContextSize = Ctx;
        return config;
    }

    private static SessionState SessionFilledTo(int tokens)
    {
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System prompt" });
        var i = 0;
        while (TokenEstimate.EstimatePayload([.. session.Messages, new Message { Role = MessageRole.User, Content = "Hi" }]) < tokens)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"request {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"reply {i} " + new string('r', 4000) });
            i++;
        }
        return session;
    }

    private static (ConversationLoop Loop, IAcpEventSink Sink) Loop(FoldLlm llm, SessionState session, AppConfig config)
    {
        var renderer = new TerminalRenderer();
        var sink = Substitute.For<IAcpEventSink>();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session, sink: sink);
        return (loop, sink);
    }

    /// <summary>Summary requests (the no-tools summary prompt) get <c>summary(i)</c>; other requests answer "Done.".</summary>
    private sealed class FoldLlm(Func<int, IReadOnlyList<Message>, string?> summary, int toolCallsFirst = 0) : ILlmClient
    {
        public FoldLlm(Func<int, string?> summary, int toolCallsFirst = 0) : this((i, _) => summary(i), toolCallsFirst) { }

        public int SummaryCalls { get; private set; }
        public List<List<Message>> MainCalls { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (messages.Count > 0 && messages[0].Role == MessageRole.System
                && messages[0].Content?.Contains("Respond with TEXT ONLY") == true)
            {
                var text = summary(SummaryCalls++, messages);
                if (text is not null) yield return new StreamChunk { TextDelta = text };
                yield return new StreamChunk { IsComplete = true };
                yield break;
            }

            MainCalls.Add(messages.ToList());
            if (MainCalls.Count == 1 && toolCallsFirst > 0)
            {
                for (var i = 1; i <= toolCallsFirst; i++)
                    yield return new StreamChunk { ToolCallDelta = new ToolCall { Id = $"call_{i}", Name = "WideRead", Arguments = $"{{\"n\":{i}}}" } };
                yield return new StreamChunk { IsComplete = true };
                yield break;
            }
            yield return new StreamChunk { TextDelta = "Done." };
            yield return new StreamChunk { IsComplete = true };
        }

        public void Dispose() { }
    }

    private sealed class WideTool : ITool
    {
        private int _n;
        public string Name => "WideRead";
        public string Description => "Returns a wide result";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => Task.FromResult(ToolResult.Success($"part {++_n} " + new string((char)('a' + _n), 15_000)));
    }
}
