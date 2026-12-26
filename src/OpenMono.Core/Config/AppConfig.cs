using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenMono.Acp;
using OpenMono.Utils;

namespace OpenMono.Config;

public sealed class AppConfig
{
    public LlmConfig Llm { get; set; } = new();
    public WebConfig Web { get; set; } = new();
    public PermissionConfig Permissions { get; set; } = new();
    public SecretWritePolicy SecretWrites { get; set; } = SecretWritePolicy.Block;
    public HookConfig Hooks { get; set; } = new();
    public PlaybookConfig Playbooks { get; set; } = new();
    public AgentConfig Agents { get; set; } = new();
    /// <summary>Context budget knobs (settings.json "context" section).</summary>
    public ContextConfig Context { get; set; } = new();
    /// <summary>Operator logging knobs (settings.json "logging" section).</summary>
    public LoggingConfig Logging { get; set; } = new();
    // Explore/read budget: consecutive non-act (read/explore) tool calls in a turn before a
    // nudge, additional calls before the turn is finished, and — once a successful write and a
    // passing targeted test exist — how many further wander calls are tolerated before the turn
    // ends. 0 disables the respective stage (nullable so MergeFrom can distinguish "unset" from
    // an explicit 0; null falls back to the defaults below).
    public int? ExploreNudgeAfter { get; set; }
    public int? ExploreFinishAfter { get; set; }
    public int? PostSuccessFinishAfter { get; set; }
    // Defaults: nudge after 25 consecutive explore calls, end the turn after 25 more (50 total).
    // Settings keys: explore_nudge_after / explore_finish_after (env OPENMONO_EXPLORE_NUDGE_AFTER /
    // OPENMONO_EXPLORE_FINISH_AFTER).
    public int ExploreNudgeAfterValue => ExploreNudgeAfter ?? 25;
    public int ExploreFinishAfterValue => ExploreFinishAfter ?? 25;
    public int PostSuccessFinishAfterValue => PostSuccessFinishAfter ?? 8;

    public void MergeFrom(AppConfig source)
    {
        if (source.ExploreNudgeAfter.HasValue) ExploreNudgeAfter = source.ExploreNudgeAfter;
        if (source.ExploreFinishAfter.HasValue) ExploreFinishAfter = source.ExploreFinishAfter;
        if (source.PostSuccessFinishAfter.HasValue) PostSuccessFinishAfter = source.PostSuccessFinishAfter;
    }

    public ToolsConfig Tools { get; set; } = new();
    public Dictionary<string, ProviderSettings> Providers { get; set; } = [];
    public Dictionary<string, ModelPresetSettings> ModelPresets { get; set; } = [];
    public Dictionary<string, McpServerSettings> McpServers { get; set; } = [];
    public AcpServerSettings? AcpServer { get; set; }
    /// <summary>Set by ConfigLoader when the project settings file holds fields that need workspace trust.</summary>
    [JsonIgnore]
    public ProjectTrustStatus? ProjectTrust { get; set; }
    public InferenceConfig Inference { get; set; } = new();
    public GitConfig Git { get; set; } = new();
    public IdenticalOutputConfig IdenticalOutput { get; set; } = new();
    public bool AutoDetectCodeGraph { get; set; } = true;
    public bool Verbose { get; set; } = false;
    public bool ShowDetail { get; set; } = false;
    [JsonIgnore] // derived by ResolveVision(); the real key is inference.vision_enabled
    public bool VisionEnabled { get; set; }
    // Resolution order: settings.json inference.vision_enabled (explicit) →
    // OPENMONO_VISION_ENABLED env (set by the container launcher) → false.
    public void ResolveVision()
        => VisionEnabled = Inference.VisionEnabled
            ?? Environment.GetEnvironmentVariable("OPENMONO_VISION_ENABLED") == "1";
    // Parse the "modalities.vision" capability llama.cpp reports in /props.
    // Returns null when the server doesn't advertise it (unknown — don't guess).
    public static bool? ParsePropsVision(JsonElement root)
    {
        if (root.TryGetProperty("modalities", out var modalities)
            && modalities.ValueKind == JsonValueKind.Object
            && modalities.TryGetProperty("vision", out var visionEl))
        {
            if (visionEl.ValueKind == JsonValueKind.True) return true;
            if (visionEl.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }
    // Use OPENMONO_WORKSPACE if running in Docker container, otherwise use current directory
    public string WorkingDirectory { get; set; } = GetWorkingDirectory();

    private static string GetWorkingDirectory()
    {
        var envVar = Environment.GetEnvironmentVariable("OPENMONO_WORKSPACE");
        var cwd = Directory.GetCurrentDirectory();
        return envVar ?? cwd;
    }
    public string? HostWorkingDirectory { get; set; }
    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");

    /// <summary>preferences.json identity at load time (see <see cref="UserPreferences.RefreshIfChanged"/>).</summary>
    [JsonIgnore]
    public UserPreferences.Stamp? PreferencesStamp { get; set; }

    /// <summary>Re-runs the loader with this session's arguments; used to pick up preferences.json changes.</summary>
    [JsonIgnore]
    public Func<AppConfig>? PreferencesReload { get; set; }

    /// <summary>Safe-point check of backends.json / backend-secrets.json / settings.json (mtime + size); set by the host process.</summary>
    [JsonIgnore]
    public Action? BackendsReload { get; set; }

    private ReasoningCapabilityCache? _capabilities;

    /// <summary>Shared (endpoint, model) → advertised reasoning capabilities cache.
    /// Fed by the startup /props probe; consulted by profile resolution, /model
    /// switches and session loads so both processes share one probe per model.</summary>
    public ReasoningCapabilityCache Capabilities
        => _capabilities ??= new ReasoningCapabilityCache(DataDirectory);
}

public sealed class ProviderSettings
{
    public string? ApiKey { get; set; }
    public string? Endpoint { get; set; }
    public string? Model { get; set; }
    public bool Active { get; set; }
}

public sealed class McpServerSettings
{
    /// <summary>stdio server: the executable to launch. Optional when <see cref="Url"/> is set (remote server).</summary>
    public string? Command { get; set; }
    public string[]? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public string? WorkingDirectory { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Remote server endpoint. When set, the server is reached over HTTP instead of a spawned
    /// process. Supports streamable HTTP (default) and legacy HTTP+SSE via <see cref="Transport"/>.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// Remote transport: "http" (streamable HTTP, the default for a URL), "sse" (legacy HTTP+SSE)
    /// or "stdio". Ignored when <see cref="Url"/> is empty.
    /// </summary>
    public string? Transport { get; set; }

    /// <summary>Extra request headers sent to a remote server (e.g. static auth headers).</summary>
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>
    /// A static bearer token for a remote server. Prefer <see cref="TokenEnv"/> so the token
    /// stays out of settings files; when both are set the env value wins.
    /// </summary>
    public string? BearerToken { get; set; }

    /// <summary>Name of an environment variable holding a bearer token for a remote server.</summary>
    public string? TokenEnv { get; set; }

    /// <summary>
    /// Run the OAuth 2.1 authorization-code + PKCE flow against a remote server (dynamic client
    /// registration, loopback redirect, token refresh). Only meaningful with <see cref="Url"/>.
    /// </summary>
    /// <remarks>
    /// The explicit name matters: the config's SnakeCaseLower policy would map the
    /// property "OAuth" to "o_auth", splitting the acronym, so "oauth" in
    /// settings.json would never bind.
    /// </remarks>
    [JsonPropertyName("oauth")]
    public bool? OAuth { get; set; }

    /// <summary>
    /// Per-request timeout in seconds for a remote server. Defaults to 30 when unset. A value of
    /// 0 or less disables the timeout (calls wait for the server indefinitely).
    /// </summary>
    public int? Timeout { get; set; }
}

public sealed class ModelPresetSettings : LlmConfig
{
    public ModelPresetSettings()
    {
        // A preset only changes what it names: no endpoint/context default leaks into llm.
        base.Endpoint = "";
        base.ContextSize = 0;
    }

    public bool Active { get; set; }

    /// <summary>Endpoint the preset switches to; null (absent in JSON) leaves llm.endpoint unchanged.</summary>
    public new string? Endpoint
    {
        get => string.IsNullOrEmpty(base.Endpoint) ? null : base.Endpoint;
        set => base.Endpoint = value ?? "";
    }

    /// <summary>Context size the preset configures (explicit, so a cap); null leaves llm.context_size unchanged.</summary>
    public new int? ContextSize
    {
        get => base.ContextSize > 0 ? base.ContextSize : null;
        set => base.ContextSize = value ?? 0;
    }
}

/// <summary>How the effective LLM context size was obtained.</summary>
public enum ContextSizeSource
{
    /// <summary>Reported by the inference server (/props, /slots, or /v1/models).</summary>
    Server,
    /// <summary>Explicitly configured by the user (settings.json or OPENMONO_CONTEXT_SIZE).</summary>
    Configured,
    /// <summary>Neither the server reported a size nor the user configured one — do not guess.</summary>
    Unknown,
    /// <summary>Startup detection has not run yet — must be replaced by a real source before any turn.</summary>
    Unresolved,
}

public class LlmConfig
{
    /// <summary>The built-in default context size; a value equal to this is "not configured".</summary>
    public const int ContextSizeDefault = 196608;

    public string Endpoint { get; set; } = "http://localhost:7474";
    public string Model { get; set; } = "";
    public string? ApiKey { get; set; }
    public int ContextSize { get; set; } = ContextSizeDefault;
    public int MaxOutputTokens { get; set; } = 16384;
    // Bounded retry attempts within one turn when the model stalls by burning the whole
    // output budget on reasoning and never emits a tool call (thinking-only truncation).
    // Set to 0 to disable recovery entirely.
    public int StallRecoveryRetries { get; set; } = 2;
    public int MaxConcurrentRequests { get; set; } = 2;
    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.8;
    public int TopK { get; set; } = 20;
    public double PresencePenalty { get; set; } = 1.5;
    public double MinP { get; set; } = 0.0;
    public double RepetitionPenalty { get; set; } = 1.0;

    // Optional per-turn-kind sampling overrides (settings.json llm.sampling_overrides.
    // non_thinking / .thinking). Null fields mean "keep the effective config/profile
    // value"; a configured field replaces it for that kind of turn. Applied in
    // ConversationLoop request building, after the base values are chosen.
    public SamplingOverridesConfig? SamplingOverrides { get; set; }
    /// <summary>
    /// When set, this effort is sent on every chat request and overrides the
    /// session or playbook level. The RTX 3060 profile sets it to "low"
    /// because Inkling's template rejects "high". Leave it unset for the
    /// model profile's own default.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    [JsonIgnore]
    public bool ContextSizeExplicit { get; set; }

    /// <summary>Set by the loader when settings.json (or an env var) configured context_size.</summary>
    [JsonIgnore]
    public bool ContextSizeSetFromSettings { get; set; }

    /// <summary>
    /// The explicitly configured context size as loaded, kept after startup detection overwrites
    /// <see cref="ContextSize"/> with the resolved value, so every later resolve (other backends,
    /// switches, resume) caps against what the user configured rather than the default server's size.
    /// </summary>
    [JsonIgnore]
    public int? ConfiguredContextCap { get; set; }

    /// <summary>The cap to apply on resolve: the remembered explicit value, else the current one.</summary>
    [JsonIgnore]
    public int ExplicitContextSizeForResolve => ConfiguredContextCap ?? ContextSize;

    /// <summary>
    /// Where <see cref="ContextSize"/> came from. Always (re)set by context-size resolution at
    /// startup. The default <see cref="ContextSizeSource.Unresolved"/> deliberately is NOT
    /// <see cref="ContextSizeSource.Configured"/> so a config default can never masquerade as an
    /// explicitly configured value before detection has run.
    /// </summary>
    [JsonIgnore]
    public ContextSizeSource ContextSizeSource { get; set; } = ContextSizeSource.Unresolved;

    [JsonIgnore]
    public ServerReasoningInfo? ServerReasoning { get; set; }

    public void MergeFrom(LlmConfig source)
    {
        if (!string.IsNullOrEmpty(source.Endpoint)) Endpoint = source.Endpoint;
        if (!string.IsNullOrEmpty(source.Model)) Model = source.Model;
        if (!string.IsNullOrEmpty(source.ApiKey)) ApiKey = source.ApiKey;
        if (source.ContextSize > 0) ContextSize = source.ContextSize;
        if (source.MaxOutputTokens > 0) MaxOutputTokens = source.MaxOutputTokens;
        if (source.StallRecoveryRetries > 0) StallRecoveryRetries = source.StallRecoveryRetries;
        if (source.Temperature > 0) Temperature = source.Temperature;
        if (source.TopP > 0) TopP = source.TopP;
        if (source.TopK > 0) TopK = source.TopK;
        // Settings files apply presence_penalty (including an explicit 0) by key
        // presence in ConfigLoader.MergeSamplingKeysFromJson; here 0 means unset.
        if (source.PresencePenalty != 0) PresencePenalty = source.PresencePenalty;
        if (source.MaxConcurrentRequests > 0) MaxConcurrentRequests = source.MaxConcurrentRequests;
        if (source.MinP > 0) MinP = source.MinP;
        if (source.RepetitionPenalty > 0) RepetitionPenalty = source.RepetitionPenalty;
        if (source.SamplingOverrides is not null) SamplingOverrides = source.SamplingOverrides;
        if (!string.IsNullOrWhiteSpace(source.ReasoningEffort)) ReasoningEffort = source.ReasoningEffort;
    }
}

/// <summary>
/// Optional per-mode sampling overrides from settings.json
/// (llm.sampling_overrides). Both groups are optional; within a group every
/// field is optional — only non-null fields override the effective values
/// (explicit 0 is a real value here, unlike the default-carrying LlmConfig
/// properties where presence is detected from the raw JSON instead).
/// </summary>
public sealed class SamplingOverridesConfig
{
    public SamplingConfig? NonThinking { get; set; }
    public SamplingConfig? Thinking { get; set; }
}

public sealed class SamplingConfig
{
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? TopK { get; set; }
    public double? PresencePenalty { get; set; }
    public double? MinP { get; set; }
    public double? RepetitionPenalty { get; set; }
}

public sealed class WebConfig
{
    public string? Gateway { get; set; }

    // When Gateway is unset, llm.endpoint is tried as the web gateway (the bundled stack
    // serves the model and the web services behind one proxy). Default on for backward
    // compatibility; set false to go straight to the direct providers instead.
    // The gateway's own key is never stored here: it lives in backend-secrets.json.
    [JsonConverter(typeof(FlexibleBoolToStringConverter))]
    public string? EndpointAsGateway { get; set; }

    public bool EndpointAsGatewayEnabled => Truthy(EndpointAsGateway) ?? true;

    // The launcher (openmono config set web.search true) writes JSON booleans,
    // but this model is string-based (Truthy()). Read either form so a boolean
    // never throws and skips the whole settings file.
    [JsonConverter(typeof(FlexibleBoolToStringConverter))]
    public string? Search { get; set; }

    [JsonConverter(typeof(FlexibleBoolToStringConverter))]
    public string? Scrape { get; set; }

    // Optional Wikipedia anchor tier: WebSearch merges a few Wikipedia REST
    // results into its output when the web-search path yields nothing useful.
    // On by default; set false to disable (e.g. tests without network).
    [JsonConverter(typeof(FlexibleBoolToStringConverter))]
    public string? WikipediaAnchor { get; set; }

    // Optional Brave Search API key. When set, Brave is tried as a keyed tertiary
    // engine after the DuckDuckGo chain fails (ahead of the keyless Mojeek tier).
    public string? BraveApiKey { get; set; }

    // Minimum usable SearXNG hits required before the answer is treated as complete.
    // Unset or non-positive uses the default of 3.
    public int? SearchMinResults { get; set; }

    // Fraction of usable SearXNG hits that must have zero overlap with meaningful
    // query terms (stopwords excluded) before the answer is treated as weak.
    // Default 0.9 (nearly all). A normal on-topic answer should never reach this.
    public double? SearchWeakOverlapThreshold { get; set; }

    // Fraction of usable SearXNG hits that may sit on the SAME registrable host before
    // the answer is treated as weak (a single generic/repeating domain masquerading as a
    // rich answer). Default 0.8 — deliberately high so a normal mixed-host answer, and
    // a focused small set of docs results, are never flagged.
    public double? SearchWeakSameHostRatio { get; set; }

    public bool? SearchEnabled => Truthy(Search);
    public bool? ScrapeEnabled => Truthy(Scrape);

    // Null (unset) means default-on; only an explicit truthy-false disables it.
    public bool WikipediaAnchorEnabled => Truthy(WikipediaAnchor) ?? true;

    public int SearchMinResultsOrDefault =>
        SearchMinResults is > 0 ? Math.Min(SearchMinResults.Value, 20) : 3;

    public double SearchWeakOverlapThresholdOrDefault
    {
        get
        {
            var v = SearchWeakOverlapThreshold;
            return v is > 0 and <= 1 ? v.Value : 0.9;
        }
    }

    public double SearchWeakSameHostRatioOrDefault
    {
        get
        {
            var v = SearchWeakSameHostRatio;
            return v is > 0 and <= 1 ? v.Value : 0.8;
        }
    }

    public void MergeFrom(WebConfig source)
    {
        if (!string.IsNullOrEmpty(source.Gateway)) Gateway = source.Gateway;
        if (!string.IsNullOrEmpty(source.Search)) Search = source.Search;
        if (!string.IsNullOrEmpty(source.Scrape)) Scrape = source.Scrape;
        if (!string.IsNullOrEmpty(source.WikipediaAnchor)) WikipediaAnchor = source.WikipediaAnchor;
        if (!string.IsNullOrEmpty(source.BraveApiKey)) BraveApiKey = source.BraveApiKey;
        if (source.SearchMinResults is > 0) SearchMinResults = source.SearchMinResults;
        if (source.SearchWeakOverlapThreshold is > 0) SearchWeakOverlapThreshold = source.SearchWeakOverlapThreshold;
        if (source.SearchWeakSameHostRatio is > 0) SearchWeakSameHostRatio = source.SearchWeakSameHostRatio;
    }

    private static bool? Truthy(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
}

// Accepts a JSON string, boolean, or number and stores it as a string, so a
// boolean written by 'openmono config set web.search true' deserializes cleanly
// instead of throwing (which would skip the entire settings file).
public sealed class FlexibleBoolToStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.True  => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Number => reader.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Null   => null,
            _ => throw new JsonException($"Expected string, boolean, or number for web setting (got {reader.TokenType})."),
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

public sealed class PermissionConfig
{
    public Dictionary<string, ToolPermissionRules> Tools { get; set; } = [];
}

public sealed class ToolPermissionRules
{
    public List<string> Allow { get; set; } = [];
    public List<string> Deny { get; set; } = [];
    public List<string> Ask { get; set; } = [];
}

public sealed class HookConfig
{
    public List<HookDefinition> PreToolUse { get; set; } = [];
    public List<HookDefinition> PostToolUse { get; set; } = [];
    public List<HookDefinition> SessionStart { get; set; } = [];
}

public sealed class HookDefinition
{
    [JsonPropertyName("if")]
    public HookCondition? Condition { get; set; }
    public required string Run { get; set; }
}

public sealed class HookCondition
{
    public string? Tool { get; set; }
    public string? InputContains { get; set; }
}

public sealed class PlaybookConfig
{
    public List<string> Paths { get; set; } = [".openmono/playbooks/", "~/.openmono/playbooks/"];
}

/// <summary>
/// Context budget settings ("context" section): when to checkpoint (a fraction of the whole
/// context window, the gauge's denominator), an optional cap on when to compact (compaction
/// otherwise fires at window − reply headroom − one tool result), and the token estimate
/// charged per image part. Nullable so a missing key keeps the default.
/// Env: OPENMONO_CHECKPOINT_PCT / OPENMONO_COMPACT_PCT.
/// </summary>
public sealed class ContextConfig
{
    public const double DefaultCheckpointPct = 0.85;
    public const int DefaultImageTokens = 1280;

    public double? CheckpointPct { get; set; }
    public double? CompactPct { get; set; }
    public int? ImageTokens { get; set; }

    /// <summary>
    /// True when this config came from <c>ConfigLoader.Load</c>: the settings files are the
    /// source of the two thresholds above and a running agent re-reads them at its safe points
    /// (see <c>ContextThresholdsLive</c>). Hand-built configs stay as constructed.
    /// </summary>
    public bool HotReload { get; set; }

    public double CheckpointPctValue => CheckpointPct is > 0 and < 1 ? CheckpointPct.Value : DefaultCheckpointPct;
    /// <summary>Optional cap on the compaction trigger as a share of the window; null = none.</summary>
    public double? CompactPctCap => CompactPct is > 0 and < 1 ? CompactPct : null;
    public int ImageTokensValue => ImageTokens is > 0 ? ImageTokens.Value : DefaultImageTokens;

    public void MergeFrom(ContextConfig source)
    {
        if (source.CheckpointPct.HasValue) CheckpointPct = source.CheckpointPct;
        if (source.CompactPct.HasValue) CompactPct = source.CompactPct;
        if (source.ImageTokens.HasValue) ImageTokens = source.ImageTokens;
    }
}

/// <summary>settings.json "logging" section.</summary>
public sealed class LoggingConfig
{
    public ToolResultLogSettings ToolResults { get; set; } = new();

    public void MergeFrom(LoggingConfig source) => ToolResults.MergeFrom(source.ToolResults);
}

/// <summary>
/// settings.json "logging.tool_results": durable, redacted per-call records for operators
/// (never fed back to the model). Nullable so a file can set one key without resetting others.
/// </summary>
public sealed class ToolResultLogSettings
{
    public const int DefaultPreviewBytes = 2048;
    public const long DefaultMaxBytesPerSession = 50L * 1024 * 1024;
    public const long DefaultMaxBytesPerCall = 10L * 1024 * 1024;

    public bool? Enabled { get; set; }
    public int? PreviewBytes { get; set; }
    public bool? FullOutput { get; set; }
    public long? MaxBytesPerSession { get; set; }
    public long? MaxBytesPerCall { get; set; }

    public bool EnabledValue => Enabled ?? true;
    public int PreviewBytesValue => PreviewBytes is >= 0 ? PreviewBytes.Value : DefaultPreviewBytes;
    public bool FullOutputValue => FullOutput ?? true;
    public long MaxBytesPerSessionValue => MaxBytesPerSession is >= 0 ? MaxBytesPerSession.Value : DefaultMaxBytesPerSession;
    public long MaxBytesPerCallValue => MaxBytesPerCall is >= 0 ? MaxBytesPerCall.Value : DefaultMaxBytesPerCall;

    public void MergeFrom(ToolResultLogSettings source)
    {
        if (source.Enabled.HasValue) Enabled = source.Enabled;
        if (source.PreviewBytes.HasValue) PreviewBytes = source.PreviewBytes;
        if (source.FullOutput.HasValue) FullOutput = source.FullOutput;
        if (source.MaxBytesPerSession.HasValue) MaxBytesPerSession = source.MaxBytesPerSession;
        if (source.MaxBytesPerCall.HasValue) MaxBytesPerCall = source.MaxBytesPerCall;
    }
}

public sealed class AgentConfig
{
    public int MaxConcurrentAgents { get; set; } = 2;
    public int MaxNestingDepth { get; set; } = 3;
    public int MaxQueuedAgents { get; set; } = 4;
    public int MaxConcurrentPerParent { get; set; } = 2;

    public void MergeFrom(AgentConfig source)
    {
        if (source.MaxConcurrentAgents > 0) MaxConcurrentAgents = source.MaxConcurrentAgents;
        if (source.MaxNestingDepth > 0) MaxNestingDepth = source.MaxNestingDepth;
        if (source.MaxQueuedAgents > 0) MaxQueuedAgents = source.MaxQueuedAgents;
        if (source.MaxConcurrentPerParent > 0) MaxConcurrentPerParent = source.MaxConcurrentPerParent;
    }
}

/// <summary>
/// Local inference-server settings (the "inference" section of settings.json,
/// written by the installer). Currently only CtxSize feeds the agent: it
/// becomes Llm.ContextSize unless OPENMONO_CONTEXT_SIZE overrides it.
/// </summary>
public sealed class InferenceConfig
{
    public int CtxSize { get; set; }

    // Explicit vision/image-input choice (settings.json: inference.vision_enabled).
    // Null = not set here: the OPENMONO_VISION_ENABLED env var wins (container
    // launches pass it through). Set = authoritative across every launcher.
    public bool? VisionEnabled { get; set; }

    public void MergeFrom(InferenceConfig source)
    {
        if (source.CtxSize > 0) CtxSize = source.CtxSize;
        if (source.VisionEnabled.HasValue) VisionEnabled = source.VisionEnabled;
    }
}

public sealed class ToolsConfig
{
    public BashToolSettings Bash { get; set; } = new();

    public void MergeFrom(ToolsConfig? source)
    {
        if (source is null) return;
        Bash.MergeFrom(source.Bash);
    }
}

public sealed class BashToolSettings
{
    public string? PreExecHook { get; set; }

    public void MergeFrom(BashToolSettings? source)
    {
        if (source is null) return;
        if (!string.IsNullOrEmpty(source.PreExecHook))
            PreExecHook = source.PreExecHook;
    }
}
