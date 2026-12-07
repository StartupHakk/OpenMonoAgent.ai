using System.Net;
using System.Text;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

public class ContextSizeDetectorTests
{
    // A fake handler that answers by request path. Unknown/failed paths can be scripted
    // per-status, and "timeout" is simulated by throwing (the detector must swallow it).
    private sealed class PathHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _responders;

        public PathHandler(Dictionary<string, Func<HttpResponseMessage>> responders) => _responders = responders;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(Responder(request.RequestUri!.AbsolutePath).Invoke());

        private Func<HttpResponseMessage> Responder(string path)
            => _responders.TryGetValue(path, out var responder)
                ? responder
                : () => new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static Func<HttpResponseMessage> Json(string body)
        => () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static Func<HttpResponseMessage> Status(HttpStatusCode code)
        => () => new HttpResponseMessage(code);

    private static Func<HttpResponseMessage> Timeout()
        => () => throw new TaskCanceledException("timeout");

    private static ContextSizeDetector Detector(Dictionary<string, Func<HttpResponseMessage>> responders)
        => new(new HttpClient(new PathHandler(responders)), "http://test-host:7474");

    [Fact]
    public async Task StockLlamaCpp_ReportsPerSlotCtxAndKind()
    {
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"build_info":"b6311-ab12cd34","default_generation_settings":{"n_ctx":32768},"total_slots":4}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(32768);
        result.Source.Should().Be("props.default_generation_settings.n_ctx");
        result.BackendKind.Should().Be(ContextProbeRules.KindLlamaCpp);
        result.BuildInfo.Should().Be("b6311-ab12cd34");
    }

    [Fact]
    public async Task ForkBuildInfo_IsClassifiedAsFork()
    {
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"build_info":"prism-1.4.2 (upstream b5900)","default_generation_settings":{"n_ctx":65536},"total_slots":1}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(65536);
        result.BackendKind.Should().Be(ContextProbeRules.KindLlamaCppFork);
    }

    [Fact]
    public async Task Strata_HealthMaxContextOnly()
    {
        var detector = Detector(new()
        {
            ["/health"] = Json("""{"status":"ok","max_context":131072}"""),
            ["/v1/models"] = Json("""{"data":[{"id":"m","meta":{"n_ctx_train":262144}}]}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(131072);
        result.Source.Should().Be("health.max_context");
        result.BackendKind.Should().Be(ContextProbeRules.KindStrata);
    }

    [Fact]
    public async Task Strata_PropsTopLevelCtx_WithoutBuildInfo()
    {
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"n_ctx":131072,"total_slots":4}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(131072);
        result.BackendKind.Should().Be(ContextProbeRules.KindStrata);
    }

    [Fact]
    public async Task SlotWindows_FallBackToSingleDetectedValue()
    {
        var detector = Detector(new()
        {
            ["/health"] = Json("""{"max_context":65536}"""),
        });

        var windows = await detector.DetectSlotWindowsAsync();

        windows.Should().ContainSingle().Which.Should().Be(((string?)null, 65536));
    }

    [Fact]
    public async Task SlotWindows_PerSlotModelsFromSlots()
    {
        var detector = Detector(new()
        {
            ["/slots"] = Json("""[{"n_ctx":16384,"model":"/models/a.gguf"},{"n_ctx":512},{"n_ctx":16384}]"""),
        });

        var windows = await detector.DetectSlotWindowsAsync();

        windows.Should().Equal(("/models/a.gguf", 16384), ((string?)null, 16384));
    }

    [Theory]
    [InlineData("b6311-ab12cd34", 6311)]
    [InlineData("B100-abcdef", 100)]
    [InlineData("prism-1.4.2", null)]
    [InlineData("b6311-ab12cd34-fork", null)]
    [InlineData(null, null)]
    public void UpstreamBuildNumber_ParsesOnlyUpstreamShape(string? buildInfo, int? expected)
        => ContextProbeRules.UpstreamBuildNumber(buildInfo).Should().Be(expected);

    [Fact]
    public async Task LlamaCpp_PropUsesPerSlotValue_NotMultipliedBySlots()
    {
        // /props reports the PER-SLOT context and 2 slots; the answer must be the per-slot
        // value (86016), never ctx-size * slots (172032).
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"model_alias":"m","default_generation_settings":{"n_ctx":86016},"total_slots":2}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(86016);
        result.Source.Should().Be("props.default_generation_settings.n_ctx");
        result.TotalSlots.Should().Be(2);
    }

    [Fact]
    public async Task LlamaCppFallsBackToSlots_UsesMinimum()
    {
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"model_alias":"m"}"""),
            ["/slots"] = Json("""[{"id":0,"n_ctx":65536},{"id":1,"n_ctx":65536}]"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(65536);
        result.Source.Should().Be("slots.n_ctx");
    }

    [Fact]
    public async Task Slots_TakesMinimumAcrossSlots()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.NotFound),
            ["/slots"] = Json("""[{"id":0,"n_ctx":131072},{"id":1,"n_ctx":65536}]"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(65536);
    }

    [Fact]
    public async Task StrataStyle_PropsTopLevelNctxIsFullEngineContext()
    {
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"model_alias":"m","n_ctx":262144,"total_slots":1}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(262144);
        result.Source.Should().Be("props.n_ctx");
    }

    [Fact]
    public async Task ModelsOnlyServer_UsesMaxModelLen()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.NotFound),
            ["/slots"] = Status(HttpStatusCode.NotFound),
            ["/v1/models"] = Json("""{"data":[{"id":"m","max_model_len":32768}]}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(32768);
        result.Source.Should().Be("models.max_model_len");
    }

    [Fact]
    public async Task ModelsOnlyServer_ContextLengthBeatsMaxModelLen()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.NotFound),
            ["/v1/models"] = Json("""{"data":[{"id":"m","context_length":40960,"max_model_len":32768}]}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(40960);
        result.Source.Should().Be("models.context_length");
    }

    [Fact]
    public async Task ModelsOnlyServer_NctxTrainIsLastResort()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.NotFound),
            ["/v1/models"] = Json("""{"data":[{"id":"m","meta":{"n_ctx_train":131072}}]}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(131072);
        result.Source.Should().Be("models.meta.n_ctx_train");
    }

    [Fact]
    public async Task Models_ExplicitNctxPreferredOverTrain()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.NotFound),
            ["/v1/models"] = Json("""{"data":[{"id":"m","meta":{"n_ctx":65536,"n_ctx_train":131072}}]}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().Be(65536);
        result.Source.Should().Be("models.meta.n_ctx");
    }

    [Fact]
    public async Task AllEndpointsUnauthorized_ReturnsNull()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.Unauthorized),
            ["/slots"] = Status(HttpStatusCode.Unauthorized),
            ["/v1/models"] = Status(HttpStatusCode.Unauthorized),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().BeNull();
    }

    [Fact]
    public async Task AllEndpointsServerError_ReturnsNull()
    {
        var detector = Detector(new()
        {
            ["/props"] = Status(HttpStatusCode.InternalServerError),
            ["/slots"] = Status(HttpStatusCode.InternalServerError),
            ["/v1/models"] = Status(HttpStatusCode.InternalServerError),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().BeNull();
    }

    [Fact]
    public async Task AllEndpointsTimeout_ReturnsNull()
    {
        var detector = Detector(new()
        {
            ["/props"] = Timeout(),
            ["/slots"] = Timeout(),
            ["/v1/models"] = Timeout(),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().BeNull();
    }

    [Fact]
    public async Task ImplausibleValue_IsIgnored()
    {
        // A server reporting fewer than the minimum plausible context is not trusted.
        var detector = Detector(new()
        {
            ["/props"] = Json("""{"default_generation_settings":{"n_ctx":512}}"""),
        });

        var result = await detector.DetectAsync();

        result.ContextSize.Should().BeNull();
    }
}

public class ContextSizeResolverTests
{
    [Fact]
    public void ServerValueBelowExplicitCap_IsServer()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: 86016, contextSizeExplicit: true, configuredCtx: 196608);

        size.Should().Be(86016);
        source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public void ExplicitCap_BelowServer_CapsIt()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: 131072, contextSizeExplicit: true, configuredCtx: 32768);

        size.Should().Be(32768);
        source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public void ExplicitCap_AboveServer_ServerWins()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: 131072, contextSizeExplicit: true, configuredCtx: 262144);

        size.Should().Be(131072);
        source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public void NonExplicitConfig_NeverCaps()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: 262144, contextSizeExplicit: false, configuredCtx: 196608);

        size.Should().Be(262144);
        source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public void NoServer_ExplicitConfigured_UsesConfigured()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: null, contextSizeExplicit: true, configuredCtx: 32000);

        size.Should().Be(32000);
        source.Should().Be(ContextSizeSource.Configured);
    }

    [Fact]
    public void NoServer_NotConfigured_IsUnknownAndNeverDefault()
    {
        var (size, source) = ContextSizeResolver.Resolve(serverCtx: null, contextSizeExplicit: false, configuredCtx: 196608);

        source.Should().Be(ContextSizeSource.Unknown);
        size.Should().NotBe(196608);
        size.Should().Be(0);
    }

    private static LlmConfig Config(int configured = 196_608, bool explicitSize = false) => new()
    {
        ContextSize = configured,
        ContextSizeExplicit = explicitSize,
        ContextSizeSource = ContextSizeSource.Unresolved,
    };

    [Fact]
    public void ApplyDetection_NoServerValue_NotConfigured_IsUnknownWithWarning()
    {
        // The /props probe path throwing surfaces here as a null detection ("no server value").
        var llm = Config();
        var warnings = new List<string>();

        ContextSizeResolver.ApplyDetection(null, llm, warnings.Add);

        llm.ContextSizeSource.Should().Be(ContextSizeSource.Unknown);
        llm.ContextSize.Should().NotBe(196_608);
        warnings.Should().ContainSingle(w => w.Contains("llm.context_size") && w.Contains("OPENMONO_CONTEXT_SIZE"));
    }

    [Fact]
    public void ApplyDetection_NoServerValue_ExplicitConfig_UsesConfiguredWithWarning()
    {
        var llm = Config(configured: 32_000, explicitSize: true);
        var warnings = new List<string>();

        ContextSizeResolver.ApplyDetection(null, llm, warnings.Add);

        llm.ContextSizeSource.Should().Be(ContextSizeSource.Configured);
        llm.ContextSize.Should().Be(32_000);
        warnings.Should().ContainSingle(w => w.Contains("32000"));
    }

    [Fact]
    public void ApplyDetection_ServerValue_WinsAndNoWarning()
    {
        var llm = Config(configured: 32_000, explicitSize: false);
        var warnings = new List<string>();

        ContextSizeResolver.ApplyDetection(
            new ContextSizeDetection(86_016, "props.default_generation_settings.n_ctx", 2), llm, warnings.Add);

        llm.ContextSizeSource.Should().Be(ContextSizeSource.Server);
        llm.ContextSize.Should().Be(86_016);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void ApplyDetection_ExplicitCap_BelowServer_AppliesWithoutWarning()
    {
        var llm = Config(configured: 32_000, explicitSize: true);
        var warnings = new List<string>();

        ContextSizeResolver.ApplyDetection(
            new ContextSizeDetection(86_016, "props.default_generation_settings.n_ctx", 2), llm, warnings.Add);

        llm.ContextSizeSource.Should().Be(ContextSizeSource.Configured);
        llm.ContextSize.Should().Be(32_000);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public void Guidance_MentionsBothConfigMechanisms()
    {
        ContextSizeResolver.UnknownContextGuidance.Should().Contain("llm.context_size");
        ContextSizeResolver.UnknownContextGuidance.Should().Contain("OPENMONO_CONTEXT_SIZE");
    }
}

public class ContextSizeLiveUpdateTests
{
    [Fact]
    public void Compactor_HonoursChangedValueViaFunc()
    {
        var size = 1000;
        var compactor = new Compactor(new UnusedLlm(), () => size);
        var session = SessionWithHistory(turns: 8);

        // 8 short turns: below 80% of a large window, above 80% of a small one.
        size = 1_000_000;
        compactor.NeedsCompaction(session.Messages).Should().BeFalse();

        size = 100;
        compactor.NeedsCompaction(session.Messages).Should().BeTrue();
    }

    [Fact]
    public void Checkpointer_HonoursChangedValueViaFunc()
    {
        var size = 1000;
        var checkpointer = new Checkpointer(new UnusedLlm(), () => size);
        var session = SessionWithHistory(turns: 8);

        size = 1_000_000;
        checkpointer.NeedsCheckpoint(session).Should().BeFalse();

        size = 100;
        checkpointer.NeedsCheckpoint(session).Should().BeTrue();
    }

    private static SessionState SessionWithHistory(int turns)
    {
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        for (var i = 0; i < turns; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"u{i} word word word" });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"a{i} word word word" });
        }
        return session;
    }

    private sealed class UnusedLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, System.Text.Json.JsonElement? toolDefs, LlmOptions options,
            CancellationToken ct)
            => throw new InvalidOperationException("LLM must not be called by threshold checks");

        public void Dispose() { }
    }
}
