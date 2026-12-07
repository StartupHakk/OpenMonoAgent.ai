using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Tools;

public class ReadOutputToolTests : IDisposable
{
    private readonly string _dataDir;
    private readonly string _sessionId;
    private readonly ReadOutputTool _tool;
    private readonly ToolContext _context;

    public ReadOutputToolTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"openmono-readoutput-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _sessionId = "s_rotest";
        _tool = new ReadOutputTool();
        _context = CreateContext(_dataDir, _sessionId);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private static ToolContext CreateContext(string dataDir, string sessionId) => new()
    {
        ToolRegistry = new ToolRegistry(),
        Session = new SessionState { Id = sessionId },
        Permissions = new PermissionEngine(new AppConfig(), new TerminalRenderer(), new TerminalRenderer()),
        Config = new AppConfig { DataDirectory = dataDir },
        WorkingDirectory = dataDir,
        WriteOutput = _ => { },
        AskUser = (_, _) => Task.FromResult(""),
    };

    // Persists via ArtifactStore (which only writes when the preview exceeds the
    // threshold) and returns the artifact id. Contents below are sized > 16 KB.
    private string PersistId(string content)
    {
        using var store = new ArtifactStore(_sessionId, _dataDir);
        content.Length.Should().BeGreaterThan(store.LargeOutputThreshold, "test output must trigger persistence");
        var result = store.PersistAndReplace(ToolResult.Success(content), "Bash");
        return result.Artifacts.Single().Id;
    }

    private static JsonElement Input(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task PageMiddle_ReturnsNumberedWindowWithHeaderAndFooter()
    {
        var content = string.Concat(Enumerable.Range(1, 2000).Select(i => $"line {i}\n"));
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 401, limit = 50 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Should().Contain($"[artifact {id}: 2000 lines; showing 401-450]");
        res.Content.Should().Contain("401\tline 401\n");
        res.Content.Should().Contain("450\tline 450\n");
        res.Content.Should().NotContain("400\tline 400");
        res.Content.Should().NotContain("451\tline 451");
        res.Content.Should().Contain("[next: offset=451]");
    }

    [Fact]
    public async Task PagePastEnd_ReportsOutOfRange()
    {
        var content = string.Concat(Enumerable.Range(1, 5000).Select(i => $"x{i}\n"));
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 99999, limit = 50 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Should().Contain("5000 lines");
        res.Content.Should().Contain("past the end");
    }

    [Fact]
    public async Task PagePastEnd_NamesTotalAndValidRange()
    {
        var id = PersistId(string.Concat(Enumerable.Range(1, 5000).Select(i => $"x{i}\n")));

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 270 + 5000 }), _context, CancellationToken.None);

        res.Content.Should().Contain("offset 5270 is past the end").And.Contain("5000 lines").And.Contain("valid offsets 1-5000");
    }

    [Theory]
    [InlineData("offset", 0)]
    [InlineData("offset", -3)]
    [InlineData("limit", 0)]
    public async Task NonPositiveOffsetOrLimit_IsAnExplainedError(string name, int value)
    {
        var id = PersistId(string.Concat(Enumerable.Range(1, 5000).Select(i => $"x{i}\n")));
        var args = new Dictionary<string, object> { ["id"] = id, [name] = value };

        var res = await _tool.ExecuteAsync(Input(args), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Content.Should().Contain($"{name} must be a whole number of at least 1");
    }

    [Fact]
    public async Task FractionalOffset_IsAnExplainedErrorNotACrash()
    {
        var id = PersistId(string.Concat(Enumerable.Range(1, 5000).Select(i => $"x{i}\n")));

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 2.5 }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Content.Should().Contain("offset must be a whole number");
    }

    [Fact]
    public async Task LimitAboveMax_IsCappedAndSaysSo()
    {
        var id = PersistId(string.Concat(Enumerable.Range(1, 5000).Select(i => $"x{i}\n")));

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 1, limit = 5000 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Should().Contain("[limit capped at 1000]");
    }

    [Fact]
    public async Task Pattern_FindsLastLineMarkerWithCorrectLineNumber()
    {
        var sb = new StringBuilder();
        for (var i = 1; i <= 5000; i++)
            sb.Append("noise ").Append(i).Append('\n');
        sb.Append("FATAL: last-line-error");
        var content = sb.ToString();
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, pattern = "last-line-error" }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        // 5000 trailing-newline noise lines, then the marker line is line 5001.
        res.Content.Should().MatchRegex(@"(^|\n)5001\tFATAL: last-line-error");
        res.Content.Should().Contain($"[artifact {id}: 1 matching lines; showing 1-1]");
    }

    [Fact]
    public async Task InvalidId_PathTraversal_Rejected()
    {
        var res = await _tool.ExecuteAsync(Input(new { id = "../etc" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Class.Should().Be(ResultClass.InvalidInput);
    }

    [Fact]
    public async Task UnknownId_NoArtifactsSaved_SaysOutputWasAlreadyInline_WithErrorCode()
    {
        var res = await _tool.ExecuteAsync(Input(new { id = "bash_20261207063837_104c1048" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.ErrorCode.Should().Be(ToolEndCodes.ArtifactNotFound);
        res.Content.Should().Contain("No artifact 'bash_20261207063837_104c1048' exists in this session");
        res.Content.Should().Contain("no saved artifacts at all");
        res.Content.Should().Contain("returned in full inline");
        res.Content.Should().Contain("tail -n 50 <log path>");
        res.Content.Should().Contain("FileRead");
        ToolEndInfo.FromResult(res).ErrorCode.Should().Be("artifact_not_found");
    }

    [Fact]
    public async Task UnknownId_WithSavedArtifacts_ListsTheValidIds()
    {
        var realId = PersistId(string.Concat(Enumerable.Range(1, 2000).Select(i => $"line {i}\n")));

        var res = await _tool.ExecuteAsync(Input(new { id = "bash_20261207063837_104c1048" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.ErrorCode.Should().Be(ToolEndCodes.ArtifactNotFound);
        res.Content.Should().Contain("Valid artifact ids for this session");
        res.Content.Should().Contain(realId);
        res.Content.Should().NotContain("no saved artifacts at all");
    }

    [Fact]
    public async Task UnknownId_ListsOnlyThisSessionsArtifacts_AndCapsTheList()
    {
        using (var other = new ArtifactStore("s_other", _dataDir))
            other.PersistAndReplace(ToolResult.Success(new string('x', 20_000)), "Bash");
        for (var i = 0; i < 12; i++)
            PersistId(new string((char)('a' + i), 20_000) + "\n");

        var res = await _tool.ExecuteAsync(Input(new { id = "bash_20261207063837_104c1048" }), _context, CancellationToken.None);

        ArtifactStore.ListArtifacts(_dataDir, _sessionId).Should().HaveCount(12);
        ArtifactStore.ListArtifacts(_dataDir, "s_other").Should().HaveCount(1);
        res.Content.Should().Contain("(+2 older)");
    }

    [Fact]
    public void Description_DoesNotInviteGuessedIds()
    {
        _tool.Description.Should().Contain("never a file path, a process id, or a background-job log");
        _tool.Description.Should().Contain("tail -n 50");
        JsonSerializer.Serialize(_tool.InputSchema).Should().NotContain("20260101120000");
    }

    [Fact]
    public async Task UnknownId_Rejected()
    {
        var res = await _tool.ExecuteAsync(Input(new { id = "nope_00000000000000_zzzzzzzz" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Class.Should().Be(ResultClass.InvalidInput);
    }

    [Fact]
    public async Task VeryLongLines_OutputCapRespected()
    {
        var content = string.Concat(Enumerable.Repeat(new string('q', 20_000) + "\n", 20));
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 1, limit = 1000 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Length.Should().BeLessThan(16_000 + 512);
        res.Content.Should().Contain("capped at");
    }

    [Fact]
    public async Task BadRegex_Rejected()
    {
        var content = string.Concat(Enumerable.Range(1, 4000).Select(i => $"a{i}\n"));
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, pattern = "([unclosed" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Class.Should().Be(ResultClass.InvalidInput);
    }

    [Fact]
    public async Task NoGapAfterCap_ShortLineAfterLongLineIsNotShown()
    {
        // line1 fits, line2 is oversized (triggers cap, body non-empty so it is skipped),
        // line3 is short — the old code would append it, leaving a gap at line2.
        var content =
            new string('a', 50) + "\n" +
            new string('b', 17_000) + "\n" +
            "SHORTTAIL\n";
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 1, limit = 1000 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Should().Contain("\taaaaaaa");       // line1 shown
        res.Content.Should().NotContain("SHORTTAIL");    // line3 must be skipped (no gap)
        res.Content.Should().Contain("capped at");
        res.Content.Should().Contain("continue with offset=2");
    }

    [Fact]
    public async Task SingleOversizedLine_CutWithMarkerAndAdvanceOffset()
    {
        var content = new string('c', 50_000) + "\n";
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, offset = 1, limit = 1000 }), _context, CancellationToken.None);

        res.IsError.Should().BeFalse();
        res.Content.Length.Should().BeLessThan(16_000 + 512);
        res.Content.Should().Contain("…[line cut,");
        res.Content.Should().Contain("continue with offset=2");
        // Must not loop forever on the same offset.
        res.Content.Should().NotContain("offset=1]");
    }

    [Fact]
    public async Task RegexMatchTimeout_HandledAsError()
    {
        // Catastrophic backtracking pattern against an "aaa…b" first line.
        var catastrophic = new string('a', 30) + "b";
        var padding = string.Concat(Enumerable.Repeat("pad line\n", 2000));
        var content = catastrophic + "\n" + padding;
        var id = PersistId(content);

        var res = await _tool.ExecuteAsync(Input(new { id, pattern = "(a+)+$" }), _context, CancellationToken.None);

        res.IsError.Should().BeTrue();
        res.Content.Should().Contain("timed out");
    }
}
