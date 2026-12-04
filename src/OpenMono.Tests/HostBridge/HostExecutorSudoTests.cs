using FluentAssertions;
using OpenMono.HostBridge;

namespace OpenMono.Tests.HostBridge;

/// <summary>
/// #5: the elevated-exec sudo commands must force real authentication and
/// leave no warm timestamp behind. `sudo -K -u user` is a usage error that
/// wipes nothing (verified against sudo 1.9), so the wipe must be plain -K.
/// </summary>
public class HostExecutorSudoTests
{
    [Fact]
    public void SudoRunCommand_WithPassword_ForceReauthentication()
    {
        var cmd = HostExecutor.SudoRunCommand("root", usePassword: true, command: "id");

        // -k before -S: without it a warm timestamp ignores the piped password
        // and a wrong one silently "succeeds".
        cmd.Should().Be("sudo -k -S -u root -- /bin/bash -c 'id'");
    }

    [Fact]
    public void SudoRunCommand_WithoutPassword_KeepsCachedFastPath()
    {
        var cmd = HostExecutor.SudoRunCommand("svc", usePassword: false, command: "echo hi");

        // The probe fast path deliberately rides the cached timestamp /
        // NOPASSWD, so -k must NOT appear here.
        cmd.Should().Be("sudo -u svc -- /bin/bash -c 'echo hi'");
    }

    [Fact]
    public void SudoRunCommand_EscapesSingleQuotes()
    {
        HostExecutor.SudoRunCommand("root", usePassword: false, command: "echo 'hi'")
            .Should().EndWith("-- /bin/bash -c 'echo '\\''hi'\\'''");
    }

    [Fact]
    public void WipeSudoPsi_InvokesSudoWithPlainDashK()
    {
        var psi = HostExecutor.WipeSudoPsi();

        psi.FileName.Should().Be("sudo");
        // -K is a standalone mode: with -u sudo prints a usage error, exits 1
        // and leaves the timestamp warm. The key to clear is the daemon user's
        // own — the one `sudo -u target` writes.
        psi.ArgumentList.Should().Equal("-K");
    }

    [Fact]
    public void BackgroundSudoCommand_WipesTimestampInsideWrapper()
    {
        var wrapped = HostExecutor.BackgroundSudoCommand("/tmp/bg.log", "root", usePassword: true, "apt update");

        wrapped.Should().StartWith("trap 'sudo -K' EXIT; ");
        wrapped.Should().Contain("exec >>'/tmp/bg.log' 2>&1; sudo -k -S -u root -- /bin/bash -c 'apt update'");
        // SpawnDetached returns before the detached sudo authenticates, so the
        // foreground finally-block wipe races (and loses to) PAM: the wipe must
        // run inside the wrapper. The EXIT trap (not a trailing command) also
        // fires when the child is killed instead of exiting clean.
    }
}
