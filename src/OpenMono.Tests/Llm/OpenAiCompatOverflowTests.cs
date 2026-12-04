using System.Net;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Llm;

public class OpenAiCompatOverflowTests
{
    private const string LlamaOverflowBody =
        "{\"error\":{\"code\":400,\"message\":\"request (65586 tokens) exceeds the available context size (65536 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":65586,\"n_ctx\":65536}}";

    [Fact]
    public void IsOverflow_DetectsLlamaContextOverflowBody()
    {
        ContextOverflowException.IsOverflow(LlamaOverflowBody, 400).Should().BeTrue();
    }

    [Fact]
    public void IsOverflow_DetectsExceedContextSizeErrorType()
    {
        ContextOverflowException.IsOverflow("{\"error\":{\"type\":\"exceed_context_size_error\"}}", 400)
            .Should().BeTrue();
    }

    [Fact]
    public void IsOverflow_DoesNotMatchUnrelatedBadRequest()
    {
        ContextOverflowException.IsOverflow("{\"error\":{\"message\":\"invalid tool schema\"}}", 400)
            .Should().BeFalse();
    }

    [Fact]
    public async Task StreamChatAsync_ThrowsContextOverflowOnLlama400()
    {
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = "http://stub", Model = "test" },
            new StatusHandler(HttpStatusCode.BadRequest, LlamaOverflowBody));

        var messages = new List<Message> { new() { Role = MessageRole.User, Content = "hello" } };

        var act = async () =>
        {
            await foreach (var _ in client.StreamChatAsync(messages, null, new LlmOptions(), CancellationToken.None))
            {
            }
        };

        await act.Should().ThrowAsync<ContextOverflowException>();
    }

    [Fact]
    public async Task StreamChatAsync_DoesNotThrowContextOverflowOnUnrelated400()
    {
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = "http://stub", Model = "test" },
            new StatusHandler(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"invalid tool schema\"}}"));

        var messages = new List<Message> { new() { Role = MessageRole.User, Content = "hello" } };

        var act = async () =>
        {
            await foreach (var _ in client.StreamChatAsync(messages, null, new LlmOptions(), CancellationToken.None))
            {
            }
        };

        await act.Should().NotThrowAsync<ContextOverflowException>();
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StatusHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            });
    }
}