using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Commands;

/// <summary>
/// <c>openmono config context</c> and the validation behind
/// <c>openmono config set context.checkpoint_pct|context.compact_pct</c>: show where the
/// context thresholds come from and what they trigger, and write them to settings.json as
/// fractions of the window after checking them.
///
/// <para>Precedence matches <see cref="ConfigLoader"/>: environment variable, then the
/// project's <c>.openmono/settings.json</c>, then the user's <c>settings.json</c>, then the
/// built-in default (checkpoint 85%, no compaction cap).</para>
/// </summary>
public static class ContextThresholdsConfig
{
    public const string CheckpointKey = "context.checkpoint_pct";
    public const string CompactKey = "context.compact_pct";
    public const string CheckpointEnv = "OPENMONO_CHECKPOINT_PCT";
    public const string CompactEnv = "OPENMONO_COMPACT_PCT";

    /// <summary>Percent range accepted by the CLI (the loader itself accepts any share in (0, 1)).</summary>
    public const int CheckpointMinPct = 50, CheckpointMaxPct = 95;
    public const int CompactMinPct = 50, CompactMaxPct = 99;

    public static bool IsKey(string key)
        => key.Equals(CheckpointKey, StringComparison.OrdinalIgnoreCase)
           || key.Equals(CompactKey, StringComparison.OrdinalIgnoreCase);

    private static bool IsCompact(string key) => key.Equals(CompactKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Accepts <c>85</c>, <c>85%</c>, <c>85.5</c> or the fraction <c>0.85</c> (a bare number
    /// below 1 is a fraction) and returns the fraction to store.
    /// </summary>
    public static bool TryParse(string key, string raw, out double fraction, out string error)
    {
        fraction = 0;
        var compact = IsCompact(key);
        var (min, max) = compact ? (CompactMinPct, CompactMaxPct) : (CheckpointMinPct, CheckpointMaxPct);
        var text = raw.Trim();
        var percentSign = text.EndsWith('%');
        if (percentSign) text = text[..^1].TrimEnd();
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
        {
            error = $"error: {key} must be a percentage of the context window, for example 90 (got '{raw}')";
            return false;
        }
        var pct = !percentSign && n > 0 && n < 1 ? n * 100 : n;
        if (pct < min || pct > max)
        {
            error = $"error: {key} must be between {min}% and {max}% of the context window (got {Format(pct)}%)";
            return false;
        }
        fraction = Math.Round(pct / 100, 4);
        error = "";
        return true;
    }

    private static string Format(double pct) => pct.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Pct(double fraction) => Format(fraction * 100) + "%";

    /// <summary>True when the word clears the key (compact: none; checkpoint: default).</summary>
    public static bool IsClearWord(string raw)
        => raw.Trim().ToLowerInvariant() is "" or "none" or "off" or "unset" or "null" or "default";

    /// <summary>The setting key for a short name (<c>checkpoint</c>, <c>compact</c>) or the full key.</summary>
    public static string? KeyFor(string name) => name.ToLowerInvariant() switch
    {
        "checkpoint" or "checkpoint_pct" or CheckpointKey => CheckpointKey,
        "compact" or "compaction" or "compact_pct" or CompactKey => CompactKey,
        _ => null,
    };

    /// <summary>
    /// Warning for a settings file after a change: the checkpoint has to end up below the
    /// compaction cap, otherwise the agent pulls it down. Null when consistent.
    /// </summary>
    public static string? ConsistencyWarning(JsonNode root)
    {
        var cp = ReadFraction(root, CheckpointKey);
        var cap = ReadFraction(root, CompactKey);
        if (cap is null) return null;
        var effective = cp ?? ContextConfig.DefaultCheckpointPct;
        if (effective < cap.Value) return null;
        return $"warning: checkpoint ({Pct(effective)}{(cp is null ? ", the default" : "")}) is not below the compaction cap " +
               $"({Pct(cap.Value)}). The agent moves the checkpoint down to stay just below compaction, " +
               "so the checkpoint value you see here will not be used as written.";
    }

    /// <summary>Settings-file notes about environment variables that would override the file.</summary>
    public static string EnvOverrideNote(string key, Func<string, string?> env)
    {
        var name = IsCompact(key) ? CompactEnv : CheckpointEnv;
        return string.IsNullOrEmpty(env(name))
            ? ""
            : $"\nnote: {name} is set in this environment and overrides the settings file wherever it is set (the VS Code extension sets it when its context setting is filled in).";
    }

    private static double? ReadFraction(JsonNode? root, string dottedKey)
    {
        var node = root;
        foreach (var part in dottedKey.Split('.'))
        {
            if (node is not JsonObject o || !o.TryGetPropertyValue(part, out node) || node is null) return null;
        }
        return node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    }

    /// <summary>Handler for <c>openmono config context [set|unset] ...</c>.</summary>
    internal static (string Output, int Code) Run(string[] args, string dataDir, string cwd, Func<string, string?> env,
        Func<string, string[], (string Output, int Code)> set, Func<string, (string Output, int Code)> unset)
    {
        if (args.Length > 0 && args[0].Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            var key = args.Length == 3 ? KeyFor(args[1]) : null;
            return key is null
                ? (Usage, 2)
                : set(key, [args[2]]);
        }
        if (args.Length > 0 && args[0].Equals("unset", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length != 2) return (Usage, 2);
            if (args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var a = unset(CheckpointKey);
                var b = unset(CompactKey);
                return ($"{a.Output}\n{b.Output}", Math.Max(a.Code, b.Code));
            }
            var key = KeyFor(args[1]);
            return key is null ? (Usage, 2) : unset(key);
        }

        int? window = null;
        var rest = new List<string>(args);
        var wi = rest.FindIndex(a => a.Equals("--window", StringComparison.OrdinalIgnoreCase));
        if (wi >= 0)
        {
            if (wi + 1 >= rest.Count || !TryParseWindow(rest[wi + 1], out var w))
                return ("error: --window takes a number of tokens, for example 65536 or 64k", 2);
            window = w;
            rest.RemoveRange(wi, 2);
        }
        if (rest.Count > 0) return (Usage, 2);
        return (Show(dataDir, cwd, env, window), 0);
    }

    internal const string Usage = """
        usage:
          openmono config context [--window <tokens|64k>]   show the effective thresholds, where each comes from, and what they trigger
          openmono config context set checkpoint <pct>      checkpoint at this share of the window (50-95), e.g. 85, 85% or 0.85
          openmono config context set compact <pct>         optional cap on when compaction fires (50-99)
          openmono config context unset checkpoint|compact|all   remove the setting (back to the default)
          openmono config set context.checkpoint_pct <pct>  same as 'set checkpoint'
        """;

    private static bool TryParseWindow(string s, out int tokens)
    {
        tokens = 0;
        var t = s.Trim().ToLowerInvariant().Replace(",", "").Replace("_", "");
        var mult = 1;
        if (t.EndsWith('k')) { mult = 1024; t = t[..^1]; }
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0 || n * mult > int.MaxValue) return false;
        tokens = (int)(n * mult);
        return tokens >= 2048;
    }

    private sealed record Resolved(double? Value, bool Valid, string Source);

    private static Resolved Resolve(string key, string envName, string userPath, string projectPath, Func<string, string?> env)
    {
        var fromEnv = env(envName);
        if (!string.IsNullOrEmpty(fromEnv))
        {
            if (double.TryParse(fromEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) && e is > 0 and < 1)
                return new(e, true, $"environment ({envName})");
            // The loader ignores an unusable value and keeps what the files gave.
        }
        foreach (var (path, label) in new[] { (projectPath, $"project settings ({projectPath})"), (userPath, $"settings file ({userPath})") })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(path));
                var d = ReadFraction(root, key);
                if (d is not null) return new(d, d is > 0 and < 1, label);
            }
            catch (Exception) { /* unreadable file: the agent skips it too */ }
        }
        return new(null, true, "default");
    }

    /// <summary>The <c>config context</c> report.</summary>
    internal static string Show(string dataDir, string cwd, Func<string, string?> env, int? windowOverride)
    {
        var userPath = Path.Combine(dataDir, "settings.json");
        var projectPath = Path.Combine(cwd, ".openmono", "settings.json");
        var cp = Resolve(CheckpointKey, CheckpointEnv, userPath, projectPath, env);
        var cap = Resolve(CompactKey, CompactEnv, userPath, projectPath, env);

        var checkpointPct = cp.Valid && cp.Value is { } c ? c : ContextConfig.DefaultCheckpointPct;
        double? compactCap = cap.Valid && cap.Value is { } k ? k : null;

        var sb = new StringBuilder();
        sb.AppendLine("Context thresholds");
        sb.AppendLine($"  checkpoint_pct  {Pct(checkpointPct),-8} {Describe(cp)}");
        sb.AppendLine($"  compact_pct     {(compactCap is { } cc ? Pct(cc) : "(none)"),-8} {Describe(cap)}");
        sb.AppendLine($"  user settings file: {userPath}");
        sb.AppendLine("  order: environment, project settings, user settings file, default");

        string windowNote;
        int? window = windowOverride;
        if (window is not null) windowNote = "from --window";
        else
        {
            window = DefaultBackendOverlay.Read(dataDir)?.ContextSize;
            windowNote = "the default backend's context_size, a cap: the server's real window may be smaller";
        }

        var maxOut = new AppConfig().Llm.MaxOutputTokens;
        sb.AppendLine();
        if (window is { } w and > 0)
        {
            sb.AppendLine($"Triggers for a {w:N0}-token window ({windowNote}):");
            sb.AppendLine(TriggerLine(w, maxOut, checkpointPct, compactCap));
        }
        else
        {
            sb.AppendLine("No window size is configured; triggers for common windows (use --window <tokens> for yours):");
            foreach (var w2 in new[] { 32768, 65536, 131072, 262144 })
                sb.AppendLine(TriggerLine(w2, maxOut, checkpointPct, compactCap));
        }

        var warning = ConsistencyWarning(new JsonObject
        {
            ["context"] = new JsonObject
            {
                ["checkpoint_pct"] = cp.Valid && cp.Value is not null ? cp.Value : null,
                ["compact_pct"] = compactCap,
            },
        });
        if (warning is not null) sb.AppendLine().AppendLine(warning);
        if (!cp.Valid) sb.AppendLine().AppendLine($"warning: checkpoint_pct from {cp.Source} is not between 0 and 1, so the default applies.");
        if (!cap.Valid) sb.AppendLine().AppendLine($"warning: compact_pct from {cap.Source} is not between 0 and 1, so it is ignored.");
        sb.AppendLine();
        sb.Append("Change with: openmono config context set checkpoint <pct>   (a running agent applies it after a restart)");
        return sb.ToString();
    }

    private static string Describe(Resolved r) => r.Source == "default" ? "default" : r.Source + (r.Valid ? "" : " (invalid)");

    private static string TriggerLine(int window, int maxOut, double checkpointPct, double? compactCap)
    {
        var cpAt = ContextBudget.CheckpointAt(window, maxOut, 0, checkpointPct, compactCap);
        var coAt = ContextBudget.CompactAt(window, maxOut, 0, compactCap);
        return $"  {window,9:N0}: checkpoint at {cpAt:N0} tokens ({100.0 * cpAt / window:0.#}%), compaction at {coAt:N0} tokens ({100.0 * coAt / window:0.#}%)";
    }
}
