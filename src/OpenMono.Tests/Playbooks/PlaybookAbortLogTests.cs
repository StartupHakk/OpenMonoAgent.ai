using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Playbooks;

/// <summary>A failed or aborted step flushes what it produced to the playbook log, like a successful one.</summary>
public class PlaybookAbortLogTests : IDisposable
{
    private static readonly string FakeSecret = "ghp_" + new string('e', 20) + new string('F', 16);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"openmono-pbabort-{Guid.NewGuid():N}");

    public PlaybookAbortLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private async Task<string> RunAndReadLog(string name, ILlmClient llm, int maxToolLoops)
    {
        var playbook = new PlaybookDefinition
        {
            Name = name,
            Description = "abort log test",
            LogOutput = true,
            AllowedTools = ["Probe"],
            MaxToolLoops = maxToolLoops,
            Steps = [new StepDefinition { Id = "s1", InlinePrompt = "probe once" }],
        };
        var config = new AppConfig { WorkingDirectory = _dir, DataDirectory = _dir };
        var tools = new ToolRegistry();
        tools.Register(new ProbeTool());
        var renderer = new TerminalRenderer();
        using (var executor = new PlaybookExecutor(llm, tools, renderer, config, new PermissionEngine(config, renderer, renderer)))
        {
            try
            {
                await executor.ExecuteDetailedAsync(playbook, new Dictionary<string, object>(), null, $"sess-{name}", CancellationToken.None);
            }
            catch (ContextOverflowException)
            {
                // the exception path is exercised on purpose
            }
        }

        var logs = Directory.GetFiles(Path.Combine(_dir, "playbook-logs"), $"{name}_*.log");
        logs.Should().ContainSingle();
        return File.ReadAllText(logs[0]);
    }

    [Fact]
    public async Task StepError_AfterOneToolCall_WritesTranscriptThenError()
    {
        var log = await RunAndReadLog("looplimit", new ToolThenLlm(afterTool: Behavior.ToolAgain), maxToolLoops: 1);

        log.Should().Contain("Step 's1' — transcript (until failure)");
        log.Should().Contain("[Tool call: Probe");
        log.Should().Contain("[Tool result: Probe id=p1 class=Success]");
        log.Should().Contain("probe-output");
        log.Should().Contain("Step 's1' — ERROR");
        log.Should().Contain("maximum tool loop count");
        log.Should().NotContain(FakeSecret).And.Contain("[REDACTED]");
        log.IndexOf("[Tool call: Probe", StringComparison.Ordinal)
            .Should().BeLessThan(log.IndexOf("— ERROR ---", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StepThrows_AfterOneToolCall_WritesTranscriptThenError()
    {
        var log = await RunAndReadLog("overflow", new ToolThenLlm(afterTool: Behavior.Overflow), maxToolLoops: 10);

        log.Should().Contain("[Tool call: Probe");
        log.Should().Contain("probe-output");
        log.Should().Contain("Step 's1' — ERROR");
        log.Should().Contain("ContextOverflowException");
        log.Should().NotContain(FakeSecret);
    }

    private enum Behavior { ToolAgain, Overflow }

    private sealed class ToolThenLlm(Behavior afterTool) : ILlmClient
    {
        private int _calls;

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages, JsonElement? tools, LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            _calls++;
            await Task.CompletedTask;
            if (_calls > 1 && afterTool == Behavior.Overflow)
                throw new ContextOverflowException("prompt exceeds the context window");
            yield return new StreamChunk
            {
                ToolCallDelta = new ToolCall { Id = $"p{_calls}", Name = "Probe", Arguments = $"{{\"q\":\"{_calls}\"}}" },
                IsComplete = true,
            };
        }

        public void Dispose() { }
    }

    private sealed class ProbeTool : ITool
    {
        public string Name => "Probe";
        public string Description => "probe";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();
        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;
        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
            => Task.FromResult(ToolResult.Success($"probe-output token={FakeSecret}"));
    }
}
