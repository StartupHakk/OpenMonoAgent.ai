using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Session;

/// <summary>Where one threshold value comes from.</summary>
/// <param name="Fraction">The value as a share of the window, or null when nothing sets it.</param>
/// <param name="Valid">False when a settings file or the environment holds a value outside (0, 1); it is ignored.</param>
/// <param name="Kind"><c>live</c>, <c>env</c>, <c>project</c>, <c>user</c> or <c>default</c>.</param>
/// <param name="Detail">Human-readable origin, e.g. <c>environment (OPENMONO_CHECKPOINT_PCT)</c>.</param>
public sealed record ThresholdValue(double? Fraction, bool Valid, string Kind, string Detail);

/// <summary>The two thresholds with their origins.</summary>
public sealed record ThresholdState(ThresholdValue Checkpoint, ThresholdValue Compact)
{
    public double CheckpointPct => Checkpoint is { Valid: true, Fraction: { } f } ? f : ContextConfig.DefaultCheckpointPct;
    public double? CompactCap => Compact is { Valid: true, Fraction: { } f } ? f : null;
}

/// <summary>What a threshold change produced.</summary>
public sealed record ThresholdChange(bool Ok, string? Error, IReadOnlyList<string> Messages);

/// <summary>A threshold state turned into trigger tokens for one window.</summary>
public sealed record ThresholdReport(
    ThresholdState State, int Window, int CheckpointAtTokens, int CompactAtTokens,
    int AppliedCheckpointAtTokens, int AppliedCompactAtTokens,
    string UserSettingsFile, IReadOnlyList<string> Warnings)
{
    /// <summary>True while the running loop still uses older numbers; it picks the new ones up at its next safe point.</summary>
    public bool PendingApply => AppliedCheckpointAtTokens != CheckpointAtTokens || AppliedCompactAtTokens != CompactAtTokens;
}

/// <summary>
/// The context thresholds (<c>context.checkpoint_pct</c>, <c>context.compact_pct</c>) of a running
/// agent, re-resolved while it runs. One instance per <see cref="AppConfig"/>; the TUI's
/// <c>/settings</c>, the ACP endpoint and the CLI all go through it.
///
/// <para><b>Precedence</b> (first that has a valid value wins):
/// <b>live</b> (set through <see cref="Set"/> in this process), environment variable, project
/// <c>.openmono/settings.json</c>, user <c>preferences.json</c> (allowlisted, writable in the
/// sandbox), user <c>settings.json</c> (read-only fallback), built-in default. A live set also
/// writes preferences.json, so it survives a restart; but an environment variable or a
/// project value outranks the file again after a restart, which the change reports. A live
/// value is dropped when a settings file is edited by someone else to a different value for that
/// key, so a later hand edit is never shadowed.</para>
///
/// <para><b>Safe points.</b> <see cref="Pending"/> is always current (cheap mtime check) and is
/// what gauges show. The loop's thresholds (<c>config.Context</c>) change only in
/// <see cref="Refresh"/>, which the conversation loop calls at the start of a turn and before each
/// checkpoint/compaction check, never inside a summary call.</para>
/// </summary>
public sealed class ContextThresholdsLive
{
    private static readonly ConditionalWeakTable<AppConfig, ContextThresholdsLive> Instances = new();

    public static ContextThresholdsLive For(AppConfig config)
        => Instances.GetValue(config, c => new ContextThresholdsLive(c, Environment.GetEnvironmentVariable));

    /// <summary>Replaces the instance for a config (tests inject a fake environment).</summary>
    public static ContextThresholdsLive Attach(AppConfig config, Func<string, string?> env)
    {
        Instances.Remove(config);
        var live = new ContextThresholdsLive(config, env);
        Instances.Add(config, live);
        return live;
    }

    private readonly AppConfig _config;
    private readonly Func<string, string?> _env;
    private readonly object _gate = new();
    private readonly Dictionary<string, double> _live = new(StringComparer.OrdinalIgnoreCase);
    private bool _enrolled;
    private string? _signature;
    private ThresholdState? _pending;
    private Dictionary<string, double?>? _lastFileValues;

    public ContextThresholdsLive(AppConfig config, Func<string, string?> env)
    {
        _config = config;
        _env = env;
    }

    private string UserPath => OpenMono.Config.ConfigPaths.Settings(_config.DataDirectory);
    private string PrefsPath => UserPreferences.PathFor(_config.DataDirectory);
    private string ProjectPath => string.IsNullOrEmpty(_config.WorkingDirectory) ? "" : Path.Combine(_config.WorkingDirectory, ".openmono", "settings.json");
    private bool Enrolled => _enrolled || _config.Context.HotReload;

    // ── resolution ──────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves both thresholds from environment and files (and the given live values). Pure: no
    /// state, no writes. The CLI's <c>config context</c> uses it too.
    /// </summary>
    public static ThresholdState Resolve(string dataDir, string cwd, Func<string, string?> env,
        IReadOnlyDictionary<string, double>? live = null)
    {
        var userPath = OpenMono.Config.ConfigPaths.Settings(dataDir);
        var projectPath = string.IsNullOrEmpty(cwd) ? "" : Path.Combine(cwd, ".openmono", "settings.json");
        var prefs = UserPreferences.Peek(dataDir);
        var prefsPath = UserPreferences.PathFor(dataDir);
        return new ThresholdState(
            ResolveKey(ContextThresholdsConfig.CheckpointKey, ContextThresholdsConfig.CheckpointEnv, userPath, projectPath, env, live, prefs?.CheckpointPct, prefsPath),
            ResolveKey(ContextThresholdsConfig.CompactKey, ContextThresholdsConfig.CompactEnv, userPath, projectPath, env, live, prefs?.CompactPct, prefsPath));
    }

    private static ThresholdValue ResolveKey(string key, string envName, string userPath, string projectPath,
        Func<string, string?> env, IReadOnlyDictionary<string, double>? live, double? fromPrefs, string prefsPath)
    {
        if (live is not null && live.TryGetValue(key, out var l))
            return new(l, true, "live", "set live in this session");
        var fromEnv = env(envName);
        if (!string.IsNullOrEmpty(fromEnv)
            && double.TryParse(fromEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) && e is > 0 and < 1)
            return new(e, true, "env", $"environment ({envName})");
        // An unusable environment value is ignored, like the loader does.
        var fromProject = ReadFile(projectPath, key);
        if (fromProject is not null) return new(fromProject, fromProject is > 0 and < 1, "project", $"project settings ({projectPath})");
        // preferences.json is read through its allowlist: only valid fractions get here.
        if (fromPrefs is not null) return new(fromPrefs, true, "user", $"preferences file ({prefsPath})");
        var fromUser = ReadFile(userPath, key);
        if (fromUser is not null) return new(fromUser, fromUser is > 0 and < 1, "user", $"settings file ({userPath}, read-only fallback)");
        return new(null, true, "default", "default");
    }

    private static double? ReadFile(string path, string key)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path));
            foreach (var part in key.Split('.'))
                if (node is not JsonObject o || !o.TryGetPropertyValue(part, out node) || node is null) return null;
            return node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        }
        catch (Exception) { return null; /* unreadable file: the loader skips it as well */ }
    }

    private string Signature()
    {
        var sb = new StringBuilder();
        foreach (var p in new[] { ProjectPath, PrefsPath, UserPath })
        {
            try
            {
                var fi = new FileInfo(p);
                sb.Append(p).Append('|').Append(fi.Exists ? fi.LastWriteTimeUtc.Ticks + ":" + fi.Length : "-").Append(';');
            }
            catch (Exception) { sb.Append(p).Append("|?;"); }
        }
        sb.Append(_env(ContextThresholdsConfig.CheckpointEnv)).Append('|').Append(_env(ContextThresholdsConfig.CompactEnv));
        return sb.ToString();
    }

    private Dictionary<string, double?> FileValues()
    {
        var prefs = UserPreferences.Peek(_config.DataDirectory);
        return new(StringComparer.OrdinalIgnoreCase)
        {
            [ContextThresholdsConfig.CheckpointKey] = ReadFile(ProjectPath, ContextThresholdsConfig.CheckpointKey) ?? prefs?.CheckpointPct ?? ReadFile(UserPath, ContextThresholdsConfig.CheckpointKey),
            [ContextThresholdsConfig.CompactKey] = ReadFile(ProjectPath, ContextThresholdsConfig.CompactKey) ?? prefs?.CompactPct ?? ReadFile(UserPath, ContextThresholdsConfig.CompactKey),
        };
    }

    /// <summary>Re-resolves from files and environment. <paramref name="ownWrite"/>: the files changed by us, not by someone else.</summary>
    private void Recompute(bool ownWrite)
    {
        var files = FileValues();
        if (!ownWrite && _lastFileValues is not null)
        {
            // Somebody edited a settings file: their value is newer than our live override of that key.
            foreach (var key in _live.Keys.ToList())
                if (!Nullable.Equals(files[key], _lastFileValues[key]))
                {
                    _live.Remove(key);
                    Log.Info($"[OMA_CONTEXT] {key} was edited in a settings file; the live value is dropped");
                }
        }
        _lastFileValues = files;
        _signature = Signature();
        _pending = Resolve(_config.DataDirectory, _config.WorkingDirectory, _env, _live);
    }

    private void EnsureFresh()
    {
        if (_pending is null || _signature != Signature()) Recompute(ownWrite: false);
    }

    // ── reading ─────────────────────────────────────────────────────────────

    /// <summary>The thresholds as of now (files, environment and live values), not yet used by the loop.</summary>
    public ThresholdState Pending
    {
        get
        {
            lock (_gate)
            {
                if (!Enrolled) return FromConfig();
                EnsureFresh();
                return _pending!;
            }
        }
    }

    private ThresholdState FromConfig() => new(FromConfigValue(_config.Context.CheckpointPct), FromConfigValue(_config.Context.CompactPct));

    private static ThresholdValue FromConfigValue(double? f)
        => f is null ? new(null, true, "default", "default") : new(f, f is > 0 and < 1, "config", "startup configuration");

    /// <summary>
    /// Safe-point hook: makes the loop use the current thresholds. Cheap when nothing changed (two
    /// stat calls). Returns true when the loop's numbers changed.
    /// </summary>
    public bool Refresh()
    {
        lock (_gate)
        {
            if (!Enrolled) return false;
            EnsureFresh();
            var cp = _pending!.Checkpoint is { Valid: true, Fraction: { } a } ? a : (double?)null;
            var co = _pending.Compact is { Valid: true, Fraction: { } b } ? b : (double?)null;
            if (Nullable.Equals(_config.Context.CheckpointPct, cp) && Nullable.Equals(_config.Context.CompactPct, co))
                return false;
            _config.Context.CheckpointPct = cp;
            _config.Context.CompactPct = co;
            Log.Info($"[OMA_CONTEXT] thresholds reloaded: checkpoint {Describe(_pending.Checkpoint)}, compaction cap {Describe(_pending.Compact)}");
            return true;
        }
    }

    private static string Describe(ThresholdValue v)
        => v.Fraction is { } f ? $"{f * 100:0.##}% ({v.Kind})" : "none";

    /// <summary>The thresholds as trigger tokens for a window, with warnings.</summary>
    public ThresholdReport Report(int window, int toolDefTokens = 0)
    {
        ThresholdState state;
        lock (_gate)
        {
            state = Enrolled ? PendingLocked() : FromConfig();
        }
        var maxOut = _config.Llm.MaxOutputTokens;
        var (cp, co) = (ContextBudget.CheckpointAt(window, maxOut, toolDefTokens, state.CheckpointPct, state.CompactCap),
                        ContextBudget.CompactAt(window, maxOut, toolDefTokens, state.CompactCap));
        var (acp, aco) = (ContextBudget.CheckpointAt(window, maxOut, toolDefTokens, _config.Context.CheckpointPctValue, _config.Context.CompactPctCap),
                          ContextBudget.CompactAt(window, maxOut, toolDefTokens, _config.Context.CompactPctCap));
        return new ThresholdReport(state, window, cp, co, acp, aco, PrefsPath, Warnings(state));
    }

    private ThresholdState PendingLocked() { EnsureFresh(); return _pending!; }

    /// <summary>Notes the user should see next to the numbers.</summary>
    public IReadOnlyList<string> Warnings(ThresholdState state)
    {
        var list = new List<string>();
        if (state.CompactCap is { } cap && state.CheckpointPct >= cap)
            list.Add($"checkpoint ({state.CheckpointPct * 100:0.##}%{(state.Checkpoint.Fraction is null ? ", the default" : "")}) is at or above the compaction cap ({cap * 100:0.##}%). " +
                     "The agent moves the checkpoint down to stay just below compaction, so the checkpoint value will not be used as written.");
        if (state.Checkpoint is { Valid: false }) list.Add($"checkpoint_pct from {state.Checkpoint.Detail} is not between 0 and 1, so the default applies.");
        if (state.Compact is { Valid: false }) list.Add($"compact_pct from {state.Compact.Detail} is not between 0 and 1, so it is ignored.");

        // What a restart would use, when it differs from what applies now.
        ThresholdState persisted;
        lock (_gate) { persisted = Resolve(_config.DataDirectory, _config.WorkingDirectory, _env); }
        foreach (var (name, now, then) in new[]
                 { ("checkpoint", state.Checkpoint, persisted.Checkpoint), ("compaction cap", state.Compact, persisted.Compact) })
        {
            if (now.Kind == "live" && !Nullable.Equals(now.Fraction, then.Fraction))
                list.Add($"after an agent restart the {name} would be {(then.Fraction is { } f ? $"{f * 100:0.##}%" : "unset")} from {then.Detail}, not {now.Fraction * 100:0.##}%. " +
                         "Clear that source to make the live value permanent.");
        }
        return list;
    }

    // ── writing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Sets (or, for a clear word such as <c>none</c> / <c>default</c>, removes) one threshold:
    /// validates it like the CLI (checkpoint 50-95%, cap 50-99%), writes preferences.json and
    /// records a live value that outranks the environment. The loop picks it up at its next safe point.
    /// </summary>
    public ThresholdChange Set(string name, string raw)
    {
        var key = ContextThresholdsConfig.KeyFor(name);
        if (key is null) return new(false, $"unknown setting '{name}': use checkpoint or compact", []);
        if (ContextThresholdsConfig.IsClearWord(raw)) return Unset(name);
        if (!ContextThresholdsConfig.TryParse(key, raw, out var fraction, out var error))
            return new(false, error, []);
        lock (_gate)
        {
            try { WriteUserFile(key, fraction); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                return new(false, $"could not write {PrefsPath}: {ex.Message}", []);
            }
            _enrolled = true;
            _live[key] = fraction;
            Recompute(ownWrite: true);
            Log.Info($"[OMA_CONTEXT] {key} set live to {fraction * 100:0.##}%");
            return new(true, null, [$"{key} = {fraction * 100:0.##}%"]);
        }
    }

    /// <summary>Removes the key from preferences.json (and, on the host, the settings.json fallback) and drops the live value.</summary>
    public ThresholdChange Unset(string name)
    {
        var key = ContextThresholdsConfig.KeyFor(name);
        if (key is null) return new(false, $"unknown setting '{name}': use checkpoint or compact", []);
        lock (_gate)
        {
            try { WriteUserFile(key, null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                return new(false, $"could not write {PrefsPath}: {ex.Message}", []);
            }
            _enrolled = true;
            _live.Remove(key);
            Recompute(ownWrite: true);
            Log.Info($"[OMA_CONTEXT] {key} reset");
            var v = key == ContextThresholdsConfig.CompactKey ? _pending!.Compact : _pending!.Checkpoint;
            return new(true, null, [$"{key} reset; now {(v.Fraction is { } f ? $"{f * 100:0.##}%" : "unset")} from {v.Detail}"]);
        }
    }

    /// <summary>Writes (or removes, for null) one dotted key in the user settings file, keeping everything else.</summary>
    public static void WriteUserFile(string path, string key, double? fraction)
    {
        JsonNode root = new JsonObject();
        if (File.Exists(path))
        {
            var text = File.ReadAllText(path);
            if (!string.IsNullOrWhiteSpace(text))
                root = JsonNode.Parse(text) ?? throw new InvalidOperationException("settings file is empty JSON");
        }
        if (root is not JsonObject obj) throw new InvalidOperationException("settings file is not a JSON object");
        var parts = key.Split('.');
        JsonObject cursor = obj;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (cursor[parts[i]] is JsonObject child) { cursor = child; continue; }
            if (fraction is null) return; // nothing to remove
            var created = new JsonObject();
            cursor[parts[i]] = created;
            cursor = created;
        }
        if (fraction is null)
        {
            if (!cursor.Remove(parts[^1])) return;
        }
        else cursor[parts[^1]] = fraction.Value;
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        ConfigStore.WriteAtomicPrivate(path, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// A change goes to preferences.json (writable on the host and in the sandbox). A reset also
    /// removes the key from the settings.json fallback on the host; inside an agent container
    /// settings.json is read-only, so a value there keeps applying until it is removed on the host.
    /// </summary>
    private void WriteUserFile(string key, double? fraction)
    {
        var dataDir = _config.DataDirectory;
        UserPreferences.MigrateFromSettings(dataDir);
        if (fraction is { } f)
        {
            UserPreferences.SetValue(dataDir, key, JsonValue.Create(f));
            return;
        }
        UserPreferences.Unset(dataDir, key);
        if (!ConfigStore.InAgentContainer() && ReadFile(UserPath, key) is not null)
            WriteUserFile(UserPath, key, null);
    }

    // ── text for the TUI ────────────────────────────────────────────────────

    /// <summary>Plain-text view for the TUI and chat commands.</summary>
    public static string Format(ThresholdReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Context thresholds");
        sb.AppendLine($"  checkpoint  {Pct(r.State.CheckpointPct),-7} {r.State.Checkpoint.Detail}");
        sb.AppendLine($"  compaction  {(r.State.CompactCap is { } c ? Pct(c) : "(none)"),-7} {(r.State.CompactCap is null ? "no cap: compaction fires at the window minus reply headroom" : r.State.Compact.Detail)}");
        sb.AppendLine($"For a {r.Window:N0}-token window: checkpoint at {r.CheckpointAtTokens:N0} tokens ({100.0 * r.CheckpointAtTokens / r.Window:0.#}%), compaction at {r.CompactAtTokens:N0} tokens ({100.0 * r.CompactAtTokens / r.Window:0.#}%)");
        if (r.PendingApply) sb.AppendLine("The running agent switches to these at its next step; nothing is interrupted.");
        foreach (var w in r.Warnings) sb.AppendLine("warning: " + w);
        sb.AppendLine($"Saved to {r.UserSettingsFile}.");
        sb.AppendLine("Change: /settings context checkpoint <50-95>   /settings context compact <50-99|none>   /settings context reset");
        return sb.ToString().TrimEnd();
    }

    private static string Pct(double f) => (f * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";
}
