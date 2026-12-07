using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class SummaryValidationTests
{
    public enum Reply { Ok, Empty, Whitespace, AnalysisOnly, Truncated, ResetMidStream, HttpError }

    [Theory]
    [InlineData(Reply.Empty)]
    [InlineData(Reply.Whitespace)]
    [InlineData(Reply.AnalysisOnly)]
    [InlineData(Reply.Truncated)]
    [InlineData(Reply.ResetMidStream)]
    [InlineData(Reply.HttpError)]
    public async Task Checkpoint_BadFirstSummary_IsRetriedOnce_ThenAccepted(Reply first)
    {
        var llm = new ScriptedSummaryLlm(first, Reply.Ok);
        var cp = new Checkpointer(llm, () => 100_000);
        var session = LongSession();

        var entry = await cp.CreateCheckpointAsync(session, CancellationToken.None);

        llm.Calls.Should().Be(2);
        entry.Summary.Should().Contain("good summary");
        session.Checkpoints.Should().ContainSingle();
    }

    [Fact]
    public async Task Checkpoint_CutOffSummary_RetryAsksForAShorterOne()
    {
        var llm = new ScriptedSummaryLlm(Reply.Truncated, Reply.Ok);
        var cp = new Checkpointer(llm, () => 100_000);

        await cp.CreateCheckpointAsync(LongSession(), CancellationToken.None);

        llm.SystemPrompts[0].Should().NotContain("YOUR PREVIOUS ATTEMPT WAS CUT OFF");
        llm.SystemPrompts[1].Should().Contain("YOUR PREVIOUS ATTEMPT WAS CUT OFF");
    }

    [Theory]
    [InlineData(Reply.Empty, Reply.Whitespace)]
    [InlineData(Reply.Truncated, Reply.Truncated)]
    [InlineData(Reply.ResetMidStream, Reply.Empty)]
    public async Task Checkpoint_TwoBadSummaries_Throws_AndLeavesTheSessionUntouched(Reply a, Reply b)
    {
        var llm = new ScriptedSummaryLlm(a, b);
        var cp = new Checkpointer(llm, () => 100_000);
        var session = LongSession();
        var before = session.Messages.ToList();

        var act = () => cp.CreateCheckpointAsync(session, CancellationToken.None);

        await act.Should().ThrowAsync<SummaryFailedException>();
        llm.Calls.Should().Be(2);
        session.Checkpoints.Should().BeEmpty();
        session.CheckpointCutoffIndex.Should().Be(0);
        session.Messages.Should().Equal(before);
    }

    [Fact]
    public async Task Compaction_TwoEmptySummaries_Throws_AndLeavesTheSessionUntouched()
    {
        var llm = new ScriptedSummaryLlm(Reply.Empty, Reply.Empty);
        var compactor = new Compactor(llm, () => 100_000);
        var session = LongSession();
        var before = session.Messages.ToList();

        var act = () => compactor.CompactAsync(session, null, CancellationToken.None);

        await act.Should().ThrowAsync<SummaryFailedException>();
        session.Messages.Should().Equal(before);
    }

    [Fact]
    public async Task Compaction_EmptyThenGood_Compacts()
    {
        var llm = new ScriptedSummaryLlm(Reply.Empty, Reply.Ok);
        var compactor = new Compactor(llm, () => 100_000);

        var (compacted, report) = await compactor.CompactAsync(LongSession(), null, CancellationToken.None);

        report.MessagesCompressed.Should().BeGreaterThan(0);
        report.SummaryText.Should().Contain("good summary");
        compacted.Messages.Should().Contain(m => m.Content != null && m.Content.Contains("good summary"));
    }

    [Fact]
    public void SummaryPrompt_StatesTheLengthLimit()
        => SummaryPrompt.BuildPrompt().Should().Contain("LENGTH LIMIT").And.Contain(ContextBudget.SummaryOutputReserve.ToString());

    [Theory]
    [InlineData("", true)]
    [InlineData("   \n ", true)]
    [InlineData("<analysis>thinking</analysis>", true)]
    [InlineData("<analysis>x</analysis><summary>  </summary>", true)]
    [InlineData("<summary>1. Primary request: fix it</summary>", false)]
    [InlineData("plain summary text", false)]
    public void IsEmptySummary(string raw, bool empty)
        => ChunkedSummary.IsEmptySummary(raw).Should().Be(empty);

    private static SessionState LongSession()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        for (var i = 0; i < 8; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"request {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"reply {i} " + new string('x', 3000) });
        }
        return session;
    }

    private sealed class ScriptedSummaryLlm(params Reply[] script) : ILlmClient
    {
        public int Calls { get; private set; }
        public List<string> SystemPrompts { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            SystemPrompts.Add(messages.FirstOrDefault(m => m.Role == MessageRole.System)?.Content ?? "");
            var reply = script[Math.Min(Calls, script.Length - 1)];
            Calls++;
            await Task.Yield();
            switch (reply)
            {
                case Reply.Ok:
                    yield return new StreamChunk { TextDelta = "<analysis>a</analysis><summary>good summary</summary>" };
                    yield return new StreamChunk { IsComplete = true };
                    break;
                case Reply.Empty:
                    yield return new StreamChunk { IsComplete = true };
                    break;
                case Reply.Whitespace:
                    yield return new StreamChunk { TextDelta = "  \n\n " };
                    yield return new StreamChunk { IsComplete = true };
                    break;
                case Reply.AnalysisOnly:
                    yield return new StreamChunk { TextDelta = "<analysis>only thinking</analysis>" };
                    yield return new StreamChunk { IsComplete = true };
                    break;
                case Reply.Truncated:
                    yield return new StreamChunk { TextDelta = "<analysis>very long analysis that never ends" };
                    yield return new StreamChunk { IsComplete = true, OutputTruncated = true };
                    break;
                case Reply.ResetMidStream:
                    yield return new StreamChunk { TextDelta = "<summary>partial" };
                    throw new LlmStreamResetException("connection reset", partialOutputReceived: true);
                case Reply.HttpError:
                    throw new HttpRequestException("LLM API error: upstream unavailable");
            }
        }

        public void Dispose() { }
    }
}
