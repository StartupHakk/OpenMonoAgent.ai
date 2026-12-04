using System.Diagnostics;
using System.Text.Json;
using OpenMono.Config;
using OpenMono.Cli.Git;
using OpenMono.Permissions;

namespace OpenMono.Tools;

public sealed class BashTool : ToolBase
{
    public override string Name => "Bash";
    public override string Description =>
        "Execute a shell command. The working directory persists between calls. " +
        "Use for git, build tools, and other system operations. " +
        "Commands run NON-INTERACTIVELY: stdin is closed, so a command that waits for input " +
        "(e.g. `create-next-app`, `npm init`) will get EOF instead of hanging — always pass " +
        "non-interactive flags such as `--yes`/`-y` and set CI=1 for scaffolders. " +
        "For long-running processes that do not exit on their own (servers, watchers, " +
        "`dotnet run`, `npm start`, etc.) set background=true — that spawns the process " +
        "detached, writes stdout+stderr to a log file under the temp scratch dir " +
        "(e.g. /tmp/openmono/bg/), and returns the PID + log path immediately so the " +
        "conversation can continue.";

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddProperty("command", new { type = "string", minLength = 1, description = "The bash command to execute" })
        .AddInteger("timeout_ms", "Timeout in milliseconds (default: 300000, max: 600000). Ignored when background=true.", minimum: 1, maximum: 600000)
        .AddBoolean("background", "If true, launch the process detached, write stdout+stderr to a log file under the temp scratch dir (e.g. /tmp/openmono/bg/), and return the PID + log path immediately. Use for servers, watchers, or anything that never exits on its own.")
        .Require("command");

    public override PermissionLevel RequiredPermission(JsonElement input)
    {
        var command = input.GetProperty("command").GetString() ?? "";

        return SanityCheck.IsDestructiveCommand(command) ? PermissionLevel.Deny : PermissionLevel.Ask;
    }

    public override IReadOnlyList<Capability> RequiredCapabilities(JsonElement input)
    {
        var command = input.TryGetProperty("command", out var cmd) ? cmd.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
            return [];

        var parseResult = BashParser.Parse(command);
        var caps = new List<Capability>(BashParser.ToCapabilities(parseResult));

        foreach (var seg in parseResult.Segments)
        {
            var vcsCap = DetectVcsMutation(seg);
            if (vcsCap is not null)
                caps.Add(vcsCap);
        }

        return caps;
    }

    private static VcsMutationCap? DetectVcsMutation(CommandSegment seg)
    {
        if (!seg.Binary.Equals("git", StringComparison.OrdinalIgnoreCase))
            return null;

        if (seg.Args.Count == 0)
            return null;

        var subcommand = seg.Args[0].ToLowerInvariant();

        return subcommand switch
        {
            "push" => new VcsMutationCap(".", "push"),
            "commit" => new VcsMutationCap(".", "commit"),
            "merge" => new VcsMutationCap(".", "merge"),
            "rebase" => new VcsMutationCap(".", "rebase"),
            "reset" => new VcsMutationCap(".", "reset"),
            "stash" => new VcsMutationCap(".", "stash"),
            "cherry-pick" => new VcsMutationCap(".", "cherry-pick"),
            "checkout" when seg.Args.Contains("-b") => new VcsMutationCap(".", "branch"),
            "branch" when seg.Args.Any(a => a is "-d" or "-D") => new VcsMutationCap(".", "branch-delete"),
            _ => null
        };
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
    {
        var command = input.GetProperty("command").GetString()!;
        var background = input.TryGetProperty("background", out var b)
            && b.ValueKind == JsonValueKind.True;

        if (background)
            return await RunBackgroundAsync(command, context, ct);

        var timeoutMs = input.TryGetProperty("timeout_ms", out var t) ? t.GetInt32() : 300_000;
        if (timeoutMs <= 0) timeoutMs = 300_000;
        timeoutMs = Math.Min(timeoutMs, 600_000);

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            ArgumentList = { "-c", command },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = context.WorkingDirectory,
        };

        psi.Environment["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? "/root";
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";

        // Per-session git auth (hot-swappable): layer this session's selected
        // profile onto this child only. No-op (host pass-through) when none set.
        // The passphrase PAUSE and the HTTPS credential injection are both gated
        // on the command actually consulting git auth — `dotnet build` and
        // local-only git must never nag for the key, and a plain `env` must never
        // see the PAT.
        var mayNeedGitAuth = GitCommandDetector.CommandMayRequireGitAuth(command);
        var gitPass = mayNeedGitAuth
            ? await ResolveGitPassphraseAsync(context, ct)
            : ((string? Passphrase, string? Refusal)) (null, null);
        if (gitPass.Refusal is not null)
            return ToolResult.PermissionDenied(gitPass.Refusal);
        GitAuthApplier.ApplyTo(psi, context.Session.Meta.GitProfileName, context.Config.Git, gitPass.Passphrase, mayNeedGitAuth);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"Failed to start process: {ex.Message}");
        }

        if (process is null)
            return ToolResult.Error($"Failed to start process for command: {command}");

        try { process.StandardInput.Close(); } catch { }

        using (process)
        {

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {

                await KillProcessTreeAsync(process);

                if (ct.IsCancellationRequested)
                    return ToolResult.Error($"Command cancelled by user: {command}");

                return ToolResult.Error(
                    $"Command timed out after {timeoutMs}ms and was terminated (entire process tree killed): {command}");
            }
            catch (Exception ex)
            {
                await KillProcessTreeAsync(process);
                return ToolResult.Error($"Failed while awaiting process: {ex.Message}");
            }

            string stdout, stderr;
            try
            {
                stdout = await stdoutTask;
                stderr = await stderrTask;
            }
            catch (OperationCanceledException)
            {
                stdout = string.Empty;
                stderr = string.Empty;
            }

            var output = new List<string>();
            if (!string.IsNullOrWhiteSpace(stdout))
                output.Add(stdout.TrimEnd());
            if (!string.IsNullOrWhiteSpace(stderr))
                output.Add($"[stderr]\n{stderr.TrimEnd()}");

            var content = output.Count > 0 ? string.Join('\n', output) : "(no output)";

            if (process.ExitCode != 0)
                content = $"Exit code: {process.ExitCode}\n{content}";

            const int maxLength = 50_000;
            if (content.Length > maxLength)
                content = content[..maxLength] + $"\n... (truncated, {content.Length} total chars)";

            return process.ExitCode == 0
                ? ToolResult.Success(content)
                : ToolResult.Error(content);
        }
    }

    /// <summary>
    /// Git SSH passphrase resolution at USE time (the sudo 'ask' analogue). Returns
    /// the verified ephemeral passphrase to inject, or a model-directed refusal text
    /// when the key is protected and could not be unlocked. Null-passphrase + null
    /// refusal means "nothing to do" (no profile, HTTPS, or an unprotected key).
    /// NEVER reads a stored passphrase — there is none; it collects it on demand via
    /// the protected secret channel and caches the unlock in memory for the session.
    /// </summary>
    private static async Task<(string? Passphrase, string? Refusal)> ResolveGitPassphraseAsync(
        ToolContext context, CancellationToken ct)
    {
        var profileName = context.Session.Meta.GitProfileName;
        if (string.IsNullOrWhiteSpace(profileName))
            return (null, null);

        // Already unlocked this session? Reuse the in-memory passphrase; never re-prompt.
        if (SessionSecretRegistry.IsUnlocked(context.Session.Id, profileName))
            return (SessionSecretRegistry.Peek(context.Session.Id, profileName)!.Passphrase, null);

        // A previous attempt was refused (one-shot) — report it once, then clear.
        var pending = SessionSecretRegistry.Peek(context.Session.Id, profileName);
        if (pending is { IsUnlocked: false })
            return (null, pending.Failure);

        // Resolve the key path; if it is not an SSH key (or no key), nothing to do.
        string? keyPath;
        try
        {
            // Resolve by the session's selected profile NAME (session meta — the
            // same name ApplyTo uses at spawn), not the env-only config path: an
            // extension-set profile lives on the session, not OPENMONO_GIT_PROFILE,
            // so ResolveSelectedSshKey(config) would return null and skip the
            // passphrase pause, leaving a protected key to fail BatchMode.
            keyPath = GitAuthApplier.ResolveSshKeyFor(profileName, context.Config.Git);
        }
        catch (ArgumentException ex)
        {
            return (null, $"git SSH key for profile '{profileName}' could not be resolved: {ex.Message} " +
                "The git command did NOT run. Do NOT retry — switch git profiles or ask the user. " +
                "Local-only git (status, add, commit, log, diff, branch, checkout, stash) runs " +
                "unlocked and does NOT need this key.");
        }
        if (string.IsNullOrEmpty(keyPath))
            return (null, null); // https profile / no ssh key — no passphrase concept

        // Unprotected key (or ssh-keygen unavailable) → the normal BatchMode path.
        if (!GitAuthApplier.KeyNeedsPassphrase(keyPath))
            return (null, null);

        // Protected + locked → collect the passphrase on demand, exactly like sudo.
        if (context.Interaction is not null)
        {
            // ACP surface: throws PendingUserResponseException (a Secret pause). The
            // resume branch verifies + attaches an UNLOCKED grant, then re-drives us
            // and we fall into the IsUnlocked fast path above.
            await context.Interaction.RequestSecretAsync(
                $"Unlock SSH key for git profile '{profileName}'", profileName, keyPath, ct);
            // Unreachable in ACP (throws); defensive fallback for completeness.
            var afterPause = SessionSecretRegistry.Peek(context.Session.Id, profileName);
            return afterPause switch
            {
                null => (null, $"No passphrase was supplied for git profile '{profileName}'. The git command did " +
                    "NOT run. Re-send so the user can unlock the key. Local-only git (status, add, commit, log, " +
                    "diff, branch, checkout, stash) runs unlocked and does NOT need this key."),
                { IsUnlocked: true } => (afterPause.Passphrase, null),
                _ => (null, afterPause.Failure),
            };
        }

        // TUI / operator surface: run the attempt loop in place (AskSecret prompt).
        var flow = await SshPassphraseFlow.RunAsync(context.AskSecret, keyPath, profileName, ct);
        if (!flow.Verified)
            return (null, flow.ModelMessage);
        SessionSecretRegistry.Attach(context.Session.Id, profileName, SshPassphraseGrant.Unlocked(flow.Passphrase!));
        context.Output?.WriteInfo($"\u2713 SSH key unlocked for git profile '{profileName}' (held in memory this session).");
        return (flow.Passphrase, null);
    }

    private static async Task<ToolResult> RunBackgroundAsync(string command, ToolContext context, CancellationToken ct)
    {
        // Logs live in the temp scratch dir (e.g. /tmp) — NOT under $HOME. Two
        // reasons: (1) $HOME in the container is /home/agent, which is ephemeral
        // and not bind-mounted, so logs vanished on container stop; (2) the
        // sandbox (PathGuard) confines the agent's file tools to the workspace
        // plus the temp scratch dir, so a $HOME path the agent was told to `tail`
        // was denied. /tmp is allowed by the guard, so the follow-up tail works.
        var bgDir = Path.Combine(Path.GetTempPath(), "openmono", "bg");
        try { Directory.CreateDirectory(bgDir); }
        catch (Exception ex)
        {
            return ToolResult.Error($"Failed to create background log directory {bgDir}: {ex.Message}");
        }

        var logName = $"bg-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.log";
        var logPath = Path.Combine(bgDir, logName);

        var wrapped = $"exec >>'{logPath}' 2>&1; {command}";

        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            ArgumentList = { "-c", wrapped },
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = context.WorkingDirectory,
        };
        psi.Environment["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? "/root";
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";

        var bgMayNeedGitAuth = GitCommandDetector.CommandMayRequireGitAuth(command);
        var bgPass = bgMayNeedGitAuth
            ? await ResolveGitPassphraseAsync(context, ct)
            : ((string? Passphrase, string? Refusal)) (null, null);
        if (bgPass.Refusal is not null)
            return ToolResult.PermissionDenied(bgPass.Refusal);
        GitAuthApplier.ApplyTo(psi, context.Session.Meta.GitProfileName, context.Config.Git, bgPass.Passphrase, bgMayNeedGitAuth);

        Process? process;
        try
        {
            process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"Failed to start background process: {ex.Message}");
        }
        if (process is null)
            return ToolResult.Error($"Failed to start background process for command: {command}");

        var pid = process.Id;

        var summary =
            $"Started in background — PID {pid}\n" +
            $"Log: {logPath}\n" +
            "\n" +
            "Follow-ups (run foreground):\n" +
            $"  tail -n 50 {logPath}   # peek at output\n" +
            $"  tail -f {logPath}      # stream output (avoid in agent — use sleep+tail -n instead)\n" +
            $"  kill {pid}             # stop the process\n" +
            $"  kill -9 {pid}          # force-kill if the process won't stop\n";
        return ToolResult.Success(summary);
    }

    private static async Task KillProcessTreeAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {

        }
        catch (Exception)
        {

        }

        try
        {
            using var graceCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(graceCts.Token);
        }
        catch
        {

        }
    }

}
