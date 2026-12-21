using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Tools;

[Collection("ModelVision")]
public class FileReadToolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly FileReadTool _tool;
    private readonly ToolContext _context;

    public FileReadToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _tool = new FileReadTool();
        _context = CreateContext(_tempDir);
    }

    [Fact]
    public async Task ReadExistingFile_ReturnsContentsWithLineNumbers()
    {
        var filePath = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllTextAsync(filePath, "line one\nline two\nline three");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}"}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("1\tline one");
        result.Content.Should().Contain("2\tline two");
        result.Content.Should().Contain("3\tline three");
    }

    [Fact]
    public async Task ReadImage_WhenServerReportsNoVision_ReturnsTextOnly()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        var filePath = Path.Combine(_tempDir, "shot.png");
        await File.WriteAllBytesAsync(filePath, png);
        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}"}""").RootElement;

        OpenMono.Utils.ModelVision.Record(_context.Config.Llm.Endpoint, _context.Session.Model ?? _context.Config.Llm.Model, false);
        try
        {
            var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
            result.IsError.Should().BeFalse();
            result.Images.Should().BeNull();
            result.Content.Should().Contain("can't see images");
        }
        finally { OpenMono.Utils.ModelVision.Reset(); }
    }

    [Fact]
    public async Task ReadImage_UsesSessionActiveBackendEndpoint_NotConfiguredDefault()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        var filePath = Path.Combine(_tempDir, "switched.png");
        await File.WriteAllBytesAsync(filePath, png);
        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}"}""").RootElement;
        var model = _context.Session.Model ?? _context.Config.Llm.Model;
        const string activeEndpoint = "http://127.0.0.1:17475/v1";

        // Default endpoint can't see images; the session's active backend can.
        OpenMono.Utils.ModelVision.Record(_context.Config.Llm.Endpoint, model, false);
        OpenMono.Utils.ModelVision.Record(activeEndpoint, model, true);
        _context.Session.EffectiveContext = new EffectiveContext(
            32768, ContextSizeSource.Server, activeEndpoint, model, 1, null, DateTime.UtcNow);
        try
        {
            var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
            result.IsError.Should().BeFalse();
            result.Images.Should().NotBeNullOrEmpty("the active backend reports vision support");

            // And the reverse: active backend has no projector, default endpoint does.
            OpenMono.Utils.ModelVision.Reset();
            OpenMono.Utils.ModelVision.Record(_context.Config.Llm.Endpoint, model, true);
            OpenMono.Utils.ModelVision.Record(activeEndpoint, model, false);
            result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
            result.Images.Should().BeNull();
            result.Content.Should().Contain("can't see images");
        }
        finally
        {
            OpenMono.Utils.ModelVision.Reset();
            _context.Session.EffectiveContext = null;
        }
    }

    [Fact]
    public async Task ReadNonExistentFile_ReturnsError()
    {
        var input = JsonDocument.Parse("""{"file_path": "nonexistent.txt"}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("not found");
    }

    [Fact]
    public async Task ReadWithOffsetAndLimit_ReturnsSubset()
    {
        var filePath = Path.Combine(_tempDir, "lines.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc\nd\ne");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}", "offset": 1, "limit": 2}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("2\tb");
        result.Content.Should().Contain("3\tc");
        result.Content.Should().NotContain("1\ta");
        result.Content.Should().NotContain("4\td");
    }

    [Fact]
    public async Task ReadWithHeadLines_ReturnsFirstNLines()
    {
        var filePath = Path.Combine(_tempDir, "head.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc\nd\ne");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}", "head_lines": 2}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("1\ta");
        result.Content.Should().Contain("2\tb");
        result.Content.Should().NotContain("3\tc");
        result.Content.Should().Contain("showing lines 1-2");
    }

    [Fact]
    public async Task ReadWithTailLines_ReturnsLastNLines()
    {
        var filePath = Path.Combine(_tempDir, "tail.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc\nd\ne");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}", "tail_lines": 2}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("4\td");
        result.Content.Should().Contain("5\te");
        result.Content.Should().NotContain("1\ta");
        result.Content.Should().NotContain("2\tb");
        result.Content.Should().Contain("showing lines 4-5");
    }

    [Fact]
    public async Task ReadWithTailLines_LargerThanFile_ReturnsWholeFile()
    {
        var filePath = Path.Combine(_tempDir, "small.txt");
        await File.WriteAllTextAsync(filePath, "a\nb\nc");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}", "tail_lines": 10}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("1\ta");
        result.Content.Should().Contain("3\tc");
    }

    [Fact]
    public void Permission_IsAutoAllow()
    {
        var input = JsonDocument.Parse("""{"file_path": "test.txt"}""").RootElement;
        _tool.RequiredPermission(input).Should().Be(PermissionLevel.AutoAllow);
    }

    [Fact]
    public void IsConcurrencySafe_ReturnsTrue()
    {
        _tool.IsConcurrencySafe.Should().BeTrue();
    }

    [Fact]
    public async Task ReadSameFile_SecondRead_ReturnsFileUnchanged()
    {

        FileReadTool.ClearCache();

        var filePath = Path.Combine(_tempDir, "dedup-test.txt");
        await File.WriteAllTextAsync(filePath, "some content\nmore lines");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}"}""").RootElement;

        var result1 = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        result1.IsError.Should().BeFalse();
        result1.Content.Should().Contain("1\tsome content");
        result1.Content.Should().NotContain("file_unchanged");

        var result2 = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        result2.IsError.Should().BeFalse();
        result2.Content.Should().Contain("file_unchanged");
    }

    [Fact]
    public async Task ReadModifiedFile_ReturnsNewContent()
    {

        FileReadTool.ClearCache();

        var filePath = Path.Combine(_tempDir, "modified-test.txt");
        await File.WriteAllTextAsync(filePath, "original content");

        var input = JsonDocument.Parse($$"""{"file_path": "{{filePath}}"}""").RootElement;

        var result1 = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        result1.Content.Should().Contain("original content");

        await Task.Delay(10);
        await File.WriteAllTextAsync(filePath, "modified content");

        var result2 = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        result2.IsError.Should().BeFalse();
        result2.Content.Should().Contain("modified content");
        result2.Content.Should().NotContain("file_unchanged");
    }

    public void Dispose()
    {
        FileReadTool.ClearCache();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static ToolContext CreateContext(string workDir) => new()
    {
        ToolRegistry = new ToolRegistry(),
        Session = new SessionState(),
        Permissions = new PermissionEngine(new AppConfig(), new TerminalRenderer(), new TerminalRenderer()),
        Config = new AppConfig { WorkingDirectory = workDir },
        WorkingDirectory = workDir,
        WriteOutput = _ => { },
        AskUser = (_, _) => Task.FromResult(""),
    };
}
