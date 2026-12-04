using OpenMono.Cli.Git;
using Xunit;
using FluentAssertions;

namespace OpenMono.Tests.Git;

public class SessionSecretRegistryTests
{
    [Fact]
    public void Unlocked_PersistsAcrossPeeks_SessionScoped()
    {
        var sid = "s1";
        SessionSecretRegistry.ClearAll();
        SessionSecretRegistry.Attach(sid, "work", SshPassphraseGrant.Unlocked("p1"));

        SessionSecretRegistry.IsUnlocked(sid, "work").Should().BeTrue();
        SessionSecretRegistry.Peek(sid, "work")!.Passphrase.Should().Be("p1");
        // D1: unlike sudo's one-shot, an unlock covers the whole session.
        SessionSecretRegistry.Peek(sid, "work")!.Passphrase.Should().Be("p1");
    }

    [Fact]
    public void Refusal_IsConsumedOnce_SoNextCommandReprompts()
    {
        var sid = "s2";
        SessionSecretRegistry.ClearAll();
        SessionSecretRegistry.Attach(sid, "work", SshPassphraseGrant.Refused("nope"));

        SessionSecretRegistry.IsUnlocked(sid, "work").Should().BeFalse();
        var first = SessionSecretRegistry.Peek(sid, "work");
        first!.IsUnlocked.Should().BeFalse();
        first.Failure.Should().Be("nope");
        // Second peek — the one-shot refusal is gone so the next command prompts.
        SessionSecretRegistry.Peek(sid, "work").Should().BeNull();
    }

    [Fact]
    public void Profiles_AreIsolated_PerProfileKey()
    {
        var sid = "s3";
        SessionSecretRegistry.ClearAll();
        SessionSecretRegistry.Attach(sid, "work", SshPassphraseGrant.Unlocked("w-pass"));

        SessionSecretRegistry.IsUnlocked(sid, "work").Should().BeTrue();
        SessionSecretRegistry.IsUnlocked(sid, "personal").Should().BeFalse();
        SessionSecretRegistry.Peek(sid, "personal").Should().BeNull();
    }

    [Fact]
    public void ClearSession_WipesAllProfiles()
    {
        var sid = "s4";
        SessionSecretRegistry.ClearAll();
        SessionSecretRegistry.Attach(sid, "work", SshPassphraseGrant.Unlocked("a"));
        SessionSecretRegistry.Attach(sid, "personal", SshPassphraseGrant.Unlocked("b"));

        SessionSecretRegistry.ClearSession(sid);
        SessionSecretRegistry.IsUnlocked(sid, "work").Should().BeFalse();
        SessionSecretRegistry.IsUnlocked(sid, "personal").Should().BeFalse();
    }
}