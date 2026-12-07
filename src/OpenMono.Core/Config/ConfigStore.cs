using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Config;

/// <summary>
/// Write path for the user-level settings file (~/.openmono/settings.json).
/// The loader is read-only; this is the one place a runtime command (e.g. the
/// /git add wizard) can persist a setting. It edits the "git" section of the
/// existing JSON in place, preserving every other section and any comments the
/// user may have added, and never touches the git.default / session-selection
/// keys — only git.profiles.
/// </summary>
public static class ConfigStore
{
    /// <summary>
    /// Extra text for a failed settings write inside an agent container, where the user-level
    /// settings.json is mounted read-only; empty elsewhere.
    /// </summary>
    public static string WriteFailureHint(Exception ex)
        => ex is IOException or UnauthorizedAccessException && InAgentContainer()
            ? " (settings.json is read-only inside the agent container: change it on the host with `openmono config set ...` and restart the agent)"
            : "";

    private static bool InAgentContainer()
        => Environment.GetEnvironmentVariable("OPENMONO_IN_CONTAINER") == "1"
           || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE"))
           || File.Exists("/.dockerenv");

    public static string UserSettingsPath(AppConfig config)
        => Path.Combine(config.DataDirectory, "settings.json");

    /// <summary>
    /// Persist a profile under git.profiles in the user-level settings file.
    /// Existing top-level sections are preserved; an existing profile of the
    /// same name is replaced.
    /// </summary>
    public static void UpsertGitProfile(AppConfig config, string name, GitProfile profile)
    {
        var path = UserSettingsPath(config);
        Directory.CreateDirectory(config.DataDirectory);

        var root = LoadRoot(path);
        var git = root["git"] as JsonObject ?? new JsonObject();
        var profiles = git["profiles"] as JsonObject ?? new JsonObject();

        // Self-heal any profile rewritten here: drop a legacy stored passphrase
        // (pre-use-time-passphrase builds wrote one). Replacing the node below
        // also drops it for THIS profile; this clears it from the other profiles
        // the user touches without needing a separate migration or read path.
        if (profiles is JsonObject existingProfiles)
            foreach (var (_, pEl) in existingProfiles)
                if (pEl is JsonObject po) po.Remove("passphrase");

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

        profiles[name] = node;
        git["profiles"] = profiles;
        root["git"] = git;

        // The file may gain a PAT through this path — the whole settings file is
        // written owner-only (0600), atomically via temp+rename so a concurrent
        // reader never sees a truncated file and the secret never exists under
        // a wider mode, even transiently.
        WriteAtomicPrivate(path, root.ToJsonString(JsonOptions.Indented));
    }

    /// <summary>
    /// Remove one profile from git.profiles. When <c>git.default</c> points at the
    /// removed profile the key is dropped too, so the file can never point at a ghost.
    /// Preserves every other section and key, exactly like <see cref="UpsertGitProfile"/>.
    /// Returns false when no profile of that name existed (nothing changed).
    /// </summary>
    public static bool RemoveGitProfile(AppConfig config, string name)
    {
        var path = UserSettingsPath(config);
        if (!File.Exists(path)) return false;

        var root = LoadRoot(path);
        if (root["git"] is not JsonObject git) return false;
        if (git["profiles"] is not JsonObject profiles) return false;
        if (profiles[name] is null) return false;

        profiles.Remove(name);
        if (git.TryGetPropertyValue("default", out var def) &&
            def?.GetValueKind() == JsonValueKind.String &&
            def.GetValue<string>() == name)
            git.Remove("default");

        WriteAtomicPrivate(path, root.ToJsonString(JsonOptions.Indented));
        return true;
    }

    /// <summary>
    /// Set the git.default key in the user-level settings file (the profile selected
    /// for new sessions/containers). Preserves every other section and key, exactly
    /// like <see cref="UpsertGitProfile"/>.
    /// </summary>
    public static void SetDefaultGitProfile(AppConfig config, string name)
    {
        var path = UserSettingsPath(config);
        Directory.CreateDirectory(config.DataDirectory);

        var root = LoadRoot(path);
        var git = root["git"] as JsonObject ?? new JsonObject();
        git["default"] = name;
        root["git"] = git;

        WriteAtomicPrivate(path, root.ToJsonString(JsonOptions.Indented));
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
