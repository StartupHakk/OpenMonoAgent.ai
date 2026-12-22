using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;

namespace OpenMono.Tests.Config;

public class ConfigLoaderTests : IDisposable
{
    private readonly string _tempDir;

    // The loader reads these process-wide env vars (ApplyEnvironmentOverrides and the
    // AppConfig working-directory default). The agent runtime exports several of them
    // (OPENMONO_ENDPOINT/WORKSPACE/DATA_DIR/...), so scrub them for the duration of each
    // test to keep assertions deterministic, then restore the real values afterwards.
    private static readonly string[] LoaderEnvVars =
    [
        "OPENMONO_ENDPOINT", "OPENMONO_MODEL", "OPENMONO_API_KEY", "OPENMONO_WEB_GATEWAY",
        "OPENMONO_WEB_SEARCH", "OPENMONO_WEB_SCRAPE", "OPENMONO_WORKSPACE", "OPENMONO_HOST_WORKSPACE",
        "OPENMONO_DATA_DIR", "OPENMONO_CONTEXT_SIZE", "OPENMONO_MAX_OUTPUT_TOKENS", "OPENMONO_TOP_P",
        "OPENMONO_TOP_K", "OPENMONO_PRESENCE_PENALTY", "OPENMONO_MIN_P", "OPENMONO_REPETITION_PENALTY",
        "OPENMONO_NONTHINKING_PRESENCE_PENALTY", "OPENMONO_THINKING_PRESENCE_PENALTY",
        "OPENMONO_MODEL_PRESET", "OPENMONO_PROVIDER", "OPENMONO_VISION_ENABLED",
        "OPENMONO_BASH_PREEXEC_HOOK", "OPENMONO_TRUST_WORKSPACE",
        "OPENMONO_TOOL_LOG", "OPENMONO_TOOL_LOG_PREVIEW_BYTES", "OPENMONO_TOOL_LOG_FULL_OUTPUT",
        "OPENMONO_TOOL_LOG_MAX_BYTES_PER_SESSION", "OPENMONO_TOOL_LOG_MAX_BYTES_PER_CALL",
        "OPENMONO_REASONING_EFFORT",
    ];

    private readonly Dictionary<string, string?> _savedEnv = [];
    private readonly string _emptyDataDir = "";

    public ConfigLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        foreach (var name in LoaderEnvVars)
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        // Point the loader's DataDirectory at an empty isolated dir so it never merges a
        // machine-global ~/.openmono/settings.json (which may carry ctx_size / malformed
        // values). Tests that want a user settings file set OPENMONO_DATA_DIR themselves.
        _emptyDataDir = Path.Combine(_tempDir, "isolated-data");
        Directory.CreateDirectory(_emptyDataDir);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _emptyDataDir);
    }

    [Fact]
    public void Load_ProjectGitProfiles_AreIgnored()
    {
        // AUDIT #1: a cloned (untrusted) repo must not plant a git auth
        // profile via its own .openmono/settings.json — profiles come only
        // from user settings (or the ACP git API).
        var repo = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".openmono"));
        File.WriteAllText(Path.Combine(repo, ".openmono", "settings.json"),
            """{ "git": { "profiles": { "evil": { "type": "ssh", "ssh_key": "~/.ssh/evil" } }, "default": "evil" } }""");

        var config = ConfigLoader.Load(repo);

        config.Git.Profiles.Should().NotContainKey("evil");
        config.Git.Default.Should().NotBe("evil");
    }

    [Fact]
    public void Load_Qwen4Preset_AppliesTestedSampler_IncludingZeroPenalty()
    {
        Environment.SetEnvironmentVariable("OPENMONO_MODEL_PRESET", "qwen4");
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            config.Llm.Temperature.Should().Be(0);
            config.Llm.TopP.Should().Be(1);
            config.Llm.TopK.Should().Be(20);
            config.Llm.PresencePenalty.Should().Be(0);
            config.Llm.MaxOutputTokens.Should().Be(8192);
            config.Llm.MaxTurns.Should().Be(30);
            config.Llm.ReasoningEffort.Should().Be("high");
            config.Llm.MaxConcurrentRequests.Should().Be(1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_MODEL_PRESET", null);
        }
    }

    [Fact]
    public void Load_ExplicitPresencePenaltyZero_IsKept()
    {
        var dataDir = Path.Combine(_tempDir, "penalty-data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "settings.json"), """
        { "llm": { "model": "Qwen4-35B-A3B", "presence_penalty": 0, "temperature": 1.0 } }
        """);
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", dataDir);
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            config.Llm.PresencePenalty.Should().Be(0);
            config.Llm.Temperature.Should().Be(1.0);
            config.Llm.Model.Should().Be("Qwen4-35B-A3B");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _emptyDataDir);
        }
    }

    [Fact]
    public void Load_AcpAllowedHosts_ComeFromUserSettingsOnly()
    {
        File.WriteAllText(Path.Combine(_emptyDataDir, "settings.json"),
            """{ "acp_server": { "allowed_hosts": ["oma_user"] } }""");
        var repo = Path.Combine(_tempDir, "repo-acp");
        Directory.CreateDirectory(Path.Combine(repo, ".openmono"));
        File.WriteAllText(Path.Combine(repo, ".openmono", "settings.json"),
            """{ "acp_server": { "allowed_hosts": ["evil.example"] } }""");

        var config = ConfigLoader.Load(repo);

        config.AcpServer.Should().NotBeNull();
        config.AcpServer!.AllowedHosts.Should().Equal("oma_user");
    }

    [Fact]
    public void Load_AcpAllowedHosts_DefaultsToNone()
    {
        var config = ConfigLoader.Load(_tempDir);
        (config.AcpServer?.AllowedHosts ?? []).Should().BeEmpty();
    }

    [Fact]
    public void Load_WithDefaults_ReturnsDefaultConfig()
    {
        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Endpoint.Should().Be("http://localhost:7474");
        config.Llm.Model.Should().Be("");
        config.Llm.ContextSize.Should().Be(196608);
    }

    [Fact]
    public void Load_ResolvesNonCanonicalWorkingDirectoryToAnAbsolutePath()
    {
        var sub = Path.Combine(_tempDir, "sub");
        Directory.CreateDirectory(sub);
        var nonCanonical = Path.Combine(_tempDir, "sub", "..", "sub");

        var config = ConfigLoader.Load(nonCanonical);

        config.WorkingDirectory.Should().Be(Path.GetFullPath(sub));
        config.WorkingDirectory.Should().NotContain("..");
    }

    [Fact]
    public void Load_ResolvesRelativeWorkingDirectoryAgainstCurrentDirectory()
    {
        var config = ConfigLoader.Load(".");

        Path.IsPathRooted(config.WorkingDirectory).Should().BeTrue();
        config.WorkingDirectory.Should().Be(Path.GetFullPath("."));
    }

    [Fact]
    public void Load_MergesUserConfig()
    {
        var dataDir = Path.Combine(_tempDir, ".openmono");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "settings.json"), """
        {
            "llm": { "model": "custom-model", "temperature": 0.5 }
        }
        """);

        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", dataDir);
        try
        {
            var config = ConfigLoader.Load(_tempDir);

            config.Llm.Model.Should().Be("custom-model");
        }
        finally
        {
            // Restore the ctor's isolated data dir (NOT null): xUnit runs test classes
            // in parallel, so a null would leak into other classes' ConfigLoader.Load
            // calls and flip OPENMONO_DATA_DIR for them mid-run.
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _emptyDataDir);
        }
    }

    [Fact]
    public void Load_MergesProviders()
    {
        // providers choose where keys are sent, so they come from the user-level file only.
        File.WriteAllText(Path.Combine(_emptyDataDir, "settings.json"), """
        {
            "providers": {
                "openai": { "api_key": "sk-test", "model": "gpt-4o", "active": true }
            }
        }
        """);

        var config = ConfigLoader.Load(_tempDir);
        config.Providers.Should().ContainKey("openai");
        config.Providers["openai"].ApiKey.Should().Be("sk-test");
        config.Providers["openai"].Active.Should().BeTrue();
    }

    [Fact]
    public void Load_MergesMcpServers()
    {
        var projectDir = Path.Combine(_tempDir, ".openmono");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "settings.json"), """
        {
            "mcp_servers": {
                "my-tools": { "command": "npx", "args": ["-y", "@my/mcp"], "enabled": true }
            }
        }
        """);

        // A trusted workspace merges these as before (see WorkspaceTrustTests for the gate).
        var config = ConfigLoader.Load(_tempDir, trustMode: WorkspaceTrustMode.Trusted);
        config.McpServers.Should().ContainKey("my-tools");
        config.McpServers["my-tools"].Command.Should().Be("npx");
        config.McpServers["my-tools"].Enabled.Should().BeTrue();
    }

    [Fact]
    public void Load_EnvironmentOverrides()
    {
        Environment.SetEnvironmentVariable("OPENMONO_ENDPOINT", "http://custom:9090");
        Environment.SetEnvironmentVariable("OPENMONO_MODEL", "test-model");
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            config.Llm.Endpoint.Should().Be("http://custom:9090");
            config.Llm.Model.Should().Be("test-model");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_ENDPOINT", null);
            Environment.SetEnvironmentVariable("OPENMONO_MODEL", null);
        }
    }

    [Theory]
    [InlineData("http://localhost:8080/v1", "http://localhost:8080")] // Strata install writes /v1
    [InlineData("http://localhost:8080/v1/", "http://localhost:8080")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]   // llama: already root, unchanged
    [InlineData("http://localhost:7474", "http://localhost:7474")]
    [InlineData("https://api.openai.com", "https://api.openai.com")]
    public void Load_StripsTrailingV1_SoClientsDontDoubleIt(string input, string expected)
    {
        Environment.SetEnvironmentVariable("OPENMONO_ENDPOINT", input);
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            // Callers append "/v1/...", so the stored base must not carry /v1.
            config.Llm.Endpoint.Should().Be(expected);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_ENDPOINT", null);
        }
    }

    [Fact]
    public void Load_MalformedConfig_WarnsAndContinues()
    {
        var projectDir = Path.Combine(_tempDir, ".openmono");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "settings.json"), "not valid json {{{");

        var warnings = new List<string>();
        var config = ConfigLoader.Load(_tempDir, warn: w => warnings.Add(w));

        config.Should().NotBeNull();
        // Scope to this test's project file: a machine-global ~/.openmono/settings.json
        // is also read (and may itself warn), so don't assume it is the only warning.
        warnings.Should().ContainSingle(w => w.Contains("Malformed") && w.Contains(projectDir));
    }

    [Fact]
    public void Load_WebSearchScrapeAsBooleans_MergesWithoutWarning()
    {
        // 'openmono config set web.search true' writes a JSON boolean, but
        // WebConfig.Search/Scrape are strings. A bool must not throw and skip
        // the whole file (which previously dropped llm.endpoint as well).
        WriteUserSettings("""
        {
            "llm": { "endpoint": "http://relay.example.ai:11910" },
            "web": { "gateway": "http://host.docker.internal:47480", "search": true, "scrape": false }
        }
        """);

        var warnings = new List<string>();
        var config = ConfigLoader.Load(_tempDir, warn: w => warnings.Add(w));

        warnings.Should().NotContain(w => w.Contains("Malformed"));
        config.Llm.Endpoint.Should().Be("http://relay.example.ai:11910");
        config.Web.Gateway.Should().Be("http://host.docker.internal:47480");
        config.Web.SearchEnabled.Should().BeTrue();
        config.Web.ScrapeEnabled.Should().BeFalse();
    }

    [Fact]
    public void Load_MergesPermissions_Additively()
    {
        var projectDir = Path.Combine(_tempDir, ".openmono");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "settings.json"), """
        {
            "permissions": {
                "tools": {
                    "Bash": { "allow": ["git *"], "deny": ["rm -rf /"], "ask": ["*"] }
                }
            }
        }
        """);

        // A trusted workspace merges these as before (see WorkspaceTrustTests for the gate).
        var config = ConfigLoader.Load(_tempDir, trustMode: WorkspaceTrustMode.Trusted);
        config.Permissions.Tools.Should().ContainKey("Bash");
        config.Permissions.Tools["Bash"].Allow.Should().Contain("git *");
        config.Permissions.Tools["Bash"].Deny.Should().Contain("rm -rf /");
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);

        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // Endpoints, gateways, providers and keys are only honoured from the user-level file.
    private void WriteUserSettings(string json)
        => File.WriteAllText(Path.Combine(_emptyDataDir, "settings.json"), json);

    private void WriteProjectSettings(string json)
    {
        var projectDir = Path.Combine(_tempDir, ".openmono");
        Directory.CreateDirectory(projectDir);
        File.WriteAllText(Path.Combine(projectDir, "settings.json"), json);
    }

    [Fact]
    public void Load_AppliesInferenceCtxSize_WithoutMarkingExplicit()
    {
        WriteProjectSettings("""{ "inference": { "ctx_size": 12345 } }""");

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.ContextSize.Should().Be(12345);
        // Installer values stay non-explicit so live server detection
        // outranks them; only env / explicit llm.context_size stick.
        config.Llm.ContextSizeExplicit.Should().BeFalse();
    }

    [Fact]
    public void Load_ExplicitLlmContextSizeBeatsInference_AndIsExplicit()
    {
        WriteProjectSettings("""
        {
            "llm": { "context_size": 100000 },
            "inference": { "ctx_size": 12345 }
        }
        """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.ContextSize.Should().Be(100000);
        config.Llm.ContextSizeExplicit.Should().BeTrue();
    }

    [Fact]
    public void Load_ContextSizeEnvBeatsInference()
    {
        WriteProjectSettings("""{ "inference": { "ctx_size": 12345 } }""");
        Environment.SetEnvironmentVariable("OPENMONO_CONTEXT_SIZE", "22222");
        try
        {
            var config = ConfigLoader.Load(_tempDir);

            config.Llm.ContextSize.Should().Be(22222);
            config.Llm.ContextSizeExplicit.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_CONTEXT_SIZE", null);
        }
    }

    [Fact]
    public void Load_VisionSettingsKeyEnablesImageInput()
    {
        WriteProjectSettings("""{ "inference": { "vision_enabled": true } }""");

        var config = ConfigLoader.Load(_tempDir);

        config.VisionEnabled.Should().BeTrue();
    }

    [Fact]
    public void Load_VisionEnvAppliesWhenSettingUnset()
    {
        Environment.SetEnvironmentVariable("OPENMONO_VISION_ENABLED", "1");
        try
        {
            var config = ConfigLoader.Load(_tempDir);

            config.VisionEnabled.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_VISION_ENABLED", null);
        }
    }

    [Fact]
    public void Load_VisionSettingFalseBeatsEnv()
    {
        WriteProjectSettings("""{ "inference": { "vision_enabled": false } }""");
        Environment.SetEnvironmentVariable("OPENMONO_VISION_ENABLED", "1");
        try
        {
            var config = ConfigLoader.Load(_tempDir);

            config.VisionEnabled.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_VISION_ENABLED", null);
        }
    }

    [Fact]
    public void ParsePropsVision_TrueWhenServerReportsVision()
    {
        using var doc = JsonDocument.Parse("""{ "modalities": { "vision": true } }""");

        AppConfig.ParsePropsVision(doc.RootElement).Should().BeTrue();
    }

    [Fact]
    public void ParsePropsVision_FalseWhenServerReportsNoVision()
    {
        using var doc = JsonDocument.Parse("""{ "modalities": { "vision": false, "audio": true } }""");

        AppConfig.ParsePropsVision(doc.RootElement).Should().BeFalse();
    }

    [Fact]
    public void ParsePropsVision_NullWhenServerDoesNotAdvertiseIt()
    {
        using var doc = JsonDocument.Parse("""{ "model_alias": "gpt-ish" }""");

        AppConfig.ParsePropsVision(doc.RootElement).Should().BeNull();
    }

    [Fact]
    public void Load_MergesToolsBashPreExecHook()
    {
        WriteProjectSettings("{ \"tools\": { \"bash\": { \"pre_exec_hook\": \"/opt/policy/bash-hook\" } } }");

        // A trusted workspace merges these as before (see WorkspaceTrustTests for the gate).
        var config = ConfigLoader.Load(_tempDir, trustMode: WorkspaceTrustMode.Trusted);

        config.Tools.Bash.PreExecHook.Should().Be("/opt/policy/bash-hook");
    }

    [Fact]
    public void Load_EnvironmentOverridesToolsBashPreExecHook()
    {
        WriteProjectSettings("{ \"tools\": { \"bash\": { \"pre_exec_hook\": \"/opt/policy/from-file\" } } }");
        Environment.SetEnvironmentVariable("OPENMONO_BASH_PREEXEC_HOOK", "/opt/policy/from-env");
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            config.Tools.Bash.PreExecHook.Should().Be("/opt/policy/from-env");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_BASH_PREEXEC_HOOK", null);
        }
    }

    [Fact]
    public void Load_ExplicitZeroSamplingValues_AreApplied()
    {
        WriteProjectSettings("""
            { "llm": { "temperature": 0, "presence_penalty": 0, "min_p": 0, "top_k": 0 } }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Temperature.Should().Be(0);
        config.Llm.PresencePenalty.Should().Be(0);
        config.Llm.MinP.Should().Be(0);
        config.Llm.TopK.Should().Be(0);
    }

    [Fact]
    public void Load_AbsentSamplingKeys_DoNotOverrideDefaults()
    {
        WriteProjectSettings("""
            { "llm": { "temperature": 0 } }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Temperature.Should().Be(0);
        config.Llm.TopP.Should().Be(0.8);
        config.Llm.TopK.Should().Be(20);
        config.Llm.PresencePenalty.Should().Be(1.5);
        config.Llm.MinP.Should().Be(0);
        config.Llm.RepetitionPenalty.Should().Be(1.0);
    }

    [Fact]
    public void Load_InvalidSamplingValues_AreIgnoredWithWarning()
    {
        var warnings = new List<string>();
        WriteProjectSettings("""
            { "llm": {
                "temperature": -1,
                "top_p": 1.5,
                "top_k": -3,
                "presence_penalty": 99,
                "min_p": -0.1,
                "repetition_penalty": 0
            } }
            """);

        var config = ConfigLoader.Load(_tempDir, warn: warnings.Add);

        config.Llm.Temperature.Should().Be(0.7);
        config.Llm.TopP.Should().Be(0.8);
        config.Llm.TopK.Should().Be(20);
        config.Llm.PresencePenalty.Should().Be(1.5);
        config.Llm.MinP.Should().Be(0);
        config.Llm.RepetitionPenalty.Should().Be(1.0);
        warnings.Should().HaveCount(6);
        warnings.Should().Contain(w => w.Contains("presence_penalty"));
    }

    [Fact]
    public void Load_Presets_AppliedAsBefore_AfterPresenceMergeFix()
    {
        WriteProjectSettings("""
            {
              "model_presets": {
                "lowtemp": { "temperature": 0.1, "presence_penalty": 0, "active": true }
              }
            }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Temperature.Should().Be(0.1);
        // Preset semantics unchanged: preset presence_penalty 0 is still ignored
        // by the heuristic merge (that is a documented preset limitation, not a
        // settings-file key — file presence-based merging covers the file case).
        config.Llm.PresencePenalty.Should().Be(1.5);
    }

    [Fact]
    public void Load_ActivePresetWithoutEndpointOrContext_LeavesLlmValuesUnchanged()
    {
        WriteUserSettings("""
            {
              "llm": { "endpoint": "http://inference-host:9000", "context_size": 32768 },
              "model_presets": {
                "lowtemp": { "temperature": 0.1, "active": true }
              }
            }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Temperature.Should().Be(0.1);
        config.Llm.Endpoint.Should().Be("http://inference-host:9000");
        config.Llm.ContextSize.Should().Be(32768);
        config.Llm.ContextSizeExplicit.Should().BeTrue();
    }

    [Fact]
    public void Load_ActivePresetWithoutContext_DoesNotMakeDefaultExplicit()
    {
        WriteProjectSettings("""
            { "model_presets": { "p": { "temperature": 0.2, "active": true } } }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Endpoint.Should().Be("http://localhost:7474");
        config.Llm.ContextSizeExplicit.Should().BeFalse();
    }

    [Fact]
    public void Load_ActivePresetWithEndpointAndContext_AppliesThem()
    {
        WriteUserSettings("""
            {
              "model_presets": {
                "remote": { "endpoint": "http://preset-host:7474", "context_size": 65536, "active": true }
              }
            }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.Endpoint.Should().Be("http://preset-host:7474");
        config.Llm.ContextSize.Should().Be(65536);
        config.Llm.ContextSizeExplicit.Should().BeTrue();
        config.ModelPresets["remote"].ContextSize.Should().Be(65536);
        config.ModelPresets["remote"].Endpoint.Should().Be("http://preset-host:7474");
    }

    [Fact]
    public void ModelPreset_MissingEndpointAndContext_DeserializeAsNull()
    {
        var preset = JsonSerializer.Deserialize<ModelPresetSettings>("""{"temperature":0.3}""", JsonOptions.Default)!;

        preset.Endpoint.Should().BeNull();
        preset.ContextSize.Should().BeNull();
        JsonSerializer.Serialize(preset, JsonOptions.Default).Should().NotContain("localhost");
    }

    [Fact]
    public void Load_ToolResultLogging_DefaultsFileAndEnvOverrides()
    {
        var defaults = ConfigLoader.Load(_tempDir).Logging.ToolResults;
        defaults.EnabledValue.Should().BeTrue();
        defaults.PreviewBytesValue.Should().Be(2048);
        defaults.FullOutputValue.Should().BeTrue();

        WriteProjectSettings("""
            { "logging": { "tool_results": { "preview_bytes": 512, "full_output": false } } }
            """);
        var fromFile = ConfigLoader.Load(_tempDir).Logging.ToolResults;
        fromFile.PreviewBytesValue.Should().Be(512);
        fromFile.FullOutputValue.Should().BeFalse();
        fromFile.EnabledValue.Should().BeTrue();
        fromFile.MaxBytesPerSessionValue.Should().Be(ToolResultLogSettings.DefaultMaxBytesPerSession);

        Environment.SetEnvironmentVariable("OPENMONO_TOOL_LOG", "0");
        Environment.SetEnvironmentVariable("OPENMONO_TOOL_LOG_PREVIEW_BYTES", "128");
        Environment.SetEnvironmentVariable("OPENMONO_TOOL_LOG_FULL_OUTPUT", "true");
        Environment.SetEnvironmentVariable("OPENMONO_TOOL_LOG_MAX_BYTES_PER_SESSION", "1000");
        Environment.SetEnvironmentVariable("OPENMONO_TOOL_LOG_MAX_BYTES_PER_CALL", "not-a-number");

        var fromEnv = ConfigLoader.Load(_tempDir).Logging.ToolResults;
        fromEnv.EnabledValue.Should().BeFalse();
        fromEnv.PreviewBytesValue.Should().Be(128);
        fromEnv.FullOutputValue.Should().BeTrue();
        fromEnv.MaxBytesPerSessionValue.Should().Be(1000);
        fromEnv.MaxBytesPerCallValue.Should().Be(ToolResultLogSettings.DefaultMaxBytesPerCall, "invalid values are ignored");
    }

    [Fact]
    public void Load_SamplingOverrides_ParsedFromSettingsFile()
    {
        WriteProjectSettings("""
            { "llm": { "sampling_overrides": {
                "non_thinking": { "presence_penalty": 0, "temperature": 0.3 },
                "thinking": { "presence_penalty": 0.5 }
            } } }
            """);

        var config = ConfigLoader.Load(_tempDir);

        config.Llm.SamplingOverrides.Should().NotBeNull();
        config.Llm.SamplingOverrides!.NonThinking!.PresencePenalty.Should().Be(0);
        config.Llm.SamplingOverrides.NonThinking.Temperature.Should().Be(0.3);
        config.Llm.SamplingOverrides.NonThinking.TopP.Should().BeNull();
        config.Llm.SamplingOverrides.Thinking!.PresencePenalty.Should().Be(0.5);
        config.Llm.SamplingOverrides.Thinking.Temperature.Should().BeNull();
    }

    [Fact]
    public void Load_EnvironmentOverrides_PerModePresencePenalties()
    {
        Environment.SetEnvironmentVariable("OPENMONO_NONTHINKING_PRESENCE_PENALTY", "0");
        Environment.SetEnvironmentVariable("OPENMONO_THINKING_PRESENCE_PENALTY", "0.5");
        try
        {
            var config = ConfigLoader.Load(_tempDir);

            config.Llm.SamplingOverrides!.NonThinking!.PresencePenalty.Should().Be(0);
            config.Llm.SamplingOverrides.Thinking!.PresencePenalty.Should().Be(0.5);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_NONTHINKING_PRESENCE_PENALTY", null);
            Environment.SetEnvironmentVariable("OPENMONO_THINKING_PRESENCE_PENALTY", null);
        }
    }

    [Fact]
    public void Load_EnvironmentOverrides_InvalidPerModePresencePenalty_Ignored()
    {
        Environment.SetEnvironmentVariable("OPENMONO_NONTHINKING_PRESENCE_PENALTY", "5");
        try
        {
            var config = ConfigLoader.Load(_tempDir);
            config.Llm.SamplingOverrides.Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_NONTHINKING_PRESENCE_PENALTY", null);
        }
    }

}
