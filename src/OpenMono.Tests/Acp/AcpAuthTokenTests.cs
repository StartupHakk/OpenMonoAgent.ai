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
    public void TryReadInstalled_DoesNotCreateAToken()
    {
        AcpAuthToken.TryReadInstalled(_dir).Should().BeNull();
        File.Exists(AcpAuthToken.PathFor(_dir)).Should().BeFalse();
    }
}
