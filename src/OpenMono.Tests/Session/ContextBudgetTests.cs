using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

public class ContextBudgetTests
{
    [Theory]
    // ctx,    maxOut, headroom, toolBuffer, checkpointAt, compactAt
    // defaults: checkpoint 85% of the window; compaction = ctx − headroom − one tool result.
    [InlineData(32768, 16384, 4096, 4000, 23648, 24672)]
    [InlineData(65536, 16384, 4096, 4000, 55705, 57440)]
    [InlineData(131072, 16384, 4096, 4000, 111411, 122976)]
    [InlineData(262144, 16384, 4096, 4000, 222822, 254048)]
    [InlineData(65536, 2048, 4096, 4000, 55705, 57440)]
    [InlineData(131072, 65536, 4096, 4000, 111411, 122976)]
    // Small windows: the buffer shrinks to an eighth of the window, compaction never drops below half.
    [InlineData(16384, 16384, 4096, 2048, 9216, 10240)]
    [InlineData(8192, 16384, 4096, 1024, 3072, 4096)]
    [InlineData(4096, 16384, 2048, 512, 1536, 2048)]
    public void Thresholds_Table(int ctx, int maxOut, int headroom, int toolBuffer, int checkpointAt, int compactAt)
    {
        ContextBudget.Headroom(ctx, maxOut).Should().Be(headroom);
        ContextBudget.ToolResultBuffer(ctx).Should().Be(toolBuffer);
        ContextBudget.CheckpointAt(ctx, maxOut, 0, ContextConfig.DefaultCheckpointPct).Should().Be(checkpointAt);
        ContextBudget.CompactAt(ctx, maxOut, 0).Should().Be(compactAt);

        var config = new AppConfig();
        config.Llm.MaxOutputTokens = maxOut;
        ContextBudget.Thresholds(ctx, config, toolDefTokens: 3000).Should().Be((checkpointAt, compactAt));
    }

    [Fact]
    public void ToolResultBuffer_IsOneMaxInlineResultInTokens_DerivedFromTheArtifactThreshold()
        => ContextBudget.ToolResultBuffer(262144)
            .Should().Be(TokenEstimator.EstimateForChars(ArtifactStore.DefaultLargeOutputThreshold));

    [Theory]
    [InlineData(65536, 0.85, 0.8765)]
    [InlineData(131072, 0.85, 0.938)]
    [InlineData(262144, 0.85, 0.969)]
    public void Defaults_NoPercentageCapOnCompaction(int ctx, double checkpointShare, double compactShare)
    {
        var (cp, compact) = ContextBudget.Thresholds(ctx, new AppConfig(), toolDefTokens: 5000);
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
    public void Clamp_TriggersAlwaysLeaveRoom_AndCheckpointFiresFirst(int ctx)
    {
        foreach (var maxOut in new[] { 0, 1024, 2048, 8192, 16384, 65536 })
        foreach (var (cpPct, cap) in new (double, double?)[] { (0.85, null), (0.78, 0.87), (0.5, 0.7), (0.95, 0.99), (0.99, null), (0.9, 0.6) })
        {
            var compactAt = ContextBudget.CompactAt(ctx, maxOut, 0, cap);
            var checkpointAt = ContextBudget.CheckpointAt(ctx, maxOut, 0, cpPct, cap);
            var headroom = ContextBudget.Headroom(ctx, maxOut);
            var where = $"ctx={ctx} maxOut={maxOut} cp={cpPct} cap={cap}";

            checkpointAt.Should().BeLessThan(compactAt, where);
            checkpointAt.Should().BeGreaterThan(0, where);
            compactAt.Should().BeGreaterThanOrEqualTo(ctx / 2, where);
            headroom.Should().BeLessThanOrEqualTo(ctx / 2, "small windows keep half for the conversation");
            if (cap is null) (compactAt + headroom).Should().BeLessThanOrEqualTo(ctx, where);
            if (ctx >= 16384)
            {
                // The reply, the summary call's own output and one more tool result fit above compaction;
                // a checkpoint leaves room for its summary call's output too.
                headroom.Should().BeGreaterThanOrEqualTo(ContextBudget.SummaryOutputReserve, where);
                (compactAt + headroom + ContextBudget.ToolResultBuffer(ctx)).Should().BeLessThanOrEqualTo(ctx, where);
                (checkpointAt + ContextBudget.SummaryOutputReserve).Should().BeLessThanOrEqualTo(ctx, where);
                (compactAt - checkpointAt).Should().BeGreaterThanOrEqualTo(ContextBudget.MinCheckpointGap, where);
            }
        }
    }

    [Fact]
    public void Clamp_PullsACheckpointAtOrAboveCompactionBack_AndKeepsAGap()
    {
        // 64K window: compaction at 57,440; a 99% checkpoint would land above it.
        ContextBudget.CheckpointAt(65536, 16384, 0, 0.99).Should().Be(57440 - 1024);
        // A compaction cap below the checkpoint share drags the checkpoint under the cap.
        ContextBudget.CompactAt(65536, 16384, 0, 0.60).Should().Be(39321);
        ContextBudget.CheckpointAt(65536, 16384, 0, 0.85, 0.60).Should().Be(39321 - 1024);
    }

    [Fact]
    public void CompactionCap_OnlyLowersTheTrigger()
    {
        // A cap above the natural trigger does nothing; one below it wins.
        ContextBudget.CompactAt(65536, 16384, 0, 0.99).Should().Be(57440);
        ContextBudget.CompactAt(65536, 16384, 0, 0.87).Should().Be(57016);
        ContextBudget.CompactAt(65536, 16384, 0, 0.70).Should().Be(45875);
        ContextBudget.CompactAt(65536, 16384, 0, null).Should().Be(57440);
    }

    [Fact]
    public void ToolDefinitions_DoNotShiftTheTriggers_TheyArePartOfTheMeasuredPrompt()
    {
        ContextBudget.CheckpointAt(65536, 16384, 0, 0.85)
            .Should().Be(ContextBudget.CheckpointAt(65536, 16384, 6000, 0.85));
        ContextBudget.CompactAt(65536, 16384, 0)
            .Should().Be(ContextBudget.CompactAt(65536, 16384, 6000));
    }

    [Fact]
    public void CompactionThreshold_LeavesTheReplyAndOneToolResult_For32kWindowWith16kOutput()
    {
        const int ctx = 32768;
        var compactAt = ContextBudget.CompactAt(ctx, 16384, toolDefTokens: 3000);
        (ctx - compactAt).Should().BeGreaterThanOrEqualTo(ContextBudget.Headroom(ctx, 16384) + ContextBudget.ToolResultBuffer(ctx));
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
        compact.Should().Be(22937, "the configured share caps compaction below its natural 24,672");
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
        config.Context.CheckpointPctValue.Should().Be(0.85);
        config.Context.CompactPctCap.Should().BeNull("compaction has no percentage cap unless one is configured");
        config.Context.ImageTokensValue.Should().Be(1280);

        var overrides = JsonSerializer.Deserialize<AppConfig>(
            """{ "context": { "checkpoint_pct": 0.5, "compact_pct": 0.7, "image_tokens": 512 } }""",
            JsonOptions.Default)!;
        config.Context.MergeFrom(overrides.Context);

        config.Context.CheckpointPctValue.Should().Be(0.5);
        config.Context.CompactPctCap.Should().Be(0.7);
        config.Context.ImageTokensValue.Should().Be(512);

        // Out-of-range values fall back to the defaults instead of disabling the triggers.
        config.Context.CompactPct = 1.5;
        config.Context.CompactPctCap.Should().BeNull();
        config.Context.CheckpointPct = 1.5;
        config.Context.CheckpointPctValue.Should().Be(0.85);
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
            config.Context.CompactPctCap.Should().BeNull("out-of-range env values are ignored");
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
