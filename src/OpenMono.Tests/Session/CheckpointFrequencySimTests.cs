using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Llm;
using OpenMono.Session;
using Xunit.Abstractions;

namespace OpenMono.Tests.Session;

/// <summary>
/// Long synthetic conversation driven through the checkpointer the way the loop drives it
/// (check before every request: at turn start and after every tool batch). Measures how many
/// checkpoints fire and the window fill each one leaves behind.
/// </summary>
public class CheckpointFrequencySimTests(ITestOutputHelper output)
{
    private const int ContextSize = 65_536;

    public sealed record Fold(int Turn, int Round, double FillBefore, double FillAfter, int Compressed);

    internal static async Task<List<Fold>> RunAsync(int turns, Func<int, int> roundsForTurn, int toolChars = 6000, bool notices = true)
    {
        var cp = new Checkpointer(new GrowingSummaryLlm(), () => ContextSize);
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System prompt " + new string('s', 4000) });
        var folds = new List<Fold>();
        var call = 0;

        async Task CheckAsync(int turn, int round)
        {
            if (!cp.NeedsCheckpoint(session)) return;
            var before = Fill(cp, session);
            var entry = await cp.CreateCheckpointAsync(session, CancellationToken.None);
            folds.Add(new Fold(turn, round, before, Fill(cp, session), entry.MessagesCompressed));
        }

        for (var t = 0; t < turns; t++)
        {
            session.TurnCount = t + 1;
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"turn {t}: please continue the work " + new string('u', 400) });
            await CheckAsync(t, 0);
            var rounds = roundsForTurn(t);
            for (var r = 1; r <= rounds; r++)
            {
                var id = $"call_{++call}";
                session.AddMessage(new Message
                {
                    Role = MessageRole.Assistant,
                    Content = "Looking at the next file.",
                    ToolCalls = [new ToolCall { Id = id, Name = "FileRead", Arguments = $"{{\"path\":\"src/file{call}.cs\"}}" }],
                });
                session.AddMessage(new Message { Role = MessageRole.Tool, ToolCallId = id, ToolName = "FileRead", Content = $"file {call} " + new string('x', toolChars) });
                if (notices && r % 5 == 0)
                    session.AddMessage(InternalNotices.Note("[System: Explore budget note " + new string('n', 300) + "]"));
                await CheckAsync(t, r);
            }
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"Done with turn {t}. " + new string('a', 800) });
        }
        return folds;
    }

    private static double Fill(Checkpointer cp, SessionState session)
        => (double)TokenEstimator.EstimateMessages(cp.BuildContextWindow(session)) / ContextSize;

    internal static string Describe(string name, int turns, List<Fold> folds)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== {name}: {folds.Count} checkpoints over {turns} turns (64K window)");
        for (var w = 0; w < turns; w += turns / 4)
            sb.AppendLine($"   turns {w}-{w + turns / 4 - 1}: {folds.Count(f => f.Turn >= w && f.Turn < w + turns / 4)} checkpoints");
        if (folds.Count > 0)
            sb.AppendLine($"   fill after: avg {folds.Average(f => f.FillAfter):P0}, max {folds.Max(f => f.FillAfter):P0}; freed per checkpoint avg {folds.Average(f => f.FillBefore - f.FillAfter):P0}, min {folds.Min(f => f.FillBefore - f.FillAfter):P0}");
        foreach (var f in folds)
            sb.AppendLine($"   t{f.Turn}.r{f.Round}: {f.FillBefore:P0} -> {f.FillAfter:P0} ({f.Compressed} msgs)");
        return sb.ToString();
    }

    // Agentic turns of 1–9 tool reads (≈1.6K tokens each): the kept-verbatim recent turns vary
    // from a few K to well over half the window.
    private static int MixedRounds(int t) => 1 + (t * 7 % 9);

    // Turns that grow longer as the session goes on (the "conversation grows" case).
    private static int GrowingRounds(int t) => 1 + Math.Min(9, t / 6);

    [Theory]
    [InlineData("mixed", true)]
    [InlineData("growing", true)]
    [InlineData("mixed", false)]
    [InlineData("growing", false)]
    [InlineData("one-long-turn", true)]
    public async Task LongConversation_EachCheckpointFreesARealChunk_AndFrequencyDoesNotClimb(string shape, bool notices)
    {
        var turns = shape == "one-long-turn" ? 4 : 80;
        Func<int, int> rounds = shape switch { "mixed" => MixedRounds, "growing" => GrowingRounds, _ => _ => 200 };
        var folds = await RunAsync(turns, rounds, notices: notices);
        shape += notices ? " (with harness notes)" : " (no harness notes)";
        output.WriteLine(Describe(shape, turns, folds));
        var report = Environment.GetEnvironmentVariable("OMA_CKPT_SIM_OUT");
        if (!string.IsNullOrEmpty(report)) File.AppendAllText(report, Describe(shape, turns, folds));

        folds.Should().NotBeEmpty();
        // Every checkpoint leaves the window well below the trigger (≈60% target + one turn of slack).
        folds.Should().OnlyContain(f => f.FillAfter <= 0.66, "each checkpoint should fold down to the target fill");
        // Each checkpoint frees a real chunk, not a sliver.
        folds.Should().OnlyContain(f => f.FillBefore - f.FillAfter >= 0.15);
        // No checkpoint on consecutive requests.
        for (var i = 1; i < folds.Count; i++)
            (folds[i].Turn * 100 + folds[i].Round).Should().NotBe(folds[i - 1].Turn * 100 + folds[i - 1].Round + 1);
    }

    /// <summary>Summary that grows with every merge (as a rolling summary does), up to ~3K tokens.</summary>
    private sealed class GrowingSummaryLlm : ILlmClient
    {
        private int _len = 1200;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var text = "<summary>\n" + new string('m', _len) + "\n</summary>";
            _len = Math.Min(_len + 1600, 12_000);
            yield return new StreamChunk { TextDelta = text };
            yield return new StreamChunk { IsComplete = true };
        }

        public void Dispose() { }
    }
}
