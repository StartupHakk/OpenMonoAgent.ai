using System.Net;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Llm;

/// <summary>
/// HTTP error classification: overflow bodies become ContextOverflowException (no HTTP retry),
/// other 4xx are not retried, 429 is retried, and the 400 vision path still runs first.
/// Bodies are the shapes stock llama.cpp, OpenAI-compatible servers and proxies return.
/// </summary>
public class OpenAiCompatClientTests
{
    private const string LlamaCppOverflow =
        """{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error","n_prompt_tokens":40211,"n_ctx":32768}}""";

    private const string OpenAiOverflow =
        """{"error":{"message":"This model's maximum context length is 32768 tokens. However, your messages resulted in 40211 tokens.","type":"invalid_request_error","param":"messages","code":"context_length_exceeded"}}""";

    private const string PlainValidation =
        """{"error":{"code":400,"message":"'temperature' must be between 0 and 2","type":"invalid_request_error"}}""";

    private const string VisionUnsupported =
        """{"error":{"code":400,"message":"image input is not supported - hint: if this is unexpected, you may need to provide the mmproj","type":"invalid_request_error"}}""";

    private const string OkStream =
        "data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    [Theory]
    [InlineData(400, LlamaCppOverflow)]
    [InlineData(400, OpenAiOverflow)]
    [InlineData(413, "Request Entity Too Large")]
    [InlineData(500, """{"error":{"message":"prompt is too long (40211 tokens, max 32768)"}}""")]
    public async Task OverflowResponses_ThrowContextOverflow_WithoutHttpRetry(int status, string body)
    {
        var handler = new QueueHandler((status, body));
        using var client = NewClient(handler);

        var act = () => Drain(client);

        await act.Should().ThrowAsync<ContextOverflowException>();
        handler.Requests.Should().Be(1, "an overflow is resolved by compaction, never by resending");
    }

    [Fact]
    public async Task PlainBadRequest_IsNotRetried_AndIsNotOverflow()
    {
        var handler = new QueueHandler((400, PlainValidation), (200, OkStream));
        using var client = NewClient(handler);

        var act = () => Drain(client);

        var ex = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        ex.Should().NotBeOfType<ContextOverflowException>();
        ex.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        ex.Message.Should().Contain("temperature");
        handler.Requests.Should().Be(1);
    }

    [Fact]
    public async Task TooManyRequests_IsRetried()
    {
        var handler = new QueueHandler((429, """{"error":{"message":"busy"}}"""), (200, OkStream));
        using var client = NewClient(handler);

        var chunks = await Drain(client);

        chunks.Should().Contain(c => c.TextDelta == "hello");
        handler.Requests.Should().Be(2);
    }

    [Fact]
    public async Task VisionBadRequest_StillStripsImages_AndRetries()
    {
        var handler = new QueueHandler((400, VisionUnsupported), (200, OkStream));
        using var client = NewClient(handler);
        var messages = new List<Message>
        {
            new()
            {
                Role = MessageRole.User, Content = "what is this",
                ContentParts = [new TextPart("what is this"), new ImagePart("data:image/png;base64,AAAA")],
            },
        };

        var chunks = await Drain(client, messages);

        chunks.Should().Contain(c => c.TextDelta == "hello");
        handler.Requests.Should().Be(2);
        handler.Bodies[1].Should().NotContain("image_url");
    }

    [Fact]
    public void IsOverflowResponse_RecognizesStructuredTypes_NotVisionOrValidation()
    {
        ContextOverflowException.IsOverflowResponse(LlamaCppOverflow, 400).Should().BeTrue();
        ContextOverflowException.IsOverflowResponse(OpenAiOverflow, 400).Should().BeTrue();
        ContextOverflowException.IsOverflowResponse("""{"error":{"type":"exceed_context_size_error"}}""", 400).Should().BeTrue();
        ContextOverflowException.IsOverflowResponse(PlainValidation, 400).Should().BeFalse();
        ContextOverflowException.IsOverflowResponse(VisionUnsupported, 400).Should().BeFalse();
    }

    [Fact]
    public async Task ConversationLoop_400Overflow_CompactsOnceAndRetries_NoHttpRetries()
    {
        // 1) main request -> 400 overflow, 2) compaction summary, 3) retried main request.
        var handler = new QueueHandler(
            (400, LlamaCppOverflow),
            (200, "data: {\"choices\":[{\"delta\":{\"content\":\"<summary>older turns</summary>\"}}]}\n\ndata: [DONE]\n\n"),
            (200, OkStream));
        using var client = NewClient(handler);

        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        for (var i = 0; i < 8; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"old question {i}" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"old answer {i}" });
        }
        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(client, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("new question", null, CancellationToken.None);

        handler.Requests.Should().Be(3);
        session.Messages.Should().Contain(m => m.Content != null && m.Content.StartsWith("[Conversation summary"));
        session.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content == "hello");
    }

    private static OpenAiCompatClient NewClient(HttpMessageHandler handler)
        => new(new LlmConfig { Endpoint = "http://llm.test", Model = "m" }, new HttpClient(handler));

    private static async Task<List<StreamChunk>> Drain(OpenAiCompatClient client, List<Message>? messages = null)
    {
        messages ??= [new Message { Role = MessageRole.User, Content = "hi" }];
        var chunks = new List<StreamChunk>();
        await foreach (var c in client.StreamChatAsync(messages, null, new LlmOptions { Model = "m", MaxTokens = 64 }, CancellationToken.None))
            chunks.Add(c);
        return chunks;
    }

    /// <summary>Answers requests in order from a queue of (status, body); records request bodies.</summary>
    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly (int Status, string Body)[] responses;
        private int _next;
        public int Requests => _next;
        public List<string> Bodies { get; } = [];

        public QueueHandler(params (int Status, string Body)[] responses) => this.responses = responses;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var i = Interlocked.Increment(ref _next) - 1;
            var (status, body) = i < responses.Length ? responses[i] : (500, "exhausted");
            var mediaType = status == 200 ? "text/event-stream" : "application/json";
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType),
            };
        }
    }
}
