using FluentAssertions;
using OpenMono.Session;
using Xunit;

namespace OpenMono.Tests.Session;

public class ContentCacheTests : IDisposable
{
    private readonly string _dataDir =
        Path.Combine(Path.GetTempPath(), "oma-cache-" + Guid.NewGuid().ToString("N"));

    public ContentCacheTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); }
        catch { /* best effort */ }
    }

    private void WriteSessionFile(string sessionId, string text)
    {
        var sessionsDir = Path.Combine(_dataDir, "sessions");
        Directory.CreateDirectory(sessionsDir);
        File.WriteAllText(Path.Combine(sessionsDir, $"2026-12-01_{sessionId}.jsonl"), text);
    }

    private static void AgeFile(string path, TimeSpan age, DateTime nowUtc) =>
        File.SetLastWriteTimeUtc(path, nowUtc - age);

    private static void AgeDir(string path, TimeSpan age, DateTime nowUtc) =>
        Directory.SetLastWriteTimeUtc(path, nowUtc - age);

    private string CacheDir(string? sessionId) => ContentCache.SessionDir(_dataDir, sessionId);

    [Fact]
    public void SessionDir_IsPerSession_AndUnsafeIdsGoToUnscoped()
    {
        CacheDir("sess_abc").Should().Be(Path.Combine(_dataDir, "content-cache", "sess_abc"));
        CacheDir("../x").Should().Be(Path.Combine(_dataDir, "content-cache", "unscoped"));
        CacheDir(null).Should().Be(Path.Combine(_dataDir, "content-cache", "unscoped"));
    }

    [Fact]
    public void DeleteForSession_RemovesOnlyThatSession()
    {
        var a = CacheDir("sess_a");
        var b = CacheDir("sess_b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "x.txt"), "a");
        File.WriteAllText(Path.Combine(b, "y.txt"), "b");

        ContentCache.DeleteForSession(_dataDir, "sess_a");

        Directory.Exists(a).Should().BeFalse();
        Directory.Exists(b).Should().BeTrue();
    }

    [Fact]
    public void Prune_DeletesOrphanDirsPastGrace_KeepsLiveAndRecent()
    {
        var now = DateTime.UtcNow;
        WriteSessionFile("sess_live", "{}");

        var live = CacheDir("sess_live");
        Directory.CreateDirectory(live);
        var liveFile = Path.Combine(live, "big.txt");
        File.WriteAllText(liveFile, new string('x', 100));
        AgeFile(liveFile, TimeSpan.FromDays(30), now);
        AgeDir(live, TimeSpan.FromDays(30), now);

        var gone = CacheDir("sess_gone");
        Directory.CreateDirectory(gone);
        var goneFile = Path.Combine(gone, "old.txt");
        File.WriteAllText(goneFile, new string('y', 200));
        AgeFile(goneFile, TimeSpan.FromDays(3), now);
        AgeDir(gone, TimeSpan.FromDays(3), now);

        var fresh = CacheDir("sess_new");
        Directory.CreateDirectory(fresh);
        AgeDir(fresh, TimeSpan.FromHours(1), now);

        var report = ContentCache.Prune(_dataDir, now);

        Directory.Exists(gone).Should().BeFalse();
        Directory.Exists(live).Should().BeTrue();
        Directory.Exists(fresh).Should().BeTrue();
        report.OrphanDirsDeleted.Should().Be(1);
        report.BytesFreed.Should().Be(200);
    }

    [Fact]
    public void Prune_LooseFiles_KeepsReferenced_DeletesOldUnreferenced()
    {
        var now = DateTime.UtcNow;
        var root = ContentCache.Root(_dataDir);
        Directory.CreateDirectory(root);

        var a = Path.Combine(root, "a.txt");
        var b = Path.Combine(root, "b.txt");
        var c = Path.Combine(root, "c.txt");
        File.WriteAllText(a, "a");
        File.WriteAllText(b, "b");
        File.WriteAllText(c, "c");
        AgeFile(a, TimeSpan.FromDays(30), now);
        AgeFile(b, TimeSpan.FromDays(30), now);
        AgeFile(c, TimeSpan.FromDays(1), now);

        WriteSessionFile("sess_1", $"path: /home/u/.openmono/content-cache/a.txt");

        var report = ContentCache.Prune(_dataDir, now);

        File.Exists(a).Should().BeTrue();
        File.Exists(b).Should().BeFalse();
        File.Exists(c).Should().BeTrue();
        report.LooseFilesDeleted.Should().Be(1);
    }

    [Fact]
    public void Prune_LooseFiles_OverSizeCap_DeletesOldestUnreferencedFirst()
    {
        var now = DateTime.UtcNow;
        var root = ContentCache.Root(_dataDir);
        Directory.CreateDirectory(root);

        var oldest = Path.Combine(root, "old.txt");
        var middle = Path.Combine(root, "mid.txt");
        var newest = Path.Combine(root, "new.txt");
        File.WriteAllText(oldest, new string('a', 400));
        File.WriteAllText(middle, new string('b', 400));
        File.WriteAllText(newest, new string('c', 400));
        AgeFile(oldest, TimeSpan.FromHours(3), now);
        AgeFile(middle, TimeSpan.FromHours(2), now);
        AgeFile(newest, TimeSpan.FromHours(1), now);

        var report = ContentCache.Prune(_dataDir, now, maxLooseBytes: 900);

        File.Exists(oldest).Should().BeFalse();
        File.Exists(middle).Should().BeTrue();
        File.Exists(newest).Should().BeTrue();
        report.LooseFilesDeleted.Should().Be(1);
    }
}