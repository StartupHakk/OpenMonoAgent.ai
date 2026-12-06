using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// Writes the default backend's connection settings (endpoint, model, context cap, key) into
/// <c>backends.json</c> / <c>backend-secrets.json</c> — the one place they live. This is the
/// single code path behind <c>openmono config set llm.*</c> and the
/// <c>openmono config backends</c> subcommands; the bash CLI implements the same rules.
///
/// <para>
/// When no default backend exists yet one is created and flagged: <c>local</c> for a loopback
/// endpoint, else <c>relay-&lt;port&gt;</c> (never a backend literally named <c>default</c>).
/// </para>
///
/// <para>
/// <see cref="SyncCompatMirror"/> keeps a copy of the endpoint and model in <c>settings.json</c>
/// and of the key under the legacy <c>default</c> secret, so agent images that predate this
/// layout and share the data directory keep working. Nothing in this code reads the mirror
/// back as the source of truth.
/// </para>
/// </summary>
public static class DefaultBackendStore
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public sealed record ApplyResult(string Name, bool Created, string BackendsFile);

    public static string BackendsPath(string dataDir) => Path.Combine(dataDir, "backends.json");

    /// <summary>
    /// Name of the default backend in a parsed backends.json: the entry flagged
    /// <c>"default": true</c>, else the legacy <c>_default_backend</c> pointer, else the only
    /// entry; null when none of those names one.
    /// </summary>
    public static string? FindDefaultName(JsonObject root)
    {
        var entries = root.Where(kv => kv.Value is JsonObject).Select(kv => kv.Key).ToList();
        foreach (var n in entries)
            if (root[n] is JsonObject o && o["default"] is JsonValue v && v.TryGetValue<bool>(out var b) && b)
                return n;
        if (root["_default_backend"] is JsonValue p && p.TryGetValue<string>(out var ptr) && !string.IsNullOrWhiteSpace(ptr))
        {
            var hit = entries.FirstOrDefault(n => n.Equals(ptr, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return entries.Count == 1 ? entries[0] : null;
    }

    /// <summary>Name for a backend created from a bare endpoint: <c>local</c> or <c>relay-&lt;port&gt;</c>.</summary>
    public static string NameFor(string endpoint, JsonObject? existing = null)
    {
        string baseName;
        if (LoopbackAlias.IsLoopbackEndpoint(endpoint))
            baseName = "local";
        else if (Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && !u.IsDefaultPort)
            baseName = $"relay-{u.Port}";
        else
            baseName = "relay";
        var name = baseName;
        for (var i = 2; existing is not null && existing.ContainsKey(name); i++)
            name = $"{baseName}-{i}";
        return name;
    }

    /// <summary>
    /// Applies <paramref name="edit"/> to the default backend (creating and flagging one when there
    /// is none), through <see cref="BackendConfigWriter"/>.
    /// </summary>
    public static ApplyResult Apply(string dataDir, BackendConfigWriter.Edit edit, string? endpointForNew = null)
    {
        var file = BackendsPath(dataDir);
        var root = LoadRoot(file);
        var name = FindDefaultName(root);
        var created = false;

        if (name is null)
        {
            var endpoint = endpointForNew ?? LegacySettingsEndpoint(dataDir) ?? new LlmConfig().Endpoint;
            name = NameFor(endpoint, root);
            BackendConfigWriter.Add(file, name, endpoint, null, null, "openai-compat",
                LoopbackAlias.IsLoopbackEndpoint(endpoint), null);
            created = true;
            root = LoadRoot(file);
        }

        // Pin an implicit default (single entry / legacy pointer) as an explicit flag.
        if (created || !IsFlagged(root, name) || Str(root, "_default_backend") != name)
            BackendConfigWriter.SetDefault(file, name);
        if (!edit.IsEmpty) BackendConfigWriter.Update(file, name, edit);
        return new ApplyResult(name, created, file);
    }

    private static bool IsFlagged(JsonObject root, string name)
        => root[name] is JsonObject o && o["default"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static ApplyResult SetEndpoint(string dataDir, string endpoint)
    {
        var current = FindDefaultName(LoadRoot(BackendsPath(dataDir)));
        var wasLocal = current is not null
            && LoopbackAlias.IsLoopbackEndpoint(DefaultBackendOverlay.Read(dataDir)?.Endpoint);
        var isLocal = LoopbackAlias.IsLoopbackEndpoint(endpoint);
        return Apply(dataDir, new BackendConfigWriter.Edit
        {
            Endpoint = endpoint,
            IsLocal = isLocal,
            // Pointing a managed local server at another machine ends its managed status.
            Managed = !isLocal && wasLocal ? "" : null,
        }, endpoint);
    }

    public static ApplyResult SetModel(string dataDir, string model)
        => Apply(dataDir, new BackendConfigWriter.Edit { Model = model });

    /// <summary>Sets the context cap (tokens); 0 or negative removes it.</summary>
    public static ApplyResult SetContextSize(string dataDir, int tokens)
        => Apply(dataDir, new BackendConfigWriter.Edit { ContextSize = Math.Max(tokens, 0) });

    /// <summary>
    /// Stores the default backend's key in backend-secrets.json (an empty value clears it).
    /// Secrets are written before the definitions file, and a plaintext copy left in
    /// settings.json (<c>llm.api_key</c>) is removed once the key is stored.
    /// </summary>
    public static ApplyResult SetKey(string dataDir, string key)
    {
        var result = Apply(dataDir, new BackendConfigWriter.Edit { Key = key });
        StripLegacySettingsKey(dataDir);
        return result;
    }

    /// <summary>
    /// Makes <paramref name="name"/> the default backend. False when it does not exist.
    /// </summary>
    public static bool SetDefault(string dataDir, string name)
        => BackendConfigWriter.SetDefault(BackendsPath(dataDir), name);

    /// <summary>Marks <paramref name="name"/> as the only default (flag plus legacy pointer).</summary>
    public static void FlagDefault(JsonObject root, string name)
    {
        foreach (var (k, v) in root.ToList())
            if (v is JsonObject o && o.ContainsKey("default") && !k.Equals(name, StringComparison.Ordinal))
                o["default"] = false;
        ((JsonObject)root[name]!)["default"] = true;
        root["_default_backend"] = name;
    }

    /// <summary>
    /// Before a backend is added to an install that has not been migrated: when settings.json
    /// still holds the only endpoint and no backend is the default, record it as one, so
    /// adding another backend never silently replaces it as the default.
    /// </summary>
    public static void EnsureDefaultFromLegacySettings(string dataDir)
    {
        var root = LoadRoot(BackendsPath(dataDir));
        if (FindDefaultName(root) is not null || LegacySettingsEndpoint(dataDir) is null) return;
        var legacyKey = DefaultBackendOverlay.ReadSecret(dataDir, "default");
        var r = Apply(dataDir, new BackendConfigWriter.Edit());
        if (legacyKey is not null && DefaultBackendOverlay.ReadSecret(dataDir, r.Name) is null)
            BackendSecretsFile.Set(Path.Combine(dataDir, BackendSecretsFile.FileName), r.Name, legacyKey);
    }

    /// <summary>
    /// Records the inference server this machine runs as a managed backend (<c>managed: "local"</c>).
    /// Idempotent. A key is only written when one is supplied, so re-running an installer never
    /// rotates it. <paramref name="makeDefault"/>: <c>auto</c> makes it the default only when there
    /// is no default yet or the current default is a managed local server (never takes the default
    /// from a relay the user chose), <c>yes</c> always, <c>no</c> never.
    /// </summary>
    public static (ApplyResult Result, string? Error) EnsureManaged(
        string dataDir, string preferredName, string endpoint, string? model, int? contextSize,
        string? key, string makeDefault = "auto")
    {
        var file = BackendsPath(dataDir);
        var root = LoadRoot(file);
        var current = FindDefaultName(root); // before the entry is added: an implicit single entry counts

        // Which entry is this machine's server? The named one when it is a local server; else the
        // one already flagged managed (its port may have changed); else a local entry at this very
        // endpoint (a server somebody added by hand); else a new entry. The seeded "default" is never
        // adopted by endpoint — it is folded in below.
        bool IsManaged(JsonObject o) => string.Equals(Str(o, "managed"), BackendDefinition.ManagedLocal, StringComparison.OrdinalIgnoreCase);
        var others = root.Where(kv => kv.Value is JsonObject && !kv.Key.Equals("default", StringComparison.OrdinalIgnoreCase)
                                       && !kv.Key.Equals(preferredName, StringComparison.Ordinal))
                         .Select(kv => (kv.Key, Entry: (JsonObject)kv.Value!)).ToList();
        string name;
        if (root[preferredName] is JsonObject named
            && (IsManaged(named) || LoopbackAlias.IsLoopbackEndpoint(Str(named, "endpoint"))))
            name = preferredName;
        else if (others.FirstOrDefault(o => IsManaged(o.Entry)).Key is { } managedName)
            name = managedName;
        else if (others.FirstOrDefault(o => LoopbackAlias.IsLoopbackEndpoint(Str(o.Entry, "endpoint"))
                                            && SameEndpoint(Str(o.Entry, "endpoint"), endpoint)).Key is { } sameName)
            name = sameName;
        else if (root[preferredName] is JsonObject)
            return (new ApplyResult(preferredName, false, file),
                    $"backend '{preferredName}' exists and is not a local server; pick another --name");
        else
            name = preferredName;
        var created = root[name] is not JsonObject;

        var entry = root[name] as JsonObject ?? new JsonObject();
        root[name] = entry;
        entry["name"] = name;
        entry["endpoint"] = endpoint;
        entry["provider_type"] = Str(entry, "provider_type") ?? "openai-compat";
        entry["is_local"] = true;
        entry["managed"] = BackendDefinition.ManagedLocal;
        if (!string.IsNullOrEmpty(model)) entry["default_model"] = model;
        if (contextSize is > 0) entry["context_size"] = contextSize;
        entry.Remove("api_key");

        // The seeded backend literally named "default" that points at this very server IS this
        // server: fold it in (model, cap, nickname, gateway, key) and let the managed entry take over.
        if (!name.Equals("default", StringComparison.OrdinalIgnoreCase)
            && root["default"] is JsonObject seeded
            && string.Equals(Str(seeded, "endpoint")?.Trim().TrimEnd('/'), endpoint.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            foreach (var f in new[] { "default_model", "context_size", "nickname", "web_gateway" })
                if (entry[f] is null && seeded[f] is not null) entry[f] = seeded[f]!.DeepClone();
            var secretsFile = Path.Combine(dataDir, BackendSecretsFile.FileName);
            var all = BackendSecretsFile.Load(secretsFile);
            if (string.IsNullOrEmpty(key) && !all.ContainsKey(name) && all.TryGetValue("default", out var seededKey))
                BackendSecretsFile.Set(secretsFile, name, seededKey);
            if (current is not null && current.Equals("default", StringComparison.OrdinalIgnoreCase)) current = name;
            root.Remove("default");
        }

        if (!string.IsNullOrEmpty(key))
            BackendSecretsFile.Set(Path.Combine(dataDir, BackendSecretsFile.FileName), name, key);

        var take = makeDefault switch
        {
            "yes" => true,
            "no" => false,
            _ => current is null
                 || current.Equals(name, StringComparison.Ordinal)
                 || (root[current] is JsonObject c
                     && string.Equals(Str(c, "managed"), BackendDefinition.ManagedLocal, StringComparison.OrdinalIgnoreCase)),
        };
        if (take) FlagDefault(root, name);
        else if (current is not null) FlagDefault(root, current); // keep the user's default explicit

        Directory.CreateDirectory(dataDir);
        BackendConfigWriter.WriteAtomic(file, root.ToJsonString(Indented));
        SyncCompatMirror(dataDir);
        return (new ApplyResult(name, created, file), null);
    }

    /// <summary>
    /// Keeps the settings.json endpoint/model and the legacy <c>default</c> secret equal to the
    /// default backend, for agent images that read those. Writes only on a difference; never
    /// throws (the backends file is already the truth).
    /// </summary>
    public static void SyncCompatMirror(string dataDir)
    {
        try
        {
            var conn = DefaultBackendOverlay.Read(dataDir);
            if (conn is null) return;

            var settingsPath = Path.Combine(dataDir, "settings.json");
            JsonObject settings;
            if (File.Exists(settingsPath))
            {
                if (JsonNode.Parse(File.ReadAllText(settingsPath)) is not JsonObject s) return;
                settings = s;
            }
            else settings = new JsonObject();

            var llm = settings["llm"] as JsonObject ?? new JsonObject();
            var changed = false;
            if (Str(llm, "endpoint") != conn.Endpoint) { llm["endpoint"] = conn.Endpoint; changed = true; }
            if (!string.IsNullOrEmpty(conn.Model) && Str(llm, "model") != conn.Model) { llm["model"] = conn.Model; changed = true; }
            if (changed)
            {
                settings["llm"] = llm;
                Directory.CreateDirectory(dataDir);
                ConfigStore.WriteAtomicPrivate(settingsPath, settings.ToJsonString(Indented));
            }

            // The legacy secret only stands in for the default backend while no entry of
            // that name exists; a real entry called "default" owns its own key.
            var root = LoadRoot(BackendsPath(dataDir));
            if (!conn.Name.Equals("default", StringComparison.OrdinalIgnoreCase)
                && !root.Any(kv => kv.Key.Equals("default", StringComparison.OrdinalIgnoreCase) && kv.Value is JsonObject))
            {
                var secretsPath = Path.Combine(dataDir, BackendSecretsFile.FileName);
                var current = BackendSecretsFile.Load(secretsPath).GetValueOrDefault("default");
                if (!string.Equals(current, conn.ApiKey, StringComparison.Ordinal))
                    BackendSecretsFile.Set(secretsPath, "default", conn.ApiKey);
            }
        }
        catch (Exception)
        {
            // Best effort by design.
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static JsonObject LoadRoot(string file)
    {
        if (!File.Exists(file)) return new JsonObject();
        return JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new JsonObject();
    }

    private static string? LegacySettingsEndpoint(string dataDir)
    {
        try
        {
            var p = Path.Combine(dataDir, "settings.json");
            if (!File.Exists(p)) return null;
            var e = (JsonNode.Parse(File.ReadAllText(p)) as JsonObject)?["llm"] is JsonObject l ? Str(l, "endpoint") : null;
            return string.IsNullOrWhiteSpace(e) ? null : e;
        }
        catch (Exception) { return null; }
    }

    private static void StripLegacySettingsKey(string dataDir)
    {
        var p = Path.Combine(dataDir, "settings.json");
        if (!File.Exists(p)) return;
        if (JsonNode.Parse(File.ReadAllText(p)) is JsonObject root && root["llm"] is JsonObject llm && llm.Remove("api_key"))
            ConfigStore.WriteAtomicPrivate(p, root.ToJsonString(Indented));
    }

    private static bool SameEndpoint(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
           && string.Equals(a!.Trim().TrimEnd('/'), b!.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
