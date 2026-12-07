using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Tests.Session;

/// <summary>
/// The context window is re-measured live at the start of every turn and before every retry,
/// through ContextSizeResolver into SessionState.EffectiveContext.
/// </summary>
public class LiveContextWindowTests
{
    private static EffectiveContext Ctx(int size, ContextSizeSource source = ContextSizeSource.Server)
        => new(size, source, "http://backend", "m", null, null, DateTime.UtcNow);

    private static ContextWindowProbe.Probe Seq(params int?[] values)
    {
        var i = 0;
        return (_, _, _) => Task.FromResult(values[Math.Min(i++, values.Length - 1)]);
    }

    // ─── RefreshAsync ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Refresh_AdoptsANewServerWindow()
    {
        var session = new SessionState { EffectiveContext = Ctx(32768) };
        var r = await ContextWindowProbe.RefreshAsync(session, new AppConfig(), null, Seq(65536), CancellationToken.None);

        r.Should().Be(new ContextWindowProbe.Refresh(32768, 65536, true));
        session.EffectiveContext!.Size.Should().Be(65536);
        session.Meta.WindowReconcilePending.Should().BeFalse("growth never needs a fold");
    }

    [Fact]
    public async Task Refresh_Shrink_FlagsAReconcileAgainstThePreviousWindow()
    {
        var session = new SessionState { EffectiveContext = Ctx(65536) };
        await ContextWindowProbe.RefreshAsync(session, new AppConfig(), null, Seq(16384), CancellationToken.None);

        session.EffectiveContext!.Size.Should().Be(16384);
        session.Meta.WindowReconcilePending.Should().BeTrue();
        session.Meta.PersistedContextSize.Should().Be(65536);
    }

    [Fact]
    public async Task Refresh_FailedProbe_KeepsTheLastKnownValue()
    {
        var session = new SessionState { EffectiveContext = Ctx(32768) };
        var none = await ContextWindowProbe.RefreshAsync(session, new AppConfig(), null, Seq((int?)null), CancellationToken.None);
        var threw = await ContextWindowProbe.RefreshAsync(session, new AppConfig(), null,
            (_, _, _) => throw new HttpRequestException("down"), CancellationToken.None);

        none.Measured.Should().BeFalse();
        threw.Measured.Should().BeFalse();
        session.EffectiveContext!.Size.Should().Be(32768);
        session.Meta.WindowReconcilePending.Should().BeFalse();
    }

    [Fact]
    public async Task Refresh_ExplicitCap_OverridesTheProbe()
    {
        var config = new AppConfig();
        config.Llm.ContextSize = 32768;
        config.Llm.ContextSizeExplicit = true;
        var session = new SessionState { EffectiveContext = Ctx(32768, ContextSizeSource.Configured) };

        await ContextWindowProbe.RefreshAsync(session, config, null, Seq(131072), CancellationToken.None);
        session.EffectiveContext!.Size.Should().Be(32768);
        session.EffectiveContext.Source.Should().Be(ContextSizeSource.Configured);

        // A server window below the cap is still honored.
        await ContextWindowProbe.RefreshAsync(session, config, null, Seq(16384), CancellationToken.None);
        session.EffectiveContext!.Size.Should().Be(16384);
        session.EffectiveContext.Source.Should().Be(ContextSizeSource.Server);
    }

    [Fact]
    public async Task Refresh_NoResolvedWindowYet_IsANoOp()
    {
        var session = new SessionState();
        var calls = 0;
        await ContextWindowProbe.RefreshAsync(session, new AppConfig(), null,
            (_, _, _) => { calls++; return Task.FromResult<int?>(8192); }, CancellationToken.None);
        calls.Should().Be(0);
        session.EffectiveContext.Should().BeNull();
    }

    // ─── Through the conversation loop ───────────────────────────────────────────

    [Fact]
    public async Task Loop_SizeChangesBetweenTurns()
    {
        var llm = new ScriptedLlm(_ => Answer("one"), _ => Answer("two"));
        var (loop, session) = MakeLoop(llm, Ctx(32768));
        loop.LiveContextProbe = Seq(65536, 49152);

        await loop.RunTurnAsync("first", null, CancellationToken.None);
        session.EffectiveContext!.Size.Should().Be(65536);

        await loop.RunTurnAsync("second", null, CancellationToken.None);
        session.EffectiveContext!.Size.Should().Be(49152);
    }

    [Fact]
    public async Task Loop_FailedProbe_KeepsTheOldValue_AndTheTurnRuns()
    {
        var llm = new ScriptedLlm(_ => Answer("ok"));
        var (loop, session) = MakeLoop(llm, Ctx(32768));
        loop.LiveContextProbe = (_, _, _) => throw new TaskCanceledException("probe timeout");

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        session.EffectiveContext!.Size.Should().Be(32768);
        session.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content == "ok");
    }

    [Fact]
    public async Task Loop_WindowShrinksMidRetry_IsReMeasuredBeforeCompacting()
    {
        var probeCalls = 0;
        var callsWhenCompacting = -1;
        var llm = new ScriptedLlm(
            _ => throw new ContextOverflowException("exceed_context_size: request exceeds the available context size"),
            _ => { callsWhenCompacting = probeCalls; return Answer("<summary>folded</summary>"); },
            _ => Answer("Done!"));
        var (loop, session) = MakeLoop(llm, Ctx(65536));
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"user {i} " + new string('u', 200) });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"assistant {i}" });
        }
        loop.LiveContextProbe = (_, _, _) =>
        {
            probeCalls++;
            return Task.FromResult<int?>(probeCalls == 1 ? 65536 : 16384);
        };

        await loop.RunTurnAsync("go", null, CancellationToken.None);

        callsWhenCompacting.Should().BeGreaterThanOrEqualTo(2, "the overflow retry re-measures before it compacts");
        session.EffectiveContext!.Size.Should().Be(16384);
        session.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content == "Done!");
    }

    [Fact]
    public async Task Loop_ExplicitCap_WinsOverTheLiveProbe()
    {
        var llm = new ScriptedLlm(_ => Answer("ok"));
        var (loop, session) = MakeLoop(llm, Ctx(32768, ContextSizeSource.Configured), explicitCap: 32768);
        loop.LiveContextProbe = Seq(262144);

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        session.EffectiveContext!.Size.Should().Be(32768);
    }

    [Fact]
    public async Task ClientRetry_InvokesTheBeforeRetryHook()
    {
        LlmOptions? seen = null;
        var llm = new ScriptedLlm(o => { seen = o; return Answer("ok"); });
        var (loop, _) = MakeLoop(llm, Ctx(32768));

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        seen!.BeforeRetry.Should().NotBeNull("client-level retries re-measure the window too");
    }

    private static (ConversationLoop, SessionState) MakeLoop(ILlmClient llm, EffectiveContext ctx, int? explicitCap = null)
    {
        var session = new SessionState { EffectiveContext = ctx };
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var config = new AppConfig();
        config.Llm.ContextSize = explicitCap ?? ctx.Size;
        config.Llm.ContextSizeExplicit = explicitCap is not null;
        config.Llm.ContextSizeSource = ctx.Source;
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(), new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session);
        return (loop, session);
    }

    private static List<StreamChunk> Answer(string text) =>
    [
        new StreamChunk { TextDelta = text, IsComplete = false },
        new StreamChunk { IsComplete = true, Usage = new UsageInfo { PromptTokens = 100, CompletionTokens = 5 } },
    ];

    private sealed class ScriptedLlm(params Func<LlmOptions, List<StreamChunk>>[] rounds) : ILlmClient
    {
        private int _i;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var round = _i < rounds.Length ? rounds[_i] : (_ => Answer(""));
            _i++;
            foreach (var chunk in round(options))
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }
}
