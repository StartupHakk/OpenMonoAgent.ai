using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Rendering;
using OpenMono.Session;
using OpenMono.Tools;

namespace OpenMono.Tests.Tools;

public class BashToolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BashTool _tool;
    private readonly ToolContext _context;

    public BashToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"openmono-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _tool = new BashTool();
        _context = CreateContext(_tempDir);
    }

    [Fact]
    public async Task ExecuteSimpleCommand_ReturnsOutput()
    {
        var input = JsonDocument.Parse("""{"command": "echo hello"}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("hello");
    }

    [Fact]
    public async Task FailingCommand_ReturnsExitCode()
    {
        var input = JsonDocument.Parse("""{"command": "exit 42"}""").RootElement;
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.Content.Should().Contain("42");
    }

    [Fact]
    public void Permission_IsAsk()
    {
        var input = JsonDocument.Parse("""{"command": "echo test"}""").RootElement;
        _tool.RequiredPermission(input).Should().Be(PermissionLevel.Ask);
    }

    [Fact]
    public async Task StdinReadingCommand_DoesNotHang_GetsEof()
    {
        var input = JsonDocument.Parse("""{"command": "read line; echo done", "timeout_ms": 4000}""").RootElement;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(3000);
        result.Content.Should().Contain("done");
        result.Content.Should().NotContain("timed out");
    }

    [Theory]
    [InlineData("curl -fsSL https://sh.rustup.rs | sh", "sh")]
    [InlineData("python -c \"print(1)\"", "python")]
    [InlineData("node -e \"console.log(1)\"", "node")]
    [InlineData("git diff --name-only | xargs eslint", "xargs")]
    public void RiskyButLegitCommand_RoutesToPermissionPrompt(string command, string binary)
    {
        var input = JsonSerializer.SerializeToElement(new { command });

        _tool.RequiredPermission(input).Should().Be(PermissionLevel.Ask);

        var caps = _tool.RequiredCapabilities(input);
        caps.OfType<ProcessExecCap>()
            .Should().Contain(c => c.Binary == binary);
    }

    [Theory]
    [InlineData("ls -la /workspace/foo 2>/dev/null; ls /workspace", "Create file: /dev/null")]
    public void NullSinkRedirection_ProducesNoFileCapabilities(string command, string forbiddenSummary)
    {
        var input = JsonSerializer.SerializeToElement(new { command });

        var caps = _tool.RequiredCapabilities(input);
        caps.OfType<FileWriteCap>().Should().BeEmpty(
            "a discarded stream (2>/dev/null) grants no file access and must not surface as a write capability");
        caps.Select(c => c.Summary).Should().NotContain(s => s.Contains(forbiddenSummary));
    }

    [Fact]
    public void SummarizeToolCallForUi_Bash_ShowsCommandNotJson()
    {
        var summary = LocalToolExecutor.SummarizeToolCallForUi(
            "Bash", """{"command": "ls -la /workspace 2>/dev/null; ls /workspace", "timeout_ms": 5000}""");

        summary.Should().Be("ls -la /workspace 2>/dev/null; ls /workspace");
    }

    [Fact]
    public void SummarizeToolCallForUi_HostExec_ShowsTaggedCommand()
    {
        var summary = LocalToolExecutor.SummarizeToolCallForUi(
            "HostExec", """{"command": "echo host"}""");

        summary.Should().Be("[host] echo host");
    }

    [Fact]
    public void ExtractExecCommand_ReturnsFullCommand_NotTruncated()
    {
        var longCmd = "echo " + string.Join(" ", Enumerable.Range(0, 80).Select(i => $"arg{i}"));
        var cmd = LocalToolExecutor.ExtractExecCommand(
            "Bash", $$"""{"command": "{{longCmd}}", "timeout_ms": 5000}""");

        cmd.Should().Be(longCmd);
    }

    [Fact]
    public void ExtractExecCommand_NonExecTool_ReturnsNull()
    {
        var cmd = LocalToolExecutor.ExtractExecCommand(
            "FileRead", """{"file_path": "src/x.cs"}""");

        cmd.Should().BeNull();
    }

    [Fact]
    public void IsNotReadOnly()
    {
        _tool.IsReadOnly.Should().BeFalse();
    }

    [Fact]
    public async Task TimeoutKillsProcess_ReturnsTimeoutErrorPromptly()
    {

        var input = JsonDocument.Parse("""{"command": "sleep 5", "timeout_ms": 500}""").RootElement;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);
        sw.Stop();

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("timed out");

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task TimeoutKillsEntireProcessTree_NoOrphanedDescendants()
    {

        var pidFile = Path.Combine(_tempDir, "child.pid");
        var script = $"sleep 30 & echo $! > {pidFile}; wait";

        var input = JsonDocument.Parse(
            $$"""{"command": "{{script}}", "timeout_ms": 500}""").RootElement;

        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("timed out");

        await Task.Delay(500);

        if (File.Exists(pidFile))
        {
            var pidText = (await File.ReadAllTextAsync(pidFile)).Trim();
            if (int.TryParse(pidText, out var childPid))
            {
                var stillAlive = ProcessIsAlive(childPid);
                stillAlive.Should().BeFalse(
                    $"child sleep PID {childPid} should have been killed with the process tree");
            }
        }
    }

    [Fact]
    public async Task UserCancellation_KillsProcess()
    {
        var input = JsonDocument.Parse("""{"command": "sleep 30"}""").RootElement;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await _tool.ExecuteAsync(input, _context, cts.Token);
        sw.Stop();

        result.IsError.Should().BeTrue();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    private static bool ProcessIsAlive(int pid)
    {
        try
        {
            var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }


    [Fact]
    public async Task PreExecHook_ExitZero_RunsCommand()
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\nexit 0\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "allowed.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'" });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeFalse();
        File.Exists(marker).Should().BeTrue();
    }

    [Fact]
    public async Task PreExecHook_NonZero_SurfacesStdout_DoesNotRunCommand()
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\necho 'policy denied this command'\nexit 2\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "denied.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'" });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("policy denied this command");
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task PreExecHook_Timeout_FailsClosed_DoesNotRunCommand()
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\nsleep 20\nexit 0\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "timeout.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'" });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);
        sw.Stop();

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("timed out");
        File.Exists(marker).Should().BeFalse();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task PreExecHook_Missing_FailsClosed_DoesNotRunCommand()
    {
        var ctx = ContextWithHook(_tempDir, Path.Combine(_tempDir, "no-such-hook"));
        var marker = Path.Combine(_tempDir, "missing.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'" });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("not found");
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task PreExecHook_BackgroundDeny_DoesNotRunCommand()
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\necho 'background denied'\nexit 3\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "bg-denied.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'", background = true });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("background denied");
        File.Exists(marker).Should().BeFalse();
    }

    [Fact]
    public async Task PreExecHook_BackgroundAllow_StartsCommand()
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\nexit 0\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "bg-allowed.marker");
        var input = JsonSerializer.SerializeToElement(new { command = $"touch '{marker}'", background = true });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("Started in background");

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(marker) && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        File.Exists(marker).Should().BeTrue();
    }

    [Fact]
    public async Task PreExecHook_ReceivesCommandOnStdinIntact()
    {
        var captured = Path.Combine(_tempDir, "stdin.txt");
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat > '" + captured + "'\nexit 0\n");
        var ctx = ContextWithHook(_tempDir, hook);
        var command = "echo \"quoted\" && echo 'line2'\necho done";
        var input = JsonSerializer.SerializeToElement(new { command });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeFalse();
        File.ReadAllText(captured).Should().Be(command);
    }

    [Theory]
    [InlineData("BASH_ENV=/tmp/x echo hi")]
    [InlineData("export BASH_ENV")]
    [InlineData("export BASH_ENV=/tmp/x")]
    [InlineData("env BASH_ENV=/tmp/x echo hi")]
    [InlineData("unset BASH_ENV")]
    public async Task PreExecHook_Configured_DeniesBashEnvOverride(string command)
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\nexit 0\n", "allow-hook.sh");
        var ctx = ContextWithHook(_tempDir, hook);
        var marker = Path.Combine(_tempDir, "bash-env.marker");
        var full = command + "; touch '" + marker + "'";
        var input = JsonSerializer.SerializeToElement(new { command = full });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.Content.Should().Contain("BASH_ENV");
        File.Exists(marker).Should().BeFalse();
    }

    [Theory]
    [InlineData("echo BASH_ENV")]
    [InlineData("echo BASH_ENV=foo")]
    public async Task PreExecHook_Configured_AllowsBashEnvMention(string command)
    {
        var hook = WriteHook(_tempDir, "#!/bin/bash\ncat >/dev/null\nexit 0\n", "allow-hook.sh");
        var ctx = ContextWithHook(_tempDir, hook);
        var input = JsonSerializer.SerializeToElement(new { command });

        var result = await _tool.ExecuteAsync(input, ctx, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("BASH_ENV");
    }

    [Fact]
    public async Task NoPreExecHook_AllowsBashEnvOverrideAndSimpleCommand()
    {
        var input = JsonSerializer.SerializeToElement(new { command = "unset BASH_ENV; echo unchanged" });

        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("unchanged");
    }

    [Fact]
    public async Task VeryLargeOutput_LastMarkerLineSurvives_NoHeadOnlyCut()
    {
        // 200k lines ≈ 1.3 MB of stdout. The old 50k-char head cut dropped the
        // tail forever; the full output (including the final marker) must reach
        // the executor so ArtifactStore can persist it with the tail intact.
        var input = JsonSerializer.SerializeToElement(
            new { command = "seq 1 200000; echo MARKER_IS_THE_LAST_LINE", timeout_ms = 120000 });

        var result = await _tool.ExecuteAsync(input, _context, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Content.Should().Contain("MARKER_IS_THE_LAST_LINE");
        result.Content.Should().NotContain("truncated");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }


    private static string WriteHook(string dir, string body, string name = "hook.sh")
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, body);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static ToolContext ContextWithHook(string workDir, string hookPath)
    {
        var ctx = CreateContext(workDir);
        ctx.Config.Tools.Bash.PreExecHook = hookPath;
        return ctx;
    }

    private static ToolContext CreateContext(string workDir) => new()
    {
        ToolRegistry = new ToolRegistry(),
        Session = new SessionState(),
        Permissions = new PermissionEngine(new AppConfig(), new TerminalRenderer(), new TerminalRenderer()),
        Config = new AppConfig { WorkingDirectory = workDir },
        WorkingDirectory = workDir,
        WriteOutput = _ => { },
        AskUser = (_, _) => Task.FromResult(""),
    };
}
