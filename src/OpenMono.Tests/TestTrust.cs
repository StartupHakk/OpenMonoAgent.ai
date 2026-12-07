using OpenMono.Config;

namespace OpenMono.Tests;

/// <summary>
/// Marks a test config's workspace as trusted with the current content of its
/// <c>.openmono/</c> prompt overrides, as a trusted start-up would (see WorkspaceTrust).
/// </summary>
internal static class TestTrust
{
    public static AppConfig TrustProjectFiles(AppConfig config)
    {
        var dir = Path.Combine(config.WorkingDirectory, ".openmono");
        var digests = (Directory.Exists(dir) ? Directory.GetFiles(dir) : [])
            .ToDictionary(f => WorkspaceTrust.ProjectFileKey(config.WorkingDirectory, f), WorkspaceTrust.FileDigestOf);
        config.ProjectTrust = new ProjectTrustStatus
        {
            WorkspacePath = config.WorkingDirectory,
            SettingsPath = Path.Combine(dir, "settings.json"),
            Digest = "sha256:" + new string('0', 64),
            Summary = [],
            FileDigests = digests,
            Applied = true,
            AppliedBy = WorkspaceTrustSource.Store,
        };
        return config;
    }
}
