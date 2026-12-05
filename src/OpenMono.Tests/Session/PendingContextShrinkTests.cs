using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

/// <summary>
/// The pre-turn pending-context-shrink marker written by
/// <c>SessionSettings.ApplyBackendModelAsync</c>: the conversation loop
/// consumes it once (after the checkpoint/compaction triggers re-ran against the
/// new window) so the fold decision happens exactly once per backend switch.
/// </summary>
public class PendingContextShrinkTests
{
    [Fact]
    public async Task RunTurn_ConsumesPendingShrinkMarker()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "ok", IsComplete = false },
            new StreamChunk { IsComplete = true },
        ]);
        var session = new SessionState();
        session.EffectiveContext = new EffectiveContext(
            4096, ContextSizeSource.Server, "http://x", "small-model", null, null, DateTime.UtcNow);
        session.Meta.PendingContextShrink = true;

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, new ToolRegistry(),
            new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        session.Meta.PendingContextShrink.Should().BeNull();
    }

    [Fact]
    public async Task LoadedSession_OnSmallerWindow_FoldsBeforeTheFirstRequest()
    {
        var llm = new RecordingLlm();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        for (var i = 0; i < 20; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"q{i} " + new string('q', 400) });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"a{i} " + new string('a', 400) });
        }
        // As loaded from disk: last ran with a 32k window, not reconciled in this process yet.
        session.Meta.PersistedContextSize = 32768;
        session.Meta.WindowReconcilePending = true;
        var settings = new SessionSettings(session, "tui");
        session.Settings = settings;

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        config.Llm.ContextSize = 8192;
        config.Llm.ContextSizeSource = ContextSizeSource.Configured;
        var loop = new ConversationLoop(llm, new ToolRegistry(),
            new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("next", null, CancellationToken.None);

        session.Meta.WindowReconcilePending.Should().BeFalse();
        session.EffectiveContext!.Size.Should().Be(8192);
        llm.Requests.Should().HaveCountGreaterThanOrEqualTo(2);
        llm.Requests[0][0].Content.Should().Contain("create a detailed summary",
            "the history is folded (checkpoint/compaction) before the first model request");
        session.Meta.PendingContextShrink.Should().BeNull("the loop consumed the marker the reconcile set");
    }

    [Fact]
    public async Task ResumedSession_FreshServerWindow_DrivesTheFold_NotTheStartupOrStoredValue()
    {
        var llm = new RecordingLlm();
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        for (var i = 0; i < 20; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"q{i} " + new string('q', 400) });
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"a{i} " + new string('a', 400) });
        }
        // As loaded from disk: last ran with a 32k window.
        session.Meta.PersistedContextSize = 32768;
        session.Meta.WindowReconcilePending = true;
        session.Settings = new SessionSettings(session, "acp");

        // The process-wide value (startup detection / config) is large and stale.
        var config = new AppConfig();
        config.Llm.ContextSize = 131072;
        config.Llm.ContextSizeSource = ContextSizeSource.Server;

        // Resume-time sync measures the backend again: it now serves 8k.
        await OpenMono.Acp.SessionBackendSync.SyncAsync(
            session, config, backends: null, CancellationToken.None,
            probeProps: (_, _, _) => Task.FromResult<OpenMono.Utils.ServerReasoningInfo?>(
                new OpenMono.Utils.ServerReasoningInfo { ContextWindow = 8192 }),
            probeModels: (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]));
        session.ContextSizeOr(config.Llm.ContextSize).Should().Be(8192);

        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, new ToolRegistry(),
            new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("next", null, CancellationToken.None);

        session.EffectiveContext!.Size.Should().Be(8192, "the measured window stays the live value");
        session.Meta.WindowReconcilePending.Should().BeFalse();
        llm.Requests[0][0].Content.Should().Contain("create a detailed summary",
            "the history no longer fits the measured window, so it is folded before the first request");
    }

    private sealed class RecordingLlm : ILlmClient
    {
        public readonly List<List<Message>> Requests = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(messages.ToList());
            yield return new StreamChunk { TextDelta = "<summary>folded</summary>", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task RunTurn_NoMarker_StaysUnset()
    {
        var llm = new FakeLlmClient([
            new StreamChunk { TextDelta = "ok", IsComplete = false },
            new StreamChunk { IsComplete = true },
        ]);
        var session = new SessionState();

        var renderer = new TerminalRenderer();
        var config = new AppConfig();
        var loop = new ConversationLoop(llm, new ToolRegistry(),
            new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("hi", null, CancellationToken.None);

        session.Meta.PendingContextShrink.Should().BeNull();
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<StreamChunk> _chunks;

        public FakeLlmClient(List<StreamChunk> chunks) => _chunks = chunks;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var chunk in _chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }
}
