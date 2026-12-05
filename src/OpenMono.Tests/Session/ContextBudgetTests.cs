using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

public class ContextBudgetTests
{
    [Theory]
    // ctx,    maxOut, tools, reserve, budget, checkpointAt, compactAt
    [InlineData(32768, 16384, 0, 4096, 28672, 18636, 22937)]
    [InlineData(32768, 16384, 2000, 4096, 26672, 19336, 23337)]
    [InlineData(131072, 16384, 0, 16384, 114688, 74547, 91750)]
    [InlineData(8192, 16384, 0, 4096, 4096, 2662, 3276)]
    [InlineData(32768, 2048, 0, 2048, 30720, 19968, 24576)]
    public void Thresholds_Table(int ctx, int maxOut, int tools, int reserve, int budget, int checkpointAt, int compactAt)
    {
        ContextBudget.Reserve(ctx, maxOut).Should().Be(reserve);
        ContextBudget.Budget(ctx, maxOut, tools).Should().Be(budget);
        ContextBudget.CheckpointAt(ctx, maxOut, tools, 0.65).Should().Be(checkpointAt);
        ContextBudget.CompactAt(ctx, maxOut, tools, 0.80).Should().Be(compactAt);
    }

    [Fact]
    public void CompactionThreshold_LeavesTheReserve_For32kWindowWith16kOutput()
    {
        const int ctx = 32768;
        var compactAt = ContextBudget.CompactAt(ctx, 16384, toolDefTokens: 3000, compactPct: 0.80);
        (ctx - compactAt).Should().BeGreaterThan(ContextBudget.Reserve(ctx, 16384));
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

        cp.Should().Be(14336);
        compact.Should().Be(20070);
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
        config.Context.CheckpointPctValue.Should().Be(0.65);
        config.Context.CompactPctValue.Should().Be(0.80);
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
        config.Context.CompactPctValue.Should().Be(0.80);
    }
}
