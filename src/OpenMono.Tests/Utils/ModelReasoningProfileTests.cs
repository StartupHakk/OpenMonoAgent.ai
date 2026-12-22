using FluentAssertions;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class ModelReasoningProfileTests
{
    private static ServerReasoningInfo CapsInfo(
        string[] levels,
        string[]? rejected = null,
        string? chatTemplate = null)
    {
        var rejectedJson = rejected is null
            ? ""
            : ",\n    \"reasoning_effort_rejected\": " + System.Text.Json.JsonSerializer.Serialize(rejected);
        var props = $$"""
        {
          "chat_template": {{System.Text.Json.JsonSerializer.Serialize(chatTemplate ?? "")}},
          "chat_template_caps": {
            "supports_reasoning_effort": true,
            "reasoning_effort_levels": {{System.Text.Json.JsonSerializer.Serialize(levels)}}{{rejectedJson}}
          }
        }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(props);
        return ServerReasoningInfo.FromProps(doc.RootElement);
    }

    [Fact]
    public void Qwen4_SendsReasoningEffort_UntilTheServerRejectsIt()
    {
        ModelReasoningProfile.OmitsReasoningEffort("Qwen4-35B-A3B").Should().BeFalse();
        ModelReasoningProfile.OmitsReasoningEffort("Qwen3.8-Flash-Next").Should().BeFalse();
        ModelReasoningProfile.OmitReasoningEffort("Qwen4-35B-A3B", rejectedByServer: false).Should().BeFalse();
        ModelReasoningProfile.OmitReasoningEffort("Qwen4-35B-A3B", rejectedByServer: true).Should().BeTrue();
    }

    [Fact]
    public void Glimmer_SendsReasoningEffort()
    {
        ModelReasoningProfile.OmitsReasoningEffort("Muse Glimmer 1.5 30B").Should().BeFalse();
        ModelReasoningProfile.OmitsReasoningEffort("muse-glimmer-1.5-ud-q4kxl").Should().BeFalse();
    }

    [Fact]
    public void OmitReasoningEffort_UnknownModelKeepsTheFallback()
    {
        ModelReasoningProfile.OmitReasoningEffort("Qwen3.8-Flash-Next", rejectedByServer: false).Should().BeFalse();
        ModelReasoningProfile.OmitReasoningEffort("Qwen3.8-Flash-Next", rejectedByServer: true).Should().BeTrue();
        ModelReasoningProfile.OmitReasoningEffort("some-other-model", rejectedByServer: false).Should().BeFalse();
    }

    [Fact]
    public void FromProps_WithChatTemplateCaps_ReadsLevelsAndRejected()
    {
        var info = CapsInfo(["low", "high", "xhigh"], ["minimal", "medium", "max"]);

        info.EffortSource.Should().Be("server_caps");
        info.EffortLevels.Should().Equal("low", "high", "xhigh");
        info.EffortRejected.Should().Equal("minimal", "medium", "max");
        info.SupportsReasoningEffort.Should().BeTrue();
        info.ProbeVersion.Should().Be(ServerReasoningInfo.CurrentProbeVersion);
        info.ProbeVersion.Should().Be(3);
    }

    [Fact]
    public void FromProps_WithoutCaps_FallsBackToTemplateRegex()
    {
        var template = "reasoning_effort not in ('xhigh', 'high', 'low', 'off')";
        var props = $$"""
        { "chat_template": {{System.Text.Json.JsonSerializer.Serialize(template)}} }
        """;
        using var doc = System.Text.Json.JsonDocument.Parse(props);
        var info = ServerReasoningInfo.FromProps(doc.RootElement);

        info.EffortSource.Should().Be("template");
        info.EffortLevels.Should().Equal("xhigh", "high", "low", "off");
    }

    [Fact]
    public void Resolve_Qwen38WithCaps_UsesServerLevels()
    {
        var info = CapsInfo(["low", "high", "xhigh"]);

        var profile = ModelReasoningProfile.Resolve("Qwen3.8-27B-UD-Q4_K_M", info);

        profile.Kind.Should().Be(ReasoningKind.EffortLevels);
        profile.Probed.Should().BeTrue();
        profile.Levels.Should().Equal("off", "low", "high", "xhigh");
        profile.ThinkingTemperature.Should().Be(1.0);
    }

    [Fact]
    public void Resolve_NullServerInfo_IsNone()
    {
        var profile = ModelReasoningProfile.Resolve("Qwen3.8-27B-UD-Q4_K_M", serverInfo: null);

        profile.Kind.Should().Be(ReasoningKind.None);
        profile.Probed.Should().BeFalse();
        profile.Levels.Should().BeEmpty();
    }

    [Fact]
    public void Resolve_ThinkingTemplateWithoutLevels_IsBinaryToggle()
    {
        var info = new ServerReasoningInfo { HasThinkingTemplate = true, ProbeVersion = 2 };

        var profile = ModelReasoningProfile.Resolve("some-model", info);

        profile.Kind.Should().Be(ReasoningKind.BinaryToggle);
        profile.Probed.Should().BeTrue();
        profile.Levels.Should().Equal("off", "on");
        profile.DefaultLevel.Should().Be("off");
    }

    [Fact]
    public void FromAdvertisedLevels_TemplateSource_OrdersByRankAndKeepsOff()
    {
        var info = new ServerReasoningInfo
        {
            EffortLevels = ["xhigh", "high", "low", "off"],
            EffortSource = "template",
            ProbeVersion = 2,
        };

        var profile = ModelReasoningProfile.Resolve("Qwen4-27B", info);

        profile.Levels.Should().Equal("off", "low", "high", "xhigh");
        profile.DefaultLevel.Should().Be("high");
        profile.Probed.Should().BeTrue();
    }

    [Fact]
    public void FromAdvertisedLevels_InklingTemplate_DropsHigh()
    {
        var info = new ServerReasoningInfo
        {
            EffortLevels = ["low", "high", "xhigh"],
            EffortSource = "template",
            ProbeVersion = 2,
        };

        var profile = ModelReasoningProfile.Resolve("inkling-2-mini-sq-10", info);

        profile.Kind.Should().Be(ReasoningKind.EffortLevels);
        profile.Levels.Should().Equal("low", "xhigh");
        profile.Levels.Should().NotContain("high");
    }

    [Fact]
    public void FromAdvertisedLevels_InklingWithServerCaps_KeepsHigh()
    {
        var info = CapsInfo(["low", "high", "xhigh"]);

        var profile = ModelReasoningProfile.Resolve("inkling-2-mini-sq-10", info);

        profile.Levels.Should().Equal("off", "low", "high", "xhigh");
    }

    [Fact]
    public void FromAdvertisedLevels_InklingOnlyHighTemplate_FallsBackToBinaryToggle()
    {
        var info = new ServerReasoningInfo
        {
            EffortLevels = ["high"],
            EffortSource = "template",
            ProbeVersion = 2,
        };

        var profile = ModelReasoningProfile.Resolve("inkling-2-mini-sq-10", info);

        profile.Kind.Should().Be(ReasoningKind.BinaryToggle);
        profile.Probed.Should().BeTrue();
        profile.Levels.Should().Equal("off", "on");
    }

    [Fact]
    public void ThinkingLevels_Resolve_UsesExactAliasesAndPrefixes()
    {
        var levels = new[] { "off", "low", "high", "xhigh" };

        ThinkingLevels.Resolve("high", levels).Should().Be(Array.IndexOf(levels, "high"));
        ThinkingLevels.Resolve("medium", levels).Should().Be(-1);
        ThinkingLevels.Resolve("x", levels).Should().Be(Array.IndexOf(levels, "xhigh"));
        ThinkingLevels.Resolve("h", levels).Should().Be(Array.IndexOf(levels, "high"));
    }

    [Fact]
    public void NearestLevel_MapsToOfferedLevels()
    {
        var levels = new[] { "off", "low", "high", "xhigh" };

        ModelReasoningProfile.NearestLevel("medium", levels, "low").Should().Be("low");
        ModelReasoningProfile.NearestLevel("max", levels, "low").Should().Be("xhigh");
        ModelReasoningProfile.NearestLevel("minimal", levels, "low").Should().Be("low");
        ModelReasoningProfile.NearestLevel("none", levels, "low").Should().Be("off");
        ModelReasoningProfile.NearestLevel("high", levels, "low").Should().Be("high");
    }

    [Fact]
    public void SelectRequestEffort_ProfileOverload_VerifiesAgainstProbedLevels()
    {
        var profile = ModelReasoningProfile.Resolve("Qwen3.8-27B", CapsInfo(["low", "high", "xhigh"]));

        ModelReasoningProfile.SelectRequestEffort(profile, configured: null, level: "medium", thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("low", true));
        ModelReasoningProfile.SelectRequestEffort(profile, configured: null, level: "medium", thinking: false)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, true));

        var unprobed = ModelReasoningProfile.Resolve("Qwen3.8-27B", serverInfo: null);
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: null, level: "medium", thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, false));
    }

    private static ModelReasoningProfile ProbedEffortProfile() =>
        ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", CapsInfo(["low", "medium", "high", "xhigh"]));

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    public void SelectRequestEffort_ConfiguredDefault_ThinkOff_SendsNoEffort(string configured)
    {
        // /think off: the session flag is false, so the configured default must not re-enable thinking.
        ModelReasoningProfile.SelectRequestEffort(ProbedEffortProfile(), configured, level: "off", thinking: false)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, true));
        ModelReasoningProfile.SelectRequestEffort(ProbedEffortProfile(), configured, level: configured, thinking: false)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, true));

        var unprobed = ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured, level: "off", thinking: false)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, false));
    }

    [Theory]
    [InlineData("high", "high")]
    [InlineData("low", "low")]
    [InlineData("xhigh", "xhigh")]
    public void SelectRequestEffort_ConfiguredDefault_SessionLevelWins(string level, string expected)
    {
        ModelReasoningProfile.SelectRequestEffort(ProbedEffortProfile(), configured: "medium", level, thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(expected, true));

        // Unprobed: the configured default is already sent unverified, so the session level replaces it.
        var unprobed = ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: "medium", level, thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(expected, false));
    }

    [Fact]
    public void SelectRequestEffort_ConfiguredDefault_ProbedSessionLevelMappedToNearest()
    {
        var profile = ModelReasoningProfile.Resolve("Qwen3.8-27B", CapsInfo(["low", "high", "xhigh"]));
        ModelReasoningProfile.SelectRequestEffort(profile, configured: "high", level: "medium", thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("low", true));
    }

    [Fact]
    public void SelectRequestEffort_FreshSessionSeededFromConfigured_UsesConfigured()
    {
        var profile = ProbedEffortProfile();
        var seeded = ModelReasoningProfile.SessionThinking(profile, "medium");
        seeded.Enabled.Should().BeTrue();
        seeded.Level.Should().Be("medium");
        ModelReasoningProfile.SelectRequestEffort(profile, configured: "medium", seeded.Level, seeded.Enabled)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("medium", true));

        var unprobed = ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        var seededUnprobed = ModelReasoningProfile.SessionThinking(unprobed, "medium");
        seededUnprobed.Enabled.Should().BeTrue();
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: "medium", seededUnprobed.Level, seededUnprobed.Enabled)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("medium", false));
    }

    [Fact]
    public void SelectRequestEffort_ConfiguredDefault_FallsBackWhenSessionHasNoLevel()
    {
        ModelReasoningProfile.SelectRequestEffort(ProbedEffortProfile(), configured: "medium", level: null, thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("medium", true));
    }

    [Fact]
    public void SelectRequestEffort_Unprobed_WithoutConfigured_NeverSendsSessionLevel()
    {
        var unprobed = ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: null, level: "high", thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, false));
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: null, level: "off", thinking: false)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort(null, false));
    }

    [Fact]
    public void SelectRequestEffort_Unprobed_BinaryOnKeepsConfiguredEffort()
    {
        var unprobed = ModelReasoningProfile.Resolve("Muse Glimmer 1.5 30B", serverInfo: null);
        ModelReasoningProfile.SelectRequestEffort(unprobed, configured: "low", level: "on", thinking: true)
            .Should().BeEquivalentTo(new ModelReasoningProfile.RequestEffort("low", false));
    }

    [Fact]
    public void SessionThinking_UsesConfiguredEffort()
    {
        var profile = ModelReasoningProfile.Resolve("Qwen3.8-27B", CapsInfo(["low", "high", "xhigh"]));
        var seeded = ModelReasoningProfile.SessionThinking(profile, "low");

        seeded.Enabled.Should().BeTrue();
        seeded.Level.Should().Be("low");
    }

    [Fact]
    public void Load_ReadsReasoningEffort_AndEnvOverridesIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "om-effort-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(dir, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """
        { "llm": { "model": "inkling-2-mini-sq-10", "reasoning_effort": "low" } }
        """);
        var previousData = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        var previousEffort = Environment.GetEnvironmentVariable("OPENMONO_REASONING_EFFORT");
        try
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", data);
            Environment.SetEnvironmentVariable("OPENMONO_REASONING_EFFORT", null);
            var fromFile = ConfigLoader.Load(dir);
            fromFile.Llm.Model.Should().Be("inkling-2-mini-sq-10");
            fromFile.Llm.ReasoningEffort.Should().Be("low");

            Environment.SetEnvironmentVariable("OPENMONO_REASONING_EFFORT", "medium");
            var fromEnv = ConfigLoader.Load(dir);
            fromEnv.Llm.ReasoningEffort.Should().Be("medium");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", previousData);
            Environment.SetEnvironmentVariable("OPENMONO_REASONING_EFFORT", previousEffort);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Theory]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "low")]
    [InlineData("Muse Glimmer 1.5 30B", "low")]
    [InlineData("Qwen3.8-Flash-Next", "none")]
    [InlineData("inkling-2-mini", "none")]
    [InlineData(null, "none")]
    public void OffEffort_GlimmerUsesFloorLow_OthersUseNone(string? model, string expected)
    {
        ModelReasoningProfile.OffEffort(model).Should().Be(expected);
    }

    [Theory]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "none", "low")]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "off", "low")]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "low", "low")]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "medium", "medium")]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "high", "high")]
    [InlineData("muse-glimmer-1.5-ud-q4kxl", "xhigh", "xhigh")]
    [InlineData("Qwen3.8-Flash-Next", "none", "none")]
    [InlineData("Qwen3.8-Flash-Next", "xhigh", "xhigh")]
    public void NormalizeEfforts_GlimmerNeverGetsOffValue_LevelsUnchanged(string model, string effort, string expected)
    {
        ModelReasoningProfile.NormalizeTemplateEffort(model, effort).Should().Be(expected);
        ModelReasoningProfile.MapOffEffort(model, effort).Should().Be(expected);
        if (effort != "xhigh")
            ModelReasoningProfile.NormalizeTopLevelEffort(model, effort).Should().Be(expected);
    }
}