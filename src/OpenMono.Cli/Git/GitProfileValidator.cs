namespace OpenMono.Cli.Git;

/// <summary>
/// Shared validation/normalization rules for git auth profiles, used by both the
/// TUI <c>/git add</c> wizard and the ACP create-profile endpoint so the two paths
/// enforce one rule set. All path checks run server-side (host/container FS): the
/// SSH key must live under <c>~/.ssh</c> because that is the directory the container
/// launcher mounts read-only (see <see cref="AgentContainer"/>).
/// </summary>
public static class GitProfileValidator
{
    public const string DefaultHost = "github.com";

    /// <summary>
    /// Test seam: overrides the home directory used by <see cref="NormalizeSshKey"/>.
    /// On Unix <c>GetFolderPath(UserProfile)</c> returns the passwd home and ignores
    /// <c>HOME</c>, so tests set this to a temp dir. Always null in production.
    /// </summary>
    internal static string? HomeOverrideForTests { get; set; }

    /// <summary>Profile names: letters, digits, '-' or '_', 1–32 chars, no spaces.</summary>
    public static bool IsValidName(string name) =>
        name.Length > 0 && name.Length <= 32 &&
        name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    /// <summary>A display label: non-empty, at most 64 chars, with at least one letter or digit.</summary>
    public static bool IsValidLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label) && label.Trim().Length <= 64 &&
        label.Any(char.IsLetterOrDigit);

    /// <summary>
    /// Derive the stable storage id from a free-text label ("Work key" → "work-key").
    /// Lower-cased, ASCII [a-z0-9] kept, everything else collapsed to a single '-'
    /// (trimmed). Because the id is a deterministic slug of the label, labels that
    /// differ only by case/spacing/punctuation collide on one id — the duplicate check
    /// turns the user's "work key" vs "work-key" ambiguity into a single profile.
    /// Returns "" when the label has no ASCII alphanumerics (caller must reject).
    /// </summary>
    public static string DeriveId(string label)
    {
        var sb = new System.Text.StringBuilder(label.Length);
        var pendingSep = false;
        foreach (var c in label.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (pendingSep && sb.Length > 0) sb.Append('-');
                pendingSep = false;
                sb.Append(c);
            }
            else
            {
                pendingSep = sb.Length > 0;
            }
        }
        var id = sb.ToString();
        return id.Length > 32 ? id[..32].TrimEnd('-') : id;
    }

    /// <summary>A plain hostname (github.com, gitlab.example.com) — no scheme, no path.</summary>
    public static bool IsValidHost(string host) =>
        !string.IsNullOrWhiteSpace(host) &&
        host.IndexOfAny([' ', '/', '@']) < 0 &&
        Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var u) &&
        u.Host.Equals(host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Validate an SSH key path against the rule GitAuthApplier enforces and
    /// normalize it to the form the profile stores: <c>~/.ssh/&lt;name&gt;</c> for keys
    /// under the home ssh dir (terminal wizard) or <c>&lt;openmono&gt;/git-profiles/
    /// &lt;rest&gt;</c> for keys the extension copied into the shared data dir (the
    /// sandbox's only window to them — ~/.ssh is NOT mounted). The file must exist on
    /// the host/container FS where the server runs.
    /// </summary>
    public static (string? Normalized, string? Error) NormalizeSshKey(string input)
    {
        var (normalized, error) = NormalizeSshKey(input, GitProfilesDir());
        return (normalized, error);
    }

    /// <summary>The git-profiles key dir: the data dir (honoring OPENMONO_DATA_DIR) + "git-profiles".</summary>
    public static string GitProfilesDir()
    {
        var dataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            var home = HomeOverrideForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            dataDir = Path.Combine(home, ".openmono");
        }
        return Path.Combine(dataDir, "git-profiles");
    }

    public static (string? Normalized, string? Error) NormalizeSshKey(string input, string gitProfilesDir)
    {
        var sshDir = Path.TrimEndingDirectorySeparator(Path.Combine(
            HomeOverrideForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"));
        var profilesDir = Path.TrimEndingDirectorySeparator(gitProfilesDir);

        // Already normalized (extension sends this after copying the key into the
        // shared data dir): validate against this process's own data dir.
        if (input.StartsWith("openmono://git-profiles/", StringComparison.Ordinal))
        {
            var relIn = input["openmono://git-profiles/".Length..].Replace('\\', Path.DirectorySeparatorChar);
            var fullIn = Path.GetFullPath(Path.Combine(profilesDir, relIn));
            if (!fullIn.StartsWith(profilesDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return (null, "invalid git-profiles key path");
            if (!File.Exists(fullIn))
                return (null, $"the copied key is missing: {input} — re-pick the key file");
            var relNorm = fullIn[(profilesDir.Length + 1)..].Replace(Path.DirectorySeparatorChar, '/');
            return ($"openmono://git-profiles/{relNorm}", null);
        }

        var home = Path.GetFullPath(
            HomeOverrideForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var expanded = input;
        if (expanded.StartsWith("~/", StringComparison.Ordinal))
            expanded = Path.Combine(home, expanded[2..]);
        else if (!Path.IsPathRooted(expanded))
            expanded = Path.Combine(home, ".ssh", expanded);
        expanded = Path.GetFullPath(expanded);

        var underSsh = expanded.StartsWith(sshDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var underProfiles = expanded.StartsWith(profilesDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!underSsh && !underProfiles)
            return (null, "the key must live under ~/.ssh or the OpenMono git-profiles directory");
        if (!File.Exists(expanded))
            return (null, $"no such file: {input} — create the key first (or check the path)");

        if (underProfiles)
        {
            // Data-dir-relative marker: resolves on the host (~/.openmono) and inside
            // the container (OPENMONO_DATA_DIR) independently of who stored it.
            var rel = expanded[(profilesDir.Length + 1)..].Replace('\\', '/');
            return ($"openmono://git-profiles/{rel}", null);
        }
        var relSsh = expanded[(sshDir.Length + 1)..].Replace('\\', '/');
        return ($"~/.ssh/{relSsh}", null);
    }

    /// <summary>
    /// Existing private-key candidates under <c>~/.ssh</c>, as <c>~/.ssh/&lt;name&gt;</c>
    /// paths — same filter the TUI wizard and the ACP ssh-keys endpoint use so both
    /// surfaces offer one list. Skips dotfiles, <c>.pub</c> halves, and the well-known
    /// non-key files that live in the same directory.
    /// </summary>
    private static readonly string[] NonKeyFiles =
    [
        "known_hosts", "config", "authorized_keys", "environment",
    ];

    public static List<string> ListSshKeys()
    {
        var sshDir = Path.Combine(
            HomeOverrideForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (!Directory.Exists(sshDir))
            return [];
        try
        {
            return Directory.EnumerateFiles(sshDir)
                .Select(Path.GetFileName)
                .Where(n => n is not null && !n.StartsWith('.')
                            && !n.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)
                            && !n.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                            && !NonKeyFiles.Contains(n, StringComparer.OrdinalIgnoreCase))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Select(n => $"~/.ssh/{n}")
                .ToList()!;
        }
        catch
        {
            return [];
        }
    }
}
