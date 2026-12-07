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
/// A spilled tool output must stay readable with ReadOutput for the whole session: across
/// checkpoints (rolling, so the id has to be carried forward), across compaction, and after the
/// session id changes (/clear), and the summary must keep naming it.
/// </summary>
public class ArtifactSurvivesSummaryTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"openmono-artifact-survive-{Guid.NewGuid():N}");
    private readonly SessionState _session = SessionManager.CreateSession();

    public ArtifactSurvivesSummaryTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private ToolContext Context() => new()
    {
        ToolRegistry = new ToolRegistry(),
        Session = _session,
        Permissions = new PermissionEngine(new AppConfig(), new TerminalRenderer(), new TerminalRenderer()),
        Config = new AppConfig { DataDirectory = _dataDir },
        WorkingDirectory = _dataDir,
        WriteOutput = _ => { },
        AskUser = (_, _) => Task.FromResult(""),
    };

    private static JsonElement Input(object o) => JsonSerializer.SerializeToElement(o);

    private (string Id, string Preview) Spill(ArtifactStore store, string toolName = "FileRead")
    {
        var content = string.Concat(Enumerable.Range(1, 800).Select(i => $"design line {i} {new string('d', 40)}\n"));
        var result = store.PersistAndReplace(ToolResult.Success(content), toolName);
        return (result.Artifacts.Single().Id, result.ModelPreview);
    }

    private void AddSpilledTurn(string preview)
    {
        _session.AddMessage(new Message { Role = MessageRole.User, Content = "read the design doc" });
        _session.AddMessage(new Message
        {
            Role = MessageRole.Assistant,
            ToolCalls = [new ToolCall { Id = "read1", Name = "FileRead", Arguments = "{}" }],
        });
        _session.AddMessage(new Message { Role = MessageRole.Tool, ToolCallId = "read1", ToolName = "FileRead", Content = preview });
        _session.AddMessage(new Message { Role = MessageRole.Assistant, Content = "read it " + new string('x', 6000) });
    }

    private void AddFillerTurns(int count, int round)
    {
        for (var i = 0; i < count; i++)
        {
            _session.AddMessage(new Message { Role = MessageRole.User, Content = $"filler {round}.{i}" });
            _session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"ok {round}.{i} {new string('y', 6000)}" });
        }
    }

    [Fact]
    public async Task Checkpoints_KeepArtifactReadableAndNamedInEverySummary()
    {
        using var store = ArtifactStore.ForSession(_session, _dataDir);
        var (id, preview) = Spill(store);
        _session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        AddSpilledTurn(preview);
        AddFillerTurns(8, 1);

        var cp = new Checkpointer(new PlainSummaryLlm(), contextSizeProvider: () => 20_000);
        var first = await cp.CreateCheckpointAsync(_session, CancellationToken.None);

        first.MessagesCompressed.Should().BeGreaterThan(0);
        first.Summary.Should().Contain(SummarySafety.SavedOutputsHeading).And.Contain(id,
            "the summary text is all the model keeps of the folded tool result, and it never names the id itself");

        // A second, rolling checkpoint folds turns that never mentioned the artifact: the id must be
        // carried over from the earlier summary.
        AddFillerTurns(8, 2);
        var second = await cp.CreateCheckpointAsync(_session, CancellationToken.None);
        second.MergedPrevious.Should().BeTrue();
        second.Summary.Should().Contain(id);
        second.Summary.Split(id).Length.Should().Be(2, "listed once, not duplicated by merging");

        var read = await new ReadOutputTool().ExecuteAsync(Input(new { id, offset = 700, limit = 5 }), Context(), CancellationToken.None);
        read.IsError.Should().BeFalse(read.Content);
        read.Content.Should().Contain("[artifact " + id + ": 800 lines; showing 700-704]");
        read.Content.Should().Contain("700\tdesign line 700");
    }

    [Fact]
    public async Task Compaction_KeepsArtifactNamedAndReadable()
    {
        using var store = ArtifactStore.ForSession(_session, _dataDir);
        var (id, preview) = Spill(store, "Bash");
        _session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        AddSpilledTurn(preview);
        AddFillerTurns(6, 1);

        var compactor = new Compactor(new PlainSummaryLlm(), contextSizeProvider: () => 100_000);
        var (compacted, _) = await compactor.CompactAsync(_session);

        compacted.Messages.Should().Contain(m => m.Content != null && m.Content.Contains(SummarySafety.SavedOutputsHeading) && m.Content.Contains(id));

        // The compacted session is a new SessionState with a new id; the artifact belongs to the
        // original session and must still resolve for it.
        var read = await new ReadOutputTool().ExecuteAsync(Input(new { id, limit = 2 }), Context(), CancellationToken.None);
        read.IsError.Should().BeFalse(read.Content);
        read.Content.Should().Contain("1\tdesign line 1");
    }

    [Fact]
    public async Task ArtifactStore_FollowsSessionIdChange_SoReadOutputFindsNewSpills()
    {
        using var store = ArtifactStore.ForSession(_session, _dataDir);
        var before = _session.Id;

        // /clear gives the live session a fresh id.
        _session.Id = "sess_after_clear";
        var (id, _) = Spill(store);

        File.Exists(Path.Combine(_dataDir, "artifacts", "sess_after_clear", id + ".txt")).Should().BeTrue();
        File.Exists(Path.Combine(_dataDir, "artifacts", before, id + ".txt")).Should().BeFalse();

        var read = await new ReadOutputTool().ExecuteAsync(Input(new { id, limit = 1 }), Context(), CancellationToken.None);
        read.IsError.Should().BeFalse(read.Content);
    }

    [Fact]
    public void WithArtifactIds_ListsSpilledIdsOnly_AndDedupes()
    {
        var real = "fileread_20261207070412_8a563c0a";
        var msgs = new List<Message>
        {
            new() { Role = MessageRole.Tool, Content = $"[output truncated: 9 bytes; full output saved as artifact {real} at /x.txt]\nbody" },
            new() { Role = MessageRole.Tool, Content = $"[Tool result evicted — was 5 chars from Bash; artifact {real}, use ReadOutput]" },
            new() { Role = MessageRole.Tool, Content = "plain output mentioning fileread_20261207070999_deadbeef but no artifact header" },
            new() { Role = MessageRole.Assistant, Content = "I will read artifact bash_20261207070000_11111111" },
        };

        var result = SummarySafety.WithArtifactIds("Summary:\nthings", msgs);

        result.Should().EndWith($"{SummarySafety.SavedOutputsHeading} {real}");
        result.Should().NotContain("deadbeef").And.NotContain("11111111");
    }

    [Fact]
    public void WithArtifactIds_NoArtifacts_LeavesSummaryUntouched()
    {
        SummarySafety.WithArtifactIds("Summary:\nthings", [new Message { Role = MessageRole.Tool, Content = "ok" }])
            .Should().Be("Summary:\nthings");
    }

    [Fact]
    public void WithArtifactIds_ReplacesModelEchoedList_AndKeepsOnlyNewest30()
    {
        var ids = Enumerable.Range(0, 35).Select(i => $"bash_20261207070000_{i:x8}").ToList();
        var msgs = ids.Select(id => new Message { Role = MessageRole.Tool, Content = $"saved as artifact {id} at /p" }).ToList();
        var summary = $"Summary:\nstuff\n{SummarySafety.SavedOutputsHeading} bash_20261207070000_00000000 (model copy)";

        var result = SummarySafety.WithArtifactIds(summary, msgs);

        result.Split(SummarySafety.SavedOutputsHeading).Length.Should().Be(2, "one list at the end");
        result.Should().Contain(ids[34]).And.Contain(ids[5]).And.NotContain(ids[4]);
        result.Should().NotContain("model copy");
    }

    private sealed class PlainSummaryLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? toolDefs, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new StreamChunk { TextDelta = "<summary>Read the design doc and kept going.</summary>", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() { }
    }
}
