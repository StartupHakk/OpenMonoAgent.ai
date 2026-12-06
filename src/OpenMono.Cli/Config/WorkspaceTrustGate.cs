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
                 " Trust it from an interactive session, or start with --trust-workspace (OPENMONO_TRUST_WORKSPACE=1).");
            return new Result(config, WorkspaceTrustMode.Untrusted, false);
        }

        switch (Ask(pending, input, output))
        {
            case WorkspaceTrustChoice.Trust:
                WorkspaceTrust.Trust(config.DataDirectory, pending.WorkspacePath, pending.Digest);
                var trusted = reload(WorkspaceTrustMode.Auto);
                return new Result(trusted, WorkspaceTrustMode.Auto, false);
            case WorkspaceTrustChoice.Cancel:
                return new Result(config, WorkspaceTrustMode.Untrusted, true);
            default:
                warn(IgnoredMessage(pending));
                return new Result(config, WorkspaceTrustMode.Untrusted, false);
        }
    }

    public static string IgnoredMessage(ProjectTrustStatus pending)
        => $"Ignoring {pending.Summary.Count} setting(s) in {ProjectHeldFieldsText.Clean(pending.SettingsPath)} " +
           "that run commands, redirect traffic or allow tools without asking: this workspace is not trusted.";

    public static WorkspaceTrustChoice Ask(ProjectTrustStatus pending, TextReader input, TextWriter output)
    {
        output.WriteLine();
        output.WriteLine($"This workspace's project settings ({ProjectHeldFieldsText.Clean(pending.SettingsPath)}) want to:");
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
