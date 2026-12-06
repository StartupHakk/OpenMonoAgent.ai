using System.Text.Json;
using FluentAssertions;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.HostBridge;
using OpenMono.Llm;
using OpenMono.Session;
using OpenMono.Tests.Rendering;
using OpenMono.Tools;
using Xunit;

namespace OpenMono.Tests.Commands;

/// <summary>
/// /host on (typed, or a click on the HOST chip) always prompts in the TUI:
/// daemon up → confirm → pairing; daemon down → exact start command + Retry.
/// Declining leaves Host Off and never attempts a pairing.
/// </summary>
public sealed class HostOnPromptTests
{
    private const string Url = "http://host.docker.internal:7476";

    private sealed class Harness
    {
        public readonly FakeScriptedRenderer Renderer = new();
        public readonly SessionState Session = new() { Id = $"sess_hostprompt_{Guid.NewGuid():N}" };
        public readonly Queue<PingResponse> Pings = new();
        public int PairCalls;
        public int PingCalls;
        public string DaemonUrl = Url;

        public HostCommand Command() => new()
        {
            PingDaemon = _ =>
            {
                PingCalls++;
                return Task.FromResult(Pings.Count > 1 ? Pings.Dequeue() : Pings.Peek());
            },
            Pair = (_, _) =>
            {
                PairCalls++;
                // Pairing itself is covered elsewhere; here it only proves the flow got there.
                return Task.FromResult<(HostGateway?, string?)>((null, "stub pairing reached"));
            },
            DaemonUrl = () => DaemonUrl,
        };

        public CommandContext Context() => new()
        {
            Session = Session,
            ToolRegistry = new ToolRegistry(),
            CommandRegistry = new CommandRegistry(),
            Config = new AppConfig(),
            Renderer = Renderer,
            WorkingDirectory = "/workspace",
            Llm = new NoopLlm(),
        };

        public Task Run() => Command().ExecuteAsync(["on"], Context(), CancellationToken.None);
    }

    private static PingResponse Up => new(true, Daemon: true, Reachable: true);
    private static PingResponse Down => new(false, Daemon: false, Reachable: false);
    private static PingResponse Foreign => new(false, Daemon: false, Reachable: true);

    [Fact]
    public async Task DaemonRunning_Confirm_PromptsThenPairs()
    {
        var h = new Harness();
        h.Pings.Enqueue(Up);
        h.Renderer.Enqueue("1"); // Turn Host On

        await h.Run();

        h.Renderer.Questions.Should().ContainSingle(q => q.StartsWith("Turn Host On?") && q.Contains(Url));
        h.PairCalls.Should().Be(1);
        h.Renderer.Wrote("Could not pair: stub pairing reached").Should().BeTrue();
        h.Session.Meta.HostEnabled.Should().BeFalse("a failed pairing never turns Host On");
        h.Renderer.OpenCancelScopes.Should().Be(0);
    }

    [Theory]
    [InlineData("2")]                         // Cancel
    [InlineData("")]                          // Esc / dismissed
    [InlineData(FakeScriptedRenderer.CtrlC)]  // single Ctrl+C
    public async Task DaemonRunning_Declined_StaysOff_NoPairing(string answer)
    {
        var h = new Harness();
        h.Pings.Enqueue(Up);
        h.Renderer.Enqueue(answer);

        await h.Run();

        h.PairCalls.Should().Be(0);
        h.Session.Meta.HostEnabled.Should().BeFalse();
        h.Renderer.Wrote("HOST:OFF — unchanged.").Should().BeTrue();
        h.Renderer.OpenCancelScopes.Should().Be(0);
    }

    [Fact]
    public async Task DaemonDown_SaysSo_GivesExactCommand_CancelStaysOff()
    {
        var h = new Harness();
        h.Pings.Enqueue(Down);
        h.Renderer.Enqueue("2"); // Cancel

        await h.Run();

        var q = h.Renderer.Questions.Should().ContainSingle().Subject;
        q.Should().Contain("isn't running").And.Contain("openmono host daemon").And.Contain(Url);
        h.PairCalls.Should().Be(0);
        h.Renderer.Wrote("HOST:OFF — unchanged.").Should().BeTrue();
    }

    [Fact]
    public async Task DaemonDown_RetryAfterStart_GoesOnToPairing()
    {
        var h = new Harness();
        h.Pings.Enqueue(Down);
        h.Pings.Enqueue(Up);
        h.Renderer.Enqueue("1"); // Retry

        await h.Run();

        h.PingCalls.Should().Be(2);
        h.Renderer.Questions.Should().ContainSingle("the retry that finds the daemon pairs without a second prompt");
        h.Renderer.Wrote("Host daemon is up").Should().BeTrue();
        h.PairCalls.Should().Be(1);
    }

    [Fact]
    public async Task DaemonDown_RetryStillDown_PromptsAgain_ThenCtrlCDeclines()
    {
        var h = new Harness();
        h.Pings.Enqueue(Down);
        h.Renderer.Enqueue("1", FakeScriptedRenderer.CtrlC);

        await h.Run();

        h.Renderer.Questions.Should().HaveCount(2);
        h.PairCalls.Should().Be(0);
    }

    [Fact]
    public async Task ForeignServiceOnPort_IsCalledOut()
    {
        var h = new Harness();
        h.Pings.Enqueue(Foreign);
        h.Renderer.Enqueue("2");

        await h.Run();

        h.Renderer.Questions.Single().Should().Contain("not the host daemon");
        h.PairCalls.Should().Be(0);
    }

    [Fact]
    public async Task NonInteractive_KeepsDirectPairing()
    {
        var h = new Harness();
        h.Renderer.Interactive = false;
        h.Pings.Enqueue(Up);

        await h.Run();

        h.Renderer.Questions.Should().BeEmpty();
        h.PingCalls.Should().Be(0);
        h.PairCalls.Should().Be(1);
    }

    [Theory]
    [InlineData("http://host.docker.internal:7476", "openmono host daemon")]
    [InlineData("http://host.docker.internal:7499", "OPENMONO_HOST_DAEMON_PORT=7499 openmono host daemon")]
    [InlineData("not a url", "openmono host daemon")]
    public void StartDaemonCommand_NamesThePortOnlyWhenNotDefault(string url, string expected)
        => HostGatewayBootstrap.StartDaemonCommand(url).Should().Be(expected);

    private sealed class NoopLlm : ILlmClient
    {
        public IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options, CancellationToken ct)
            => throw new NotImplementedException();
        public void Dispose() { }
    }
}
