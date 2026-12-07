using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

public class SessionArchiveTests : IDisposable
{
    private const string ArtifactId = "fileread_20261207120000_0123abcd";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-archive-test-{Guid.NewGuid():N}");
    private readonly AppConfig _config;

    public SessionArchiveTests()
    {
        Directory.CreateDirectory(_dir);
        _config = new AppConfig { DataDirectory = _dir };
        _config.Llm.ContextSize = 100_000;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Compaction_ArchivesEveryRemovedMessage_AndItsCheckpoints()
    {
        var session = LongSession();
        var original = session.Messages.ToList();
        var loop = Loop(session);

        await loop.RunManualCompactionAsync(null, CancellationToken.None);

        var entry = session.PendingArchive.Should().ContainSingle().Subject;
        entry.Reason.Should().Be("manual");
        entry.Checkpoints.Select(c => c.Id).Should().Equal("a", "b");
        entry.ArtifactIds.Should().Contain(ArtifactId);
        entry.MessagesBefore.Should().Be(original.Count);
        entry.MessagesAfter.Should().Be(session.Messages.Count);
        entry.Messages.Select(m => m.Index).Should().BeInAscendingOrder();
        // Nothing is lost: every original message is either still live or archived.
        foreach (var m in original)
            (session.Messages.Any(x => ReferenceEquals(x, m)) || entry.Messages.Any(a => ReferenceEquals(a.Message, m)))
                .Should().BeTrue($"'{m.Content}' must survive the compaction");
        entry.Messages.Should().Contain(a => a.Message.Content == "request 0");
    }

    [Fact]
    public async Task Save_WritesTheArchiveNextToTheSession_AndReplayKeepsTheSummaryBubbles()
    {
        var session = LongSession();
        var manager = new SessionManager(_config);
        await manager.SaveAsync(session, CancellationToken.None);
        await Loop(session).RunManualCompactionAsync(null, CancellationToken.None);
        var removed = session.PendingArchive.Single().Messages;

        await manager.SaveAsync(session, CancellationToken.None);

        session.PendingArchive.Should().BeEmpty();
        var path = manager.ArchivePath(session);
        Path.GetFileName(path).Should().Be($"{session.StartedAt:yyyy-MM-dd}_{session.Id}.archive.jsonl");
        File.Exists(Path.Combine(Path.GetDirectoryName(path)!, $"{session.StartedAt:yyyy-MM-dd}_{session.Id}.jsonl")).Should().BeTrue();

        var archive = await manager.LoadArchiveAsync(session.Id, CancellationToken.None);
        var c = archive.Should().ContainSingle().Subject;
        c.Number.Should().Be(1);
        c.Entry.Messages.Select(m => m.Message.Content).Should().Equal(removed.Select(m => m.Message.Content));
        c.Entry.Messages.Select(m => m.Index).Should().Equal(removed.Select(m => m.Index));
        c.Entry.Checkpoints.Should().HaveCount(2);
        c.Entry.ArtifactIds.Should().Contain(ArtifactId);

        var reloaded = await manager.LoadAsync(session.Id, CancellationToken.None);
        reloaded!.Messages.Should().Contain(m => m.Role == MessageRole.User && m.Content!.StartsWith("[Conversation summary"));
        reloaded.Messages.Should().Contain(m => m.Role == MessageRole.Assistant && m.Content!.StartsWith("Understood."));
    }

    [Fact]
    public async Task Archive_IsAppendOnly_AndNumbersCompactions()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "hi" });
        var manager = new SessionManager(_config);
        session.PendingArchive.Add(new CompactionArchiveEntry { Reason = "auto", Messages = [new ArchivedMessage(1, new Message { Role = MessageRole.User, Content = "first" })] });
        await manager.SaveAsync(session, CancellationToken.None);
        var firstBytes = await File.ReadAllBytesAsync(manager.ArchivePath(session));

        session.PendingArchive.Add(new CompactionArchiveEntry { Reason = "manual", Messages = [new ArchivedMessage(3, new Message { Role = MessageRole.User, Content = "second" })] });
        await manager.SaveAsync(session, CancellationToken.None);

        var bytes = await File.ReadAllBytesAsync(manager.ArchivePath(session));
        bytes.Take(firstBytes.Length).Should().Equal(firstBytes, "earlier archive lines are never rewritten");
        var archive = await manager.LoadArchiveAsync(session.Id, CancellationToken.None);
        archive.Select(a => a.Number).Should().Equal(1, 2);
        archive[1].Entry.Messages.Single().Message.Content.Should().Be("second");
        (await File.ReadAllLinesAsync(manager.ArchivePath(session)))[0].Should().StartWith("{\"type\":\"compaction\",\"compaction\":1");
    }

    [Fact]
    public async Task ArchiveCommand_ListsAndExports()
    {
        var session = LongSession();
        await Loop(session).RunManualCompactionAsync(null, CancellationToken.None);
        var renderer = Substitute.For<IRenderer>();
        var context = new CommandContext
        {
            Session = session, ToolRegistry = new ToolRegistry(), CommandRegistry = new CommandRegistry(),
            Config = _config, Renderer = renderer, WorkingDirectory = _dir, Llm = new SummaryLlm(),
        };
        var command = new ArchiveCommand();

        await command.ExecuteAsync([], context, CancellationToken.None);
        renderer.Received().WriteInfo(Arg.Is<string>(s => s.Contains(".archive.jsonl") && s.Contains("#1")));

        var outFile = Path.Combine(_dir, "out", "archive.md");
        await command.ExecuteAsync(["export", "1", "markdown", outFile], context, CancellationToken.None);
        File.ReadAllText(outFile).Should().Contain("request 0");
    }

    [Fact]
    public async Task DeleteSession_RemovesItsArchiveToo()
    {
        var session = SessionManager.CreateSession();
        var manager = new SessionManager(_config);
        session.PendingArchive.Add(new CompactionArchiveEntry { Messages = [new ArchivedMessage(0, new Message { Role = MessageRole.User, Content = "x" })] });
        await manager.SaveAsync(session, CancellationToken.None);
        File.Exists(manager.ArchivePath(session)).Should().BeTrue();

        await manager.DeleteAsync(session.Id, CancellationToken.None);

        File.Exists(manager.ArchivePath(session)).Should().BeFalse();
    }

    private SessionState LongSession()
    {
        var session = SessionManager.CreateSession();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "sys" });
        for (var i = 0; i < 10; i++)
        {
            session.AddMessage(new Message { Role = MessageRole.User, Content = $"request {i}" });
            if (i == 1)
            {
                session.AddMessage(new Message
                {
                    Role = MessageRole.Assistant,
                    ToolCalls = [new ToolCall { Id = "call_big", Name = "FileRead", Arguments = "{\"path\":\"big.log\"}" }],
                });
                session.AddMessage(new Message { Role = MessageRole.Tool, ToolCallId = "call_big", ToolName = "FileRead", Content = $"Output too large; saved as artifact {ArtifactId}. Preview: ..." });
            }
            session.AddMessage(new Message { Role = MessageRole.Assistant, Content = $"reply {i} " + new string('x', 2000) });
        }
        session.Checkpoints.Add(new CheckpointEntry { Id = "a", CreatedAt = DateTime.UtcNow, TurnIndex = 2, CutoffMessageIndex = 5, Summary = "s1" });
        session.Checkpoints.Add(new CheckpointEntry { Id = "b", CreatedAt = DateTime.UtcNow, TurnIndex = 4, CutoffMessageIndex = 9, Summary = "s2" });
        session.CheckpointCutoffIndex = 9;
        return session;
    }

    private ConversationLoop Loop(SessionState session)
    {
        var renderer = new TerminalRenderer();
        return new ConversationLoop(new SummaryLlm(), new ToolRegistry(), new PermissionEngine(_config, renderer, renderer),
            renderer, renderer, renderer, _config, session);
    }

    private sealed class SummaryLlm : ILlmClient
    {
        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new StreamChunk { TextDelta = "<summary>merged summary</summary>" };
            yield return new StreamChunk { IsComplete = true };
        }

        public void Dispose() { }
    }
}
