using System.Text.Json;
using FluentAssertions;
using System.Runtime.CompilerServices;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

/// <summary>
/// Tests for the identical-output guard — a SEPARATE guard from the period/signature
/// DoomLoopDetector. It keys on tool name + normalized args AND byte-identical output:
/// after N (default 3) consecutive identical outputs it injects a reflect/move-on message
/// (the Nth call still runs); after M (default 2) more identical repeats the exact
/// tool+args call is blocked and never executed again until the streak resets.
/// </summary>
public class IdenticalOutputGuardTests : IDisposable
{
    private readonly string _tempDir;

    public IdenticalOutputGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-idioguard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    // ------------------------------------------------------------------
    // Guard unit tests
    // ------------------------------------------------------------------

    [Fact]
    public void Guard_WarnsFromThirdIdenticalOutput_BlocksWithoutExecutingFifth()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        const string key = "Bash:{\"command\":\"x\"}";

        // Calls 1..4 execute (the Nth still runs); after the 3rd and 4th the guard warns.
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None);
        guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.None);
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None);
        guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.None);
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "the 3rd call still runs");
        guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.Warn, "3 identical outputs → reflect");
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "the 4th call still runs");
        guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.Warn);

        // The 5th identical call (N+M) is blocked before execution.
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.Block);

        // Blocked forever after (rest of the turn).
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.Block);
    }

    [Fact]
    public void Guard_DifferentOutputOrDifferentArgs_ResetsStreak()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        const string key = "Bash:{\"command\":\"x\"}";
        const string otherKey = "Bash:{\"command\":\"y\"}";

        guard.RecordAfter(key, "out").Should().Be(IdenticalOutputAction.None);
        guard.RecordAfter(key, "out").Should().Be(IdenticalOutputAction.None);

        // Same call, different output → streak restarts at 1.
        guard.RecordAfter(key, "out-changed").Should().Be(IdenticalOutputAction.None);
        guard.ConsecutiveIdentical.Should().Be(1, "a different output restarts the identical-output streak");

        // Same output, different args → different key, streak restarts.
        guard.RecordAfter(key, "out-changed");
        guard.ConsecutiveIdentical.Should().Be(2);
        guard.RecordAfter(otherKey, "out-changed").Should().Be(IdenticalOutputAction.None);
        guard.ConsecutiveIdentical.Should().Be(1, "different args restart the streak under the new key");
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "the old key is no longer tracked");
    }

    [Fact]
    public void Guard_AlternatingCommands_AreNotThisGuardsProblem()
    {
        // Two different commands alternating never trip the identical-output guard (different
        // keys each time); the existing period-2 signature detector owns that case.
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        const string a = "Bash:{\"command\":\"a\"}";
        const string b = "Bash:{\"command\":\"b\"}";

        for (var i = 0; i < 10; i++)
        {
            var key = i % 2 == 0 ? a : b;
            guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None);
            guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.None);
        }

        // And the existing period detector still fires on the same alternating pattern.
        var detector = new DoomLoopDetector();
        var ca = new List<ToolCall> { new() { Id = "1", Name = "Bash", Arguments = """{"command":"a"}""" } };
        var cb = new List<ToolCall> { new() { Id = "2", Name = "Bash", Arguments = """{"command":"b"}""" } };
        detector.Check(ca).Should().BeFalse();
        detector.Check(cb).Should().BeFalse();
        detector.Check(ca).Should().BeFalse();
        detector.Check(cb).Should().BeTrue("the signature detector still handles period-2 alternation");
    }

    [Fact]
    public void Guard_WarnAfterZero_DisablesCompletely()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 0, blockAfter: 2);
        const string key = "T:{}";
        for (var i = 0; i < 10; i++)
        {
            guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "0 disables the whole guard");
            guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.None);
        }
    }

    [Fact]
    public void Guard_BlockAfterZero_WarnsButNeverBlocks()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 0);
        const string key = "T:{}";
        guard.RecordAfter(key, "same");
        guard.RecordAfter(key, "same");
        for (var i = 0; i < 10; i++)
        {
            guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "0 blockAfter = warn-only, never block");
            guard.RecordAfter(key, "same").Should().Be(IdenticalOutputAction.Warn);
        }
    }

    [Fact]
    public void Guard_Reset_AllowsTheCallAgain()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        const string key = "T:{}";
        for (var i = 0; i < 4; i++) guard.RecordAfter(key, "same");
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.Block);

        guard.Reset();
        guard.CheckBefore(key).Should().Be(IdenticalOutputAction.None, "a brand-new turn/run clears the counter");
    }

    // ------------------------------------------------------------------
    // Config tests
    // ------------------------------------------------------------------

    [Fact]
    public void Config_Defaults_AreWarn3Block2_AndMergeFromAllowsZero()
    {
        var cfg = new IdenticalOutputConfig();
        cfg.WarnAfter.Should().BeNull("defaults resolve to 3/2 at construction");
        cfg.BlockAfter.Should().BeNull();

        // MergeFrom must NOT make "0" impossible: an explicit 0 from the source must win.
        cfg.MergeFrom(new IdenticalOutputConfig { WarnAfter = 0, BlockAfter = 0 });
        cfg.WarnAfter.Should().Be(0, "0 disables and must survive merge");
        cfg.BlockAfter.Should().Be(0);

        cfg.MergeFrom(new IdenticalOutputConfig { WarnAfter = 5 });
        cfg.WarnAfter.Should().Be(5);
        cfg.BlockAfter.Should().Be(0, "null on the source must not clobber an explicit 0");
    }

    [Fact]
    public void ConfigLoader_EnvVars_AcceptZeroToDisable()
    {
        var config = new AppConfig();
        Environment.SetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_WARN_AFTER", "0");
        Environment.SetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_BLOCK_AFTER", "4");
        try
        {
            ConfigLoader.ApplyEnvironmentOverrides(config);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_WARN_AFTER", null);
            Environment.SetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_BLOCK_AFTER", null);
        }

        config.IdenticalOutput.WarnAfter.Should().Be(0, "0 must be representable via env to disable the guard");
        config.IdenticalOutput.BlockAfter.Should().Be(4);
    }

    // ------------------------------------------------------------------
    // ToolDispatcher integration (the playbook step dispatch path)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Dispatcher_ThreeIdenticalOutputs_InjectReflectHint_ThirdCallStillRuns()
    {
        var tool = new EchoTool(output: ";; connection timed out");
        using var dispatcher = MakeDispatcher(tool);
        var call = new List<ToolCall> { new() { Id = "1", Name = tool.Name, Arguments = """{"command":"probe"}""" } };

        var r1 = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
        dispatcher.ResetDoomLoop("step start");
        var r2 = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
        dispatcher.ResetDoomLoop("step start");
        var r3 = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);

        tool.ExecCount.Should().Be(3, "the Nth call still runs — the guard escalates from a warning, not a silent log");
        r1[0].IsError.Should().BeFalse();
        r2[0].ContentForModel.Should().NotContain("output unchanged");
        r3[0].ContentForModel.Should().Contain("output unchanged; move on or explain what you expect to differ",
            "the 3rd identical output injects the reflect/move-on hint");
    }

    [Fact]
    public async Task Dispatcher_FifthIdenticalOutput_BlockedAndNotExecuted()
    {
        var tool = new EchoTool(output: "same");
        using var dispatcher = MakeDispatcher(tool);
        var call = new List<ToolCall> { new() { Id = "1", Name = tool.Name, Arguments = """{"command":"x"}""" } };

        for (var i = 0; i < 4; i++)
        {
            var r = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
            r[0].IsError.Should().BeFalse($"calls 1..4 execute (calls {i + 1})");
            if (i < 3)
                dispatcher.ResetDoomLoop("step start");
        }

        var blocked = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
        blocked[0].IsError.Should().BeTrue("the 5th identical call is a blocked result");
        blocked[0].Content.Should().Contain("Blocked");
        blocked[0].Content.Should().Contain("not executed");
        tool.ExecCount.Should().Be(4, "the blocked call must not run the command");
    }

    [Fact]
    public async Task Dispatcher_ChangedOutput_ResetsIdenticalStreak()
    {
        var tool = new EchoTool(output: "same");
        using var dispatcher = MakeDispatcher(tool);
        var call = new List<ToolCall> { new() { Id = "1", Name = tool.Name, Arguments = """{"command":"x"}""" } };

        // Three identical outputs (warn threshold) still leave the next call executable,
        // so a changed output can be observed and reset the streak. After 4 identical
        // outputs the 5th same-key call is blocked before execution (see Fifth test).
        for (var i = 0; i < 3; i++)
        {
            await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
            dispatcher.ResetDoomLoop("step start");
        }

        // Output changes → streak restarts; the next call runs again.
        tool.Output = "different";
        var r = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
        r[0].IsError.Should().BeFalse();
        tool.ExecCount.Should().Be(4, "a changed output resets the identical-output streak");

        // Back to the old output with a fresh streak: still executes (not yet at threshold).
        tool.Output = "same";
        r = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
        r[0].IsError.Should().BeFalse();
        tool.ExecCount.Should().Be(5);
    }

    [Fact]
    public async Task Dispatcher_ResetDoomLoop_DoesNotClearIdenticalOutputCounter()
    {
        // PlaybookExecutor calls ResetDoomLoop at every run start AND step start; the
        // identical-output counter must survive it (per-step resets would otherwise wipe the streak).
        var tool = new EchoTool(output: "same");
        using var dispatcher = MakeDispatcher(tool);
        var call = new List<ToolCall> { new() { Id = "1", Name = tool.Name, Arguments = """{"command":"x"}""" } };

        for (var i = 0; i < 3; i++)
        {
            await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
            dispatcher.ResetDoomLoop("simulated playbook step start");
        }
        dispatcher.DoomLoop.ConsecutiveHits.Should().Be(0, "the signature streak IS cleared by ResetDoomLoop");

        await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None); // 4th identical output
        var blocked = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);

        blocked[0].IsError.Should().BeTrue("ResetDoomLoop must not wipe the identical-output counter");
        tool.ExecCount.Should().Be(4);
    }

    [Fact]
    public async Task Dispatcher_RepeatedPlaybookStepCommand_BlockedWellBeforeNinetyCalls()
    {
        // Repeated playbook-step case: the same Bash command runs ~68 times with
        // byte-identical output until the 90 tool-call cap, with ResetDoomLoop firing at
        // every step start/re-entry. The identical-output guard must block it after 4 runs.
        var tool = new EchoTool(output: ";; connection timed out; no servers could be reached")
        {
            NameOverride = "Bash",
        };
        using var dispatcher = MakeDispatcher(tool);
        var call = new List<ToolCall>
        {
            new() { Id = "1", Name = "Bash", Arguments = """{"command":"bash .openmono/playbooks/pb_example/scripts/01-check.sh"}""" },
        };

        var blockedAt = -1;
        for (var i = 1; i <= 90; i++)
        {
            var r = await dispatcher.ExecuteToolCallsAsync(call, CancellationToken.None);
            if (r[0].IsError && r[0].Content.Contains("Blocked"))
            {
                blockedAt = i;
                break;
            }
            // Simulate playbook step-start re-entry between every tool call.
            dispatcher.ResetDoomLoop($"playbook 'pb_example' step '01-check' start (loop {i})");
        }

        blockedAt.Should().BeGreaterThan(0, "the loop must be blocked before the 90 tool-call cap");
        blockedAt.Should().BeLessThan(10, "blocked after 5 identical outputs, not after ~68");
        tool.ExecCount.Should().Be(4, "only the first four identical calls execute");
    }

    [Fact]
    public async Task Dispatcher_InteractiveTurnLoop_InjectsReflectUserMessageAndBlocks()
    {
        // ConversationLoop path: identical TestTool rounds inject a user-role reflect message
        // containing the canonical text, and the blocked call is refused without executing.
        var tool = new CountingTool("TestTool");
        static List<OpenMono.Llm.StreamChunk> Round(string id) =>
        [
            new() { ToolCallDelta = new ToolCall { Id = id, Name = "TestTool", Arguments = "{}" }, IsComplete = false },
            new() { IsComplete = true },
        ];
        var llm = new FakeLlmClient(
            Round("1"), Round("2"), Round("3"), Round("4"), Round("5"), Round("6"), Round("7"), Round("8")
        );

        var tools = new ToolRegistry();
        tools.Register(tool);
        var session = new SessionState();
        session.AddMessage(new Message { Role = MessageRole.System, Content = "System" });
        var renderer = new TerminalRenderer();
        var config = new AppConfig { WorkingDirectory = _tempDir, DataDirectory = _tempDir };
        var loop = new OpenMono.Session.ConversationLoop(llm, tools,
            new PermissionEngine(config, renderer, renderer), renderer, renderer, renderer, config, session);

        await loop.RunTurnAsync("Loop forever", null, CancellationToken.None);

        session.Messages.Should().Contain(m =>
            m.Role == MessageRole.User &&
            m.Content != null &&
            m.Content.Contains("output unchanged; move on or explain what you expect to differ"),
            "the reflect/move-on message is injected as a user-role message");
        tool.ExecCount.Should().Be(4, "the 5th identical call is blocked and not executed");
    }

    // ------------------------------------------------------------------

    private ToolDispatcher MakeDispatcher(ITool tool)
    {
        var registry = new ToolRegistry();
        registry.Register(tool);
        var config = new AppConfig { WorkingDirectory = _tempDir, DataDirectory = _tempDir };
        var renderer = new TerminalRenderer();
        var permissions = new PermissionEngine(config, renderer, renderer);
        return new ToolDispatcher(registry, permissions, renderer, config, new SessionState(),
            maxReadOnlyConcurrency: 4);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class EchoTool : ITool
    {
        public string NameOverride { get; set; } = "EchoTool";
        public string Output { get; set; }
        public int ExecCount;

        public EchoTool(string output) => Output = output;

        public string Name => NameOverride;
        public string Description => "test";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => false;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref ExecCount);
            return Task.FromResult(ToolResult.Success(Output));
        }
    }

    private sealed class CountingTool(string name) : ITool
    {
        public int ExecCount;
        public string Name => name;
        public string Description => "test";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => false;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref ExecCount);
            return Task.FromResult(ToolResult.Success("test result"));
        }
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly List<List<StreamChunk>> _rounds;
        private int _roundIndex;

        public FakeLlmClient(params List<StreamChunk>[] rounds)
        {
            _rounds = [.. rounds];
        }

        public async IAsyncEnumerable<StreamChunk> StreamChatAsync(
            IReadOnlyList<Message> messages,
            JsonElement? tools,
            LlmOptions options,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var chunks = _roundIndex < _rounds.Count ? _rounds[_roundIndex] : [new StreamChunk { TextDelta = "", IsComplete = true }];
            _roundIndex++;

            foreach (var chunk in chunks)
            {
                yield return chunk;
                await Task.Yield();
            }
        }

        public void Dispose() { }
    }
}
