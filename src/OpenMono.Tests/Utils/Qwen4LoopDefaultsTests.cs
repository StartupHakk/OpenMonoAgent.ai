using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Utils;

public class Qwen4LoopDefaultsTests
{
    [Theory]
    [InlineData("Qwen4-35B-A3B")]
    [InlineData("qwen-4-35b")]
    [InlineData("Qwen4-35B-A3B-UD-Q4_K_XL.gguf")]
    [InlineData("Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf")]
    public void Qwen4Names_GetProfileDefaults(string model)
    {
        var config = new AppConfig();
        config.Llm.Model = model;

        var sampling = ModelReasoningProfile.EffectiveSampling(
            config.Llm, model, ModelReasoningProfile.Resolve(model), thinking: false, samplingOverride: null);

        sampling.Temperature.Should().Be(0);
        sampling.TopP.Should().Be(1);
        sampling.MaxOutputTokens.Should().Be(8192);
        ModelReasoningProfile.SeedReasoningEffort(config.Llm, model).Should().Be("high");
        ModelReasoningProfile.EffectiveMaxTurns(config.Llm, model, ModelReasoningProfile.DefaultAgentMaxTurns).Should().Be(30);
        ModelReasoningProfile.IsQwen4(model).Should().BeTrue();
    }

    [Theory]
    [InlineData("Qwen3.8-27B")]
    [InlineData("UD-Q4_K_XL")]
    [InlineData("IQ4_XS")]
    [InlineData("")]
    public void OtherModels_KeepClassDefaults(string model)
    {
        var config = new AppConfig();
        config.Llm.Model = model;

        var sampling = ModelReasoningProfile.EffectiveSampling(
            config.Llm, model, ModelReasoningProfile.Resolve(model), thinking: false, samplingOverride: null);

        sampling.Temperature.Should().Be(0.7);
        sampling.TopP.Should().Be(0.8);
        sampling.MaxOutputTokens.Should().Be(16384);
        ModelReasoningProfile.SeedReasoningEffort(config.Llm, model).Should().BeNull();
        ModelReasoningProfile.EffectiveMaxTurns(config.Llm, model, ModelReasoningProfile.DefaultAgentMaxTurns).Should().Be(1000);
        ModelReasoningProfile.RepoTestFileRule(config.Llm, model).Should().BeNull();
    }

    [Fact]
    public void Qwen4_SubAgentCap_StaysTheCallerCap()
    {
        var config = new AppConfig();
        ModelReasoningProfile.EffectiveMaxTurns(config.Llm, "Qwen4-35B-A3B", callerCap: 200).Should().Be(200);
    }

    [Fact]
    public void Qwen4_SessionLevel_BeatsTheProfileEffort()
    {
        var config = new AppConfig();
        var configured = ModelReasoningProfile.SeedReasoningEffort(config.Llm, "Qwen4-35B-A3B");
        var profile = ModelReasoningProfile.Resolve("Qwen4-35B-A3B");
        ModelReasoningProfile.SelectRequestEffort(profile, configured, "low", thinking: true).Effort.Should().Be("low");
        ModelReasoningProfile.SelectRequestEffort(profile, configured, "off", thinking: false).Effort.Should().BeNull();
    }

    [Fact]
    public void UserSettingsAndEnv_BeatTheQwen4Profile()
    {
        var root = Path.Combine(Path.GetTempPath(), "om-qwen4-override-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """
        { "llm": { "model": "Qwen4-35B-A3B-UD-Q4_K_XL.gguf", "temperature": 0.4, "top_p": 0.5, "reasoning_effort": "low", "repo_test_file_rule": false } }
        """);
        var saved = SaveEnv(
            "OPENMONO_DATA_DIR", "OPENMONO_MAX_OUTPUT_TOKENS", "OPENMONO_MAX_TURNS",
            "OPENMONO_TEMPERATURE", "OPENMONO_MODEL_PRESET", "OPENMONO_REASONING_EFFORT");
        try
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", data);
            Environment.SetEnvironmentVariable("OPENMONO_MODEL_PRESET", null);
            Environment.SetEnvironmentVariable("OPENMONO_TEMPERATURE", null);
            Environment.SetEnvironmentVariable("OPENMONO_REASONING_EFFORT", null);
            Environment.SetEnvironmentVariable("OPENMONO_MAX_OUTPUT_TOKENS", "2048");
            Environment.SetEnvironmentVariable("OPENMONO_MAX_TURNS", "12");

            var config = ConfigLoader.Load(root);
            var model = config.Llm.Model;

            model.Should().Be("Qwen4-35B-A3B-UD-Q4_K_XL.gguf");
            var sampling = ModelReasoningProfile.EffectiveSampling(
                config.Llm, model, ModelReasoningProfile.Resolve(model), thinking: true, samplingOverride: null);
            sampling.Temperature.Should().Be(0.4);
            sampling.TopP.Should().Be(0.5);
            sampling.MaxOutputTokens.Should().Be(2048);
            config.Llm.ReasoningEffort.Should().Be("low");
            var seeded = ModelReasoningProfile.SeedReasoningEffort(config.Llm, model);
            seeded.Should().Be("low");
            var seededThinking = ModelReasoningProfile.SessionThinking(ModelReasoningProfile.Resolve(model), seeded);
            ModelReasoningProfile.SelectRequestEffort(
                ModelReasoningProfile.Resolve(model), seeded, seededThinking.Level, seededThinking.Enabled)
                .Effort.Should().Be("low");
            ModelReasoningProfile.EffectiveMaxTurns(config.Llm, model, ModelReasoningProfile.DefaultAgentMaxTurns).Should().Be(12);
            ModelReasoningProfile.RepoTestFileRule(config.Llm, model).Should().BeNull();
        }
        finally
        {
            RestoreEnv(saved);
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Load_Qwen4ModelWithoutSamplerKeys_LeavesRoomForTheProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "om-qwen4-unset-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """
        { "llm": { "model": "Qwen4-35B-A3B" } }
        """);
        var saved = SaveEnv("OPENMONO_DATA_DIR", "OPENMONO_MODEL_PRESET", "OPENMONO_MAX_OUTPUT_TOKENS", "OPENMONO_TEMPERATURE");
        try
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", data);
            Environment.SetEnvironmentVariable("OPENMONO_MODEL_PRESET", null);
            Environment.SetEnvironmentVariable("OPENMONO_MAX_OUTPUT_TOKENS", null);
            Environment.SetEnvironmentVariable("OPENMONO_TEMPERATURE", null);

            var config = ConfigLoader.Load(root);
            config.Llm.TemperatureExplicit.Should().BeFalse();
            config.Llm.TopPExplicit.Should().BeFalse();
            config.Llm.MaxOutputTokensExplicit.Should().BeFalse();
            config.Llm.ReasoningEffort.Should().BeNull();
            config.Llm.MaxTurns.Should().BeNull();

            var sampling = ModelReasoningProfile.EffectiveSampling(
                config.Llm, config.Llm.Model, ModelReasoningProfile.Resolve(config.Llm.Model), thinking: false, samplingOverride: null);
            sampling.Temperature.Should().Be(0);
            sampling.TopP.Should().Be(1);
            sampling.MaxOutputTokens.Should().Be(8192);
        }
        finally
        {
            RestoreEnv(saved);
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task SystemPrompt_Qwen4_AddsTheTestFileRule_UntilDisabled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "om-qwen4-prompt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var on = new AppConfig { WorkingDirectory = dir, DataDirectory = dir, Llm = { Model = "Qwen4-35B-A3B" } };
            var prompt = await SystemPrompt.BuildAsync(on);
            prompt.Should().Contain(ModelReasoningProfile.Qwen4RepoTestFileRule);

            var off = new AppConfig
            {
                WorkingDirectory = dir,
                DataDirectory = dir,
                Llm = { Model = "Qwen4-35B-A3B", RepoTestFileRule = false },
            };
            (await SystemPrompt.BuildAsync(off)).Should().NotContain(ModelReasoningProfile.Qwen4RepoTestFileRule);

            var other = new AppConfig { WorkingDirectory = dir, DataDirectory = dir, Llm = { Model = "Qwen3.8-27B" } };
            (await SystemPrompt.BuildAsync(other)).Should().NotContain(ModelReasoningProfile.Qwen4RepoTestFileRule);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task AgentLoop_Qwen4_SendsProfileDefaults()
    {
        var sent = await CaptureOptions(
            new AppConfig { Llm = { Model = "Qwen4-35B-A3B-UD-Q4_K_XL.gguf" } },
            seedLevel: "high");
        sent.Temperature.Should().Be(0);
        sent.TopP.Should().Be(1);
        sent.MaxTokens.Should().Be(8192);
        sent.ReasoningEffort.Should().Be("high");
    }

    [Fact]
    public async Task AgentLoop_Qwen4_SeededSession_StillSendsHighWithoutAProbe()
    {
        var sent = await CaptureOptions(
            new AppConfig { Llm = { Model = "Qwen4-35B-A3B" } },
            seedLevel: "high");
        sent.ReasoningEffort.Should().Be("high");
        sent.MaxTokens.Should().Be(8192);
    }

    [Fact]
    public async Task AgentLoop_Qwen4_SessionOff_SendsNoEffort()
    {
        var sent = await CaptureOptions(
            new AppConfig { Llm = { Model = "Qwen4-35B-A3B" } },
            seedLevel: "off");
        sent.ReasoningEffort.Should().BeNull();
    }

    [Fact]
    public async Task AgentLoop_OtherModel_KeepsClassDefaults()
    {
        var sent = await CaptureOptions(new AppConfig { Llm = { Model = "Qwen3.8-27B" } });
        sent.Temperature.Should().Be(0.7);
        sent.TopP.Should().Be(0.8);
        sent.MaxTokens.Should().Be(16384);
        sent.ReasoningEffort.Should().BeNull();
    }

    [Fact]
    public async Task AgentLoop_ExplicitSettings_BeatTheQwen4Profile()
    {
        var config = new AppConfig
        {
            Llm =
            {
                Model = "Qwen4-35B-A3B",
                Temperature = 0.2,
                TemperatureExplicit = true,
                TopP = 0.6,
                TopPExplicit = true,
                MaxOutputTokens = 1024,
                MaxOutputTokensExplicit = true,
                ReasoningEffort = "low",
                MaxTurns = 7,
            },
        };

        var sent = await CaptureOptions(config, seedLevel: "low");
        sent.Temperature.Should().Be(0.2);
        sent.TopP.Should().Be(0.6);
        sent.MaxTokens.Should().Be(1024);
        sent.ReasoningEffort.Should().Be("low");
        ModelReasoningProfile.EffectiveMaxTurns(config.Llm, config.Llm.Model, ModelReasoningProfile.DefaultAgentMaxTurns).Should().Be(7);
    }

    private static async Task<LlmOptions> CaptureOptions(AppConfig config, string? seedLevel = null)
    {
        var llm = new CapturingLlm();
        var session = new SessionState();
        if (seedLevel is not null)
        {
            session.Meta.ThinkingLevel = seedLevel;
            session.Meta.ThinkingEnabled = ModelReasoningProfile.IsActiveEffort(seedLevel);
        }
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(
            llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);
        await loop.RunTurnAsync("hi", null, CancellationToken.None);
        return llm.Options!;
    }

    private static Dictionary<string, string?> SaveEnv(params string[] names)
    {
        var saved = new Dictionary<string, string?>();
        foreach (var name in names)
            saved[name] = Environment.GetEnvironmentVariable(name);
        return saved;
    }

    private static void RestoreEnv(Dictionary<string, string?> saved)
    {
        foreach (var (name, value) in saved)
            Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class CapturingLlm : ILlmClient
    {
        public LlmOptions? Options { get; private set; }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Options = options;
            yield return new StreamChunk { TextDelta = "ok", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
