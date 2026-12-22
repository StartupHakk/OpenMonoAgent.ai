using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// Runs tests/scripts/test-hardware-tier.sh, tests/python/test_hardware_tier.py,
/// and tests/scripts/test-glimmer-host-backend.sh so the December 2026
/// hardware-tier detector and Glimmer host-native backend are covered by dotnet test.
/// </summary>
public class HardwareTierScriptTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "hardware_tier.py")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find scripts/hardware_tier.py from the test output directory.");
    }

    [Fact]
    public void HardwareTier_ShellCases_Pass()
    {
        var root = FindRepoRoot();
        var script = Path.Combine(root, "tests", "scripts", "test-hardware-tier.sh");
        File.Exists(script).Should().BeTrue();
        var psi = new ProcessStartInfo("bash", $"\"{script}\"")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(120_000).Should().BeTrue();
        proc.ExitCode.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("passed");
    }

    [Fact]
    public void HardwareTier_PythonUnitTests_Pass()
    {
        var root = FindRepoRoot();
        var script = Path.Combine(root, "tests", "python", "test_hardware_tier.py");
        File.Exists(script).Should().BeTrue();
        var psi = new ProcessStartInfo("python3", $"\"{script}\"")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000).Should().BeTrue();
        proc.ExitCode.Should().Be(0, stdout + stderr);
    }

    [Fact]
    public void GlimmerHostBackend_ShellCases_Pass()
    {
        var root = FindRepoRoot();
        var script = Path.Combine(root, "tests", "scripts", "test-glimmer-host-backend.sh");
        File.Exists(script).Should().BeTrue();
        var psi = new ProcessStartInfo("bash", $"\"{script}\"")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(120_000).Should().BeTrue();
        proc.ExitCode.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("passed");
    }
}
