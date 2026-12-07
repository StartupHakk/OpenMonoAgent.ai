using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class CompactorTests
{
    [Fact]
    public async Task CompactAsync_NeverEvictsAnUnansweredToolCall_EvenWhenItFallsOutsideTheKeepWindow()
    {
        var compactor = new Compactor(new SummaryLlm(), contextSizeProvider: () => 100_000);
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });

        // Two ordinary turns of real history — something to actually summarize.
        for (var i = 0; i < 2; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"pre {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"pre-reply {i}" });
        }

        // A risky call that's still awaiting a permission decision.
        session.AddMessage(new Message { Role = MessageRole.User, Content = "delete the prod table" });
        session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = [new ToolCall { Id = "call_pending", Name = "DangerousTool", Arguments = "{}" }],
        });

        // Five more turns pass before the user gets back to answering that permission prompt —
        // enough to push it outside the default 4-turn "recent" window.
        for (var i = 0; i < 5; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"meanwhile {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"ok {i}" });
        }

        var (compacted, report) = await compactor.CompactAsync(session);

        report.MessagesCompressed.Should().BeGreaterThan(0, "the two 'pre' turns should have actually been summarized");
        var pending = compacted.Messages.FirstOrDefault(m =>
            m.ToolCalls?.Any(c => c.Id == "call_pending") == true);
        pending.Should().NotBeNull(
            "a tool call still awaiting a permission decision must survive compaction — " +
            "resolving it later needs to find this exact message still in history");
    }

    [Fact]
    public async Task CompactAsync_SummarizesTheWindow_NotRawPreCheckpointHistory()
    {
        var llm = new CapturingLlm();
        var compactor = new Compactor(llm, contextSizeProvider: () => 100_000);
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "RAW-OLD request" });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "RAW-OLD reply" });
        var cutoff = session.Messages.Count;
        for (var i = 0; i < 8; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"after {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"after-reply {i}" });
        }
        session.Checkpoints.Add(new CheckpointEntry
        {
            Id = "cp1", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = cutoff,
            Summary = "FACT-FROM-SUMMARY: deploy target is staging",
        });
        session.CheckpointCutoffIndex = cutoff;

        var (_, report) = await compactor.CompactAsync(session);

        report.MessagesCompressed.Should().BeGreaterThan(0);
        report.Chunks.Should().Be(1);
        var input = string.Join("\n", llm.Requests.Single().Select(m => m.Content));
        input.Should().Contain("FACT-FROM-SUMMARY");
        input.Should().NotContain("RAW-OLD", "pre-checkpoint raw history is covered by the checkpoint summary");
    }

    [Fact]
    public async Task CompactAsync_HistoryThreeTimesTheWindow_ChunksInsteadOfThrowing()
    {
        const int window = 8_000;
        var llm = new CapturingLlm();
        var compactor = new Compactor(llm, contextSizeProvider: () => window);
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        var filler = new string('z', 2_000);
        for (var i = 0; i < 24; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"q{i} {filler}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"a{i} {filler}" });
        }
        Compactor.EstimateTokens(session.Messages).Should().BeGreaterThan(window * 2);

        var act = async () => await compactor.CompactAsync(session);
        var (compacted, report) = (await act.Should().NotThrowAsync()).Subject;

        report.Chunks.Should().BeGreaterThan(1);
        llm.Requests.Count.Should().Be(report.Chunks + 1, "one request per chunk plus the merge");
        llm.Requests.Should().OnlyContain(r => Compactor.EstimateTokens(r) <= (int)(window * 0.80));
        llm.Requests.Last()[0].Content.Should().Contain("partial summaries");
        compacted.Messages.Should().Contain(m => m.Content != null && m.Content.StartsWith("[Conversation summary"));
    }

    [Fact]
    public void EvictLargeToolOutputs_PlaceholderKeepsArtifactId()
    {
        var big = "[output truncated — full output saved as artifact bash_20260101_ab12cd34 at /tmp/x.txt]\n"
                  + new string('o', 5_000);
        var (msgs, count, _) = OpenMono.Utils.SummarySafety.EvictLargeToolOutputs(
        [
            new Message { Role = MessageRole.Tool, ToolCallId = "t1", ToolName = "Bash", Content = big },
            new Message { Role = MessageRole.Tool, ToolCallId = "t2", ToolName = "Grep", Content = new string('g', 5_000) },
        ]);

        count.Should().Be(2);
        msgs[0].Content.Should().Be(
            $"[Tool result evicted — was {big.Length} chars from Bash; artifact bash_20260101_ab12cd34, use ReadOutput]");
        msgs[1].Content.Should().Be("[Tool result evicted — was 5000 chars from Grep]");
    }

    [Fact]
    public async Task CompactAsync_ArtifactIdSurvivesIntoSummaryInput()
    {
        var llm = new CapturingLlm();
        var compactor = new Compactor(llm, contextSizeProvider: () => 100_000);
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "run it" });
        session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = [new ToolCall { Id = "t1", Name = "Bash", Arguments = "{}" }],
        });
        session.AddMessage(new Message
        {
            Role = MessageRole.Tool, ToolCallId = "t1", ToolName = "Bash",
            Content = "saved as artifact bash_20260101_feedbeef\n" + new string('o', 5_000),
        });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "done" });
        for (var i = 0; i < 5; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"later {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"ok {i}" });
        }

        await compactor.CompactAsync(session);

        llm.Requests.Single()[1].Content.Should().Contain("artifact bash_20260101_feedbeef, use ReadOutput");
    }

    private sealed class CapturingLlm : ILlmClient
    {
        public readonly List<List<Message>> Requests = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(messages.ToList());
            yield return new StreamChunk { TextDelta = $"<summary>part summary {Requests.Count}</summary>", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Fact]
    public void NeedsCompaction_ReadsContextSizeLazily()
    {
        var contextSize = 131_072;
        var compactor = new Compactor(new SummaryLlm(), () => contextSize);

        var messages = new List<Message>
        {
            new() { Role = MessageRole.System, Content = "sys" },
        };
        // Enough non-system, non-recent messages that HasCompactableContent is true:
        // the recent-turns window keeps only the last 4 user turns, so 8 turns leave 8
        // older non-system messages eligible for compaction.
        for (var i = 0; i < 8; i++)
        {
            messages.Add(new Message { Role = MessageRole.User, Content = $"older turn {i}" });
            messages.Add(new Message { Role = MessageRole.Assistant, Content = $"older reply {i}" });
        }

        compactor.NeedsCompaction(messages, lastPromptTokens: 60_000)
            .Should().BeFalse("60k tokens is under 80% of a 131072 window");

        contextSize = 65_536;

        compactor.NeedsCompaction(messages, lastPromptTokens: 60_000)
            .Should().BeTrue("60k tokens is over 80% of a 65536 window");
    }

    private sealed class SummaryLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new StreamChunk { TextDelta = "summary of old turns", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
