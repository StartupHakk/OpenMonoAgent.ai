using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

public class ContextBudgetTests
{
    [Theory]
    // ctx,    maxOut, headroom, checkpointAt, compactAt   (defaults 0.78 / 0.87 of the window)
    [InlineData(32768, 16384, 4096, 25559, 28508)]
    [InlineData(65536, 16384, 8192, 51118, 57016)]
    [InlineData(131072, 16384, 16384, 102236, 114032)]
    [InlineData(32768, 2048, 4096, 25559, 28508)]
    [InlineData(131072, 8192, 8192, 102236, 114032)]
    // Small windows: compaction hits the ctx − headroom clamp and the checkpoint scales with it.
    [InlineData(16384, 16384, 4096, 11016, 12288)]
    [InlineData(8192, 16384, 4096, 3672, 4096)]
    [InlineData(4096, 16384, 2048, 1836, 2048)]
    public void Thresholds_Table(int ctx, int maxOut, int headroom, int checkpointAt, int compactAt)
    {
        ContextBudget.Headroom(ctx, maxOut).Should().Be(headroom);
        ContextBudget.CheckpointAt(ctx, maxOut, 0, ContextConfig.DefaultCheckpointPct, ContextConfig.DefaultCompactPct)
            .Should().Be(checkpointAt);
        ContextBudget.CompactAt(ctx, maxOut, 0, ContextConfig.DefaultCompactPct).Should().Be(compactAt);

        var config = new AppConfig();
        config.Llm.MaxOutputTokens = maxOut;
        ContextBudget.Thresholds(ctx, config, toolDefTokens: 3000).Should().Be((checkpointAt, compactAt));
    }

    [Theory]
    [InlineData(32768, 0.78, 0.87)]
    [InlineData(65536, 0.78, 0.87)]
    [InlineData(131072, 0.78, 0.87)]
    public void Defaults_FireAtTheSharesOfTheWindowTheGaugeShows(int ctx, double checkpointShare, double compactShare)
    {
        var config = new AppConfig();
        var (cp, compact) = ContextBudget.Thresholds(ctx, config, toolDefTokens: 5000);
        ((double)cp / ctx).Should().BeApproximately(checkpointShare, 0.001);
        ((double)compact / ctx).Should().BeApproximately(compactShare, 0.001);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(8192)]
    [InlineData(16384)]
    [InlineData(32768)]
    [InlineData(65536)]
    [InlineData(131072)]
    [InlineData(262144)]
    public void Clamp_TriggersAlwaysLeaveTheHeadroom_AndCheckpointFiresFirst(int ctx)
    {
        foreach (var maxOut in new[] { 0, 1024, 2048, 8192, 16384, 65536 })
        foreach (var (cpPct, compactPct) in new[] { (0.78, 0.87), (0.5, 0.7), (0.95, 0.99), (0.9, 0.6) })
        {
            var compactAt = ContextBudget.CompactAt(ctx, maxOut, 0, compactPct);
            var checkpointAt = ContextBudget.CheckpointAt(ctx, maxOut, 0, cpPct, compactPct);
            var headroom = ContextBudget.Headroom(ctx, maxOut);

            (compactAt + headroom).Should().BeLessThanOrEqualTo(ctx, $"ctx={ctx} maxOut={maxOut} pct={compactPct}");
            checkpointAt.Should().BeLessThanOrEqualTo(compactAt);
            checkpointAt.Should().BeGreaterThan(0);
            headroom.Should().BeLessThanOrEqualTo(ctx / 2, "small windows keep half for the conversation");
            if (ctx >= 16384)
            {
                // The reply and the summary call's own output both fit above either trigger.
                headroom.Should().BeGreaterThanOrEqualTo(ContextBudget.SummaryOutputReserve);
                headroom.Should().BeGreaterThanOrEqualTo(ContextBudget.Reserve(ctx, maxOut));
            }
        }
    }

    [Fact]
    public void Clamp_PullsAnAggressiveConfigBackBelowTheHeadroom_AndScalesTheCheckpoint()
    {
        // 64K window, 16K max output: headroom 8192, so compaction cannot go above 57,344.
        ContextBudget.CompactAt(65536, 16384, 0, 0.99).Should().Be(57344);
        ContextBudget.CheckpointAt(65536, 16384, 0, 0.95, 0.99).Should().Be(55027);
    }

    [Fact]
    public void ToolDefinitions_DoNotShiftTheTriggers_TheyArePartOfTheMeasuredPrompt()
    {
        ContextBudget.CheckpointAt(65536, 16384, 0, 0.78, 0.87)
            .Should().Be(ContextBudget.CheckpointAt(65536, 16384, 6000, 0.78, 0.87));
        ContextBudget.CompactAt(65536, 16384, 0, 0.87)
            .Should().Be(ContextBudget.CompactAt(65536, 16384, 6000, 0.87));
    }

    [Fact]
    public void CompactionThreshold_LeavesTheReserve_For32kWindowWith16kOutput()
    {
        const int ctx = 32768;
        var compactAt = ContextBudget.CompactAt(ctx, 16384, toolDefTokens: 3000, compactPct: 0.87);
        (ctx - compactAt).Should().BeGreaterThanOrEqualTo(ContextBudget.Reserve(ctx, 16384));
    }

    [Theory]
    [InlineData(32768, 20000, 16384, 12768)]
    [InlineData(32768, 32000, 16384, 1024)]
    [InlineData(131072, 1000, 16384, 16384)]
    [InlineData(0, 1000, 16384, 16384)]
    public void ClampMaxTokens_PromptPlusMaxTokensFitsTheWindow(int ctx, int prompt, int configured, int expected)
        => ContextBudget.ClampMaxTokens(ctx, prompt, configured).Should().Be(expected);

    [Theory]
    [InlineData(8192, 4096)]
    [InlineData(100_000, 80_000)]
    [InlineData(16384, 12288)]
    public void SummaryBudget_ReservesSummaryOutput(int ctx, int expected)
        => ContextBudget.SummaryBudget(ctx).Should().Be(expected);

    [Fact]
    public void Thresholds_UseConfiguredPercentages()
    {
        var config = new AppConfig();
        config.Llm.MaxOutputTokens = 16384;
        config.Context.CheckpointPct = 0.5;
        config.Context.CompactPct = 0.7;

        var (cp, compact) = ContextBudget.Thresholds(32768, config, 0);

        cp.Should().Be(16384);
        compact.Should().Be(22937);
    }

    [Fact]
    public void PreferReported_UsesServerCount_WhenHistoryOnlyGrew()
    {
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hello" });
        var snapshot = new PromptSnapshot(5000, session.Messages.Count, session.Messages[^1], 0);

        ContextBudget.PreferReported(100, snapshot, session).Should().Be(5000, "nothing changed since the measurement");

        session.AddMessage(new Message { Role = MessageRole.Assistant, Content = new string('a', 400) });
        ContextBudget.PreferReported(100, snapshot, session)
            .Should().Be(5000 + TokenEstimator.EstimateMessages([session.Messages[^1]]));
    }

    [Fact]
    public void PreferReported_FallsBackToEstimate_WhenHistoryWasRewritten()
    {
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "a" });
        session.AddMessage(new Message { Role = MessageRole.User, Content = "b" });
        var snapshot = new PromptSnapshot(5000, 2, session.Messages[^1], 0);

        session.Messages.RemoveAt(1);
        session.AddMessage(new Message { Role = MessageRole.User, Content = "c" });
        ContextBudget.PreferReported(123, snapshot, session).Should().Be(123);

        var fresh = new SessionState();
        fresh.AddMessage(new Message { Role = MessageRole.User, Content = "a" });
        var snap2 = new PromptSnapshot(5000, 1, fresh.Messages[^1], 0);
        fresh.Checkpoints.Add(new CheckpointEntry { Id = "c", CreatedAt = DateTime.UtcNow, TurnIndex = 1, CutoffMessageIndex = 1, Summary = "s" });
        ContextBudget.PreferReported(77, snap2, fresh).Should().Be(77, "a checkpoint changed what is sent");
        ContextBudget.PreferReported(55, null, fresh).Should().Be(55);
    }

    [Fact]
    public void EstimatePayload_ChargesImageTokensPerImagePart()
    {
        var text = new List<Message> { new() { Role = MessageRole.User, Content = "look" } };
        var withImage = new List<Message>
        {
            new()
            {
                Role = MessageRole.User,
                Content = "look",
                ContentParts = [new TextPart("look"), new ImagePart("data:image/png;base64,AAAA"), new ImagePart("data:image/png;base64,BBBB")],
            },
        };

        var diff = TokenEstimate.EstimatePayload(withImage) - TokenEstimate.EstimatePayload(text);
        diff.Should().BeGreaterThanOrEqualTo(2 * TokenEstimate.ImageTokens);
    }

    [Fact]
    public void ToolDefTokens_IsCharsOverFour()
    {
        using var doc = JsonDocument.Parse("[{\"type\":\"function\",\"function\":{\"name\":\"x\"}}]");
        ContextBudget.ToolDefTokens(doc.RootElement).Should().Be(doc.RootElement.GetRawText().Length / 4);
        ContextBudget.ToolDefTokens(null).Should().Be(0);
    }

    [Fact]
    public void ContextConfig_DefaultsAndMerge()
    {
        var config = new AppConfig();
        config.Context.CheckpointPctValue.Should().Be(0.78);
        config.Context.CompactPctValue.Should().Be(0.87);
        config.Context.ImageTokensValue.Should().Be(1280);

        var overrides = JsonSerializer.Deserialize<AppConfig>(
            """{ "context": { "checkpoint_pct": 0.5, "compact_pct": 0.7, "image_tokens": 512 } }""",
            JsonOptions.Default)!;
        config.Context.MergeFrom(overrides.Context);

        config.Context.CheckpointPctValue.Should().Be(0.5);
        config.Context.CompactPctValue.Should().Be(0.7);
        config.Context.ImageTokensValue.Should().Be(512);

        // Out-of-range values fall back to the defaults instead of disabling the triggers.
        config.Context.CompactPct = 1.5;
        config.Context.CompactPctValue.Should().Be(0.87);
    }

    [Fact]
    public void ConfigLoader_EnvVars_SetTheContextShares()
    {
        var work = Path.Combine(Path.GetTempPath(), $"openmono-ctx-pct-{Guid.NewGuid():N}");
        var data = Path.Combine(Path.GetTempPath(), $"openmono-ctx-pct-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        var savedData = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", data);
        Environment.SetEnvironmentVariable("OPENMONO_CHECKPOINT_PCT", "0.7");
        Environment.SetEnvironmentVariable("OPENMONO_COMPACT_PCT", "1.5");
        try
        {
            var config = ConfigLoader.Load(work);
            config.Context.CheckpointPctValue.Should().Be(0.7);
            config.Context.CompactPctValue.Should().Be(0.87, "out-of-range env values are ignored");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_CHECKPOINT_PCT", null);
            Environment.SetEnvironmentVariable("OPENMONO_COMPACT_PCT", null);
            Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", savedData);
            try { Directory.Delete(work, true); Directory.Delete(data, true); } catch (IOException) { }
        }
    }
}
