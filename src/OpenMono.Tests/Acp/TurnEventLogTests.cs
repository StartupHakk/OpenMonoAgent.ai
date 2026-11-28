using FluentAssertions;
using OpenMono.Acp;
using Xunit;

namespace OpenMono.Tests.Acp;

public sealed class TurnEventLogTests
{
    [Fact]
    public void Append_assigns_monotonic_seq_from_one()
    {
        var log = new TurnEventLog();
        log.Append("text_delta", "{}").Seq.Should().Be(1);
        log.Append("done", "{}").Seq.Should().Be(2);
        log.LastSeq.Should().Be(2);
        log.TryReadAfter(0, out var all, out _).Should().BeTrue();
        all.Select(e => e.Seq).Should().Equal(1, 2);
        log.TryReadAfter(1, out var tail, out _).Should().BeTrue();
        tail.Should().ContainSingle().Which.Seq.Should().Be(2);
    }

    [Fact]
    public void TryReadAfter_returns_false_when_the_ring_has_dropped_the_requested_seq()
    {
        var log = new TurnEventLog();
        for (var i = 0; i < TurnEventLog.Capacity + 1; i++)
            log.Append("text_delta", "{}");

        log.OldestSeq.Should().Be(2);
        log.TryReadAfter(0, out _, out var oldest).Should().BeFalse();
        oldest.Should().Be(2);
        log.TryReadAfter(1, out var kept, out _).Should().BeTrue();
        kept[0].Seq.Should().Be(2);
        kept.Should().HaveCount(TurnEventLog.Capacity);
    }
}
