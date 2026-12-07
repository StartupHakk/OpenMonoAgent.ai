using System.Text.Json.Nodes;
using OpenMono.Config;
using OpenMono.Utils;

namespace OpenMono.Llm;

/// <summary>
/// Moves the default backend key (<c>llm.api_key</c>) out of <c>settings.json</c> into
/// <c>backend-secrets.json</c> (entry <c>default</c>, 0600), the same way named backend keys
/// were moved out of <c>backends.json</c>.
/// <para>
/// Idempotent. Before <c>settings.json</c> is changed a timestamped 0600 copy is kept beside
/// it. When the secrets file already holds a DIFFERENT default key, nothing is changed and a
/// warning names both files (never the values): which one is right is the user's call.
/// After migration <see cref="ConfigLoader"/> reads the key from the secrets file.
/// </para>
/// </summary>
public static class DefaultKeyMigration
{
    public enum Outcome { NothingToDo, Migrated, AlreadyInSecrets, Conflict, Failed }

    public static Outcome Run(string dataDirectory, Action<string>? warn = null)
    {
        var settingsPath = OpenMono.Config.ConfigPaths.Settings(dataDirectory);
        var secretsPath = OpenMono.Config.ConfigPaths.Secrets(dataDirectory);
        try
        {
            if (!File.Exists(settingsPath))
                return Outcome.NothingToDo;

            var text = File.ReadAllText(settingsPath);
            if (JsonNode.Parse(text) is not JsonObject root
                || root["llm"] is not JsonObject llm
                || !llm.ContainsKey("api_key"))
                return Outcome.NothingToDo;

            var key = llm["api_key"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

            if (!BackendSecretsFile.TryLoad(secretsPath, out var secrets))
            {
                warn?.Invoke($"llm.api_key stays in {settingsPath}: {secretsPath} could not be read.");
                return Outcome.Failed;
            }

            var outcome = Outcome.AlreadyInSecrets;
            if (!string.IsNullOrEmpty(key))
            {
                if (secrets.TryGetValue(BackendRegistry.DefaultBackendName, out var existing)
                    && !string.IsNullOrEmpty(existing))
                {
                    if (!string.Equals(existing, key, StringComparison.Ordinal))
                    {
                        warn?.Invoke($"llm.api_key in {settingsPath} differs from the 'default' key in {secretsPath}; " +
                                     "neither was changed. Keep the right one with 'openmono config set llm.api_key <key>'.");
                        return Outcome.Conflict;
                    }
                }
                else
                {
                    BackendSecretsFile.Set(secretsPath, BackendRegistry.DefaultBackendName, key);
                    outcome = Outcome.Migrated;
                }
            }

            // Key is safely in the secrets file (or the field was empty): back up, then strip.
            Backup(settingsPath, text);
            llm.Remove("api_key");
            ConfigStore.WriteAtomicPrivate(settingsPath,
                root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Log.Info($"Default backend key moved from {settingsPath} to {secretsPath}.");
            return string.IsNullOrEmpty(key) ? Outcome.NothingToDo : outcome;
        }
        catch (Exception ex)
        {
            // Type name only: a parser message could quote part of the file.
            warn?.Invoke($"llm.api_key was not moved out of {settingsPath} ({ex.GetType().Name}).");
            return Outcome.Failed;
        }
    }

    private static void Backup(string settingsPath, string text)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var backup = $"{settingsPath}.bak-{stamp}-pre-key-migration";
        if (File.Exists(backup)) return;
        ConfigStore.WriteAtomicPrivate(backup, text);
    }
}
