using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Llm;

/// <summary>
/// The one persistence path for backend definitions and their keys, shared by
/// <c>openmono config backends add/set</c> and the TUI <c>/models</c> wizard.
/// Definitions go to backends.json (owner-only atomic write, never carrying a key);
/// keys go to backend-secrets.json (0600) under the backend name and
/// "&lt;name&gt;@web_gateway". Keys arrive as in-memory strings only — callers never
/// pass them on a command line — and nothing here logs or echoes them.
/// </summary>
public static class BackendConfigWriter
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Field changes for <see cref="Update"/>. <c>null</c> leaves a field alone; an empty
    /// string clears it (model, nickname, key, web gateway, gateway key). WebGateway must
    /// already be normalized (see <see cref="WebGatewayUrl.TryNormalize"/>).
    /// </summary>
    public sealed class Edit
    {
        public string? Endpoint { get; set; }
        public string? Model { get; set; }
        public string? Nickname { get; set; }
        public string? Key { get; set; }
        public string? WebGateway { get; set; }
        public string? WebGatewayKey { get; set; }
        /// <summary>Context-window cap in tokens; 0 clears it.</summary>
        public int? ContextSize { get; set; }
        /// <summary><c>"local"</c> marks the inference server this machine runs; "" clears it.</summary>
        public string? Managed { get; set; }
        public bool? IsLocal { get; set; }

        public bool IsEmpty => Endpoint is null && Model is null && Nickname is null
                               && Key is null && WebGateway is null && WebGatewayKey is null
                               && ContextSize is null && Managed is null && IsLocal is null;
    }

    /// <summary>
    /// Adds (or overwrites) a backend entry. <paramref name="key"/>: null keeps any stored
    /// key, "" clears it. <paramref name="webGateway"/>: null leaves it, "" clears it.
    /// </summary>
    public static void Add(string backendsFile, string name, string endpoint, string? model,
        string? nickname, string providerType, bool isLocal, string? key,
        string? webGateway = null, string? webGatewayKey = null,
        int? contextSize = null, string? managed = null)
    {
        SaveBackendEntry(backendsFile, name, endpoint, model, nickname, providerType, isLocal, key);
        // Re-adding a name with a remote endpoint ends its managed-local status.
        var managedEdit = managed ?? (OpenMono.Utils.LoopbackAlias.IsLoopbackEndpoint(endpoint) ? null : "");
        if (contextSize is > 0 || managedEdit is not null)
            Update(backendsFile, name, new Edit { ContextSize = contextSize is > 0 ? contextSize : null, Managed = managedEdit });
        if (webGateway is not null || webGatewayKey is not null)
            SetWebGateway(backendsFile, name, webGateway, webGatewayKey);
    }

    /// <summary>
    /// Makes <paramref name="name"/> the only default backend (the <c>"default": true</c> flag plus the
    /// legacy <c>_default_backend</c> pointer). False when the entry does not exist.
    /// </summary>
    public static bool SetDefault(string backendsFile, string name)
    {
        var doc = File.Exists(backendsFile) ? JsonNode.Parse(File.ReadAllText(backendsFile)) : null;
        if (doc is not JsonObject root || root[name] is not JsonObject) return false;
        DefaultBackendStore.FlagDefault(root, name);
        WriteAtomic(backendsFile, root.ToJsonString(Indented));
        return true;
    }

    /// <summary>Applies <paramref name="edit"/> to an existing entry; false when the
    /// backend is not in <paramref name="backendsFile"/> (nothing is written then).</summary>
    public static bool Update(string backendsFile, string name, Edit edit)
    {
        var doc = File.Exists(backendsFile) ? JsonNode.Parse(File.ReadAllText(backendsFile)) : null;
        if (doc is not JsonObject root || root[name] is not JsonObject entry)
            return false;

        if (edit.Endpoint is not null) entry["endpoint"] = edit.Endpoint;
        if (edit.Model is not null)
        {
            if (edit.Model.Length == 0) entry.Remove("default_model"); else entry["default_model"] = edit.Model;
        }
        if (edit.Nickname is not null)
        {
            if (edit.Nickname.Length == 0) entry.Remove("nickname"); else entry["nickname"] = edit.Nickname;
        }
        if (edit.ContextSize is { } cap)
        {
            if (cap > 0) entry["context_size"] = cap; else entry.Remove("context_size");
        }
        if (edit.Managed is not null)
        {
            if (edit.Managed.Length == 0) entry.Remove("managed"); else entry["managed"] = edit.Managed;
        }
        if (edit.IsLocal is { } local) entry["is_local"] = local;

        // Secrets first, then the definitions file (never carries a key).
        if (edit.Key is not null)
            BackendSecretsFile.Set(BackendSecretsFile.PathFor(backendsFile), name,
                edit.Key.Length == 0 ? null : edit.Key);
        entry.Remove("api_key");
        WriteAtomic(backendsFile, root.ToJsonString(Indented));
        if (edit.WebGateway is not null || edit.WebGatewayKey is not null)
            SetWebGateway(backendsFile, name, edit.WebGateway, edit.WebGatewayKey);
        return true;
    }

    /// <summary>
    /// Removes a backend entry from backends.json, then its key and gateway key from
    /// backend-secrets.json. False when the entry is not in the file (nothing written).
    /// <paramref name="keyWarning"/> is set when the definition went but the secrets file
    /// could not be updated (it never contains a key).
    /// </summary>
    public static bool Remove(string backendsFile, string name, out string? keyWarning)
    {
        keyWarning = null;
        var doc = File.Exists(backendsFile) ? JsonNode.Parse(File.ReadAllText(backendsFile)) : null;
        if (doc is not JsonObject root || !root.ContainsKey(name))
            return false;

        root.Remove(name);
        WriteAtomic(backendsFile, root.ToJsonString(Indented));
        try
        {
            BackendSecretsFile.Update(BackendSecretsFile.PathFor(backendsFile), all =>
            {
                all.Remove(name);
                all.Remove(BackendSecretsFile.WebGatewayKeyName(name));
            });
        }
        catch (BackendSecretsUnreadableException ex) { keyWarning = $"its key was not removed: {ex.Message}"; }
        catch (Exception) { /* the definition is already gone */ }
        return true;
    }

    /// <summary>True when <paramref name="name"/> has an entry in backends.json.</summary>
    public static bool Exists(string backendsFile, string name)
    {
        try
        {
            return File.Exists(backendsFile)
                   && JsonNode.Parse(File.ReadAllText(backendsFile)) is JsonObject root
                   && root[name] is JsonObject;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Sets (url non-null; "" clears) a backend's web_gateway and/or (key non-null; "" clears)
    /// its gateway key. The key goes to backend-secrets.json as "&lt;name&gt;@web_gateway" only.
    /// </summary>
    public static void SetWebGateway(string backendsFile, string name, string? url, string? key)
    {
        if (key is not null)
            BackendSecretsFile.Set(BackendSecretsFile.PathFor(backendsFile), BackendSecretsFile.WebGatewayKeyName(name),
                key.Length == 0 ? null : key);
        if (url is null) return;
        var doc = JsonNode.Parse(File.ReadAllText(backendsFile));
        if (doc is not JsonObject root || root[name] is not JsonObject entry) return;
        if (url.Length == 0) entry.Remove("web_gateway"); else entry["web_gateway"] = url;
        WriteAtomic(backendsFile, root.ToJsonString(Indented));
    }

    private static void SaveBackendEntry(string path, string name, string endpoint, string? model,
        string? nickname, string providerType, bool isLocal, string? key)
    {
        JsonNode doc = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path))!
            : new JsonObject();
        if (doc is not JsonObject root)
            root = new JsonObject();

        var entry = root[name] as JsonObject ?? new JsonObject();
        root[name] = entry; // attach freshly-created entries (indexer set is a no-op for existing)
        entry["name"] = name;
        entry["endpoint"] = endpoint;
        if (model is not null && model.Length > 0) entry["default_model"] = model;
        if (nickname is not null && nickname.Length > 0) entry["nickname"] = nickname;
        entry["provider_type"] = providerType;
        entry["is_local"] = isLocal;

        // Secrets first. A legacy api_key on an existing entry moves to the secrets
        // file (an existing secrets entry wins) before the field is stripped.
        var legacyKey = entry["api_key"] is JsonValue lv && lv.TryGetValue<string>(out var lk) && lk.Length > 0 ? lk : null;
        var secretsPath = BackendSecretsFile.PathFor(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        if (key is not null)
            BackendSecretsFile.Set(secretsPath, name, key.Length > 0 ? key : null);
        else if (legacyKey is not null)
            BackendSecretsFile.Update(secretsPath, all => all.TryAdd(name, legacyKey));
        entry.Remove("api_key");

        WriteAtomic(path, root.ToJsonString(Indented));
    }

    /// <summary>Owner-only atomic write: a unique temp file created 0600, then renamed
    /// over the target, so a crash mid-write never truncates the file and a concurrent
    /// writer never shares the temp name.</summary>
    internal static void WriteAtomic(string path, string json)
        => OpenMono.Config.ConfigStore.WriteAtomicPrivate(path, json);
}
