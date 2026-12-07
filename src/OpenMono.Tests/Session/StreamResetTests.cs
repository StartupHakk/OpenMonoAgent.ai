using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

/// <summary>
/// Covers mid-stream connection-reset hardening: OpenAiCompatClient retries when nothing has
/// been yielded yet, throws LlmStreamResetException once partial output reached the caller
/// (never silently re-plays a request that could duplicate tool calls), and ConversationLoop
/// recovers the turn exactly once with an injected notice.
/// </summary>
public class StreamResetTests : IAsyncLifetime
{
    // ─── OpenAiCompatClient: SSE read-loop reset ───────────────────────────────

    [Fact]
    public async Task Client_ResetBeforeAnyYield_IsRetried_AndSucceeds()
    {
        var (client, requests) = SpawnClient(resetFirstRequest: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var chunks = new List<StreamChunk>();
        await foreach (var c in client.StreamChatAsync(Msgs(), null, Opts(), cts.Token))
            chunks.Add(c);

        chunks.Should().Contain(c => c.TextDelta == "hello");
        chunks.Should().Contain(c => c.IsComplete);
        Volatile.Read(ref requests.Value).Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Client_ResetAfterChunksYielded_ThrowsLlmStreamReset_NoRetry()
    {
        var (client, requests) = SpawnClient(resetFirstRequest: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var chunks = new List<StreamChunk>();
        LlmStreamResetException? caught = null;
        await Assert.ThrowsAsync<LlmStreamResetException>(async () =>
        {
            try
            {
                await foreach (var c in client.StreamChatAsync(Msgs(), null, Opts(), cts.Token))
                    chunks.Add(c);
            }
            catch (LlmStreamResetException ex)
            {
                caught = ex;
                throw;
            }
        });

        // Partial output did reach the caller, and the failed request was NOT re-issued.
        caught!.PartialOutputReceived.Should().BeTrue();
        chunks.Should().Contain(c => c.TextDelta == "partial");
        Volatile.Read(ref requests.Value).Should().Be(1);
    }

    // ─── ConversationLoop: recover once, then surface ─────────────────────────

    [Fact]
    public async Task Loop_ResetsOnce_InjectsNoticeAndContinuesTurn()
    {
        var rounds = new List<FakeRound>
        {
            ResetRound(),          // partial text, then the stream dies mid-response
            TextRound(),           // recovered attempt finishes normally
        };

        var (session, journal, loop) = Build(rounds);
        await loop.RunTurnAsync("do the thing", null, CancellationToken.None);

        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("stream reset"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("text_only");
    }

    [Fact]
    public async Task Loop_SecondResetInSameTurn_IsNotRetriedForever()
    {
        var rounds = new List<FakeRound>
        {
            ResetRound(),
            ResetRound(),   // second reset in the same turn → surfaces as a normal error
            TextRound(),
        };

        var (_, _, loop) = Build(rounds);

        await Assert.ThrowsAsync<LlmStreamResetException>(async () =>
            await loop.RunTurnAsync("do the thing", null, CancellationToken.None));
    }

    [Fact]
    public async Task Loop_ResetsOnce_NoticeInjectedExactlyOnce()
    {
        var rounds = new List<FakeRound>
        {
            ResetRound(),
            ResetRound(),
        };

        var (session, _, loop) = Build(rounds);
        await Assert.ThrowsAsync<LlmStreamResetException>(() =>
            loop.RunTurnAsync("do the thing", null, CancellationToken.None));

        session.Messages.Count(m =>
            m.Role == MessageRole.User && m.Content != null && m.Content.Contains("stream reset")).Should().Be(1);
    }

    // ─── Harness ────────────────────────────────────────────────────────────────

    private static int _port = 49152;

    private static List<Message> Msgs() => [new Message { Role = MessageRole.User, Content = "hi" }];

    private static LlmOptions Opts() => new() { Model = "test-model", MaxTokens = 64 };

    private static string Sse(string json) => $"data: {json}\n\n";

    private static string TextEvent(string text) =>
        Sse("{\"choices\":[{\"delta\":{\"content\":\"" + text + "\"}}]}");

    /// <summary>
    /// Starts a one-shot HttpListener on 127.0.0.1. The first request receives SSE headers plus
    /// ("partial" event when <paramref name="resetFirstRequest"/>), then the connection is
    /// RST-aborted mid-body. Every later request gets a complete stream.
    /// </summary>
    private static (OpenAiCompatClient client, Counter requests) SpawnClient(bool resetFirstRequest)
    {
        var port = Interlocked.Add(ref _port, 1);
        var prefix = $"http://127.0.0.1:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var requests = new Counter();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                var n = Interlocked.Increment(ref requests.Value);
                try
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";

                    if (n == 1 && resetFirstRequest)
                    {
                        // Headers + one chunk reach the client, then RST mid-body.
                        var partial = Encoding.UTF8.GetBytes(TextEvent("partial"));
                        await ctx.Response.OutputStream.WriteAsync(partial);
                        await ctx.Response.OutputStream.FlushAsync();
                        ctx.Response.Abort();
                    }
                    else if (n == 1)
                    {
                        // Headers out, then RST before any body — reset before any yield.
                        await ctx.Response.OutputStream.FlushAsync();
                        ctx.Response.Abort();
                    }
                    else
                    {
                        var full = Encoding.UTF8.GetBytes(TextEvent("hello") + "data: [DONE]\n\n");
                        await ctx.Response.OutputStream.WriteAsync(full);
                        ctx.Response.Close();
                    }
                }
                catch
                {
                    // Aborted connections can throw server-side too; next request gets a full body.
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        });

        var client = new OpenAiCompatClient(new LlmConfig
        {
            Endpoint = $"http://127.0.0.1:{port}",
            Model = "test-model",
            MaxConcurrentRequests = 4,
        });
        return (client, requests);
    }

    private sealed class Counter
    {
        public int Value;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    // ─── ConversationLoop harness (same shape as ConversationLoopTests) ─────────

    private static (SessionState session, TurnJournal journal, ConversationLoop loop) Build(
        List<FakeRound> rounds)
    {
        var llm = new FakeLlmClient([.. rounds]);
        var tools = new ToolRegistry();

        var config = new AppConfig();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });

        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var tempDir = Path.Combine(Path.GetTempPath(), $"openmono-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var journal = new TurnJournal(Path.Combine(tempDir, "journal.jsonl"));
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer,
            config, session, journal: journal);
        return (session, journal, loop);
    }

    private static FakeRound TextRound() =>
        new([new() { TextDelta = "Done.", IsComplete = false }, new() { IsComplete = true }], null);

    /// <summary>Emits one text chunk, then the mid-stream reset the hardening targets.</summary>
    private static FakeRound ResetRound() =>
        new([new() { TextDelta = "partial", IsComplete = false }],
            new LlmStreamResetException("The response ended prematurely.", partialOutputReceived: true));

    /// <summary>A scripted LLM round: chunks yielded in order, then an optional terminal throw.</summary>
    private sealed record FakeRound(List<StreamChunk> Chunks, Exception? Terminal);

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<FakeRound> _rounds;
        private int _roundIndex;

        public FakeLlmClient(List<FakeRound> rounds) => _rounds = rounds;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var round = _roundIndex < _rounds.Count
                ? _rounds[_roundIndex]
                : new FakeRound([new StreamChunk { TextDelta = "", IsComplete = true }], null);
            _roundIndex++;

            foreach (var chunk in round.Chunks)
            {
                yield return chunk;
                await Task.Yield();
            }

            if (round.Terminal is { } ex) throw ex;
        }

        public void Dispose() { }
    }
}
