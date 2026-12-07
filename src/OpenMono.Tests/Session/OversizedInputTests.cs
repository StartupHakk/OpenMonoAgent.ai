using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

public class OversizedInputTests : IDisposable
{
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "oma-oversize-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); }
        catch { /* best effort */ }
    }

    private ConversationLoop MakeLoop(ILlmClient llm, SessionState session, int ctx)
    {
        var config = new AppConfig { Llm = { ContextSize = ctx }, DataDirectory = _dataDir };
        session.EffectiveContext = new EffectiveContext(ctx, ContextSizeSource.Server, "http://test", null, null, null, DateTime.UtcNow);
        var renderer = new TerminalRenderer();
        var compactor = new Compactor(llm, contextSize: ctx);
        return new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session, compactor: compactor);
    }

    private static SessionState NewSession()
    {
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        return session;
    }

    private sealed class SimulatedServer : ILlmClient
    {
        private readonly int _nCtx;

        public SimulatedServer(int nCtx) => _nCtx = nCtx;

        public List<List<Message>> MainCalls { get; } = new();
        public int SummaryCalls { get; private set; }
        public int Rejected { get; private set; }
        public int ForceOverflowOnMainCalls { get; set; }
        public string OverflowMessage { get; set; } = "request (70000 tokens) exceeds the available context size";
        public string Reply { get; set; } = "ok";

        public void Dispose() { }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            System.Text.Json.JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var isMain = tools is not null;
            if (isMain)
                MainCalls.Add(messages.ToList());
            else
                SummaryCalls++;

            if (isMain && ForceOverflowOnMainCalls > 0)
            {
                ForceOverflowOnMainCalls--;
                Rejected++;
                throw new ContextOverflowException(OverflowMessage);
            }

            if (TokenEstimate.EstimatePayload(messages, tools) > _nCtx)
            {
                Rejected++;
                throw new ContextOverflowException("request (70000 tokens) exceeds the available context size");
            }

            yield return new StreamChunk { TextDelta = isMain ? Reply : "summary of earlier turns", IsComplete = false };
            await Task.Yield();
            yield return new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 100, CompletionTokens = 5 } };
        }
    }

    [Fact]
    public async Task OverBudgetHistory_IsCompactedBeforeTheRequestIsSent()
    {
        const int ctx = 8192;
        var session = NewSession();
        for (var i = 0; i < 12; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"u{i} " + new string('a', 1400) });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"a{i} " + new string('b', 1400) });
        }

        var server = new SimulatedServer(ctx);
        var loop = MakeLoop(server, session, ctx);

        await loop.RunTurnAsync("small question", null, default);

        server.SummaryCalls.Should().BeGreaterThanOrEqualTo(1);
        server.Rejected.Should().Be(0);
        server.MainCalls.Should().NotBeEmpty();
        foreach (var call in server.MainCalls)
            TokenEstimate.EstimatePayload(call, null).Should().BeLessThanOrEqualTo(ctx);
        server.MainCalls[0].Count.Should().BeLessThan(26, "older turns are folded into a summary before the first request");
        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
    }

    [Fact]
    public void FitConversationText_ShrinksToTheBudget_KeepingTheNewestText()
    {
        var text = new string('o', 50_000) + "NEWEST";
        var fitted = SummarySafety.FitConversationText(text, "sys", 8192);
        fitted.Length.Should().BeLessThan(8192 * 4 * 7 / 10);
        fitted.Should().EndWith("NEWEST");
        fitted.Should().Contain("omitted");
        SummarySafety.FitConversationText("short", "sys", 8192).Should().Be("short");
    }

    [Fact]
    public async Task OversizedMessage_IsSpilledToFile_AndNeverSentWhole()
    {
        const int ctx = 65536;
        var sb = new StringBuilder();
        var n = 0;
        while (sb.Length < 135_000)
        {
            sb.Append($"line {n:D6} ").Append('x', 40).Append('\n');
            n++;
        }
        var paste = sb.ToString()[..135_000];

        var session = NewSession();
        var server = new SimulatedServer(ctx);
        var loop = MakeLoop(server, session, ctx);

        await loop.RunTurnAsync("please review:\n" + paste, null, default);

        server.Rejected.Should().Be(0);
        foreach (var call in server.MainCalls)
            call.Should().NotContain(m => m.Content != null && m.Content.Length > 20_000);

        var userMessage = session.Messages.First(m => m.Role == MessageRole.User);
        InputBudget.IsSpilled(userMessage.Content).Should().BeTrue();
        userMessage.Content.Should().Contain("--- beginning ---");

        var match = Regex.Match(userMessage.Content!, @"The full text is at: (.+?) \(");
        match.Success.Should().BeTrue();
        var path = match.Groups[1].Value;
        path.Should().StartWith(Path.Combine(_dataDir, "content-cache", session.Id));
        userMessage.Content.Should().Contain("Line numbers in the file count from the first line");
        File.ReadAllText(path).Should().Be("please review:\n" + paste);

        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
    }

    [Fact]
    public async Task OversizedMessageAddedDirectly_IsSpilledOnContinue()
    {
        const int ctx = 65536;
        var sb = new StringBuilder();
        var n = 0;
        while (sb.Length < 140_000)
        {
            sb.Append('y', 100).Append('\n');
            n++;
        }
        var big = sb.ToString()[..140_000];

        var session = NewSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = big });
        var server = new SimulatedServer(ctx);
        var loop = MakeLoop(server, session, ctx);

        await loop.ContinueTurnAsync(default);

        server.Rejected.Should().Be(0);
        var userMessage = session.Messages.First(m => m.Role == MessageRole.User);
        InputBudget.IsSpilled(userMessage.Content).Should().BeTrue();
        foreach (var call in server.MainCalls)
            call.Should().NotContain(m => m.Content != null && m.Content.Length > 20_000);
    }

    [Fact]
    public async Task StuckOversizedMessage_FromEarlierTurn_IsHealedOnNextTurn()
    {
        const int ctx = 65536;
        var session = NewSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = new string('y', 150_000) });
        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "earlier reply" });
        var server = new SimulatedServer(ctx);
        var loop = MakeLoop(server, session, ctx);

        await loop.RunTurnAsync("next question", null, default);

        server.Rejected.Should().Be(0);
        var earlier = session.Messages.First(m => m.Role == MessageRole.User);
        InputBudget.IsSpilled(earlier.Content).Should().BeTrue();
        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":400,\"message\":\"request (98811 tokens) exceeds the available context size (65536 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":98811,\"n_ctx\":65536}}", 98811)]
    [InlineData("request (70000 tokens) exceeds the available context size", 70000)]
    public void ServerPromptTokens_ParsesTheReportedCount(string message, int expected)
    {
        InputBudget.ServerPromptTokens(message).Should().Be(expected);
    }

    [Fact]
    public void ServerPromptTokens_ReturnsNull_WhenNoCountIsReported()
    {
        InputBudget.ServerPromptTokens("context length exceeded").Should().BeNull();
        InputBudget.ServerPromptTokens(null).Should().BeNull();
    }

    [Fact]
    public void CalibratedCap_ScalesByTheServerRatio()
    {
        InputBudget.CalibratedCap(65536, 30420, 98811).Should().BeInRange(5000, 5100);
        InputBudget.CalibratedCap(65536, 30000, null).Should().Be(16384);
        InputBudget.CalibratedCap(65536, 30000, 20000).Should().Be(16384);
    }

    [Fact]
    public async Task DenseContent_OverflowAtTheServer_IsSpilledWithACalibratedCap()
    {
        const int ctx = 65536;
        var session = NewSession();
        var server = new SimulatedServer(ctx)
        {
            ForceOverflowOnMainCalls = 1,
            OverflowMessage = "request (98811 tokens) exceeds the available context size (65536 tokens)",
        };
        var loop = MakeLoop(server, session, ctx);

        await loop.RunTurnAsync(new string('k', 24_000), null, default);

        var userMessage = session.Messages.First(m => m.Role == MessageRole.User);
        InputBudget.IsSpilled(userMessage.Content).Should().BeTrue();
        server.MainCalls.Should().HaveCount(2);
        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
    }

    [Fact]
    public async Task OverflowTwice_SpillsTheMessageAndRetries()
    {
        const int ctx = 65536;
        var session = NewSession();
        var server = new SimulatedServer(ctx)
        {
            ForceOverflowOnMainCalls = 2,
            // No token count in the message, so the first recovery cannot calibrate a cap.
            OverflowMessage = "context length exceeded",
        };
        var loop = MakeLoop(server, session, ctx);

        await loop.RunTurnAsync(new string('z', 5000), null, default);

        server.MainCalls.Should().HaveCount(3);
        var userMessage = session.Messages.First(m => m.Role == MessageRole.User);
        InputBudget.IsSpilled(userMessage.Content).Should().BeTrue();
        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
    }

    [Fact]
    public async Task OverflowThatNeverClears_RemovesTheMessage_AndSessionKeepsWorking()
    {
        const int ctx = 65536;
        var session = NewSession();
        var server = new SimulatedServer(ctx) { ForceOverflowOnMainCalls = 100 };
        var loop = MakeLoop(server, session, ctx);

        var act = () => loop.RunTurnAsync(new string('q', 5000), null, default);
        await act.Should().NotThrowAsync();

        session.Messages.Should().NotContain(m => m.Content != null && m.Content.Contains(new string('q', 5000)));
        session.Messages.Should().NotContain(m => m.Role == MessageRole.Assistant);
        session.Messages.Should().NotContain(m => m.Role == MessageRole.Tool);

        server.ForceOverflowOnMainCalls = 0;
        await loop.RunTurnAsync("hello again", null, default);

        session.Messages[^1].Role.Should().Be(MessageRole.Assistant);
        session.Messages[^1].Content.Should().Be("ok");
        session.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content == "hello again");
    }
}