using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Tests.Config;

/// <summary>
/// <c>openmono config context</c> and the validated <c>config set context.*_pct</c>:
/// what is accepted, what is written, which layer wins, and what the report shows.
/// The report is exercised through an injected environment so no test touches the
/// process environment variables the threshold tests share.
/// </summary>
public sealed class ContextThresholdsConfigTests : IDisposable
{
    private readonly string _dataDir;
    private readonly string _projectDir;
    private readonly string? _savedDataDir;

    public ContextThresholdsConfigTests()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openmono-ctx-thr-{Guid.NewGuid():N}");
        _dataDir = Path.Combine(root, "data");
        _projectDir = Path.Combine(root, "project");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(Path.Combine(_projectDir, ".openmono"));
        _savedDataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _dataDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _savedDataDir);
        try { Directory.Delete(Path.GetDirectoryName(_dataDir)!, recursive: true); } catch { }
    }

    private string SettingsPath => Path.Combine(_dataDir, "settings.json");
    private JsonNode Settings() => JsonNode.Parse(File.ReadAllText(SettingsPath))!;
    // Thresholds are written to preferences.json (settings.json is read-only in containers).
    private string PrefsPath => Path.Combine(_dataDir, "preferences.json");
    private JsonNode Prefs() => JsonNode.Parse(File.ReadAllText(PrefsPath))!;
    private void WriteUser(string json) => File.WriteAllText(SettingsPath, json);
    private void WriteProject(string json) => File.WriteAllText(Path.Combine(_projectDir, ".openmono", "settings.json"), json);
    private static string? NoEnv(string _) => null;

    [Theory]
    [InlineData("85", 0.85)]
    [InlineData("85%", 0.85)]
    [InlineData(" 85 % ", 0.85)]
    [InlineData("0.85", 0.85)]
    [InlineData("87.5", 0.875)]
    [InlineData("50", 0.5)]
    [InlineData("95", 0.95)]
    public void TryParse_Checkpoint_AcceptsPercentOrFraction(string raw, double expected)
    {
        ContextThresholdsConfig.TryParse(ContextThresholdsConfig.CheckpointKey, raw, out var f, out var error).Should().BeTrue(error);
        f.Should().BeApproximately(expected, 1e-9);
    }

    [Theory]
    [InlineData("49")]
    [InlineData("96")]
    [InlineData("100")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("")]
    public void TryParse_Checkpoint_RejectsOutOfRange(string raw)
    {
        ContextThresholdsConfig.TryParse(ContextThresholdsConfig.CheckpointKey, raw, out _, out var error).Should().BeFalse();
        error.Should().StartWith("error: context.checkpoint_pct").And.Contain("context window");
    }

    [Fact]
    public void TryParse_Compact_HasItsOwnRange()
    {
        ContextThresholdsConfig.TryParse(ContextThresholdsConfig.CompactKey, "99", out var f, out _).Should().BeTrue();
        f.Should().BeApproximately(0.99, 1e-9);
        ContextThresholdsConfig.TryParse(ContextThresholdsConfig.CompactKey, "100", out _, out var error).Should().BeFalse();
        error.Should().Contain("50% and 99%");
        ContextThresholdsConfig.TryParse(ContextThresholdsConfig.CompactKey, "49", out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Set_WritesTheFraction_AndKeepsOtherKeys()
    {
        WriteUser("""{ "llm": { "model": "m" }, "context": { "image_tokens": 900 } }""");

        var (output, code) = ConfigCommand.Run(["set", "context.checkpoint_pct", "90"]);

        code.Should().Be(0, output);
        output.Should().Contain("0.9 (90%").And.Contain("next step");
        var s = Settings();
        Prefs()["context"]!["checkpoint_pct"]!.GetValue<double>().Should().BeApproximately(0.9, 1e-9);
        s["context"]!["image_tokens"]!.GetValue<int>().Should().Be(900);
        s["llm"]!["model"]!.GetValue<string>().Should().Be("m");
    }

    [Fact]
    public void Set_CreatesTheSettingsFile_WhenMissing()
    {
        File.Exists(SettingsPath).Should().BeFalse();

        ConfigCommand.Run(["set", "context.compact_pct", "95%"]).Code.Should().Be(0);

        Prefs()["context"]!["compact_pct"]!.GetValue<double>().Should().BeApproximately(0.95, 1e-9);
        File.Exists(SettingsPath).Should().BeFalse();
    }

    [Fact]
    public void Set_InvalidValue_FailsAndLeavesTheFileAlone()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 0.8 } }""");
        var before = File.ReadAllText(SettingsPath);

        var (output, code) = ConfigCommand.Run(["set", "context.checkpoint_pct", "99"]);

        code.Should().Be(2);
        output.Should().Contain("between 50% and 95%");
        File.ReadAllText(SettingsPath).Should().Be(before);
        ConfigCommand.Run(["set", "context.compact_pct", "abc"]).Code.Should().Be(2);
    }

    [Fact]
    public void Set_CheckpointNotBelowCompaction_WarnsButWrites()
    {
        ConfigCommand.Run(["set", "context.checkpoint_pct", "70"]).Output.Should().NotContain("warning");
        ConfigCommand.Run(["set", "context.compact_pct", "80"]).Output.Should().NotContain("warning");

        var (output, code) = ConfigCommand.Run(["set", "context.checkpoint_pct", "90"]);

        code.Should().Be(0);
        output.Should().Contain("warning: checkpoint (90%) is not below the compaction cap (80%)");
        Prefs()["context"]!["checkpoint_pct"]!.GetValue<double>().Should().BeApproximately(0.9, 1e-9);
    }

    [Fact]
    public void Set_CompactCapBelowTheDefaultCheckpoint_WarnsToo()
    {
        // No checkpoint is set, so the 85% default is the one that has to stay below the cap.
        var (output, code) = ConfigCommand.Run(["set", "context.compact_pct", "80"]);

        code.Should().Be(0);
        output.Should().Contain("warning").And.Contain("85%, the default");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("default")]
    [InlineData("unset")]
    public void Set_ClearWord_RemovesTheKey(string word)
    {
        ConfigCommand.Run(["set", "context.compact_pct", "90"]).Code.Should().Be(0);

        var (output, code) = ConfigCommand.Run(["set", "context.compact_pct", word]);

        code.Should().Be(0, output);
        (Prefs()["context"]?["compact_pct"]).Should().BeNull();
    }

    [Fact]
    public void Unset_RemovesTheKey_AndIsHarmlessWhenAbsent()
    {
        WriteUser("""{ "llm": { "model": "m" }, "context": { "checkpoint_pct": 0.8, "compact_pct": 0.9 } }""");

        ConfigCommand.Run(["unset", "context.checkpoint_pct"]).Output.Should().Contain("unset context.checkpoint_pct");

        // The thresholds moved to preferences.json (settings.json backed up first).
        var s = Settings();
        s["context"].Should().BeNull();
        s["llm"]!["model"]!.GetValue<string>().Should().Be("m");
        (Prefs()["context"]?["checkpoint_pct"]).Should().BeNull();
        Prefs()["context"]!["compact_pct"]!.GetValue<double>().Should().BeApproximately(0.9, 1e-9);
        Directory.GetFiles(_dataDir, "settings.json.bak-preferences-*").Should().HaveCount(1);
        ConfigCommand.Run(["unset", "context.checkpoint_pct"]).Output.Should().Contain("was not set");
        ConfigCommand.Run(["unset", "nope.nothing"]).Code.Should().Be(0);
        ConfigCommand.Run(["unset"]).Code.Should().Be(2);
    }

    [Fact]
    public void ContextSubcommand_SetAndUnset_UseShortNames()
    {
        ConfigCommand.Run(["context", "set", "checkpoint", "88"]).Code.Should().Be(0);
        ConfigCommand.Run(["context", "set", "compact", "95"]).Code.Should().Be(0);
        var s = Prefs()["context"]!;
        s["checkpoint_pct"]!.GetValue<double>().Should().BeApproximately(0.88, 1e-9);
        s["compact_pct"]!.GetValue<double>().Should().BeApproximately(0.95, 1e-9);

        ConfigCommand.Run(["context", "unset", "all"]).Code.Should().Be(0);
        (Prefs()["context"] as JsonObject)?.Count.Should().Be(0);

        ConfigCommand.Run(["context", "set", "bogus", "90"]).Code.Should().Be(2);
        ConfigCommand.Run(["context", "set", "checkpoint"]).Code.Should().Be(2);
        ConfigCommand.Run(["context", "--window"]).Code.Should().Be(2);
        ConfigCommand.Run(["context", "extra"]).Code.Should().Be(2);
    }

    [Fact]
    public void Show_PreferencesFile_OutranksTheSettingsFallback()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 0.7 } }""");
        File.WriteAllText(PrefsPath, """{ "context": { "checkpoint_pct": 0.75 } }""");

        var text = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, 131072);

        text.Should().Contain("checkpoint_pct  75%").And.Contain($"preferences file ({PrefsPath})");
        text.Should().Contain("order: environment, project settings, preferences file, settings file, default");
    }

    [Fact]
    public void InContainer_Set_WritesPreferences_AndASecurityKeyFails()
    {
        WriteUser("""{ "llm": { "model": "m" } }""");
        var before = File.ReadAllText(SettingsPath);
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", "1");
        try
        {
            ConfigCommand.Run(["context", "set", "checkpoint", "88"]).Code.Should().Be(0);
            Prefs()["context"]!["checkpoint_pct"]!.GetValue<double>().Should().BeApproximately(0.88, 1e-9);
            var (output, code) = ConfigCommand.Run(["unset", "web.enabled"]);
            code.Should().NotBe(0);
            output.Should().Contain("openmono config unset web.enabled");
            File.ReadAllText(SettingsPath).Should().Be(before);
        }
        finally { Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null); }
    }

    [Fact]
    public void Show_Defaults_ListsTheTriggersForCommonWindows()
    {
        var text = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, null);

        text.Should().Contain("checkpoint_pct  85%").And.Contain("compact_pct     (none)");
        text.Should().Contain("65,536: checkpoint at 55,705 tokens").And.Contain("compaction at 57,440 tokens");
        text.Should().Contain("262,144: checkpoint at 222,822 tokens");
        text.Should().NotContain("warning");
    }

    [Fact]
    public void Show_UserFile_IsTheSource_AndWindowComesFromTheFlag()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 0.7 } }""");

        var text = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, 131072);

        text.Should().Contain("checkpoint_pct  70%").And.Contain($"settings file ({SettingsPath}, read-only fallback)");
        text.Should().Contain($"Triggers for a 131,072-token window");
        var cp = ContextBudget.CheckpointAt(131072, new AppConfig().Llm.MaxOutputTokens, 0, 0.7);
        text.Should().Contain($"checkpoint at {cp:N0} tokens");
    }

    [Fact]
    public void Show_ProjectBeatsUser_AndEnvironmentBeatsBoth()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 0.7, "compact_pct": 0.9 } }""");
        WriteProject("""{ "context": { "checkpoint_pct": 0.75 } }""");

        var projectWins = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, 65536);
        projectWins.Should().MatchRegex(@"checkpoint_pct\s+75%\s+project settings");
        projectWins.Should().MatchRegex(@"compact_pct\s+90%\s+settings file");

        var envWins = ContextThresholdsConfig.Show(_dataDir, _projectDir,
            n => n == "OPENMONO_CHECKPOINT_PCT" ? "0.6" : n == "OPENMONO_COMPACT_PCT" ? "0.8" : null, 65536);
        envWins.Should().MatchRegex(@"checkpoint_pct\s+60%\s+environment \(OPENMONO_CHECKPOINT_PCT\)");
        envWins.Should().MatchRegex(@"compact_pct\s+80%\s+environment \(OPENMONO_COMPACT_PCT\)");
        // compaction capped at 80% of 65,536
        envWins.Should().Contain("compaction at 52,428 tokens (80%)");
    }

    [Fact]
    public void Show_CheckpointNotBelowCap_WarnsAndShowsTheLoweredTrigger()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 0.9, "compact_pct": 0.8 } }""");

        var text = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, 65536);

        text.Should().Contain("warning: checkpoint (90%) is not below the compaction cap (80%)");
        // the loader pulls the checkpoint below compaction: 52,428 - 1,024
        text.Should().Contain("checkpoint at 51,404 tokens");
    }

    [Fact]
    public void Show_UnusableFileValue_FallsBackToTheDefaultWithAWarning()
    {
        WriteUser("""{ "context": { "checkpoint_pct": 85, "compact_pct": 1.5 } }""");

        var text = ContextThresholdsConfig.Show(_dataDir, _projectDir, NoEnv, 65536);

        text.Should().Contain("checkpoint_pct  85%");
        text.Should().Contain("warning: checkpoint_pct from settings file").And.Contain("default applies");
        text.Should().Contain("warning: compact_pct from settings file").And.Contain("ignored");
        text.Should().Contain("compaction at 57,440 tokens");
    }

    [Fact]
    public void Show_WindowFlag_AcceptsKSuffix_AndRejectsGarbage()
    {
        var (ok, code) = ConfigCommand.Run(["context", "--window", "64k"]);
        code.Should().Be(0);
        ok.Should().Contain("65,536-token window");

        ConfigCommand.Run(["context", "--window", "abc"]).Code.Should().Be(2);
        ConfigCommand.Run(["context", "--window", "10"]).Code.Should().Be(2);
    }

    [Fact]
    public void EnvOverrideNote_AppearsOnlyWhenTheVariableIsSet()
    {
        ContextThresholdsConfig.EnvOverrideNote("context.checkpoint_pct", NoEnv).Should().BeEmpty();
        ContextThresholdsConfig.EnvOverrideNote("context.checkpoint_pct",
            n => n == "OPENMONO_CHECKPOINT_PCT" ? "0.8" : null).Should().Contain("OPENMONO_CHECKPOINT_PCT");
        ContextThresholdsConfig.EnvOverrideNote("context.compact_pct",
            n => n == "OPENMONO_CHECKPOINT_PCT" ? "0.8" : null).Should().BeEmpty();
    }
}
