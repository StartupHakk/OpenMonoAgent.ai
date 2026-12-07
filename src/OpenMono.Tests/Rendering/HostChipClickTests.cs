using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;
using Xunit;

namespace OpenMono.Tests.Rendering;

/// <summary>The status-bar HOST chip is a click target: OFF → "/host on", ON → "/host off".</summary>
public sealed class HostChipClickTests
{
    [Fact]
    public void StatusBarHostChip_ClickMapsToHostCommand()
    {
        var terminal = new OpenMono.Tests.Fakes.TerminalMockWrapper { WindowWidth = 140, WindowHeight = 30 };
        var session = new SessionState { Id = "sess_chip" };
        var painter = new OpenMono.Rendering.AnsiPainter(new AppConfig(), session, terminal);

        (int Row, int From, int To, string Cmd)? Chip()
        {
            painter.Paint();
            for (var row = 1; row <= 60; row++)
            {
                var cols = Enumerable.Range(1, 200).Where(c => painter.HostChipCommandAt(c, row) is not null).ToList();
                if (cols.Count > 0) return (row, cols.First(), cols.Last(), painter.HostChipCommandAt(cols[0], row)!);
            }
            return null;
        }

        var off = Chip();
        off.Should().NotBeNull("the HOST chip is clickable once painted");
        off!.Value.Cmd.Should().Be("/host on");
        (off.Value.To - off.Value.From + 1).Should().Be("[HOST:OFF]".Length);
        painter.HostChipCommandAt(off.Value.From - 1, off.Value.Row).Should().BeNull();
        painter.HostChipCommandAt(off.Value.To + 1, off.Value.Row).Should().BeNull();

        session.Meta.HostEnabled = true;
        var on = Chip();
        on!.Value.Cmd.Should().Be("/host off");
        (on.Value.To - on.Value.From + 1).Should().Be("[HOST:ON]".Length);
    }
}
