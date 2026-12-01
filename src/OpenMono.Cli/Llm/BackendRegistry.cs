using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// In-memory registry of configured inference backends and their API keys.
///
/// <para>
/// <c>Backends</c> are persisted to <c>~/.openmono/backends.json</c>. <c>Keys</c> live in a
/// <see cref="ConcurrentDictionary{TKey, TValue}"/> and are re-supplied at runtime via
/// <c>/models</c>, the ACP <c>POST /api/v1/backends</c> / <c>POST /api/v1/sessions/{id}/backend</c>
/// endpoints, or the <c>OPENMONO_API_KEY</c> env var. A key may also be persisted to
/// <c>backends.json</c> (0600) via <c>openmono config backends add --key</c> /
/// <c>set-key</c> or when the ACP endpoints save the registry — that makes a non-local
/// backend usable across restarts without re-entering the key.
/// </para>
/// </summary>
public sealed class BackendRegistry : IDisposable
{
    private readonly ConcurrentDictionary<string, BackendDefinition> _backends =
        new(StringComparer.OrdinalIgnoreCase);

    // Keys are in-memory only. Never serialized, never logged.
    private readonly ConcurrentDictionary<string, string> _keys =
        new(StringComparer.OrdinalIgnoreCase);

    // Host-gateway alias captured by RemapLoopbackEndpoints so ReloadIfChanged can
    // re-apply it to entries that (re)appear from a file reload. Null outside a container.
    private string? _loopbackAlias;

    // File tracked by ReloadIfChanged, plus the LastWriteTime seen on the last read
    // and the entry names that came from it (so in-memory seeds from config/env are
    // never mistaken for deleted file entries).
    private string? _trackedFile;
    private DateTime _trackedMtime;
    private HashSet<string> _fileBackends = new(StringComparer.OrdinalIgnoreCase);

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
    /// Persisted <c>api_key</c> fields (when present) are loaded into the in-memory key store.
    /// </summary>
    public BackendRegistry(BackendDefinition? defaultBackend)
    {
        if (defaultBackend is not null)
            Add(defaultBackend);
    }

    /// <summary>
    /// When running inside a container (signalled by the <c>OPENMONO_HOST_WORKSPACE</c> env var
    /// the launcher sets), loopback endpoints on local backends are unreachable from inside
    /// (the container's own <c>localhost</c> is not the host). Rewrite their host to
    /// <paramref name="hostAlias"/> (the Docker host-gateway address, e.g.
    /// <c>host.docker.internal</c>), keeping port and path. The persisted
    /// <c>backends.json</c> is left untouched.
    /// </summary>
    public void RemapLoopbackEndpoints(string hostAlias)
    {
        foreach (var (name, def) in _backends)
        {
            if (!def.IsLocal) continue;
            if (!Uri.TryCreate(def.Endpoint, UriKind.Absolute, out var uri)) continue;
            if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && uri.Host != "127.0.0.1")
                continue;
            _backends[name] = def with { Endpoint = def.Endpoint.Replace(uri.Host, hostAlias, StringComparison.OrdinalIgnoreCase) };
        }
        _loopbackAlias = hostAlias;
    }

    /// <summary>
    /// Re-reads <paramref name="path"/> when its mtime advanced since the last call,
    /// applying definitions, persisted keys and the default marker WITHOUT clearing the
    /// registry (in-memory-only backends/keys seeded from config or env survive). A file
    /// entry that disappears was deleted on disk, so it is removed here too. Loopback
    /// remap (container) is re-applied to new/changed local endpoints. Best-effort: a
    /// failed reload keeps the current state. First call for a path only records the
    /// mtime — it assumes the caller already loaded the file (see LoadFromFile).
    /// </summary>
    public void ReloadIfChanged(string path)
    {
        try
        {
            if (!File.Exists(path)) { _trackedFile = null; return; }
            if (!string.Equals(_trackedFile, path, StringComparison.Ordinal))
            {
                _trackedFile = path;
                _trackedMtime = default;
            }
            var mtime = File.GetLastWriteTimeUtc(path);
            if (mtime == _trackedMtime) return;
            _trackedMtime = mtime;

            var doc = JsonDocument.Parse(File.ReadAllText(path));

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
                };
                if (string.IsNullOrWhiteSpace(def.Endpoint)) continue;

                // Re-apply the container loopback remap so a fresh read doesn't point
                // local backends back at the (unreachable) container's own loopback.
                if (_loopbackAlias is not null && def.IsLocal
                    && Uri.TryCreate(def.Endpoint, UriKind.Absolute, out var uri)
                    && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1"))
                {
                    def = def with { Endpoint = def.Endpoint.Replace(uri.Host, _loopbackAlias, StringComparison.OrdinalIgnoreCase) };
                }

                Add(def);

                if (prop.Value.TryGetProperty("api_key", out var keyEl)
                    && keyEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(keyEl.GetString()))
                {
                    SetKey(name, keyEl.GetString()!);
                }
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
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: reload of {path} failed: {ex.Message}");
        }
    }

    public void LoadFromFile(string path)
    {
        if (!File.Exists(path)) return;

        string? json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not read {path}: {ex.Message}");
            return;
        }

        try
        {
            var doc = JsonDocument.Parse(json);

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
                };

                Add(def);

                if (prop.Value.TryGetProperty("api_key", out var keyEl)
                    && keyEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(keyEl.GetString()))
                {
                    SetKey(name, keyEl.GetString()!);
                }
            }

            // Per-entry flag takes precedence; fall back to the legacy top-level marker.
            var resolvedDefault = flaggedDefault ?? legacyDefault;
            if (!string.IsNullOrWhiteSpace(resolvedDefault))
            {
                lock (_backends) _defaultName = resolvedDefault!;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"BackendRegistry: could not parse {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the backend definitions to <c>path</c> (0600). Keys currently held in the
    /// in-memory key store are written alongside their backend so a restart does not lose
    /// them (the file is 0600).
    /// </summary>
    public void SaveToFile(string path)
    {
        var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _backends)
            dict[kv.Key] = new BackendEntry(kv.Value, GetKey(kv.Key),
                string.Equals(kv.Key, DefaultName, StringComparison.OrdinalIgnoreCase));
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

        File.WriteAllText(path, json);

        // Set 0600 (owner read/write) via chmod.
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = $"600 \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit();
        }
        catch
        {
            // chmod not available (e.g. Windows) — ignore.
        }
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
            _keys.TryRemove(name, out _);
        lock (_backends)
        {
            if (string.Equals(_defaultName, name, StringComparison.OrdinalIgnoreCase))
                _defaultName = DefaultBackendName;
        }
    }

    public BackendDefinition? Get(string name) => _backends.GetValueOrDefault(name);

    public bool Has(string name) => _backends.ContainsKey(name);

    public IReadOnlyCollection<BackendDefinition> All => _backends.Values.ToList();

    // ── KEY API (persisted to backends.json via SaveToFile) ──────────────────

    public void SetKey(string name, string key) => _keys[name] = key;

    public string? GetKey(string name) => _keys.GetValueOrDefault(name);

    public bool HasKey(string name) => _keys.ContainsKey(name);

    public void RemoveKey(string name) => _keys.TryRemove(name, out _);

    /// <summary>Resolves a backend by name or nickname (case-insensitive).</summary>
    public BackendDefinition? Resolve(string nameOrNickname)
    {
        if (string.IsNullOrWhiteSpace(nameOrNickname)) return null;
        if (_backends.TryGetValue(nameOrNickname, out var direct)) return direct;
        return _backends.Values.FirstOrDefault(b =>
            string.Equals(b.Nickname, nameOrNickname, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _backends.Clear();
        _keys.Clear();
    }

    /// <summary>
    /// Serialization shape for <c>backends.json</c>: the public <see cref="BackendDefinition"/>
    /// fields plus an optional <c>api_key</c> (written only when a key is held in memory).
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
        [System.Text.Json.Serialization.JsonPropertyName("api_key")]
        public string? ApiKey { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("nickname")]
        public string? Nickname { get; init; }

        // Written as true on whichever entry is the registry default; omitted otherwise
        // so the common (non-default) entry shape stays byte-identical to before
        // (nulls are dropped via DefaultIgnoreCondition in SaveToFile).
        [System.Text.Json.Serialization.JsonPropertyName("default")]
        public bool? Default { get; init; }

        public BackendEntry(BackendDefinition def, string? apiKey, bool isDefault)
        {
            Name = def.Name;
            Endpoint = def.Endpoint;
            DefaultModel = def.DefaultModel;
            ProviderType = def.ProviderType;
            IsLocal = def.IsLocal;
            Nickname = def.Nickname;
            ApiKey = apiKey;
            if (isDefault) Default = true;
        }
    }
}
