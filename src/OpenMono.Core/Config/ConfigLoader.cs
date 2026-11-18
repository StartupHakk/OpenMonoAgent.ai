using System.Globalization;
using System.Text.Json;

namespace OpenMono.Config;

public static class ConfigLoader
{
    public static AppConfig Load(
        string? workingDirectory = null,
        string? configPath = null,
        Action<string>? warn = null)
    {
        var config = new AppConfig();
        var defaultContextSize = config.Llm.ContextSize;
        var cwd = Path.GetFullPath(workingDirectory ?? Directory.GetCurrentDirectory());
        config.WorkingDirectory = cwd;

        config.ModelPresets["qwen"] = new ModelPresetSettings
        {
            Temperature = 0.7,
            TopP = 0.8,
            TopK = 20,
            PresencePenalty = 1.5,
            MinP = 0.0,
            RepetitionPenalty = 1.0,
        };

        config.ModelPresets["qwen38"] = new ModelPresetSettings
        {
            Temperature = 0.7,
            TopP = 0.8,
            TopK = 20,
            PresencePenalty = 1.5,
            MinP = 0.0,
            RepetitionPenalty = 1.0,
        };

        var userConfigPath = Path.Combine(config.DataDirectory, "settings.json");
        // OPENMONO_DATA_DIR must be applied BEFORE the merge below, otherwise a
        // relocated (or test-isolated) data directory is ignored for the user
        // settings file and the machine-global ~/.openmono/settings.json is
        // merged unconditionally. ApplyEnvironmentOverrides re-applies it later
        // for consumers that read config.DataDirectory post-load.
        var dataDirOverride = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrEmpty(dataDirOverride))
            config.DataDirectory = dataDirOverride;
        userConfigPath = Path.Combine(config.DataDirectory, "settings.json");
        MergeFromFile(config, userConfigPath, warn, trustGitSection: true);

        var projectConfigPath = Path.Combine(cwd, ".openmono", "settings.json");
        // The project-level file lives inside a cloned (possibly untrusted) repo: it
        // may NOT define git auth profiles — a repo could otherwise plant a profile
        // pointing at an attacker-controlled key path and have an agent authenticate
        // with it. Profiles come only from user settings.json (or the ACP git API).
        MergeFromFile(config, projectConfigPath, warn, trustGitSection: false);

        if (configPath is not null)
            MergeFromFile(config, configPath, warn, trustGitSection: true);

        ApplyEnvironmentOverrides(config);
        config.ResolveVision();

        if (!config.Llm.ContextSizeExplicit &&
            config.Llm.ContextSize != defaultContextSize)
        {
            config.Llm.ContextSizeExplicit = true;
        }
        if (config.Inference.CtxSize > 0 && !config.Llm.ContextSizeExplicit &&
            config.Llm.ContextSize == defaultContextSize)
        {
            config.Llm.ContextSize = config.Inference.CtxSize;
        }

        ApplyActiveModelPreset(config);

        // Endpoints are base URLs: every HTTP call site appends "/v1/..." itself
        // (OpenAI/Anthropic clients, the model catalog, health/props checks). A
        // trailing "/v1" — as written by the Strata install and
        // ProviderRegistry — would otherwise double to "/v1/v1/...". Strip it
        // here, the one point all config flows through.
        config.Llm.Endpoint = NormalizeEndpoint(config.Llm.Endpoint);
        foreach (var provider in config.Providers.Values)
            provider.Endpoint = NormalizeEndpoint(provider.Endpoint);

        EnsureWritableDataDirectory(config, warn);

        return config;
    }

    /// <summary>
    /// Reduce an inference endpoint to its base root by dropping a single
    /// trailing "/v1" path segment, so callers can safely append "/v1/...".
    /// A no-op for the legacy root endpoints (e.g. http://localhost:7474).
    /// </summary>
    private static string NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return endpoint ?? "";
        var trimmed = endpoint.TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^3].TrimEnd('/');
        return trimmed;
    }

    private static readonly string[] DataSubdirectories = ["sessions", "memory", "artifacts"];

    private static void EnsureWritableDataDirectory(AppConfig config, Action<string>? warn)
    {
        if (TryInitDataDirectory(config.DataDirectory))
            return;

        var fallback = Path.Combine(Path.GetTempPath(), "openmono");
        var fallbackIsConfigured = string.Equals(
            Path.GetFullPath(fallback), Path.GetFullPath(config.DataDirectory), StringComparison.Ordinal);

        // Warnings go to stderr and the warn callback. stderr is always captured
        // (docker logs, extension Output channel); the callback surfaces in the
        // TUI. This runs before Log initialization.
        if (fallbackIsConfigured || !TryInitDataDirectory(fallback))
        {
            var msg =
                "Data directory '" + config.DataDirectory + "' is not writable and no fallback could be created. " +
                "Sessions, memory, and artifacts will NOT be saved this run.";
            Console.Error.WriteLine("[openmono][WARN] " + msg);
            warn?.Invoke(msg);
            return;
        }

        var fbMsg =
            "Data directory '" + config.DataDirectory + "' is not writable — falling back to '" + fallback + "'. " +
            "Sessions, memory, and artifacts will NOT persist across runs " +
            "(in Docker, check the ~/.openmono bind-mount ownership).";
        Console.Error.WriteLine("[openmono][WARN] " + fbMsg);
        warn?.Invoke(fbMsg);
        config.DataDirectory = fallback;
    }

    private static bool TryInitDataDirectory(string dataDirectory)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            ProbeWritable(dataDirectory);

            foreach (var sub in DataSubdirectories)
            {
                var path = Path.Combine(dataDirectory, sub);
                Directory.CreateDirectory(path);
                ProbeWritable(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void ProbeWritable(string directory)
    {
        var probe = Path.Combine(directory, $".writable-{Guid.NewGuid():N}");
        File.WriteAllText(probe, string.Empty);
        File.Delete(probe);
    }

    private static void MergeFromFile(AppConfig config, string path, Action<string>? warn, bool trustGitSection)
    {
        if (!File.Exists(path)) return;

        try
        {
            var json = File.ReadAllText(path);
            var overrides = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions.Default);
            if (overrides is null) return;

            config.Llm.MergeFrom(overrides.Llm);
            config.MergeFrom(overrides);
            config.Agents.MergeFrom(overrides.Agents);
            config.Web.MergeFrom(overrides.Web);
            config.Inference.MergeFrom(overrides.Inference);
            if (trustGitSection)
                config.Git.MergeFrom(overrides.Git);
            config.IdenticalOutput.MergeFrom(overrides.IdenticalOutput);

            foreach (var (tool, rules) in overrides.Permissions.Tools)
            {
                if (!config.Permissions.Tools.TryGetValue(tool, out var existing))
                {
                    config.Permissions.Tools[tool] = rules;
                }
                else
                {
                    existing.Allow.AddRange(rules.Allow);
                    existing.Deny.AddRange(rules.Deny);
                    existing.Ask.AddRange(rules.Ask);
                }
            }

            config.Hooks.PreToolUse.AddRange(overrides.Hooks.PreToolUse);
            config.Hooks.PostToolUse.AddRange(overrides.Hooks.PostToolUse);
            config.Hooks.SessionStart.AddRange(overrides.Hooks.SessionStart);

            foreach (var (name, settings) in overrides.Providers)
                config.Providers[name] = settings;

            foreach (var (name, settings) in overrides.McpServers)
                config.McpServers[name] = settings;

            foreach (var (name, preset) in overrides.ModelPresets)
                config.ModelPresets[name] = preset;

            if (overrides.AutoDetectCodeGraph)
                config.AutoDetectCodeGraph = true;
        }
        catch (JsonException ex)
        {
            warn?.Invoke($"Malformed config file {path}: {ex.Message} — skipping");
        }
        catch (IOException ex)
        {
            warn?.Invoke($"Cannot read config file {path}: {ex.Message}");
        }
    }

    private static void ApplyActiveModelPreset(AppConfig config)
    {
        var active = config.ModelPresets.FirstOrDefault(p => p.Value.Active);
        if (active.Value is null) return;
        config.Llm.MergeFrom(active.Value);
    }

    internal static void ApplyEnvironmentOverrides(AppConfig config)
    {
        var identWarn = Environment.GetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_WARN_AFTER");
        if (identWarn is not null && int.TryParse(identWarn, out var identWarnVal) && identWarnVal >= 0)
            config.IdenticalOutput.WarnAfter = identWarnVal;

        var identBlock = Environment.GetEnvironmentVariable("OPENMONO_IDENTICAL_OUTPUT_BLOCK_AFTER");
        if (identBlock is not null && int.TryParse(identBlock, out var identBlockVal) && identBlockVal >= 0)
            config.IdenticalOutput.BlockAfter = identBlockVal;

        var endpoint = Environment.GetEnvironmentVariable("OPENMONO_ENDPOINT");
        if (!string.IsNullOrEmpty(endpoint))
            config.Llm.Endpoint = endpoint;

        var model = Environment.GetEnvironmentVariable("OPENMONO_MODEL");
        if (!string.IsNullOrEmpty(model))
            config.Llm.Model = model;

        var apiKey = Environment.GetEnvironmentVariable("OPENMONO_API_KEY");
        if (!string.IsNullOrEmpty(apiKey))
            config.Llm.ApiKey = apiKey;

        var webGateway = Environment.GetEnvironmentVariable("OPENMONO_WEB_GATEWAY");
        if (!string.IsNullOrEmpty(webGateway))
            config.Web.Gateway = webGateway;

        var webSearch = Environment.GetEnvironmentVariable("OPENMONO_WEB_SEARCH");
        if (!string.IsNullOrEmpty(webSearch))
            config.Web.Search = webSearch;

        var webScrape = Environment.GetEnvironmentVariable("OPENMONO_WEB_SCRAPE");
        if (!string.IsNullOrEmpty(webScrape))
            config.Web.Scrape = webScrape;

        var webWikiAnchor = Environment.GetEnvironmentVariable("OPENMONO_WEB_WIKI_ANCHOR");
        if (!string.IsNullOrEmpty(webWikiAnchor))
            config.Web.WikipediaAnchor = webWikiAnchor;

        var braveApiKey = Environment.GetEnvironmentVariable("OPENMONO_BRAVE_API_KEY");
        if (!string.IsNullOrEmpty(braveApiKey))
            config.Web.BraveApiKey = braveApiKey;

        var searchMin = Environment.GetEnvironmentVariable("OPENMONO_WEB_SEARCH_MIN_RESULTS");
        if (int.TryParse(searchMin, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minResults) && minResults > 0)
            config.Web.SearchMinResults = minResults;

        var weakOverlap = Environment.GetEnvironmentVariable("OPENMONO_WEB_SEARCH_WEAK_OVERLAP");
        if (double.TryParse(weakOverlap, NumberStyles.Float, CultureInfo.InvariantCulture, out var overlap) && overlap > 0)
            config.Web.SearchWeakOverlapThreshold = overlap;

        var workspace = Environment.GetEnvironmentVariable("OPENMONO_WORKSPACE");
        if (!string.IsNullOrEmpty(workspace))
            config.WorkingDirectory = workspace;

        var hostWorkspace = Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE");
        if (!string.IsNullOrEmpty(hostWorkspace))
            config.HostWorkingDirectory = hostWorkspace;

        var dataDir = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrEmpty(dataDir))
            config.DataDirectory = dataDir;

        var contextSize = Environment.GetEnvironmentVariable("OPENMONO_CONTEXT_SIZE");
        if (!string.IsNullOrEmpty(contextSize) && int.TryParse(contextSize, out var ctxVal) && ctxVal > 0)
        {
            config.Llm.ContextSize = ctxVal;
            config.Llm.ContextSizeExplicit = true;
        }

        var maxOutput = Environment.GetEnvironmentVariable("OPENMONO_MAX_OUTPUT_TOKENS");
        if (!string.IsNullOrEmpty(maxOutput) && int.TryParse(maxOutput, out var maxOutVal) && maxOutVal > 0)
            config.Llm.MaxOutputTokens = maxOutVal;

        var stallRetries = Environment.GetEnvironmentVariable("OPENMONO_STALL_RECOVERY_RETRIES");
        if (!string.IsNullOrEmpty(stallRetries) && int.TryParse(stallRetries, out var stallRetriesVal) && stallRetriesVal >= 0)
            config.Llm.StallRecoveryRetries = stallRetriesVal;

        var topP = Environment.GetEnvironmentVariable("OPENMONO_TOP_P");
        if (!string.IsNullOrEmpty(topP) && double.TryParse(topP, out var topPVal) && topPVal > 0)
            config.Llm.TopP = topPVal;

        var topK = Environment.GetEnvironmentVariable("OPENMONO_TOP_K");
        if (!string.IsNullOrEmpty(topK) && int.TryParse(topK, out var topKVal) && topKVal > 0)
            config.Llm.TopK = topKVal;

        var presencePenalty = Environment.GetEnvironmentVariable("OPENMONO_PRESENCE_PENALTY");
        if (!string.IsNullOrEmpty(presencePenalty) && double.TryParse(presencePenalty, out var ppVal))
            config.Llm.PresencePenalty = ppVal;

        var minP = Environment.GetEnvironmentVariable("OPENMONO_MIN_P");
        if (!string.IsNullOrEmpty(minP) && double.TryParse(minP, out var minPVal) && minPVal > 0)
            config.Llm.MinP = minPVal;

        var repetitionPenalty = Environment.GetEnvironmentVariable("OPENMONO_REPETITION_PENALTY");
        if (!string.IsNullOrEmpty(repetitionPenalty) && double.TryParse(repetitionPenalty, out var rpVal) && rpVal > 0)
            config.Llm.RepetitionPenalty = rpVal;

        var reasoningEffort = Environment.GetEnvironmentVariable("OPENMONO_REASONING_EFFORT");
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            config.Llm.ReasoningEffort = reasoningEffort.Trim();

        var modelPreset = Environment.GetEnvironmentVariable("OPENMONO_MODEL_PRESET");
        if (!string.IsNullOrEmpty(modelPreset) && config.ModelPresets.TryGetValue(modelPreset, out var mp))
        {
            foreach (var p in config.ModelPresets.Values) p.Active = false;
            mp.Active = true;
        }

        var provider = Environment.GetEnvironmentVariable("OPENMONO_PROVIDER");
        if (!string.IsNullOrEmpty(provider) && config.Providers.TryGetValue(provider, out var ps))
        {

            foreach (var p in config.Providers.Values) p.Active = false;
            ps.Active = true;
        }

        // Explore/read budget knobs. Explicit 0 disables the stage, so "0" must pass through.
        var exploreNudge = Environment.GetEnvironmentVariable("OPENMONO_EXPLORE_NUDGE_AFTER");
        if (!string.IsNullOrEmpty(exploreNudge) && int.TryParse(exploreNudge, out var nudgeVal) && nudgeVal >= 0)
            config.ExploreNudgeAfter = nudgeVal;

        var exploreFinish = Environment.GetEnvironmentVariable("OPENMONO_EXPLORE_FINISH_AFTER");
        if (!string.IsNullOrEmpty(exploreFinish) && int.TryParse(exploreFinish, out var finishVal) && finishVal >= 0)
            config.ExploreFinishAfter = finishVal;

        var postSuccessFinish = Environment.GetEnvironmentVariable("OPENMONO_POST_SUCCESS_FINISH_AFTER");
        if (!string.IsNullOrEmpty(postSuccessFinish) && int.TryParse(postSuccessFinish, out var psVal) && psVal >= 0)
            config.PostSuccessFinishAfter = psVal;

        // Per-session git auth profile selection (openmono agent --git-profile).
        // Transient: never written back to settings.json.
        var gitProfile = Environment.GetEnvironmentVariable("OPENMONO_GIT_PROFILE");
        if (!string.IsNullOrEmpty(gitProfile))
            config.Git.SessionProfile = gitProfile;

        var bashPreExecHook = Environment.GetEnvironmentVariable("OPENMONO_BASH_PREEXEC_HOOK");
        if (!string.IsNullOrEmpty(bashPreExecHook))
            config.Tools.Bash.PreExecHook = bashPreExecHook;
    }
}
