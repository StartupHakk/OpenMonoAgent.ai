using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// The web gateway port moved from the legacy 7480 to 47480. The shell side of the
/// product must reference 47480 only through scripts/lib/ports.sh (OM_GATEWAY_PORT_DEFAULT)
/// and the legacy 7480 only through its single definition (OM_GATEWAY_PORT_LEGACY) — so the
/// migration and the lint can never drift apart silently.
/// </summary>
public class LegacyGatewayPortLintTests
{
    private static readonly Regex LegacyPort = new(
        @"(?<![0-9])7480(?![0-9])", RegexOptions.Compiled);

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

    [Fact]
    public void No_stale_legacy_gateway_port_outside_the_single_definition()
    {
        var repo = FindRepoRoot();
        var portsSh = Path.Combine(repo, "scripts", "lib", "ports.sh");

        var offenders = new List<string>();
        var filesChecked = 0;

        foreach (var path in EnumerateTargets(repo))
        {
            filesChecked++;
            var lineNo = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNo++;
                if (!LegacyPort.IsMatch(line)) continue;
                // Allow only the OM_GATEWAY_PORT_LEGACY definition in ports.sh.
                var isDefinition = string.Equals(Path.GetFullPath(path), Path.GetFullPath(portsSh),
                                     StringComparison.Ordinal)
                                   && line.Contains("OM_GATEWAY_PORT_LEGACY", StringComparison.Ordinal);
                if (isDefinition) continue;
                offenders.Add($"{Path.GetRelativePath(repo, path)}:{lineNo}: {line.Trim()}");
            }
        }

        filesChecked.Should().BeGreaterThan(0, "the lint must actually find the scripts/compose files");
        File.Exists(portsSh).Should().BeTrue("scripts/lib/ports.sh must exist");
        // Guard the allowed-definition itself: if someone deletes it, nothing is allowed.
        File.ReadAllLines(portsSh).Should()
            .Contain(l => l.Contains("OM_GATEWAY_PORT_LEGACY", StringComparison.Ordinal));
        offenders.Should().BeEmpty(
            "stale legacy gateway port 7480 found outside the OM_GATEWAY_PORT_LEGACY definition");
    }

    // Only the shell + compose + env-example sources that carry a gateway port default.
    // Docs (*.md) and C# test files are deliberately out of scope.
    private static IEnumerable<string> EnumerateTargets(string repo)
    {
        yield return Path.Combine(repo, "openmono");

        var scriptsDir = Path.Combine(repo, "scripts");
        if (Directory.Exists(scriptsDir))
            foreach (var f in Directory.EnumerateFiles(scriptsDir, "*.sh", SearchOption.AllDirectories))
                yield return f;

        var dockerDir = Path.Combine(repo, "docker");
        if (Directory.Exists(dockerDir))
        {
            foreach (var pat in new[] { "*.yml", "*.yaml" })
                foreach (var f in Directory.EnumerateFiles(dockerDir, pat, SearchOption.AllDirectories))
                    yield return f;
            var envExample = Path.Combine(dockerDir, ".env.example");
            if (File.Exists(envExample)) yield return envExample;
        }
    }
}
