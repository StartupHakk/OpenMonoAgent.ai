using FluentAssertions;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Tools;

public class PlanModeHostClassifierTests
{
    private const string Repo = "/Users/example/src/project";

    // Inspection commands a planning agent actually issued that used to be refused:
    // git global options were read as the subcommand, and `cd` was not allowed.
    [Theory]
    [InlineData($"ls -la {Repo} && git -C {Repo} status --short | head -50 && git -C {Repo} log --oneline -25")]
    [InlineData($"git -C {Repo} log --oneline -25")]
    [InlineData($"cd {Repo} && git log --oneline -25 && git status --short | head -40")]
    [InlineData($"git --no-pager -C {Repo} log --oneline -n 25")]
    [InlineData($"git -C {Repo} log -25 --oneline --no-decorate")]
    [InlineData($"git -C {Repo} log")]
    [InlineData($"git -P -C {Repo} diff --stat")]
    [InlineData($"git --git-dir={Repo}/.git --work-tree={Repo} status")]
    [InlineData($"git -c color.ui=never -C {Repo} show HEAD --stat")]
    [InlineData($"git -c safe.directory={Repo} -C {Repo} branch -a")]
    [InlineData($"git -C {Repo} stash list")]
    [InlineData($"git -C {Repo} tag")]
    [InlineData("sleep 2; curl -s -m 3 http://127.0.0.1:8080/healthz || echo down")]
    [InlineData("true && ls")]
    public void Allows_read_only_inspection(string command)
    {
        var (allowed, offending) = PlanModePolicy.CheckHostCommandInPlanMode(command, asRoot: false, background: false);
        allowed.Should().BeTrue($"'{command}' only inspects (refused part: {offending})");
        PlanModePolicy.HostCommandAllowedInPlanMode(command, false, false).Should().BeTrue();
    }

    [Theory]
    [InlineData("git -C x commit -m wip", "git -C x commit -m wip")]
    [InlineData("git push", "git push")]
    [InlineData("git -C x push origin main", "git -C x push origin main")]
    [InlineData("cd x && rm y", "rm y")]
    [InlineData("cd x y", "cd x y")]
    [InlineData("git -c core.pager=sh -C x log", "git -c core.pager=sh -C x log")]
    [InlineData("git -c core.fsmonitor=evil status", "git -c core.fsmonitor=evil status")]
    [InlineData("git -c pager.log=less log", "git -c pager.log=less log")]
    [InlineData("git -C x log --output=out.txt", "git -C x log --output=out.txt")]
    [InlineData("git --exec-path=/tmp log", "git --exec-path=/tmp log")]
    [InlineData("git -C x tag v1", "git -C x tag v1")]
    [InlineData("git -C x stash pop", "git -C x stash pop")]
    [InlineData("git -C", "git -C")]
    [InlineData("sleep 1; pkill -f server", "pkill -f server")]
    public void Refuses_and_names_the_offending_part(string command, string offending)
    {
        var (allowed, part) = PlanModePolicy.CheckHostCommandInPlanMode(command, asRoot: false, background: false);
        allowed.Should().BeFalse($"'{command}' can change state");
        part.Should().Be(offending);
    }

    [Fact]
    public void Refusals_without_a_segment_still_explain_why()
    {
        PlanModePolicy.CheckHostCommandInPlanMode("ls", asRoot: true, background: false).Offending.Should().Contain("sudo");
        PlanModePolicy.CheckHostCommandInPlanMode("ls", asRoot: false, background: true).Offending.Should().Contain("background");
        PlanModePolicy.CheckHostCommandInPlanMode("ls $(whoami)", false, false).Offending.Should().Contain("substitution");
        PlanModePolicy.CheckHostCommandInPlanMode("ls > out", false, false).Offending.Should().Contain("redirection");
    }

    [Fact]
    public void Blocked_message_names_the_part_and_says_not_to_retry_variants()
    {
        var msg = PlanModePolicy.HostBlockedMessage("rm y");
        msg.Should().Contain("`rm y`");
        msg.Should().Contain("Do not retry variants");
        PlanModePolicy.HostBlockedMessage().Should().Contain("not recognized as read-only");
    }
}
