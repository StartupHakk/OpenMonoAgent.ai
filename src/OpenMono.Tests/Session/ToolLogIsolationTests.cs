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
/// The operator tool log is write-only for humans: its files and lines must never reach the
/// model — not in requests, not in compaction or checkpoint summary input, not in the
/// artifact listing the model can page through.
/// </summary>
public class ToolLogIsolationTests : IDisposable
{
    private static readonly string FakeSecret = "ghp_" + new string('c', 20) + new string('D', 16);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-tooliso-{Guid.NewGuid():N}");
    private readonly string _marker = $"MARKER-{Guid.NewGuid():N}";

    public ToolLogIsolationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<(RecordingLlm Llm, SessionState Session, ArtifactStore Store, string DataDir)> RunTurn(bool logging)
    {
        var data = Path.Combine(_dir, logging ? "on" : "off");
        var config = new AppConfig { WorkingDirectory = _dir, DataDirectory = data };
        config.Logging.ToolResults.Enabled = logging;
        var tools = new ToolRegistry();
        tools.Register(new MarkerTool($"{_marker} {FakeSecret}"));
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var store = new ArtifactStore("iso-sess", data);
        var llm = new RecordingLlm(
            [new StreamChunk { ToolCallDelta = new ToolCall { Id = "m1", Name = "Marker", Arguments = "{}" } }, new StreamChunk { IsComplete = true }],
            [new StreamChunk { TextDelta = "ok" }, new StreamChunk { IsComplete = true }]);
        var renderer = new TerminalRenderer();
        var loop = new ConversationLoop(llm, tools, new PermissionEngine(config, renderer, renderer),
            renderer, renderer, renderer, config, session, artifactStore: store);

        await loop.RunTurnAsync("run the marker tool", null, CancellationToken.None);
        return (llm, session, store, data);
    }

    private static void AssertClean(string text, string where)
    {
        text.Should().NotContain("[OMA_TOOLRESULT]", where);
        text.Should().NotContain("[OMA_TOOLCALL]", where);
        text.Should().NotContain(ToolResultLog.DirectoryName, where);
    }

    [Fact]
    public async Task ToolLog_RecordsTheResult_ButNothingOfItReachesTheModel()
    {
        var on = await RunTurn(logging: true);
        var off = await RunTurn(logging: false);

        // (a) the tool-log file holds the marker, redacted.
        var file = Path.Combine(on.Store.ArtifactDirectory, ToolResultLog.DirectoryName, "m1.txt");
        File.Exists(file).Should().BeTrue();
        var logged = File.ReadAllText(file);
        logged.Should().Contain(_marker).And.NotContain(FakeSecret);
        Directory.Exists(Path.Combine(off.Store.ArtifactDirectory, ToolResultLog.DirectoryName)).Should().BeFalse();

        // (b) the follow-up request carries the tool result exactly as without logging.
        on.Llm.Requests.Should().HaveCount(2);
        off.Llm.Requests.Should().HaveCount(2);
        var onSecond = on.Llm.Requests[1].Select(m => (m.Role, m.Content, m.ToolCallId)).ToList();
        var offSecond = off.Llm.Requests[1].Select(m => (m.Role, m.Content, m.ToolCallId)).ToList();
        onSecond.Should().Equal(offSecond);
        onSecond.Should().Contain(m => m.Role == MessageRole.Tool && m.Content!.Contains(_marker));

        // (c) no request, no session message, no checkpoint/compaction summary input mentions the log.
        foreach (var request in on.Llm.Requests)
            foreach (var m in request)
                AssertClean(m.Content ?? "", "model request");
        foreach (var m in on.Session.Messages)
            AssertClean(m.Content ?? "", "session history");

        foreach (var m in Checkpointer.BuildSummaryRequest(on.Session.Messages.ToList(), earlierSummary: null))
            AssertClean(m.Content ?? "", "checkpoint summary input");

        for (var i = 0; i < 12; i++)
        {
            on.Session.AddMessage(new Message { Role = MessageRole.User, Content = $"filler question {i} " + new string('q', 400) });
            on.Session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"filler answer {i} " + new string('a', 400) });
        }
        var summarizer = new RecordingLlm([new StreamChunk { TextDelta = "summary" }, new StreamChunk { IsComplete = true }]);
        await new Compactor(summarizer, () => 8192).CompactAsync(on.Session, ct: CancellationToken.None);
        summarizer.Requests.Should().NotBeEmpty("compaction must have run to check its input");
        summarizer.Requests.SelectMany(r => r).Should().Contain(m => (m.Content ?? "").Contains(_marker),
            "the tool result itself is part of what gets summarized");
        foreach (var m in summarizer.Requests.SelectMany(r => r))
            AssertClean(m.Content ?? "", "compaction summary input");

        // (d) the artifact listing / ReadOutput lookup the model uses never sees tool-log files.
        on.Store.ListArtifacts().Should().OnlyContain(a => !a.Path.Contains(ToolResultLog.DirectoryName));
        ArtifactStore.ResolveArtifactPath(on.DataDir, "iso-sess", "m1").Should().BeNull();
    }

    private sealed class MarkerTool(string output) : ITool
    {
        public string Name => "Marker";
        public string Description => "returns a marker";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => Task.FromResult(ToolResult.Success(output));
    }

    private sealed class RecordingLlm(params List<StreamChunk>[] rounds) : ILlmClient
    {
        private int _round;
        public List<List<Message>> Requests { get; } = [];

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Requests.Add(messages.ToList());
            var chunks = _round < rounds.Length ? rounds[_round] : rounds[^1];
            _round++;
            foreach (var c in chunks) yield return c;
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
