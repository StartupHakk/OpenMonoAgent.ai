using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenMono.Config;

/// <summary>
/// Repository files that steer the agent or run as commands without a settings field:
/// project prompt overrides (<c>.openmono/system-prompt.md</c>, <c>.openmono/plan-prompt.md</c>)
/// and the validation scripts of workspace playbooks. Their sha256 goes into the same held
/// object (<c>project_files</c>) and digest as the held settings fields, so they need the same
/// workspace trust and any change asks again. A workspace without such files keeps the exact
/// digest it had before.
/// </summary>
internal static class ProjectTrustFiles
{
    public const int MaxScripts = 200;

    // `script: path` in PLAYBOOK.md frontmatter (block or flow style). The executor checks the
    // script it is about to run against the collected digests, so a reference this misses is
    // held, never run.
    private static readonly Regex ScriptRef = new(
        @"(?:^|[\s,{\-])script\s*:\s*(?<v>""[^""\r\n]*""|'[^'\r\n]*'|[^\s,}#]+)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static void Collect(
        string workingDirectory,
        IEnumerable<string> playbookPaths,
        JsonObject held,
        List<ProjectHeldItem> items,
        Dictionary<string, string> digests)
    {
        var files = new JsonObject();

        void Add(string fullPath, string kind, string text)
        {
            var key = WorkspaceTrust.ProjectFileKey(workingDirectory, fullPath);
            if (digests.ContainsKey(key)) return;
            string digest;
            try { digest = WorkspaceTrust.FileDigestOf(fullPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            digests[key] = digest;
            files[key] = digest;
            items.Add(new ProjectHeldItem(kind, text));
        }

        foreach (var name in new[] { PromptOverrides.SystemPromptFile, PromptOverrides.PlanPromptFile })
        {
            var path = Path.Combine(workingDirectory, ".openmono", name);
            if (!File.Exists(path)) continue;
            var what = name == PromptOverrides.SystemPromptFile ? "system prompt" : "plan-mode prompt";
            long size = 0;
            try { size = new FileInfo(path).Length; } catch (IOException) { }
            Add(path, ProjectHeldKinds.PromptOverride, $"Project {what} override replaces the built-in one: .openmono/{name} ({size} bytes)");
        }

        var scripts = 0;
        foreach (var root in WorkspacePlaybookDirs(workingDirectory, playbookPaths))
        {
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dir in dirs.Order(StringComparer.Ordinal))
            {
                var playbookFile = Path.Combine(dir, "PLAYBOOK.md");
                string text;
                try
                {
                    if (!File.Exists(playbookFile)) continue;
                    text = File.ReadAllText(playbookFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                var parts = text.Split("---", 3, StringSplitOptions.None);
                if (parts.Length < 3) continue;
                foreach (Match m in ScriptRef.Matches(parts[1]))
                {
                    if (scripts >= MaxScripts) break;
                    var value = m.Groups["v"].Value.Trim().Trim('"', '\'').Trim();
                    if (value.Length == 0) continue;
                    string full;
                    try { full = Path.GetFullPath(Path.Combine(dir, value)); }
                    catch (Exception) { continue; }
                    if (!File.Exists(full)) continue;
                    scripts++;
                    Add(full, ProjectHeldKinds.PlaybookScript,
                        $"Playbook '{ProjectHeldFieldsText.Clean(Path.GetFileName(dir))}' validation script runs in bash: " +
                        ProjectHeldFieldsText.Clean(WorkspaceTrust.ProjectFileKey(workingDirectory, full)));
                }
            }
        }

        if (files.Count > 0) held["project_files"] = files;
    }

    /// <summary>
    /// Playbook search paths with workspace scope: everything outside <c>~/.openmono</c>, the same
    /// rule PlaybookLoader uses for its scope. Relative paths resolve against the working directory.
    /// </summary>
    internal static IEnumerable<string> WorkspacePlaybookDirs(string workingDirectory, IEnumerable<string> paths)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var global = Path.GetFullPath(Path.Combine(home, ".openmono"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string full;
            try { full = Path.GetFullPath(p.Replace("~", home), workingDirectory); }
            catch (Exception) { continue; }
            if (full.StartsWith(global, StringComparison.Ordinal)) continue;
            full = full.TrimEnd('/', '\\');
            if (full.Length > 0 && seen.Add(full) && Directory.Exists(full)) yield return full;
        }
    }
}
