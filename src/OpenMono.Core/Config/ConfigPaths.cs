namespace OpenMono.Config;

/// <summary>
/// Where the four host-owned configuration files live: settings.json,
/// trusted-workspaces.json, backends.json and backend-secrets.json.
///
/// <para>
/// Layout: a sibling directory of the data directory, <c>&lt;data-dir&gt;-config</c>
/// (by default <c>~/.openmono-config/</c>). Agent containers mount it read-only as one
/// directory, so host-side atomic writes (temp file + rename) show up inside running
/// sessions; a single-file bind mount would keep showing the old inode. It sits beside
/// the data directory, not inside it, because agent containers mount the data directory
/// read-write: a directory inside it could be created or filled from a sandbox and then
/// adopted by the host.
/// </para>
///
/// <para>
/// The directory is in use once it holds settings.json (the host migration always
/// writes one). Until then every file is read and written at its legacy path in the data
/// directory, so hosts that have not migrated, and containers started by launchers that
/// do not mount the directory, keep working. Once it is in use the legacy paths are
/// never read: a file missing from the directory is treated as absent.
/// </para>
/// </summary>
public static class ConfigPaths
{
    public const string SettingsFile = "settings.json";
    public const string TrustFile = "trusted-workspaces.json";
    public const string BackendsFile = "backends.json";
    public const string SecretsFile = "backend-secrets.json";
    public const string DirSuffix = "-config";

    /// <summary>The four files that live in the configuration directory.</summary>
    public static readonly IReadOnlyList<string> Files = [SettingsFile, TrustFile, BackendsFile, SecretsFile];

    /// <summary>The configuration directory for <paramref name="dataDir"/>, whether or not it exists.</summary>
    public static string ConfigDir(string dataDir)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir)) + DirSuffix;

    /// <summary>True when the configuration directory exists and holds settings.json.</summary>
    public static bool UsesConfigDir(string dataDir)
    {
        try { return File.Exists(Path.Combine(ConfigDir(dataDir), SettingsFile)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The directory the configuration files are read from and written to.</summary>
    public static string Dir(string dataDir) => UsesConfigDir(dataDir) ? ConfigDir(dataDir) : dataDir;

    public static string For(string dataDir, string fileName) => Path.Combine(Dir(dataDir), fileName);
    public static string Settings(string dataDir) => For(dataDir, SettingsFile);
    public static string Trust(string dataDir) => For(dataDir, TrustFile);
    public static string Backends(string dataDir) => For(dataDir, BackendsFile);
    public static string Secrets(string dataDir) => For(dataDir, SecretsFile);

    /// <summary>True for one of the four configuration file names.</summary>
    public static bool IsConfigFileName(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var f in Files)
            if (string.Equals(f, name, StringComparison.Ordinal)) return true;
        return false;
    }
}
