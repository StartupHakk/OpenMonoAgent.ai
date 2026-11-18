using System.Text;
using FluentAssertions;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

public class ArtifactStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ArtifactStore _store;

    public ArtifactStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-artifact-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new ArtifactStore("s_test", _tempDir);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void PersistAndReplace_MultiMegabyteOutput_PreviewKeepsLastLine_AndArtifactKeepsAllBytes()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 250_000; i++)
            sb.Append("line ").Append(i).Append(" filler filler filler filler\n");
        sb.Append("FATAL: last-line-error");
        var content = sb.ToString();
        content.Length.Should().BeGreaterThan(5_000_000);

        var result = _store.PersistAndReplace(ToolResult.Success(content), "Bash");

        var expectedBytes = Encoding.UTF8.GetByteCount(content);
        var expectedLines = content.Split('\n').Length;

        result.ModelPreview.Should().Contain("FATAL: last-line-error");
        result.ModelPreview.Should().Contain($"[output truncated: {expectedBytes} bytes, {expectedLines} lines, status=Success;");
        result.ModelPreview.Should().Contain("ReadOutput");

        var artifactId = result.Artifacts.Single().Id;
        var stored = File.ReadAllText(Path.Combine(_store.ArtifactDirectory, artifactId + ".txt"));
        stored.Should().Be(content);
    }

    [Fact]
    public void PersistAndReplace_ErrorClassOverThreshold_PersistedWithClassPreserved()
    {
        var content = string.Concat(Enumerable.Repeat("boom stack trace line\n", 2_000)) + "final error marker";

        var original = ToolResult.Failure(content, "script_failed", retryHint: "check the log");
        var result = _store.PersistAndReplace(original, "Bash");

        result.ModelPreview.Should().NotBe(original.ModelPreview);
        result.Class.Should().Be(ResultClass.InvalidInput);
        result.ErrorCode.Should().Be("script_failed");
        result.RetryHint.Should().Be("check the log");
        result.Artifacts.Should().HaveCount(1);
        result.ModelPreview.Should().Contain("final error marker");
        result.ModelPreview.Should().Contain("status=InvalidInput");
    }

    [Fact]
    public void PersistAndReplace_SmallResult_ReturnedUnchanged()
    {
        var original = ToolResult.Success("short output");

        var result = _store.PersistAndReplace(original, "Bash");

        result.ModelPreview.Should().Be("short output");
        result.Artifacts.Should().BeEmpty();
        _store.Count.Should().Be(0);
    }

    [Fact]
    public void PersistAndReplace_JsonLookingContent_StaysOpaqueText()
    {
        var items = string.Join(",", Enumerable.Repeat("{\"n\":1,\"s\":\"value value value\"}", 5_000));
        var content = "[" + items + "]";

        var result = _store.PersistAndReplace(ToolResult.Success(content), "Bash");

        result.ModelPreview.Should().BeOfType<string>();
        result.ModelPreview.Should().StartWith("[output truncated:");
        result.Artifacts.Should().HaveCount(1);

        var stored = _store.GetContent(result.Artifacts[0].Id);
        stored.Should().Be(content);
    }

    [Fact]
    public void PersistAndReplace_FewLinesButHugeChars_PreviewBoundedWithHeadAndTail()
    {
        var content = "HEADMARK_" + new string('x', 100_000) + "\nTAILMARK_end";

        var result = _store.PersistAndReplace(ToolResult.Success(content), "Bash");

        result.ModelPreview.Length.Should().BeLessThan(14_000);
        result.ModelPreview.Should().Contain("HEADMARK_");
        result.ModelPreview.Should().Contain("TAILMARK_end");
        result.ModelPreview.Should().Contain("chars omitted");
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("Bad Id")]
    [InlineData("id..txt")]
    public void ResolveArtifactPath_RejectsInvalidIds(string artifactId)
    {
        ArtifactStore.ResolveArtifactPath(_tempDir, "s_test", artifactId).Should().BeNull();
    }

    [Fact]
    public void ResolveArtifactPath_AcceptsValidIdThatExists()
    {
        var artifactId = "bash_20260101_abc12345";
        var dir = Path.Combine(_tempDir, "artifacts", "s_test");
        Directory.CreateDirectory(dir);
        var expected = Path.Combine(dir, artifactId + ".txt");
        File.WriteAllText(expected, "payload");

        ArtifactStore.ResolveArtifactPath(_tempDir, "s_test", artifactId).Should().Be(expected);
    }

    [Fact]
    public void ResolveArtifactPath_AcceptsValidIdInTempFallbackOnly()
    {
        var sessionId = $"s_fb_{Guid.NewGuid():N}";
        var artifactId = "bash_20260101_fb123456";
        var fallbackDir = Path.Combine(Path.GetTempPath(), "openmono", "artifacts", sessionId);
        Directory.CreateDirectory(fallbackDir);
        var expected = Path.Combine(fallbackDir, artifactId + ".txt");
        File.WriteAllText(expected, "payload");

        try
        {
            ArtifactStore.ResolveArtifactPath(_tempDir, sessionId, artifactId).Should().Be(expected);
        }
        finally
        {
            try { Directory.Delete(fallbackDir, recursive: true); } catch { }
        }
    }
}
