using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// Runs tests/scripts/test-gateway-port.sh under bash so the ports.sh gateway-port
/// default and the settings.json web.gateway migration logic are exercised in the
/// normal dotnet test suite. Skips (not fails) when bash or jq is unavailable.
/// </summary>
public class GatewayPortScriptTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            // Require both the CLI script and the scripts/lib tree: the test
            // output directory can itself contain an 'openmono' apphost.
            if (File.Exists(Path.Combine(dir.FullName, "openmono"))
                && File.Exists(Path.Combine(dir.FullName, "scripts", "lib", "ports.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "Could not locate the repo root (no 'openmono' script) walking up from " + AppContext.BaseDirectory);
    }

    private static bool HaveTool(string name)
    {
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        var candidates = OperatingSystem.IsWindows()
            ? new[] { name + ext }
            : new[] { "/bin/" + name, "/usr/bin/" + name, "/usr/local/bin/" + name };
        foreach (var c in candidates)
            if (File.Exists(c)) return true;
        // Fall back to PATH lookup via which/command.
        try
        {
            var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "where" : "which", name)
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public void gateway_port_script_passes()
    {
        var script = Path.Combine(FindRepoRoot(), "tests", "scripts", "test-gateway-port.sh");
        if (!File.Exists(script))
            Assert.Fail($"expected test script at {script}");
        if (!HaveTool("bash") || !HaveTool("jq"))
        {
            // Environment-dependent: skip rather than fail (no [Fact(Skip=)] since
            // the skip condition is runtime tool availability).
            return;
        }

        var psi = new ProcessStartInfo("bash", $"\"{script}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            Assert.Fail("failed to start bash");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);

        proc.ExitCode.Should().Be(0,
            $"test-gateway-port.sh must pass.\n--- stdout ---\n{stdout}\n--- stderr ---\n{stderr}");
        stdout.Should().Contain("fail=0");
    }
}
