using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Session;

/// <summary>
/// Step B — near-identical command variant: the agent repeated a near-identical inline Bash
/// command 5+ times with *differing or empty* output instead of running the playbook script.
/// The identical-output guard (byte-identical stdout) cannot fire there, so the guard also
/// keys repeats on a NEAR-IDENTICAL command key (whitespace collapsed, inline variation —
/// quoted strings, command substitutions, numbers — normalized away) regardless of output.
/// </summary>
public class NearIdenticalCommandGuardTests : IDisposable
{
    private readonly string _tempDir;

    public NearIdenticalCommandGuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-nearguard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    // A stand-in for an improvised repeated probe: only the inline literals/numbers
    // differ between repeats; output varies (empty / counts / totals).
    private static string LivenessCmd(int n) =>
        $"cd .openmono/playbooks/pb_example/scripts && TOTAL_PROBED=$(printf '%s\\n' {string.Join(' ', Enumerable.Range(1, n))}) && SUBS=$(cat /tmp/subs/*.txt | wc -l) && echo \"TOTAL=$TOTAL_PROBED SUBS=$SUBS\"";

    private static ToolCall LivenessCall(int n, string id) => new()
    {
        Id = id,
        Name = "Bash",
        Arguments = JsonSerializer.Serialize(new { command = LivenessCmd(n) }),
    };

    [Fact]
    public void Guard_NearIdenticalCommands_DifferentOutputs_StillWarnAtThird_AndBlockBeforeFifth()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        var c1 = LivenessCall(3, "1");
        var c2 = LivenessCall(2, "2");
        var c3 = LivenessCall(4, "3");
        var nearKey = IdenticalOutputGuard.NearKeyFor(c1);
        nearKey.Should().NotBeNull("the command contains inline variation ($(...), quotes, numbers)");
        IdenticalOutputGuard.NearKeyFor(c2).Should().Be(nearKey, "trivial inline variations map to one near key");
        IdenticalOutputGuard.NearKeyFor(c3).Should().Be(nearKey);

        var key = IdenticalOutputGuard.KeyFor(c1);
        // Outputs differ (empty, counts, totals) — byte-identical guard would reset each time.
        guard.RecordAfter(key, "", nearKey).Should().Be(IdenticalOutputAction.None);
        guard.RecordAfter(key, "TOTAL=3 SUBS=0", nearKey).Should().Be(IdenticalOutputAction.None);
        guard.RecordAfter(key, "", nearKey).Should().Be(IdenticalOutputAction.Warn, "3 near-identical repeats → reflect even though output differs");

        guard.CheckBefore(key, nearKey).Should().Be(IdenticalOutputAction.None, "the 4th near-identical call still runs");
        guard.RecordAfter(key, "TOTAL=2 SUBS=1", nearKey).Should().Be(IdenticalOutputAction.Warn);
        guard.CheckBefore(key, nearKey).Should().Be(IdenticalOutputAction.Block, "the 5th near-identical call is blocked");
    }

    [Fact]
    public async Task Dispatcher_NearIdenticalBash_DifferentOutputs_WarnAtThreeWithPlaybookScriptHint()
    {
        var scriptsDir = Path.Combine(_tempDir, ".openmono", "playbooks", "pb_example", "scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(scriptsDir, "01-dns.sh"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(scriptsDir, "02-status.sh"), "#!/bin/sh\n");

        var tool = new EchoTool { NameOverride = "Bash", Output = "" };
        using var dispatcher = MakeDispatcher(tool);

        var outputs = new[] { "", "TOTAL=3 SUBS=0", "TOTAL=4 SUBS=", "TOTAL=4 SUBS=2" };
        for (var i = 0; i < 3; i++)
        {
            tool.Output = outputs[i];
            var r = await dispatcher.ExecuteToolCallsAsync([LivenessCall(3 + i, $"c{i}")], CancellationToken.None);
            r[0].IsError.Should().BeFalse($"call {i + 1} executes");
            tool.ExecCount.Should().Be(i + 1);
        }

        var warn = await dispatcher.ExecuteToolCallsAsync([LivenessCall(6, "c3")], CancellationToken.None);
        // The 4th also warns; the 3rd carries the reflect hint already.
        warn[0].ContentForModel.Should().Contain("move on");
        warn[0].ContentForModel.Should().Contain("02-status.sh",
            "the command lives in a playbook scripts dir, so the hint names the playbook script to run instead");
        tool.ExecCount.Should().Be(4, "the Nth (and post-N) calls still run; only the 5th is blocked");

        var blocked = await dispatcher.ExecuteToolCallsAsync([LivenessCall(7, "c4")], CancellationToken.None);
        blocked[0].IsError.Should().BeTrue();
        blocked[0].Content.Should().Contain("Blocked");
        blocked[0].Content.Should().Contain("not executed");
        blocked[0].Content.Should().Contain("02-status.sh");
        tool.ExecCount.Should().Be(4, "the blocked 5th call must not run");
    }

    [Fact]
    public async Task Dispatcher_NearIdenticalWithoutPlaybookDir_GenericScriptHint()
    {
        var tool = new EchoTool { NameOverride = "Bash", Output = "a" };
        using var dispatcher = MakeDispatcher(tool);

        ToolCall Cmd(int n) => new()
        {
            Id = $"c{n}",
            Name = "Bash",
            Arguments = JsonSerializer.Serialize(new { command = $"TOTAL=$(printf '%d\\n' {n} | wc -l); echo $TOTAL" }),
        };

        tool.Output = ""; await dispatcher.ExecuteToolCallsAsync([Cmd(1)], CancellationToken.None);
        tool.Output = "1"; await dispatcher.ExecuteToolCallsAsync([Cmd(2)], CancellationToken.None);
        var r3 = await dispatcher.ExecuteToolCallsAsync([Cmd(3)], CancellationToken.None);
        r3[0].ContentForModel.Should().Contain("output unchanged; move on or explain what you expect to differ");
        r3[0].ContentForModel.Should().Contain("use the playbook script for this step",
            "with no scripts dir referenced, the hint tells the model to use the playbook script generically");
    }

    [Fact]
    public async Task Dispatcher_ResetDoomLoop_DoesNotClearNearIdenticalCounter()
    {
        var tool = new EchoTool { NameOverride = "Bash", Output = "" };
        using var dispatcher = MakeDispatcher(tool);

        for (var i = 0; i < 3; i++)
        {
            tool.Output = i == 0 ? "" : $"TOTAL={i}";
            await dispatcher.ExecuteToolCallsAsync([LivenessCall(3 + i, $"c{i}")], CancellationToken.None);
            dispatcher.ResetDoomLoop($"playbook step start {i}");
        }

        tool.Output = "TOTAL=5";
        await dispatcher.ExecuteToolCallsAsync([LivenessCall(6, "c3")], CancellationToken.None); // 4th runs
        var blocked = await dispatcher.ExecuteToolCallsAsync([LivenessCall(7, "c4")], CancellationToken.None);

        blocked[0].IsError.Should().BeTrue("step-start ResetDoomLoop must not wipe the near-identical counter");
        tool.ExecCount.Should().Be(4);
    }

    [Fact]
    public void Guard_GenuinelyDifferentCommands_NotNearIdentical()
    {
        // Two genuinely different commands must not share a near key — the existing
        // period/signature DoomLoopDetector owns alternation, this guard must stay quiet.
        var a = new ToolCall { Id = "1", Name = "Bash", Arguments = """{"command":"ls -la /var/log/app1"}""" };
        var b = new ToolCall { Id = "2", Name = "Bash", Arguments = """{"command":"cat /etc/hosts1 && sleep 3"}""" };
        var ka = IdenticalOutputGuard.NearKeyFor(a);
        var kb = IdenticalOutputGuard.NearKeyFor(b);
        (ka is null || kb is null || ka != kb).Should().BeTrue("genuinely different commands must not share a near key");

        var guard = new IdenticalOutputGuard(warnAfter: 3, blockAfter: 2);
        for (var i = 0; i < 10; i++)
        {
            var call = i % 2 == 0 ? a : b;
            var nearKey = IdenticalOutputGuard.NearKeyFor(call);
            guard.CheckBefore(IdenticalOutputGuard.KeyFor(call), nearKey).Should().Be(IdenticalOutputAction.None);
            guard.RecordAfter(IdenticalOutputGuard.KeyFor(call), "same", nearKey).Should().Be(IdenticalOutputAction.None);
        }

        // And the existing period detector still fires on the same alternating pattern.
        var detector = new DoomLoopDetector();
        detector.Check([a]).Should().BeFalse();
        detector.Check([b]).Should().BeFalse();
        detector.Check([a]).Should().BeFalse();
        detector.Check([b]).Should().BeTrue();
    }

    [Fact]
    public void Guard_WarnAfterZero_DisablesNearStreakToo()
    {
        var guard = new IdenticalOutputGuard(warnAfter: 0, blockAfter: 2);
        var call = LivenessCall(3, "1");
        var key = IdenticalOutputGuard.KeyFor(call);
        var nearKey = IdenticalOutputGuard.NearKeyFor(call);
        for (var i = 0; i < 10; i++)
        {
            guard.CheckBefore(key, nearKey).Should().Be(IdenticalOutputAction.None, "0 disables the whole guard");
            guard.RecordAfter(key, "x", nearKey).Should().Be(IdenticalOutputAction.None);
        }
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
        public string Output { get; set; } = "";
        public int ExecCount;

        public string Name => NameOverride;
        public string Description => "test";
        public bool IsConcurrencySafe => true;
        public bool IsReadOnly => true;
        public JsonElement InputSchema { get; } = JsonDocument.Parse("""{"type":"object"}""").RootElement;

        public PermissionLevel RequiredPermission(JsonElement input) => PermissionLevel.AutoAllow;

        public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref ExecCount);
            return Task.FromResult(ToolResult.Success(Output));
        }
    }
}
