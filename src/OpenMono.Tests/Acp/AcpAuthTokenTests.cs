using FluentAssertions;
using Microsoft.AspNetCore.Http;
using OpenMono.Acp;

namespace OpenMono.Tests.Acp;

/// <summary>
/// Per-container ACP tokens: fresh on every start (restart rotates), written 0600 to the
/// container's own token directory, never to the shared data dir or the environment.
/// </summary>
[Collection("AcpTokenEnv")]
public sealed class AcpAuthTokenTests : IDisposable
{
    private const int Port = 7475;
    private static readonly IReadOnlySet<int> Ports = new HashSet<int> { Port };
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openmono-acp-token-" + Guid.NewGuid().ToString("N")[..8]);

    public AcpAuthTokenTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Dir(string name) => Path.Combine(_root, name);

    private static HttpRequest Request(string bearer)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Host = HostString.FromUriComponent($"127.0.0.1:{Port}");
        ctx.Request.Headers.Authorization = $"Bearer {bearer}";
        return ctx.Request;
    }

    private static int? GuardStatus(AcpAuthToken server, string presented)
        => AcpRequestGuard.Evaluate(Request(presented), server, Ports)?.Status;

    [Fact]
    public void CreateForRun_WritesAFreshOwnerOnlyToken()
    {
        var t = AcpAuthToken.CreateForRun(Port, Dir("a"));

        t.Value.Should().HaveLength(48);
        t.Path.Should().Be(Path.Combine(Dir("a"), AcpAuthToken.FileName));
        File.ReadAllText(t.Path).Trim().Should().Be(t.Value);
        t.Matches(t.Value).Should().BeTrue();
        t.Matches(new string('b', t.Value.Length)).Should().BeFalse();
        t.Matches("short").Should().BeFalse();
        t.Matches(null).Should().BeFalse();
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(t.Path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(Dir("a")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Restart_RotatesTheToken_AndTheOldOneIsRejected()
    {
        var first = AcpAuthToken.CreateForRun(Port, Dir("c1"));
        var restarted = AcpAuthToken.CreateForRun(Port, Dir("c1"));

        restarted.Value.Should().NotBe(first.Value);
        File.ReadAllText(restarted.Path).Trim().Should().Be(restarted.Value, "the file holds only the current run's token");
        GuardStatus(restarted, first.Value).Should().Be(StatusCodes.Status401Unauthorized);
        GuardStatus(restarted, restarted.Value).Should().BeNull();
    }

    [Fact]
    public void OneContainersToken_DoesNotWorkAgainstAnother()
    {
        var a = AcpAuthToken.CreateForRun(Port, Dir("container-a"));
        var b = AcpAuthToken.CreateForRun(Port, Dir("container-b"));

        a.Value.Should().NotBe(b.Value);
        GuardStatus(b, a.Value).Should().Be(StatusCodes.Status401Unauthorized);
        GuardStatus(a, b.Value).Should().Be(StatusCodes.Status401Unauthorized);
        GuardStatus(a, a.Value).Should().BeNull();
        GuardStatus(b, b.Value).Should().BeNull();
    }

    [Fact]
    public void LegacySharedTokenFile_IsNotUsed_AndLeftUntouched()
    {
        var dataDir = Dir("data");
        Directory.CreateDirectory(dataDir);
        var legacy = AcpAuthToken.LegacyPathFor(dataDir);
        File.WriteAllText(legacy, "legacy-shared-token-value\n");
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(legacy, stamp);

        var infos = new List<string>();
        var t = AcpAuthToken.CreateForRun(Port, Dir("run"), dataDir, infos.Add);

        t.Value.Should().NotBe("legacy-shared-token-value");
        t.Path.Should().NotBe(legacy);
        File.ReadAllText(legacy).Should().Be("legacy-shared-token-value\n");
        File.GetLastWriteTimeUtc(legacy).Should().Be(stamp);
        GuardStatus(t, "legacy-shared-token-value").Should().Be(StatusCodes.Status401Unauthorized);
        infos.Should().ContainSingle().Which.Should().Contain(legacy).And.Contain("left untouched")
            .And.NotContain("legacy-shared-token-value");
    }

    [Fact]
    public void LegacyEnvToken_IsIgnored_WithAWarningThatNamesNoValue()
    {
        WithEnv(AcpAuthToken.LegacyEnvVar, "env-token-value", () =>
        {
            var warnings = new List<string>();
            var t = AcpAuthToken.CreateForRun(Port, Dir("env"), warn: warnings.Add);
            t.Value.Should().NotBe("env-token-value");
            warnings.Should().ContainSingle().Which.Should().Contain(AcpAuthToken.LegacyEnvVar)
                .And.NotContain("env-token-value");
        });
    }

    [Fact]
    public void TokenDirEnv_PointsTheServerAtItsMount()
    {
        WithEnv(AcpAuthToken.DirEnvVar, Dir("mount"), () =>
        {
            var t = AcpAuthToken.CreateForRun(Port);
            t.Path.Should().Be(Path.Combine(Dir("mount"), AcpAuthToken.FileName));
        });
    }

    [Fact]
    public void HostSide_PerPortDirectory_RoundTripsForClients()
    {
        WithEnv("XDG_STATE_HOME", Dir("state"), () =>
        WithEnv(AcpAuthToken.DirEnvVar, null, () =>
        {
            const int portA = 47101, portB = 47102;
            var dirA = AcpAuthToken.PrepareHostDirForPort(portA);
            dirA.Should().Be(Path.Combine(Dir("state"), "openmono", "acp", $"port-{portA}"));
            AcpAuthToken.TryReadForPort(portA).Should().BeNull("nothing is written before the agent starts");

            var a = AcpAuthToken.CreateForRun(portA);   // as the agent publishing portA would
            var b = AcpAuthToken.CreateForRun(portB);

            AcpAuthToken.TryReadForPort(portA).Should().Be(a.Value);
            AcpAuthToken.TryReadForEndpoint($"http://127.0.0.1:{portB}").Should().Be(b.Value);
            AcpAuthToken.TryReadForPort(portA).Should().NotBe(AcpAuthToken.TryReadForPort(portB));

            // Preparing the directory for a new container start drops the previous token.
            AcpAuthToken.PrepareHostDirForPort(portA);
            AcpAuthToken.TryReadForPort(portA).Should().BeNull();
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(dirA).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }));
    }

    [Fact]
    public void UnwritableTokenDir_FallsBackToAPrivateTempDir()
    {
        if (OperatingSystem.IsWindows()) return;
        var blocker = Dir("not-a-dir");
        File.WriteAllText(blocker, "file in the way");
        var warnings = new List<string>();

        var t = AcpAuthToken.CreateForRun(Port, Path.Combine(blocker, "sub"), warn: warnings.Add);

        File.ReadAllText(t.Path).Trim().Should().Be(t.Value);
        t.Path.Should().StartWith(Path.GetTempPath());
        warnings.Should().ContainSingle().Which.Should().NotContain(t.Value);
        try { Directory.Delete(Path.GetDirectoryName(t.Path)!, recursive: true); } catch { }
    }

    private static void WithEnv(string name, string? value, Action body)
    {
        var saved = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        try { body(); }
        finally { Environment.SetEnvironmentVariable(name, saved); }
    }
}

[CollectionDefinition("AcpTokenEnv", DisableParallelization = true)]
public sealed class AcpTokenEnvCollection { }
