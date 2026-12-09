using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Config;

/// <summary>
/// The default backend in <c>backends.json</c> (plus its key in <c>backend-secrets.json</c>)
/// is the one source of truth for the connection settings of the default model: endpoint,
/// model, context-size cap and API key. <see cref="Apply"/> projects them onto
/// <see cref="LlmConfig"/> so the many readers of <c>config.Llm.*</c> see the default
/// backend without each of them learning about backends. Values still sitting in
/// <c>settings.json</c> (<c>llm.endpoint</c>, <c>llm.model</c>, ...) are legacy input: the
/// migration moves them into the backend, and a mirror of endpoint and model is kept
/// there only for older agent images that share the data directory.
/// </summary>
public static class DefaultBackendOverlay
{
    /// <summary>Connection settings of the default backend, as stored on disk.</summary>
    public sealed record Connection(string Name, string Endpoint, string? Model, int? ContextSize, string? ApiKey);

    /// <summary>
    /// Reads the default backend: the entry flagged <c>"default": true</c>, else the legacy
    /// <c>_default_backend</c> pointer, else the only entry. Null when the file is missing,
    /// unreadable, or names no usable default.
    /// </summary>
    public static Connection? Read(string dataDirectory)
    {
        var path = ConfigPaths.Backends(dataDirectory);
        try
        {
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return null;

            var entries = root.Where(kv => kv.Value is JsonObject).Select(kv => kv.Key).ToList();
            if (entries.Count == 0) return null;

            string? name = entries.FirstOrDefault(n =>
                root[n] is JsonObject o && o["default"] is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            if (name is null
                && root["_default_backend"] is JsonValue legacy
                && legacy.TryGetValue<string>(out var ptr)
                && !string.IsNullOrWhiteSpace(ptr)
                && entries.Contains(ptr, StringComparer.OrdinalIgnoreCase))
                name = entries.First(n => n.Equals(ptr, StringComparison.OrdinalIgnoreCase));
            if (name is null && entries.Count == 1) name = entries[0];
            if (name is null) return null;

            var entry = (JsonObject)root[name]!;
            var endpoint = Str(entry, "endpoint");
            if (string.IsNullOrWhiteSpace(endpoint)) return null;
            int? ctx = entry["context_size"] is JsonValue c && c.TryGetValue<int>(out var n2) && n2 > 0 ? n2 : null;
            return new Connection(name, endpoint!, Str(entry, "default_model"), ctx,
                ReadSecret(dataDirectory, name));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Overlays the default backend onto <paramref name="config"/>. A no-op when there is no
    /// default backend (an install that has not been migrated keeps its settings.json values).
    /// </summary>
    public static void Apply(AppConfig config)
    {
        var conn = Read(config.DataDirectory);
        if (conn is null) return;

        config.Llm.Endpoint = conn.Endpoint;
        if (!string.IsNullOrWhiteSpace(conn.Model)) config.Llm.Model = conn.Model!;
        if (!string.IsNullOrEmpty(conn.ApiKey)) config.Llm.ApiKey = conn.ApiKey;
        if (conn.ContextSize is { } ctx)
        {
            config.Llm.ContextSize = ctx;
            // NOT a cap: the backend's context_size is a fallback for when its server
            // reports nothing. What the server actually serves wins everywhere the
            // endpoint is probed (startup detection, per-session resolve, live
            // refresh); only an explicit llm.context_size / OPENMONO_CONTEXT_SIZE caps.
        }
    }

    /// <summary>One entry of <c>backend-secrets.json</c>, or null.</summary>
    public static string? ReadSecret(string dataDirectory, string name)
    {
        var path = ConfigPaths.Secrets(dataDirectory);
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(name, out var el)
                   && el.ValueKind == JsonValueKind.String
                   && !string.IsNullOrEmpty(el.GetString())
                ? el.GetString()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Str(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
