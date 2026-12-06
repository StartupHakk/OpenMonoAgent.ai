using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// One-time, idempotent move of an existing install to the unified layout: the default
/// backend in backends.json (plus its key in backend-secrets.json) is the single record of the
/// default model's endpoint, model, context cap and key.
///
/// <list type="bullet">
/// <item>The seeded backend literally named <c>default</c> goes away: it is merged into the
/// backend that already points at the same endpoint, or renamed (<c>local</c> / <c>relay-&lt;port&gt;</c>).
/// Its key, web-gateway key, model, nickname and context cap move with it; nothing is lost.</item>
/// <item>An install whose only record is settings.json (<c>llm.endpoint</c>) gets that backend created.</item>
/// <item>The default is an explicit <c>"default": true</c> flag.</item>
/// <item>The global <c>llm.context_size</c> becomes a per-backend cap on each backend lacking one
/// (the old global cap applied to every backend; this keeps that behavior).</item>
/// <item>settings.json keeps a mirror of endpoint and model for older agent images.</item>
/// </list>
///
/// Safety: a plan is computed in memory first; nothing is written when it is empty (re-runs are
/// no-ops and make no backup). Otherwise the three files are copied to
/// <c>backups/unified-config-&lt;time&gt;/</c> (0700/0600), then written secrets first, backends,
/// settings. Any failure restores the backup. The journal (kept next to the backup) lists
/// actions by backend name only — never keys, endpoints or other values.
/// </summary>
public static class UnifiedConfigMigration
{
    public enum Outcome { NothingToDo, Migrated, DryRun, RolledBack, Failed, Busy }

    public sealed record Result(Outcome Outcome, IReadOnlyList<string> Journal, string? BackupDir);

    private static readonly string[] FileNames = ["backends.json", BackendSecretsFile.FileName, "settings.json"];
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string BackupsRoot(string dataDir) => Path.Combine(dataDir, "backups");

    public static Result Run(string dataDir, bool dryRun = false, Action<string>? warn = null)
    {
        FileStream? gate = null;
        try
        {
            Directory.CreateDirectory(dataDir);
            try
            {
                gate = new FileStream(Path.Combine(dataDir, ".config-migration.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return new Result(Outcome.Busy, ["another process is migrating the configuration"], null);
            }

            var plan = Plan(dataDir, warn);
            if (plan is null) return new Result(Outcome.Failed, ["could not read the configuration files"], null);
            if (plan.Journal.Count == 0) return new Result(Outcome.NothingToDo, [], null);
            if (dryRun) return new Result(Outcome.DryRun, plan.Journal, null);

            var backup = Backup(dataDir, plan.Journal);
            try
            {
                Apply(dataDir, plan);
                Verify(dataDir, plan);
            }
            catch (Exception ex)
            {
                Restore(dataDir, backup);
                // Type name only: a parser message could quote part of a file.
                warn?.Invoke($"Configuration migration failed ({ex.GetType().Name}); the previous files were restored from {backup}.");
                return new Result(Outcome.Failed, plan.Journal, backup);
            }
            Log.Info($"Configuration migrated to the unified backend layout ({plan.Journal.Count} change(s)); backup: {backup}");
            return new Result(Outcome.Migrated, plan.Journal, backup);
        }
        catch (Exception ex)
        {
            warn?.Invoke($"Configuration migration skipped ({ex.GetType().Name}).");
            return new Result(Outcome.Failed, [], null);
        }
        finally
        {
            gate?.Dispose();
        }
    }

    /// <summary>Restores the files from a backup (the newest one when no name is given).</summary>
    public static Result Rollback(string dataDir, string? backupName = null)
    {
        var root = BackupsRoot(dataDir);
        string? dir = null;
        if (backupName is not null)
            dir = Path.Combine(root, Path.GetFileName(backupName)); // a name, never a path
        else if (Directory.Exists(root))
            dir = Directory.GetDirectories(root, "unified-config-*").OrderBy(d => d, StringComparer.Ordinal).LastOrDefault();
        if (dir is null || !Directory.Exists(dir))
            return new Result(Outcome.Failed, ["no migration backup found"], null);
        Restore(dataDir, dir);
        return new Result(Outcome.RolledBack, [$"restored the configuration files from {Path.GetFileName(dir)}"], dir);
    }

    // ── plan ─────────────────────────────────────────────────────────────────

    private sealed class PlanState
    {
        public required JsonObject Backends { get; init; }
        public required Dictionary<string, string> Secrets { get; init; }
        public bool BackendsChanged { get; set; }
        public bool SecretsChanged { get; set; }
        public List<string> Journal { get; } = [];
    }

    private static PlanState? Plan(string dataDir, Action<string>? warn)
    {
        var secretsPath = Path.Combine(dataDir, BackendSecretsFile.FileName);
        if (!BackendSecretsFile.TryLoad(secretsPath, out var secrets))
        {
            warn?.Invoke($"Configuration migration skipped: {secretsPath} could not be read.");
            return null;
        }

        JsonObject backends;
        var backendsPath = DefaultBackendStore.BackendsPath(dataDir);
        try
        {
            backends = File.Exists(backendsPath)
                ? JsonNode.Parse(File.ReadAllText(backendsPath)) as JsonObject ?? throw new JsonException()
                : new JsonObject();
        }
        catch (JsonException)
        {
            warn?.Invoke($"Configuration migration skipped: {backendsPath} is not valid JSON.");
            return null;
        }

        var (sEndpoint, sModel, sCtx, sPort) = ReadLegacySettings(dataDir);
        var p = new PlanState { Backends = backends, Secrets = secrets };

        var names = () => backends.Where(kv => kv.Value is JsonObject).Select(kv => kv.Key).ToList();
        var bogusKey = names().FirstOrDefault(n => n.Equals("default", StringComparison.OrdinalIgnoreCase));
        var current = DefaultBackendStore.FindDefaultName(backends);
        // The registry's own rule: with several entries and no marker, "default" is the default.
        var effective = current ?? bogusKey;

        if (bogusKey is not null)
        {
            var bogus = (JsonObject)backends[bogusKey]!;
            var ep = Str(bogus, "endpoint");
            if (string.IsNullOrWhiteSpace(ep)) ep = sEndpoint;
            var active = string.Equals(effective, bogusKey, StringComparison.Ordinal);
            var target = names().FirstOrDefault(n => n != bogusKey && SameEndpoint(Str((JsonObject)backends[n]!, "endpoint"), ep));

            if (target is not null)
            {
                var t = (JsonObject)backends[target]!;
                foreach (var f in new[] { "default_model", "context_size", "nickname", "web_gateway" })
                    if (t[f] is null && bogus[f] is not null) t[f] = bogus[f]!.DeepClone();
                MoveSecret(p, bogusKey, target, keepSource: true);
                MoveSecret(p, BackendSecretsFile.WebGatewayKeyName(bogusKey), BackendSecretsFile.WebGatewayKeyName(target), keepSource: false);
                backends.Remove(bogusKey);
                if (active) DefaultBackendStore.FlagDefault(backends, target);
                p.Journal.Add($"merged the seeded backend '{bogusKey}' into '{target}' (same endpoint)");
            }
            else
            {
                var newName = DefaultBackendStore.NameFor(ep ?? "", backends);
                var copy = (JsonObject)bogus.DeepClone();
                copy["name"] = newName;
                if (!string.IsNullOrWhiteSpace(ep)) copy["endpoint"] = ep;
                // The seeded entry was always marked local, whatever its endpoint.
                copy["is_local"] = LoopbackAlias.IsLoopbackEndpoint(ep);
                if (!(bool)copy["is_local"]!.GetValue<bool>()) copy.Remove("managed");
                backends.Remove(bogusKey);
                backends[newName] = copy;
                MoveSecret(p, bogusKey, newName, keepSource: true);
                MoveSecret(p, BackendSecretsFile.WebGatewayKeyName(bogusKey), BackendSecretsFile.WebGatewayKeyName(newName), keepSource: false);
                if (active) DefaultBackendStore.FlagDefault(backends, newName);
                else copy["default"] = false;
                p.Journal.Add($"renamed the seeded backend '{bogusKey}' to '{newName}'");
            }
            p.BackendsChanged = true;
        }
        else if (current is null && !string.IsNullOrWhiteSpace(sEndpoint))
        {
            // Only settings.json described the default: record it.
            var target = names().FirstOrDefault(n => SameEndpoint(Str((JsonObject)backends[n]!, "endpoint"), sEndpoint));
            if (target is null)
            {
                target = DefaultBackendStore.NameFor(sEndpoint!, backends);
                var e = new JsonObject
                {
                    ["name"] = target,
                    ["endpoint"] = sEndpoint,
                    ["provider_type"] = "openai-compat",
                    ["is_local"] = LoopbackAlias.IsLoopbackEndpoint(sEndpoint),
                };
                if (!string.IsNullOrWhiteSpace(sModel)) e["default_model"] = sModel;
                backends[target] = e;
                MoveSecret(p, "default", target, keepSource: true);
                p.Journal.Add($"created the default backend '{target}' from settings.json");
            }
            else
            {
                p.Journal.Add($"marked '{target}' as the default backend (it matches settings.json)");
            }
            DefaultBackendStore.FlagDefault(backends, target);
            p.BackendsChanged = true;
        }
        else if (current is not null && !IsFlagged(backends, current))
        {
            DefaultBackendStore.FlagDefault(backends, current);
            p.Journal.Add($"marked '{current}' as the default backend explicitly");
            p.BackendsChanged = true;
        }

        // The installers record the local inference server's port in settings.json
        // (inference.port). The loopback backend on that port is the server this machine runs: flag
        // it managed so the installers and 'openmono start' keep its endpoint, model and key in step.
        if (sPort is { } infPort
            && !names().Any(n => IsManagedEntry((JsonObject)backends[n]!)))
        {
            var local = names().FirstOrDefault(n =>
                Str((JsonObject)backends[n]!, "endpoint") is { } e
                && LoopbackAlias.IsLoopbackEndpoint(e)
                && Uri.TryCreate(e, UriKind.Absolute, out var u) && u.Port == infPort);
            if (local is not null)
            {
                var e = (JsonObject)backends[local]!;
                e["managed"] = BackendDefinition.ManagedLocal;
                e["is_local"] = true;
                p.BackendsChanged = true;
                p.Journal.Add($"marked '{local}' as the managed local server (it serves inference.port)");
            }
        }

        // settings.json used to decide the endpoint of the process-wide client while the registry
        // used the flagged default; when they disagree the default backend wins from now on.
        if (!string.IsNullOrWhiteSpace(sEndpoint)
            && DefaultBackendStore.FindDefaultName(backends) is { } finalDefault
            && backends[finalDefault] is JsonObject fd
            && !SameEndpoint(Str(fd, "endpoint"), sEndpoint))
        {
            var was = names().FirstOrDefault(n => SameEndpoint(Str((JsonObject)backends[n]!, "endpoint"), sEndpoint));
            p.Journal.Add(was is null
                ? $"the default backend '{finalDefault}' now takes precedence over the llm.endpoint in settings.json"
                : $"the default backend '{finalDefault}' now takes precedence over the llm.endpoint in settings.json (which pointed at '{was}')");
        }

        // The old global context cap applied to every backend: keep that as a per-backend cap.
        if (sCtx is { } cap && cap != new LlmConfig().ContextSize)
        {
            var count = 0;
            foreach (var n in names())
            {
                var e = (JsonObject)backends[n]!;
                if (e["context_size"] is null) { e["context_size"] = cap; count++; }
            }
            if (count > 0)
            {
                p.Journal.Add($"copied the global context cap to {count} backend(s) without one");
                p.BackendsChanged = true;
            }
        }
        return p;
    }

    private static bool IsManagedEntry(JsonObject o)
        => string.Equals(Str(o, "managed"), BackendDefinition.ManagedLocal, StringComparison.OrdinalIgnoreCase);

    private static bool IsFlagged(JsonObject root, string name)
        => root[name] is JsonObject o && o["default"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Copies a secret to another name when that name has none; drops the source unless kept.</summary>
    private static void MoveSecret(PlanState p, string from, string to, bool keepSource)
    {
        if (!p.Secrets.TryGetValue(from, out var value) || string.IsNullOrEmpty(value)) return;
        if (!p.Secrets.TryGetValue(to, out var existing) || string.IsNullOrEmpty(existing))
        {
            p.Secrets[to] = value;
            p.SecretsChanged = true;
            p.Journal.Add($"copied the key of '{from}' to '{to}'");
        }
        else if (!string.Equals(existing, value, StringComparison.Ordinal))
        {
            p.Journal.Add($"kept the existing key of '{to}' (it differs from the key of '{from}')");
        }
        if (!keepSource && p.Secrets.Remove(from)) p.SecretsChanged = true;
    }

    private static (string? Endpoint, string? Model, int? Ctx, int? InferencePort) ReadLegacySettings(string dataDir)
    {
        try
        {
            var path = Path.Combine(dataDir, "settings.json");
            if (!File.Exists(path)) return (null, null, null, null);
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
                return (null, null, null, null);
            int? infPort = root["inference"] is JsonObject inf && inf["port"] is JsonValue pv && pv.TryGetValue<int>(out var pi) && pi > 0 ? pi : null;
            if (root["llm"] is not JsonObject llm) return (null, null, null, infPort);
            int? ctx = null;
            if (llm["context_size"] is JsonValue c)
            {
                if (c.TryGetValue<int>(out var i) && i > 0) ctx = i;
                else if (c.TryGetValue<long>(out var l) && l is > 0 and <= int.MaxValue) ctx = (int)l;
            }
            return (Str(llm, "endpoint") is { Length: > 0 } e ? e : null, Str(llm, "model"), ctx, infPort);
        }
        catch (Exception)
        {
            return (null, null, null, null);
        }
    }

    private static bool SameEndpoint(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
           && string.Equals(a!.Trim().TrimEnd('/'), b!.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ── apply / backup / restore ─────────────────────────────────────────────

    private static void Apply(string dataDir, PlanState p)
    {
        if (p.SecretsChanged)
            BackendSecretsFile.Update(Path.Combine(dataDir, BackendSecretsFile.FileName), all =>
            {
                all.Clear();
                foreach (var kv in p.Secrets) all[kv.Key] = kv.Value;
            });
        if (p.BackendsChanged)
            ConfigStore.WriteAtomicPrivate(DefaultBackendStore.BackendsPath(dataDir), p.Backends.ToJsonString(Indented));
        DefaultBackendStore.SyncCompatMirror(dataDir);
    }

    private static void Verify(string dataDir, PlanState p)
    {
        if (p.Backends.Any(kv => kv.Value is JsonObject) && DefaultBackendOverlay.Read(dataDir) is null)
            throw new InvalidOperationException("no default backend after migration");
        foreach (var f in FileNames.Take(2))
        {
            var path = Path.Combine(dataDir, f);
            if (File.Exists(path)) using (JsonDocument.Parse(File.ReadAllText(path))) { }
        }
    }

    private static string Backup(string dataDir, IReadOnlyList<string> journal)
    {
        var root = BackupsRoot(dataDir);
        var dir = Path.Combine(root, $"unified-config-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}");
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var existed = new JsonObject();
        foreach (var f in FileNames)
        {
            var src = Path.Combine(dataDir, f);
            existed[f] = File.Exists(src);
            if (File.Exists(src)) ConfigStore.WriteAtomicPrivate(Path.Combine(dir, f), File.ReadAllText(src));
        }
        ConfigStore.WriteAtomicPrivate(Path.Combine(dir, "manifest.json"), existed.ToJsonString(Indented));
        ConfigStore.WriteAtomicPrivate(Path.Combine(dir, "journal.txt"), string.Join('\n', journal) + "\n");
        return dir;
    }

    private static void Restore(string dataDir, string backupDir)
    {
        JsonObject? existed = null;
        var manifest = Path.Combine(backupDir, "manifest.json");
        if (File.Exists(manifest)) existed = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
        foreach (var f in FileNames)
        {
            var src = Path.Combine(backupDir, f);
            var dst = Path.Combine(dataDir, f);
            if (File.Exists(src)) ConfigStore.WriteAtomicPrivate(dst, File.ReadAllText(src));
            else if (existed?[f] is JsonValue v && v.TryGetValue<bool>(out var had) && !had && File.Exists(dst))
                File.Delete(dst);
        }
    }
}
