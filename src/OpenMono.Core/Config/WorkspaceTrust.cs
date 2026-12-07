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
    /// <summary>
    /// Apply them for this run because the user chose Trust at the prompt but the trust store
    /// could not be written (it is read-only inside agent containers). Nothing is saved.
    /// </summary>
    Session,
}

/// <summary>Why the held project settings and files were applied (or <see cref="None"/>: held).</summary>
public enum WorkspaceTrustSource
{
    None,
    /// <summary>The trust store holds this workspace with the same digest.</summary>
    Store,
    /// <summary>Trusted at the prompt for this run only (read-only trust store).</summary>
    Session,
    /// <summary>--trust-workspace for this run.</summary>
    Flag,
    /// <summary>OPENMONO_TRUST_WORKSPACE=1 (every workspace).</summary>
    Env,
}

/// <summary>The <c>kind</c> of a held item, as reported by the ACP trust status.</summary>
public static class ProjectHeldKinds
{
    public const string McpServer = "mcp_server";
    public const string Hook = "hook";
    public const string BashHook = "bash_hook";
    public const string AllowRule = "allow_rule";
    public const string Endpoint = "endpoint";
    public const string ApiKey = "api_key";
    public const string WebGateway = "web_gateway";
    public const string Provider = "provider";
    public const string PromptOverride = "prompt_override";
    public const string PlaybookScript = "playbook_script";
}

/// <summary>One held item: its kind and a sanitized, human-readable line (never a key value).</summary>
public sealed record ProjectHeldItem(string Kind, string Text);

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
    /// <summary>The same lines as <see cref="Summary"/>, each with its kind.</summary>
    public IReadOnlyList<ProjectHeldItem> Items { get; init; } = [];
    /// <summary>
    /// Project files covered by <see cref="Digest"/> (prompt overrides, workspace playbook
    /// scripts): key from <see cref="WorkspaceTrust.ProjectFileKey"/> → "sha256:…" of the bytes
    /// at load time. A file is used only while it still has this digest.
    /// </summary>
    public IReadOnlyDictionary<string, string> FileDigests { get; init; } = new Dictionary<string, string>();
    public WorkspaceTrustSource AppliedBy { get; init; }
}

/// <summary>
/// ~/.openmono/trusted-workspaces.json (0600): canonical workspace path → sha256 of the
/// normalized held project fields. A workspace is trusted only while its digest matches.
/// </summary>
public static class WorkspaceTrust
{
    public const string FileName = "trusted-workspaces.json";
    public const string EnvOverride = "OPENMONO_TRUST_WORKSPACE";

    public static string StorePath(string dataDirectory) => ConfigPaths.Trust(dataDirectory);

    /// <summary>Shown at every start and by <c>openmono config trust list</c> while the override is set.</summary>
    public const string EnvWarning =
        "WARNING: OPENMONO_TRUST_WORKSPACE=1 is set. EVERY workspace's project settings and files " +
        "(MCP servers, hooks, allow rules, endpoints, prompt overrides, playbook scripts) are applied " +
        "without asking, including repositories you have not read. Unset it unless this is a throwaway " +
        "sandbox, keep it out of shell rc files, and trust workspaces one at a time instead " +
        "(openmono config trust grant).";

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

    /// <summary>Removes every entry. Returns how many there were.</summary>
    public static int RevokeAll(string dataDirectory)
    {
        var store = Load(dataDirectory);
        var count = store.Count;
        if (count > 0) Save(dataDirectory, new JsonObject());
        return count;
    }

    public sealed record Entry(string Workspace, string? Digest, string? TrustedAt);

    /// <summary>The trust store's entries, sorted by workspace key. Read-only.</summary>
    public static IReadOnlyList<Entry> List(string dataDirectory)
        => Load(dataDirectory)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new Entry(
                kv.Key,
                kv.Value is JsonObject o && o["digest"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null,
                kv.Value is JsonObject o2 && o2["trusted_at"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null))
            .ToList();

    /// <summary>"sha256:" + lowercase hex of a file's bytes.</summary>
    public static string FileDigestOf(string path) => DigestOfBytes(File.ReadAllBytes(path));

    public static string DigestOfBytes(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// Stable key for a project file: the path relative to the working directory with '/'
    /// separators (the same inside a container and on the host), or the full path when the
    /// file lies outside it.
    /// </summary>
    public static string ProjectFileKey(string workingDirectory, string fullPath)
    {
        var root = Path.GetFullPath(workingDirectory);
        var full = Path.GetFullPath(fullPath);
        var rel = Path.GetRelativePath(root, full);
        if (rel == "." || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            return full.Replace('\\', '/');
        return rel.Replace('\\', '/');
    }

    /// <summary>
    /// True when <paramref name="fullPath"/> may be used as trusted project content: the workspace
    /// was trusted at start-up, the file was among the reviewed files, and its bytes still match.
    /// </summary>
    public static bool IsProjectFileTrusted(AppConfig config, string fullPath, out string reason)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = "it could not be read";
            return false;
        }
        return CheckProjectFile(config, fullPath, bytes, out reason);
    }

    /// <summary>Reads a project file and returns its text only when <see cref="IsProjectFileTrusted"/> holds for those exact bytes.</summary>
    public static bool TryReadTrustedProjectFile(AppConfig config, string fullPath, out string? text, out string reason)
    {
        text = null;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = "it could not be read";
            return false;
        }
        if (!CheckProjectFile(config, fullPath, bytes, out reason)) return false;
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        text = reader.ReadToEnd();
        return true;
    }

    private static bool CheckProjectFile(AppConfig config, string fullPath, byte[] bytes, out string reason)
    {
        if (config.ProjectTrust is not { Applied: true } trust)
        {
            reason = "this workspace is not trusted";
            return false;
        }
        var key = ProjectFileKey(config.WorkingDirectory, fullPath);
        if (!trust.FileDigests.TryGetValue(key, out var expected))
        {
            reason = "it was not among the project files reviewed when this workspace was trusted";
            return false;
        }
        var actual = DigestOfBytes(bytes);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected)))
        {
            reason = "it changed after this workspace was trusted";
            return false;
        }
        reason = "";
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
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".{FileName}.{Guid.NewGuid():N}.tmp");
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
