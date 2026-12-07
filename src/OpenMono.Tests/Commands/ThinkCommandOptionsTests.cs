using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Tests.Commands;

public class ThinkCommandOptionsTests
{
    private static AppConfig BuildConfig()
    {
        var config = new AppConfig
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "openmono-think-tests-" + Guid.NewGuid().ToString("N")),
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

    [Fact]
    public void GetArgumentOptions_WithCapsLevels_OffLowHighXhigh()
    {
        var config = BuildConfig();
        var info = FromPropsJson("""
        {
          "chat_template": "some template with enable_thinking",
          "chat_template_caps": {
            "supports_reasoning_effort": true,
            "reasoning_effort_levels": ["low", "high", "xhigh"]
          }
        }
        """);
        config.Capabilities.Set("http://llama:7474", "Qwen4-35B", info);

        var values = new ThinkCommand().GetArgumentOptions("", config).Select(o => o.Value);

        values.Should().Equal("off", "low", "high", "xhigh");
    }

    [Fact]
    public void GetArgumentOptions_WithNoCapabilityAndNoServerReasoning_Empty()
    {
        var config = BuildConfig();

        var values = new ThinkCommand().GetArgumentOptions("", config).Select(o => o.Value);

        values.Should().BeEmpty();
    }

    [Fact]
    public void GetArgumentOptions_ThinkingTemplateWithoutEffortLevels_OffOn()
    {
        var config = BuildConfig();
        config.Llm.ServerReasoning = FromPropsJson("""
        { "chat_template": "some template with enable_thinking" }
        """);

        var values = new ThinkCommand().GetArgumentOptions("", config).Select(o => o.Value);

        values.Should().Equal("off", "on");
    }
}