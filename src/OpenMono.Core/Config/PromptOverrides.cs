namespace OpenMono.Config;

public static class PromptOverrides
{
    public const string SystemPromptFile = "system-prompt.md";
    public const string PlanPromptFile = "plan-prompt.md";

    public static string? LoadSystemPrompt(AppConfig config) => Load(config, SystemPromptFile);
    public static string? LoadPlanPrompt(AppConfig config) => Load(config, PlanPromptFile);

    public static string ProjectPath(AppConfig config, string fileName) =>
        Path.Combine(config.WorkingDirectory, ".openmono", fileName);

    public static string HeldMessage(string fileName, string reason) =>
        $"Project prompt override .openmono/{fileName} not applied: {reason}. " +
        "Project prompt overrides apply only in a trusted workspace (answer [t] at the start-up prompt, " +
        "or run `openmono config trust grant` in this folder on the host).";

    public static string GlobalPath(AppConfig config, string fileName) =>
        Path.Combine(config.DataDirectory, fileName);

    private static readonly HashSet<string> Warned = [];

    /// <summary>
    /// A project override (it comes with the repository) is used only in a trusted workspace and
    /// only while it has the content that was trusted; otherwise it is held and the global
    /// override (or the built-in prompt) applies.
    /// </summary>
    private static string? Load(AppConfig config, string fileName)
    {
        var projectPath = ProjectPath(config, fileName);
        if (File.Exists(projectPath))
        {
            if (WorkspaceTrust.TryReadTrustedProjectFile(config, projectPath, out var text, out var reason))
                return text;
            var message = HeldMessage(fileName, reason);
            bool first;
            lock (Warned) first = Warned.Add(projectPath + "\n" + reason);
            if (first) OpenMono.Utils.Log.Warn(message);
        }

        var globalPath = GlobalPath(config, fileName);
        if (File.Exists(globalPath)) return File.ReadAllText(globalPath);

        return null;
    }
}
