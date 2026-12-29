using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Utils;

namespace OpenMono.Config;

public static class ConfigLoader
{
    /// <summary>Default backend key from <c>backend-secrets.json</c>, or null.</summary>
    internal static string? ReadDefaultKeyFromSecrets(string dataDirectory)
    {
        var path = ConfigPaths.Secrets(dataDirectory);
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("default", out var el)
                   && el.ValueKind == System.Text.Json.JsonValueKind.String
                   && !string.IsNullOrEmpty(el.GetString())
                ? el.GetString()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static AppConfig Load(
        string? workingDirectory = null,
        string? configPath = null,
        Action<string>? warn = null,
        WorkspaceTrustMode trustMode = WorkspaceTrustMode.Auto)
    {
        var config = new AppConfig();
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

        // Qwen4-35B-A3B client settings (18 Dec 2026 gauntlet). Not active unless
        // settings or OPENMONO_MODEL_PRESET select it. A Qwen4 model name gets
        // the same values without activating the preset, unless the user set
        // the key. Install writes the same values onto llm.* for a Qwen4 profile.
        config.ModelPresets["qwen4"] = new ModelPresetSettings
        {
            Temperature = ModelReasoningProfile.Qwen4Temperature,
            TopP = ModelReasoningProfile.Qwen4TopP,
            TopK = 20,
            PresencePenalty = 0,
            MaxOutputTokens = ModelReasoningProfile.Qwen4MaxOutputTokens,
            MaxTurns = ModelReasoningProfile.Qwen4MaxTurns,
            ReasoningEffort = ModelReasoningProfile.Qwen4ReasoningEffort,
            MaxConcurrentRequests = 1,
            MinP = 0.0,
            RepetitionPenalty = 1.0,
        };

        var userConfigPath = ConfigPaths.Settings(config.DataDirectory);
        // OPENMONO_DATA_DIR must be applied BEFORE the merge below, otherwise a
        // relocated (or test-isolated) data directory is ignored for the user
        // settings file and the machine-global ~/.openmono/settings.json is
        // merged unconditionally. ApplyEnvironmentOverrides re-applies it later
        // for consumers that read config.DataDirectory post-load.
        var dataDirOverride = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrEmpty(dataDirOverride))
            config.DataDirectory = dataDirOverride;
        userConfigPath = ConfigPaths.Settings(config.DataDirectory);
        MergeFromFile(config, userConfigPath, warn, trustGitSection: true);
        // preferences.json: allowlisted keys only (git profiles/default, context
        // thresholds), overriding settings.json; everything below still wins.
        UserPreferences.Apply(config, warn);

        // The default backend in backends.json is the source of truth for endpoint, model,
        // context cap and key; whatever settings.json still carries for them is legacy input
        // (and an older-image mirror) that it overrides. See DefaultBackendOverlay.
        DefaultBackendOverlay.Apply(config);

        var projectConfigPath = Path.Combine(cwd, ".openmono", "settings.json");
        // The project-level file lives inside a cloned (possibly untrusted) repo: it
        // may NOT define git auth profiles — a repo could otherwise plant a profile
        // pointing at an attacker-controlled key path and have an agent authenticate
        // with it. Profiles come only from user settings.json (or the ACP git API).
        // Everything that runs a command, redirects traffic or loosens permissions
        // (mcp_servers, hooks, tools.bash.pre_exec_hook, permission allow rules,
        // llm.endpoint / llm.api_key, web.gateway, providers, model_presets.*.endpoint)
        // is held until the workspace is trusted (see WorkspaceTrust, config.ProjectTrust).
        MergeFromFile(config, projectConfigPath, warn, trustGitSection: false, projectTrust: trustMode);

        if (configPath is not null)
            MergeFromFile(config, configPath, warn, trustGitSection: true);

        // The default backend key lives in backend-secrets.json ("default") once it has
        // been migrated out of settings.json; a value still in settings.json wins (it is
        // migrated on the next start).
        if (string.IsNullOrEmpty(config.Llm.ApiKey))
            config.Llm.ApiKey = ReadDefaultKeyFromSecrets(config.DataDirectory);

        ApplyEnvironmentOverrides(config);
        config.Context.HotReload = true;
        config.ResolveVision();

        // A value the default-backend overlay wrote is a fallback, not an explicit cap:
        // only a context_size the user actually configured (settings.json or env) is explicit.
        if (!config.Llm.ContextSizeExplicit && config.Llm.ContextSizeSetFromSettings)
        {
            config.Llm.ContextSizeExplicit = true;
        }
        if (config.Inference.CtxSize > 0 && !config.Llm.ContextSizeExplicit &&
            config.Llm.ContextSize == LlmConfig.ContextSizeDefault)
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

    /// <summary>
    /// Workspace trust for the project: the held settings fields (when there is a settings file)
    /// plus the project files that need trust (<see cref="ProjectTrustFiles"/>), one digest over
    /// both. Clears the held fields from <paramref name="overrides"/> unless trusted, and sets
    /// <see cref="AppConfig.ProjectTrust"/> when anything is held.
    /// </summary>
    private static void EvaluateProjectTrust(AppConfig config, AppConfig? overrides, string path, WorkspaceTrustMode mode)
    {
        var (held, items) = overrides is null
            ? (new JsonObject(), new List<ProjectHeldItem>())
            : ProjectHeldFields.Extract(overrides);
        var fileDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        ProjectTrustFiles.Collect(config.WorkingDirectory, config.Playbooks.Paths, held, items, fileDigests);
        if (items.Count == 0) return;

        var workspace = WorkspaceTrust.WorkspaceKey(config.WorkingDirectory);
        var digest = WorkspaceTrust.DigestOf(held);
        var source = mode switch
        {
            WorkspaceTrustMode.Trusted => WorkspaceTrustSource.Flag,
            WorkspaceTrustMode.Session => WorkspaceTrustSource.Session,
            WorkspaceTrustMode.Untrusted => WorkspaceTrustSource.None,
            _ => WorkspaceTrust.EnvTrusts() ? WorkspaceTrustSource.Env
                : WorkspaceTrust.IsTrusted(config.DataDirectory, workspace, digest) ? WorkspaceTrustSource.Store
                : WorkspaceTrustSource.None,
        };
        var applied = source != WorkspaceTrustSource.None;
        if (!applied && overrides is not null)
            ProjectHeldFields.Clear(overrides);
        config.ProjectTrust = new ProjectTrustStatus
        {
            WorkspacePath = workspace,
            SettingsPath = path,
            Digest = digest,
            Summary = items.Select(i => i.Text).ToList(),
            Items = items,
            FileDigests = fileDigests,
            Applied = applied,
            AppliedBy = source,
        };
    }

    private static void MergeFromFile(AppConfig config, string path, Action<string>? warn, bool trustGitSection,
        WorkspaceTrustMode? projectTrust = null)
    {
        if (!File.Exists(path))
        {
            // Prompt overrides and playbook scripts need trust even without a settings file.
            if (projectTrust is { } noFileMode)
                EvaluateProjectTrust(config, null, path, noFileMode);
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            var overrides = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions.Default);
            if (overrides is null) return;

            // LlmConfig carries a non-empty class default for the endpoint, so a file
            // that never mentions llm.endpoint would otherwise reset an endpoint set by
            // an earlier file. Only an endpoint actually present in the file is merged.
            if (!FileSetsLlmEndpoint(json))
                overrides.Llm.Endpoint = "";

            // Project file: the held fields are taken from the deserialized object (the very
            // values that would be merged), so no JSON spelling, casing or duplicate key can
            // slip one past the gate.
            if (projectTrust is { } mode)
                EvaluateProjectTrust(config, overrides, path, mode);

            // llm.context_size presence in the file is what makes it an explicit cap:
            // the overlay's backend value and the built-in default are fallbacks.
            if (FileSetsLlmContextSize(json))
                config.Llm.ContextSizeSetFromSettings = true;

            // Sampling keys need key-presence semantics: the deserialized LlmConfig
            // already carries the class defaults, so MergeFrom's value heuristics
            // (Temperature > 0, PresencePenalty != 0, …) cannot distinguish an
            // explicit 0 from an absent key. Apply present keys from the raw JSON
            // here, then neutralize them on the deserialized source so MergeFrom
            // can't re-apply a value that validation rejected.
            MergeSamplingKeysFromJson(config.Llm, overrides.Llm, json, warn);

            config.Llm.MergeFrom(overrides.Llm);
            config.MergeFrom(overrides);
            config.Agents.MergeFrom(overrides.Agents);
            config.Context.MergeFrom(overrides.Context);
            config.Logging.MergeFrom(overrides.Logging);
            config.Web.MergeFrom(overrides.Web);
            config.Inference.MergeFrom(overrides.Inference);
            if (trustGitSection)
                config.Git.MergeFrom(overrides.Git);
            // Extra ACP Host names widen who may address the server, so, like git
            // profiles, a project-level file inside a cloned repo cannot set them.
            if (trustGitSection && overrides.AcpServer?.AllowedHosts is { Count: > 0 } allowedHosts)
                (config.AcpServer ??= new OpenMono.Acp.AcpServerSettings()).AllowedHosts = [.. allowedHosts];
            config.IdenticalOutput.MergeFrom(overrides.IdenticalOutput);
            config.Tools.MergeFrom(overrides.Tools);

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

    private static bool FileSetsLlmContextSize(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("llm", out var llm)
                && llm.ValueKind == JsonValueKind.Object
                && llm.TryGetProperty("context_size", out var ctx)
                && ctx.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException)
        {
            return false; // MergeFromFile reports the malformed-file warning
        }
    }

    private static bool FileSetsLlmEndpoint(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject root
                && root["llm"] is JsonObject llm
                && llm["endpoint"] is JsonValue v
                && v.TryGetValue<string>(out var s)
                && !string.IsNullOrEmpty(s);
        }
        catch (JsonException) { return false; }
    }

    // Sampling keys present in a settings file's "llm" object are applied even
    // when their value is 0 ("presence_penalty": 0 must be settable). A key that
    // is absent must not override; an out-of-range value is ignored with a warn.
    // Also zeroes the corresponding properties on the deserialized overrides
    // object so the subsequent MergeFrom (value heuristics) is a no-op for them.
    private static void MergeSamplingKeysFromJson(LlmConfig target, LlmConfig fromFile, string json, Action<string>? warn)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return; // MergeFromFile reports the malformed-file warning
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("llm", out var llmObj) ||
                llmObj.ValueKind != JsonValueKind.Object)
                return;

            var temperature = ReadSamplingDouble(llmObj, "temperature", warn);
            var topP = ReadSamplingDouble(llmObj, "top_p", warn);
            var topK = ReadSamplingInt(llmObj, "top_k", warn);
            var presencePenalty = ReadSamplingDouble(llmObj, "presence_penalty", warn);
            var minP = ReadSamplingDouble(llmObj, "min_p", warn);
            var repetitionPenalty = ReadSamplingDouble(llmObj, "repetition_penalty", warn);

            // A present key must not be second-guessed by MergeFrom's heuristics
            // afterwards: zero the source property (the exact values the heuristics
            // skip), whether the value was applied or rejected as invalid.
            if (temperature is { } t)
            {
                if (t >= 0)
                {
                    target.Temperature = t;
                    target.TemperatureExplicit = true;
                }
                else warn?.Invoke($"Ignoring llm.temperature {t}: must be >= 0");
                fromFile.Temperature = 0;
            }
            if (topP is { } p)
            {
                if (p > 0 && p <= 1)
                {
                    target.TopP = p;
                    target.TopPExplicit = true;
                }
                else warn?.Invoke($"Ignoring llm.top_p {p}: must be in (0, 1]");
                fromFile.TopP = 0;
            }
            // Absent max_output_tokens must not look like the class default 16384,
            // or a later file that omits the key would clobber an earlier value
            // and a Qwen4 profile default could not tell "unset" from "16384".
            var maxOutput = ReadSamplingInt(llmObj, "max_output_tokens", warn);
            if (llmObj.TryGetProperty("max_output_tokens", out _))
            {
                if (maxOutput is > 0)
                {
                    target.MaxOutputTokens = maxOutput.Value;
                    target.MaxOutputTokensExplicit = true;
                }
                else if (maxOutput is not null)
                    warn?.Invoke($"Ignoring llm.max_output_tokens {maxOutput}: must be > 0");
                fromFile.MaxOutputTokens = 0;
            }
            else
            {
                fromFile.MaxOutputTokens = 0;
            }
            if (topK is { } k)
            {
                if (k >= 0) target.TopK = k;
                else warn?.Invoke($"Ignoring llm.top_k {k}: must be >= 0");
                fromFile.TopK = 0;
            }
            if (presencePenalty is { } pp)
            {
                if (pp is >= -2 and <= 2) target.PresencePenalty = pp;
                else warn?.Invoke($"Ignoring llm.presence_penalty {pp}: must be in [-2, 2]");
                fromFile.PresencePenalty = 0;
            }
            if (minP is { } mp)
            {
                if (mp >= 0) target.MinP = mp;
                else warn?.Invoke($"Ignoring llm.min_p {mp}: must be >= 0");
                fromFile.MinP = 0;
            }
            if (repetitionPenalty is { } rp)
            {
                if (rp > 0) target.RepetitionPenalty = rp;
                else warn?.Invoke($"Ignoring llm.repetition_penalty {rp}: must be > 0");
                fromFile.RepetitionPenalty = 0;
            }
        }
    }

    // Null result = key absent or value invalid (invalid values are warned about
    // by the caller's range check — here only non-numeric JSON values are rejected).
    private static double? ReadSamplingDouble(JsonElement llmObj, string key, Action<string>? warn)
    {
        if (!llmObj.TryGetProperty(key, out var el)) return null;
        if (el.ValueKind != JsonValueKind.Number)
        {
            warn?.Invoke($"Ignoring llm.{key}: expected a number, got {el.ValueKind}");
            return null;
        }
        return el.GetDouble();
    }

    private static int? ReadSamplingInt(JsonElement llmObj, string key, Action<string>? warn)
    {
        if (!llmObj.TryGetProperty(key, out var el)) return null;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var v))
        {
            warn?.Invoke($"Ignoring llm.{key}: expected an integer number");
            return null;
        }
        return v;
    }

    // OPENMONO_TOOL_LOG* overrides for logging.tool_results; invalid values are ignored with a warning.
    private static void ApplyToolLogEnvironment(ToolResultLogSettings settings)
    {
        static bool? ParseBool(string name)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "1": case "true": case "yes": case "on": return true;
                case "0": case "false": case "no": case "off": return false;
                default:
                    Log.Warn($"Ignoring {name}={raw}: expected 0/1/true/false");
                    return null;
            }
        }

        static long? ParseNonNegative(string name)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            if (long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v >= 0)
                return v;
            Log.Warn($"Ignoring {name}={raw}: expected a non-negative integer");
            return null;
        }

        if (ParseBool("OPENMONO_TOOL_LOG") is { } enabled) settings.Enabled = enabled;
        if (ParseNonNegative("OPENMONO_TOOL_LOG_PREVIEW_BYTES") is { } preview)
        {
            if (preview <= int.MaxValue) settings.PreviewBytes = (int)preview;
            else Log.Warn("Ignoring OPENMONO_TOOL_LOG_PREVIEW_BYTES: too large");
        }
        if (ParseBool("OPENMONO_TOOL_LOG_FULL_OUTPUT") is { } full) settings.FullOutput = full;
        if (ParseNonNegative("OPENMONO_TOOL_LOG_MAX_BYTES_PER_SESSION") is { } perSession) settings.MaxBytesPerSession = perSession;
        if (ParseNonNegative("OPENMONO_TOOL_LOG_MAX_BYTES_PER_CALL") is { } perCall) settings.MaxBytesPerCall = perCall;
    }

    private static void ApplyActiveModelPreset(AppConfig config)
    {
        var active = config.ModelPresets.FirstOrDefault(p => p.Value.Active);
        if (active.Value is null) return;
        config.Llm.MergeFrom(active.Value);
        // The built-in qwen4 preset's presence_penalty 0 and temperature 0 are
        // tested values, not "unset". MergeFrom skips both.
        if (active.Key == "qwen4")
        {
            config.Llm.PresencePenalty = active.Value.PresencePenalty;
            config.Llm.Temperature = active.Value.Temperature;
            config.Llm.TemperatureExplicit = true;
        }
        else if (active.Value.Temperature > 0)
            config.Llm.TemperatureExplicit = true;
        if (active.Value.TopP > 0)
            config.Llm.TopPExplicit = true;
        if (active.Value.MaxOutputTokens > 0)
            config.Llm.MaxOutputTokensExplicit = true;
        // A preset that names a context size configures it explicitly (it caps the server value).
        if (active.Value.ContextSize is > 0)
            config.Llm.ContextSizeExplicit = true;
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
        {
            config.Llm.MaxOutputTokens = maxOutVal;
            config.Llm.MaxOutputTokensExplicit = true;
        }

        var maxTurns = Environment.GetEnvironmentVariable("OPENMONO_MAX_TURNS");
        if (!string.IsNullOrEmpty(maxTurns) && int.TryParse(maxTurns, out var maxTurnsVal) && maxTurnsVal > 0)
            config.Llm.MaxTurns = maxTurnsVal;

        var temperatureEnv = Environment.GetEnvironmentVariable("OPENMONO_TEMPERATURE");
        if (!string.IsNullOrEmpty(temperatureEnv)
            && double.TryParse(temperatureEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperatureVal)
            && temperatureVal >= 0)
        {
            config.Llm.Temperature = temperatureVal;
            config.Llm.TemperatureExplicit = true;
        }

        var stallRetries = Environment.GetEnvironmentVariable("OPENMONO_STALL_RECOVERY_RETRIES");
        if (!string.IsNullOrEmpty(stallRetries) && int.TryParse(stallRetries, out var stallRetriesVal) && stallRetriesVal >= 0)
            config.Llm.StallRecoveryRetries = stallRetriesVal;

        var topP = Environment.GetEnvironmentVariable("OPENMONO_TOP_P");
        if (!string.IsNullOrEmpty(topP) && double.TryParse(topP, NumberStyles.Float, CultureInfo.InvariantCulture, out var topPVal) && topPVal > 0 && topPVal <= 1)
        {
            config.Llm.TopP = topPVal;
            config.Llm.TopPExplicit = true;
        }

        var topK = Environment.GetEnvironmentVariable("OPENMONO_TOP_K");
        if (!string.IsNullOrEmpty(topK) && int.TryParse(topK, out var topKVal) && topKVal > 0)
            config.Llm.TopK = topKVal;

        var presencePenalty = Environment.GetEnvironmentVariable("OPENMONO_PRESENCE_PENALTY");
        if (!string.IsNullOrEmpty(presencePenalty) && double.TryParse(presencePenalty, out var ppVal))
            config.Llm.PresencePenalty = ppVal;

        // Per-turn-kind presence penalty overrides (bench A/B and per-mode tuning).
        // Explicit 0 is meaningful, so only a non-parseable or out-of-range value is ignored.
        var nonThinkingPp = Environment.GetEnvironmentVariable("OPENMONO_NONTHINKING_PRESENCE_PENALTY");
        if (!string.IsNullOrEmpty(nonThinkingPp) && double.TryParse(nonThinkingPp, CultureInfo.InvariantCulture, out var ntppVal) && ntppVal is >= -2 and <= 2)
        {
            config.Llm.SamplingOverrides ??= new SamplingOverridesConfig();
            config.Llm.SamplingOverrides.NonThinking ??= new SamplingConfig();
            config.Llm.SamplingOverrides.NonThinking.PresencePenalty = ntppVal;
        }

        var thinkingPp = Environment.GetEnvironmentVariable("OPENMONO_THINKING_PRESENCE_PENALTY");
        if (!string.IsNullOrEmpty(thinkingPp) && double.TryParse(thinkingPp, CultureInfo.InvariantCulture, out var thppVal) && thppVal is >= -2 and <= 2)
        {
            config.Llm.SamplingOverrides ??= new SamplingOverridesConfig();
            config.Llm.SamplingOverrides.Thinking ??= new SamplingConfig();
            config.Llm.SamplingOverrides.Thinking.PresencePenalty = thppVal;
        }

        var minP = Environment.GetEnvironmentVariable("OPENMONO_MIN_P");
        if (!string.IsNullOrEmpty(minP) && double.TryParse(minP, out var minPVal) && minPVal > 0)
            config.Llm.MinP = minPVal;

        var repetitionPenalty = Environment.GetEnvironmentVariable("OPENMONO_REPETITION_PENALTY");
        if (!string.IsNullOrEmpty(repetitionPenalty) && double.TryParse(repetitionPenalty, out var rpVal) && rpVal > 0)
            config.Llm.RepetitionPenalty = rpVal;

        ApplyToolLogEnvironment(config.Logging.ToolResults);
        var reasoningEffort = Environment.GetEnvironmentVariable("OPENMONO_REASONING_EFFORT");
        if (!string.IsNullOrWhiteSpace(reasoningEffort))
            config.Llm.ReasoningEffort = reasoningEffort.Trim();

        var testFileRule = Environment.GetEnvironmentVariable("OPENMONO_REPO_TEST_FILE_RULE");
        if (!string.IsNullOrWhiteSpace(testFileRule))
        {
            switch (testFileRule.Trim().ToLowerInvariant())
            {
                case "1": case "true": case "yes": case "on":
                    config.Llm.RepoTestFileRule = true;
                    break;
                case "0": case "false": case "no": case "off":
                    config.Llm.RepoTestFileRule = false;
                    break;
            }
        }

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

        // Context trigger knobs: fractions of the context window, strictly between 0 and 1.
        var checkpointPct = Environment.GetEnvironmentVariable("OPENMONO_CHECKPOINT_PCT");
        if (!string.IsNullOrEmpty(checkpointPct)
            && double.TryParse(checkpointPct, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpVal)
            && cpVal is > 0 and < 1)
            config.Context.CheckpointPct = cpVal;

        var compactPct = Environment.GetEnvironmentVariable("OPENMONO_COMPACT_PCT");
        if (!string.IsNullOrEmpty(compactPct)
            && double.TryParse(compactPct, NumberStyles.Float, CultureInfo.InvariantCulture, out var compVal)
            && compVal is > 0 and < 1)
            config.Context.CompactPct = compVal;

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
