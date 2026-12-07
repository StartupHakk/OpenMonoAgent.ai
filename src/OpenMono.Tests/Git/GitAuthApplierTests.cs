using System.Diagnostics;
using FluentAssertions;
using OpenMono.Cli.Git;
using OpenMono.Config;

namespace OpenMono.Tests.Git;

public class GitAuthApplierTests : IDisposable
{
    private readonly string _tempHome;
    private readonly Dictionary<string, string?> _savedEnv = [];

    private static readonly string[] EnvVars =
    [
        "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_CONFIG_KEY_1", "GIT_CONFIG_VALUE_1",
        "GIT_SSH_COMMAND", "GH_PAT_TEST", "HOME",
    ];

    public GitAuthApplierTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), $"openmono-git-applier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempHome, ".ssh"));

        foreach (var name in EnvVars)
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        // PathGuard and friends resolve ~/.ssh from the user profile; point it at
        // our temp home so the ssh-key containment check is deterministic.
        Environment.SetEnvironmentVariable("HOME", _tempHome);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    private static GitConfig Config(GitProfile profile, string name = "work", string? session = null)
        => new()
        {
            Default = name,
            SessionProfile = session,
            Profiles = { [name] = profile }
        };

    [Fact]
    public void NoProfile_ReturnsEmptyDict()
    {
        GitAuthApplier.ResolveEnvVars(new GitConfig())
            .Should().BeEmpty();
    }

    [Fact]
    public void UnknownProfile_Throws()
    {
        var act = () => GitAuthApplier.ResolveEnvVars(
            Config(new GitProfile { Type = "ssh" }, session: "ghost"));
        act.Should().Throw<ArgumentException>().WithMessage("*ghost*");
    }

    [Fact]
    public void HttpsProfile_ProducesCredentialConfigEntries()
    {
        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            User = "octocat",
            Token = "ghp_secret",
            Email = "jane@example.com",
        }));

        // credential.helper + username + password + user.name + user.email = 5
        vars["GIT_CONFIG_COUNT"].Should().Be("5");
        vars.Values.Should().Contain("credential.helper");
        vars.Values.Should().Contain("!true");
        vars.Values.Should().Contain("credential.https://github.com.username");
        vars.Values.Should().Contain("credential.https://github.com.password");
        vars.Values.Should().Contain("ghp_secret");
        vars.Values.Should().Contain("octocat");
        vars.Values.Should().Contain("user.email");
        vars.Values.Should().Contain("jane@example.com");
        vars.Should().NotContainKey("GIT_SSH_COMMAND");
    }

    [Fact]
    public void HttpsProfile_CustomHost_UsedInCredentialKeys()
    {
        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            Host = "gitlab.example.com",
            Token = "glpat_secret",
        }));

        vars.Values.Should().Contain("credential.https://gitlab.example.com.password");
        vars.Values.Should().NotContain("credential.https://github.com.password");
    }

    [Fact]
    public void HttpsProfile_TokenEnv_ReadsFromEnvironment()
    {
        Environment.SetEnvironmentVariable("GH_PAT_TEST", "env-token");
        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            TokenEnv = "GH_PAT_TEST",
        }));

        vars.Values.Should().Contain("env-token");
    }

    [Fact]
    public void HttpsProfile_TokenEnvUnset_Throws()
    {
        var act = () => GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            TokenEnv = "GH_PAT_TEST",
        }));
        act.Should().Throw<ArgumentException>().WithMessage("*GH_PAT_TEST*");
    }

    [Fact]
    public void HttpsProfile_NoTokenAtAll_Throws()
    {
        var act = () => GitAuthApplier.ResolveEnvVars(Config(new GitProfile { Type = "https" }));
        act.Should().Throw<ArgumentException>().WithMessage("*token*");
    }

    [Fact]
    public void SshProfile_OverridesGitSshCommand()
    {
        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "ssh",
            SshKey = "~/.ssh/id_ed25519_work",
        }));

        vars.Should().ContainKey("GIT_SSH_COMMAND");
        vars["GIT_SSH_COMMAND"].Should()
            .Be($"ssh -i '{Path.Combine(_tempHome, ".ssh", "id_ed25519_work")}' " +
                "-o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=accept-new");
        vars["GIT_CONFIG_COUNT"].Should().Be("0");
    }

    [Fact]
    public void SshProfile_WithEphemeralPassphrase_UsesAskpassNotBatchMode()
    {
        // Use-time passphrase: no BatchMode, and the askpass helper + env are wired.
        // The passphrase is the EPHEMERAL argument, never a profile property.
        var profile = new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519_work" };
        var vars = GitAuthApplier.BuildEnvVars(profile, "s3cret");

        vars.Should().ContainKey("GIT_SSH_COMMAND");
        vars["GIT_SSH_COMMAND"].Should().NotContain("BatchMode");
        vars.Should().ContainKey("SSH_ASKPASS");
        vars["SSH_ASKPASS_REQUIRE"].Should().Be("force");
        vars["OPENMONO_SSH_PASS"].Should().Be("s3cret");
    }

    [Fact]
    public void SshProfile_AskpassHelper_LivesUnderDataDir_NotTemp()
    {
        var profile = new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519_work" };
        var vars = GitAuthApplier.BuildEnvVars(profile, "s3cret");

        vars.Should().ContainKey("SSH_ASKPASS");
        // The intent is "inside the private .openmono data dir, never a bare
        // shared /tmp path". The fixture's private HOME lives under the OS
        // temp dir, so NotContain(Path.GetTempPath()) can never pass here —
        // pin the data-dir shape instead (a shared /tmp file cannot match).
        vars["SSH_ASKPASS"].Should().Contain(Path.Combine(".openmono", "git-askpass"));
        Path.GetFileName(Path.GetDirectoryName(vars["SSH_ASKPASS"]))
            .Should().Be("git-askpass", "the helper lives in its own 0700 dir, not a shared one");
    }

    [Fact]
    public void SshProfile_KeyPathTraversal_IsRejected()
    {
        // AUDIT #1: a profile (planted via a repo or edited by hand) must not
        // point the ssh key outside the sanctioned dirs with '..' traversal.
        var act = () => GitAuthApplier.BuildEnvVars(
            new GitProfile { Type = "ssh", SshKey = "openmono://../../etc/passwd" }, sshPassphrase: null);
        act.Should().Throw<ArgumentException>().WithMessage("*outside the OpenMono data dir*");

        act = () => GitAuthApplier.BuildEnvVars(
            new GitProfile { Type = "ssh", SshKey = "~/../../tmp/evil" }, sshPassphrase: null);
        act.Should().Throw<ArgumentException>().WithMessage("*must live under ~/.ssh*");
    }

    [Fact]
    public void VerifyPassphrase_ContainingQuotes_VerifiesExactly()
    {
        // AUDIT #2: the passphrase used to round-trip through a shell string,
        // so a quote broke (or injected into) ssh-keygen's args and verify
        // failed for every real quote/space passphrase. Verification now feeds
        // ssh-keygen through SSH_ASKPASS (never -P / argv). The exact passphrase
        // must still verify and a wrong one must not.
        var pass = "p'a ss\"w0rd";
        var keyPath = Path.Combine(_tempHome, ".ssh", "quoted_key");
        var psi = new ProcessStartInfo("ssh-keygen")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-t", "ed25519", "-N", pass, "-C", "test", "-f", keyPath, "-q" })
            psi.ArgumentList.Add(a);
        using var gen = Process.Start(psi);
        if (gen is null) return;                       // ssh-keygen unavailable
        gen.WaitForExit(15_000);
        if (gen.ExitCode != 0) return;                 // ssh-keygen unavailable

        var real = "/usr/bin/ssh-keygen";
        if (!File.Exists(real)) return;
        if (OperatingSystem.IsWindows())
        {
            GitAuthApplier.VerifyPassphrase(keyPath, pass).Should().BeTrue();
            GitAuthApplier.VerifyPassphrase(keyPath, pass + "x").Should().BeFalse();
            return;
        }
        var binDir = Path.Combine(_tempHome, "bin-real");
        Directory.CreateDirectory(binDir);
        var log = Path.Combine(_tempHome, "real-argv");
        var wrap = Path.Combine(binDir, "ssh-keygen");
        File.WriteAllText(wrap,
            "#!/bin/sh\n" +
            "printf '%s\\0' \"$0\" \"$@\" >> \"$OPENMONO_ARGV_LOG\"\n" +
            "tr '\\0' '\\n' < /proc/self/cmdline >> \"$OPENMONO_ARGV_LOG.cmdline\"\n" +
            "printf '\\n' >> \"$OPENMONO_ARGV_LOG.cmdline\"\n" +
            "exec \"" + real + "\" \"$@\"\n");
        File.SetUnixFileMode(wrap,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var savedPath = Environment.GetEnvironmentVariable("PATH");
        var savedLog = Environment.GetEnvironmentVariable("OPENMONO_ARGV_LOG");
        Environment.SetEnvironmentVariable("OPENMONO_ARGV_LOG", log);
        Environment.SetEnvironmentVariable("PATH", binDir + Path.PathSeparator + (savedPath ?? ""));
        try
        {
            GitAuthApplier.VerifyPassphrase(keyPath, pass).Should().BeTrue();
            GitAuthApplier.VerifyPassphrase(keyPath, pass + "x").Should().BeFalse();
            // Pre-8.4 path: askpass plus stdin. On 9.6 askpass still wins;
            // the passphrase must still not be an argument.
            GitAuthApplier.AskpassRequireOverride = false;
            GitAuthApplier.VerifyPassphrase(keyPath, pass).Should().BeTrue();
            GitAuthApplier.VerifyPassphrase(keyPath, pass + "x").Should().BeFalse();
        }
        finally
        {
            GitAuthApplier.AskpassRequireOverride = null;
            Environment.SetEnvironmentVariable("PATH", savedPath);
            Environment.SetEnvironmentVariable("OPENMONO_ARGV_LOG", savedLog);
        }

        var recorded = File.ReadAllText(log) + File.ReadAllText(log + ".cmdline");
        recorded.Should().NotContain(pass);
        recorded.Should().NotContain("-P");
    }

    [Fact]
    public void VerifyPassphrase_DoesNotPutPassphraseOnArgumentList()
    {
        // The passphrase used to be ssh-keygen's -P argument, visible in ps
        // and /proc/<pid>/cmdline. A PATH stand-in records the real argv of
        // the process VerifyPassphrase starts.
        var pass = "p'a ss\"w0rd-NOT-IN-ARGV";
        var binDir = Path.Combine(_tempHome, "bin");
        Directory.CreateDirectory(binDir);
        var log = Path.Combine(_tempHome, "argv-log");
        var fake = Path.Combine(binDir, "ssh-keygen");
        File.WriteAllText(fake,
            "#!/bin/sh\n" +
            "printf '%s\\n' \"$SSH_ASKPASS\" > \"$OPENMONO_ARGV_LOG.askpasspath\"\n" +
            "if [ -n \"$SSH_ASKPASS\" ] && [ -f \"$SSH_ASKPASS\" ]; then\n" +
            "  cp \"$SSH_ASKPASS\" \"$OPENMONO_ARGV_LOG.askpass\"\n" +
            "  stat -c '%a' \"$SSH_ASKPASS\" > \"$OPENMONO_ARGV_LOG.mode\"\n" +
            "  stat -c '%a' \"$(dirname \"$SSH_ASKPASS\")\" > \"$OPENMONO_ARGV_LOG.dirmode\"\n" +
            "fi\n" +
            ": > \"$OPENMONO_ARGV_LOG\"\n" +
            "for arg in \"$@\"; do printf '%s\\n' \"$arg\" >> \"$OPENMONO_ARGV_LOG\"; done\n" +
            "exit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fake,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var keyPath = Path.Combine(_tempHome, ".ssh", "argv_key");
        File.WriteAllText(keyPath, "not-a-real-key");

        var savedPath = Environment.GetEnvironmentVariable("PATH");
        var savedLog = Environment.GetEnvironmentVariable("OPENMONO_ARGV_LOG");
        Environment.SetEnvironmentVariable("OPENMONO_ARGV_LOG", log);
        Environment.SetEnvironmentVariable("PATH", binDir + Path.PathSeparator + (savedPath ?? ""));
        try
        {
            GitAuthApplier.VerifyPassphrase(keyPath, pass).Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", savedPath);
            Environment.SetEnvironmentVariable("OPENMONO_ARGV_LOG", savedLog);
        }

        var args = File.ReadAllLines(log);
        args.Should().Equal("-y", "-f", keyPath);
        string.Join("\n", args).Should().NotContain(pass);
        args.Should().NotContain(pass);
        args.Should().NotContain("-P");

        var askpassCopy = File.ReadAllText(log + ".askpass");
        askpassCopy.Should().NotContain(pass);
        askpassCopy.Should().Contain("OPENMONO_SSH_PASS");
        File.ReadAllText(log + ".mode").Trim().Should().Be("700");
        File.ReadAllText(log + ".dirmode").Trim().Should().Be("700");

        var askpassPath = File.ReadAllText(log + ".askpasspath").Trim();
        File.Exists(askpassPath).Should().BeFalse("the temp askpass script is removed after verify");
        var askpassDir = Path.GetDirectoryName(askpassPath);
        askpassDir.Should().NotBeNullOrEmpty();
        Directory.Exists(askpassDir).Should().BeFalse();
    }

    [Theory]
    [InlineData("OpenSSH_8.3p1", false)]
    [InlineData("OpenSSH_8.4p1", true)]
    [InlineData("OpenSSH_9.6p1 Ubuntu-3ubuntu13.20, OpenSSL 3.0.13", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SshSupportsAskpassRequire_ReadsOpenSshBanner(string? banner, bool expected)
        => GitAuthApplier.SshSupportsAskpassRequire(banner).Should().Be(expected);

    [Fact]
    public void HttpsProfile_NonGitAuthCommand_OmitsCredentialSecrets()
    {
        var profile = new GitProfile
        {
            Type = "https",
            User = "jane",
            Token = "ghp_secret",
            Email = "jane@work.dev",
        };
        var vars = GitAuthApplier.BuildEnvVars(profile, sshPassphrase: null, gitAuthCommand: false);

        // A plain command (env, npm install, build) must never see the PAT...
        vars.Values.Should().NotContain("credential.https://github.com.password");
        vars.Values.Should().NotContain("ghp_secret");
        vars.Values.Should().NotContain("credential.helper");
        // ...but identity stays: harmless and needed for local commits.
        vars.Values.Should().Contain("user.name").And.Contain("jane");
        vars.Values.Should().Contain("user.email").And.Contain("jane@work.dev");
    }

    [Fact]
    public void HttpsProfile_NonGitAuthCommand_UnsetTokenEnv_KeepsIdentity()
    {
        // AUDIT #13: a local command (git commit) never consults the HTTPS
        // credential, so the token must not even be resolved — an unset
        // token_env threw, ApplyTo degraded to an empty env, and the commit
        // lost its user.name/user.email identity.
        var profile = new GitProfile
        {
            Type = "https",
            TokenEnv = "GH_PAT_TEST", // never set in this fixture
            User = "jane",
            Email = "jane@work.dev",
        };
        var vars = GitAuthApplier.BuildEnvVars(profile, sshPassphrase: null, gitAuthCommand: false);

        vars.Values.Should().Contain("user.name").And.Contain("jane");
        vars.Values.Should().Contain("user.email").And.Contain("jane@work.dev");
        vars.Values.Should().NotContain("credential.helper");
    }

    [Fact]
    public void HttpsProfile_GitAuthCommand_StillInjectsCredentials()
    {
        var profile = new GitProfile { Type = "https", User = "jane", Token = "ghp_secret" };
        var vars = GitAuthApplier.BuildEnvVars(profile, sshPassphrase: null, gitAuthCommand: true);

        vars.Values.Should().Contain("credential.https://github.com.password");
        vars.Values.Should().Contain("ghp_secret");
    }

    [Fact]
    public void SshProfile_WithoutPassphrase_KeepsBatchMode()
    {
        var profile = new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519_work" };
        var vars = GitAuthApplier.BuildEnvVars(profile, null);

        vars["GIT_SSH_COMMAND"].Should().Contain("BatchMode=yes");
        vars.Should().NotContainKey("OPENMONO_SSH_PASS");
        vars.Should().NotContainKey("SSH_ASKPASS");
    }

    [Fact]
    public void SshProfile_IdentityVars_Emitted()
    {
        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "ssh",
            SshKey = "~/.ssh/id_ed25519_work",
            User = "Jane",
            Email = "jane@work.dev",
        }));

        vars["GIT_CONFIG_COUNT"].Should().Be("2");
        vars.Values.Should().Contain("user.name").And.Contain("Jane");
        vars.Values.Should().Contain("user.email").And.Contain("jane@work.dev");
    }

    [Fact]
    public void SshProfile_KeyOutsideSshDir_Throws()
    {
        var act = () => GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "ssh",
            SshKey = "/etc/secrets/key",
        }));
        act.Should().Throw<ArgumentException>().WithMessage("*~/.ssh*");
    }

    [Fact]
    public void SshProfile_MissingKey_Throws()
    {
        var act = () => GitAuthApplier.ResolveEnvVars(Config(new GitProfile { Type = "ssh" }));
        act.Should().Throw<ArgumentException>().WithMessage("*ssh_key*");
    }

    [Fact]
    public void InheritedLauncherConfig_IsAppendedNotClobbered()
    {
        // The container launcher exports safe.directory before the agent starts.
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "safe.directory");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "/workspace");

        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            Token = "ghp_secret",
        }));

        // 1 inherited + 3 profile (no identity on this profile) = 4
        vars["GIT_CONFIG_COUNT"].Should().Be("4");
        // The inherited triplet survives as entry 0.
        vars["GIT_CONFIG_KEY_0"].Should().Be("safe.directory");
        vars["GIT_CONFIG_VALUE_0"].Should().Be("/workspace");
        vars.Values.Should().Contain("credential.helper").And.Contain("!true");
    }

    [Fact]
    public void InheritedCredentialHelper_IsDropped()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "2");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "safe.directory");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "/workspace");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_1", "credential.helper");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_1", "store");

        var vars = GitAuthApplier.ResolveEnvVars(Config(new GitProfile
        {
            Type = "https",
            Token = "ghp_secret",
        }));

        // 2 inherited - 1 dropped + 3 profile (no identity) = 4
        vars["GIT_CONFIG_COUNT"].Should().Be("4");
        vars.Values.Should().NotContain("store");
        vars.Values.Should().Contain("!true");
    }

    [Fact]
    public void ResolveEnvVarsFor_NullName_ReturnsEmpty()
    {
        GitAuthApplier.ResolveEnvVarsFor(null, Config(new GitProfile { Type = "https", Token = "t" }))
            .Should().BeEmpty();
    }

    [Fact]
    public void ResolveEnvVarsFor_UnknownName_ReturnsEmpty()
    {
        // Per-child path: a name that is not a configured profile degrades to a
        // silent no-op (host pass-through) rather than throwing.
        GitAuthApplier.ResolveEnvVarsFor("ghost", Config(new GitProfile { Type = "https", Token = "t" }))
            .Should().BeEmpty();
    }

    [Fact]
    public void ResolveEnvVarsFor_InvalidType_ReturnsEmpty()
    {
        var config = Config(new GitProfile { Type = "carrier-pigeon" });
        GitAuthApplier.ResolveEnvVarsFor("work", config).Should().BeEmpty();
    }

    [Fact]
    public void ResolveEnvVarsFor_ValidName_MatchesBuildEnvVars()
    {
        var profile = new GitProfile { Type = "https", User = "octocat", Token = "ghp_secret" };
        GitAuthApplier.ResolveEnvVarsFor("work", Config(profile))
            .Should().BeEquivalentTo(GitAuthApplier.BuildEnvVars(profile));
    }

    [Fact]
    public void ResolveSshKeyFor_NullName_ReturnsNull()
    {
        GitAuthApplier.ResolveSshKeyFor(null, Config(new GitProfile { Type = "ssh", SshKey = "~/.ssh/k" }))
            .Should().BeNull();
    }

    [Fact]
    public void ResolveSshKeyFor_UnknownName_ReturnsNull()
    {
        GitAuthApplier.ResolveSshKeyFor("ghost", Config(new GitProfile { Type = "ssh", SshKey = "~/.ssh/k" }))
            .Should().BeNull();
    }

    [Fact]
    public void ResolveSshKeyFor_NonSshProfile_ReturnsNull()
    {
        GitAuthApplier.ResolveSshKeyFor("work", Config(new GitProfile { Type = "https", Token = "t" }))
            .Should().BeNull();
    }

    [Fact]
    public void ResolveSshKeyFor_SshProfile_ReturnsExpandedKeyPath()
    {
        GitAuthApplier.ResolveSshKeyFor("work", Config(new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519_work" }))
            .Should().Be(Path.Combine(_tempHome, ".ssh", "id_ed25519_work"));
    }

    [Fact]
    public void ResolveSshKeyFor_ResolvesSessionMetaName_ThatEnvPathCannotSee()
    {
        // Regression: an extension-set profile lives on session meta (ACP POST
        // /sessions/{id}/git), NOT the OPENMONO_GIT_PROFILE env or git.default. The
        // env-only ResolveSelectedSshKey is blind to it and returned null, which
        // silently skipped the passphrase pause so a protected key fell through to
        // BatchMode and died with "Permission denied (publickey)". ResolveSshKeyFor
        // must resolve the key by the session's chosen name even when the env path
        // resolves nothing — the whole point of the fix.
        var config = new GitConfig
        {
            Profiles = { ["shgl"] = new GitProfile { Type = "ssh", SshKey = "~/.ssh/id_ed25519_shgl" } }
        };
        GitAuthApplier.ResolveSelectedSshKey(config).Should().BeNull();
        GitAuthApplier.ResolveSshKeyFor("shgl", config)
            .Should().Be(Path.Combine(_tempHome, ".ssh", "id_ed25519_shgl"));
    }

    [Fact]
    public void ApplyTo_LayersGitVarsOntoStartInfo()
    {
        var psi = new ProcessStartInfo { FileName = "/bin/bash" };
        GitAuthApplier.ApplyTo(psi, "work", Config(new GitProfile
        {
            Type = "https",
            Token = "ghp_secret",
        }));

        psi.Environment["GIT_CONFIG_COUNT"].Should().Be("3");
        psi.Environment.Should().ContainValues("credential.helper", "!true");
    }

    [Fact]
    public void ApplyTo_NullName_IsNoOp()
    {
        var psi = new ProcessStartInfo { FileName = "/bin/bash" };
        GitAuthApplier.ApplyTo(psi, null, Config(new GitProfile { Type = "https", Token = "t" }));
        psi.Environment.Should().NotContainKey("GIT_CONFIG_COUNT");
    }

    [Fact]
    public void ApplyTo_UnknownName_IsNoOp()
    {
        var psi = new ProcessStartInfo { FileName = "/bin/bash" };
        GitAuthApplier.ApplyTo(psi, "ghost", Config(new GitProfile { Type = "https", Token = "t" }));
        psi.Environment.Should().NotContainKey("GIT_CONFIG_COUNT");
    }

    [Fact]
    public void ApplyTo_WritesOnlyToStartInfo_NotProcessEnv()
    {
        // ApplyTo layers onto the child's ProcessStartInfo and must NOT mutate the
        // agent process environment (unlike the old startup-only Apply): other
        // sessions in the same process must keep their own git identity.
        var psi = new ProcessStartInfo { FileName = "/bin/bash" };
        GitAuthApplier.ApplyTo(psi, "work", Config(new GitProfile { Type = "https", Token = "t" }));

        psi.Environment["GIT_CONFIG_COUNT"].Should().Be("3");
        Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT").Should().BeNull();
    }

    [Fact]
    public void ResolveEnvVars_SessionSelection_ResolvesToProfileEnv()
    {
        var config = Config(new GitProfile { Type = "https", Token = "ghp_secret" },
            name: "work", session: "work");
        GitAuthApplier.ResolveEnvVars(config)["GIT_CONFIG_COUNT"].Should().Be("3");
    }
}
