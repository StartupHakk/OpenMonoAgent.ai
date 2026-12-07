using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;

namespace OpenMono.Tests.Acp;

/// <summary>Shape of the read-only ACP workspace-trust status.</summary>
[Collection("WebGatewayProbe")]
public sealed class WorkspaceTrustViewTests
{
    private static ProjectTrustStatus Status(bool applied, WorkspaceTrustSource by, params ProjectHeldItem[] items) => new()
    {
        WorkspacePath = "/Users/me/repo",
        SettingsPath = "/workspace/.openmono/settings.json",
        Digest = "sha256:" + new string('c', 64),
        Summary = items.Select(i => i.Text).ToList(),
        Items = items,
        Applied = applied,
        AppliedBy = by,
    };

    private static AppConfig Config(ProjectTrustStatus? t) => new() { WorkingDirectory = "/workspace", ProjectTrust = t };

    [Fact]
    public void None_WhenNothingHeld()
    {
        var v = WorkspaceTrustView.Build(Config(null));
        v.State.Should().Be("none");
        v.HeldCount.Should().Be(0);
        v.Digest.Should().BeNull();
        v.ReadOnly.Should().BeTrue();
        WorkspaceTrustView.Summary(Config(null)).State.Should().Be("none");
    }

    [Fact]
    public void Held_ReportsKeyDigestKindsAndHostPath()
    {
        var v = WorkspaceTrustView.Build(Config(Status(false, WorkspaceTrustSource.None,
            new ProjectHeldItem(ProjectHeldKinds.McpServer, "MCP server 'x' starts: /bin/echo"),
            new ProjectHeldItem(ProjectHeldKinds.Hook, "PreToolUse hook runs in bash: echo"),
            new ProjectHeldItem(ProjectHeldKinds.McpServer, "MCP server 'y' starts: /bin/true"))));
        v.State.Should().Be("held");
        v.Applied.Should().BeFalse();
        v.AppliedBy.Should().BeNull();
        v.WorkspaceKey.Should().Be("/Users/me/repo");
        v.HostSettingsPath.Should().Be("/Users/me/repo/.openmono/settings.json");
        v.Digest.Should().MatchRegex("^sha256:[0-9a-f]{64}$");
        v.HeldCount.Should().Be(3);
        v.Kinds.Should().Equal("hook", "mcp_server");
        v.Store.Should().Be("trusted-workspaces.json");
    }

    [Theory]
    [InlineData(WorkspaceTrustSource.Store, "trusted", "store")]
    [InlineData(WorkspaceTrustSource.Session, "trusted", "session")]
    [InlineData(WorkspaceTrustSource.Flag, "forced", "flag")]
    [InlineData(WorkspaceTrustSource.Env, "forced", "env")]
    public void Applied_States(WorkspaceTrustSource by, string state, string appliedBy)
    {
        var v = WorkspaceTrustView.Build(Config(Status(true, by, new ProjectHeldItem(ProjectHeldKinds.Endpoint, "LLM endpoint → x"))));
        v.State.Should().Be(state);
        v.AppliedBy.Should().Be(appliedBy);
    }

    [Fact]
    public void Items_SanitizedAndCapped()
    {
        var items = Enumerable.Range(0, 60)
            .Select(i => new ProjectHeldItem(ProjectHeldKinds.Hook, $"hook {i} \u001b[2J\u202e" + new string('x', 400)))
            .ToArray();
        var v = WorkspaceTrustView.Build(Config(Status(false, WorkspaceTrustSource.None, items)));
        v.Items.Should().HaveCount(WorkspaceTrustView.MaxItems);
        v.ItemsTruncated.Should().BeTrue();
        v.HeldCount.Should().Be(60);
        v.Items.Should().OnlyContain(i => i.Text.Length <= WorkspaceTrustView.MaxTextLength);
        v.Items.Should().OnlyContain(i => !i.Text.Contains('\u001b') && !i.Text.Contains('\u202e'));
    }
}
