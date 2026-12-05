using FluentAssertions;
using OpenMono.Acp;

namespace OpenMono.Tests.Acp;

public sealed class AcpAuthTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "openmono-acp-token-" + Guid.NewGuid().ToString("N")[..8]);

    public AcpAuthTokenTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void LoadOrCreate_IsStable_AndOwnerOnly()
    {
        var first = AcpAuthToken.LoadOrCreate(_dir);
        var second = AcpAuthToken.LoadOrCreate(_dir);

        second.Value.Should().Be(first.Value);
        first.Value.Should().HaveLength(48);
        first.Matches(first.Value).Should().BeTrue();
        first.Matches(new string('b', first.Value.Length)).Should().BeFalse();
        first.Matches("short").Should().BeFalse();
        first.Matches(null).Should().BeFalse();

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(first.Path);
            mode.HasFlag(UnixFileMode.GroupRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.OtherRead).Should().BeFalse();
            mode.HasFlag(UnixFileMode.UserRead).Should().BeTrue();
        }
    }

    [Fact]
    public void EnvToken_SeedsANewFile_AndAMatchingEnvDoesNotWarn()
    {
        WithEnv("env-seeded-token-value", () =>
        {
            var warnings = new List<string>();
            AcpAuthToken.LoadOrCreate(_dir, warnings.Add).Value.Should().Be("env-seeded-token-value");
            AcpAuthToken.LoadOrCreate(_dir, warnings.Add).Value.Should().Be("env-seeded-token-value");
            warnings.Should().BeEmpty();
        });
    }

    [Fact]
    public void EnvToken_ThatDiffersFromTheFile_LogsAWarning_WithoutEitherValue()
    {
        var fileToken = AcpAuthToken.LoadOrCreate(_dir, null).Value;
        WithEnv("different-env-token-value", () =>
        {
            var warnings = new List<string>();
            var loaded = AcpAuthToken.LoadOrCreate(_dir, warnings.Add);

            loaded.Value.Should().Be(fileToken, "the existing file wins");
            warnings.Should().ContainSingle();
            warnings[0].Should().Contain(AcpAuthToken.EnvVar).And.Contain(AcpAuthToken.PathFor(_dir));
            warnings[0].Should().NotContain(fileToken).And.NotContain("different-env-token-value");
        });
    }

    [Fact]
    public void NoEnvToken_DoesNotWarn()
    {
        AcpAuthToken.LoadOrCreate(_dir, null);
        WithEnv(null, () =>
        {
            var warnings = new List<string>();
            AcpAuthToken.LoadOrCreate(_dir, warnings.Add);
            warnings.Should().BeEmpty();
        });
    }

    private static void WithEnv(string? value, Action body)
    {
        var saved = Environment.GetEnvironmentVariable(AcpAuthToken.EnvVar);
        Environment.SetEnvironmentVariable(AcpAuthToken.EnvVar, value);
        try { body(); }
        finally { Environment.SetEnvironmentVariable(AcpAuthToken.EnvVar, saved); }
    }

    [Fact]
    public void TryReadInstalled_DoesNotCreateAToken()
    {
        AcpAuthToken.TryReadInstalled(_dir).Should().BeNull();
        File.Exists(AcpAuthToken.PathFor(_dir)).Should().BeFalse();
    }
}
