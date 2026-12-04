using System.Diagnostics;
using FluentAssertions;
using OpenMono.Rendering;
using Xunit;

namespace OpenMono.Tests.Rendering;

public class AnsiInputReaderClipboardTests
{
    // AUDIT #9: the xclip TARGETS / wl-paste --types probes used to block in
    // ReadToEnd() forever when the clipboard owner hung — the 2s WaitForExit
    // after it never ran, wedging the TUI input thread. A probe must return
    // (empty) within its deadline and kill the hung tool.
    [Fact]
    public void ReadProbeOutput_kills_hanging_process_within_timeout()
    {
        if (OperatingSystem.IsWindows()) return; // "sleep" is a POSIX tool
        using var p = Process.Start(new ProcessStartInfo("sleep", "30")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;

        var sw = Stopwatch.StartNew();
        var output = AnsiInputReader.ReadProbeOutput(p);
        sw.Stop();

        output.Should().BeEmpty();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
            "a hung clipboard tool must not block the input thread");
        // Kill is async — give the SIGKILL a beat to land before asserting.
        p.WaitForExit(1000).Should().BeTrue("the hung tool must be killed");
    }
}
