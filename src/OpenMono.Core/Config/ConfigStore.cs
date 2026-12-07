using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Config;

/// <summary>
/// Write paths for user-level config. Git auth profiles (the /git add wizard, the ACP
/// git routes) are written to preferences.json (<see cref="UserPreferences"/>), which
/// stays writable inside an agent container. settings.json is written only on the host:
/// inside an agent container it is mounted read-only and <see cref="WriteAtomicPrivate"/>
/// refuses it with a message naming the host command.
/// </summary>
public static class ConfigStore
{
    /// <summary>Raised for a settings.json write attempted inside an agent container.</summary>
    public sealed class SettingsReadOnlyException(string message) : IOException(message);

    /// <summary>Raised for a backends.json / backend-secrets.json write attempted inside an agent container.</summary>
    public sealed class BackendsReadOnlyException(string message) : IOException(message);

    public const string BackendsReadOnlyMessage =
        "backends are read-only inside the agent container; change them on the host with `openmono config backend add|remove|default ...` (the running agent picks the change up)";

    public const string TrustReadOnlyMessage =
        "trusted-workspaces.json is read-only inside the agent container; trust a workspace on the host with `openmono config trust grant <path>`";

    public const string SettingsReadOnlyMessage =
        "settings.json is read-only inside the agent container; change it on the host with `openmono config set <key> <value>` and restart the agent";

    /// <summary>
    /// Extra text for a failed settings write inside an agent container, where the user-level
    /// settings.json is mounted read-only; empty elsewhere.
    /// </summary>
    public static string WriteFailureHint(Exception ex)
        => ex is SettingsReadOnlyException ? ""
            : ex is IOException or UnauthorizedAccessException && InAgentContainer()
            ? $" ({SettingsReadOnlyMessage})"
            : "";

    /// <summary>
    /// True inside an agent session container, as declared by the launchers:
    /// OPENMONO_SETTINGS_READONLY=1 (compose, wrapper, host bridge), OPENMONO_IN_CONTAINER=1
    /// (wrapper) or OPENMONO_HOST_WORKSPACE (compose and the extension). The one-shot
    /// host-side <c>openmono config</c> containers set none of these for settings writes.
    /// </summary>
    public static bool InAgentContainer()
        => Environment.GetEnvironmentVariable("OPENMONO_SETTINGS_READONLY") == "1"
           || Environment.GetEnvironmentVariable("OPENMONO_IN_CONTAINER") == "1"
           || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE"));

    public static string UserSettingsPath(AppConfig config)
        => ConfigPaths.Settings(config.DataDirectory);

    public static string PreferencesPath(AppConfig config)
        => UserPreferences.PathFor(config.DataDirectory);

    /// <summary>
    /// Persist a profile under git.profiles in preferences.json (an existing profile of
    /// the same name is replaced). Older settings.json profiles are moved over first on
    /// the host. Throws <see cref="ArgumentException"/> when a field fails the
    /// preferences allowlist (e.g. an ssh_key outside ~/.ssh or the git-profiles dir).
    /// </summary>
    public static void UpsertGitProfile(AppConfig config, string name, GitProfile profile)
    {
        UserPreferences.MigrateFromSettings(config.DataDirectory);

        var node = new JsonObject();
        if (!string.IsNullOrEmpty(profile.Label)) node["label"] = profile.Label;
        node["type"] = profile.Type;
        if (!string.IsNullOrEmpty(profile.SshKey)) node["ssh_key"] = profile.SshKey;
        // A key passphrase is NEVER persisted (see GitProfile.Passphrase removal):
        // it is collected at use-time like sudo 'ask' and kept only in memory.
        if (!string.IsNullOrEmpty(profile.Token)) node["token"] = profile.Token;
        if (!string.IsNullOrEmpty(profile.TokenEnv)) node["token_env"] = profile.TokenEnv;
        if (!string.IsNullOrEmpty(profile.Host)) node["host"] = profile.Host;
        if (!string.IsNullOrEmpty(profile.User)) node["user"] = profile.User;
        if (!string.IsNullOrEmpty(profile.Email)) node["email"] = profile.Email;

        var problems = new List<string>();
        var probe = UserPreferences.Sanitize(new JsonObject
        {
            ["git"] = new JsonObject { ["profiles"] = new JsonObject { [name] = node.DeepClone() } },
        }, problems.Add);
        if (problems.Count > 0 || !probe.Profiles.ContainsKey(name))
            throw new ArgumentException(problems.Count > 0
                ? problems[0].Replace("WARNING: preferences.json: ", "")
                : $"invalid git profile '{name}'");

        // The file may gain a PAT through this path: preferences.json is written
        // owner-only (0600), atomically via temp+rename under a lock.
        UserPreferences.Update(config.DataDirectory, root =>
        {
            var git = root["git"] as JsonObject ?? new JsonObject();
            var profiles = git["profiles"] as JsonObject ?? new JsonObject();
            profiles[name] = node;
            git["profiles"] = profiles;
            root["git"] = git;
        });
    }

    /// <summary>
    /// Remove one profile (and <c>git.default</c> when it names it) from preferences.json.
    /// A profile that only settings.json still defines is removed there on the host; inside
    /// an agent container that write is refused with a message naming the host command.
    /// Returns false when no profile of that name existed (nothing changed).
    /// </summary>
    public static bool RemoveGitProfile(AppConfig config, string name)
    {
        var dataDir = config.DataDirectory;
        UserPreferences.MigrateFromSettings(dataDir);

        var removed = false;
        if (File.Exists(UserPreferences.PathFor(dataDir)))
            UserPreferences.Update(dataDir, root =>
            {
                if (root["git"] is not JsonObject git) return;
                if (git["profiles"] is JsonObject profiles && profiles.Remove(name)) removed = true;
                if (git["default"] is JsonValue d && d.GetValueKind() == JsonValueKind.String && d.GetValue<string>() == name)
                    git.Remove("default");
            });

        var path = UserSettingsPath(config);
        if (!File.Exists(path)) return removed;
        var root = LoadRoot(path);
        if (root["git"] is not JsonObject sgit) return removed;
        var inSettings = sgit["profiles"] is JsonObject sp && sp[name] is not null;
        var defaultInSettings = sgit["default"] is JsonValue sd && sd.GetValueKind() == JsonValueKind.String && sd.GetValue<string>() == name;
        if (!inSettings && !defaultInSettings) return removed;

        if (InAgentContainer())
            throw new SettingsReadOnlyException(
                $"git profile '{name}' is still defined in settings.json, which is read-only inside the agent container; " +
                $"remove it on the host with `openmono config unset git.profiles.{name}`");

        if (inSettings) ((JsonObject)sgit["profiles"]!).Remove(name);
        if (defaultInSettings) sgit.Remove("default");
        WriteAtomicPrivate(path, root.ToJsonString(JsonOptions.Indented));
        return removed || inSettings;
    }

    /// <summary>
    /// Set git.default (the profile selected for new sessions/containers) in preferences.json.
    /// </summary>
    public static void SetDefaultGitProfile(AppConfig config, string name)
    {
        if (!UserPreferences.IsValidProfileName(name))
            throw new ArgumentException($"invalid git profile name '{name}'");
        UserPreferences.MigrateFromSettings(config.DataDirectory);
        UserPreferences.Update(config.DataDirectory, root =>
        {
            var git = root["git"] as JsonObject ?? new JsonObject();
            git["default"] = name;
            root["git"] = git;
        });
    }

    /// <summary>
    /// Write <paramref name="content"/> to <paramref name="path"/> atomically
    /// (temp file in the same directory + rename) with owner-only mode (0600)
    /// set AT FILE CREATION, so the settings file — which routinely holds API
    /// keys and Git PATs — is never world-readable (not even for the window
    /// between write and chmod) and is never observed half-written.
    /// </summary>
    public static void WriteAtomicPrivate(string path, string content)
    {
        // Inside an agent container settings.json is a read-only mount; refuse up front
        // with a message that names the host command instead of an opaque EBUSY/EROFS.
        if (InAgentContainer() && ConfigPaths.IsConfigFileName(path))
            throw Path.GetFileName(path) switch
            {
                ConfigPaths.SettingsFile => new SettingsReadOnlyException(SettingsReadOnlyMessage),
                ConfigPaths.TrustFile => new SettingsReadOnlyException(TrustReadOnlyMessage),
                _ => new BackendsReadOnlyException(BackendsReadOnlyMessage),
            };
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.tmp-{Guid.NewGuid():N}");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            // UnixCreateMode sets the mode at open() (umask still masks it,
            // and every standard umask keeps 0600 intact).
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = File.Open(tmp, options))
            using (var writer = new StreamWriter(file))
                writer.Write(content);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    private static JsonObject LoadRoot(string path)
    {
        if (!File.Exists(path))
            return new JsonObject();

        // The existing file may contain keys this build doesn't model (or a
        // malformed value under one) — deserialize into a node, not a typed
        // object, so the save can never silently drop user settings.
        var node = JsonNode.Parse(File.ReadAllText(path));
        if (node is JsonObject obj)
            return obj;

        throw new JsonException(
            "settings.json does not contain a JSON object at the top level — refusing to overwrite it; edit it manually (see docs/GIT-AUTH.md)");
    }
}
