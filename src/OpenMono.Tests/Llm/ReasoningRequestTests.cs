using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;

namespace OpenMono.Tests.Llm;

public class ReasoningRequestTests
{
    private const string Rejected400Body =
        "{\"error\":{\"code\":400,\"message\":\"reasoning_effort \\\"medium\\\" is not supported by the chat template, supported levels: low, high, xhigh\",\"type\":\"invalid_request_error\"}}";

    private const string SseOkBody =
        "data: {\"choices\":[{\"delta\":{\"content\":\"hi\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    private static IReadOnlyList<Message> Messages()
        => new List<Message> { new() { Role = MessageRole.User, Content = "hello" } };

    private static string BuildJson(LlmOptions options, bool omitReasoningEffort = false)
    {
        var body = OpenAiCompatClient.BuildRequestBody(Messages(), null, options, "Qwen3.8-Flash-Next", omitReasoningEffort);
        return JsonSerializer.Serialize(body);
    }

    [Fact]
    public void BuildRequestBody_ThinkingOnNoEffort_NoReasoningEffortSent()
    {
        var json = BuildJson(new LlmOptions { EnableThinking = true });

        json.Should().NotContain("reasoning_effort");
        json.Should().NotContain("medium");
        using var doc = JsonDocument.Parse(json);
        var kwargs = doc.RootElement.GetProperty("chat_template_kwargs");
        kwargs.GetProperty("enable_thinking").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void BuildRequestBody_ThinkingOff_TopLevelEffortNone()
    {
        var json = BuildJson(new LlmOptions { EnableThinking = false });

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("reasoning_effort").GetString().Should().Be("none");
    }

    [Fact]
    public void BuildRequestBody_VerifiedXhigh_SentVerbatim()
    {
        var json = BuildJson(new LlmOptions
        {
            Model = "Qwen3.8-Flash-Next",
            EnableThinking = true,
            ReasoningEffort = "xhigh",
            ReasoningEffortVerified = true,
        });

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("reasoning_effort").GetString().Should().Be("xhigh");
        doc.RootElement.GetProperty("chat_template_kwargs")
            .GetProperty("reasoning_effort").GetString().Should().Be("xhigh");
    }

    [Fact]
    public void BuildRequestBody_UnverifiedXhigh_NormalisedToHigh()
    {
        var json = BuildJson(new LlmOptions
        {
            Model = "Qwen3.8-Flash-Next",
            EnableThinking = true,
            ReasoningEffort = "xhigh",
            ReasoningEffortVerified = false,
        });

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("reasoning_effort").GetString().Should().Be("high");
    }

    [Fact]
    public void BuildRequestBody_OmitReasoningEffort_DropsEffortKeepsThinking()
    {
        var json = BuildJson(
            new LlmOptions { EnableThinking = true, ReasoningEffort = "medium" },
            omitReasoningEffort: true);

        json.Should().NotContain("reasoning_effort");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("chat_template_kwargs")
            .GetProperty("enable_thinking").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task StreamChatAsync_RetriesWithoutEffortAfterRejection()
    {
        var handler = new SequenceHandler(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(Rejected400Body, Encoding.UTF8, "application/json"),
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SseOkBody, Encoding.UTF8, "text/event-stream"),
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SseOkBody, Encoding.UTF8, "text/event-stream"),
            });

        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = "http://stub", Model = "test" }, handler);
        var options = new LlmOptions
        {
            EnableThinking = true,
            ReasoningEffort = "medium",
            ReasoningEffortVerified = true,
        };

        await foreach (var _ in client.StreamChatAsync(Messages(), null, options, CancellationToken.None))
        {
        }

        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].Should().Contain("reasoning_effort");
        handler.Requests[1].Should().NotContain("reasoning_effort");
        handler.Requests[1].Should().Contain("enable_thinking");

        // Third call: the rejected value is remembered, so no effort is sent at all.
        await foreach (var _ in client.StreamChatAsync(Messages(), null, options, CancellationToken.None))
        {
        }

        handler.Requests.Should().HaveCount(3);
        handler.Requests[2].Should().NotContain("reasoning_effort");
    }

    [Fact]
    public void IsReasoningEffortRejected_DetectsEffortRejections()
    {
        OpenAiCompatClient.IsReasoningEffortRejected(Rejected400Body).Should().BeTrue();
        OpenAiCompatClient
            .IsReasoningEffortRejected(
                "Unexpected reasoning effort medium. Supported efforts are xhigh, high, low and off.")
            .Should().BeTrue();
    }

    [Fact]
    public void IsReasoningEffortRejected_IgnoresUnrelatedErrors()
    {
        const string overflow =
            "{\"error\":{\"code\":400,\"message\":\"request (65586 tokens) exceeds the available context size (65536 tokens), try increasing it\",\"type\":\"exceed_context_size_error\"}}";

        OpenAiCompatClient.IsReasoningEffortRejected(overflow).Should().BeFalse();
        OpenAiCompatClient.IsReasoningEffortRejected("{\"error\":{\"message\":\"invalid tool schema\"}}")
            .Should().BeFalse();
    }

    private sealed class SequenceHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public List<string> Requests { get; } = new();

        public SequenceHandler(params HttpResponseMessage[] responses)
            => _responses = new Queue<HttpResponseMessage>(responses);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return _responses.Dequeue();
        }
    }
}