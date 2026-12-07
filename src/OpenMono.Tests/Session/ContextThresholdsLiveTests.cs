using System.Text.Json.Nodes;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

/// <summary>
/// Live context thresholds: precedence, validation, the safe-point hand-over to the loop, file
/// watching and the shared <c>/settings</c> command. The environment is injected, so no test
/// touches process environment variables or the real settings files.
/// </summary>
public sealed class ContextThresholdsLiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openmono-live-thr-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string> _env = new();
    private readonly AppConfig _config;
    private readonly ContextThresholdsLive _live;

    public ContextThresholdsLiveTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "project", ".openmono"));
        _config = new AppConfig { DataDirectory = Path.Combine(_root, "data"), WorkingDirectory = Path.Combine(_root, "project") };
        _config.Context.HotReload = true;
        _live = ContextThresholdsLive.Attach(_config, k => _env.GetValueOrDefault(k));
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string UserFile => Path.Combine(_root, "data", "settings.json");
    private string PrefsFile => Path.Combine(_root, "data", "preferences.json");
    private string ProjectFile => Path.Combine(_root, "project", ".openmono", "settings.json");
    private static void Bump(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5 + Random.Shared.Next(1000)));

    [Fact]
    public void Defaults_when_nothing_is_set()
    {
        var s = _live.Pending;
        s.CheckpointPct.Should().Be(0.85);
        s.CompactCap.Should().BeNull();
        s.Checkpoint.Kind.Should().Be("default");
    }

    [Fact]
    public void Precedence_is_environment_then_project_then_user_and_live_beats_all()
    {
        File.WriteAllText(UserFile, """{"context":{"checkpoint_pct":0.7}}""");
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "user" && v.Fraction == 0.7);

        // preferences.json outranks the settings.json fallback (both are user-level).
        File.WriteAllText(PrefsFile, """{"context":{"checkpoint_pct":0.72}}""");
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "user" && v.Fraction == 0.72 && v.Detail.Contains("preferences file"));

        File.WriteAllText(ProjectFile, """{"context":{"checkpoint_pct":0.75}}""");
        _live.Pending.Checkpoint.Kind.Should().Be("project");

        _env["OPENMONO_CHECKPOINT_PCT"] = "0.8";
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "env" && v.Fraction == 0.8);

        _live.Set("checkpoint", "92").Ok.Should().BeTrue();
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "live" && v.Fraction == 0.92);
    }

    [Fact]
    public void A_live_set_is_not_masked_by_the_environment_and_a_reset_hands_back_to_it()
    {
        _env["OPENMONO_CHECKPOINT_PCT"] = "0.6";
        _live.Set("checkpoint", "90").Ok.Should().BeTrue();
        _live.Pending.CheckpointPct.Should().Be(0.9);
        // Written for restarts, and the report says what a restart would do.
        JsonNode.Parse(File.ReadAllText(PrefsFile))!["context"]!["checkpoint_pct"]!.GetValue<double>().Should().Be(0.9);
        _live.Report(65536).Warnings.Should().Contain(w => w.Contains("after an agent restart") && w.Contains("OPENMONO_CHECKPOINT_PCT"));

        _live.Unset("checkpoint").Ok.Should().BeTrue();
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "env" && v.Fraction == 0.6);
    }

    [Theory]
    [InlineData("checkpoint", "49")]
    [InlineData("checkpoint", "96")]
    [InlineData("checkpoint", "abc")]
    [InlineData("compact", "49")]
    [InlineData("compact", "100")]
    [InlineData("bogus", "80")]
    public void Invalid_values_are_rejected_and_nothing_is_written(string name, string value)
    {
        var result = _live.Set(name, value);
        result.Ok.Should().BeFalse();
        result.Error.Should().NotBeNullOrEmpty();
        File.Exists(UserFile).Should().BeFalse();
        File.Exists(PrefsFile).Should().BeFalse();
    }

    [Theory]
    [InlineData("checkpoint", "95", 0.95)]
    [InlineData("checkpoint", "50%", 0.5)]
    [InlineData("compact", "99", 0.99)]
    [InlineData("compact", "0.9", 0.9)]
    public void The_cli_ranges_are_accepted_inclusive(string name, string value, double expected)
    {
        _live.Set(name, value).Ok.Should().BeTrue();
        (name == "checkpoint" ? _live.Pending.CheckpointPct : _live.Pending.CompactCap).Should().Be(expected);
    }

    [Fact]
    public void Set_keeps_unrelated_settings_in_the_file()
    {
        File.WriteAllText(UserFile, """{"llm":{"model":"m"},"context":{"image_tokens":900}}""");
        _live.Set("compact", "90").Ok.Should().BeTrue();
        var root = JsonNode.Parse(File.ReadAllText(UserFile))!;
        root["llm"]!["model"]!.GetValue<string>().Should().Be("m");
        root["context"]!["image_tokens"]!.GetValue<int>().Should().Be(900);
        root["context"]!["compact_pct"].Should().BeNull();
        JsonNode.Parse(File.ReadAllText(PrefsFile))!["context"]!["compact_pct"]!.GetValue<double>().Should().Be(0.9);
    }

    [Fact]
    public void The_loop_changes_only_at_the_safe_point()
    {
        _config.Context.CheckpointPct.Should().BeNull();
        _live.Set("checkpoint", "90");

        // Gauges see the new value at once, the loop's numbers have not moved.
        ContextBudget.Thresholds(65536, _config, 0).CheckpointAt.Should().Be(ContextBudget.CheckpointAt(65536, _config.Llm.MaxOutputTokens, 0, 0.9, null));
        _config.Context.CheckpointPct.Should().BeNull();
        _live.Report(65536).PendingApply.Should().BeTrue();

        _live.Refresh().Should().BeTrue();
        _config.Context.CheckpointPct.Should().Be(0.9);
        _live.Report(65536).PendingApply.Should().BeFalse();
        _live.Refresh().Should().BeFalse("nothing changed since");
    }

    [Fact]
    public void A_hand_edit_of_the_file_is_picked_up_without_the_endpoint()
    {
        _live.Refresh();
        File.WriteAllText(UserFile, """{"context":{"checkpoint_pct":0.9,"compact_pct":0.95}}""");
        Bump(UserFile);
        _live.Refresh().Should().BeTrue();
        _config.Context.CheckpointPct.Should().Be(0.9);
        _config.Context.CompactPct.Should().Be(0.95);

        File.WriteAllText(UserFile, "{}");
        Bump(UserFile);
        _live.Refresh().Should().BeTrue();
        _config.Context.CheckpointPct.Should().BeNull();
        _config.Context.CompactPct.Should().BeNull();
    }

    [Fact]
    public void An_unreadable_file_keeps_the_last_good_values_from_defaulting_wrongly()
    {
        File.WriteAllText(UserFile, """{"context":{"checkpoint_pct":0.9}""");   // cut off
        _live.Pending.CheckpointPct.Should().Be(0.85, "a broken file is skipped like the loader does");
    }

    [Fact]
    public void Somebody_elses_edit_to_the_same_key_drops_the_live_value()
    {
        _live.Set("checkpoint", "90");
        File.WriteAllText(PrefsFile, """{"context":{"checkpoint_pct":0.8}}""");
        Bump(PrefsFile);
        _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "user" && v.Fraction == 0.8);
    }

    [Fact]
    public void InContainer_a_set_goes_to_preferences_and_a_reset_falls_back_to_read_only_settings()
    {
        File.WriteAllText(UserFile, """{"context":{"checkpoint_pct":0.7}}""");
        var before = File.ReadAllText(UserFile);
        Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", "1");
        try
        {
            _live.Set("checkpoint", "90").Ok.Should().BeTrue();
            JsonNode.Parse(File.ReadAllText(PrefsFile))!["context"]!["checkpoint_pct"]!.GetValue<double>().Should().Be(0.9);
            _live.Unset("checkpoint").Ok.Should().BeTrue();
            _live.Pending.Checkpoint.Should().Match<ThresholdValue>(v => v.Kind == "user" && v.Fraction == 0.7 && v.Detail.Contains("read-only fallback"));
            File.ReadAllText(UserFile).Should().Be(before);
        }
        finally { Environment.SetEnvironmentVariable("OPENMONO_SETTINGS_READONLY", null); }
    }

    [Fact]
    public void An_edit_to_another_key_leaves_the_live_value_alone()
    {
        _live.Set("checkpoint", "90");
        File.WriteAllText(UserFile, """{"context":{"checkpoint_pct":0.9,"image_tokens":5}}""");
        Bump(UserFile);
        _live.Pending.Checkpoint.Kind.Should().Be("live");
    }

    [Fact]
    public void A_config_that_did_not_come_from_the_loader_is_never_reloaded()
    {
        var plain = new AppConfig { DataDirectory = _root };
        File.WriteAllText(Path.Combine(_root, "settings.json"), """{"context":{"checkpoint_pct":0.7}}""");
        ContextThresholdsLive.For(plain).Refresh().Should().BeFalse();
        plain.Context.CheckpointPct.Should().BeNull();
        ContextThresholdsLive.For(plain).Pending.CheckpointPct.Should().Be(0.85);
    }

    [Fact]
    public void Warns_when_the_checkpoint_is_at_or_above_the_cap()
    {
        _live.Set("compact", "80");
        _live.Set("checkpoint", "90");
        var report = _live.Report(65536);
        report.Warnings.Should().Contain(w => w.Contains("at or above the compaction cap"));
        report.CheckpointAtTokens.Should().BeLessThan(report.CompactAtTokens);
    }

    [Fact]
    public void Clear_words_reset_a_value()
    {
        _live.Set("compact", "90");
        _live.Set("compact", "none").Ok.Should().BeTrue();
        _live.Pending.CompactCap.Should().BeNull();
        (JsonNode.Parse(File.ReadAllText(PrefsFile))!["context"]?["compact_pct"]).Should().BeNull();
    }

    [Fact]
    public void Report_gives_the_trigger_tokens_for_the_window()
    {
        _live.Set("checkpoint", "90");
        var r = _live.Report(65536);
        r.CheckpointAtTokens.Should().Be(ContextBudget.CheckpointAt(65536, _config.Llm.MaxOutputTokens, 0, 0.9, null));
        r.CompactAtTokens.Should().Be(ContextBudget.CompactAt(65536, _config.Llm.MaxOutputTokens, 0, null));
    }

    // ── /settings ───────────────────────────────────────────────────────────

    [Fact]
    public void Settings_command_shows_changes_and_resets()
    {
        var (shown, ok) = SettingsCommand.Run(["context"], _config, 65536, 0);
        ok.Should().BeTrue();
        shown.Should().Contain("checkpoint").And.Contain("85%").And.Contain("65,536");

        var (changed, ok2) = SettingsCommand.Run(["context", "checkpoint", "90"], _config, 65536, 0);
        ok2.Should().BeTrue();
        changed.Should().Contain("90%").And.Contain("next step");

        SettingsCommand.Run(["context", "compact", "95"], _config, 65536, 0).Ok.Should().BeTrue();
        _live.Pending.CompactCap.Should().Be(0.95);

        var (bad, ok3) = SettingsCommand.Run(["context", "checkpoint", "99"], _config, 65536, 0);
        ok3.Should().BeFalse();
        bad.Should().Contain("between 50% and 95%");

        SettingsCommand.Run(["context", "reset"], _config, 65536, 0).Ok.Should().BeTrue();
        _live.Pending.CheckpointPct.Should().Be(0.85);
        _live.Pending.CompactCap.Should().BeNull();
    }

    [Fact]
    public void Settings_command_rejects_unknown_input_with_usage()
    {
        SettingsCommand.Run(["nope"], _config, 65536, 0).Ok.Should().BeFalse();
        SettingsCommand.Run(["context", "frobnicate", "1", "2", "3"], _config, 65536, 0).Ok.Should().BeFalse();
        SettingsCommand.Run([], _config, 65536, 0).Text.Should().Contain("/settings context");
    }
}
