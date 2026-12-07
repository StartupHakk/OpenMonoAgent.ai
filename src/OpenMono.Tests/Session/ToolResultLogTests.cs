using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

public class ToolResultLogTests : IDisposable
{
    // A fake GitHub token shape the existing secret masking detects; built at runtime.
    private static readonly string FakeSecret = "ghp_" + new string('a', 18) + new string('B', 18);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-toollog-{Guid.NewGuid():N}");
    private readonly List<string> _lines = [];

    public ToolResultLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ToolResultLog NewLog(ToolResultLogSettings? settings = null)
        => new(settings ?? new ToolResultLogSettings(), _dir, _lines.Add);

    private static ToolCall Call(string id, string name = "Bash", string args = "{\"command\":\"ls\"}")
        => new() { Id = id, Name = name, Arguments = args };

    [Fact]
    public void CallAndResultLines_PairById_WithAllFields()
    {
        var log = NewLog();
        var call = Call("call_1");

        log.LogCall(call);
        log.LogResult(call, ToolResult.Success("hello\nworld"), TimeSpan.FromMilliseconds(42));

        _lines.Should().HaveCount(2);
        _lines[0].Should().Be($"[OMA_TOOLCALL] id=call_1 tool=Bash args_bytes={Encoding.UTF8.GetByteCount(call.Arguments)}");
        var r = _lines[1];
        r.Should().StartWith("[OMA_TOOLRESULT] id=call_1 tool=Bash class=Success exit=- duration_ms=42 bytes=11 sha256=");
        r.Should().Contain("preview=\"hello\\nworld\"");
        var file = Path.Combine(_dir, ToolResultLog.DirectoryName, "call_1.txt");
        r.Should().Contain($"artifact={file}");
        File.ReadAllText(file).Should().Be("hello\nworld");
    }

    [Fact]
    public void ExitCode_ReadFromOutputHeader()
    {
        var log = NewLog();
        log.LogResult(Call("c"), ToolResult.Error("Exit code: 3\nboom"), TimeSpan.Zero);
        _lines.Single().Should().Contain("exit=3");
    }

    [Fact]
    public void Preview_IsBoundedAndRedacted_FileRedacted_HashOnUnredacted()
    {
        var log = NewLog(new ToolResultLogSettings { PreviewBytes = 64 });
        var output = $"token {FakeSecret} " + new string('é', 200);

        log.LogResult(Call("c2"), ToolResult.Success(output), TimeSpan.Zero);

        var line = _lines.Single();
        line.Should().NotContain(FakeSecret);
        line.Should().Contain("[REDACTED]");
        var preview = line[(line.IndexOf("preview=\"", StringComparison.Ordinal) + 9)..^1];
        Encoding.UTF8.GetByteCount(preview).Should().BeLessThanOrEqualTo(64);
        line.Should().Contain($"bytes={Encoding.UTF8.GetByteCount(output)}");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(output))).ToLowerInvariant();
        line.Should().Contain($"sha256={sha}");

        var file = File.ReadAllText(Path.Combine(_dir, ToolResultLog.DirectoryName, "c2.txt"));
        file.Should().NotContain(FakeSecret).And.Contain("[REDACTED]");
    }

    [Fact]
    public void CutUtf8_NeverSplitsACharacter()
    {
        ToolResultLog.CutUtf8("aé😀b", 4).Should().Be("aé");
        ToolResultLog.CutUtf8("aé😀b", 7).Should().Be("aé😀");
    }

    [Fact]
    public void PerCallCap_KeepsHeadAndTail()
    {
        var log = NewLog(new ToolResultLogSettings { MaxBytesPerCall = 100 });
        var output = "HEAD" + new string('x', 1000) + "TAIL";

        log.LogResult(Call("big"), ToolResult.Success(output), TimeSpan.Zero);

        var file = File.ReadAllText(Path.Combine(_dir, ToolResultLog.DirectoryName, "big.txt"));
        file.Should().StartWith("HEAD").And.EndWith("TAIL").And.Contain("omitted by tool-log per-call cap");
        Encoding.UTF8.GetByteCount(file).Should().BeLessThan(200);
        _lines.Single().Should().Contain($"bytes={output.Length}");
    }

    [Fact]
    public void PerSessionCap_StopsWritingFiles()
    {
        var log = NewLog(new ToolResultLogSettings { MaxBytesPerSession = 150 });

        log.LogResult(Call("a"), ToolResult.Success(new string('1', 100)), TimeSpan.Zero);
        log.LogResult(Call("b"), ToolResult.Success(new string('2', 100)), TimeSpan.Zero);

        File.Exists(Path.Combine(_dir, ToolResultLog.DirectoryName, "a.txt")).Should().BeTrue();
        File.Exists(Path.Combine(_dir, ToolResultLog.DirectoryName, "b.txt")).Should().BeFalse();
        _lines[1].Should().Contain("artifact=capped");
        log.SessionBytes.Should().Be(100);
    }

    [Fact]
    public void RepeatedCallId_DoesNotOverwrite()
    {
        var log = NewLog();
        log.LogResult(Call("same"), ToolResult.Success("one"), TimeSpan.Zero);
        log.LogResult(Call("same"), ToolResult.Success("two"), TimeSpan.Zero);

        File.ReadAllText(Path.Combine(_dir, ToolResultLog.DirectoryName, "same.txt")).Should().Be("one");
        File.ReadAllText(Path.Combine(_dir, ToolResultLog.DirectoryName, "same-2.txt")).Should().Be("two");
    }

    [Fact]
    public void FullOutputOff_NoFile_LineStillWritten()
    {
        var log = NewLog(new ToolResultLogSettings { FullOutput = false });
        log.LogResult(Call("n"), ToolResult.Success("x"), TimeSpan.Zero);

        _lines.Single().Should().Contain("artifact=-");
        Directory.Exists(Path.Combine(_dir, ToolResultLog.DirectoryName)).Should().BeFalse();
    }

    [Fact]
    public void Disabled_WritesNothing()
    {
        var log = NewLog(new ToolResultLogSettings { Enabled = false });
        log.LogCall(Call("d"));
        log.LogResult(Call("d"), ToolResult.Success("x"), TimeSpan.Zero);

        _lines.Should().BeEmpty();
        Directory.Exists(Path.Combine(_dir, ToolResultLog.DirectoryName)).Should().BeFalse();
    }

    [Fact]
    public void SpilledLargeOutput_FullTextReadFromTheSpillArtifact()
    {
        var store = new ArtifactStore("s1", _dir, largeOutputThreshold: 100);
        var big = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"line {i}"));
        var spilled = store.PersistAndReplace(ToolResult.Success(big), "Bash");
        spilled.ModelPreview.Should().NotBe(big);

        var log = new ToolResultLog(new ToolResultLogSettings(), store.ArtifactDirectory, _lines.Add);
        log.LogResult(Call("sp"), spilled, TimeSpan.Zero);

        _lines.Single().Should().Contain($"bytes={Encoding.UTF8.GetByteCount(big)}");
        File.ReadAllText(Path.Combine(store.ArtifactDirectory, ToolResultLog.DirectoryName, "sp.txt")).Should().Be(big);
        store.ListArtifacts().Should().OnlyContain(a => !a.Path.Contains(ToolResultLog.DirectoryName));
    }

    [Fact]
    public async Task Dispatcher_ReturnsIdenticalResults_WithLoggingOnOrOff_AndLogsEveryCall()
    {
        async Task<(ToolResult[] Results, List<string> Lines)> Run(bool enabled)
        {
            var lines = new List<string>();
            var config = new AppConfig { WorkingDirectory = _dir, DataDirectory = Path.Combine(_dir, enabled ? "on" : "off") };
            config.Logging.ToolResults.Enabled = enabled;
            var registry = new ToolRegistry();
            registry.Register(new EchoTool());
            var renderer = new TerminalRenderer();
            var session = new SessionState();
            var store = ArtifactStore.ForSession(session, config.DataDirectory);
            using var dispatcher = new ToolDispatcher(
                registry, new PermissionEngine(config, renderer, renderer), renderer, config, session,
                artifactStore: store,
                toolResultLog: new ToolResultLog(config.Logging.ToolResults, store.ArtifactDirectory, lines.Add));
            var results = await dispatcher.ExecuteToolCallsAsync(
            [
                new ToolCall { Id = "e1", Name = "Echo", Arguments = "{\"text\":\"abc\"}" },
                new ToolCall { Id = "u1", Name = "NoSuchTool", Arguments = "{}" },
            ], CancellationToken.None);
            return (results, lines);
        }

        var on = await Run(true);
        var off = await Run(false);

        on.Results.Select(r => (r.ModelPreview, r.Class, r.RetryHint))
            .Should().Equal(off.Results.Select(r => (r.ModelPreview, r.Class, r.RetryHint)));
        off.Lines.Should().BeEmpty();
        on.Lines.Count(l => l.StartsWith("[OMA_TOOLCALL] id=e1 ")).Should().Be(1);
        on.Lines.Count(l => l.StartsWith("[OMA_TOOLRESULT] id=e1 tool=Echo class=Success")).Should().Be(1);
        on.Lines.Count(l => l.StartsWith("[OMA_TOOLRESULT] id=u1 tool=NoSuchTool class=")).Should().Be(1);
    }

    private sealed class EchoTool : ToolBase
    {
        public override string Name => "Echo";
        public override string Description => "test";
        public override bool IsReadOnly => true;
        public override bool IsConcurrencySafe => true;
        public override PermissionLevel DefaultPermission => PermissionLevel.AutoAllow;
        protected override SchemaBuilder DefineSchema() => new();
        protected override Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => Task.FromResult(ToolResult.Success("echo:" + input.GetProperty("text").GetString()));
    }
}
