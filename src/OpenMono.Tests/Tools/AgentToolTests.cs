using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Tools;

public class AgentToolTests
{
    [Fact]
    public async Task DepthGuard_ReturnsErrorWhenAtMaxNestingDepth()
    {
        var tool = new AgentTool();
        var context = BuildContext(agentDepth: 3);

        var input = JsonDocument.Parse("""
            { "description": "deep task", "prompt": "do something", "agent_type": "Explore" }
            """).RootElement;

        var result = await tool.ExecuteAsync(input, context, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("nesting depth limit");
        result.Content.Should().Contain("depth 3");
    }

    [Fact]
    public async Task DepthGuard_ReturnsErrorWhenDeeperThanMax()
    {
        var tool = new AgentTool();
        var context = BuildContext(agentDepth: 5);

        var input = JsonDocument.Parse("""
            { "description": "very deep task", "prompt": "do something", "agent_type": "Explore" }
            """).RootElement;

        var result = await tool.ExecuteAsync(input, context, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("nesting depth limit");
    }

    [Fact]
    public async Task UnknownAgentType_ReturnsError()
    {
        var tool = new AgentTool();
        var context = BuildContext(agentDepth: 0);

        var input = JsonDocument.Parse("""
            { "description": "task", "prompt": "do something", "agent_type": "NotARealAgent" }
            """).RootElement;

        var result = await tool.ExecuteAsync(input, context, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("Unknown agent type: NotARealAgent");
    }

    [Fact]
    public void RequiredCapabilities_ReturnsAgentSpawnCap()
    {
        var tool = new AgentTool();
        var input = JsonDocument.Parse("""
            { "description": "explore code", "prompt": "find stuff", "agent_type": "Explore" }
            """).RootElement;

        var caps = tool.RequiredCapabilities(input);

        caps.Should().HaveCount(1);
        caps[0].Should().BeOfType<AgentSpawnCap>();
        var spawnCap = (AgentSpawnCap)caps[0];
        spawnCap.AgentType.Should().Be("Explore");
        spawnCap.TaskSummary.Should().Be("explore code");
    }

    [Fact]
    public void IsConcurrencySafe_IsTrue()
    {
        new AgentTool().IsConcurrencySafe.Should().BeTrue();
    }

    [Fact]
    public void ToolContext_WithAgentDepth_PreservesAllOtherProperties()
    {
        var original = BuildContext(agentDepth: 0);
        var updated = original.WithAgentDepth(2);

        updated.AgentDepth.Should().Be(2);
        updated.ToolRegistry.Should().BeSameAs(original.ToolRegistry);
        updated.Session.Should().BeSameAs(original.Session);
        updated.Permissions.Should().BeSameAs(original.Permissions);
        updated.Config.Should().BeSameAs(original.Config);
        updated.WorkingDirectory.Should().Be(original.WorkingDirectory);
    }

    [Fact]
    public void ToolContext_WithAgentDepth_CarriesLlmFactoryAndEffectiveContext()
    {
        var client = new RecordingLlmClient();
        var ctx = new EffectiveContext(32768, ContextSizeSource.Server, "http://x/v1", "m", 1, "llamacpp", DateTime.UtcNow);
        var original = BuildContext(agentDepth: 0, factory: () => client, effective: ctx);

        var updated = original.WithAgentDepth(1);

        updated.LlmClientFactory.Should().NotBeNull();
        updated.LlmClientFactory!().Should().BeSameAs(client);
        updated.EffectiveContext.Should().Be(ctx);
    }

    [Fact]
    public async Task SubAgent_UsesSessionRoutedClientAndModel_AndDoesNotDisposeIt()
    {
        var client = new RecordingLlmClient();
        var ctx = new EffectiveContext(32768, ContextSizeSource.Server, "http://x/v1", "session-model", 1, "llamacpp", DateTime.UtcNow);
        var session = new SessionState { Model = "session-model", ActiveBackend = "gpu2", EffectiveContext = ctx };
        var context = BuildContext(agentDepth: 0, session: session, factory: () => client, effective: ctx);

        var input = JsonDocument.Parse("""
            { "description": "child", "prompt": "say hi", "agent_type": "general-purpose" }
            """).RootElement;

        var result = await new AgentTool().ExecuteAsync(input, context, CancellationToken.None);

        result.IsError.Should().BeFalse(result.Content);
        client.Models.Should().NotBeEmpty();
        client.Models.Should().OnlyContain(m => m == "session-model");
        client.Disposed.Should().BeFalse();
    }

    [Fact]
    public void ToolContext_DefaultAgentDepth_IsZero()
    {
        var context = BuildContext(agentDepth: 0);
        context.AgentDepth.Should().Be(0);
    }

    [Fact]
    public void AgentConfig_HasSensibleDefaults()
    {
        var config = new AgentConfig();
        config.MaxConcurrentAgents.Should().Be(2);
        config.MaxNestingDepth.Should().Be(3);
    }

    [Fact]
    public void AppConfig_HasAgentSection()
    {
        var config = new AppConfig();
        config.Agents.Should().NotBeNull();
        config.Agents.MaxNestingDepth.Should().Be(3);
    }

    private static ToolContext BuildContext(
        int agentDepth,
        SessionState? session = null,
        Func<ILlmClient>? factory = null,
        EffectiveContext? effective = null)
    {
        var config = new AppConfig();
        var renderer = new TerminalRenderer();
        return new ToolContext
        {
            ToolRegistry = new ToolRegistry(),
            Session = session ?? new SessionState(),
            LlmClientFactory = factory,
            EffectiveContext = effective,
            Permissions = new PermissionEngine(config, renderer, renderer),
            Config = config,
            WorkingDirectory = config.WorkingDirectory,
            WriteOutput = _ => { },
            AskUser = (_, _) => Task.FromResult(""),
            AgentDepth = agentDepth,
        };
    }

    private sealed class RecordingLlmClient : ILlmClient
    {
        public readonly List<string?> Models = [];
        public bool Disposed { get; private set; }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            lock (Models) Models.Add(options.Model);
            yield return new StreamChunk { TextDelta = "child-done", IsComplete = true };
            await Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }
}
