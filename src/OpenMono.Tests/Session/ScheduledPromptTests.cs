using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Session;
using Xunit;

namespace OpenMono.Tests.Session;

public class ScheduledPromptStoreTests : IDisposable
{
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "oma-sched-" + Guid.NewGuid().ToString("N"));

    public ScheduledPromptStoreTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); }
        catch { /* best effort */ }
    }

    [Fact]
    public void Add_Persists_AndReloadsFromDisk()
    {
        var store = new ScheduledPromptStore(_dataDir);
        var p = new ScheduledPrompt
        {
            Id = "rem_a",
            Kind = ScheduledPromptKind.OneShot,
            Prompt = "run the tests",
            FireAtUtc = DateTime.UtcNow.AddMinutes(5),
            NextRunUtc = DateTime.UtcNow.AddMinutes(5),
        };
        store.Add(p);

        var reloaded = new ScheduledPromptStore(_dataDir);
        var found = reloaded.Find("rem_a");
        found.Should().NotBeNull();
        found!.Prompt.Should().Be("run the tests");
        found.Kind.Should().Be(ScheduledPromptKind.OneShot);
        found.State.Should().Be(ScheduledPromptState.Scheduled);
    }

    [Fact]
    public void Due_ReturnsOnlyScheduledPastDuePrompts()
    {
        var store = new ScheduledPromptStore(_dataDir);
        var now = DateTime.UtcNow;

        store.Add(new ScheduledPrompt { Id = "due1", Kind = ScheduledPromptKind.OneShot, Prompt = "a", NextRunUtc = now.AddMinutes(-1) });
        store.Add(new ScheduledPrompt { Id = "future", Kind = ScheduledPromptKind.OneShot, Prompt = "b", NextRunUtc = now.AddMinutes(10) });
        store.Add(new ScheduledPrompt { Id = "paused", Kind = ScheduledPromptKind.OneShot, Prompt = "c", NextRunUtc = now.AddMinutes(-1), State = ScheduledPromptState.Paused });

        var due = store.Due(now);
        due.Select(d => d.Id).Should().BeEquivalentTo(["due1"]);
    }

    [Fact]
    public void CorruptFile_IsBackedUpAndStoreStartsFresh()
    {
        File.WriteAllText(Path.Combine(_dataDir, "scheduled-prompts.json"), "{ not json");
        var store = new ScheduledPromptStore(_dataDir);
        store.All.Should().BeEmpty();
        Directory.GetFiles(_dataDir, "scheduled-prompts.json.corrupt-*").Should().HaveCount(1);
    }

    [Fact]
    public void Remove_DropsThePrompt()
    {
        var store = new ScheduledPromptStore(_dataDir);
        store.Add(new ScheduledPrompt { Id = "x", Kind = ScheduledPromptKind.OneShot, Prompt = "p", NextRunUtc = DateTime.UtcNow });
        store.Remove("x");
        store.Find("x").Should().BeNull();
        new ScheduledPromptStore(_dataDir).Find("x").Should().BeNull();
    }
}

public class SchedulerServiceTests : IDisposable
{
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "oma-sched-" + Guid.NewGuid().ToString("N"));

    public SchedulerServiceTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); }
        catch { /* best effort */ }
    }

    private (SchedulerService svc, List<ScheduledPrompt> fired) MakeScheduler(out ScheduledPromptStore store, TimeSpan? tick = null)
    {
        store = new ScheduledPromptStore(_dataDir);
        var fired = new List<ScheduledPrompt>();
        var svc = new SchedulerService(store, p => { fired.Add(p); return Task.CompletedTask; }, tick: tick ?? TimeSpan.FromMilliseconds(20));
        return (svc, fired);
    }

    [Fact]
    public void Schedule_OneShot_GetsIdAndFireTime()
    {
        var (svc, _) = MakeScheduler(out _);
        var p = svc.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.OneShot,
            Prompt = "ping",
            FireAtUtc = DateTime.UtcNow.AddMinutes(1),
        });
        p.Id.Should().NotBeNullOrEmpty();
        p.NextRunUtc.Should().NotBeNull();
        p.State.Should().Be(ScheduledPromptState.Scheduled);
    }

    [Fact]
    public void Schedule_LoopWithoutInterval_Throws()
    {
        var (svc, _) = MakeScheduler(out _);
        var act = () => svc.Schedule(new ScheduledPrompt { Kind = ScheduledPromptKind.Loop, Prompt = "x" });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Due_OneShot_FiresOnceAndMarksDone()
    {
        var (svc, fired) = MakeScheduler(out var store);
        var p = svc.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.OneShot,
            Prompt = "ping",
            NextRunUtc = DateTime.UtcNow.AddSeconds(-1), // already due
        });

        svc.Start();
        WaitUntil(() => fired.Count == 1);
        svc.Dispose();

        fired[0].Id.Should().Be(p.Id);
        store.Find(p.Id)!.State.Should().Be(ScheduledPromptState.Done);

        // Give the timer a couple more ticks; it must not fire again.
        Thread.Sleep(100);
        fired.Should().HaveCount(1);
    }

    [Fact]
    public void Due_Loop_ReschedulesAndStopsAtMaxRuns()
    {
        var (svc, fired) = MakeScheduler(out var store, tick: TimeSpan.FromMilliseconds(10));
        var p = svc.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.Loop,
            Prompt = "check",
            IntervalSeconds = 1,
            MaxRuns = 2,
            NextRunUtc = DateTime.UtcNow.AddSeconds(-1),
        });

        svc.Start();
        WaitUntil(() => fired.Count == 2, msTimeout: 3000);
        svc.Dispose();

        fired.Should().HaveCount(2);
        var after = store.Find(p.Id)!;
        after.State.Should().Be(ScheduledPromptState.Done);
        after.RunCount.Should().Be(2);
    }

    [Fact]
    public void Cancel_StopsFiring()
    {
        var (svc, fired) = MakeScheduler(out var store, tick: TimeSpan.FromMilliseconds(10));
        var p = svc.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.Loop,
            Prompt = "check",
            IntervalSeconds = 1,
            NextRunUtc = DateTime.UtcNow.AddSeconds(-1),
        });

        svc.Cancel(p.Id);
        svc.Start();
        Thread.Sleep(100);
        svc.Dispose();

        fired.Should().BeEmpty();
        store.Find(p.Id)!.State.Should().Be(ScheduledPromptState.Cancelled);
    }

    [Fact]
    public void PauseResume_TogglesState()
    {
        var (svc, _) = MakeScheduler(out var store);
        var p = svc.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.Loop,
            Prompt = "check",
            IntervalSeconds = 60,
        });

        svc.Pause(p.Id).Should().BeTrue();
        store.Find(p.Id)!.State.Should().Be(ScheduledPromptState.Paused);
        svc.Resume(p.Id).Should().BeTrue();
        store.Find(p.Id)!.State.Should().Be(ScheduledPromptState.Scheduled);
        store.Find(p.Id)!.NextRunUtc.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public void FiredMessage_LoopIncludesUntilInstruction()
    {
        var p = new ScheduledPrompt
        {
            Id = "rem_x",
            Kind = ScheduledPromptKind.Loop,
            Prompt = "check the deploy",
            UntilCondition = "deploy is green",
            RunCount = 2,
        };
        var msg = p.BuildFiredMessage();
        msg.Should().Contain("[scheduled loop rem_x, run 2]");
        msg.Should().Contain("check the deploy");
        msg.Should().Contain("deploy is green");
        msg.Should().Contain("action=cancel");
    }

    [Fact]
    public void FiredMessage_OneShotHasMarker()
    {
        var p = new ScheduledPrompt { Id = "rem_y", Kind = ScheduledPromptKind.OneShot, Prompt = "summarize logs" };
        p.BuildFiredMessage().Should().Be("[scheduled reminder rem_y] summarize logs");
    }

    private static void WaitUntil(Func<bool> cond, int msTimeout = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < msTimeout) Thread.Sleep(10);
        cond().Should().BeTrue("condition was not met within the timeout");
    }
}

public class ScheduleParserTests
{
    [Theory]
    [InlineData("30s", 30)]
    [InlineData("20m", 1200)]
    [InlineData("2h", 7200)]
    [InlineData("1d", 86400)]
    [InlineData("1h30m", 5400)]
    [InlineData("90", 5400)] // bare number = minutes
    [InlineData("2H", 7200)]
    public void TryParseDuration_AcceptsValid(string text, int expectedSeconds)
    {
        ScheduleParser.TryParseDuration(text, out var secs).Should().BeTrue();
        secs.Should().Be(expectedSeconds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("20x")]
    [InlineData("m20")]
    public void TryParseDuration_RejectsInvalid(string text)
    {
        ScheduleParser.TryParseDuration(text, out _).Should().BeFalse();
    }

    [Fact]
    public void TryParseDuration_BareNumberIsMinutes()
    {
        ScheduleParser.TryParseDuration("45", out var secs).Should().BeTrue();
        secs.Should().Be(45 * 60);
    }

    [Fact]
    public void FormatDuration_RoundTrips()
    {
        ScheduleParser.FormatDuration(7200).Should().Be("2h");
        ScheduleParser.FormatDuration(1800).Should().Be("30m");
        ScheduleParser.FormatDuration(45).Should().Be("45s");
        ScheduleParser.FormatDuration(86400).Should().Be("1d");
    }

    [Fact]
    public void TryParseClockTime_FutureTodayOrTomorrow()
    {
        // A time later today parses to today; a time that already passed rolls to tomorrow.
        var laterToday = DateTime.Now.AddHours(2);
        ScheduleParser.TryParseClockTime($"{laterToday:H:mm}", out var utc).Should().BeTrue();
        (utc.ToLocalTime() - laterToday).Duration().Should().BeLessThan(TimeSpan.FromMinutes(2));

        ScheduleParser.TryParseClockTime("tomorrow 09:00", out var tomorrow).Should().BeTrue();
        tomorrow.Date.Should().Be(DateTime.Now.Date.AddDays(1));
    }
}