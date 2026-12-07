using System.Text.Json.Serialization;
using OpenMono.Config;

namespace OpenMono.Acp;

/// <summary>
/// Read-only view of this run's workspace trust for ACP clients (<c>GET /api/v1/workspace/trust</c>
/// and <c>project_trust</c> in discovery). It reports what the agent held or applied at start-up:
/// the state, the trust-store key and digest, and sanitized, capped item lines. It never carries a
/// key value, and nothing here can grant trust.
/// </summary>
public static class WorkspaceTrustView
{
    public const int MaxItems = 50;
    public const int MaxTextLength = 300;

    /// <summary>none | held | trusted | forced.</summary>
    public static string State(ProjectTrustStatus? trust) => trust switch
    {
        null => "none",
        { Applied: false } => "held",
        { AppliedBy: WorkspaceTrustSource.Flag or WorkspaceTrustSource.Env } => "forced",
        _ => "trusted",
    };

    public static ProjectTrustSummaryDto Summary(AppConfig config) => new()
    {
        State = State(config.ProjectTrust),
        HeldCount = config.ProjectTrust?.Items.Count ?? 0,
    };

    public static WorkspaceTrustStatusDto Build(AppConfig config)
    {
        var trust = config.ProjectTrust;
        var items = trust?.Items ?? [];
        return new WorkspaceTrustStatusDto
        {
            State = State(trust),
            Applied = trust?.Applied ?? false,
            AppliedBy = trust?.AppliedBy switch
            {
                WorkspaceTrustSource.Store => "store",
                WorkspaceTrustSource.Session => "session",
                WorkspaceTrustSource.Flag => "flag",
                WorkspaceTrustSource.Env => "env",
                _ => null,
            },
            EnvOverride = WorkspaceTrust.EnvTrusts(),
            WorkspaceKey = trust?.WorkspacePath,
            SettingsPath = trust?.SettingsPath,
            HostSettingsPath = trust is null ? null : HostPath(config.WorkingDirectory, trust.WorkspacePath, trust.SettingsPath),
            SettingsFileExists = trust is not null && File.Exists(trust.SettingsPath),
            Digest = trust?.Digest,
            HeldCount = items.Count,
            Kinds = items.Select(i => i.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            Items = items.Take(MaxItems).Select(i => new WorkspaceTrustItemDto { Kind = i.Kind, Text = Cap(i.Text) }).ToList(),
            ItemsTruncated = items.Count > MaxItems,
            Store = WorkspaceTrust.FileName,
            ReadOnly = true,
        };
    }

    private static string Cap(string text)
    {
        var clean = ProjectHeldFieldsText.Clean(text);
        return clean.Length <= MaxTextLength ? clean : clean[..(MaxTextLength - 1)] + "…";
    }

    /// <summary>
    /// The settings path on the host: the workspace key (the host path the launcher passed) plus
    /// the part below the working directory. Same as the container path when they are equal.
    /// </summary>
    private static string? HostPath(string workingDirectory, string workspaceKey, string settingsPath)
    {
        try
        {
            var rel = Path.GetRelativePath(Path.GetFullPath(workingDirectory), Path.GetFullPath(settingsPath));
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return null;
            if (!Path.IsPathRooted(workspaceKey)) return null;
            return workspaceKey.TrimEnd('/', '\\') + "/" + rel.Replace('\\', '/');
        }
        catch (Exception) { return null; }
    }
}

public sealed class ProjectTrustSummaryDto
{
    [JsonPropertyName("state")] public string State { get; init; } = "none";
    [JsonPropertyName("held_count")] public int HeldCount { get; init; }
}

public sealed class WorkspaceTrustItemDto
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("text")] public string Text { get; init; } = "";
}

public sealed class WorkspaceTrustStatusDto
{
    [JsonPropertyName("state")] public string State { get; init; } = "none";
    [JsonPropertyName("applied")] public bool Applied { get; init; }
    [JsonPropertyName("applied_by")] public string? AppliedBy { get; init; }
    [JsonPropertyName("env_override")] public bool EnvOverride { get; init; }
    [JsonPropertyName("workspace_key")] public string? WorkspaceKey { get; init; }
    [JsonPropertyName("settings_path")] public string? SettingsPath { get; init; }
    [JsonPropertyName("host_settings_path")] public string? HostSettingsPath { get; init; }
    [JsonPropertyName("settings_file_exists")] public bool SettingsFileExists { get; init; }
    [JsonPropertyName("digest")] public string? Digest { get; init; }
    [JsonPropertyName("held_count")] public int HeldCount { get; init; }
    [JsonPropertyName("kinds")] public IReadOnlyList<string> Kinds { get; init; } = [];
    [JsonPropertyName("items")] public IReadOnlyList<WorkspaceTrustItemDto> Items { get; init; } = [];
    [JsonPropertyName("items_truncated")] public bool ItemsTruncated { get; init; }
    [JsonPropertyName("store")] public string Store { get; init; } = WorkspaceTrust.FileName;
    [JsonPropertyName("read_only")] public bool ReadOnly { get; init; } = true;
}
