using FluentAssertions;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// Workspace trust and user settings are mounted read-only into agent containers by every
/// launch path in this repo (compose service used by the launcher and the host bridge, and the
/// standalone wrapper), and the launch paths seed the files so Docker never creates directories.
/// </summary>
public sealed class AgentReadOnlyMountTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "openmono"))
                && File.Exists(Path.Combine(dir.FullName, "docker", "docker-compose.yml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([FindRepoRoot(), .. parts]));

    [Fact]
    public void Compose_AgentService_MountsSettingsAndTrustStoreReadOnly()
    {
        var compose = Read("docker", "docker-compose.yml");
        compose.Should().Contain("- ${HOME}/.openmono/settings.json:/home/agent/.openmono/settings.json:ro");
        compose.Should().Contain("- ${HOME}/.openmono/trusted-workspaces.json:/home/agent/.openmono/trusted-workspaces.json:ro");
    }

    [Fact]
    public void Compose_AgentService_MarksSettingsReadOnly_PreferencesComeThroughTheDataDirMount()
    {
        var compose = Read("docker", "docker-compose.yml");
        compose.Should().Contain("- OPENMONO_SETTINGS_READONLY=1");
        compose.Should().Contain("- ${HOME}/.openmono:/home/agent/.openmono");
        compose.Should().NotContain("preferences.json:/home/agent");
    }

    [Fact]
    public void Wrapper_SeedsPreferences_MigratesOnTheHost_AndMarksSettingsReadOnly()
    {
        var wrapper = Read("docker", "openmono-wrapper.sh");
        wrapper.Should().Contain("""printf '{\n  "version": 1\n}\n' > "${CONFIG_DIR}/preferences.json""");
        wrapper.Should().Contain("config migrate --preferences");
        wrapper.Should().Contain("\"OPENMONO_SETTINGS_READONLY=1\"");
        wrapper.Should().NotContain("preferences.json:/home/agent");
    }

    [Fact]
    public void Launcher_SeedsPreferences_AndMigratesBeforeTheSandbox()
    {
        var launcher = Read("openmono");
        launcher.Should().Contain("""printf '{\n  "version": 1\n}\n' > "${HOME}/.openmono/preferences.json""");
        var sandbox = launcher[launcher.IndexOf("cmd_agent_sandbox() {", StringComparison.Ordinal)..];
        sandbox[..600].Should().Contain("_migrate_preferences");
        launcher.Should().Contain("config migrate --preferences");
    }

    [Fact]
    public void Launcher_ConfigSetGetUnset_PreferenceKeys_UsePreferencesJson()
    {
        if (OperatingSystem.IsWindows() || !HaveJq()) return;
        var home = Path.Combine(Path.GetTempPath(), $"openmono-launcher-prefs-{Guid.NewGuid():N}");
        var data = Path.Combine(home, ".openmono");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), """{ "llm": { "model": "m" }, "git": { "default": "old" } }""");
        try
        {
            Bash(home, home, "config set git.default work").Code.Should().Be(0);
            Bash(home, home, "config set context.checkpoint_pct 0.7").Code.Should().Be(0);
            var prefs = File.ReadAllText(Path.Combine(data, "preferences.json"));
            prefs.Should().Contain("\"work\"").And.Contain("0.7");
            Bash(home, home, "config get git.default").Output.Trim().Should().Be("work");
            File.ReadAllText(Path.Combine(data, "settings.json")).Should().Contain("\"old\"");

            Bash(home, home, "config unset git.default").Code.Should().Be(0);
            File.ReadAllText(Path.Combine(data, "preferences.json")).Should().NotContain("\"work\"");
            File.ReadAllText(Path.Combine(data, "settings.json")).Should().NotContain("\"old\"");
        }
        finally { try { Directory.Delete(home, true); } catch { } }
    }

    [Fact]
    public void Wrapper_SessionMountsReadOnly_ConfigRunsOutsideSession()
    {
        var wrapper = Read("docker", "openmono-wrapper.sh");
        wrapper.Should().Contain("""-v "${CONFIG_DIR}/settings.json:/home/agent/.openmono/settings.json:ro""");
        wrapper.Should().Contain("""-v "${CONFIG_DIR}/trusted-workspaces.json:/home/agent/.openmono/trusted-workspaces.json:ro""");
        wrapper.Should().Contain("""if [[ "${1:-}" == "config" ]]""");
        wrapper.Should().Contain("--network none");
        wrapper.Should().Contain("""printf '{}\n' > "${CONFIG_DIR}/settings.json""");
    }

    [Fact]
    public void Launcher_SeedsFiles_AndHasTrustCommand()
    {
        var launcher = Read("openmono");
        launcher.Should().Contain("_seed_agent_ro_files()");
        launcher.Should().Contain("_cmd_config_trust()");
        launcher.Should().Contain("OPENMONO_TRUST_WORKSPACE=${OPENMONO_TRUST_WORKSPACE} is set");
        launcher.Should().MatchRegex(@"cmd_agent_sandbox\(\) \{[\s\S]{0,300}_seed_agent_ro_files");
    }

    [Fact]
    public void Launcher_ConfigTrust_ListAndRevoke_WorkOnHostStore()
    {
        if (!File.Exists("/bin/bash") || !HaveJq()) return;
        var home = Path.Combine(Path.GetTempPath(), $"openmono-launcher-trust-{Guid.NewGuid():N}");
        var ws = Path.Combine(home, "ws");
        Directory.CreateDirectory(Path.Combine(home, ".openmono"));
        Directory.CreateDirectory(ws);
        try
        {
            File.WriteAllText(Path.Combine(home, ".openmono", "trusted-workspaces.json"),
                "{\"version\":1,\"workspaces\":{\"" + ws + "\":{\"digest\":\"sha256:" + new string('d', 64) + "\",\"trusted_at\":\"2026-12-07T00:00:00Z\"},\"/other\":{\"digest\":\"sha256:" + new string('e', 64) + "\",\"trusted_at\":\"x\"}}}");
            var (listOut, listCode) = Bash(home, ws, "config trust list");
            listCode.Should().Be(0);
            listOut.Should().Contain($"* {ws}").And.Contain("/other");
            var (_, revokeCode) = Bash(home, ws, "config trust revoke");
            revokeCode.Should().Be(0);
            var store = File.ReadAllText(Path.Combine(home, ".openmono", "trusted-workspaces.json"));
            store.Should().NotContain(ws).And.Contain("/other");
            Bash(home, ws, "config trust revoke").Code.Should().NotBe(0);
        }
        finally { try { Directory.Delete(home, true); } catch { } }
    }

    [Fact]
    public void HostBridge_SeedsReadOnlyShadowFiles_WithoutOverwriting()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"openmono-bridge-seed-{Guid.NewGuid():N}");
        OpenMono.HostBridge.AgentContainer.SeedReadOnlyShadowFiles(dir);
        File.ReadAllText(Path.Combine(dir, "settings.json")).Trim().Should().Be("{}");
        OpenMono.Config.WorkspaceTrust.List(dir).Should().BeEmpty();
        OpenMono.Config.UserPreferences.Read(dir).Should().NotBeNull();
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(Path.Combine(dir, OpenMono.Config.UserPreferences.FileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(Path.Combine(dir, OpenMono.Config.WorkspaceTrust.FileName)).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File.WriteAllText(Path.Combine(dir, "settings.json"), """{ "web": { "enabled": true } }""");
        OpenMono.HostBridge.AgentContainer.SeedReadOnlyShadowFiles(dir);
        File.ReadAllText(Path.Combine(dir, "settings.json")).Should().Contain("enabled");
        try { Directory.Delete(dir, true); } catch { }
    }

    private static bool HaveJq()
        => new[] { "/usr/bin/jq", "/usr/local/bin/jq", "/opt/homebrew/bin/jq" }.Any(File.Exists);

    private static (string Output, int Code) Bash(string home, string cwd, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/bash", $"\"{Path.Combine(FindRepoRoot(), "openmono")}\" {args}")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["HOME"] = home;
        psi.Environment["PATH"] = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
        psi.Environment.Remove("OPENMONO_TRUST_WORKSPACE");
        psi.Environment["WORKSPACE"] = cwd;   // as `openmono agent` exports it
        using var p = System.Diagnostics.Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (output, p.ExitCode);
    }
}
