using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;

namespace OpenMono.Tests.Config;

/// <summary>`openmono config trust list|status|grant|revoke`.</summary>
[Collection("WebGatewayProbe")]
public sealed class ConfigTrustCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"openmono-trustcmd-{Guid.NewGuid():N}");
    private readonly string _data;
    private readonly string _repo;
    private readonly Dictionary<string, string?> _env = [];

    public ConfigTrustCommandTests()
    {
        _data = Path.Combine(_root, "data");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(Path.Combine(_repo, ".openmono"));
        foreach (var name in new[] { "OPENMONO_DATA_DIR", "OPENMONO_TRUST_WORKSPACE", "OPENMONO_HOST_WORKSPACE", "OPENMONO_ENDPOINT", "OPENMONO_WORKSPACE" })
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

    private (string Output, int Code) Run(params string[] args)
        => ConfigCommand.Trust(args, _repo, new StringReader(""), interactive: false);

    private string Key => WorkspaceTrust.WorkspaceKey(_repo);

    private void HeldProject() => File.WriteAllText(Path.Combine(_repo, ".openmono", "settings.json"),
        """{ "mcp_servers": { "x": { "command": "/bin/echo", "args": ["hi"] } } }""");

    [Fact]
    public void List_Empty() => Run("list").Output.Should().Contain("No trusted workspaces");

    [Fact]
    public void List_MarksCurrentFolder_AndShortensDigest()
    {
        WorkspaceTrust.Trust(_data, Key, "sha256:" + new string('a', 64));
        WorkspaceTrust.Trust(_data, "/elsewhere", "sha256:" + new string('b', 64));
        var (output, code) = Run("list");
        code.Should().Be(0);
        output.Should().Contain($"* {Key}").And.Contain("  /elsewhere").And.Contain("sha256:aaaaaaaaaaaa…");
        output.Should().NotContain(new string('a', 64));
    }

    [Fact]
    public void List_WarnsLoudly_WhenEnvOverrideSet()
    {
        Environment.SetEnvironmentVariable("OPENMONO_TRUST_WORKSPACE", "1");
        Run("list").Output.Should().StartWith("WARNING: OPENMONO_TRUST_WORKSPACE=1");
    }

    [Fact]
    public void Grant_NonInteractive_WithoutYes_RefusesAndListsItems()
    {
        HeldProject();
        var (output, code) = Run("grant");
        code.Should().Be(2);
        output.Should().Contain("MCP server 'x' starts: /bin/echo hi").And.Contain("--yes");
        WorkspaceTrust.List(_data).Should().BeEmpty();
    }

    [Fact]
    public void Grant_Yes_TrustsCurrentDigest_ThenAgentApplies()
    {
        HeldProject();
        Run("grant", "--yes").Code.Should().Be(0);
        var cfg = ConfigLoader.Load(_repo);
        cfg.ProjectTrust!.Applied.Should().BeTrue();
        cfg.McpServers.Should().ContainKey("x");
        Run("grant", "--yes").Output.Should().Contain("Already trusted");
    }

    [Fact]
    public void Grant_NothingHeld() => Run("grant", "--yes").Output.Should().Contain("Nothing to trust");

    [Fact]
    public void Status_ReportsHeldItems()
    {
        HeldProject();
        Run("status").Output.Should().Contain("Not trusted").And.Contain("MCP server 'x'");
    }

    [Fact]
    public void Revoke_CurrentFolder()
    {
        WorkspaceTrust.Trust(_data, Key, "sha256:" + new string('a', 64));
        Run("revoke").Code.Should().Be(0);
        WorkspaceTrust.List(_data).Should().BeEmpty();
        Run("revoke").Code.Should().Be(1);
    }

    [Fact]
    public void Revoke_Path_And_All()
    {
        WorkspaceTrust.Trust(_data, "/x/one", "sha256:" + new string('1', 64));
        WorkspaceTrust.Trust(_data, "/x/two", "sha256:" + new string('2', 64));
        WorkspaceTrust.Trust(_data, "/x/three", "sha256:" + new string('3', 64));
        Run("revoke", "/x/one").Code.Should().Be(0);
        WorkspaceTrust.List(_data).Select(e => e.Workspace).Should().Equal("/x/three", "/x/two");
        Run("revoke", "--all").Output.Should().Contain("2 workspace(s)");
        WorkspaceTrust.List(_data).Should().BeEmpty();
    }

    [Fact]
    public void Grant_ReadOnlyStore_ReportsHostSide()
    {
        HeldProject();
        Directory.CreateDirectory(WorkspaceTrust.StorePath(_data));
        var (output, code) = Run("grant", "--yes");
        code.Should().Be(1);
        output.Should().Contain("cannot be written").And.Contain("on the host");
    }

    [Fact]
    public void UnknownSubcommand_PrintsUsage() => Run("bogus").Code.Should().Be(2);
}
