namespace OpenMono.Config;

/// <summary>
/// Host-side move of the configuration files into <see cref="ConfigPaths.ConfigDir"/>
/// (see <see cref="ConfigPaths"/> for the layout and why it is a sibling directory).
///
/// <para>
/// <see cref="Migrate"/> is idempotent. On the first run it copies each existing file
/// into a staging directory (0700, files 0600), keeps a copy of the originals under
/// <c>backups/layout-&lt;UTC timestamp&gt;/</c> inside the new directory, seeds
/// settings.json and trusted-workspaces.json when they did not exist, and renames the
/// staging directory into place. Every run then makes each legacy name in the data
/// directory a relative symlink into the configuration directory, so older tools that
/// read the legacy paths still see the current files. A legacy name that is no longer
/// that symlink (an older tool, or a sandbox, replaced it) is moved aside to
/// <c>backups/stray-&lt;UTC timestamp&gt;/</c> and never read.
/// </para>
///
/// <para>
/// Only the host runs it: it refuses inside agent containers, and inside any container
/// at all (a one-shot <c>openmono config</c> container may not mount the configuration
/// directory, so it cannot tell the layouts apart).
/// </para>
/// </summary>
public static class ConfigLayout
{
    public enum Outcome { NothingToDo, Migrated, Repaired, Refused, Failed }

    public sealed record Result(Outcome Outcome, string Message, string? BackupDir = null,
        IReadOnlyList<string>? Moved = null, IReadOnlyList<string>? Stray = null);

    public const string EmptyTrustStore = "{\n  \"version\": 1,\n  \"workspaces\": {}\n}\n";

    /// <summary>Overridable for tests: true when running inside any container.</summary>
    public static Func<bool> InsideContainer { get; set; } = () => File.Exists("/.dockerenv");

    public static Result Migrate(string dataDir, Action<string>? warn = null)
    {
        if (ConfigStore.InAgentContainer() || InsideContainer())
            return new Result(Outcome.Refused,
                "run this on the host: the configuration directory is moved by the launcher, the host bridge or `openmono config migrate --layout` on the host");
        try
        {
            Directory.CreateDirectory(dataDir);
            var cfg = ConfigPaths.ConfigDir(dataDir);
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            var moved = new List<string>();
            string? backupDir = null;
            var migrated = false;

            if (!ConfigPaths.UsesConfigDir(dataDir))
            {
                if (Directory.Exists(cfg) && Directory.EnumerateFileSystemEntries(cfg).Any())
                    return new Result(Outcome.Failed,
                        $"{cfg} exists but has no {ConfigPaths.SettingsFile}; move it aside and retry");

                var stage = cfg + ".tmp-" + Guid.NewGuid().ToString("N");
                CreatePrivateDir(stage);
                try
                {
                    var backup = Path.Combine(stage, "backups", "layout-" + stamp);
                    CreatePrivateDir(Path.Combine(stage, "backups"));
                    CreatePrivateDir(backup);
                    foreach (var name in ConfigPaths.Files)
                    {
                        var legacy = Path.Combine(dataDir, name);
                        if (!File.Exists(legacy)) continue;
                        var content = File.ReadAllBytes(legacy);
                        WritePrivate(Path.Combine(stage, name), content);
                        WritePrivate(Path.Combine(backup, name), content);
                        moved.Add(name);
                    }
                    if (!File.Exists(Path.Combine(stage, ConfigPaths.SettingsFile)))
                        WritePrivate(Path.Combine(stage, ConfigPaths.SettingsFile), "{}\n"u8.ToArray());
                    if (!File.Exists(Path.Combine(stage, ConfigPaths.TrustFile)))
                        WritePrivate(Path.Combine(stage, ConfigPaths.TrustFile), System.Text.Encoding.UTF8.GetBytes(EmptyTrustStore));

                    // An empty directory here was created by a bind mount of a missing path.
                    if (Directory.Exists(cfg)) Directory.Delete(cfg);
                    Directory.Move(stage, cfg);
                    migrated = true;
                    backupDir = Path.Combine(cfg, "backups", "layout-" + stamp);
                }
                catch (IOException) when (ConfigPaths.UsesConfigDir(dataDir))
                {
                    // Another host process migrated first; fall through to the link repair.
                }
                finally
                {
                    if (Directory.Exists(stage))
                        try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }

            var stray = RepairLinks(dataDir, cfg, stamp, migrated, warn);
            if (migrated)
                return new Result(Outcome.Migrated,
                    $"moved {(moved.Count == 0 ? "no existing files" : string.Join(", ", moved))} to {cfg} (backup: {Path.GetRelativePath(cfg, backupDir!)})",
                    backupDir, moved, stray);
            return stray.Count > 0
                ? new Result(Outcome.Repaired, $"restored the links to {cfg}; set aside: {string.Join(", ", stray)}", null, moved, stray)
                : new Result(Outcome.NothingToDo, $"the configuration already lives in {cfg}", null, moved, stray);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke($"could not move the configuration files to {ConfigPaths.ConfigDir(dataDir)}: {ex.Message}");
            return new Result(Outcome.Failed, ex.Message);
        }
    }

    private static List<string> RepairLinks(string dataDir, string cfg, string stamp, bool justMigrated, Action<string>? warn)
    {
        var stray = new List<string>();
        foreach (var name in ConfigPaths.Files)
        {
            if (!File.Exists(Path.Combine(cfg, name))) continue;
            var legacy = Path.Combine(dataDir, name);
            var target = Path.Combine("..", Path.GetFileName(cfg), name);
            var info = new FileInfo(legacy);
            if (info.LinkTarget == target) continue;
            if (Directory.Exists(legacy) && info.LinkTarget is null)
            {
                warn?.Invoke($"{legacy} is a directory; it is not used (the file lives in {cfg})");
                continue;
            }
            // Right after the move the originals are in the backup: replace them in place.
            if (!justMigrated && (info.Exists || info.LinkTarget is not null))
            {
                var asideDir = Path.Combine(cfg, "backups", "stray-" + stamp);
                CreatePrivateDir(Path.Combine(cfg, "backups"));
                CreatePrivateDir(asideDir);
                File.Move(legacy, Path.Combine(asideDir, name), overwrite: true);
                stray.Add(name);
                warn?.Invoke($"{legacy} was replaced by another file; it was set aside in {asideDir} and is not used. " +
                             $"The current file is {Path.Combine(cfg, name)}.");
            }
            var tmp = Path.Combine(dataDir, $".{name}.lnk-{Guid.NewGuid():N}");
            File.CreateSymbolicLink(tmp, target);
            File.Move(tmp, legacy, overwrite: true);
        }
        return stray;
    }

    /// <summary>
    /// Inside an agent container (OPENMONO_SETTINGS_READONLY=1, Linux): a warning when the
    /// configuration directory is in use but not mounted read-only, or when the host moved
    /// the files but this container does not mount the directory. Null when all is well.
    /// </summary>
    public static string? ContainerMountWarning(string dataDir, string mountInfoPath = "/proc/self/mountinfo")
    {
        if (Environment.GetEnvironmentVariable("OPENMONO_SETTINGS_READONLY") != "1") return null;
        try
        {
            var cfg = ConfigPaths.ConfigDir(dataDir);
            if (!ConfigPaths.UsesConfigDir(dataDir))
            {
                var link = new FileInfo(Path.Combine(dataDir, ConfigPaths.SettingsFile)).LinkTarget;
                return link is not null && link.Contains(Path.GetFileName(cfg), StringComparison.Ordinal)
                    ? $"the host keeps settings and backends in ~/{Path.GetFileName(cfg)}/ but this container does not mount it; " +
                      "update the launcher or extension so it mounts that directory read-only"
                    : null;
            }
            if (!File.Exists(mountInfoPath)) return null;
            foreach (var line in File.ReadLines(mountInfoPath))
            {
                var f = line.Split(' ');
                if (f.Length < 6 || f[4] != cfg) continue;
                return f[5].Split(',').Contains("ro")
                    ? null
                    : $"~/{Path.GetFileName(cfg)}/ is writable inside this container; the launcher should mount it read-only";
            }
            return $"~/{Path.GetFileName(cfg)}/ is not a read-only mount in this container; the launcher should mount it read-only";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void CreatePrivateDir(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void WritePrivate(string path, byte[] content)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(path, options);
        fs.Write(content);
        fs.Flush(flushToDisk: true);
    }
}
