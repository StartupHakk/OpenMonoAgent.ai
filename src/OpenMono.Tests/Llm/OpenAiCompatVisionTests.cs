using System.Net;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

[Collection("ModelVision")]
public class OpenAiCompatVisionTests : IDisposable
{
    private const string Ep = "http://vision-stub:7474";
    private const string Sse =
        "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    private const string NoMmprojBody =
        "{\"error\":{\"code\":500,\"message\":\"image input is not supported - hint: if this is unexpected, you may need to provide the mmproj\",\"type\":\"server_error\"}}";

    public OpenAiCompatVisionTests() => ModelVision.Reset();
    public void Dispose() => ModelVision.Reset();

    private static List<Message> ImageMessages() =>
    [
        new() { Role = MessageRole.User, Content = "[1 image(s)] what is this", ContentParts = [new TextPart("what is this"), new ImagePart("data:image/png;base64,AAAA")] },
    ];

    private static async Task Drain(OpenAiCompatClient c, List<Message> msgs, LlmOptions? o = null)
    {
        await foreach (var _ in c.StreamChatAsync(msgs, null, o ?? new LlmOptions(), CancellationToken.None)) { }
    }

    [Fact]
    public async Task Http500_image_not_supported_strips_images_and_retries_exactly_once()
    {
        var handler = new RecordingHandler(req => req.Contains("image_url")
            ? (HttpStatusCode.InternalServerError, NoMmprojBody) : (HttpStatusCode.OK, Sse));
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = Ep, Model = "m" }, handler);
        var msgs = ImageMessages();
        var dropped = new List<(int, bool)>();

        await Drain(client, msgs, new LlmOptions { OnImagesDropped = (n, learned) => { dropped.Add((n, learned)); return Task.CompletedTask; } });

        handler.Bodies.Should().HaveCount(2);
        handler.Bodies[0].Should().Contain("image_url");
        handler.Bodies[1].Should().NotContain("image_url").And.Contain("was not sent");
        dropped.Should().Equal([(1, true)]);
        ModelVision.Get(Ep, "m").Should().Be(VisionState.No);
        msgs[0].ContentParts!.OfType<ImagePart>().Should().HaveCount(1, "history is not modified");
    }

    [Fact]
    public async Task Known_no_vision_never_sends_image_url()
    {
        ModelVision.Record(Ep, "m", false);
        var handler = new RecordingHandler(_ => (HttpStatusCode.OK, Sse));
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = Ep, Model = "m" }, handler);
        var dropped = new List<(int, bool)>();

        await Drain(client, ImageMessages(), new LlmOptions { OnImagesDropped = (n, l) => { dropped.Add((n, l)); return Task.CompletedTask; } });

        handler.Bodies.Should().ContainSingle();
        handler.Bodies[0].Should().NotContain("image_url").And.Contain("was not sent");
        dropped.Should().Equal([(1, false)]);
    }

    [Fact]
    public async Task Vision_yes_sends_image_url_unchanged()
    {
        ModelVision.Record(Ep, "m", true);
        var handler = new RecordingHandler(_ => (HttpStatusCode.OK, Sse));
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = Ep, Model = "m" }, handler);

        await Drain(client, ImageMessages());

        handler.Bodies.Should().ContainSingle();
        handler.Bodies[0].Should().Contain("image_url").And.NotContain("can't see images");
    }

    [Fact]
    public async Task Unknown_vision_sends_images_like_before()
    {
        var handler = new RecordingHandler(_ => (HttpStatusCode.OK, Sse));
        using var client = new OpenAiCompatClient(new LlmConfig { Endpoint = Ep, Model = "m" }, handler);

        await Drain(client, ImageMessages());

        handler.Bodies.Should().ContainSingle();
        handler.Bodies[0].Should().Contain("image_url");
    }

    [Fact]
    public void FromProps_parses_modalities_vision_true_false_and_absent()
    {
        static ServerReasoningInfo Parse(string json) { using var d = System.Text.Json.JsonDocument.Parse(json); return ServerReasoningInfo.FromProps(d.RootElement); }
        Parse("{\"modalities\":{\"vision\":true,\"audio\":false}}").Vision.Should().BeTrue();
        Parse("{\"modalities\":{\"vision\":false,\"video\":false,\"audio\":false}}").Vision.Should().BeFalse();
        Parse("{\"model_alias\":\"x\"}").Vision.Should().BeNull("an absent field is unknown, never false");
    }

    [Fact]
    public void Cache_set_feeds_ModelVision_and_survives_reload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "oma-vision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var cache = new ReasoningCapabilityCache(dir);
            cache.Set(Ep, "m", new ServerReasoningInfo { Vision = false });
            ModelVision.Get(Ep, "m").Should().Be(VisionState.No);

            ModelVision.Reset();
            var reloaded = new ReasoningCapabilityCache(dir);
            reloaded.GetVision(Ep, "m").Should().Be(VisionState.No);
            reloaded.GetVision(Ep, "other").Should().Be(VisionState.No, "single-model endpoint falls back to the endpoint answer");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Unreported_vision_stays_unknown_and_is_not_treated_as_no()
    {
        ModelVision.Record(Ep, "m", true);
        ModelVision.Record(Ep, "m", null);
        ModelVision.Get(Ep, "m").Should().Be(VisionState.Unknown);
    }

    private sealed class RecordingHandler(Func<string, (HttpStatusCode, string)> reply) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Bodies.Add(body);
            var (status, text) = reply(body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(text, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json"),
            };
        }
    }
}
