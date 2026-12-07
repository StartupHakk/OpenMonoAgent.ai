using FluentAssertions;
using OpenMono.Rendering;
using Spectre.Console;

namespace OpenMono.Tests.Rendering;

public class TerminalRendererTests
{
    private static (TerminalRenderer Renderer, StringWriter Sink) MakeRenderer()
    {
        var sink = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(sink),
        });
        return (new TerminalRenderer(console), sink);
    }

    [Fact]
    public void WriteToolDiff_RendersAddedAndRemovedLines()
    {
        var (renderer, sink) = MakeRenderer();
        var diff = "--- a/f.txt\n+++ b/f.txt\n@@ -1,1 +1,1 @@\n-oldcontent\n+newcontent";

        renderer.WriteToolDiff(diff);

        var output = sink.ToString();
        output.Should().Contain("oldcontent");
        output.Should().Contain("newcontent");
    }

    [Fact]
    public void WriteToolContent_RendersFilePathAndContent()
    {
        var (renderer, sink) = MakeRenderer();

        renderer.WriteToolContent("FileRead", "src/app.cs", "public class App { }");

        var output = sink.ToString();
        output.Should().Contain("app.cs");
        output.Should().Contain("public class App");
    }

    [Fact]
    public void WriteToolStart_RendersFullCommand_NotTruncated()
    {
        var (renderer, sink) = MakeRenderer();
        var command = "dotnet build src/OpenMono.Cli/OpenMono.Cli.csproj --configuration Release --no-restore -p:WarningLevel=4 -v d";

        renderer.WriteToolStart("Bash", command);

        var output = sink.ToString();
        // Every word of the command must appear — no truncation.
        foreach (var word in command.Split(' '))
            output.Should().Contain(word);
        output.Should().NotContain("…");
    }

    [Fact]
    public async Task ClearWaitingIndicator_ConcurrentCalls_DoNotThrow()
    {
        // Regression: two completion paths (e.g. parallel sub-agents in AgentTool's
        // finally block) can clear the indicator at the same time. The old check-then-act
        // on _thinkingCts let a second thread Cancel() an already-Disposed CTS.
        var (renderer, _) = MakeRenderer();
        renderer.ShowWaitingIndicator();

        const int threads = 16;
        using var gate = new ManualResetEventSlim(false);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var runners = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            try { renderer.ClearWaitingIndicator(); }
            catch (Exception ex) { failures.Enqueue(ex); }
        })).ToArray();

        gate.Set();
        await Task.WhenAll(runners);

        failures.Should().BeEmpty();
    }
}
