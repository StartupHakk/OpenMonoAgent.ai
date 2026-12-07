using System.Diagnostics;
using OpenMono.Config;

namespace OpenMono.Cli.Git;

/// <summary>
/// Resolves a git auth profile (settings.json "git" section) into the env vars
/// a git child needs to authenticate as it, and layers them onto a
/// <see cref="ProcessStartInfo"/>.
///
/// HTTPS: git's env-level config (GIT_CONFIG_COUNT/KEY/VALUE) supplies
/// credential.https://&lt;host&gt;.username / .password plus identity, and
/// credential.helper=!true so a host helper (store/cache/osxkeychain) can't
/// shadow the config-level credentials.
///
/// SSH: GIT_SSH_COMMAND is overridden with -i &lt;key&gt; + IdentitiesOnly so
/// exactly that key is offered (it must live under ~/.ssh — the launcher
/// mounts that directory read-only into the container).
///
/// The launcher already exports GIT_CONFIG_COUNT=1 (safe.directory), so the
/// resolver APPENDS to any inherited triplets instead of clobbering them.
///
/// Per-session: the profile NAME lives on the session (SessionMetadata
/// GitProfileName), and <see cref="ApplyTo"/> layers the resolved env onto each
/// Bash child at spawn time. That keeps multi-session ACP from sharing one
/// process-global git identity, and makes the selection hot-swappable (TUI
/// /git, ACP POST /sessions/{id}/git) without restarting the process. A null
/// name is a no-op → legacy host pass-through.
/// </summary>
public static class GitAuthApplier
{
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>();

    /// <summary>
    /// Resolve the session's selected profile (SessionProfile → Default) into env
    /// vars. No profile → empty dict (legacy host pass-through); a requested-but-
    /// unknown/malformed name throws (startup callers surface it as a warning).
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResolveEnvVars(GitConfig config)
    {
        var (profile, error) = config.ResolveSelectedProfile();
        if (error is not null)
            throw new ArgumentException($"git auth: {error}", nameof(config));
        if (profile is null)
            return Empty;
        return BuildEnvVars(profile);
    }

    /// <summary>
    /// Resolve the selected profile's SSH key path (for use-time passphrase
    /// detection). Returns null when no profile / no ssh key is selected, so the
    /// caller skips passphrase handling entirely. Throws for a malformed ssh key
    /// (same contract as <see cref="BuildEnvVars"/>).
    /// </summary>
    public static string? ResolveSelectedSshKey(GitConfig config)
    {
        var (profile, error) = config.ResolveSelectedProfile();
        if (error is not null || profile is null)
            return null;
        if (profile.Type != "ssh")
            return null;
        return ResolveSshKey(profile);
    }

    /// <summary>
    /// Resolve the SSH key path for an EXPLICIT profile name — the session's
    /// selected profile, which may come from the ACP <c>POST /sessions/{id}/git</c>
    /// endpoint (session meta) rather than the <c>OPENMONO_GIT_PROFILE</c> env. The
    /// env-only <see cref="ResolveSelectedSshKey"/> cannot see a session-meta
    /// selection, so per-child passphrase detection must resolve by the same name
    /// <see cref="ApplyTo"/> applies, or a passphrase-protected key silently falls
    /// through to BatchMode and fails with "Permission denied (publickey)".
    /// Mirrors <see cref="ResolveEnvVarsFor"/>: null/unknown name or a non-ssh
    /// profile returns null so the caller skips passphrase handling entirely.
    /// </summary>
    public static string? ResolveSshKeyFor(string? name, GitConfig git)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        if (!git.Profiles.TryGetValue(name!, out var profile))
            return null;
        if (profile.Type != "ssh")
            return null;
        return ResolveSshKey(profile);
    }

    /// <summary>
    /// Whether <paramref name="keyPath"/> is a private key protected by a
    /// passphrase. Uses <c>ssh-keygen -y -P "" -f &lt;key&gt;</c>: a passphrase-less
    /// (or public) key prints the public key and exits 0; a passphrase-protected key
    /// fails with "Bad passphrase". A missing binary, unreadable key, or any other
    /// failure returns false so we fall through to the existing BatchMode path
    /// instead of nagging for a passphrase we cannot verify.
    /// </summary>
    public static bool KeyNeedsPassphrase(string keyPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
            return false;
        var (exit, _, stderr) = RunSshKeygen("-y", "-P", "", "-f", keyPath);
        if (exit is null)
            return false;                       // ssh-keygen unavailable / failed to run
        if (exit == 0)
            return false;                        // unlocked without a passphrase
        return stderr.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("bad", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verify a candidate passphrase against <paramref name="keyPath"/> using
    /// <c>ssh-keygen -y -f &lt;key&gt;</c>. True only on exit 0. The passphrase is
    /// never placed on the command line (that shows up in <c>ps</c> and
    /// <c>/proc/&lt;pid&gt;/cmdline</c>). A 0700 askpass helper, created for this
    /// call and deleted afterwards, prints <c>OPENMONO_SSH_PASS</c> when
    /// ssh-keygen asks — the same channel the exec-path askpass helper uses.
    /// The secret is not in the script and not in argv. It is in the child
    /// environment (<c>OPENMONO_SSH_PASS</c>), which on Linux is readable by the
    /// same user via <c>/proc/&lt;pid&gt;/environ</c> and not by other users.
    /// OpenSSH 8.4+ is asked with <c>SSH_ASKPASS_REQUIRE=force</c>. Older
    /// builds also get the passphrase on stdin (ssh-keygen reads it when
    /// askpass is not used) and <c>DISPLAY</c> so a build that only honors
    /// askpass off a tty still can. Callers wipe their own copy after.
    /// </summary>
    public static bool VerifyPassphrase(string keyPath, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
            return false;

        string? askpassDir = null;
        try
        {
            var askpass = CreateEphemeralAskpass(out askpassDir);
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["SSH_ASKPASS"] = askpass,
                ["OPENMONO_SSH_PASS"] = passphrase,
            };
            // No -P. The secret stays out of argv.
            string? stdin = null;
            if (AskpassRequireSupported())
            {
                env["SSH_ASKPASS_REQUIRE"] = "force";
            }
            else
            {
                // Pre-8.4 has no SSH_ASKPASS_REQUIRE. DISPLAY makes older ssh
                // use askpass when there is no tty; stdin covers a build that
                // ignores askpass and reads the passphrase from the pipe.
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                    env["DISPLAY"] = ":0";
                stdin = passphrase + "\n";
            }
            var (exit, _, _) = RunSshKeygen(env, ["-y", "-f", keyPath], stdin);
            return exit == 0;
        }
        finally
        {
            DeleteDirectoryBestEffort(askpassDir);
        }
    }

    /// <summary>Run ssh-keygen with the given args. exit = process exit code, or
    /// null if ssh-keygen could not be located / started / timed out. Args go
    /// through ArgumentList verbatim — no shell, no quoting round-trip. stdin is
    /// redirected and closed (EOF, never a prompt), and both output streams are
    /// drained concurrently so a chatty child cannot deadlock on a full pipe.
    /// The overload that takes an environment dictionary layers those variables
    /// onto the child only; verify uses that for SSH_ASKPASS so the passphrase
    /// never enters argv.</summary>
    private static (int? Exit, string Stdout, string Stderr) RunSshKeygen(params string[] args)
        => RunSshKeygen(env: null, args, stdin: null);

    private static (int? Exit, string Stdout, string Stderr) RunSshKeygen(
        IReadOnlyDictionary<string, string>? env, string[] args, string? stdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "ssh-keygen",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        if (env is not null)
        {
            foreach (var (key, value) in env)
                psi.Environment[key] = value;
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return (null, "", "");
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            try
            {
                if (!string.IsNullOrEmpty(stdin))
                    proc.StandardInput.Write(stdin);
            }
            catch (IOException)
            {
                // The child already exited (a test double, or ssh-keygen that
                // took the passphrase from askpass and closed the pipe).
            }
            try { proc.StandardInput.Close(); } catch (IOException) { }
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (null, "", "");
            }
            return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }
        catch
        {
            return (null, "", "");               // ssh-keygen not installed
        }
    }

    // POSIX single-quote escaping: the value is embedded in GIT_SSH_COMMAND, which
    // git later runs through a shell, so each token must survive as one word.
    private static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>
    /// Resolve an explicit profile name against the config. Returns empty on null
    /// or unknown/malformed — the per-child and hot-swap paths treat "no valid
    /// selection" as a silent no-op (legacy pass-through) rather than an error, so
    /// a mid-session swap to a bad name degrades gracefully instead of failing
    /// every git command.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResolveEnvVarsFor(string? name, GitConfig git)
        => ResolveEnvVarsFor(name, git, sshPassphrase: null);

    /// <summary>
    /// Resolve an explicit profile name, optionally layering an EPHEMERAL (use-time,
    /// never-persisted) SSH key passphrase. SSH + non-empty passphrase → drop
    /// BatchMode and unlock via the askpass helper; null/empty → BatchMode path
    /// (aborts cleanly if the key is protected). The caller must collect + verify the
    /// passphrase BEFORE passing it here (see SshPassphraseFlow / the ACP resume).
    /// </summary>
    public static IReadOnlyDictionary<string, string> ResolveEnvVarsFor(
        string? name, GitConfig git, string? sshPassphrase, bool gitAuthCommand = true)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Empty;
        if (!git.Profiles.TryGetValue(name!, out var profile))
            return Empty;
        if (string.IsNullOrWhiteSpace(profile.Type) ||
            (profile.Type != "ssh" && profile.Type != "https"))
            return Empty;
        return BuildEnvVars(profile, sshPassphrase, gitAuthCommand);
    }

    /// <summary>
    /// Layer the named profile's env onto <paramref name="psi"/> for one child.
    /// Inherited process env (including the launcher's safe.directory triplet) is
    /// preserved — the child's env starts as a copy of the process env, and we only
    /// add/override the git keys on top. Null name, unknown name, or a name whose
    /// profile fails to resolve (e.g. token_env unset) is a no-op so the child falls
    /// back to the host's own credentials instead of failing to launch.
    /// </summary>
    public static void ApplyTo(ProcessStartInfo psi, string? name, GitConfig git)
        => ApplyTo(psi, name, git, sshPassphrase: null, gitAuthCommand: true);

    /// <summary>
    /// Layer the named profile's env onto <paramref name="psi"/>, optionally with an
    /// ephemeral SSH passphrase collected at use-time. See the other overload for the
    /// no-op / pass-through rules. When <paramref name="gitAuthCommand"/> is false the
    /// command was determined (GitCommandDetector) not to consult git auth, so HTTPS
    /// credentials are NOT injected — a plain <c>env</c>, build script or
    /// <c>npm install</c> must never see the PAT (it would land in tool output, chat
    /// history and session logs). Identity (user.name/user.email) stays: harmless and
    /// needed for local commits.
    /// </summary>
    public static void ApplyTo(ProcessStartInfo psi, string? name, GitConfig git, string? sshPassphrase, bool gitAuthCommand = true)
    {
        IReadOnlyDictionary<string, string> vars;
        try
        {
            vars = ResolveEnvVarsFor(name, git, sshPassphrase, gitAuthCommand);
        }
        catch (ArgumentException)
        {
            vars = Empty;
        }
        foreach (var (key, value) in vars)
            psi.Environment[key] = value;
    }

    /// <summary>
    /// The single profile→env computation shared by the startup and per-child
    /// paths: start from whatever the launcher already exported, drop any host
    /// credential helper, then add this profile's credential + identity entries.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildEnvVars(GitProfile profile)
        => BuildEnvVars(profile, sshPassphrase: null, gitAuthCommand: true);

    public static IReadOnlyDictionary<string, string> BuildEnvVars(GitProfile profile, string? sshPassphrase, bool gitAuthCommand = true)
    {
        var entries = new List<(string Key, string Value)>();

        // Start from whatever the launcher already exported.
        if (int.TryParse(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), out var count) && count > 0)
        {
            for (var i = 0; i < count; i++)
            {
                var k = Environment.GetEnvironmentVariable($"GIT_CONFIG_KEY_{i}");
                var v = Environment.GetEnvironmentVariable($"GIT_CONFIG_VALUE_{i}");
                if (k is not null)
                    entries.Add((k, v ?? string.Empty));
            }
        }

        // Any host-level credential helper in the environment (e.g. a
        // launcher-supplied credential.helper) would otherwise shadow the
        // config-level credentials below — drop it from the re-exported set.
        for (var i = entries.Count - 1; i >= 0; i--)
            if (entries[i].Key == "credential.helper")
                entries.RemoveAt(i);

        string? sshCommand = null;
        string? askpass = null;
        var extraEnv = new Dictionary<string, string>(StringComparer.Ordinal);

        switch (profile.Type)
        {
            case "https":
            {
                var host = string.IsNullOrWhiteSpace(profile.Host) ? "github.com" : profile.Host!.Trim();
                // Credentials reach the child ONLY for commands that may consult
                // git auth — see ApplyTo. A non-git command gets nothing secret,
                // and the token is not even resolved: an unset token_env must not
                // sink the identity vars a local commit still needs.
                if (gitAuthCommand)
                {
                    var token = ResolveToken(profile, host);
                    entries.Add(("credential.helper", "!true"));
                    entries.Add(($"credential.https://{host}.username", profile.User ?? "git"));
                    entries.Add(($"credential.https://{host}.password", token));
                }
                break;
            }
            case "ssh":
            {
                var key = ResolveSshKey(profile);
                // No passphrase is ever stored on the profile. When the caller has
                // supplied an EPHEMERAL, already-verified passphrase (collected at
                // use-time like sudo 'ask'), unlock through the askpass helper;
                // otherwise use BatchMode, which aborts cleanly on the prompt.
                if (string.IsNullOrEmpty(sshPassphrase))
                {
                    sshCommand =
                        $"ssh -i {ShellQuote(key)} -o IdentitiesOnly=yes -o BatchMode=yes -o StrictHostKeyChecking=accept-new";
                }
                else
                {
                    sshCommand =
                        $"ssh -i {ShellQuote(key)} -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new";
                    askpass = EnsureAskpassHelper();
                    extraEnv["SSH_ASKPASS"] = askpass;
                    extraEnv["SSH_ASKPASS_REQUIRE"] = "force";
                    extraEnv["OPENMONO_SSH_PASS"] = sshPassphrase!;
                }
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.User))
            entries.Add(("user.name", profile.User!));
        if (!string.IsNullOrWhiteSpace(profile.Email))
            entries.Add(("user.email", profile.Email!));

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        result["GIT_CONFIG_COUNT"] = entries.Count.ToString();
        for (var i = 0; i < entries.Count; i++)
        {
            result[$"GIT_CONFIG_KEY_{i}"] = entries[i].Key;
            result[$"GIT_CONFIG_VALUE_{i}"] = entries[i].Value;
        }
        if (sshCommand is not null)
            result["GIT_SSH_COMMAND"] = sshCommand;
        foreach (var (k, v) in extraEnv)
            result[k] = v;

        return result;
    }

    private static bool? _askpassRequire;
    /// <summary>Test seam. Null uses <c>ssh -V</c>.</summary>
    internal static bool? AskpassRequireOverride;

    /// <summary><c>SSH_ASKPASS_REQUIRE</c> arrived in OpenSSH 8.4.</summary>
    internal static bool SshSupportsAskpassRequire(string? banner)
    {
        if (string.IsNullOrEmpty(banner))
            return false;
        var match = System.Text.RegularExpressions.Regex.Match(banner, @"OpenSSH_(\d+)\.(\d+)");
        if (!match.Success)
            return false;
        var major = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        return major > 8 || (major == 8 && minor >= 4);
    }

    private static bool AskpassRequireSupported()
    {
        if (AskpassRequireOverride is bool forced)
            return forced;
        if (_askpassRequire is bool cached)
            return cached;
        string banner;
        try
        {
            var psi = new ProcessStartInfo("ssh", "-V")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                banner = "";
            else
            {
                var err = proc.StandardError.ReadToEnd();
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(5_000);
                banner = err + output;
            }
        }
        catch
        {
            banner = "";
        }
        _askpassRequire = SshSupportsAskpassRequire(banner);
        return _askpassRequire.Value;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "mkdir")]
    private static extern int Mkdir(string path, uint mode);

    // A tiny askpass helper that echoes the passphrase exported as
    // OPENMONO_SSH_PASS. The secret itself only lives in the child's environment,
    // never in the script. The long-lived copy (exec path) is created once per
    // process; verify creates a private copy and deletes it when ssh-keygen
    // returns. Both live inside the user's private data dir (never shared /tmp —
    // on a multi-user box a fixed /tmp path can be pre-created/symlinked before
    // we chmod it).
    private const string AskpassScript = "#!/bin/sh\nprintf '%s\\n' \"$OPENMONO_SSH_PASS\"\n";

    private static readonly UnixFileMode OwnerOnly =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static string? _askpassPath;
    private static readonly object AskpassLock = new();

    /// <summary>
    /// 0700 directory + 0700 askpass script for one <see cref="VerifyPassphrase"/>
    /// call. <paramref name="directory"/> is the private directory to delete
    /// afterwards. On failure the directory is removed here, because a throw
    /// does not publish an out value to the caller.
    /// </summary>
    private static string CreateEphemeralAskpass(out string directory)
    {
        // Assigned before any work that can throw. A throw does not publish an
        // out value to the caller, so the catch deletes the directory itself.
        directory = Path.Combine(
            ResolveDataDir(), "git-askpass", "verify-" + Guid.NewGuid().ToString("N"));
        try
        {
            var parent = Path.GetDirectoryName(directory)!;
            Directory.CreateDirectory(parent);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(parent, OwnerOnly);

            // mkdir(0700) is atomic. 0700 has no group/other bits, so umask
            // cannot widen it. A later chmod only covers the Windows path
            // and a directory that already existed.
            if (!OperatingSystem.IsWindows())
            {
                var rc = Mkdir(directory, 0x1C0);
                if (rc != 0 && !Directory.Exists(directory))
                    throw new IOException($"mkdir {directory} failed");
                File.SetUnixFileMode(directory, OwnerOnly);
            }
            else
            {
                Directory.CreateDirectory(directory);
            }

            var path = Path.Combine(directory, "askpass.sh");
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(path, AskpassScript);
                return path;
            }

            using (var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = OwnerOnly,
            }))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(AskpassScript);
                fs.Write(bytes, 0, bytes.Length);
            }
            return path;
        }
        catch
        {
            DeleteDirectoryBestEffort(directory);
            throw;
        }
    }

    private static void DeleteDirectoryBestEffort(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return;
        try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
    }

    private static string ResolveDataDir()
    {
        var dataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
            dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
    }

    private static string EnsureAskpassHelper()
    {
        lock (AskpassLock)
        {
            if (_askpassPath is not null && File.Exists(_askpassPath)) return _askpassPath;
            var dir = Path.Combine(ResolveDataDir(), "git-askpass");
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = Path.Combine(dir, "askpass.sh");
            File.WriteAllText(path, AskpassScript);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, OwnerOnly);
            _askpassPath = path;
            return path;
        }
    }

    private static string ResolveToken(GitProfile profile, string host)
    {
        if (!string.IsNullOrEmpty(profile.TokenEnv))
        {
            var fromEnv = Environment.GetEnvironmentVariable(profile.TokenEnv);
            if (string.IsNullOrEmpty(fromEnv))
                throw new ArgumentException(
                    $"git auth: token env var '{profile.TokenEnv}' is not set — " +
                    $"export it before starting the agent");
            return fromEnv;
        }
        if (!string.IsNullOrEmpty(profile.Token))
            return profile.Token;
        throw new ArgumentException(
            $"git auth: https profile has neither 'token' nor 'token_env' set (host {host})");
    }

    private static string ResolveSshKey(GitProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.SshKey))
            throw new ArgumentException("git auth: ssh profile has no 'ssh_key' set");

        var expanded = profile.SshKey!;

        // openmono://git-profiles/<rel> — a key the extension copied into the shared
        // data dir (host ~/.openmono, mounted into the container as OPENMONO_DATA_DIR).
        // Resolved per-environment so the same settings.json works on host and in the
        // sandbox; ~/.ssh itself is never mounted.
        if (expanded.StartsWith("openmono://", StringComparison.Ordinal))
        {
            var rel = expanded["openmono://".Length..].Replace('/', Path.DirectorySeparatorChar);
            var dataDir = ResolveDataDir();
            var keyPath = Path.GetFullPath(Path.Combine(dataDir, rel));
            if (!keyPath.StartsWith(dataDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException(
                    $"git auth: ssh_key '{profile.SshKey}' resolves outside the OpenMono data dir");
            if (!File.Exists(keyPath))
                throw new ArgumentException(
                    $"git auth: ssh_key '{profile.SshKey}' not found at {keyPath} — re-add the profile from the Git panel");
            return keyPath;
        }

        var home = Path.GetFullPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (expanded.StartsWith("~/", StringComparison.Ordinal))
            expanded = Path.Combine(home, expanded[2..]);
        expanded = Path.GetFullPath(expanded);

        var sshDir = Path.TrimEndingDirectorySeparator(Path.Combine(home, ".ssh"));
        if (!expanded.StartsWith(sshDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"git auth: ssh_key '{expanded}' must live under ~/.ssh or the OpenMono data dir " +
                "(git-profiles)");
        }
        return expanded;
    }
}
