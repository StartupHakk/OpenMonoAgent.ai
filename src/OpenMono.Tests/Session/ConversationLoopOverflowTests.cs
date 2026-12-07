using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

public class ConversationLoopOverflowTests
{
    [Theory]
    [InlineData(65514, 21, 65536, true)]
    [InlineData(40000, 4096, 65536, false)]
    [InlineData(0, 10, 65536, false)]
    [InlineData(100, 10, 0, false)]
    public void IsContextExhausted_ClassifiesByOccupancy(int prompt, int completion, int contextSize, bool expected)
    {
        ConversationLoop.IsContextExhausted(prompt, completion, contextSize).Should().Be(expected);
    }

    [Fact]
    public async Task RunTurn_TruncatedWithFullContext_CompactsAndRetries_InsteadOfTruncationWarning()
    {
        var llm = new FakeLlmClient([
            // First call: output truncated with usage filling the context window.
            [
                new StreamChunk { TextDelta = "partial", IsComplete = false },
                new StreamChunk
                {
                    IsComplete = true,
                    OutputTruncated = true,
                    Usage = new UsageInfo { PromptTokens = 65520, CompletionTokens = 16 },
                },
            ],
            // Compaction summary call.
            [
                new StreamChunk { TextDelta = "summary of old turns", IsComplete = true },
            ],
            // Retry after compaction: a complete answer.
            [
                new StreamChunk { TextDelta = "Done!", IsComplete = false },
                new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 100, CompletionTokens = 5 } },
            ],
        ]);

        var session = new SessionState();
        session.EffectiveContext = new EffectiveContext(65536, ContextSizeSource.Server, "http://test", null, null, null, DateTime.UtcNow);
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        // Enough history that compaction has something to summarise.
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"user {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"assistant {i}" });
        }

        var renderer = new TerminalRenderer();
        var config = new AppConfig { Llm = { ContextSize = 65536 } };
        var compactor = new Compactor(llm, contextSize: 65536);
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session, compactor: compactor);

        await loop.RunTurnAsync("Hi there", null, CancellationToken.None);

        // The turn recovered via compaction and re-ran the request: the second
        // call completed, so its answer is what ends up in history.
        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.Assistant && m.Content == "Done!");
        session.Messages.Should().NotContain(m =>
            m.Role == MessageRole.Assistant && m.Content == "partial",
            "the truncated assistant message must not be stored");
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _roundIndex;

        public FakeLlmClient(params List<StreamChunk>[] rounds)
        {
            _rounds = [.. rounds];
        }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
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
}