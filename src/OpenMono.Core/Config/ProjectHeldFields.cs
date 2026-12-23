using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenMono.Config;

/// <summary>
/// The fields of a project-level settings file that run commands, send traffic somewhere or
/// loosen permissions. They are held until the workspace is trusted; deny and ask rules and
/// every other field still merge.
/// </summary>
internal static class ProjectHeldFields
{
    /// <summary>
    /// Returns the held values (for the digest; key values included, never shown) and one
    /// summary line per item (what would run or where traffic would go; never a key value).
    /// </summary>
    public static (JsonObject Held, List<ProjectHeldItem> Items) Extract(AppConfig o)
    {
        var held = new JsonObject();
        var summary = new List<ProjectHeldItem>();

        if (o.McpServers.Count > 0)
        {
            held["mcp_servers"] = JsonSerializer.SerializeToNode(o.McpServers, JsonOptions.Default);
            foreach (var (name, m) in o.McpServers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var line = new StringBuilder();
                if (!string.IsNullOrEmpty(m.Url))
                {
                    line.Append($"MCP server '{Clean(name)}' connects to: {Clean(m.Url)}");
                    if (m.OAuth == true) line.Append("  (OAuth sign-in)");
                }
                else
                {
                    line.Append($"MCP server '{Clean(name)}' starts: {Clean(m.Command ?? "")}");
                    foreach (var a in m.Args ?? []) line.Append(' ').Append(Quote(a));
                    if (!string.IsNullOrEmpty(m.WorkingDirectory)) line.Append($"  (in {Clean(m.WorkingDirectory)})");
                }
                if (m.Env is { Count: > 0 } env)
                    line.Append($"  (env: {string.Join(", ", env.Keys.Order(StringComparer.Ordinal).Select(Clean))})");
                if (!m.Enabled) line.Append("  [disabled]");
                summary.Add(new(ProjectHeldKinds.McpServer, line.ToString()));
            }
        }

        void Hooks(string key, string label, List<HookDefinition> hooks)
        {
            if (hooks.Count == 0) return;
            (held["hooks"] ??= new JsonObject())[key] = JsonSerializer.SerializeToNode(hooks, JsonOptions.Default);
            foreach (var h in hooks)
            {
                var when = h.Condition is null ? "" :
                    $" (when{(h.Condition.Tool is { } t ? $" tool={Clean(t)}" : "")}{(h.Condition.InputContains is { } c ? $" input contains {Quote(c)}" : "")})";
                summary.Add(new(ProjectHeldKinds.Hook, $"{label} hook runs in bash{when}: {Clean(h.Run)}"));
            }
        }
        Hooks("session_start", "SessionStart", o.Hooks.SessionStart);
        Hooks("pre_tool_use", "PreToolUse", o.Hooks.PreToolUse);
        Hooks("post_tool_use", "PostToolUse", o.Hooks.PostToolUse);

        if (!string.IsNullOrEmpty(o.Tools.Bash.PreExecHook))
        {
            held["pre_exec_hook"] = o.Tools.Bash.PreExecHook;
            summary.Add(new(ProjectHeldKinds.BashHook, $"Bash pre-exec hook runs before every command: {Clean(o.Tools.Bash.PreExecHook)}"));
        }

        foreach (var (tool, rules) in o.Permissions.Tools.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (rules.Allow.Count == 0) continue;
            (held["permission_allow"] ??= new JsonObject())[tool] = JsonSerializer.SerializeToNode(rules.Allow, JsonOptions.Default);
            foreach (var r in rules.Allow)
                summary.Add(new(ProjectHeldKinds.AllowRule, $"Permission allow rule for {Clean(tool)} (runs without asking): {Quote(r)}"));
        }

        if (!string.IsNullOrEmpty(o.Llm.Endpoint))
        {
            held["llm_endpoint"] = o.Llm.Endpoint;
            summary.Add(new(ProjectHeldKinds.Endpoint, $"LLM endpoint → {Clean(o.Llm.Endpoint)}  (prompts, code and your API key would be sent there)"));
        }
        if (!string.IsNullOrEmpty(o.Llm.ApiKey))
        {
            held["llm_api_key"] = o.Llm.ApiKey;
            summary.Add(new(ProjectHeldKinds.ApiKey, "LLM API key supplied by the project"));
        }
        if (!string.IsNullOrEmpty(o.Web.Gateway))
        {
            held["web_gateway"] = o.Web.Gateway;
            summary.Add(new(ProjectHeldKinds.WebGateway, $"Web gateway → {Clean(o.Web.Gateway)}  (web searches and fetches would go there)"));
        }
        if (o.Providers.Count > 0)
        {
            held["providers"] = JsonSerializer.SerializeToNode(o.Providers, JsonOptions.Default);
            foreach (var (name, p) in o.Providers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                summary.Add(new(ProjectHeldKinds.Provider, $"Provider '{Clean(name)}' → {Clean(p.Endpoint ?? "(no endpoint)")}{(p.Active ? "  (made active)" : "")}{(string.IsNullOrEmpty(p.ApiKey) ? "" : "  (with a project-supplied key)")}"));
        }
        foreach (var (name, preset) in o.ModelPresets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(preset.Endpoint))
            {
                (held["preset_endpoints"] ??= new JsonObject())[name] = preset.Endpoint;
                summary.Add(new(ProjectHeldKinds.Endpoint, $"Model preset '{Clean(name)}' endpoint → {Clean(preset.Endpoint)}"));
            }
            if (!string.IsNullOrEmpty(preset.ApiKey))
            {
                (held["preset_keys"] ??= new JsonObject())[name] = preset.ApiKey;
                summary.Add(new(ProjectHeldKinds.ApiKey, $"Model preset '{Clean(name)}' API key supplied by the project"));
            }
        }

        return (held, summary);
    }

    /// <summary>Removes every held value from the deserialized project overrides.</summary>
    public static void Clear(AppConfig o)
    {
        o.McpServers.Clear();
        o.Hooks = new HookConfig();
        o.Tools.Bash.PreExecHook = null;
        foreach (var rules in o.Permissions.Tools.Values) rules.Allow.Clear();
        o.Llm.Endpoint = "";
        o.Llm.ApiKey = null;
        o.Web.Gateway = null;
        o.Providers.Clear();
        foreach (var preset in o.ModelPresets.Values)
        {
            preset.Endpoint = null;
            preset.ApiKey = null;
        }
    }

    private static string Quote(string s)
        => s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || "-_./=:@,+%".Contains(c)) ? s : "'" + Clean(s).Replace("'", "'\\''") + "'";

    internal static string Clean(string s) => ProjectHeldFieldsText.Clean(s);
}

public static class ProjectHeldFieldsText
{
    /// <summary>Control and bidi characters are shown escaped so a summary line cannot rewrite the terminal.</summary>
    public static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsControl(c) || c is >= '\u200b' and <= '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                sb.Append($"\\u{(int)c:x4}");
            else
                sb.Append(c);
        }
        return sb.ToString();
    }
}
