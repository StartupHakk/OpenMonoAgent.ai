using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// In-memory registry of configured inference backends and their API keys.
///
/// <para>
/// <c>Backends</c> are persisted to <c>~/.openmono/backends.json</c>. <c>Keys</c> live in a
/// <see cref="ConcurrentDictionary{TKey, TValue}"/> and are re-supplied at runtime via
/// <c>/models</c>, the ACP <c>POST /api/v1/backends</c> / <c>POST /api/v1/sessions/{id}/backend</c>
/// endpoints, or the <c>OPENMONO_API_KEY</c> env var. Persisted keys are stored in
/// <c>backend-secrets.json</c> (0600) beside the registry — never in <c>backends.json</c>.
/// A legacy <c>api_key</c> field still present in <c>backends.json</c> is loaded and moved
/// into the secrets file on read so existing installs keep working.
/// </para>
/// </summary>
public sealed class BackendRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, BackendDefinition> _backends =
        new(StringComparer.OrdinalIgnoreCase);

    // Keys are in-memory only. Never serialized, never logged.
    private readonly ConcurrentDictionary<string, string> _keys =
        new(StringComparer.OrdinalIgnoreCase);

    // Names whose in-memory key came from backend-secrets.json. A reload that no
    // longer finds one of them in the file clears it from memory too.
    private readonly ConcurrentDictionary<string, byte> _fileKeys =
        new(StringComparer.OrdinalIgnoreCase);

    // Keys removed in memory since the last save. SaveToFile deletes exactly these
    // from the secrets file and leaves every other entry alone.
    private readonly ConcurrentDictionary<string, byte> _pendingKeyRemovals =
        new(StringComparer.OrdinalIgnoreCase);

    // Serializes ReloadIfChanged against concurrent HTTP callers (GET /backends,
    // GET /models) that read the same dictionary state.
    private readonly object _reloadLock = new();

    // File tracked by ReloadIfChanged, plus the LastWriteTime seen on the last read
    // and the entry names that came from it (so in-memory seeds from config/env are
    // never mistaken for deleted file entries).
    private string? _trackedFile;
    private DateTime _trackedMtime;
    private DateTime _trackedSecretsMtime;
    private long _trackedSize = -1;
    private long _trackedSecretsSize = -1;
    private HashSet<string> _fileBackends = new(StringComparer.OrdinalIgnoreCase);

    // Set when the registry file exists but could not be read/parsed/reloaded. The registry
    // then serves ONLY its in-memory seeded entries (never a stale copy of the file), and
    // the error is surfaced on GET /api/v1/backends and /api/v1/models so the UI can show
    // "check backends.json" instead of silently looking normal. A successful load/reload
    // clears it.
    private string? _registryError;
    private DateTime _registryErrorSince = default;

    /// <summary>Default backend name — the one a session uses when no backend is set.</summary>
    public const string DefaultBackendName = "default";

    private string _defaultName = DefaultBackendName;

    /// <summary>
    /// The registry's default backend — what a brand-new session uses. Seeded to
    /// <see cref="DefaultBackendName"/>; changed via <see cref="SetDefault"/> (the
    /// extension's "default model" control / PUT /api/v1/backends/{name}/default).
    /// </summary>
    public string DefaultName
    {
        get { lock (_backends) return _defaultName; }
    }

    /// <summary>
    /// Non-null when the registry file could not be read/parsed/reloaded — the registry is
    /// serving only its in-memory seeded entries. Names the file and the failure; cleared by
    /// the next successful load or reload. Surfaced as <c>registry_error</c> on the ACP
    /// backends/models endpoints.
    /// </summary>
    public string? RegistryError
    {
        get { lock (_reloadLock) return _registryError; }
    }

    /// <summary>When <see cref="RegistryError"/> was first set (default when null).</summary>
    public DateTime RegistryErrorSince
    {
        get { lock (_reloadLock) return _registryErrorSince; }
    }

    private void SetRegistryError(string message)
    {
        lock (_reloadLock)
        {
            _registryError ??= message;
            if (_registryErrorSince == default) _registryErrorSince = DateTime.UtcNow;
        }
    }

    private void ClearRegistryError()
    {
        lock (_reloadLock)
        {
            _registryError = null;
            _registryErrorSince = default;
        }
    }

    /// <summary>
    /// Points the registry default at <paramref name="name"/> (must exist) and optionally
    /// re-points that backend's default model. Returns the resulting definition.
    /// </summary>
    public BackendDefinition SetDefault(string name, string? model = null)
    {
        lock (_backends)
        {
            var def = _backends.TryGetValue(name, out var d)
                ? d
                : throw new KeyNotFoundException($"Unknown backend '{name}'");
            if (!string.IsNullOrWhiteSpace(model))
            {
                def = def with { DefaultModel = model };
                _backends[name] = def;
            }
            _defaultName = name;
            return def;
        }
    }

    public BackendRegistry() { }

    /// <summary>
    /// Constructor that seeds the registry from a <c>backends.json</c> file (if present)
    /// plus an explicit <c>default</c> definition (endpoint/model from <c>AppConfig.Llm</c>).
    /// Persisted keys (and legacy <c>api_key</c> fields) are loaded into the in-memory key store.
    /// Legacy fields are removed from <c>backends.json</c> and written to the secrets file.
    /// </summary>
    public BackendRegistry(BackendDefinition? defaultBackend)
    {
        if (defaultBackend is not null)
            Add(defaultBackend);
    }

    /// <summary>
    /// Re-reads <paramref name="path"/> when its mtime advanced since the last call,
    /// applying definitions, persisted keys and the default marker WITHOUT clearing the
    /// registry (in-memory-only backends/keys seeded from config or env survive). A file
    /// entry that disappears was deleted on disk, so it is removed here too. Best-effort:
    /// a failed reload keeps the current state. First call for a path only records the
    /// mtime — it assumes the caller already loaded the file (see LoadFromFile).
    /// </summary>
    public bool ReloadIfChanged(string path)
    {
        lock (_reloadLock)
        try
        {
            if (!File.Exists(path)) { _trackedFile = null; return false; }
            if (!string.Equals(_trackedFile, path, StringComparison.Ordinal))
            {
                _trackedFile = path;
                _trackedMtime = default;
                _trackedSecretsMtime = default;
                _trackedSize = -1;
                _trackedSecretsSize = -1;
            }
            var secretsPath = BackendSecretsFile.PathFor(path);
            // mtime AND size: a host-side rewrite seen through a directory mount can keep the
            // same timestamp granularity, and file-change notifications may never arrive.
            var secretsInfo = new FileInfo(secretsPath);
            var info = new FileInfo(path);
            var secretsMtime = secretsInfo.Exists ? secretsInfo.LastWriteTimeUtc : default;
            var secretsSize = secretsInfo.Exists ? secretsInfo.Length : -1;
            var mtime = info.LastWriteTimeUtc;
            var size = info.Length;
            if (mtime == _trackedMtime && size == _trackedSize
                && secretsMtime == _trackedSecretsMtime && secretsSize == _trackedSecretsSize) return false;
            _trackedMtime = mtime;
            _trackedSize = size;
            _trackedSecretsMtime = secretsMtime;
            _trackedSecretsSize = secretsSize;

            var secretsReadable = BackendSecretsFile.TryLoad(secretsPath, out var secrets);
            var hadLegacyKey = false;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));

            string? legacyDefault = null;
            if (doc.RootElement.TryGetProperty("_default_backend", out var defEl)
                && defEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(defEl.GetString()))
            {
                legacyDefault = defEl.GetString();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? flaggedDefault = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(prop.Name)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var name = prop.Name;
                seen.Add(name);

                if (flaggedDefault is null
                    && prop.Value.TryGetProperty("default", out var dEl)
                    && dEl.ValueKind == JsonValueKind.True)
                {
                    flaggedDefault = name;
                }

                var def = new BackendDefinition
                {
                    Name = name,
                    Endpoint = prop.Value.TryGetProperty("endpoint", out var epEl)
                        ? epEl.GetString() ?? ""
                        : "",
                    DefaultModel = prop.Value.TryGetProperty("default_model", out var dmEl)
                        ? dmEl.GetString()
                        : null,
                    ProviderType = prop.Value.TryGetProperty("provider_type", out var ptEl)
                        ? ptEl.GetString() ?? "openai-compat"
                        : "openai-compat",
                    IsLocal = prop.Value.TryGetProperty("is_local", out var ilEl)
                        ? ilEl.GetBoolean()
                        : false,
                    Nickname = prop.Value.TryGetProperty("nickname", out var nEl)
                        ? nEl.GetString()
                        : null,
                    ContextSize = prop.Value.TryGetProperty("context_size", out var csEl)
                        && csEl.ValueKind == JsonValueKind.Number
                        && csEl.TryGetInt32(out var cs) && cs > 0
                        ? cs
                        : null,
                    WebGateway = ReadWebGateway(prop.Value),
                    Managed = prop.Value.TryGetProperty("managed", out var mgEl)
                        && mgEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(mgEl.GetString())
                        ? mgEl.GetString()
                        : null,
                };

                // Capture a legacy key even when the entry is skipped, so a later
                // strip cannot drop a secret that never made it into the registry.
                // The secrets file wins over a legacy field for the same name.
                if (prop.Value.TryGetProperty("api_key", out var keyEl)
                    && keyEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(keyEl.GetString()))
                {
                    secrets.TryAdd(name, keyEl.GetString()!);
                    hadLegacyKey = true;
                }

                if (string.IsNullOrWhiteSpace(def.Endpoint)) continue;

                Add(def);
            }

            // Entries that came from the file before but are gone now were deleted
            // externally (e.g. the config command's remove path) — drop them.
            // Entries that were only ever in memory (seeded from config/env) survive.
            foreach (var name in _fileBackends)
                if (!seen.Contains(name)) Remove(name);
            _fileBackends = seen;

            var resolvedDefault = flaggedDefault ?? legacyDefault;
            if (!string.IsNullOrWhiteSpace(resolvedDefault)
                && _backends.TryGetValue(resolvedDefault!, out _))
            {
                lock (_backends) _defaultName = resolvedDefault!;
            }

            ApplyLoadedKeys(path, secrets, hadLegacyKey, secretsReadable, clearMissing: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: reload of {path} failed: {ex.Message}");
            SetRegistryError($"reload of {path} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Re-reads the file this registry was loaded from (or last reloaded) when it, or its
    /// secrets file, changed on disk since — e.g. <c>openmono config backends set</c> ran
    /// in another process. A no-op for registries that never came from a file.
    /// </summary>
    public void RefreshFromDisk()
    {
        var path = _trackedFile;
        if (path is not null) ReloadIfChanged(path);
    }

    public void LoadFromFile(string path)
    {
        if (!File.Exists(path)) return;
        var loadedMtime = File.GetLastWriteTimeUtc(path);
        var loadedSecretsPath = BackendSecretsFile.PathFor(path);
        var loadedSecretsMtime = File.Exists(loadedSecretsPath) ? File.GetLastWriteTimeUtc(loadedSecretsPath) : default;
        var loadedSize = new FileInfo(path).Length;
        var loadedSecretsSize = File.Exists(loadedSecretsPath) ? new FileInfo(loadedSecretsPath).Length : -1;
        var loadedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not read {path}: {ex.Message}");
            SetRegistryError($"could not read {path}: {ex.Message}");
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);

            // The modern file shape flags the default backend per-entry with
            // "default": true. A legacy top-level "_default_backend" string is still
            // read for backward compatibility (per-entry flag wins if both present).
            string? legacyDefault = null;
            if (doc.RootElement.TryGetProperty("_default_backend", out var defEl)
                && defEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(defEl.GetString()))
            {
                legacyDefault = defEl.GetString();
            }

            var secretsReadable = BackendSecretsFile.TryLoad(BackendSecretsFile.PathFor(path), out var secrets);
            var hadLegacyKey = false;

            string? flaggedDefault = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var name = prop.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;

                // A top-level object is the registry file shape; skip any non-object
                // entries (e.g. the legacy "_default_backend" string).
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;

                // First entry carrying "default": true is the registry default.
                if (flaggedDefault is null
                    && prop.Value.TryGetProperty("default", out var dEl)
                    && dEl.ValueKind == JsonValueKind.True)
                {
                    flaggedDefault = name;
                }

                var def = new BackendDefinition
                {
                    Name = name,
                    Endpoint = prop.Value.TryGetProperty("endpoint", out var epEl)
                        ? epEl.GetString() ?? ""
                        : throw new JsonException($"'{name}' requires 'endpoint'."),
                    DefaultModel = prop.Value.TryGetProperty("default_model", out var dmEl)
                        ? dmEl.GetString()
                        : null,
                    ProviderType = prop.Value.TryGetProperty("provider_type", out var ptEl)
                        ? ptEl.GetString() ?? "openai-compat"
                        : "openai-compat",
                    IsLocal = prop.Value.TryGetProperty("is_local", out var ilEl)
                        ? ilEl.GetBoolean()
                        : false,
                    Nickname = prop.Value.TryGetProperty("nickname", out var nEl)
                        ? nEl.GetString()
                        : null,
                    ContextSize = prop.Value.TryGetProperty("context_size", out var csEl)
                        && csEl.ValueKind == JsonValueKind.Number
                        && csEl.TryGetInt32(out var cs) && cs > 0
                        ? cs
                        : null,
                    WebGateway = ReadWebGateway(prop.Value),
                    Managed = prop.Value.TryGetProperty("managed", out var mgEl)
                        && mgEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(mgEl.GetString())
                        ? mgEl.GetString()
                        : null,
                };

                Add(def);
                loadedNames.Add(name);

                // The secrets file wins over a legacy field for the same name.
                if (prop.Value.TryGetProperty("api_key", out var keyEl)
                    && keyEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(keyEl.GetString()))
                {
                    secrets.TryAdd(name, keyEl.GetString()!);
                    hadLegacyKey = true;
                }
            }

            // Per-entry flag takes precedence; fall back to the legacy top-level marker.
            var resolvedDefault = flaggedDefault ?? legacyDefault;
            if (!string.IsNullOrWhiteSpace(resolvedDefault))
            {
                lock (_backends) _defaultName = resolvedDefault!;
            }

            ApplyLoadedKeys(path, secrets, hadLegacyKey, secretsReadable, clearMissing: false);

            // Track the file so RefreshFromDisk only re-reads it after an external edit
            // (and in-memory edits to these entries are not reset by an unchanged file).
            lock (_reloadLock)
            {
                _trackedFile = path;
                _trackedMtime = loadedMtime;
                _trackedSecretsMtime = loadedSecretsMtime;
                _trackedSize = loadedSize;
                _trackedSecretsSize = loadedSecretsSize;
                _fileBackends = loadedNames;
            }
            ClearRegistryError();
            Log.Info($"BackendRegistry: loaded {loadedNames.Count} backend(s) from {path}"
                + (string.IsNullOrWhiteSpace(resolvedDefault) ? "" : $" (default: {resolvedDefault})"));
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not parse {path}: {ex.Message}");
            SetRegistryError($"could not parse {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies secrets onto backends that actually loaded. On a reload
    /// (<paramref name="clearMissing"/>), a key that came from the secrets file and is no
    /// longer in it is cleared from memory too. When the registry file still carried
    /// <c>api_key</c> fields, those keys are added to the secrets file (existing entries
    /// win) and only then stripped from <c>backends.json</c>. An unreadable secrets file
    /// is left alone and the legacy fields stay where they are.
    /// </summary>
    private void ApplyLoadedKeys(
        string backendsPath, IReadOnlyDictionary<string, string> secrets, bool hadLegacyKey,
        bool secretsReadable, bool clearMissing)
    {
        foreach (var (name, key) in secrets)
        {
            if (!string.IsNullOrEmpty(key) && KnownKeyName(name) && !_pendingKeyRemovals.ContainsKey(name))
            {
                _keys[name] = key;
                _fileKeys[name] = 0;
            }
        }

        if (clearMissing && secretsReadable)
        {
            foreach (var name in _fileKeys.Keys.ToList())
            {
                if (secrets.ContainsKey(name)) continue;
                _keys.TryRemove(name, out _);
                _fileKeys.TryRemove(name, out _);
            }
        }

        if (!hadLegacyKey)
            return;

        if (!secretsReadable)
        {
            Log.Warn($"BackendRegistry: api_key fields stay in {backendsPath} because the secrets file could not be read.");
            return;
        }

        try
        {
            BackendSecretsFile.Update(BackendSecretsFile.PathFor(backendsPath), current =>
            {
                foreach (var (name, key) in secrets)
                    current.TryAdd(name, key);
            });
            BackendSecretsFile.StripFromBackendsFile(backendsPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not move API keys out of {backendsPath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes keys to the sibling secrets file, then backend definitions to <c>path</c>
    /// (0600). <c>backends.json</c> never contains API keys. The secrets file is merged,
    /// not replaced: entries this registry never loaded are kept, and only keys removed
    /// here since the last save are deleted. Throws
    /// <see cref="BackendSecretsUnreadableException"/> (before touching either file)
    /// when the existing secrets file cannot be read.
    /// </summary>
    public void SaveToFile(string path)
    {
        var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _backends)
        {
            dict[kv.Key] = new BackendEntry(kv.Value,
                string.Equals(kv.Key, DefaultName, StringComparison.OrdinalIgnoreCase));
            var key = GetKey(kv.Key);
            if (!string.IsNullOrEmpty(key))
                keys[kv.Key] = key!;
            var gwName = BackendSecretsFile.WebGatewayKeyName(kv.Key);
            var gwKey = GetKey(gwName);
            if (!string.IsNullOrEmpty(gwKey))
                keys[gwName] = gwKey!;
        }
        var globalGw = BackendSecretsFile.WebGatewayKeyName(null);
        if (_keys.TryGetValue(globalGw, out var globalGwKey) && !string.IsNullOrEmpty(globalGwKey))
            keys[globalGw] = globalGwKey;
        // Preserve which backend is the registry default across restarts (legacy marker,
        // kept alongside the per-entry "default": true flag for older readers).
        dict["_default_backend"] = DefaultName;

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        string json = JsonSerializer.Serialize(dict, options);

        var dir = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(dir);

        var removals = _pendingKeyRemovals.Keys.ToList();
        BackendSecretsFile.Update(BackendSecretsFile.PathFor(path), current =>
        {
            foreach (var name in removals)
                if (!keys.ContainsKey(name)) current.Remove(name);
            foreach (var (name, key) in keys)
                current[name] = key;
        });
        foreach (var name in removals)
            _pendingKeyRemovals.TryRemove(name, out _);

        // Same owner-only atomic write as settings.json: unique temp name,
        // 0600 at creation, no external chmod.
        ConfigStore.WriteAtomicPrivate(path, json);
    }

    public void Add(BackendDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Name) || string.IsNullOrWhiteSpace(definition.Endpoint))
            throw new ArgumentException("Backend name and endpoint are required.", nameof(definition));

        _backends[definition.Name] = definition;
    }

    public void Remove(string name)
    {
        if (_backends.TryRemove(name, out _))
        {
            RemoveKey(name);
            if (_keys.ContainsKey(BackendSecretsFile.WebGatewayKeyName(name)))
                RemoveKey(BackendSecretsFile.WebGatewayKeyName(name));
        }
        lock (_backends)
        {
            if (string.Equals(_defaultName, name, StringComparison.OrdinalIgnoreCase))
                _defaultName = DefaultBackendName;
        }
    }

    /// <summary>
    /// "default" is an alias for the default backend. Older code (and older config) refers to
    /// the default connection by that literal name; once a real backend is flagged as the
    /// default there is no entry called "default" any more, so the name resolves to whichever
    /// backend is flagged. An entry that really is named "default" always wins.
    /// </summary>
    private string Canon(string name)
    {
        if (!string.Equals(name, DefaultBackendName, StringComparison.OrdinalIgnoreCase)
            || _backends.ContainsKey(name))
            return name;
        lock (_backends)
        {
            return !string.Equals(_defaultName, DefaultBackendName, StringComparison.OrdinalIgnoreCase)
                   && _backends.ContainsKey(_defaultName)
                ? _defaultName
                : name;
        }
    }

    public BackendDefinition? Get(string name) => _backends.GetValueOrDefault(Canon(name));

    public bool Has(string name) => _backends.ContainsKey(Canon(name));

    public IReadOnlyCollection<BackendDefinition> All => _backends.Values.ToList();

    // ── KEY API (persisted to backend-secrets.json via SaveToFile) ─────────────

    public void SetKey(string name, string key)
    {
        name = Canon(name);
        _keys[name] = key;
        _fileKeys.TryRemove(name, out _);
        _pendingKeyRemovals.TryRemove(name, out _);
    }

    public string? GetKey(string name) => _keys.GetValueOrDefault(Canon(name));

    public bool HasKey(string name) => _keys.ContainsKey(Canon(name));

    /// <summary>Clears the key in memory; the next <see cref="SaveToFile"/> deletes it on disk.</summary>
    public void RemoveKey(string name)
    {
        name = Canon(name);
        _keys.TryRemove(name, out _);
        _fileKeys.TryRemove(name, out _);
        _pendingKeyRemovals[name] = 0;
    }

    // ── WEB GATEWAY KEYS (secrets entries "<name>@web_gateway"; "@web_gateway" = global) ──

    /// <summary>Gateway key for <paramref name="backend"/>'s <c>web_gateway</c>; null backend = the global <c>web.gateway</c> key.</summary>
    public string? GetWebGatewayKey(string? backend)
    {
        var key = GetKey(BackendSecretsFile.WebGatewayKeyName(backend is null ? null : Canon(backend)));
        return string.IsNullOrEmpty(key) ? null : key;
    }

    public bool HasWebGatewayKey(string? backend) => GetWebGatewayKey(backend) is not null;

    /// <summary>Sets (or, with null/empty, clears) a gateway key; persisted by <see cref="SaveToFile"/>.</summary>
    public void SetWebGatewayKey(string? backend, string? key)
    {
        var name = BackendSecretsFile.WebGatewayKeyName(backend is null ? null : Canon(backend));
        if (string.IsNullOrEmpty(key)) RemoveKey(name);
        else SetKey(name, key);
    }

    private bool KnownKeyName(string name)
    {
        if (Has(name)) return true;
        return BackendSecretsFile.IsWebGatewayKeyName(name, out var backend)
            && (backend.Length == 0 || Has(backend));
    }

    private static string? ReadWebGateway(JsonElement entry)
        => entry.TryGetProperty("web_gateway", out var el)
           && el.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    /// <summary>Resolves a backend by name or nickname (case-insensitive).</summary>
    public BackendDefinition? Resolve(string nameOrNickname)
    {
        if (string.IsNullOrWhiteSpace(nameOrNickname)) return null;
        if (_backends.TryGetValue(nameOrNickname, out var direct)) return direct;
        return _backends.Values.FirstOrDefault(b =>
            string.Equals(b.Nickname, nameOrNickname, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Endpoint of the named backend (falling back to the registry default), or null
    /// when neither resolves — used to key per-session capability lookups off the
    /// session's ACTIVE backend rather than the process-wide default endpoint.
    /// </summary>
    public string? ResolveEndpoint(string? backendName)
    {
        var fallback = DefaultName;
        var name = string.IsNullOrWhiteSpace(backendName) ? fallback : backendName;
        var def = _backends.TryGetValue(name, out var d)
            ? d
            : _backends.GetValueOrDefault(fallback);
        return string.IsNullOrWhiteSpace(def?.Endpoint) ? null : def!.Endpoint;
    }

    public void Dispose()
    {
        _backends.Clear();
        _keys.Clear();
        _fileKeys.Clear();
        _pendingKeyRemovals.Clear();
    }

    /// <summary>
    /// Serialization shape for <c>backends.json</c>: the public <see cref="BackendDefinition"/>
    /// fields. API keys are not part of this shape.
    /// </summary>
    private sealed class BackendEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("endpoint")]
        public string? Endpoint { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("default_model")]
        public string? DefaultModel { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("provider_type")]
        public string? ProviderType { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("is_local")]
        public bool? IsLocal { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("nickname")]
        public string? Nickname { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("context_size")]
        public int? ContextSize { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("web_gateway")]
        public string? WebGateway { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("managed")]
        public string? Managed { get; init; }

        // Written as true on whichever entry is the registry default; omitted otherwise
        // so the common (non-default) entry shape stays byte-identical to before
        // (nulls are dropped via DefaultIgnoreCondition in SaveToFile).
        [System.Text.Json.Serialization.JsonPropertyName("default")]
        public bool? Default { get; init; }

        public BackendEntry(BackendDefinition def, bool isDefault)
        {
            Name = def.Name;
            Endpoint = def.Endpoint;
            DefaultModel = def.DefaultModel;
            ProviderType = def.ProviderType;
            IsLocal = def.IsLocal;
            Nickname = def.Nickname;
            ContextSize = def.ContextSize;
            WebGateway = string.IsNullOrWhiteSpace(def.WebGateway) ? null : def.WebGateway;
            Managed = string.IsNullOrWhiteSpace(def.Managed) ? null : def.Managed;
            if (isDefault) Default = true;
        }
    }
}
