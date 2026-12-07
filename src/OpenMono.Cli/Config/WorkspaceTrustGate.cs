using OpenMono.Config;

namespace OpenMono.Config;

public enum WorkspaceTrustChoice { Trust, RunWithout, Cancel }

/// <summary>
/// Startup gate for a project settings file whose commands, endpoints or allow rules need
/// workspace trust. Runs right after the config load and before the model probe, MCP init,
/// hooks and warmup. Interactive: show exactly what would run or redirect and ask
/// Trust / Run without / Cancel. Headless or ACP: never waits; the fields stay ignored.
/// </summary>
public static class WorkspaceTrustGate
{
    public sealed record Result(AppConfig Config, WorkspaceTrustMode Mode, bool Cancelled);

    public static Result Resolve(
        AppConfig config,
        Func<WorkspaceTrustMode, AppConfig> reload,
        bool interactive,
        TextReader input,
        TextWriter output,
        Action<string> warn)
    {
        if (config.ProjectTrust is not { Applied: false } pending)
            return new Result(config, WorkspaceTrustMode.Auto, false);

        if (!interactive)
        {
            warn(IgnoredMessage(pending) +
                 " Trust it from an interactive session or with `openmono config trust grant` in this folder on the host," +
                 " or start with --trust-workspace (OPENMONO_TRUST_WORKSPACE=1).");
            return new Result(config, WorkspaceTrustMode.Untrusted, false);
        }

        switch (Ask(pending, input, output))
        {
            case WorkspaceTrustChoice.Trust:
                try
                {
                    WorkspaceTrust.Trust(config.DataDirectory, pending.WorkspacePath, pending.Digest);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Inside agent containers the trust store is mounted read-only, so sandboxed
                    // code cannot trust a workspace for itself. The user's answer still counts
                    // for this run; remembering it is a host-side step.
                    warn(ReadOnlyStoreMessage);
                    return new Result(reload(WorkspaceTrustMode.Session), WorkspaceTrustMode.Session, false);
                }
                var trusted = reload(WorkspaceTrustMode.Auto);
                return new Result(trusted, WorkspaceTrustMode.Auto, false);
            case WorkspaceTrustChoice.Cancel:
                return new Result(config, WorkspaceTrustMode.Untrusted, true);
            default:
                warn(IgnoredMessage(pending));
                return new Result(config, WorkspaceTrustMode.Untrusted, false);
        }
    }

    public const string ReadOnlyStoreMessage =
        "Trusted for this run only: the trust store cannot be written here (it is read-only inside agent containers). " +
        "To remember this workspace, run `openmono config trust grant` in this folder on the host.";

    public static string IgnoredMessage(ProjectTrustStatus pending)
        => pending.FileDigests.Count == 0
            ? $"Ignoring {pending.Summary.Count} setting(s) in {ProjectHeldFieldsText.Clean(pending.SettingsPath)} " +
              "that run commands, redirect traffic or allow tools without asking: this workspace is not trusted."
            : $"Ignoring {pending.Summary.Count} project setting(s) and file(s) (.openmono/settings.json, prompt overrides, " +
              "playbook scripts) that run commands, redirect traffic, allow tools without asking or replace prompts: " +
              "this workspace is not trusted.";

    public static WorkspaceTrustChoice Ask(ProjectTrustStatus pending, TextReader input, TextWriter output)
    {
        output.WriteLine();
        output.WriteLine(pending.FileDigests.Count == 0
            ? $"This workspace's project settings ({ProjectHeldFieldsText.Clean(pending.SettingsPath)}) want to:"
            : "This workspace's project settings and files (.openmono/) want to:");
        foreach (var line in pending.Summary)
            output.WriteLine($"  • {line}");
        output.WriteLine();
        output.WriteLine("Only trust a workspace whose settings you have read. Any change to these settings asks again.");
        for (var attempt = 0; attempt < 5; attempt++)
        {
            output.Write("[t] Trust this workspace   [r] Run without these settings   [c] Cancel  > ");
            output.Flush();
            var answer = input.ReadLine();
            if (answer is null) return WorkspaceTrustChoice.RunWithout; // stdin closed: never hang, never trust
            switch (answer.Trim().ToLowerInvariant())
            {
                case "t" or "trust": return WorkspaceTrustChoice.Trust;
                case "r" or "run" or "run without" or "": return WorkspaceTrustChoice.RunWithout;
                case "c" or "cancel" or "q": return WorkspaceTrustChoice.Cancel;
            }
        }
        return WorkspaceTrustChoice.RunWithout;
    }
}
