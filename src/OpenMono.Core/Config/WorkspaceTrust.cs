using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Config;

/// <summary>How ConfigLoader treats the held fields of a project-level settings file.</summary>
public enum WorkspaceTrustMode
{
    /// <summary>Apply them when OPENMONO_TRUST_WORKSPACE=1 or the trust store holds this workspace with the same digest.</summary>
    Auto,
    /// <summary>Apply them for this run (--trust-workspace). Nothing is written to the trust store.</summary>
    Trusted,
    /// <summary>Hold them regardless of the store (the user chose "run without" for this run).</summary>
    Untrusted,
}

/// <summary>
/// The project-level fields that run commands, redirect traffic or loosen permissions, held back
/// from a workspace until the user trusts it. <see cref="Digest"/> covers every held value, so any
/// change asks again.
/// </summary>
public sealed class ProjectTrustStatus
{
    public required string WorkspacePath { get; init; }
    public required string SettingsPath { get; init; }
    public required string Digest { get; init; }
    /// <summary>One human-readable line per held item: exactly what would run or where traffic would go. Never a key value.</summary>
    public required IReadOnlyList<string> Summary { get; init; }
    /// <summary>True when the held fields were applied (trusted); false when they were ignored.</summary>
    public bool Applied { get; init; }
}

/// <summary>
/// ~/.openmono/trusted-workspaces.json (0600): canonical workspace path → sha256 of the
/// normalized held project fields. A workspace is trusted only while its digest matches.
/// </summary>
public static class WorkspaceTrust
{
    public const string FileName = "trusted-workspaces.json";
    public const string EnvOverride = "OPENMONO_TRUST_WORKSPACE";

    public static string StorePath(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static bool EnvTrusts()
        => Environment.GetEnvironmentVariable(EnvOverride) is { } v
           && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The trust-store key for a workspace. Inside the agent container every project is mounted
    /// at the same path, so the host path the launcher passes (OPENMONO_HOST_WORKSPACE) names it;
    /// elsewhere it is the canonical working directory.
    /// </summary>
    public static string WorkspaceKey(string workingDirectory)
    {
        var host = Environment.GetEnvironmentVariable("OPENMONO_HOST_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(host) && host != "." && Path.IsPathRooted(host))
        {
            var trimmed = host.TrimEnd('/', '\\');
            return trimmed.Length == 0 ? host : trimmed;
        }
        return CanonicalPath(workingDirectory);
    }

    /// <summary>Full path with symlinks in the final directory resolved and no trailing separator.</summary>
    public static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            if (new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                full = Path.GetFullPath(target.FullName);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? full : trimmed;
    }

    /// <param name="workspace">A key from <see cref="WorkspaceKey"/> (ProjectTrustStatus.WorkspacePath).</param>
    public static bool IsTrusted(string dataDirectory, string workspace, string digest)
    {
        var store = Load(dataDirectory);
        return store[workspace] is JsonObject entry
               && entry["digest"] is JsonValue v && v.TryGetValue<string>(out var d)
               && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(d), Encoding.UTF8.GetBytes(digest));
    }

    public static void Trust(string dataDirectory, string workspace, string digest)
    {
        var store = Load(dataDirectory);
        store[workspace] = new JsonObject
        {
            ["digest"] = digest,
            ["trusted_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        Save(dataDirectory, store);
    }

    public static bool Revoke(string dataDirectory, string workspace)
    {
        var store = Load(dataDirectory);
        if (!store.Remove(workspace)) return false;
        Save(dataDirectory, store);
        return true;
    }

    private static JsonObject Load(string dataDirectory)
    {
        try
        {
            var path = StorePath(dataDirectory);
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root
                && root["workspaces"] is JsonObject ws)
                return (JsonObject)ws.DeepClone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new JsonObject();
    }

    private static void Save(string dataDirectory, JsonObject workspaces)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = StorePath(dataDirectory);
        var tmp = Path.Combine(dataDirectory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        var json = new JsonObject { ["version"] = 1, ["workspaces"] = workspaces }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(tmp, options))
        using (var w = new StreamWriter(fs))
            w.Write(json);
        File.Move(tmp, path, overwrite: true);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>sha256 over a canonical JSON form (object keys sorted, recursively).</summary>
    public static string DigestOf(JsonNode? node)
    {
        var canonical = Canonicalize(node)?.ToJsonString() ?? "null";
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => KeyValuePair.Create(kv.Key, Canonicalize(kv.Value)))),
        JsonArray a => new JsonArray(a.Select(Canonicalize).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}
