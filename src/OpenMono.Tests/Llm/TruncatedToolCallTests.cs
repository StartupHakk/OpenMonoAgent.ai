using FluentAssertions;
using OpenMono.Llm;

namespace OpenMono.Tests.Llm;

/// <summary>
/// Scope: a tool call whose accumulated arguments are valid JSON must survive a
/// length/max_tokens finish reason; a call whose arguments are NOT valid JSON must be
/// reported (never silently dropped, never executed as a real call).
/// </summary>
public class TruncatedToolCallTests
{
    private const string ValidArgs = """{"file_path":"/tmp/a.cs","content":"hello"}""";

    [Fact]
    public void ValidArgs_WithOutputTruncated_AreKept()
    {
        var decision = OpenAiCompatClient.DecideToolCall("FileWrite", ValidArgs, outputTruncated: true);

        decision.Disposition.Should().Be(OpenAiCompatClient.ToolCallDisposition.Keep);
        decision.Name.Should().Be("FileWrite");
        decision.Arguments.Should().Be(ValidArgs);
    }

    [Fact]
    public void ValidArgs_WithoutTruncation_AreKept()
    {
        var decision = OpenAiCompatClient.DecideToolCall("Bash", "{\"command\":\"ls\"}", outputTruncated: false);

        decision.Disposition.Should().Be(OpenAiCompatClient.ToolCallDisposition.Keep);
        decision.Arguments.Should().Be("{\"command\":\"ls\"}");
    }

    [Fact]
    public void InvalidArgs_WithOutputTruncated_AreReportedNotDropped()
    {
        const string broken = """{"file_path":"/tmp/a.cs","content":"line1\nline2""";

        var decision = OpenAiCompatClient.DecideToolCall("FileWrite", broken, outputTruncated: true);

        decision.Disposition.Should().Be(OpenAiCompatClient.ToolCallDisposition.Report);
        decision.Name.Should().Be("FileWrite");
        decision.ArgsLength.Should().Be(broken.Length);
        // The broken text is never handed back as executable arguments.
        decision.Arguments.Should().BeNull();
    }

    [Fact]
    public void EmptyArgs_AreReportedWithTheToolName()
    {
        var decision = OpenAiCompatClient.DecideToolCall("FileEdit", "", outputTruncated: true);

        decision.Disposition.Should().Be(OpenAiCompatClient.ToolCallDisposition.Report);
        decision.Name.Should().Be("FileEdit");
        decision.ArgsLength.Should().Be(0);
    }

    [Fact]
    public void UnclosedFileWriteBlob_IsNotAutoCompletedIntoAnExecutableCall()
    {
        // A FileWrite-sized blob cut off mid-string: closing braces are missing, but the
        // truncation point sits inside the content payload, so guessing a completion would
        // invent file contents. It must be reported, not repaired.
        var blob = """{"file_path":"/tmp/big.cs","content":"using System;\n""" + new string('x', 4000);

        var decision = OpenAiCompatClient.DecideToolCall("FileWrite", blob, outputTruncated: true);

        decision.Disposition.Should().Be(OpenAiCompatClient.ToolCallDisposition.Report);
        decision.Name.Should().Be("FileWrite");
        decision.ArgsLength.Should().Be(blob.Length);
        decision.Arguments.Should().BeNull();
    }

    [Fact]
    public void TruncatedToolCallInfo_CarriesNameAndArgsLength()
    {
        var info = new TruncatedToolCallInfo("FileWrite", 1234);

        info.Name.Should().Be("FileWrite");
        info.ArgsLength.Should().Be(1234);
    }

    [Fact]
    public void StreamChunk_CanCarryATruncatedToolCallWithoutAToolCallDelta()
    {
        var chunk = new StreamChunk { TruncatedToolCall = new TruncatedToolCallInfo("FileEdit", 99) };

        chunk.TruncatedToolCall!.Name.Should().Be("FileEdit");
        chunk.ToolCallDelta.Should().BeNull();
    }
}
