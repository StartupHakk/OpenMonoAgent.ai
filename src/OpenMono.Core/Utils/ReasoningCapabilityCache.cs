using System.Net.Http.Headers;
using System.Text.Json;

namespace OpenMono.Utils;

/// <summary>
/// Caches what inference servers actually advertise about reasoning
/// (<see cref="ServerReasoningInfo"/>) keyed by <c>(endpoint, model)</c>. The
/// startup probe (<c>TryDetectActualModelAsync</c>) feeds it; <c>/model</c>
/// switches and session loads consult it so the chat-template probe runs once
/// per (endpoint, model) instead of per process, and a persisted thinking level
/// can be validated against what the server really advertises.
/// </summary>
/// <remarks>
/// Two levels: process memory + a small JSON file under the data directory, so
/// the TUI and the long-lived ACP server share one probe result. Writes are
/// best-effort — a corrupt or missing file simply means "probe again".
/// </remarks>
public sealed class ReasoningCapabilityCache
{
    private readonly string? _filePath;
    private readonly Dictionary<string, ServerReasoningInfo> _entries;
    private readonly object _gate = new();

    public ReasoningCapabilityCache(string? dataDirectory = null)
    {
        _filePath = dataDirectory is null
            ? null
            : Path.Combine(dataDirectory, "reasoning-capabilities.json");
        _entries = _filePath is not null && File.Exists(_filePath) ? Load(_filePath) : new();
    }

    private static string Key(string endpoint, string? model)
        => endpoint.TrimEnd('/') + "|" + (model ?? "").ToLowerInvariant();

    /// <summary>Cached probe result for this (endpoint, model), or null.</summary>
    public ServerReasoningInfo? Get(string endpoint, string? model)
    {
        ServerReasoningInfo? info;
        lock (_gate)
            info = _entries.TryGetValue(Key(endpoint, model), out var found) ? found : null;
        if (info?.Vision is not null)
            ModelVision.Record(endpoint, model, info.Vision);
        return info;
    }

    /// <summary>What the server said about image input for (endpoint, model).</summary>
    public VisionState GetVision(string endpoint, string? model)
    {
        Get(endpoint, model);
        return ModelVision.Get(endpoint, model);
    }

    /// <summary>Store a probe result (called by the startup probe and after /model re-probes).</summary>
    public void Set(string endpoint, string? model, ServerReasoningInfo info)
    {
        lock (_gate)
        {
            _entries[Key(endpoint, model)] = info;
            Persist();
        }
        ModelVision.Record(endpoint, model, info.Vision);
    }

    public void Invalidate(string endpoint, string? model)
    {
        lock (_gate)
        {
            if (_entries.Remove(Key(endpoint, model)))
                Persist();
        }
    }

    /// <summary>
    /// Fetch <c>{endpoint}/props</c> and parse the advertised reasoning
    /// capabilities. Returns null when the server is unreachable or the reply
    /// can't be parsed — callers then fall back to name heuristics
    /// (<see cref="ModelReasoningProfile.Resolve(string)"/>).
    /// </summary>
    public static async Task<ServerReasoningInfo?> ProbeAsync(string endpoint, string? apiKey, CancellationToken ct)
    {
        if (InferenceProbeGuard.IsBlocked(endpoint)) return null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            if (!string.IsNullOrWhiteSpace(apiKey))
                http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", apiKey);
            var json = await http.GetStringAsync(LoopbackAlias.Apply(endpoint) + "/props", ct);
            using var doc = JsonDocument.Parse(json);
            return ServerReasoningInfo.FromProps(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log.Debug($"Reasoning capability probe failed for {endpoint}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Get the cached capabilities for (endpoint, model), probing and caching on
    /// miss. Null when the server doesn't answer /props.
    /// </summary>
    public async Task<ServerReasoningInfo?> GetOrProbeAsync(string endpoint, string? apiKey, string? model, CancellationToken ct)
    {
        var cached = Get(endpoint, model);
        if (cached is not null) return cached;
        var probed = await ProbeAsync(endpoint, apiKey, ct);
        if (probed is not null)
            Set(endpoint, model, probed);
        return probed;
    }

    private void Persist()
    {
        if (_filePath is null) return;
        try
        {
            var tmp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp,
                JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Debug($"Reasoning capability cache persist failed: {ex.Message}");
        }
    }

    private static Dictionary<string, ServerReasoningInfo> Load(string path)
    {
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                File.ReadAllText(path)) ?? new();
            var entries = new Dictionary<string, ServerReasoningInfo>();
            foreach (var (key, element) in raw)
            {
                // Drop entries written by an older probe version (missing or stale
                // ProbeVersion) so they get re-probed instead of trusted.
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("ProbeVersion", out var version)
                    || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var probeVersion)
                    || probeVersion < ServerReasoningInfo.CurrentProbeVersion)
                    continue;
                if (element.Deserialize<ServerReasoningInfo>() is { } info)
                    entries[key] = info;
            }
            return entries;
        }
        catch
        {
            return new();
        }
    }
}
