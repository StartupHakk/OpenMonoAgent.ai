using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenMono.Tools;

namespace OpenMono.Session;

public sealed class ArtifactStore : IDisposable
{

    public const int DefaultLargeOutputThreshold = 16_000;

    private const int PreviewHeadLines = 60;
    private const int PreviewTailLines = 40;
    private const int PreviewHeadCharCap = 6_000;
    private const int PreviewTailCharCap = 6_000;
    private const string LineCutMarker = "…[line cut]";

    private static readonly Regex ValidArtifactIdPattern =
        new("^[-a-z0-9_]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _dataDirectory;
    private readonly Func<string> _sessionIdProvider;
    private readonly object _directoryLock = new();
    private string _artifactDirectory;
    private string _directorySessionId;
    private readonly int _largeOutputThreshold;
    private readonly ConcurrentDictionary<string, ArtifactMetadata> _artifacts = new();
    private bool _disposed;

    public ArtifactStore(string sessionId, string dataDirectory, int? largeOutputThreshold = null)
        : this(() => sessionId, dataDirectory, largeOutputThreshold)
    {
    }

    /// <summary>
    /// Store that follows the session's current id. <c>/clear</c> gives a live session a new id,
    /// and <c>ReadOutput</c> looks files up under the session's current id, so a store pinned to
    /// the id it was built with would write where ReadOutput never looks.
    /// </summary>
    public ArtifactStore(Func<string> sessionIdProvider, string dataDirectory, int? largeOutputThreshold = null)
    {
        _largeOutputThreshold = largeOutputThreshold ?? DefaultLargeOutputThreshold;
        _dataDirectory = dataDirectory;
        _sessionIdProvider = sessionIdProvider;
        _directorySessionId = sessionIdProvider();
        _artifactDirectory = OpenDirectory(_directorySessionId);
    }

    private string OpenDirectory(string sessionId)
    {
        var directory = Path.Combine(_dataDirectory, "artifacts", sessionId);
        try
        {
            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            directory = Path.Combine(Path.GetTempPath(), "openmono", "artifacts", sessionId);
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public static ArtifactStore ForSession(SessionState session, string dataDirectory)
    {
        var unnamed = Guid.NewGuid().ToString("N")[..8];
        return new ArtifactStore(() => string.IsNullOrEmpty(session.Id) ? unnamed : session.Id, dataDirectory);
    }

    public int LargeOutputThreshold => _largeOutputThreshold;

    public string ArtifactDirectory
    {
        get
        {
            lock (_directoryLock)
            {
                var id = _sessionIdProvider();
                if (!string.Equals(id, _directorySessionId, StringComparison.Ordinal))
                {
                    _artifactDirectory = OpenDirectory(id);
                    _directorySessionId = id;
                }
                return _artifactDirectory;
            }
        }
    }

    /// <summary>
    /// Resolves an artifact id to its on-disk path, checking the primary data
    /// directory and the temp fallback. The id is validated against
    /// <c>^[-a-z0-9_]+$</c> so it can never traverse outside the session's
    /// artifacts directory. Returns null when the id is invalid or the file
    /// exists in neither location.
    /// </summary>
    public static string? ResolveArtifactPath(string dataDirectory, string sessionId, string artifactId)
    {
        if (string.IsNullOrEmpty(artifactId) || !ValidArtifactIdPattern.IsMatch(artifactId))
            return null;

        var primary = Path.Combine(dataDirectory, "artifacts", sessionId, artifactId + ".txt");
        if (File.Exists(primary))
            return primary;

        var fallback = Path.Combine(
            Path.GetTempPath(), "openmono", "artifacts", sessionId, artifactId + ".txt");
        if (File.Exists(fallback))
            return fallback;

        return null;
    }

    /// <summary>One saved artifact: its id and size on disk.</summary>
    public readonly record struct ArtifactListing(string Id, long Bytes);

    /// <summary>
    /// Lists the artifacts this session actually saved (primary data directory plus the temp
    /// fallback), newest first. Used to give <c>ReadOutput</c> an actionable "valid ids are…"
    /// error. Never throws; an unreadable directory simply contributes nothing.
    /// </summary>
    public static IReadOnlyList<ArtifactListing> ListArtifacts(string dataDirectory, string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return [];

        var found = new Dictionary<string, (long Bytes, DateTime Modified)>(StringComparer.Ordinal);
        foreach (var dir in new[]
                 {
                     Path.Combine(dataDirectory, "artifacts", sessionId),
                     Path.Combine(Path.GetTempPath(), "openmono", "artifacts", sessionId),
                 })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.txt"))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (!ValidArtifactIdPattern.IsMatch(id) || found.ContainsKey(id)) continue;
                    var info = new FileInfo(file);
                    found[id] = (info.Length, info.LastWriteTimeUtc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a directory we cannot read has no listable artifacts.
            }
        }

        return found
            .OrderByDescending(kv => kv.Value.Modified)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new ArtifactListing(kv.Key, kv.Value.Bytes))
            .ToList();
    }

    public ToolResult PersistAndReplace(ToolResult result, string toolName)
    {
        var content = result.ModelPreview;
        if (content.Length <= _largeOutputThreshold)
            return result;

        var artifactId = GenerateArtifactId(toolName, content);
        var artifactPath = Path.Combine(ArtifactDirectory, $"{artifactId}.txt");

        try
        {
            // No-BOM UTF-8: the artifact must contain the output bytes exactly.
            File.WriteAllText(artifactPath, content, new UTF8Encoding(false));
        }
        catch (UnauthorizedAccessException)
        {
            return result;
        }
        catch (IOException)
        {
            return result;
        }

        var bytes = new FileInfo(artifactPath).Length;

        var metadata = new ArtifactMetadata(
            Id: artifactId,
            ToolName: toolName,
            Path: artifactPath,
            Bytes: bytes,
            CreatedAt: DateTime.UtcNow,
            ContentHash: ComputeHash(content));
        _artifacts[artifactId] = metadata;

        var artifactRef = new ArtifactRef(
            Id: artifactId,
            Kind: ClassifyArtifactKind(toolName),
            Bytes: bytes,
            Path: artifactPath);

        var preview = BuildPreview(content, artifactId, artifactPath, bytes, result.Class);

        return result with
        {
            ModelPreview = preview,
            Artifacts = [.. result.Artifacts, artifactRef],
        };
    }

    public string? GetContent(string artifactId)
    {
        if (!_artifacts.TryGetValue(artifactId, out var metadata))
            return null;

        if (!File.Exists(metadata.Path))
            return null;

        return File.ReadAllText(metadata.Path, Encoding.UTF8);
    }

    public ArtifactMetadata? GetMetadata(string artifactId) =>
        _artifacts.TryGetValue(artifactId, out var metadata) ? metadata : null;

    public IReadOnlyList<ArtifactMetadata> ListArtifacts() =>
        _artifacts.Values.ToList();

    public int CleanupOldArtifacts(TimeSpan maxAge)
    {
        var cutoff = DateTime.UtcNow - maxAge;
        var removed = 0;

        foreach (var (id, metadata) in _artifacts)
        {
            if (metadata.CreatedAt < cutoff)
            {
                if (_artifacts.TryRemove(id, out _))
                {
                    try { File.Delete(metadata.Path); } catch {  }
                    removed++;
                }
            }
        }

        return removed;
    }

    public long TotalBytes => _artifacts.Values.Sum(m => m.Bytes);

    public int Count => _artifacts.Count;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

    }

    private static string GenerateArtifactId(string toolName, string content)
    {
        var hash = ComputeHash($"{toolName}:{content}");
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        return $"{toolName.ToLowerInvariant()}_{timestamp}_{hash[..8]}";
    }

    private static string ComputeHash(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string ClassifyArtifactKind(string toolName) => toolName switch
    {
        "FileRead" => "file_content",
        "Grep" => "grep_matches",
        "Glob" => "file_list",
        "Bash" => "command_output",
        "WebFetch" => "web_content",
        _ when toolName.StartsWith("mcp__") => "mcp_response",
        _ => "tool_output"
    };

    /// <summary>
    /// Builds a model-facing preview for persisted large output: a header with
    /// byte/line/status counts and the artifact reference, the head lines, an
    /// omission marker, the tail lines (where errors usually live), and a footer
    /// explaining how to page through the rest. Content is opaque text — never
    /// parsed. Head and tail parts are each char-capped so a few giant lines
    /// cannot blow the preview budget; cuts land on char boundaries without
    /// splitting a UTF-16 surrogate pair and are marked with "…[line cut]".
    /// </summary>
    public static string BuildPreview(string content, string artifactId, string artifactPath, long bytes, ResultClass cls)
    {
        var lines = content.Split('\n');
        var totalLines = lines.Length;

        var header = $"[output truncated: {bytes} bytes, {totalLines} lines, status={cls}; " +
                     $"full output saved as artifact {artifactId} at {artifactPath}]";
        var footer = $"[read the rest with ReadOutput {{\"id\":\"{artifactId}\",\"offset\":<line>,\"limit\":<n>}} " +
                     $"or {{\"id\":\"{artifactId}\",\"pattern\":\"<regex>\"}}]";

        string body;
        if (totalLines > PreviewHeadLines + PreviewTailLines)
        {
            var (head, headLines) = TakeHeadLines(lines);
            var (tail, tailLines) = TakeTailLines(lines);
            var omittedLines = totalLines - headLines - tailLines;
            body = $"{head}\n\n... [{omittedLines} lines omitted] ...\n\n{tail}";
        }
        else
        {
            // Few lines but huge chars: fall back to a head-chars + tail-chars body.
            var headEnd = SafeHeadCutIndex(content, PreviewHeadCharCap);
            var tailStart = SafeTailStartIndex(content, content.Length - PreviewTailCharCap);
            var omittedChars = Math.Max(0, tailStart - headEnd);
            var head = content[..headEnd] + LineCutMarker;
            var tail = LineCutMarker + content[tailStart..];
            body = $"{head}\n\n... [{omittedChars} chars omitted] ...\n\n{tail}";
        }

        return $"{header}\n{body}\n{footer}";
    }

    private static (string Text, int LinesUsed) TakeHeadLines(string[] lines)
    {
        var sb = new StringBuilder();
        var used = 0;

        foreach (var line in lines.Take(PreviewHeadLines))
        {
            var separator = used > 0 ? 1 : 0;
            if (sb.Length + separator + line.Length <= PreviewHeadCharCap)
            {
                if (used > 0) sb.Append('\n');
                sb.Append(line);
                used++;
                continue;
            }

            var remaining = PreviewHeadCharCap - sb.Length - separator;
            if (remaining > 0)
            {
                var cut = SafeHeadCutIndex(line, remaining);
                if (cut > 0)
                {
                    if (used > 0) sb.Append('\n');
                    sb.Append(line, 0, cut).Append(LineCutMarker);
                    used++;
                }
            }
            break;
        }

        return (sb.ToString(), used);
    }

    private static (string Text, int LinesUsed) TakeTailLines(string[] lines)
    {
        var tail = lines.TakeLast(PreviewTailLines).ToList();
        var len = 0;
        var firstKept = tail.Count;
        var cutLine = "";

        for (var i = tail.Count - 1; i >= 0; i--)
        {
            var separator = i == tail.Count - 1 ? 0 : 1;
            if (len + separator + tail[i].Length <= PreviewTailCharCap)
            {
                len += separator + tail[i].Length;
                firstKept = i;
                continue;
            }

            var remaining = PreviewTailCharCap - len - separator;
            if (remaining > 0)
            {
                var start = SafeTailStartIndex(tail[i], tail[i].Length - remaining);
                cutLine = LineCutMarker + tail[i][start..];
            }
            break;
        }

        var kept = tail.Skip(firstKept).ToList();
        var text = cutLine.Length > 0
            ? kept.Count > 0 ? $"{cutLine}\n{string.Join('\n', kept)}" : cutLine
            : string.Join('\n', kept);
        var used = kept.Count + (cutLine.Length > 0 ? 1 : 0);

        return (text, used);
    }

    /// <summary>
    /// Largest end-index ≤ index for a head slice; steps back one char when the
    /// cut would leave a dangling high surrogate.
    /// </summary>
    private static int SafeHeadCutIndex(string s, int index)
    {
        if (index >= s.Length) return s.Length;
        if (index > 0 && char.IsLowSurrogate(s[index]) && char.IsHighSurrogate(s[index - 1]))
            index--;
        return index;
    }

    /// <summary>
    /// Smallest start-index ≥ index for a tail slice; steps back one char so a
    /// surrogate pair split at the cut stays whole on the kept tail side.
    /// </summary>
    private static int SafeTailStartIndex(string s, int index)
    {
        if (index <= 0) return 0;
        if (index < s.Length && char.IsLowSurrogate(s[index]) && char.IsHighSurrogate(s[index - 1]))
            index--;
        return index;
    }
}

public sealed record ArtifactMetadata(
    string Id,
    string ToolName,
    string Path,
    long Bytes,
    DateTime CreatedAt,
    string ContentHash);
