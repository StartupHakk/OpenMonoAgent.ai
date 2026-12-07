using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenMono.Utils;

/// <summary>
/// The single rule set for reading a backend's context window and kind from its management
/// endpoints. Every probe (startup detection, per-session resolve, the Models tab, the
/// reasoning-capability cache) goes through these helpers so they cannot disagree.
/// </summary>
public static partial class ContextProbeRules
{
    /// <summary>Smallest context size accepted from a server; smaller values are treated as absent.</summary>
    public const int MinimumPlausibleContextSize = 1024;

    public const string KindLlamaCpp = "llama.cpp";
    public const string KindLlamaCppFork = "llama.cpp-fork";
    public const string KindStrata = "strata";
    public const string KindUnknown = "unknown";

    public static bool IsPlausible(int? ctx) => ctx >= MinimumPlausibleContextSize;

    // Upstream llama.cpp reports build_info as "b<number>-<short sha>".
    [GeneratedRegex(@"^b(\d+)-[0-9a-f]{6,40}$", RegexOptions.IgnoreCase)]
    private static partial Regex UpstreamBuildInfo();

    /// <summary>
    /// Reads the per-slot context from a <c>/props</c> document:
    /// <c>default_generation_settings.n_ctx</c> first (llama.cpp, already per slot), then the
    /// top-level <c>n_ctx</c> (servers where every slot gets the full context).
    /// </summary>
    public static bool TryReadPropsContext(JsonElement props, out int ctx, out string source)
    {
        ctx = 0;
        source = "";
        if (props.ValueKind != JsonValueKind.Object) return false;
        if (props.TryGetProperty("default_generation_settings", out var dgs)
            && dgs.ValueKind == JsonValueKind.Object
            && dgs.TryGetProperty("n_ctx", out var nested)
            && nested.ValueKind == JsonValueKind.Number
            && nested.TryGetInt32(out var nestedCtx)
            && IsPlausible(nestedCtx))
        {
            ctx = nestedCtx;
            source = "props.default_generation_settings.n_ctx";
            return true;
        }
        if (props.TryGetProperty("n_ctx", out var top)
            && top.ValueKind == JsonValueKind.Number
            && top.TryGetInt32(out var topCtx)
            && IsPlausible(topCtx))
        {
            ctx = topCtx;
            source = "props.n_ctx";
            return true;
        }
        return false;
    }

    /// <summary>Reads <c>max_context</c> from a <c>/health</c> document (Strata).</summary>
    public static bool TryReadHealthContext(JsonElement health, out int ctx)
    {
        ctx = 0;
        return health.ValueKind == JsonValueKind.Object
            && health.TryGetProperty("max_context", out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out ctx)
            && IsPlausible(ctx);
    }

    /// <summary><c>build_info</c> string from <c>/props</c>, or null.</summary>
    public static string? ReadBuildInfo(JsonElement props)
        => props.ValueKind == JsonValueKind.Object
           && props.TryGetProperty("build_info", out var el)
           && el.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()
            : null;

    /// <summary>Upstream build number from a <c>build_info</c> like "b6123-abc1234", or null.</summary>
    public static int? UpstreamBuildNumber(string? buildInfo)
    {
        if (string.IsNullOrWhiteSpace(buildInfo)) return null;
        var m = UpstreamBuildInfo().Match(buildInfo.Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    /// <summary>
    /// Classifies a backend from what its endpoints exposed.
    /// <list type="bullet">
    /// <item>Strata: <c>/health</c> carries <c>max_context</c>, or <c>/props</c> has a top-level
    /// <c>n_ctx</c> and no <c>build_info</c>.</item>
    /// <item>llama.cpp: <c>build_info</c> in the upstream "b&lt;n&gt;-&lt;sha&gt;" form.</item>
    /// <item>llama.cpp-fork: any other non-empty <c>build_info</c>.</item>
    /// </list>
    /// </summary>
    public static string Classify(string? buildInfo, bool propsTopLevelCtxOnly, bool healthMaxContext)
    {
        if (!string.IsNullOrWhiteSpace(buildInfo))
            return UpstreamBuildNumber(buildInfo) is not null ? KindLlamaCpp : KindLlamaCppFork;
        if (healthMaxContext || propsTopLevelCtxOnly)
            return KindStrata;
        return KindUnknown;
    }
}
