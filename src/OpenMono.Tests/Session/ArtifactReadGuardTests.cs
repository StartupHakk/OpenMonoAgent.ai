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
/// ReadOutput retried with made-up artifact ids never repeats a tool+args signature, so the doom-loop
/// detector stays silent. <see cref="ArtifactReadGuard"/> counts the failures themselves and steers,
/// then ends the turn.
/// </summary>
public class ArtifactReadGuardTests : IDisposable
{
    private readonly string _tempDir;

    public ArtifactReadGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-artifact-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static ToolCall Call(string name, string id = "c") => new() { Id = id, Name = name, Arguments = "{}" };
    private static ToolResult NotFound() => ToolResult.Failure("nope", ToolEndCodes.ArtifactNotFound);

    [Fact]
    public void FailuresEscalate_NudgeThenStrongThenFinish_EachReportedOnce()
    {
        var guard = new ArtifactReadGuard();
        var actions = new List<ArtifactReadAction>();
        for (var i = 0; i < 8; i++)
            actions.Add(guard.OnBatch([Call("ReadOutput")], [NotFound()]));

        actions.Should().Equal(
            ArtifactReadAction.None, ArtifactReadAction.Nudge, ArtifactReadAction.None,
            ArtifactReadAction.StrongNudge, ArtifactReadAction.None, ArtifactReadAction.None,
            ArtifactReadAction.Finish, ArtifactReadAction.None);
    }

    [Fact]
    public void OtherToolsInBetween_DoNotResetTheCount()
    {
        var guard = new ArtifactReadGuard();
        guard.OnBatch([Call("ReadOutput")], [NotFound()]);
        guard.OnBatch([Call("ListDirectory")], [ToolResult.Success("ok")]);
        guard.OnBatch([Call("Bash")], [ToolResult.Error("Exit code: 1")]);
        guard.OnBatch([Call("ReadOutput")], [NotFound()]).Should().Be(ArtifactReadAction.Nudge);
    }

    [Fact]
    public void SuccessfulReadOutput_ResetsTheCount()
    {
        var guard = new ArtifactReadGuard();
        guard.OnBatch([Call("ReadOutput")], [NotFound()]);
        guard.OnBatch([Call("ReadOutput")], [ToolResult.Success("[artifact x: 1 lines]")]);
        guard.Failures.Should().Be(0);
        guard.OnBatch([Call("ReadOutput")], [NotFound()]).Should().Be(ArtifactReadAction.None);
    }

    [Fact]
    public void ParallelBatch_CountsEveryFailure_AndOtherReadOutputErrorsAreIgnored()
    {
        var guard = new ArtifactReadGuard();
        var action = guard.OnBatch(
            [Call("ReadOutput", "a"), Call("ReadOutput", "b"), Call("ReadOutput", "c")],
            [NotFound(), NotFound(), ToolResult.InvalidInput("Invalid regex", "fix")]);
        action.Should().Be(ArtifactReadAction.Nudge);
        guard.Failures.Should().Be(2);
    }

    [Fact]
    public void Reset_ClearsTheCount()
    {
        var guard = new ArtifactReadGuard();
        guard.OnBatch([Call("ReadOutput")], [NotFound()]);
        guard.Reset();
        guard.Failures.Should().Be(0);
    }

    [Fact]
    public async Task Loop_InventedIds_NudgesThenEndsTheTurnWithAReply()
    {
        var config = new AppConfig { DataDirectory = _tempDir, ExploreNudgeAfter = 0, ExploreFinishAfter = 0, PostSuccessFinishAfter = 0 };
        var rounds = new List<List<StreamChunk>?>();
        for (var i = 0; i < 7; i++)
            // Like the live run: each retry is paired with an unrelated, succeeding call, so the
            // consecutive-identical guard and the doom-loop signature never see a repeat.
            rounds.Add([
                new() { ToolCallDelta = new ToolCall { Id = $"r{i}", Name = "ReadOutput", Arguments = $"{{\"id\":\"bash_2026120706383{i}_104c104{i}\"}}" }, IsComplete = false },
                new() { ToolCallDelta = new ToolCall { Id = $"l{i}", Name = "ListDirectory", Arguments = $"{{\"path\":\"/workspace/src/d{i}\"}}" }, IsComplete = false },
                new() { IsComplete = true },
            ]);
        rounds.Add(TextRound("I stopped: there is nothing to read."));
        rounds.Add(TextRound("should not be reached"));

        var llm = new FakeLlmClient(rounds);
        var tools = new ToolRegistry();
        tools.Register(new ReadOutputTool());
        tools.Register(new ListTool());
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        var journal = new TurnJournal(Path.Combine(_tempDir, "j.journal.jsonl"));
        var loop = new ConversationLoop(llm, tools, permissions, renderer, renderer, renderer, config, session, journal: journal);

        await loop.RunTurnAsync("look at the output", null, CancellationToken.None);

        var notes = session.Messages.Where(m => m.Role == MessageRole.User && m.Content != null && m.Content.StartsWith("[System: ReadOutput")).Select(m => m.Content!).ToList();
        notes.Should().HaveCount(3);
        notes[0].Should().Contain("failed 2 times");
        notes[1].Should().Contain("Stop calling ReadOutput");
        notes[2].Should().Contain("artifact_read_loop");
        session.Messages.Count(m => m.Role == MessageRole.Tool && m.ToolName == "ReadOutput").Should().Be(7);
        session.Messages.Where(m => m.Role == MessageRole.Tool && m.ToolName == "ReadOutput").Should().OnlyContain(m =>
            m.IsError && m.Content!.Contains("no saved artifacts at all"));
        journal.Events.OfType<TurnFinished>().Last().FinishReason.Should().Be("artifact_read_loop");
        session.Messages.Last().Content.Should().Contain("nothing to read");
    }

    [Fact]
    public void StopFallback_NamesTheReason()
    {
        ConversationLoop.GuardStopFallback("artifact_read_loop", null).Should().Contain("ReadOutput kept being called");
    }

    private static List<StreamChunk> TextRound(string text) =>
    [
        new() { TextDelta = text, IsComplete = false },
        new() { IsComplete = true },
    ];

    private static List<StreamChunk> Round(string id, string tool, string args) =>
    [
        new() { ToolCallDelta = new ToolCall { Id = id, Name = tool, Arguments = args }, IsComplete = false },
        new() { IsComplete = true },
    ];

    private sealed class ListTool : ITool
    {
        public string Name => "ListDirectory";
        public string Description => "stub";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success("entries: " + Guid.NewGuid().ToString("N")));
    }

    private sealed class FakeLlmClient(List<List<StreamChunk>?> rounds) : ILlmClient
    {
        private int _i;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var chunks = _i < rounds.Count ? rounds[_i] : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _i++;
            foreach (var chunk in chunks!)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }
}
