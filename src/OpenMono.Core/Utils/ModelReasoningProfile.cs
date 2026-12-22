using OpenMono.Config;

namespace OpenMono.Utils;

public enum ReasoningKind
{
    None,
    BinaryToggle,
    EffortLevels,
}

public sealed record ServerReasoningInfo
{
    /// <summary>Bump when the shape of what we parse from /props changes; cached
    /// entries with an older (or missing) version are re-probed.</summary>
    public const int CurrentProbeVersion = 3;

    public int ProbeVersion { get; init; } = CurrentProbeVersion;
    public string? ReasoningFormat { get; init; }
    public bool ReasoningInContent { get; init; }
    public bool HasThinkingTemplate { get; init; }
    public string[]? EffortLevels { get; init; }
    public string? EffortDefaultLevel { get; init; }

    /// <summary>Where <see cref="EffortLevels"/> came from: "server_caps"
    /// (chat_template_caps), "template" (chat-template regex), or null.</summary>
    public string? EffortSource { get; init; }

    /// <summary>Levels the template raises on (chat_template_caps), when reported.</summary>
    public string[]? EffortRejected { get; init; }

    /// <summary>chat_template_caps.supports_reasoning_effort, when reported.</summary>
    public bool? SupportsReasoningEffort { get; init; }

    /// <summary>
    /// The server's advertised context window (<c>n_ctx</c> from <c>/props</c>)
    /// for this (endpoint, model), when reported. Drives the context-usage gauge
    /// denominator so it follows the active model instead of staying pinned to
    /// whatever was loaded at startup. Null when the server doesn't report it.
    /// </summary>
    public int? ContextWindow { get; init; }

    /// <summary><c>modalities.vision</c> from /props: true when the server loaded a
    /// vision projector (--mmproj). Null when the server doesn't report it (unknown).</summary>
    public bool? Vision { get; init; }

    public static bool TemplateShowsThinking(string? chatTemplate)
    {
        if (string.IsNullOrEmpty(chatTemplate))
            return false;
        return chatTemplate.Contains("enable_thinking", StringComparison.Ordinal)
            || chatTemplate.Contains("<think>", StringComparison.Ordinal);
    }

    private static readonly System.Text.RegularExpressions.Regex EffortTuplePattern = new(
        @"reasoning_effort\s+not\s+in\s*\(([^)]*)\)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

    private static readonly System.Text.RegularExpressions.Regex EffortDefaultPattern = new(
        @"reasoning_effort\s*\|\s*default\s*\(\s*['""]([^'""]+)['""]\s*\)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex QuotedTokenPattern = new(
        @"['""]([^'""]+)['""]",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static (string[] Levels, string? DefaultLevel) ParseEffortLevels(string? chatTemplate)
    {
        if (string.IsNullOrEmpty(chatTemplate))
            return ([], null);

        var levels = new List<string>();
        var tuple = EffortTuplePattern.Match(chatTemplate);
        if (tuple.Success)
        {
            foreach (System.Text.RegularExpressions.Match m in QuotedTokenPattern.Matches(tuple.Groups[1].Value))
            {
                var token = m.Groups[1].Value.Trim();
                if (token.Length > 0 && !levels.Contains(token, StringComparer.OrdinalIgnoreCase))
                    levels.Add(token);
            }
        }

        string? def = null;
        var dm = EffortDefaultPattern.Match(chatTemplate);
        if (dm.Success)
        {
            var candidate = dm.Groups[1].Value.Trim();
            if (candidate.Length > 0)
                def = candidate;
        }

        return (levels.ToArray(), def);
    }

    /// <summary>
    /// Parse everything we care about out of a <c>/props</c> reply. Effort
    /// levels come from <c>chat_template_caps</c> when the server reports them;
    /// otherwise the chat-template regex is the fallback.
    /// </summary>
    public static ServerReasoningInfo FromProps(System.Text.Json.JsonElement root)
    {
        string? reasoningFormat = null;
        var reasoningInContent = false;
        string? chatTemplate = null;
        if (root.TryGetProperty("default_generation_settings", out var rdgs)
            && rdgs.TryGetProperty("params", out var rparams)
            && rparams.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (rparams.TryGetProperty("reasoning_format", out var rf)
                && rf.ValueKind == System.Text.Json.JsonValueKind.String)
                reasoningFormat = rf.GetString();
            if (rparams.TryGetProperty("reasoning_in_content", out var ric)
                && ric.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                reasoningInContent = ric.GetBoolean();
        }
        if (root.TryGetProperty("chat_template", out var ctEl)
            && ctEl.ValueKind == System.Text.Json.JsonValueKind.String)
            chatTemplate = ctEl.GetString();

        var (templateLevels, templateDefault) = ParseEffortLevels(chatTemplate);

        string[]? effortLevels = null;
        string? effortSource = null;
        string[]? effortRejected = null;
        bool? supportsEffort = null;
        if (root.TryGetProperty("chat_template_caps", out var caps)
            && caps.ValueKind == System.Text.Json.JsonValueKind.Object
            && caps.TryGetProperty("reasoning_effort_levels", out var lvlEl)
            && lvlEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var seen = new List<string>();
            foreach (var item in lvlEl.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var s = item.GetString();
                if (string.IsNullOrWhiteSpace(s)) continue;
                if (!seen.Contains(s, StringComparer.OrdinalIgnoreCase))
                    seen.Add(s);
            }
            if (seen.Count > 0)
            {
                effortLevels = seen.ToArray();
                effortSource = "server_caps";
            }
            if (caps.TryGetProperty("reasoning_effort_rejected", out var rejEl)
                && rejEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var rejected = new List<string>();
                foreach (var item in rejEl.EnumerateArray())
                {
                    if (item.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        rejected.Add(s);
                }
                if (rejected.Count > 0)
                    effortRejected = rejected.ToArray();
            }
            if (caps.TryGetProperty("supports_reasoning_effort", out var supEl)
                && supEl.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                supportsEffort = supEl.GetBoolean();
        }

        if (effortLevels is null)
        {
            effortLevels = templateLevels;
            if (templateLevels.Length > 0)
                effortSource = "template";
        }

        // Same rule as the context-size detector (one place decides what n_ctx means).
        int? contextWindow = ContextProbeRules.TryReadPropsContext(root, out var propsCtx, out _)
            ? propsCtx
            : null;

        return new ServerReasoningInfo
        {
            ProbeVersion = CurrentProbeVersion,
            ReasoningFormat = reasoningFormat,
            ReasoningInContent = reasoningInContent,
            HasThinkingTemplate = TemplateShowsThinking(chatTemplate),
            EffortLevels = effortLevels,
            EffortDefaultLevel = templateDefault,
            EffortSource = effortSource,
            EffortRejected = effortRejected,
            SupportsReasoningEffort = supportsEffort,
            ContextWindow = contextWindow,
            Vision = OpenMono.Config.AppConfig.ParsePropsVision(root),
        };
    }
}

public sealed record ModelReasoningProfile
{
    public ReasoningKind Kind { get; init; }
    public bool DefaultEnabled { get; init; }
    public string DefaultLevel { get; init; } = "off";
    public string[] Levels { get; init; } = [];
    public double? ThinkingTemperature { get; init; }
    public double? ThinkingTopP { get; init; }
    public bool PreserveThinking { get; init; }

    /// <summary>True when this profile was built from a non-null
    /// <see cref="ServerReasoningInfo"/> — i.e. the levels reflect what the
    /// server actually advertises, not name heuristics.</summary>
    public bool Probed { get; init; }

    private static readonly ModelReasoningProfile _none = new() { Kind = ReasoningKind.None };

    // Named profiles supply SAMPLER settings and a preferred default level
    // only — they never decide which levels exist (that comes from the probe).
    private static readonly ModelReasoningProfile _qwen3 = new()
    {
        Kind = ReasoningKind.BinaryToggle,
        DefaultEnabled = false,
        DefaultLevel = "off",
        ThinkingTemperature = 0.6,
        ThinkingTopP = 0.95,
    };

    // Qwen4 agent and coding loops (18 Dec 2026 gauntlet). Sampler values are
    // applied by EffectiveSampling, including while thinking is on, so these
    // stay null and do not override temperature 0 / top_p 1. The preferred
    // effort is high; a probed server that does not offer "high" maps to the
    // nearest advertised level.
    private static readonly ModelReasoningProfile _qwen4 = new()
    {
        Kind = ReasoningKind.EffortLevels,
        DefaultEnabled = true,
        DefaultLevel = "high",
    };

    // Muse Glimmer 1.5 sends reasoning_effort. Brick default is medium; 24 GB
    // and Volta defaults are high. The named profile prefers high and the
    // install writes the tier default into settings.
    private static readonly ModelReasoningProfile _glimmer = new()
    {
        Kind = ReasoningKind.EffortLevels,
        DefaultEnabled = true,
        DefaultLevel = "high",
        ThinkingTemperature = 1.0,
        ThinkingTopP = 0.95,
    };

    private static readonly ModelReasoningProfile _qwen38 = new()
    {
        Kind = ReasoningKind.EffortLevels,
        DefaultEnabled = true,
        DefaultLevel = "low",
        ThinkingTemperature = 1.0,
        ThinkingTopP = 0.95,
        PreserveThinking = true,
    };

    // Inkling 2 Mini (Strata SQ packs). The template family rejects "high"
    // (the bench saw that on the same family of templates); the profile keeps
    // low as its preferred default. Which levels exist still comes from the
    // server probe.
    private static readonly ModelReasoningProfile _inkling = new()
    {
        Kind = ReasoningKind.EffortLevels,
        DefaultEnabled = true,
        DefaultLevel = "low",
    };

    public static ModelReasoningProfile Resolve(string? modelName)
        => Resolve(modelName, serverInfo: null);

    public static ModelReasoningProfile Resolve(string? modelName, ServerReasoningInfo? serverInfo)
    {
        if (serverInfo is null)
            return _none;

        if (serverInfo.EffortLevels is { Length: > 0 } advertised
            && advertised.Any(l => !IsOff(l)))
            return FromAdvertisedLevels(modelName, serverInfo);

        if (serverInfo.HasThinkingTemplate
            || serverInfo.ReasoningInContent
            || (serverInfo.ReasoningFormat is string format && !format.Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            return BuildBinaryToggle(modelName);
        }

        return new ModelReasoningProfile { Kind = ReasoningKind.None, Probed = true };
    }

    private static bool IsOff(string level)
        => level.Equals("off", StringComparison.OrdinalIgnoreCase)
        || level.Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rank of an effort level for ordering/nearest matching:
    /// none=0, minimal=1, low=2, medium=3, high=4, xhigh=5, max=6, unknown=-1.</summary>
    public static int EffortRank(string level) => level.ToLowerInvariant() switch
    {
        "none" => 0,
        "minimal" => 1,
        "low" => 2,
        "medium" => 3,
        "high" => 4,
        "xhigh" => 5,
        "max" => 6,
        _ => -1,
    };

    private static ModelReasoningProfile FromAdvertisedLevels(string? modelName, ServerReasoningInfo serverInfo)
    {
        var advertised = serverInfo.EffortLevels!;
        // "server_caps" is authoritative (only real levels); template-derived
        // lists are regex guesses and still get the legacy Inkling filter.
        var fromServerCaps = serverInfo.EffortSource == "server_caps";
        var effort = advertised
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(l => !IsOff(l))
            // Legacy Inkling filter — only for Inkling models with a
            // template-derived level list (the template family rejects "high").
            .Where(l => fromServerCaps || !IsInkling(modelName) || !l.Equals("high", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (effort.Length == 0)
            return BuildBinaryToggle(modelName);
        if (!fromServerCaps)
            Array.Sort(effort, (a, b) => EffortRank(a).CompareTo(EffortRank(b)));
        var known = MapByName(modelName);
        var offSupported = advertised.Any(IsOff) || fromServerCaps || serverInfo.HasThinkingTemplate;
        var levels = offSupported ? ["off", .. effort] : effort;
        var defaultLevel = known?.DefaultLevel is string kd && effort.Contains(kd, StringComparer.OrdinalIgnoreCase)
            ? kd
            : (serverInfo.EffortDefaultLevel is string d && effort.Contains(d, StringComparer.OrdinalIgnoreCase)
                ? d
                : (effort.Contains("low", StringComparer.OrdinalIgnoreCase) ? "low" : effort[0]));
        return new ModelReasoningProfile
        {
            Kind = ReasoningKind.EffortLevels,
            DefaultEnabled = true,
            DefaultLevel = defaultLevel,
            Levels = levels,
            ThinkingTemperature = known?.ThinkingTemperature,
            ThinkingTopP = known?.ThinkingTopP,
            PreserveThinking = known?.PreserveThinking ?? false,
            Probed = true,
        };
    }

    private static ModelReasoningProfile BuildBinaryToggle(string? modelName)
    {
        var known = MapByName(modelName);
        return new ModelReasoningProfile
        {
            Kind = ReasoningKind.BinaryToggle,
            DefaultEnabled = false,
            DefaultLevel = "off",
            Levels = ["off", "on"],
            ThinkingTemperature = known?.ThinkingTemperature,
            ThinkingTopP = known?.ThinkingTopP,
            PreserveThinking = known?.PreserveThinking ?? false,
            Probed = true,
        };
    }

    private static ModelReasoningProfile? MapByName(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return null;

        var lower = modelName.ToLowerInvariant();

        if (lower.Contains("inkling"))
            return _inkling;
        if (IsQwen4(modelName))
            return _qwen4;
        if (lower.Contains("glimmer") || lower.Contains("muse-glimmer"))
            return _glimmer;
        if (lower.Contains("qwen-3.8") || lower.Contains("qwen3.8") || lower.StartsWith("qwen38-"))
            return _qwen38;
        if (lower.StartsWith("qwen"))
            return _qwen3;

        return null;
    }

    /// <summary>
    /// True for any Qwen4-family model name, including quant filenames
    /// (<c>Qwen4-35B-A3B-UD-Q4_K_XL.gguf</c>, <c>IQ4_XS</c>) and either spelling
    /// <c>qwen4</c> / <c>qwen-4</c>. The backend (llama.cpp, Strata, or another
    /// OpenAI-compatible server) is not part of the match.
    /// </summary>
    public static bool IsQwen4(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return false;
        var lower = modelName.ToLowerInvariant();
        return lower.Contains("qwen4") || lower.Contains("qwen-4");
    }

    /// <summary>Per-turn output budget for a Qwen4 agent or coding loop.</summary>
    public const int Qwen4MaxOutputTokens = 8192;

    /// <summary>Main agent turn cap for a Qwen4 model. Sub-agent caps are separate.</summary>
    public const int Qwen4MaxTurns = 30;

    /// <summary>Safety cap used when a loop does not name its own turn limit.</summary>
    public const int DefaultAgentMaxTurns = 1000;

    public const double Qwen4Temperature = 0;
    public const double Qwen4TopP = 1;
    public const string Qwen4ReasoningEffort = "high";

    /// <summary>
    /// Repo-fix rule appended to the system prompt for Qwen4. The official
    /// grader fails a task that edits an existing test file.
    /// </summary>
    public const string Qwen4RepoTestFileRule =
        "Do not modify existing test files unless asked. Put new tests in new files or leave them out.";

    /// <summary>
    /// Backends known to reject the <c>reasoning_effort</c> field outright.
    /// Qwen4 was on this list for Strata v0.2.26. The 18 Dec 2026 gauntlet
    /// sends the field (default <c>high</c>) on current Strata and on llama.cpp,
    /// so the name is no longer a known rejector. A server that still rejects
    /// the field is covered by <see cref="OmitReasoningEffort"/>: the client
    /// retries that request once without it.
    /// </summary>
    public static bool OmitsReasoningEffort(string? modelName)
    {
        _ = modelName;
        return false;
    }

    /// <summary>
    /// Whether this request must leave <c>reasoning_effort</c> off the wire.
    /// Known rejectors (<see cref="OmitsReasoningEffort"/>) never receive it.
    /// <paramref name="rejectedByServer"/> is the fallback for every other
    /// backend: the caller sets it for the retry after a rejection, and when
    /// this process has already seen that rejection.
    /// </summary>
    public static bool OmitReasoningEffort(string? modelName, bool rejectedByServer)
        => rejectedByServer || OmitsReasoningEffort(modelName);

    public static bool IsGlimmer(string? modelName) =>
        !string.IsNullOrWhiteSpace(modelName)
        && modelName.Contains("glimmer", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Effort sent when thinking is explicitly off (<c>/think off</c>, stall
    /// recovery, summaries). Most backends understand "none". Muse Glimmer
    /// 1.5's chat template accepts only low, medium, high and xhigh (strengths
    /// 8, 32, 256, 512) and defaults to xhigh (512) when no effort is given.
    /// llama.cpp answers a top-level "none" by dropping the effort for a
    /// template that does not list it, so Glimmer would fall back to xhigh and
    /// reason more, not less. Glimmer has no off level, so its floor, "low",
    /// is sent instead.
    /// </summary>
    public static string OffEffort(string? modelName) => IsGlimmer(modelName) ? "low" : "none";

    /// <summary>
    /// Effort that must never reach a backend as an "off" value it cannot
    /// honour. For Glimmer, "none"/"off" become its floor ("low").
    /// Every other value is returned unchanged, so it is safe to apply to
    /// verified efforts too.
    /// </summary>
    public static string MapOffEffort(string? modelName, string effort)
        => IsGlimmer(modelName) && IsOff(effort.Trim()) ? "low" : effort;

    public static bool IsInkling(string? modelName) =>
        !string.IsNullOrWhiteSpace(modelName)
        && modelName.Contains("inkling", StringComparison.OrdinalIgnoreCase);

    public static bool IsActiveEffort(string? effort) =>
        !string.IsNullOrWhiteSpace(effort)
        && !effort.Equals("off", StringComparison.OrdinalIgnoreCase)
        && !effort.Equals("none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Effort sent as the top-level <c>reasoning_effort</c> field.
    /// Inkling templates reject "high", so that value becomes "low".
    /// Other models keep the existing Strata clamp: "xhigh" becomes "high".
    /// </summary>
    public static string NormalizeTopLevelEffort(string? modelName, string effort)
    {
        if (IsInkling(modelName))
        {
            if (effort.Equals("high", StringComparison.OrdinalIgnoreCase))
                return "low";
            return effort;
        }
        if (effort.Equals("xhigh", StringComparison.OrdinalIgnoreCase))
            return "high";
        return MapOffEffort(modelName, effort);
    }

    /// <summary>
    /// Effort sent inside <c>chat_template_kwargs</c>. Qwen keeps "xhigh" here
    /// (llama.cpp understands it). Inkling still must not be sent "high".
    /// </summary>
    public static string NormalizeTemplateEffort(string? modelName, string effort)
    {
        if (IsInkling(modelName) && effort.Equals("high", StringComparison.OrdinalIgnoreCase))
            return "low";
        return MapOffEffort(modelName, effort);
    }

    /// <summary>
    /// Map an arbitrary level string onto one the profile actually offers.
    /// Exact (case-insensitive) match wins; off-like values map to "off" when
    /// offered; otherwise the non-off level with the smallest effort-rank
    /// distance (ties pick the lower one) is used.
    /// </summary>
    public static string NearestLevel(string? level, string[] levels, string defaultLevel)
    {
        if (!string.IsNullOrWhiteSpace(level))
        {
            var exact = levels.FirstOrDefault(l => l.Equals(level, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;
            var lower = level.Trim().ToLowerInvariant();
            if (lower is "off" or "none" or "false" or "0")
                return levels.Contains("off", StringComparer.OrdinalIgnoreCase) ? "off" : defaultLevel;
            if (lower is "on" or "true")
                return levels.Contains("on", StringComparer.OrdinalIgnoreCase) ? "on" : defaultLevel;
            var rank = EffortRank(lower);
            if (rank >= 0)
            {
                string? bestLevel = null;
                var bestDist = int.MaxValue;
                foreach (var l in levels)
                {
                    if (IsOff(l)) continue;
                    var lr = EffortRank(l);
                    if (lr < 0) continue;
                    var dist = Math.Abs(lr - rank);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestLevel = l;
                    }
                }
                return bestLevel ?? defaultLevel;
            }
        }
        return defaultLevel;
    }

    public sealed record RequestEffort(string? Effort, bool Verified);

    /// <summary>
    /// Which effort to put on the request. The session's live thinking state
    /// wins: when thinking is off no effort is sent, and when thinking is on
    /// the session level is used. <paramref name="configured"/>
    /// (llm.reasoning_effort) is only the default that seeds a new session
    /// (<see cref="SessionThinking"/>) and the fallback when the session has
    /// no level of its own. When the profile was probed and advertises effort
    /// levels, the chosen value is mapped onto the real levels and the result
    /// is Verified. Otherwise the configured value (or the session level that
    /// replaces it) passes through unverified, and with nothing configured no
    /// effort is sent.
    /// </summary>
    public static RequestEffort SelectRequestEffort(ModelReasoningProfile profile, string? configured, string? level, bool thinking)
    {
        var probed = profile.Kind == ReasoningKind.EffortLevels && profile.Probed;
        // /think off: the user turned thinking off for this session, so the
        // configured default must not turn it back on.
        if (!thinking)
            return new RequestEffort(null, probed);

        if (probed)
        {
            var candidate = IsActiveEffort(level) ? level : configured;
            if (string.IsNullOrWhiteSpace(candidate) || IsOff(candidate.Trim()))
                return new RequestEffort(null, true);
            var mapped = NearestLevel(candidate, profile.Levels, profile.DefaultLevel);
            if (mapped.Equals("off", StringComparison.OrdinalIgnoreCase))
                return new RequestEffort(null, true);
            return new RequestEffort(mapped, true);
        }
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var chosen = configured.Trim();
            // A named effort level picked in the session replaces the default.
            // Binary "on" is not an effort value, so it keeps the configured one.
            if (IsActiveEffort(level) && EffortRank(level!.Trim()) > 0)
                chosen = level.Trim();
            if (!IsOff(chosen))
                return new RequestEffort(chosen, false);
        }
        return new RequestEffort(null, false);
    }

    public static (bool Enabled, string Level) SessionThinking(ModelReasoningProfile profile, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var level = configured.Trim();
            if (profile.Kind == ReasoningKind.EffortLevels && profile.Probed)
                level = NearestLevel(level, profile.Levels, profile.DefaultLevel);
            var enabled = IsActiveEffort(level);
            return (enabled, enabled ? level : "off");
        }
        var on = profile.DefaultEnabled && profile.DefaultLevel != "off";
        return (on, profile.DefaultLevel);
    }

    /// <summary>
    /// Effort used to seed a new session. An explicit <c>llm.reasoning_effort</c>
    /// wins. Otherwise a Qwen4 model starts at <see cref="Qwen4ReasoningEffort"/>.
    /// </summary>
    public static string? SeedReasoningEffort(LlmConfig llm, string? model)
        => !string.IsNullOrWhiteSpace(llm.ReasoningEffort) ? llm.ReasoningEffort
         : IsQwen4(model) ? Qwen4ReasoningEffort
         : null;

    public readonly record struct SamplingDefaults(double Temperature, double TopP, int MaxOutputTokens);

    /// <summary>
    /// Temperature, top_p, and max tokens for one agent or coding request.
    /// A sampling override wins, then an explicit user value, then the thinking
    /// sampler of a non-Qwen4 profile, then the Qwen4 profile, then the class default.
    /// </summary>
    public static SamplingDefaults EffectiveSampling(
        LlmConfig llm,
        string? model,
        ModelReasoningProfile profile,
        bool thinking,
        SamplingConfig? samplingOverride)
    {
        var qwen4 = IsQwen4(model);

        double temperature;
        if (samplingOverride?.Temperature is { } overriddenTemperature)
            temperature = overriddenTemperature;
        else if (llm.TemperatureExplicit)
            temperature = llm.Temperature;
        else if (thinking && profile.ThinkingTemperature is { } thinkingTemperature)
            temperature = thinkingTemperature;
        else if (qwen4)
            temperature = Qwen4Temperature;
        else
            temperature = llm.Temperature;

        double topP;
        if (samplingOverride?.TopP is { } overriddenTopP)
            topP = overriddenTopP;
        else if (llm.TopPExplicit)
            topP = llm.TopP;
        else if (thinking && profile.ThinkingTopP is { } thinkingTopP)
            topP = thinkingTopP;
        else if (qwen4)
            topP = Qwen4TopP;
        else
            topP = llm.TopP;

        var maxTokens = llm.MaxOutputTokensExplicit
            ? llm.MaxOutputTokens
            : qwen4 ? Qwen4MaxOutputTokens : llm.MaxOutputTokens;

        return new SamplingDefaults(temperature, topP, maxTokens);
    }

    /// <summary>
    /// Turn cap for a conversation loop. <paramref name="callerCap"/> is the
    /// value the caller passed (the main loop uses <see cref="DefaultAgentMaxTurns"/>;
    /// a sub-agent passes its own cap and keeps it). An explicit <c>llm.max_turns</c>
    /// replaces the main-loop cap for every model. Qwen4's main loop is
    /// <see cref="Qwen4MaxTurns"/> when the user has not set one.
    /// </summary>
    public static int EffectiveMaxTurns(LlmConfig llm, string? model, int callerCap)
    {
        if (llm.MaxTurns is > 0 && callerCap == DefaultAgentMaxTurns)
            return llm.MaxTurns.Value;
        if (callerCap == DefaultAgentMaxTurns && IsQwen4(model))
            return Qwen4MaxTurns;
        return callerCap;
    }

    /// <summary>
    /// Qwen4 system-prompt addition, or null when the model is not Qwen4 or
    /// <c>llm.repo_test_file_rule</c> is false.
    /// </summary>
    public static string? RepoTestFileRule(LlmConfig llm, string? model)
    {
        if (!IsQwen4(model) || llm.RepoTestFileRule == false)
            return null;
        return "# Tests\n" + Qwen4RepoTestFileRule;
    }
}
