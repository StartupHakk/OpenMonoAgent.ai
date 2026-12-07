using System.Text;
using System.Text.RegularExpressions;

namespace OpenMono.Session;

/// <summary>
/// Conservative "is this shell command plainly read-only?" check used by the explore budget.
/// A command is read-only only when every segment (split on <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>,
/// <c>|</c> and newlines) starts with a known read-only program, after skipping neutral
/// segments (<c>cd</c>, <c>export</c>, <c>sleep</c>, ...) and leading <c>NAME=value</c>
/// assignments. Any write redirection, command substitution, <c>tee</c>, <c>sed -i</c> or
/// unknown program makes the whole command count as an act. False "act" answers only weaken
/// the guard; false "read-only" answers would end turns that are doing real work, so every
/// doubt resolves to "not read-only".
/// </summary>
public static class ReadOnlyCommand
{
    private static readonly HashSet<string> ReadOnlyPrograms = new(StringComparer.Ordinal)
    {
        "ls", "cat", "head", "tail", "grep", "egrep", "fgrep", "rg", "wc", "stat", "file",
        "which", "type", "pwd", "echo", "printf", "tree", "du", "df", "ps", "printenv",
        "basename", "dirname", "realpath", "readlink", "uname", "whoami", "id", "hostname",
        "date", "cut", "tr", "nl", "jq", "diff", "cmp",
    };

    /// <summary>Segments that change no files and run nothing else; skipped entirely.</summary>
    private static readonly HashSet<string> NeutralPrograms = new(StringComparer.Ordinal)
    {
        "cd", "pushd", "popd", "export", "sleep", "true", ":", "set",
    };

    private static readonly HashSet<string> ReadOnlyGitSubcommands = new(StringComparer.Ordinal)
    {
        "status", "log", "diff", "show", "branch",
    };

    private static readonly HashSet<string> ReadOnlyGitBranchFlags = new(StringComparer.Ordinal)
    {
        "-a", "-r", "-v", "-vv", "--all", "--remotes", "--list", "--show-current", "--verbose",
    };

    private static readonly HashSet<string> ReadOnlyDockerSubcommands = new(StringComparer.Ordinal)
    {
        "ps", "inspect", "logs", "images", "version",
    };

    private static readonly HashSet<string> ReadOnlyFindBlocked = new(StringComparer.Ordinal)
    {
        "-delete", "-exec", "-execdir", "-ok", "-okdir", "-fprint", "-fprint0", "-fprintf", "-fls",
    };

    private static readonly Regex SafeRedirect =
        new(@"\d*>&\d+|&>\s*/dev/null|\d*>>?\s*/dev/null", RegexOptions.Compiled);

    private static readonly Regex Assignment =
        new(@"^[A-Za-z_][A-Za-z0-9_]*=", RegexOptions.Compiled);

    private static readonly Regex SegmentSplit =
        new(@"&&|\|\||;|\||\r?\n", RegexOptions.Compiled);

    public static bool IsReadOnly(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        // Command substitution / process substitution can hide anything (even inside quotes).
        if (command.Contains('`') || command.Contains("$(") || command.Contains("<(") || command.Contains(">("))
            return false;

        // Operators and redirections only count outside quotes: mask quoted text first.
        if (MaskQuoted(command) is not { } masked)
            return false;   // unbalanced quotes — don't guess

        // Any write redirection (after allowing fd duplication and /dev/null) is an act.
        if (SafeRedirect.Replace(masked, m => new string('_', m.Length)).Contains('>'))
            return false;

        var sawSegment = false;
        var start = 0;
        var separators = SegmentSplit.Matches(masked);
        for (var k = 0; k <= separators.Count; k++)
        {
            var end = k < separators.Count ? separators[k].Index : command.Length;
            var segment = command[start..end].Trim();
            if (k < separators.Count) start = end + separators[k].Length;
            if (segment.Length == 0)
                continue;
            if (segment.EndsWith('&') || segment.StartsWith('('))
                return false;
            sawSegment = true;
            if (!IsReadOnlySegment(segment))
                return false;
        }
        return sawSegment;
    }

    /// <summary>Replaces quoted characters with '_' (same length); null when quotes don't balance.</summary>
    private static string? MaskQuoted(string command)
    {
        var chars = command.ToCharArray();
        char quote = '\0';
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (quote == '\0')
            {
                if (c == '\\' && i + 1 < chars.Length) { chars[++i] = '_'; continue; }
                if (c is '\'' or '"') quote = c;
                continue;
            }
            if (c == quote) { quote = '\0'; continue; }
            if (quote == '"' && c == '\\' && i + 1 < chars.Length) { chars[i] = '_'; chars[++i] = '_'; continue; }
            chars[i] = '_';
        }
        return quote == '\0' ? new string(chars) : null;
    }

    /// <summary>Splits on unquoted whitespace and strips the quotes.</summary>
    private static List<string> Tokenize(string segment)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char quote = '\0';
        foreach (var c in segment)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; inToken = true; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (inToken) { tokens.Add(current.ToString()); current.Clear(); inToken = false; }
                continue;
            }
            current.Append(c);
            inToken = true;
        }
        if (inToken) tokens.Add(current.ToString());
        return tokens;
    }

    private static bool IsReadOnlySegment(string segment)
    {
        var tokens = Tokenize(segment);

        // Leading NAME=value assignments only set the environment for the command.
        var i = 0;
        while (i < tokens.Count && Assignment.IsMatch(tokens[i]))
            i++;
        if (i == tokens.Count)
            return true;

        var program = Path.GetFileName(tokens[i]);
        var args = tokens.Skip(i + 1).ToList();

        if (NeutralPrograms.Contains(program))
            return true;

        return program switch
        {
            "find" => !args.Any(ReadOnlyFindBlocked.Contains),
            "sed" => !args.Any(a => a == "--in-place" || a.StartsWith("--in-place=", StringComparison.Ordinal)
                                     || (a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('i'))),
            "sort" => !args.Any(a => a == "-o" || a.StartsWith("-o", StringComparison.Ordinal) || a.StartsWith("--output", StringComparison.Ordinal)),
            "env" => args.Count == 0,
            "git" => IsReadOnlyGit(args),
            "docker" => args.Count > 0 && ReadOnlyDockerSubcommands.Contains(args[0]),
            "dotnet" => args.Count > 0 && (args[0] is "--info" or "--version" || args[0].StartsWith("--list-", StringComparison.Ordinal)),
            _ => ReadOnlyPrograms.Contains(program),
        };
    }

    private static bool IsReadOnlyGit(List<string> args)
    {
        var j = 0;
        // Allow `git -C <dir>` / `git --no-pager` before the subcommand.
        while (j < args.Count && args[j].StartsWith('-'))
        {
            if (args[j] == "-C") j += 2;
            else if (args[j] is "--no-pager") j++;
            else return false;
        }
        if (j >= args.Count || !ReadOnlyGitSubcommands.Contains(args[j]))
            return false;
        if (args[j] == "branch")
            return args.Skip(j + 1).All(ReadOnlyGitBranchFlags.Contains);
        return true;
    }
}
