using FluentAssertions;
using OpenMono.Permissions;
using OpenMono.Session;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Tools;

public class ToolEndInfoTests
{
    [Fact]
    public void Success_carries_no_code()
        => ToolEndInfo.FromResult(ToolResult.Success("ok")).Should().Be(new ToolEndInfo(null, null));

    [Theory]
    [InlineData("Exit code: 143\n(no output)", 143)]
    [InlineData("Exit code: 1\n---\n0", 1)]
    public void Shell_non_zero_exit_is_exit_nonzero_with_the_code(string output, int code)
        => ToolEndInfo.FromResult(ToolResult.Error(output)).Should().Be(new ToolEndInfo(ToolEndCodes.ExitNonZero, code));

    [Fact]
    public void Host_execution_failure_with_an_exit_code_is_exit_nonzero()
        => ToolEndInfo.FromResult(ToolResult.Failure("Exit code: 2\nboom", HostExecOutcome.ErrExecFailed))
            .Should().Be(new ToolEndInfo(ToolEndCodes.ExitNonZero, 2));

    [Fact]
    public void Specific_codes_and_plain_errors_pass_through()
    {
        ToolEndInfo.FromResult(ToolResult.Failure("refused", HostExecOutcome.ErrPolicy))
            .Should().Be(new ToolEndInfo(HostExecOutcome.ErrPolicy, null));
        ToolEndInfo.FromResult(ToolResult.Error("old_string and new_string are identical"))
            .Should().Be(new ToolEndInfo(null, null));
    }

    [Theory]
    [InlineData("Blocked binary: sudo", ToolEndCodes.CapabilityBlocked)]
    [InlineData("Protected path: /etc/hosts", ToolEndCodes.CapabilityBlocked)]
    [InlineData("Denied by permission rule for Bash", ToolEndCodes.CapabilityBlocked)]
    [InlineData("Denied by session rule: run rm", ToolEndCodes.CapabilityBlocked)]
    [InlineData("Tool is not permitted", ToolEndCodes.CapabilityBlocked)]
    [InlineData(PermissionEngine.PermissionDeniedOnce, ToolEndCodes.PermissionDenied)]
    [InlineData(PermissionEngine.PermissionDeniedSession, ToolEndCodes.PermissionDenied)]
    [InlineData(null, ToolEndCodes.PermissionDenied)]
    public void Denial_reasons_map_to_policy_or_user_codes(string? reason, string expected)
        => PermissionEngine.DenialCode(reason).Should().Be(expected);
}
