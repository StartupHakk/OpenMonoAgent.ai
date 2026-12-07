using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// Thrown when <c>backend-secrets.json</c> exists but cannot be read or parsed. Writers
/// refuse to replace such a file, so keys in it are never lost to a rewrite.
/// The message names the file only, never its contents.
/// </summary>
public sealed class BackendSecretsUnreadableException : IOException
{
    public string SecretsPath { get; }

    public BackendSecretsUnreadableException(string path)
        : base($"{path} could not be read, so it was not changed. Fix the JSON or move the file aside, then retry. A copy is kept at {path}{BackendSecretsFile.BackupSuffix}.")
    {
        SecretsPath = path;
    }
}

/// <summary>
/// API keys for inference backends. Stored beside <c>backends.json</c> as
/// <c>backend-secrets.json</c> (0600), never inside <c>backends.json</c>.
/// <para>
/// Every write re-reads the file and changes only the named entries, so keys the
/// writer did not load survive. A file that exists but cannot be read is never
/// overwritten: readers get no keys from it, a one-time <c>.bak</c> copy is kept, and
/// writers throw <see cref="BackendSecretsUnreadableException"/>. Writes go to a
/// 0600 temp file that is then renamed over the target.
/// </para>
/// </summary>
public static class BackendSecretsFile
{
    public const string FileName = "backend-secrets.json";
    public const string BackupSuffix = ".bak";

    /// <summary>Suffix that marks a web gateway key entry (distinct from model keys).</summary>
    public const string WebGatewaySuffix = "@web_gateway";

    /// <summary>
    /// Secrets-file entry name for a web gateway key: <c>&lt;backend&gt;@web_gateway</c> for a
    /// backend's own gateway, <c>@web_gateway</c> (null/empty backend) for the global
    /// <c>web.gateway</c>.
    /// </summary>
    public static string WebGatewayKeyName(string? backend)
        => (backend ?? "") + WebGatewaySuffix;

    /// <summary>True for a gateway-key entry name; <paramref name="backend"/> is "" for the global one.</summary>
    public static bool IsWebGatewayKeyName(string name, out string backend)
    {
        if (name.EndsWith(WebGatewaySuffix, StringComparison.OrdinalIgnoreCase))
        {
            backend = name[..^WebGatewaySuffix.Length];
            return true;
        }
        backend = "";
        return false;
    }

    public static string PathFor(string backendsFile)
    {
        var dir = Path.GetDirectoryName(backendsFile);
        if (string.IsNullOrEmpty(dir))
            dir = ".";
        return Path.Combine(dir, FileName);
    }

    /// <summary>Keys from the file; empty when it is missing or unreadable.</summary>
    public static Dictionary<string, string> Load(string path)
    {
        TryLoad(path, out var keys);
        return keys;
    }

    /// <summary>
    /// Reads the file. Returns false (and no keys) when it exists but cannot be read or
    /// parsed; a missing file is a successful, empty read.
    /// </summary>
    public static bool TryLoad(string path, out Dictionary<string, string> keys)
    {
        keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("root is not a JSON object");
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(prop.Value.GetString()))
                    keys[prop.Name] = prop.Value.GetString()!;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            keys.Clear();
            // Type name only: a parser message could quote part of the file.
            Log.Error($"Backend secrets: {path} could not be read ({ex.GetType().Name}). " +
                      "Keys in it are not loaded and the file will not be overwritten until it is fixed or moved aside.");
            KeepBackup(path);
            return false;
        }
    }

    public static bool Contains(string path, string name)
        => Load(path).TryGetValue(name, out var key) && !string.IsNullOrEmpty(key);

    /// <summary>Insert, replace, or (when <paramref name="key"/> is null/empty) remove one key.</summary>
    public static void Set(string path, string name, string? key)
        => Update(path, all =>
        {
            if (string.IsNullOrEmpty(key))
                all.Remove(name);
            else
                all[name] = key;
        });

    /// <summary>
    /// Read-modify-write. <paramref name="change"/> sees every key currently in the file.
    /// Throws <see cref="BackendSecretsUnreadableException"/> instead of replacing a file
    /// that cannot be read.
    /// </summary>
    public static void Update(string path, Action<Dictionary<string, string>> change)
    {
        if (!TryLoad(path, out var current))
            throw new BackendSecretsUnreadableException(path);

        change(current);

        if (current.Count == 0 && !File.Exists(path))
            return;

        var plain = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in current.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(kv.Value))
                plain[kv.Key] = kv.Value;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(plain, new JsonSerializerOptions { WriteIndented = true });
        // Temp file created 0600, then renamed over the target.
        ConfigStore.WriteAtomicPrivate(path, json + "\n");
    }

    /// <summary>
    /// Remove every <c>api_key</c> field from a backends file, preserving every
    /// other field. Used to migrate installs that stored keys in <c>backends.json</c>.
    /// Call only after the keys are safely in the secrets file.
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

    /// <summary>One copy of an unreadable file, so a later manual fix has the original.</summary>
    private static void KeepBackup(string path)
    {
        var backup = path + BackupSuffix;
        try
        {
            if (File.Exists(backup))
                return;
            File.Copy(path, backup, overwrite: false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
            // Best effort; the original is left untouched either way.
        }
    }
}
