using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenMono.Config;

/// <summary>
/// The user preferences file (<c>~/.openmono/preferences.json</c>): the small set of
/// user-level values the agent may change on its own, even inside a container where
/// settings.json is read-only. Today that is git auth profiles (the <c>/git add</c>
/// wizard and the extension's Git panel) and the context checkpoint/compaction
/// thresholds.
///
/// The file is read through an explicit allowlist (<see cref="AllowedKeys"/>). A key
/// outside it is ignored with a loud warning and never merged, so a value that can
/// run code, change a network target or widen permissions (hooks, MCP servers,
/// permission rules, the model endpoint or key, gateways, ...) can only come from
/// settings.json, which the user changes on the host. There are no include or import
/// features, values are type- and size-checked, and a symlink that leaves the data
/// directory is refused.
///
/// Precedence for an allowlisted key: preferences.json overrides settings.json, which
/// stays as a read-only fallback (see docs/CONFIG.md for the full order).
///
/// Writes are atomic (temp file + rename in the data directory) under an advisory
/// lock file, and fsynced. The file is never bind-mounted on its own: it lives inside
/// the data directory mount, so the rename works and the host sees each change.
/// </summary>
public static class UserPreferences
{
    public const string FileName = "preferences.json";
    public const string LockFileName = ".preferences.json.lock";
    public const int MaxFileBytes = 64 * 1024;
    public const int MaxProfiles = 32;
    public const int MaxNameLength = 32;
    public const int MaxStringLength = 1024;

    /// <summary>The allowlist, as dotted keys (shown in warnings and docs).</summary>
    public static readonly IReadOnlyList<string> AllowedKeys =
    [
        "git.default",
        "git.profiles.<name>.{label,type,ssh_key,token,token_env,host,user,email}",
        "context.checkpoint_pct",
        "context.compact_pct",
    ];

    internal static readonly string[] ProfileFields =
        ["label", "type", "ssh_key", "token", "token_env", "host", "user", "email"];

    internal static readonly string[] ContextFields = ["checkpoint_pct", "compact_pct"];

    private static readonly Regex TokenEnvPattern = new("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex HostPattern = new(
        @"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*(?::[0-9]{1,5})?$",
        RegexOptions.CultureInvariant);

    public const string SecurityHint =
        "Only git profiles and context thresholds belong in preferences.json. Security settings " +
        "(hooks, MCP servers, permissions, model endpoints and keys, gateways) live in settings.json " +
        "and are changed on the host with `openmono config set <key> <value>`.";

    public static string PathFor(string dataDir) => Path.Combine(dataDir, FileName);

    /// <summary>A validated preferences file.</summary>
    public sealed record Prefs(
        string? GitDefault,
        IReadOnlyDictionary<string, GitProfile> Profiles,
        double? CheckpointPct,
        double? CompactPct,
        JsonObject Clean);

    /// <summary>File identity used to notice a change (mtime + size).</summary>
    public sealed record Stamp(bool Exists, long MtimeTicks, long Length);

    // ── key helpers ──────────────────────────────────────────────────────────────

    /// <summary>A profile name preferences.json accepts: letters, digits, '-' or '_', 1–32 chars.</summary>
    public static bool IsValidProfileName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= MaxNameLength &&
        name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// True when a dotted config key (as used by <c>openmono config get/set</c>) belongs in
    /// preferences.json: git.default, git.profiles[.&lt;name&gt;[.&lt;field&gt;]],
    /// context.checkpoint_pct, context.compact_pct.
    /// </summary>
    public static bool IsAllowedKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var parts = key.Split('.');
        return parts switch
        {
            ["git", "default"] => true,
            ["git", "profiles"] => true,
            ["git", "profiles", var n] => IsValidProfileName(n),
            ["git", "profiles", var n, var f] => IsValidProfileName(n) && ProfileFields.Contains(f),
            ["context", var f] => ContextFields.Contains(f),
            _ => false,
        };
    }

    // ── reading ──────────────────────────────────────────────────────────────────

    public static Stamp GetStamp(string dataDir)
    {
        try
        {
            var fi = new FileInfo(PathFor(dataDir));
            return fi.Exists ? new Stamp(true, fi.LastWriteTimeUtc.Ticks, fi.Length) : new Stamp(false, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Stamp(false, 0, 0);
        }
    }

    /// <summary>
    /// Read and validate preferences.json. Returns null when the file is missing or
    /// unusable (malformed, oversized, not an object, a symlink that leaves the data dir);
    /// every rejected file or key is reported through <paramref name="warn"/> and the log.
    /// </summary>
    public static Prefs? Read(string dataDir, Action<string>? warn = null)
    {
        var (root, problem) = ReadRaw(dataDir);
        if (problem is not null)
        {
            Warn(warn, problem);
            return null;
        }
        return root is null ? null : Sanitize(root, warn);
    }

    /// <summary>Warning sink that also skips the log: for resolvers that re-read the file often.</summary>
    public static readonly Action<string> Silent = _ => { };

    /// <summary><see cref="Read"/> without warnings or log lines (the loader reports problems once).</summary>
    public static Prefs? Peek(string dataDir) => Read(dataDir, Silent);

    /// <summary>
    /// Raw JSON root of the file after the file-level checks. (null, null) = missing;
    /// (null, problem) = refused.
    /// </summary>
    internal static (JsonObject? Root, string? Problem) ReadRaw(string dataDir)
    {
        var path = PathFor(dataDir);
        FileInfo fi;
        try
        {
            fi = new FileInfo(path);
            if (fi.LinkTarget is null && !fi.Exists)
                return (null, Directory.Exists(path) ? $"WARNING: {path} is a directory, not a file; ignoring it." : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"WARNING: could not read {path}: {ex.Message}; ignoring it.");
        }

        if (fi.LinkTarget is not null && !SymlinkStaysInside(fi, dataDir))
            return (null, $"WARNING: {path} is a symlink that points outside {dataDir} (or nowhere); ignoring it.");

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length > MaxFileBytes)
                return (null, $"WARNING: {path} is larger than {MaxFileBytes / 1024} KB; ignoring it.");
            var buf = new byte[MaxFileBytes + 1];
            var total = 0;
            int n;
            while (total < buf.Length && (n = fs.Read(buf, total, buf.Length - total)) > 0) total += n;
            if (total > MaxFileBytes)
                return (null, $"WARNING: {path} is larger than {MaxFileBytes / 1024} KB; ignoring it.");
            var text = Encoding.UTF8.GetString(buf, 0, total);
            if (string.IsNullOrWhiteSpace(text)) return (new JsonObject(), null);
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                    MaxDepth = 16,
                });
            }
            catch (JsonException ex)
            {
                return (null, $"WARNING: {path} is not valid JSON ({ex.Message}); ignoring it.");
            }
            return node is JsonObject o
                ? (o, null)
                : (null, $"WARNING: {path} must hold a JSON object; ignoring it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"WARNING: could not read {path}: {ex.Message}; ignoring it.");
        }
    }

    private static bool SymlinkStaysInside(FileInfo link, string dataDir)
    {
        try
        {
            var target = link.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || !target.Exists) return false;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
            var full = Path.GetFullPath(target.FullName);
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Keep only allowlisted, well-typed values. Everything else is reported and dropped.
    /// </summary>
    public static Prefs Sanitize(JsonObject root, Action<string>? warn = null)
    {
        var clean = new JsonObject();
        string? gitDefault = null;
        var profiles = new Dictionary<string, GitProfile>(StringComparer.Ordinal);
        double? checkpoint = null, compact = null;

        foreach (var (key, value) in root)
        {
            switch (key)
            {
                case "version":
                    break;
                case "git" when value is JsonObject git:
                {
                    var cleanGit = new JsonObject();
                    foreach (var (gk, gv) in git)
                    {
                        if (gk == "default")
                        {
                            if (gv?.GetValueKind() == JsonValueKind.String && IsValidProfileName(gv.GetValue<string>()))
                            {
                                gitDefault = gv.GetValue<string>();
                                cleanGit["default"] = gitDefault;
                            }
                            else Reject(warn, "git.default", "must be a profile name (letters, digits, '-' or '_', at most 32)");
                        }
                        else if (gk == "profiles" && gv is JsonObject ps)
                        {
                            var cleanProfiles = new JsonObject();
                            foreach (var (name, pv) in ps)
                            {
                                if (profiles.Count >= MaxProfiles)
                                {
                                    Reject(warn, $"git.profiles.{name}", $"at most {MaxProfiles} profiles");
                                    continue;
                                }
                                if (!IsValidProfileName(name))
                                {
                                    Reject(warn, $"git.profiles.{Shorten(name)}", "profile names use letters, digits, '-' or '_' (at most 32)");
                                    continue;
                                }
                                if (SanitizeProfile(name, pv, warn) is { } p)
                                {
                                    profiles[name] = p.Profile;
                                    cleanProfiles[name] = p.Node;
                                }
                            }
                            cleanGit["profiles"] = cleanProfiles;
                        }
                        else Reject(warn, $"git.{Shorten(gk)}", "not an allowed preference");
                    }
                    clean["git"] = cleanGit;
                    break;
                }
                case "context" when value is JsonObject ctx:
                {
                    var cleanCtx = new JsonObject();
                    foreach (var (ck, cv) in ctx)
                    {
                        if (!ContextFields.Contains(ck))
                        {
                            Reject(warn, $"context.{Shorten(ck)}", "not an allowed preference");
                            continue;
                        }
                        if (TryFraction(cv, out var f))
                        {
                            cleanCtx[ck] = f;
                            if (ck == "checkpoint_pct") checkpoint = f; else compact = f;
                        }
                        else Reject(warn, $"context.{ck}", "must be a number between 0 and 1 (exclusive)");
                    }
                    clean["context"] = cleanCtx;
                    break;
                }
                case "git" or "context":
                    Reject(warn, key, "must be a JSON object");
                    break;
                default:
                    Reject(warn, Shorten(key), "not an allowed preference");
                    break;
            }
        }

        return new Prefs(gitDefault, profiles, checkpoint, compact, clean);
    }

    private static (GitProfile Profile, JsonObject Node)? SanitizeProfile(string name, JsonNode? value, Action<string>? warn)
    {
        if (value is not JsonObject po)
        {
            Reject(warn, $"git.profiles.{name}", "must be a JSON object");
            return null;
        }
        var p = new GitProfile();
        var node = new JsonObject();
        foreach (var (field, fv) in po)
        {
            var key = $"git.profiles.{name}.{Shorten(field)}";
            if (!ProfileFields.Contains(field))
            {
                Reject(warn, key, "not an allowed profile field");
                continue;
            }
            if (fv?.GetValueKind() != JsonValueKind.String)
            {
                Reject(warn, key, "must be a string");
                continue;
            }
            var s = fv.GetValue<string>();
            if (s.Length > MaxStringLength || s.Any(char.IsControl))
            {
                Reject(warn, key, $"must be at most {MaxStringLength} characters with no control characters");
                continue;
            }
            string? error = field switch
            {
                "type" when s is not ("ssh" or "https") => "must be \"ssh\" or \"https\"",
                "token_env" when !TokenEnvPattern.IsMatch(s) => "must be an environment variable name",
                "host" when !HostPattern.IsMatch(s) => "must be a plain hostname",
                "ssh_key" when !IsSshKeyShape(s) => "must be ~/.ssh/<file>, openmono://git-profiles/<file> or an absolute path",
                _ => null,
            };
            if (error is not null)
            {
                if (field == "type")
                {
                    Reject(warn, $"git.profiles.{name}", $"type {error}; profile ignored");
                    return null;
                }
                Reject(warn, key, error);
                continue;
            }
            node[field] = s;
            switch (field)
            {
                case "label": p.Label = s; break;
                case "type": p.Type = s; break;
                case "ssh_key": p.SshKey = s; break;
                case "token": p.Token = s; break;
                case "token_env": p.TokenEnv = s; break;
                case "host": p.Host = s; break;
                case "user": p.User = s; break;
                case "email": p.Email = s; break;
            }
        }
        return (p, node);
    }

    private static bool IsSshKeyShape(string s)
    {
        // Shape only: GitAuthApplier confines the key to ~/.ssh or the data dir at use
        // and shell-quotes it.
        string rest;
        if (s.StartsWith("~/.ssh/", StringComparison.Ordinal)) rest = s["~/.ssh/".Length..];
        else if (s.StartsWith("openmono://git-profiles/", StringComparison.Ordinal)) rest = s["openmono://git-profiles/".Length..];
        else if (s.StartsWith('/')) rest = s[1..];
        else return false;
        if (rest.Length == 0 || rest.Contains('\\')) return false;
        return rest.Split('/').All(seg => seg.Length > 0 && seg != "." && seg != "..");
    }

    private static bool TryFraction(JsonNode? node, out double value)
    {
        value = 0;
        if (node?.GetValueKind() != JsonValueKind.Number) return false;
        var d = node.GetValue<double>();
        if (double.IsNaN(d) || d <= 0 || d >= 1) return false;
        value = d;
        return true;
    }

    private static string Shorten(string s) => s.Length <= 64 ? s : s[..64] + "…";

    private static void Reject(Action<string>? warn, string key, string why)
        => Warn(warn, $"WARNING: preferences.json: ignoring '{key}': {why}. {SecurityHint}");

    private static void Warn(Action<string>? warn, string message)
    {
        if (ReferenceEquals(warn, Silent)) return;
        warn?.Invoke(message);
        try { OpenMono.Utils.Log.Warn(message); } catch { /* logging must never break config loading */ }
    }

    // ── merging ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Overlay the allowlisted values from preferences.json onto <paramref name="config"/>.
    /// Called by the loader right after the user settings.json merge, so preferences
    /// override settings.json for these keys and everything later (project file,
    /// --config, env, flags) still wins.
    /// </summary>
    public static void Apply(AppConfig config, Action<string>? warn = null)
    {
        var dataDir = config.DataDirectory;
        config.PreferencesStamp = GetStamp(dataDir);
        if (Read(dataDir, warn) is not { } prefs) return;
        foreach (var (name, profile) in prefs.Profiles)
            config.Git.Profiles[name] = profile;
        if (prefs.GitDefault is not null) config.Git.Default = prefs.GitDefault;
        if (prefs.CheckpointPct is { } cp) config.Context.CheckpointPct = cp;
        if (prefs.CompactPct is { } cm) config.Context.CompactPct = cm;
    }

    /// <summary>
    /// Re-read preferences.json when its mtime or size changed since the config was
    /// loaded, and copy the git profiles and default into the live config (the context
    /// thresholds go through ContextThresholdsLive). Call at safe points (turn start, before
    /// answering a settings read). Returns true when something was reloaded.
    /// </summary>
    public static bool RefreshIfChanged(AppConfig config, Action<string>? warn = null)
    {
        var now = GetStamp(config.DataDirectory);
        // A config the loader did not build (tests, ad-hoc instances) has no baseline:
        // take one now instead of overwriting its values.
        if (config.PreferencesStamp is not { } old)
        {
            config.PreferencesStamp = now;
            return false;
        }
        if (old == now) return false;
        AppConfig fresh;
        try
        {
            fresh = config.PreferencesReload?.Invoke() ?? ConfigLoader.Load(config.WorkingDirectory, warn: warn);
        }
        catch (Exception ex)
        {
            Warn(warn, $"WARNING: could not reload preferences: {ex.Message}");
            config.PreferencesStamp = now;
            return false;
        }

        foreach (var name in config.Git.Profiles.Keys.ToList())
            if (!fresh.Git.Profiles.ContainsKey(name))
                config.Git.Profiles.TryRemove(name, out _);
        foreach (var (name, profile) in fresh.Git.Profiles)
            config.Git.Profiles[name] = profile;
        config.Git.Default = fresh.Git.Default;
        // The context thresholds are not copied here: ContextThresholdsLive owns them in a
        // running agent (live values, context.hot_reload) and reads preferences.json itself.
        config.PreferencesStamp = fresh.PreferencesStamp ?? now;
        return true;
    }

    // ── writing ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Read-modify-write preferences.json under the lock. The current file is sanitized
    /// first (a planted non-allowlisted key is dropped, not carried forward); a file that
    /// cannot be used (malformed, oversized, foreign symlink) is moved aside to
    /// <c>preferences.json.bad-&lt;timestamp&gt;</c> before the new one is written. The
    /// mutated object is sanitized again; <paramref name="mutate"/> may throw
    /// <see cref="ArgumentException"/> to reject a value.
    /// </summary>
    public static void Update(string dataDir, Action<JsonObject> mutate, Action<string>? warn = null)
    {
        Directory.CreateDirectory(dataDir);
        using var _ = AcquireLock(dataDir);
        var path = PathFor(dataDir);
        var (raw, problem) = ReadRaw(dataDir);
        if (problem is not null)
        {
            var aside = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            File.Move(path, aside);
            Warn(warn, $"{problem} Moved it to {Path.GetFileName(aside)} and started a new preferences.json.");
            raw = null;
        }
        var current = raw is null ? new JsonObject() : Sanitize(raw, warn).Clean;
        mutate(current);
        var cleaned = Sanitize(current, warn).Clean;
        PruneEmpty(cleaned);
        cleaned["version"] = 1;
        WriteAtomic(path, cleaned.ToJsonString(JsonOptions.Indented) + "\n");
    }

    private static void PruneEmpty(JsonObject root)
    {
        if (root["git"] is JsonObject git)
        {
            if (git["profiles"] is JsonObject ps && ps.Count == 0) git.Remove("profiles");
            if (git.Count == 0) root.Remove("git");
        }
        if (root["context"] is JsonObject ctx && ctx.Count == 0) root.Remove("context");
    }

    /// <summary>Set one allowlisted dotted key (see <see cref="IsAllowedKey"/>). Throws ArgumentException on a bad key or value.</summary>
    public static void SetValue(string dataDir, string key, JsonNode? value, Action<string>? warn = null)
    {
        if (!IsAllowedKey(key)) throw new ArgumentException($"'{key}' is not a preference ({string.Join(", ", AllowedKeys)})");
        var parts = key.Split('.');
        Update(dataDir, root =>
        {
            JsonObject parent = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                if (parent[parts[i]] is not JsonObject child)
                {
                    child = new JsonObject();
                    parent[parts[i]] = child;
                }
                parent = child;
            }
            parent[parts[^1]] = value?.DeepClone();
            // Validate just this key: it must survive the sanitizer unchanged.
            var probe = new JsonObject();
            var walk = probe;
            for (var i = 0; i < parts.Length - 1; i++) { var c = new JsonObject(); walk[parts[i]] = c; walk = c; }
            walk[parts[^1]] = value?.DeepClone();
            var problems = new List<string>();
            Sanitize(probe, problems.Add);
            if (problems.Count > 0)
                throw new ArgumentException($"invalid value for {key}: {problems[0].Replace("WARNING: preferences.json: ", "")}");
        }, warn);
    }

    /// <summary>Remove one allowlisted dotted key. Returns false when it was not set.</summary>
    public static bool Unset(string dataDir, string key, Action<string>? warn = null)
    {
        if (!IsAllowedKey(key)) throw new ArgumentException($"'{key}' is not a preference");
        var parts = key.Split('.');
        var removed = false;
        Update(dataDir, root =>
        {
            JsonObject? parent = root;
            for (var i = 0; i < parts.Length - 1 && parent is not null; i++)
                parent = parent[parts[i]] as JsonObject;
            removed = parent?.Remove(parts[^1]) ?? false;
        }, warn);
        return removed;
    }

    /// <summary>
    /// Create an empty preferences file (0600) when none exists, so launchers and the
    /// host bridge can rely on it. Never touches an existing file.
    /// </summary>
    public static void Seed(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            var path = PathFor(dataDir);
            if (File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null) return;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var fs = new FileStream(path, options);
            using var w = new StreamWriter(fs);
            w.Write("{\n  \"version\": 1\n}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream AcquireLock(string dataDir)
    {
        var lockPath = Path.Combine(dataDir, LockFileName);
        if (new FileInfo(lockPath).LinkTarget is not null)
            throw new IOException($"{lockPath} is a symlink; remove it on the host");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                return new FileStream(lockPath, options);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>Temp file (0600 at creation) in the same directory, fsync, rename over the target.</summary>
    internal static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.tmp-{Guid.NewGuid():N}");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmp, options))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    // ── migration ────────────────────────────────────────────────────────────────

    private static bool MovesCleanly(string name, JsonObject profile)
    {
        var copy = (JsonObject)profile.DeepClone();
        copy.Remove("passphrase");   // legacy, never carried over
        var problems = new List<string>();
        var r = Sanitize(new JsonObject { ["git"] = new JsonObject { ["profiles"] = new JsonObject { [name] = copy } } }, problems.Add);
        return problems.Count == 0 && r.Profiles.ContainsKey(name);
    }

    public sealed record MigrationResult(bool Migrated, string? BackupPath, IReadOnlyList<string> Moved);

    /// <summary>
    /// Move git profiles, git.default and the context thresholds out of settings.json into
    /// preferences.json (host side only). Values already in preferences.json win; profiles
    /// merge by name. settings.json is backed up (0600) before the keys are removed. Never
    /// writes settings.json inside an agent container (<see cref="ConfigStore.InAgentContainer"/>)
    /// and is a no-op when there is nothing to move. A profile whose name preferences.json
    /// cannot hold stays in settings.json, which still works as a fallback.
    /// </summary>
    public static MigrationResult MigrateFromSettings(string dataDir, Action<string>? warn = null)
    {
        var none = new MigrationResult(false, null, []);
        if (ConfigStore.InAgentContainer()) return none;
        var settingsPath = ConfigPaths.Settings(dataDir);
        try
        {
            var sfi = new FileInfo(settingsPath);
            if (!sfi.Exists || sfi.LinkTarget is not null || sfi.Length > 4 * 1024 * 1024) return none;
            var text = File.ReadAllText(settingsPath);
            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject settings)
                return none;

            var git = settings["git"] as JsonObject;
            var ctx = settings["context"] as JsonObject;
            var movable = new List<string>();
            var profilesToMove = new List<(string Name, JsonNode Node)>();
            if (git?["profiles"] is JsonObject sp)
                foreach (var (name, node) in sp)
                    if (IsValidProfileName(name) && node is JsonObject po && MovesCleanly(name, po))
                        profilesToMove.Add((name, node));
                    else
                        Warn(warn, $"WARNING: git profile '{Shorten(name)}' in settings.json cannot move to preferences.json (invalid name or fields); it stays in settings.json.");
            var moveDefault = git?["default"] is JsonValue dv && dv.GetValueKind() == JsonValueKind.String && IsValidProfileName(dv.GetValue<string>());
            var ctxToMove = ContextFields.Where(f => ctx?[f] is { } v && TryFraction(v, out _)).ToList();
            if (profilesToMove.Count == 0 && !moveDefault && ctxToMove.Count == 0) return none;

            // 1) Merge into preferences.json (existing preference values win).
            Update(dataDir, prefs =>
            {
                var pg = prefs["git"] as JsonObject ?? new JsonObject();
                var pp = pg["profiles"] as JsonObject ?? new JsonObject();
                foreach (var (name, node) in profilesToMove)
                {
                    movable.Add($"git.profiles.{name}");
                    if (pp[name] is null)
                    {
                        var copy = (JsonObject)node.DeepClone();
                        copy.Remove("passphrase");
                        pp[name] = copy;
                    }
                }
                if (pp.Count > 0) pg["profiles"] = pp;
                if (moveDefault)
                {
                    movable.Add("git.default");
                    if (pg["default"] is null) pg["default"] = git!["default"]!.GetValue<string>();
                }
                if (pg.Count > 0) prefs["git"] = pg;
                if (ctxToMove.Count > 0)
                {
                    var pc = prefs["context"] as JsonObject ?? new JsonObject();
                    foreach (var f in ctxToMove)
                    {
                        movable.Add($"context.{f}");
                        if (pc[f] is null) pc[f] = ctx![f]!.DeepClone();
                    }
                    prefs["context"] = pc;
                }
            }, warn);

            // 2) Back up settings.json, then remove the moved keys from it.
            var backup = settingsPath + ".bak-preferences-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            WriteAtomic(backup, text);
            if (git is not null)
            {
                if (git["profiles"] is JsonObject sp2)
                {
                    foreach (var (name, _) in profilesToMove) sp2.Remove(name);
                    if (sp2.Count == 0) git.Remove("profiles");
                }
                if (moveDefault) git.Remove("default");
                if (git.Count == 0) settings.Remove("git");
            }
            if (ctx is not null)
            {
                foreach (var f in ctxToMove) ctx.Remove(f);
                if (ctx.Count == 0) settings.Remove("context");
            }
            ConfigStore.WriteAtomicPrivate(settingsPath, settings.ToJsonString(JsonOptions.Indented));
            Warn(warn, $"Moved {string.Join(", ", movable)} from settings.json to preferences.json (backup: {Path.GetFileName(backup)}).");
            return new MigrationResult(true, backup, movable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Warn(warn, $"WARNING: could not move preferences out of settings.json: {ex.Message}");
            return none;
        }
    }
}
