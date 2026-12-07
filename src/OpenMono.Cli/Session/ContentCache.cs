using System.Text.RegularExpressions;
using OpenMono.Utils;

namespace OpenMono.Session;

/// <summary>
/// Owns the content-cache directory under the data directory: per-session
/// subdirectories for spilled tool results and oversized user input. Pruning
/// only ever removes OMA's own spilled user-input paste files (user-input_*.txt);
/// any other content in the cache is never deleted.
/// </summary>
public static class ContentCache
{
    public const string DirName = "content-cache";

    public static string Root(string dataDirectory) => Path.Combine(dataDirectory, DirName);

    public static string SessionDir(string dataDirectory, string? sessionId) =>
        Path.Combine(Root(dataDirectory), IsSafeId(sessionId) ? sessionId! : "unscoped");

    private static readonly Regex SpilledUserInputPattern =
        new("^user-input_[A-Za-z0-9_.-]+\\.txt$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool IsSpilledUserInput(string fileName) =>
        SpilledUserInputPattern.IsMatch(fileName);

    private static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-');

    public static void DeleteForSession(string dataDirectory, string sessionId)
    {
        if (!IsSafeId(sessionId)) return;
        var dir = SessionDir(dataDirectory, sessionId);
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"[OMA_CACHE] content-cache delete failed for session {sessionId}: {ex.Message}");
        }
    }

    public sealed record PruneReport(int OrphanDirsDeleted, int LooseFilesDeleted, long BytesFreed, int FilesKept);

    public static PruneReport Prune(string dataDirectory, DateTime nowUtc,
        TimeSpan? orphanGrace = null, TimeSpan? looseMaxAge = null, long maxLooseBytes = 256L * 1024 * 1024)
    {
        orphanGrace ??= TimeSpan.FromDays(1);
        looseMaxAge ??= TimeSpan.FromDays(14);

        var root = Root(dataDirectory);
        if (!Directory.Exists(root))
            return new PruneReport(0, 0, 0, 0);

        var liveIds = CollectLiveSessionIds(dataDirectory);

        var orphanDirsDeleted = 0;
        var looseFilesDeleted = 0;
        var bytesFreed = 0L;
        var filesKept = 0;

        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (name == "unscoped" || liveIds.Contains(name))
            {
                filesKept += CountFiles(dir);
                continue;
            }

            var newest = NewestWriteTimeUtc(dir);
            if (newest is null || nowUtc - newest.Value <= orphanGrace.Value)
            {
                filesKept += CountFiles(dir);
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (!IsSpilledUserInput(Path.GetFileName(file))) continue;
                    try
                    {
                        var length = new FileInfo(file).Length;
                        File.Delete(file);
                        bytesFreed += length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Debug($"[OMA_CACHE] content-cache orphan file delete failed '{file}': {ex.Message}");
                    }
                }
                Directory.Delete(dir, recursive: false);
                orphanDirsDeleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"[OMA_CACHE] content-cache orphan dir delete failed '{dir}': {ex.Message}");
            }
        }

        var looseFiles = CollectLooseFiles(root);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var referencedBuilt = false;
        var looseBytes = looseFiles.Where(f => IsSpilledUserInput(Path.GetFileName(f.Path))).Sum(f => f.Length);
        var looseCutoff = nowUtc - looseMaxAge.Value;

        foreach (var file in looseFiles)
        {
            if (!IsSpilledUserInput(Path.GetFileName(file.Path)))
            {
                filesKept++;
                continue;
            }

            var age = nowUtc - file.LastWriteTimeUtc;
            var tooOld = age > looseMaxAge.Value;
            var overCap = looseBytes > maxLooseBytes;

            if (!referencedBuilt && (tooOld || overCap))
            {
                referenced = BuildReferencedSet(dataDirectory);
                referencedBuilt = true;
            }

            if (referencedBuilt && referenced.Contains(Path.GetFileName(file.Path)))
            {
                filesKept++;
                continue;
            }

            if (!tooOld)
            {
                filesKept++;
                continue;
            }

            try
            {
                File.Delete(file.Path);
                looseFilesDeleted++;
                bytesFreed += file.Length;
                looseBytes -= file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"[OMA_CACHE] content-cache loose file delete failed '{file.Path}': {ex.Message}");
            }
        }

        if (referencedBuilt && looseBytes > maxLooseBytes)
        {
            var remaining = looseFiles
                .Where(f => IsSpilledUserInput(Path.GetFileName(f.Path))
                    && File.Exists(f.Path) && !referenced.Contains(Path.GetFileName(f.Path)))
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();
            foreach (var file in remaining)
            {
                if (looseBytes <= maxLooseBytes) break;
                try
                {
                    File.Delete(file.Path);
                    looseFilesDeleted++;
                    bytesFreed += file.Length;
                    looseBytes -= file.Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Debug($"[OMA_CACHE] content-cache loose file delete failed '{file.Path}': {ex.Message}");
                }
            }
        }

        if (orphanDirsDeleted > 0 || looseFilesDeleted > 0)
            Log.Info($"[OMA_CACHE] content-cache prune: orphanDirsDeleted={orphanDirsDeleted}, " +
                $"looseFilesDeleted={looseFilesDeleted}, bytesFreed={bytesFreed}, filesKept={filesKept}");

        return new PruneReport(orphanDirsDeleted, looseFilesDeleted, bytesFreed, filesKept);
    }

    public static void PruneInBackground(string dataDirectory) =>
        _ = Task.Run(() =>
        {
            try { Prune(dataDirectory, DateTime.UtcNow); }
            catch (Exception ex) { Log.Debug($"[OMA_CACHE] content-cache background prune failed: {ex.Message}"); }
        });

    private static HashSet<string> CollectLiveSessionIds(string dataDirectory)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var sessionsDir = Path.Combine(dataDirectory, "sessions");
        try
        {
            if (!Directory.Exists(sessionsDir)) return ids;
            foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.jsonl"))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".journal.jsonl", StringComparison.Ordinal)) continue;
                var idx = name.IndexOf('_');
                if (idx < 0 || idx == name.Length - 1) continue;
                ids.Add(name[(idx + 1)..^".jsonl".Length]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"[OMA_CACHE] content-cache live session scan failed: {ex.Message}");
        }
        return ids;
    }

    private static HashSet<string> BuildReferencedSet(string dataDirectory)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var sessionsDir = Path.Combine(dataDirectory, "sessions");
        try
        {
            if (!Directory.Exists(sessionsDir)) return referenced;
            foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.jsonl"))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 64L * 1024 * 1024) continue;
                    foreach (Match m in Regex.Matches(File.ReadAllText(file),
                        @"content-cache[/\\]+(?:[A-Za-z0-9_-]+[/\\]+)?([A-Za-z0-9_.-]+\.txt)"))
                        referenced.Add(m.Groups[1].Value);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Debug($"[OMA_CACHE] content-cache reference scan failed '{file}': {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"[OMA_CACHE] content-cache reference scan failed: {ex.Message}");
        }
        return referenced;
    }

    private static List<(string Path, long Length, DateTime LastWriteTimeUtc)> CollectLooseFiles(string root)
    {
        var files = new List<(string, long, DateTime)>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(root))
            {
                var info = new FileInfo(file);
                files.Add((file, info.Length, info.LastWriteTimeUtc));
            }
            var unscoped = Path.Combine(root, "unscoped");
            if (Directory.Exists(unscoped))
                foreach (var file in Directory.EnumerateFiles(unscoped))
                {
                    var info = new FileInfo(file);
                    files.Add((file, info.Length, info.LastWriteTimeUtc));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"[OMA_CACHE] content-cache loose file scan failed: {ex.Message}");
        }
        return files;
    }

    private static int CountFiles(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count(); }
        catch { return 0; }
    }

    private static DateTime? NewestWriteTimeUtc(string dir)
    {
        DateTime? newest = null;
        try
        {
            newest = Directory.GetLastWriteTimeUtc(dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var t = File.GetLastWriteTimeUtc(file);
                if (newest is null || t > newest.Value) newest = t;
            }
        }
        catch { }
        return newest;
    }

    private static long DirectorySizeBytes(string dir)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                total += new FileInfo(file).Length;
        }
        catch { }
        return total;
    }
}