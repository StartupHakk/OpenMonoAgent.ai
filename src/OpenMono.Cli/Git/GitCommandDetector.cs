using OpenMono.Tools;

namespace OpenMono.Cli.Git;

/// <summary>
/// Decides whether a shell command plausibly needs the session's git auth at
/// run time — i.e. it invokes git with a subcommand that contacts a remote
/// (clone / fetch / pull / push / ls-remote / submodule ...). The Bash tool
/// gates the use-time SSH passphrase pause on this: <c>dotnet build</c> must
/// NOT nag for the key, and neither must local-only git (<c>status</c>,
/// <c>add</c>, <c>commit</c>, <c>log</c>, <c>diff</c>) — only commands that
/// actually authenticate against a remote do.
///
/// Reuses <see cref="BashParser"/> so pipelines, &amp;&amp;/;/; chains and $()/``
/// substitutions are already decomposed into segments. Common exec wrappers
/// (sudo / env / timeout / nice / nohup / command / time) are peeled before
/// classifying. Within git the classification is conservative: a known
/// LOCAL subcommand never needs auth; unknown git plumbing is assumed to need
/// it so a protected key never fails silently. Git invoked indirectly (through
/// make or a script) cannot be detected — the first attempt fails with
/// "Permission denied (publickey)" and the model retries the literal git
/// command, which then gets the unlock pause.
/// </summary>
public static class GitCommandDetector
{
    /// <summary>Subcommands that contact a remote or otherwise consult credentials.</summary>
    private static readonly HashSet<string> RemoteSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "clone", "fetch", "pull", "push", "ls-remote", "submodule", "credential", "send-email",
    };

    /// <summary>Subcommands that only ever touch the local repository.</summary>
    private static readonly HashSet<string> LocalSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "add", "am", "apply", "bisect", "blame", "branch", "bundle", "cat-file", "check-attr",
        "check-ignore", "checkout", "cherry", "cherry-pick", "clean", "commit", "config",
        "count-objects", "describe", "diff", "fast-export", "fast-import", "fsck", "gc",
        "grep", "hash-object", "init", "log", "ls-files", "ls-tree", "maintenance", "mv",
        "notes", "prune", "rebase", "reflog", "remote", "replace", "request-pull", "restore", "revert", "rm",
        "merge", "mergetool",
        "shortlog", "show", "show-ref", "sparse-checkout", "stash", "status", "stripspace",
        "switch", "symbolic-ref", "tag", "unpack-file", "update-index", "update-ref",
        "verify-commit", "verify-pack", "verify-tag", "whatchanged", "worktree", "write-tree",
    };

    /// <summary>git global options that take a separate value token.</summary>
    private static readonly string[] GitGlobalFlagsWithValues =
    [
        "c", "C", "git-dir", "work-tree", "namespace", "exec-path", "super-prefix", "shallow-file",
    ];

    /// <summary>True when the command should be considered for the git-auth pause.</summary>
    public static bool CommandMayRequireGitAuth(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        foreach (var seg in BashParser.Parse(command).Segments)
        {
            if (SegmentMayRequireGitAuth(seg.Binary, seg.Args))
                return true;
        }
        return false;
    }

    private static bool SegmentMayRequireGitAuth(string binary, IReadOnlyList<string> args)
    {
        var tokens = new List<string>(args);
        while (true)
        {
            var program = BaseName(binary);
            if (program.Equals("git", StringComparison.OrdinalIgnoreCase))
                return GitArgsMayRequireAuth(tokens);

            var peeled = program switch
            {
                "sudo" => Peel(tokens, SudoFlagsWithValues, skipEnvAssignments: false, skipLeadingNumber: false),
                "env" => Peel(tokens, [], skipEnvAssignments: true, skipLeadingNumber: false),
                "timeout" => Peel(tokens, TimeoutFlagsWithValues, skipEnvAssignments: false, skipLeadingNumber: true),
                "nice" => Peel(tokens, NiceFlagsWithValues, skipEnvAssignments: false, skipLeadingNumber: true),
                "command" or "nohup" or "time" => Peel(tokens, [], skipEnvAssignments: false, skipLeadingNumber: false),
                _ => null,
            };
            if (peeled is null)
                return false;
            (binary, tokens) = peeled.Value;
        }
    }

    private static bool GitArgsMayRequireAuth(List<string> args)
    {
        // git's global options precede the subcommand; peel them (with values).
        var i = 0;
        string? sub = null;
        while (i < args.Count)
        {
            var t = args[i];
            if (t.StartsWith('-') && t != "-")
            {
                i++;
                var name = t.TrimStart('-');
                if (!t.Contains('=') && GitGlobalFlagsWithValues.Contains(name, StringComparer.OrdinalIgnoreCase))
                    i++;
                continue;
            }
            sub = t;
            i++;
            break;
        }

        if (sub is null)
            return false; // bare `git`, `git --version`, `git --help` → usage only

        var rest = args.Skip(i).ToList();

        if (RemoteSubcommands.Contains(sub))
            return true;

        return sub.ToLowerInvariant() switch
        {
            // `git remote add origin git@host:r.git` records a remote URL — needs
            // the key concept; a plain listing (`git remote -v`) does not.
            "remote" => rest.Any(LooksLikeGitUrl),
            // `git archive --remote=...` reads from a remote repository.
            "archive" => rest.Any(a => a.StartsWith("--remote", StringComparison.OrdinalIgnoreCase)),
            // Known-local subcommands never authenticate; anything else (unknown
            // plumbing) is assumed to, so a protected key never fails silently.
            _ => !LocalSubcommands.Contains(sub),
        };
    }

    private static readonly string[] SudoFlagsWithValues =
        ["u", "user", "g", "group", "p", "prompt", "C", "chdir", "D", "dir", "T", "passwd-prompt", "preserve-env"];
    private static readonly string[] TimeoutFlagsWithValues =
        ["k", "kill-after", "s", "signal", "foreground", "preserve-status"];
    private static readonly string[] NiceFlagsWithValues = ["n", "adjustment"];

    /// <summary>
    /// Pop wrapper flags / env assignments / a leading duration until the real
    /// program token is found; returns its binary plus the remaining args.
    /// </summary>
    private static (string Binary, List<string> Args)? Peel(
        List<string> tokens, string[] flagsWithValues, bool skipEnvAssignments, bool skipLeadingNumber)
    {
        var i = 0;
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t.StartsWith('-') && t != "-")
            {
                i++;
                var name = t.TrimStart('-');
                if (!t.Contains('=') && flagsWithValues.Contains(name, StringComparer.OrdinalIgnoreCase))
                    i++;
                continue;
            }
            if (skipEnvAssignments && IsEnvAssignment(t))
            {
                i++;
                continue;
            }
            if (skipLeadingNumber && IsDuration(t))
            {
                skipLeadingNumber = false;
                i++;
                continue;
            }
            return (t, tokens.GetRange(i + 1, tokens.Count - i - 1));
        }
        return null;
    }

    private static bool IsEnvAssignment(string token)
    {
        var eq = token.IndexOf('=');
        if (eq <= 0) return false;
        var name = token[..eq];
        return char.IsLetter(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    private static bool IsDuration(string token)
    {
        var digits = token.TakeWhile(char.IsDigit).Count();
        return digits > 0 && digits <= token.Length;
    }

    private static bool LooksLikeGitUrl(string token)
    {
        if (token.Contains("://"))
            return true;
        // scp-style: [user@]host:path
        var at = token.IndexOf('@');
        if (at <= 0) return false;
        var colon = token.IndexOf(':', at);
        return colon > at;
    }

    private static string BaseName(string binary)
    {
        var idx = binary.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? binary[(idx + 1)..] : binary;
    }
}
