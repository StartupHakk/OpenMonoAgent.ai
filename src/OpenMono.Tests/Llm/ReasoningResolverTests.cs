using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Utils;

namespace OpenMono.Tests.Llm;

public class ReasoningResolverTests
{
    private static AppConfig BuildConfig()
    {
        var config = new AppConfig
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "openmono-resolver-tests-" + Guid.NewGuid().ToString("N")),
            Llm = { Endpoint = "http://llama:7474", Model = "Qwen4-35B" },
        };
        Directory.CreateDirectory(config.DataDirectory);
        return config;
    }

    private static ServerReasoningInfo FromPropsJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return ServerReasoningInfo.FromProps(doc.RootElement);
    }

    private static ServerReasoningInfo CapsInfo()
        => FromPropsJson("""
        {
          "chat_template": "some template with enable_thinking",
          "chat_template_caps": {
            "supports_reasoning_effort": true,
            "reasoning_effort_levels": ["low", "high", "xhigh"]
          }
        }
        """);

    [Fact]
    public void Info_ReturnsCacheEntryForEndpointAndModel()
    {
        var config = BuildConfig();
        var info = CapsInfo();
        config.Capabilities.Set("http://llama:7474", "Qwen4-35B", info);

        ReasoningResolver.Info(config, "http://llama:7474", "Qwen4-35B").Should().BeSameAs(info);
    }

    [Fact]
    public void Info_FallsBackToServerReasoningOnlyForDefaultEndpoint()
    {
        var config = BuildConfig();
        var info = CapsInfo();
        config.Llm.ServerReasoning = info;

        // Trailing slash and different casing on the default endpoint still match.
        ReasoningResolver.Info(config, "http://llama:7474/", "other-model").Should().BeSameAs(info);
        ReasoningResolver.Info(config, "HTTP://LLAMA:7474", "other-model").Should().BeSameAs(info);
    }

    [Fact]
    public void Info_ReturnsNullForOtherEndpointWithoutCacheEntry()
    {
        var config = BuildConfig();
        config.Llm.ServerReasoning = CapsInfo();

        ReasoningResolver.Info(config, "http://other:1234", "Qwen4-35B").Should().BeNull();
    }

    [Fact]
    public void Profile_WithCapsEntry_HasOffLowHighXhighAndIsProbed()
    {
        var config = BuildConfig();
        config.Capabilities.Set("http://llama:7474", "Qwen4-35B", CapsInfo());

        var profile = ReasoningResolver.Profile(config, "http://llama:7474", "Qwen4-35B");

        profile.Probed.Should().BeTrue();
        profile.Levels.Should().Equal("off", "low", "high", "xhigh");
    }
}