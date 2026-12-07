using System.Globalization;
using System.Text;
using OpenMono.Config;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenMono.Llm;

namespace OpenMono.Commands;

/// <summary>
/// Top-level <c>openmono config ...</c> subcommand — non-interactive, exits after running.
///
/// <para>Two surfaces:</para>
/// <list type="bullet">
/// <item><c>openmono config get [key]</c> / <c>openmono config set &lt;key&gt; &lt;value&gt;</c>
/// read/write <c>~/.openmono/settings.json</c> by dotted path (e.g. <c>llm.endpoint</c>,
/// <c>llm.api_key</c>). The file is edited in place with <see cref="JsonNode"/>, so keys
/// that are not modeled in <see cref="OpenMono.Config.AppConfig"/> are preserved untouched.</item>
/// <item><c>openmono config backends list|add|remove|set-key</c> manage
/// <c>~/.openmono/backends.json</c> — the persisted inference backends the ACP server and
/// TUI load at startup. API keys are stored in <c>backend-secrets.json</c> (0600),
/// not in <c>backends.json</c>.</item>
/// </list>
/// </summary>
public static class ConfigCommand
{
    private static readonly string[] SecretKeyFragments = ["api_key", "apikey", "key", "token", "secret"];
    private const string DefaultBackendName = "default";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static (string Output, int Code) Run(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        var rest = args.Length > 1 ? args[1..] : [];

        // `config backend add|remove|default|list|set|set-key`: short form of `config backends`.
        if (cmd == "backend")
        {
            if (rest.Length == 0) return (BackendAliasUsage, 2);
            var mapped = rest[0].ToLowerInvariant() switch
            {
                "add" => "add",
                "remove" or "rm" => "remove",
                "default" => "set-default",
                "list" or "ls" => "list",
                "set" => "set",
                "set-key" => "set-key",
                "help" or "--help" or "-h" => "help",
                _ => null,
            };
            if (mapped is null) return (BackendAliasUsage, 2);
            if (mapped == "help") return (BackendAliasUsage, 0);
            rest = [mapped, .. rest[1..]];
            cmd = "backends";
        }

        // --key-stdin / --key-file: resolve to the key text before the commands parse it.
        var (expanded, keyError) = ConfigKeyInput.Expand(cmd, rest);
        if (keyError is not null) return (keyError, 2);
        rest = expanded ?? rest;

        return cmd switch
        {
            "get" => Get(rest),
            "set" => Set(rest),
            "unset" => Unset(rest),
            "context" => ContextThresholdsConfig.Run(rest, AppConfigDataDirectory(), Directory.GetCurrentDirectory(),
                Environment.GetEnvironmentVariable, (key, v) => Set([key, .. v]), key => Unset([key])),
            "backends" => Backends(rest),
            "migrate" => Migrate(rest),
            "trust" => Trust(rest, Directory.GetCurrentDirectory(), Console.In, interactive: !Console.IsInputRedirected),
            "" or "help" or "--help" or "-h" => (Usage(), 0),
            _ => (Usage(), 2),
        };
    }

    // ── trust ─────────────────────────────────────────────────────────────────────

    private const string TrustUsage = """
openmono config trust <list|status|grant|revoke>

  list                      list trusted workspaces ('*' marks this folder)
  status                    show what this folder's project settings and files would apply, and whether it is trusted
  grant [--yes]             review this folder's held project settings and files and trust them (asks unless --yes)
  revoke [<path>|--all]     forget the trust for this folder, <path>, or every workspace

Trust is stored on the host in ~/.openmono/trusted-workspaces.json (0600) as the workspace path
-> a sha256 of the held settings and files; any change asks again. Inside agent containers the
store is read-only, so grant and revoke run on the host. Restart the agent to apply a change.
""";

    /// <summary><c>config trust list|status|grant|revoke</c>. Grant and revoke write the trust store.</summary>
    internal static (string Output, int Code) Trust(string[] args, string workingDirectory, TextReader input, bool interactive)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var rest = args.Length > 1 ? args[1..] : [];
        var dataDir = AppConfigDataDirectory();
        var envWarning = WorkspaceTrust.EnvTrusts() ? WorkspaceTrust.EnvWarning + "\n\n" : "";
        var here = WorkspaceTrust.WorkspaceKey(workingDirectory);
        try
        {
            switch (sub)
            {
                case "list":
                {
                    var entries = WorkspaceTrust.List(dataDir);
                    var sb = new StringBuilder(envWarning);
                    if (entries.Count == 0)
                        return (sb.Append($"No trusted workspaces ({WorkspaceTrust.StorePath(dataDir)}).").ToString(), 0);
                    sb.AppendLine($"Trusted workspaces ({WorkspaceTrust.StorePath(dataDir)}):");
                    foreach (var e in entries)
                    {
                        var digest = e.Digest is { Length: > 19 } d ? d[..19] + "…" : e.Digest ?? "?";
                        sb.AppendLine($"{(e.Workspace == here ? "*" : " ")} {ProjectHeldFieldsText.Clean(e.Workspace)}   trusted {e.TrustedAt ?? "?"}   {digest}");
                    }
                    return (sb.Append("(* = this folder)").ToString(), 0);
                }
                case "status":
                {
                    var cfg = ConfigLoader.Load(workingDirectory, trustMode: WorkspaceTrustMode.Untrusted);
                    var sb = new StringBuilder(envWarning);
                    sb.AppendLine($"Workspace: {ProjectHeldFieldsText.Clean(here)}");
                    if (cfg.ProjectTrust is not { } t)
                        return (sb.Append("Nothing held: no project settings or files here need workspace trust.").ToString(), 0);
                    var trusted = WorkspaceTrust.IsTrusted(cfg.DataDirectory, t.WorkspacePath, t.Digest);
                    sb.AppendLine(trusted ? "Trusted (these exact settings and files)." : "Not trusted: these are held (not applied):");
                    foreach (var item in t.Items) sb.AppendLine($"  • {item.Text}");
                    return (sb.Append($"Digest: {t.Digest}").ToString(), 0);
                }
                case "grant":
                {
                    var yes = rest.Any(a => a is "--yes" or "-y");
                    if (rest.Any(a => a is not ("--yes" or "-y")))
                        return ("usage: openmono config trust grant [--yes]", 2);
                    var cfg = ConfigLoader.Load(workingDirectory, trustMode: WorkspaceTrustMode.Untrusted);
                    if (cfg.ProjectTrust is not { } t)
                        return (envWarning + "Nothing to trust: no project settings or files here need workspace trust.", 0);
                    if (WorkspaceTrust.IsTrusted(cfg.DataDirectory, t.WorkspacePath, t.Digest))
                        return (envWarning + $"Already trusted: {ProjectHeldFieldsText.Clean(t.WorkspacePath)} (these exact settings and files).", 0);
                    var review = new StringBuilder(envWarning);
                    review.AppendLine($"Workspace: {ProjectHeldFieldsText.Clean(t.WorkspacePath)}");
                    review.AppendLine("Trusting it applies these project settings and files:");
                    foreach (var item in t.Items) review.AppendLine($"  • {item.Text}");
                    review.AppendLine("Only trust a workspace whose settings you have read. Any change asks again.");
                    if (!yes)
                    {
                        if (!interactive)
                            return (review.Append("Not trusted: re-run with --yes to trust non-interactively.").ToString(), 2);
                        Console.Write(review.ToString());
                        Console.Write("Trust this workspace? [y/N] ");
                        var answer = input.ReadLine()?.Trim().ToLowerInvariant();
                        if (answer is not ("y" or "yes" or "t" or "trust"))
                            return ("Not trusted.", 1);
                        review.Clear();
                    }
                    WorkspaceTrust.Trust(cfg.DataDirectory, t.WorkspacePath, t.Digest);
                    return (review.Append($"Trusted {ProjectHeldFieldsText.Clean(t.WorkspacePath)}. Restart the agent to apply.").ToString(), 0);
                }
                case "revoke":
                {
                    if (rest.Length > 1) return ("usage: openmono config trust revoke [<path>|--all]", 2);
                    if (rest.Length == 1 && rest[0] == "--all")
                    {
                        var n = WorkspaceTrust.RevokeAll(dataDir);
                        return ($"Revoked trust for {n} workspace(s). Restart running agents to apply.", 0);
                    }
                    var key = rest.Length == 1 ? TrustKeyFor(rest[0], dataDir) : here;
                    return WorkspaceTrust.Revoke(dataDir, key)
                        ? ($"Revoked trust for {ProjectHeldFieldsText.Clean(key)}. Restart its agent to apply.", 0)
                        : ($"{ProjectHeldFieldsText.Clean(key)} was not trusted.", 1);
                }
                case "help" or "--help" or "-h":
                    return (TrustUsage, 0);
                default:
                    return (TrustUsage, 2);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"error: the trust store ({WorkspaceTrust.StorePath(dataDir)}) cannot be written here: {ex.Message}. " +
                    "Inside an agent container it is read-only; run this on the host.", 1);
        }
    }

    /// <summary>A stored key as given, else the canonical form of the path.</summary>
    private static string TrustKeyFor(string arg, string dataDir)
    {
        if (WorkspaceTrust.List(dataDir).Any(e => e.Workspace == arg)) return arg;
        if (Directory.Exists(arg)) return WorkspaceTrust.CanonicalPath(arg);
        var full = Path.GetFullPath(arg).TrimEnd('/', '\\');
        return full.Length == 0 ? arg : full;
    }

    /// <summary><c>config migrate [--dry-run | --rollback [backup-name]]</c>.</summary>
    private static (string Output, int Code) Migrate(string[] args)
    {
        var dataDir = AppConfigDataDirectory();
        if (args is ["--layout"])
        {
            var warnings = new List<string>();
            var layout = OpenMono.Config.ConfigLayout.Migrate(dataDir, warnings.Add);
            var text = string.Join('\n', warnings.Select(w => "warning: " + w).Append(layout.Message));
            return (layout.Outcome is OpenMono.Config.ConfigLayout.Outcome.Refused or OpenMono.Config.ConfigLayout.Outcome.Failed
                ? "error: " + text : text, layout.Outcome is OpenMono.Config.ConfigLayout.Outcome.Refused or OpenMono.Config.ConfigLayout.Outcome.Failed ? 1 : 0);
        }
        if (args is ["--preferences"])
        {
            if (OpenMono.Config.ConfigStore.InAgentContainer())
                return ("error: run this on the host (settings.json is read-only inside the agent container)", 1);
            var only = OpenMono.Config.UserPreferences.MigrateFromSettings(dataDir);
            return (only.Migrated
                ? $"moved {string.Join(", ", only.Moved)} from settings.json to preferences.json (backup: {Path.GetFileName(only.BackupPath)})"
                : "nothing to move: settings.json has no git profiles or context thresholds that preferences.json can hold", 0);
        }
        var dryRun = args.Contains("--dry-run");
        var rollbackIdx = Array.IndexOf(args, "--rollback");
        if (args.Any(a => a is not ("--dry-run" or "--rollback")) && rollbackIdx < 0 || (dryRun && rollbackIdx >= 0))
            return ("usage: openmono config migrate [--dry-run | --rollback [backup-name] | --preferences | --layout]", 2);

        UnifiedConfigMigration.Result r;
        if (rollbackIdx >= 0)
            r = UnifiedConfigMigration.Rollback(dataDir, rollbackIdx + 1 < args.Length ? args[rollbackIdx + 1] : null);
        else
        {
            DefaultKeyMigration.Run(dataDir);
            r = UnifiedConfigMigration.Run(dataDir, dryRun);
        }

        var lines = new List<string>();
        if (rollbackIdx < 0 && !dryRun)
        {
            var pm = OpenMono.Config.UserPreferences.MigrateFromSettings(dataDir);
            if (pm.Migrated)
                lines.Add($"moved {string.Join(", ", pm.Moved)} from settings.json to preferences.json (backup: {Path.GetFileName(pm.BackupPath)})");
        }
        lines.Add(r.Outcome switch
        {
            UnifiedConfigMigration.Outcome.NothingToDo => "nothing to migrate: the configuration already uses the unified layout",
            UnifiedConfigMigration.Outcome.Migrated => "migrated the configuration",
            UnifiedConfigMigration.Outcome.DryRun => "would migrate the configuration (dry run, nothing written):",
            UnifiedConfigMigration.Outcome.RolledBack => "rolled back",
            UnifiedConfigMigration.Outcome.Busy => "another process is migrating the configuration; try again",
            _ => "migration failed",
        });
        lines.AddRange(r.Journal.Select(j => "  - " + j));
        if (r.BackupDir is not null && r.Outcome is UnifiedConfigMigration.Outcome.Migrated or UnifiedConfigMigration.Outcome.Failed)
            lines.Add($"backup: {r.BackupDir}  (undo with: openmono config migrate --rollback)");
        var ok = r.Outcome is UnifiedConfigMigration.Outcome.NothingToDo or UnifiedConfigMigration.Outcome.Migrated
            or UnifiedConfigMigration.Outcome.DryRun or UnifiedConfigMigration.Outcome.RolledBack;
        return (string.Join('\n', lines), ok ? 0 : 1);
    }

    // ── settings.json get / set ─────────────────────────────────────────────────

    private static (string Output, int Code) Get(string[] rest)
    {
        var (path, root, err) = LoadSettings();
        if (err is not null) return (err, 1);

        if (rest.Length == 0)
        {
            // Whole-file print must never dump secrets to the terminal (and by
            // extension to logs) — redact secret-keyed leaves recursively on a
            // clone, mirroring what `config get <key>` already masks.
            return (RedactedClone(root).ToJsonString(Indented), 0);
        }

        if (rest.Length > 1) return ("usage: openmono config get [key]", 2);

        var key = rest[0];
        if (IsDefaultBackendField(key))
        {
            var fromBackend = GetDefaultBackendField(key);
            if (fromBackend is not null) return (fromBackend, 0);
        }
        // Allowlisted preferences (git profiles/default, context thresholds): the
        // preferences.json value wins; settings.json is the read-only fallback.
        if (OpenMono.Config.UserPreferences.IsAllowedKey(key)
            && OpenMono.Config.UserPreferences.Read(AppConfigDataDirectory()) is { } prefs
            && TryResolve(prefs.Clean, key, out var prefNode))
        {
            if (IsSecretPath(key)) return ($"{key} = (masked)", 0);
            if (prefNode is JsonObject or JsonArray) prefNode = RedactedClone(prefNode);
            return (NodeToText(prefNode), 0);
        }
        if (TryResolve(root, key, out var node))
        {
            if (IsSecretPath(key)) return ($"{key} = (masked)", 0);
            // A parent query (llm, git, web) prints the whole subtree: mask
            // nested secrets on a clone so the live tree is untouched.
            if (node is JsonObject or JsonArray) node = RedactedClone(node);
            return (NodeToText(node), 0);
        }
        if (key.Equals(DefaultKeyPath, StringComparison.OrdinalIgnoreCase)
            && BackendSecretsFile.Contains(BackendSecretsFile.PathFor(OpenMono.Config.ConfigPaths.Backends(AppConfigDataDirectory())), DefaultBackendName))
            return ($"{key} = (masked)", 0);   // legacy install, not migrated yet
        if (key.Equals(WebGatewayKeyPath, StringComparison.OrdinalIgnoreCase)
            && BackendSecretsFile.Contains(BackendSecretsFile.PathFor(OpenMono.Config.ConfigPaths.Backends(AppConfigDataDirectory())), BackendSecretsFile.WebGatewayKeyName(null)))
            return ($"{key} = (masked)", 0);
        return ($"{key} = (not set)", 1);
    }

    /// <summary>Pseudo-key for the global web gateway key (stored in the secrets file).</summary>
    internal const string WebGatewayKeyPath = "web.gateway_key";

    internal const string DefaultKeyPath = "llm.api_key";

    /// <summary>The settings keys that are stored on the default backend, not in settings.json.</summary>
    private static bool IsDefaultBackendField(string key)
        => key.ToLowerInvariant() is "llm.endpoint" or "llm.model" or "llm.api_key" or "llm.context_size";

    /// <summary>"key = value" for a default-backend field, or null when the backend has none.</summary>
    private static string? GetDefaultBackendField(string key)
    {
        var conn = OpenMono.Config.DefaultBackendOverlay.Read(AppConfigDataDirectory());
        if (conn is null) return null;
        return key.ToLowerInvariant() switch
        {
            "llm.endpoint" => $"{key} = {conn.Endpoint}",
            "llm.model" => string.IsNullOrEmpty(conn.Model) ? null : $"{key} = {conn.Model}",
            "llm.context_size" => conn.ContextSize is { } c ? $"{key} = {c}" : null,
            "llm.api_key" => string.IsNullOrEmpty(conn.ApiKey) ? null : $"{key} = (masked)",
            _ => null,
        };
    }

    /// <summary>
    /// <c>config set llm.endpoint|model|api_key|context_size</c>: edits the default backend in
    /// backends.json / backend-secrets.json through <see cref="DefaultBackendStore"/> — the
    /// same path as <c>config backends set</c> — and keeps the compat mirror current.
    /// </summary>
    private static (string Output, int Code) SetDefaultBackendField(string key, string value)
    {
        var dataDir = AppConfigDataDirectory();
        try
        {
            DefaultBackendStore.ApplyResult r;
            var shown = value;
            switch (key.ToLowerInvariant())
            {
                case "llm.endpoint":
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                        return ("error: llm.endpoint must be an absolute http(s) URL", 2);
                    r = DefaultBackendStore.SetEndpoint(dataDir, value);
                    break;
                case "llm.model":
                    r = DefaultBackendStore.SetModel(dataDir, value);
                    break;
                case "llm.context_size":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens))
                        return ("error: llm.context_size must be a whole number of tokens (0 clears it)", 2);
                    r = DefaultBackendStore.SetContextSize(dataDir, tokens);
                    break;
                default: // llm.api_key
                    r = DefaultBackendStore.SetKey(dataDir, value);
                    shown = "(masked)";
                    break;
            }
            DefaultBackendStore.SyncCompatMirror(dataDir);
            var created = r.Created ? $"\ncreated backend '{r.Name}' as the default" : "";
            return ($"set {key} = {shown}  [default backend '{r.Name}', {r.BackendsFile}]{created}", 0);
        }
        catch (BackendSecretsUnreadableException ex)
        {
            return ($"error: {ex.Message}", 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return ($"error: could not update the default backend in {dataDir}: {ex.Message}", 1);
        }
    }

    private static (string Output, int Code) Set(string[] rest)
    {
        if (rest.Length < 2)
            return ("usage: openmono config set <key> <value>\nExample: openmono config set llm.endpoint http://localhost:7474", 2);

        var key = rest[0];
        var value = rest.Length == 2 ? rest[1] : string.Join(' ', rest[1..]);

        // The context thresholds are checked (50-95% / 50-99%, also 85% or 0.85) and stored
        // as fractions of the window in preferences.json.
        if (ContextThresholdsConfig.IsKey(key))
        {
            key = key.ToLowerInvariant();
            if (ContextThresholdsConfig.IsClearWord(value))
                return Unset([key]);
            if (!ContextThresholdsConfig.TryParse(key, value, out var fraction, out var parseError))
                return (parseError, 2);
            return WriteContextThreshold(key, fraction);
        }

        // Other preferences (git profiles/default) go to preferences.json too, which is
        // writable on the host and inside the agent container.
        if (OpenMono.Config.UserPreferences.IsAllowedKey(key))
            return SetPreference(key, value);

        // Everything else is a security setting (endpoints, keys, hooks, MCP servers,
        // permissions, gateways): host only.
        if (OpenMono.Config.ConfigStore.InAgentContainer())
            return ($"error: {key} is a security setting and is read-only inside the agent container. " +
                    $"Change it on the host: openmono config set {key} <value>\n" +
                    $"(Only {string.Join(", ", OpenMono.Config.UserPreferences.AllowedKeys)} can be changed here; they live in preferences.json.)", 1);

        var (path, root, err) = LoadSettings();
        if (err is not null) return (err, 1);

        // The global web gateway key never goes into settings.json: it is stored in
        // backend-secrets.json as "@web_gateway" (per-backend gateway keys are set
        // through the ACP backends API as "<name>@web_gateway").
        if (key.Equals(WebGatewayKeyPath, StringComparison.OrdinalIgnoreCase))
        {
            var secretsPath = BackendSecretsFile.PathFor(OpenMono.Config.ConfigPaths.Backends(AppConfigDataDirectory()));
            try
            {
                BackendSecretsFile.Set(secretsPath, BackendSecretsFile.WebGatewayKeyName(null), value);
            }
            catch (Exception ex)
            {
                return ($"error: could not write {secretsPath}: {ex.Message}", 1);
            }
            return ($"set {key} = (masked)  [{secretsPath}]", 0);
        }

        // The default model's connection (endpoint, model, context cap, key) lives on the
        // default backend, not in settings.json.
        if (IsDefaultBackendField(key))
            return SetDefaultBackendField(key, value);

        if (!TrySet(root, key, ParseValue(value), out var target))
            return ($"error: could not set '{key}' in {path}", 1);

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            // settings.json holds API keys and Git PATs: write atomically and
            // owner-only (0600) so a pasted secret is never world-readable.
            OpenMono.Config.ConfigStore.WriteAtomicPrivate(path, root.ToJsonString(Indented));
        }
        catch (Exception ex)
        {
            return ($"error: could not write {path}: {ex.Message}", 1);
        }

        var isSecret = IsSecretPath(key);
        // A JSON-object/array value (config set llm '{"api_key":...}') can
        // carry nested secrets: mask the echo, keep the file value real.
        var echo = isSecret ? "(masked)"
            : target is JsonObject or JsonArray ? NodeToText(RedactedClone(target))
            : NodeToText(target);
        var msg = $"set {key} = {echo}  [{path}]";
        return (msg, 0);
    }

    /// <summary>Stores a validated threshold in preferences.json (writable on the host and in the sandbox).</summary>
    private static (string Output, int Code) WriteContextThreshold(string key, double fraction)
    {
        var dataDir = AppConfigDataDirectory();
        var prefsPath = OpenMono.Config.UserPreferences.PathFor(dataDir);
        try
        {
            OpenMono.Config.UserPreferences.MigrateFromSettings(dataDir);
            OpenMono.Config.UserPreferences.SetValue(dataDir, key, JsonValue.Create(fraction));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ($"error: could not write {prefsPath}: {ex.Message}", 1);
        }
        var lines = new List<string>
        {
            $"set {key} = {fraction.ToString(CultureInfo.InvariantCulture)} ({fraction * 100:0.##}% of the context window)  [{prefsPath}]",
        };
        if (ContextThresholdsConfig.ConsistencyWarning(EffectiveContextFiles(dataDir)) is { } warning) lines.Add(warning);
        lines.Add("a running agent picks this up at its next step, no restart needed." +
                  ContextThresholdsConfig.EnvOverrideNote(key, Environment.GetEnvironmentVariable));
        return (string.Join('\n', lines), 0);
    }

    /// <summary>The thresholds the user files give (preferences over settings), as a settings-shaped object.</summary>
    private static JsonNode EffectiveContextFiles(string dataDir)
    {
        var state = OpenMono.Session.ContextThresholdsLive.Resolve(dataDir, "", _ => null);
        return new JsonObject
        {
            ["context"] = new JsonObject
            {
                ["checkpoint_pct"] = state.Checkpoint is { Valid: true, Fraction: { } c } ? c : null,
                ["compact_pct"] = state.Compact is { Valid: true, Fraction: { } p } ? p : null,
            },
        };
    }

    /// <summary>
    /// <c>config unset &lt;key&gt;</c>: remove a dotted key (no-op when absent). Preference keys come out
    /// of preferences.json and, on the host, out of the settings.json fallback too.
    /// </summary>
    private static (string Output, int Code) Unset(string[] rest)
    {
        if (rest.Length != 1) return ("usage: openmono config unset <key>", 2);
        var key = rest[0];
        if (ContextThresholdsConfig.IsKey(key)) key = key.ToLowerInvariant();
        if (IsDefaultBackendField(key) || key.Equals(WebGatewayKeyPath, StringComparison.OrdinalIgnoreCase))
            return ($"error: {key} is stored with the backends: use 'openmono config backends set ...' or 'config set {key} <value>'", 2);

        var prefKey = OpenMono.Config.UserPreferences.IsAllowedKey(key);
        if (!prefKey && OpenMono.Config.ConfigStore.InAgentContainer())
            return ($"error: {key} is a security setting and is read-only inside the agent container. " +
                    $"Change it on the host: openmono config unset {key}", 1);

        var suffix = ContextThresholdsConfig.IsKey(key) ? "; a running agent picks this up at its next step" : "";
        var removedFrom = new List<string>();
        var dataDir = AppConfigDataDirectory();
        if (prefKey)
        {
            try
            {
                OpenMono.Config.UserPreferences.MigrateFromSettings(dataDir);   // host only
                if (OpenMono.Config.UserPreferences.Unset(dataDir, key))
                    removedFrom.Add(OpenMono.Config.UserPreferences.PathFor(dataDir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return ($"error: could not write {OpenMono.Config.UserPreferences.PathFor(dataDir)}: {ex.Message}", 1);
            }
        }

        var (path, root, err) = LoadSettings();
        if (err is not null) return removedFrom.Count > 0 ? ($"unset {key}  [{removedFrom[0]}]{suffix}", 0) : (err, 1);
        var parts = key.Split('.', StringSplitOptions.RemoveEmptyEntries);
        JsonNode? current = root;
        for (var i = 0; i < parts.Length - 1 && current is JsonObject o; i++)
            current = o.TryGetPropertyValue(parts[i], out var child) ? child : null;
        if (parts.Length > 0 && current is JsonObject parent && parent.ContainsKey(parts[^1]))
        {
            if (OpenMono.Config.ConfigStore.InAgentContainer())
                return ($"unset {key}{(removedFrom.Count > 0 ? $"  [{removedFrom[0]}]" : "")}; settings.json still sets it and is read-only here " +
                        $"(remove it on the host: openmono config unset {key}){suffix}", removedFrom.Count > 0 ? 0 : 1);
            parent.Remove(parts[^1]);
            try
            {
                OpenMono.Config.ConfigStore.WriteAtomicPrivate(path, root.ToJsonString(Indented));
                removedFrom.Add(path);
            }
            catch (Exception ex)
            {
                return ($"error: could not write {path}: {ex.Message}", 1);
            }
        }
        return removedFrom.Count == 0
            ? ($"{key} was not set  [{(prefKey ? OpenMono.Config.UserPreferences.PathFor(dataDir) : path)}]", 0)
            : ($"unset {key}  [{string.Join(", ", removedFrom)}]{suffix}", 0);
    }

    private static (string Output, int Code) SetPreference(string key, string value)
    {
        var dataDir = AppConfigDataDirectory();
        var prefsPath = OpenMono.Config.UserPreferences.PathFor(dataDir);
        try
        {
            OpenMono.Config.UserPreferences.MigrateFromSettings(dataDir);
            OpenMono.Config.UserPreferences.SetValue(dataDir, key, ParseValue(value));
        }
        catch (ArgumentException ex)
        {
            return ($"error: {ex.Message}", 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"error: could not write {prefsPath}: {ex.Message}", 1);
        }
        var shown = IsSecretPath(key) ? "(masked)" : value;
        return ($"set {key} = {shown}  [{prefsPath}]", 0);
    }

    /// <summary>Name of the default backend in backends.json (flag, legacy pointer, or only entry);
    /// "default" when the file names none.</summary>
    private static string DefaultBackendMarker(string backendsFile)
    {
        try
        {
            if (File.Exists(backendsFile) && JsonNode.Parse(File.ReadAllText(backendsFile)) is JsonObject root
                && DefaultBackendStore.FindDefaultName(root) is { } n)
                return n;
        }
        catch { /* malformed — treat as no explicit default */ }
        return DefaultBackendName;
    }

    // ── backends ─────────────────────────────────────────────────────────────────

    private const string BackendAliasUsage = """
openmono config backend <add|remove|default|list|set|set-key>

  list                                  list backends; '*' marks the default (keys: presence only)
  add <name> --endpoint <url> [--model <m>] [--key-stdin]
                                        add or update a backend
  remove <name>                         remove a backend and its keys
  default <name>                        make <name> the default backend for new sessions
  set <name> [--endpoint ..] [--model ..] [--web-gateway <url|none>]
  set-key <name> --key-stdin            store a backend's key in backend-secrets.json (0600)

Runs on the host and writes backends.json / backend-secrets.json; running agents pick
the change up at their next turn. Same as `openmono config backends ...`.
""";

    private static readonly string[] MutatingBackendCommands = ["add", "set", "set-default", "remove", "set-key", "ensure-managed"];

    private static (string Output, int Code) Backends(string[] args)
    {
        // Inside an agent container backends.json and backend-secrets.json are read-only.
        if (args.Length > 0 && MutatingBackendCommands.Contains(args[0].ToLowerInvariant()) && BackendWriteGuard.ReadOnly)
            return ($"error: {BackendWriteGuard.Message(BackendHostCommands.FromCliArgs(args))}", 1);
        try
        {
            return BackendsCore(args);
        }
        catch (BackendSecretsUnreadableException ex)
        {
            return ($"error: {ex.Message}", 1);
        }
    }

    private static (string Output, int Code) BackendsCore(string[] args)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        var rest = args.Length > 1 ? args[1..] : [];

        var (_, root, _) = LoadSettings();
        var dataDir = AppConfigDataDirectory();
        var backendsFile = OpenMono.Config.ConfigPaths.Backends(dataDir);

        switch (sub)
        {
            case "":
            case "help":
            case "--help":
                return (BackendsUsage(), 2);

            case "list":
            {
                var entries = LoadBackendEntries(backendsFile);
                // Before the first migration the only backend is the one settings.json
                // describes (llm.endpoint); show it until backends.json has entries.
                if (entries.Count == 0)
                {
                    var endpoint = Resolve(root, "llm.endpoint")?.GetValue<string>() ?? "";
                    var model = Resolve(root, "llm.model")?.GetValue<string>() ?? "";
                    var hasKey = HasValue(root, "llm.api_key")
                        || BackendSecretsFile.Contains(BackendSecretsFile.PathFor(backendsFile), DefaultBackendName);
                    entries[DefaultBackendName] = (endpoint, model, "openai-compat",
                        string.IsNullOrEmpty(endpoint) ? false : true, hasKey, null);
                }

                var activeDefault = DefaultBackendMarker(backendsFile);
                var gateways = LoadWebGateways(backendsFile);
                var lines = new List<string> { "Backend (inference endpoint):" };
                foreach (var (name, e) in entries.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    var isDefault = name.Equals(activeDefault, StringComparison.OrdinalIgnoreCase);
                    var label = string.IsNullOrEmpty(e.Nickname) ? name : $"{name} \"{e.Nickname}\"";
                    var (gw, gwKey) = gateways.GetValueOrDefault(name);
                    lines.Add($"  {(isDefault ? "*" : " ")} {label,-27} endpoint={e.Endpoint,-40} model={OrDash(e.Model)}" +
                               (e.HasKey ? "  key=set" : (e.IsLocal ? "  (local)" : "  key=NONE")) +
                               (string.IsNullOrEmpty(gw) ? "" : $"  web_gateway={gw}{(gwKey ? " (gateway key=set)" : "")}"));
                }
                lines.Add($"\nfile: {backendsFile}");
                return (string.Join("\n", lines), 0);
            }

            case "add":
            {
                var name = rest.Length > 0 ? rest[0] : "";
                string? endpoint = null;
                string? model = null;
                string? key = null;
                string? nickname = null;
                string? webGateway = null;
                string? webGatewayKey = null;
                string? contextSize = null;
                string? managed = null;
                var makeDefault = false;
                var providerType = "openai-compat";
                var isLocal = false;

                for (var i = 1; i < rest.Length; i++)
                {
                    var a = rest[i];
                    if (a.Equals("--default", StringComparison.OrdinalIgnoreCase)) { makeDefault = true; continue; }
                    if (a.StartsWith("--", StringComparison.Ordinal) && i + 1 < rest.Length)
                    {
                        var next = rest[++i];
                        switch (a.ToLowerInvariant())
                        {
                            case "--context-size": contextSize = next; break;
                            case "--managed": managed = next; break;
                            case "--endpoint": endpoint = next; break;
                            case "--model": model = next; break;
                            case "--key": key = next; break;
                            case "--provider-type": providerType = next; break;
                            case "--nickname": nickname = next; break;
                            case "--local": isLocal = next.ToLowerInvariant() is "1" or "true" or "yes"; break;
                            case "--web-gateway": webGateway = next; break;
                            case "--web-gateway-key": webGatewayKey = next; break;
                            default: return ($"unknown flag '{a}' — see: openmono config backends", 2);
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(endpoint))
                    return ("usage: openmono config backends add <name> --endpoint <url> [--model <m>] [--nickname <n>] [--key <k>] [--provider-type <t>] [--local true]", 2);

                if (WebGatewayUrl.IsReservedName(name))
                    return ($"backend name must not end with '{BackendSecretsFile.WebGatewaySuffix}'", 2);
                string? normalizedGateway = null;
                if (webGateway is not null && !WebGatewayUrl.TryNormalize(webGateway, out normalizedGateway))
                    return ("--web-gateway must be an absolute http(s) URL", 2);

                if (contextSize is not null && !TryParseContextSize(contextSize, out _))
                    return ("--context-size must be a whole number of tokens", 2);
                if (managed is not null && !managed.ToLowerInvariant().Equals("local"))
                    return ("--managed must be 'local'", 2);

                // Like the shell CLI: a loopback endpoint is local unless told otherwise.
                isLocal |= OpenMono.Utils.LoopbackAlias.IsLoopbackEndpoint(endpoint);

                DefaultBackendStore.EnsureDefaultFromLegacySettings(dataDir);
                // Pin an implicit default (single entry / legacy pointer) as an explicit flag, so
                // adding another backend does not leave the file without a default.
                var priorDefault = DefaultBackendStore.FindDefaultName(LoadObject(backendsFile));
                if (priorDefault is not null) DefaultBackendStore.SetDefault(dataDir, priorDefault);
                int? capTokens = contextSize is not null && TryParseContextSize(contextSize, out var capN) ? capN : null;
                BackendConfigWriter.Add(backendsFile, name, endpoint, model, nickname, providerType, isLocal, key,
                    webGateway is null ? null : normalizedGateway ?? "", webGatewayKey,
                    capTokens, managed is null ? null : "local");
                // The first backend of an install (or --default) becomes the default.
                if (makeDefault || priorDefault is null)
                    DefaultBackendStore.SetDefault(dataDir, name);
                DefaultBackendStore.SyncCompatMirror(dataDir);
                return ($"added backend '{name}' -> {endpoint}{(key is null ? "" : " (key persisted)")}" +
                        $"{(normalizedGateway is null ? "" : $" web_gateway={normalizedGateway}")}" +
                        $"{(string.IsNullOrEmpty(webGatewayKey) ? "" : " (gateway key persisted)")}  [{backendsFile}]", 0);
            }

            case "set":
            {
                // Edit fields of an existing backend; only the flags given change.
                var name = rest.Length > 0 ? rest[0] : "";
                if (name.Length == 0 || rest.Length < 3)
                    return ("usage: openmono config backends set <name> [--endpoint <url>] [--model <m>] [--nickname <n>] [--key <k>] [--web-gateway <url|none>] [--web-gateway-key <k>]", 2);
                if (!BackendConfigWriter.Exists(backendsFile, name))
                    return ($"backend '{name}' not found — add it first: openmono config backends add {name} --endpoint <url>", 1);

                var edit = new BackendConfigWriter.Edit();
                var changed = new List<string>();
                for (var i = 1; i < rest.Length; i++)
                {
                    var a = rest[i];
                    if (!a.StartsWith("--", StringComparison.Ordinal) || i + 1 >= rest.Length)
                        return ($"unexpected argument '{a}' — see: openmono config backends", 2);
                    var next = rest[++i];
                    switch (a.ToLowerInvariant())
                    {
                        case "--endpoint": edit.Endpoint = next; changed.Add("endpoint"); break;
                        case "--model": edit.Model = next; changed.Add("model"); break;
                        case "--nickname": edit.Nickname = next; changed.Add("nickname"); break;
                        case "--key": edit.Key = next; changed.Add("key"); break;
                        case "--key-file":
                            try { edit.Key = File.ReadAllText(next).Trim(); }
                            catch (Exception ex) { return ($"error: could not read {next}: {ex.Message}", 1); }
                            changed.Add("key"); break;
                        case "--context-size":
                            if (!TryParseContextSize(next, out var cs)) return ("--context-size must be a whole number of tokens (0 clears it)", 2);
                            edit.ContextSize = cs;
                            changed.Add("context_size"); break;
                        case "--managed":
                            if (next.Length == 0 || next.Equals("none", StringComparison.OrdinalIgnoreCase)) edit.Managed = "";
                            else if (next.Equals("local", StringComparison.OrdinalIgnoreCase)) edit.Managed = "local";
                            else return ("--managed must be 'local' or 'none'", 2);
                            changed.Add("managed"); break;
                        case "--web-gateway":
                            if (!WebGatewayUrl.TryNormalize(next, out var g))
                                return ("--web-gateway must be an absolute http(s) URL (or none)", 2);
                            edit.WebGateway = g ?? ""; changed.Add("web_gateway"); break;
                        case "--web-gateway-key": edit.WebGatewayKey = next; changed.Add("web gateway key"); break;
                        default: return ($"unknown flag '{a}' — see: openmono config backends", 2);
                    }
                }
                BackendConfigWriter.Update(backendsFile, name, edit);
                DefaultBackendStore.SyncCompatMirror(dataDir);
                return ($"updated backend '{name}': {string.Join(", ", changed)}  [{backendsFile}]", 0);
            }

            case "set-default":
            {
                var name = rest.Length > 0 ? rest[0] : "";
                if (name.Length == 0) return ("usage: openmono config backends set-default <name>", 2);

                if (!DefaultBackendStore.SetDefault(dataDir, name))
                    return ($"backend '{name}' not found in {backendsFile} — add it first: openmono config backends add {name} --endpoint <url>", 1);
                DefaultBackendStore.SyncCompatMirror(dataDir);
                return ($"default backend is now '{name}'  [{backendsFile}]", 0);
            }

            case "remove":
            {
                var name = rest.Length > 0 ? rest[0] : "";
                if (name.Length == 0) return ("usage: openmono config backends remove <name>", 2);
                // The default backend carries the default model's connection: move the default
                // to another backend first (removing the only backend is allowed).
                var removeDoc = LoadObject(backendsFile);
                if (DefaultBackendStore.FindDefaultName(removeDoc) is { } current
                    && current.Equals(name, StringComparison.Ordinal)
                    && removeDoc.Count(kv => kv.Value is JsonObject) > 1)
                    return ($"'{name}' is the default backend; move the default first: " +
                            "openmono config backends set-default <name>", 1);

                if (BackendConfigWriter.Remove(backendsFile, name, out var keyWarning))
                {
                    DefaultBackendStore.SyncCompatMirror(dataDir);
                    return ($"removed backend '{name}'  [{backendsFile}]" +
                            (keyWarning is null ? "" : $"\nwarning: {keyWarning}"), 0);
                }
                return ($"backend '{name}' not found.", 1);
            }

            case "set-key":
            {
                if (rest.Length < 2) return ("usage: openmono config backends set-key <name> <key>", 2);
                var name = rest[0];
                var key = string.Join(' ', rest[1..]);

                if (!BackendConfigWriter.Exists(backendsFile, name))
                    return ($"backend '{name}' not found — add it first: openmono config backends add {name} --endpoint <url>", 1);

                var secretsFile = BackendSecretsFile.PathFor(backendsFile);
                BackendConfigWriter.Update(backendsFile, name, new BackendConfigWriter.Edit { Key = key });
                DefaultBackendStore.SyncCompatMirror(dataDir);
                return (key.Length == 0
                    ? $"cleared key for '{name}'  [{secretsFile}]"
                    : $"set key for '{name}' (persisted, 0600)  [{secretsFile}]", 0);
            }

            case "ensure-managed":
                return EnsureManaged(dataDir, rest);

            default:
                return ($"unknown backend subcommand '{sub}' — see: openmono config backends", 2);
        }
    }

    // ── settings.json helpers ─────────────────────────────────────────────────────

    private static string AppConfigDataDirectory()
    {
        var override_ = Environment.GetEnvironmentVariable("OPENMONO_DATA_DIR");
        if (!string.IsNullOrEmpty(override_)) return override_;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");
    }

    private static (string Path, JsonNode Root, string? Error) LoadSettings()
    {
        var path = OpenMono.Config.ConfigPaths.Settings(AppConfigDataDirectory());
        if (!File.Exists(path))
            return (path, new JsonObject(), null);
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path));
            if (root is not JsonObject obj)
                return (path, new JsonObject(), $"error: {path} is not a JSON object");
            return (path, obj, null);
        }
        catch (Exception ex)
        {
            return (path, new JsonObject(), $"error: could not parse {path}: {ex.Message}");
        }
    }

    private static bool TryResolve(JsonNode root, string keyPath, out JsonNode? node)
    {
        node = null;
        var current = (JsonNode?)root;
        foreach (var part in keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is not JsonObject obj) return false;
            if (!obj.TryGetPropertyValue(part, out current) || current is null) return false;
        }
        node = current;
        return true;
    }

    private static JsonNode? Resolve(JsonNode root, string keyPath)
        => TryResolve(root, keyPath, out var n) ? n : null;

    private static bool HasValue(JsonNode root, string keyPath)
        => TryResolve(root, keyPath, out var n)
           && n is not null
           && !(n is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length == 0);

    private static bool TrySet(JsonNode root, string keyPath, JsonNode? value, out JsonNode? target)
    {
        target = null;
        var parts = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        JsonNode current = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (current is not JsonObject obj) return false;
            if (!obj.TryGetPropertyValue(parts[i], out var child) || child is null)
            {
                child = new JsonObject();
                obj[parts[i]] = child;
            }
            if (child is not JsonObject) return false;
            current = child;
        }

        if (current is JsonObject dest)
        {
            dest[parts[^1]] = value;
            target = value;
            return true;
        }
        return false;
    }

    private static JsonNode? ParseValue(string value)
    {
        if (value.Length > 0 && (value[0] == '{' || value[0] == '['))
        {
            try { return JsonNode.Parse(value); }
            catch { /* not a JSON literal — treat as string */ }
        }
        var v = value.ToLowerInvariant();
        if (v is "true" or "false") return v == "true" ? true : false;
        if (v is "null") return null;
        if (long.TryParse(value, out var l)) return l;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return value;
    }

    private static string NodeToText(JsonNode? node)
    {
        if (node is null) return "(unset)";
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s)) return s;
        return node.ToJsonString();
    }

    // RemoveEmptyEntries matches TryResolve/TrySet key parsing: 'llm.api_key.'
    // resolves llm.api_key, so it must be treated as a secret path too.
    private static bool IsSecretPath(string keyPath)
    {
        var parts = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && IsSecretName(parts[^1]);
    }

    /// <summary>
    /// Word-aware secret detection for a single JSON property name: a name is
    /// secret-ish when any of its '_'/'-'-separated words equals a known
    /// fragment (api_key, brave_api_key, access-token → hit; endpoint, monkey →
    /// miss).
    /// </summary>
    private static bool IsSecretName(string name)
    {
        var lower = name.ToLowerInvariant();
        // "key" is itself a fragment, so bare "key"/"keys" must not trip the
        // word check — that would mask llm.keys or an object named keys.
        if (lower is "key" or "keys")
            return false;
        foreach (var word in lower.Split('_', '-'))
            if (SecretKeyFragments.Contains(word))
                return true;
        return SecretKeyFragments.Contains(lower);
    }

    /// <summary>Deep clone with secret-keyed leaves masked; the live tree is untouched.</summary>
    private static JsonNode RedactedClone(JsonNode node)
    {
        var clone = JsonNode.Parse(node.ToJsonString())!;
        RedactSecrets(clone);
        return clone;
    }

    private static void RedactSecrets(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            // ToList(): obj[name] = "(masked)" invalidates a live JsonObject
            // enumeration on some runtimes (OrderedDictionary-backed since
            // .NET 9) — snapshot the pairs before mutating.
            foreach (var (name, child) in obj.ToList())
            {
                if (child is null) continue;
                if (IsSecretName(name) && child is not JsonObject && child is not JsonArray)
                {
                    obj[name] = "(masked)";
                    continue;
                }
                RedactSecrets(child);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is not null)
                    RedactSecrets(item);
        }
    }

    private static string OrDash(string? s) => string.IsNullOrWhiteSpace(s) ? "-" : s;

    // ── backends.json helpers ─────────────────────────────────────────────────────

    private static Dictionary<string, (string Endpoint, string? Model, string ProviderType, bool IsLocal, bool HasKey, string? Nickname)>
        LoadBackendEntries(string path)
    {
        var result = new Dictionary<string, (string, string?, string, bool, bool, string?)>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var endpoint = prop.Value.TryGetProperty("endpoint", out var e) ? e.GetString() ?? "" : "";
                var model = prop.Value.TryGetProperty("default_model", out var m) ? m.GetString() : null;
                var ptype = prop.Value.TryGetProperty("provider_type", out var pt) ? pt.GetString() ?? "openai-compat" : "openai-compat";
                var isLocal = prop.Value.TryGetProperty("is_local", out var il) && il.ValueKind == JsonValueKind.True;
                var secretsPath = BackendSecretsFile.PathFor(path);
                var hasKey = BackendSecretsFile.Contains(secretsPath, prop.Name)
                             || (prop.Value.TryGetProperty("api_key", out var k)
                                 && k.ValueKind == JsonValueKind.String
                                 && !string.IsNullOrEmpty(k.GetString()));
                var nickname = prop.Value.TryGetProperty("nickname", out var nk) ? nk.GetString() : null;
                result[prop.Name] = (endpoint, model, ptype, isLocal, hasKey, nickname);
            }
        }
        catch (Exception) { /* malformed file — return what we have */ }
        return result;
    }

    /// <summary>name → (web_gateway, gateway key stored?) for list output (never the key).</summary>
    private static Dictionary<string, (string? Url, bool HasKey)> LoadWebGateways(string backendsFile)
    {
        var result = new Dictionary<string, (string?, bool)>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(backendsFile)) return result;
        var secrets = BackendSecretsFile.Load(BackendSecretsFile.PathFor(backendsFile));
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(backendsFile));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var url = prop.Value.TryGetProperty("web_gateway", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                result[prop.Name] = (url, secrets.ContainsKey(BackendSecretsFile.WebGatewayKeyName(prop.Name)));
            }
        }
        catch (Exception) { }
        return result;
    }

    private static bool TryParseContextSize(string s, out int tokens)
        => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out tokens);

    private static JsonObject LoadObject(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
        }
        catch (JsonException) { return new JsonObject(); }
    }

    /// <summary>
    /// <c>backends ensure-managed --endpoint &lt;url&gt; [--name local] [--model m] [--context-size n]
    /// [--key-file f | --key-stdin] [--default auto|yes|no]</c>: idempotent record of the inference
    /// server this machine runs. A key is stored only when supplied (re-runs never rotate it).
    /// </summary>
    private static (string Output, int Code) EnsureManaged(string dataDir, string[] args)
    {
        string name = "local", makeDefault = "auto";
        string? endpoint = null, model = null, key = null;
        int? ctx = null;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i].ToLowerInvariant();
            if (a == "--key-stdin")
            {
                key = Console.In.ReadToEnd().Trim();
                continue;
            }
            if (!a.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                return ($"unexpected argument '{args[i]}' — see: openmono config backends", 2);
            var next = args[++i];
            switch (a)
            {
                case "--name": name = next; break;
                case "--endpoint": endpoint = next; break;
                case "--model": model = next; break;
                case "--context-size":
                    if (!TryParseContextSize(next, out var n)) return ("--context-size must be a whole number of tokens", 2);
                    ctx = n; break;
                case "--key-file":
                    try { key = File.ReadAllText(next).Trim(); }
                    catch (Exception ex) { return ($"error: could not read {next}: {ex.Message}", 1); }
                    break;
                case "--default":
                    if (next is not ("auto" or "yes" or "no")) return ("--default must be auto, yes or no", 2);
                    makeDefault = next; break;
                default: return ($"unknown flag '{args[i]}' — see: openmono config backends", 2);
            }
        }
        if (string.IsNullOrWhiteSpace(endpoint))
            return ("usage: openmono config backends ensure-managed --endpoint <url> [--name <n>] [--model <m>] [--context-size <n>] [--key-file <f>|--key-stdin] [--default auto|yes|no]", 2);
        if (WebGatewayUrl.IsReservedName(name))
            return ($"backend name must not end with '{BackendSecretsFile.WebGatewaySuffix}'", 2);

        DefaultBackendStore.EnsureDefaultFromLegacySettings(dataDir);
        var (r, error) = DefaultBackendStore.EnsureManaged(dataDir, name, endpoint, model, ctx, key, makeDefault);
        if (error is not null) return ($"error: {error}", 1);
        return ($"{(r.Created ? "added" : "updated")} managed backend '{r.Name}' -> {endpoint}  [{r.BackendsFile}]", 0);
    }

    // ── usage ─────────────────────────────────────────────────────────────────────

    private static string Usage() =>
"""
openmono config — read and write ~/.openmono settings without starting the agent.

Usage:
  openmono config get [key]                    print settings.json (or a dotted key, e.g. llm.endpoint)
  openmono config set <key> <value>            set a dotted key in settings.json (e.g. web.enabled)
  openmono config set llm.endpoint|model|api_key|context_size <v>
                                               edit the default backend (backends.json / backend-secrets.json)
  openmono config unset <key>                  remove a dotted key from settings.json
  openmono config context                      show the context thresholds, their source and the tokens they trigger
  openmono config context set checkpoint|compact <pct>   set a threshold (50-95 / 50-99 % of the window)
  openmono config context unset checkpoint|compact|all   back to the default
  openmono config set web.gateway_key <key>    store the global web gateway key in backend-secrets.json
  openmono config migrate [--dry-run|--rollback]  move an older install to the unified backend layout
  openmono config trust list|status            trusted workspaces / this folder's held project settings
  openmono config trust grant [--yes]          review and trust this folder's project settings and files
  openmono config trust revoke [<path>|--all]  forget a workspace's trust
  openmono config migrate --layout             move settings, trust and backends files to ~/.openmono-config/
  openmono config backend add|remove|default|list   short form of 'config backends' (host side)
  openmono config backends                     show backends help
  openmono config backends list                list configured inference backends
  openmono config backends add <name> --endpoint <url> [--model <m>] [--key <k>] [--provider-type <t>] [--local true]
  openmono config backends remove <name>       remove a backend
  openmono config backends set-key <name> <key>   persist (or clear, with empty key) a backend's API key
  openmono config backends set <name> [--web-gateway <url|none>] [--web-gateway-key <k>] [--endpoint ..] [--model ..]

Notes:
  - settings.json is edited in place; unknown keys are preserved.
  - the default backend in backends.json holds the default model's endpoint, model, context size and
    key; 'config set llm.*' edits it. settings.json keeps a mirror of endpoint and model for older agents.
  - backends.json is the persisted backend list the ACP server loads.
  - API keys live in backend-secrets.json (0600), not in backends.json.
  - running agents pick up backends.json / backend-secrets.json changes at their next turn.
""";

    private static string BackendsUsage() =>
"""
openmono config backends <list|add|set|remove|set-default|set-key>

  list                                  list backends; '*' marks the default
  add <name> --endpoint <url>           add a backend
      [--model <m>]                     default model for the backend
      [--nickname <n>]                  display label shown in menus
      [--key <k>]                       persist the API key in backend-secrets.json (0600)
      [--provider-type <t>]             openai-compat (default) | anthropic
      [--local true]                    mark as a local server (a key is still
                                        required whenever the server enforces one)
  remove <name>                         remove a backend (move the default off it first)
  set-default <name>                    make <name> the default for new sessions
  set-key <name> <key>                  persist (or clear) a backend's API key in backend-secrets.json
  set <name> [flags]                    change fields of an existing backend: --endpoint, --model,
                                        --nickname, --key, --key-file <f>, --context-size <n|0>,
                                        --managed <local|none>, --web-gateway <url|none>, --web-gateway-key <k>
  add ... [--context-size <n>] [--managed local] [--default]
  ensure-managed --endpoint <url> [--name local] [--model m] [--context-size n] [--key-file f|--key-stdin]
                 [--default auto|yes|no]
                                        record the inference server this machine runs; idempotent, never
                                        rotates a key, never takes the default from a relay (auto)
  add ... [--web-gateway <url>] [--web-gateway-key <k>]
                                        web gateway (search/scrape) used while this backend is active;
                                        its key is stored in backend-secrets.json as <name>@web_gateway

Examples:
  openmono config backends add local --endpoint http://localhost:7474 --model Ternary-Bonsai-2-27B-PQ2_0 --local true
  openmono config backends add relay --endpoint http://relay.openmonoagent.ai:10422 --key <key>
""";
}
