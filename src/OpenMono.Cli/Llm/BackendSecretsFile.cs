using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// API keys for inference backends. Stored beside <c>backends.json</c> as
/// <c>backend-secrets.json</c> (0600), never inside <c>backends.json</c>.
/// </summary>
public static class BackendSecretsFile
{
    public const string FileName = "backend-secrets.json";

    public static string PathFor(string backendsFile)
    {
        var dir = Path.GetDirectoryName(backendsFile);
        if (string.IsNullOrEmpty(dir))
            dir = ".";
        return Path.Combine(dir, FileName);
    }

    public static Dictionary<string, string> Load(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(prop.Value.GetString()))
                    result[prop.Name] = prop.Value.GetString()!;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn($"Backend secrets: could not read {path}: {ex.Message}");
        }

        return result;
    }

    public static bool Contains(string path, string name)
        => Load(path).TryGetValue(name, out var key) && !string.IsNullOrEmpty(key);

    /// <summary>Insert, replace, or (when <paramref name="key"/> is null/empty) remove one key.</summary>
    public static void Set(string path, string name, string? key)
    {
        var all = Load(path);
        if (string.IsNullOrEmpty(key))
            all.Remove(name);
        else
            all[name] = key;
        Save(path, all);
    }

    public static void Save(string path, IReadOnlyDictionary<string, string> keys)
    {
        if (keys.Count == 0 && !File.Exists(path))
            return;

        var plain = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in keys.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(kv.Value))
                plain[kv.Key] = kv.Value;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(plain, new JsonSerializerOptions { WriteIndented = true });
        ConfigStore.WriteAtomicPrivate(path, json + "\n");
    }

    /// <summary>
    /// Remove every <c>api_key</c> field from a backends file, preserving every
    /// other field. Used to migrate installs that stored keys in <c>backends.json</c>.
    /// </summary>
    public static void StripFromBackendsFile(string backendsPath)
    {
        if (!File.Exists(backendsPath))
            return;

        var node = JsonNode.Parse(File.ReadAllText(backendsPath));
        if (node is not JsonObject root)
            return;

        var changed = false;
        foreach (var (_, value) in root.ToList())
        {
            if (value is JsonObject entry && entry.ContainsKey("api_key"))
            {
                entry.Remove("api_key");
                changed = true;
            }
        }

        if (!changed)
            return;

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        ConfigStore.WriteAtomicPrivate(backendsPath, json + "\n");
    }
}
