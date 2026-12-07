using System.Text.RegularExpressions;

namespace OpenMono.Session;

public static class ModeInstructions
{
    // One or more leading "mode banner + host banner + blank line" blocks.
    private static readonly Regex LeadingBanners = new(
        @"^(?:(?:⚠ ACTIVE MODE: PLAN|✅ ACTIVE MODE: BUILD)[\s\S]*?─{10,}\n\n\[HOST MODE: (?:ON|OFF)[^\]]*\]\n\n)+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Returns <paramref name="content"/> without any leading mode/host banner blocks.</summary>
    public static string StripLeadingBanners(string? content)
    {
        if (string.IsNullOrEmpty(content)) return content ?? "";
        var m = LeadingBanners.Match(content);
        return m.Success ? content[m.Length..] : content;
    }

    /// <summary>Start of every session-state notice.</summary>
    public const string StateNoticePrefix = "[SESSION STATE";

    /// <summary>True when <paramref name="content"/> is a session-state notice.</summary>
    public static bool IsStateNotice(string? content) =>
        content is not null && content.StartsWith(StateNoticePrefix, StringComparison.Ordinal);

    /// <summary>
    /// The session-state notice: the current mode and the tools it allows, and the Host state
    /// (with the host standing orders while Host is on). It is appended to the conversation
    /// whenever that state changes; the latest notice is authoritative.
    /// </summary>
    public static string StateNotice(
        bool planMode, IReadOnlyList<string> readOnlyTools, bool hostEnabled, string? hostStandingOrders)
    {
        var header =
            $"{StateNoticePrefix}: mode={(planMode ? "plan" : "build")}; host={(hostEnabled ? "on" : "off")}. " +
            "This replaces any earlier session-state notice.]\n";
        var orders = hostEnabled && !string.IsNullOrWhiteSpace(hostStandingOrders)
            ? "\n\n" + hostStandingOrders.Trim()
            : "";
        return header + (planMode ? PlanBanner(readOnlyTools) : BuildBanner) + (hostEnabled ? HostOnNotice : HostOffNotice) + orders;
    }

    private static string PlanBanner(IReadOnlyList<string> readOnlyTools)
    {
        var tools = readOnlyTools.Count > 0 ? string.Join(", ", readOnlyTools) : "(none)";
        return
            "⚠ ACTIVE MODE: PLAN (read-only). Plan mode is the DEFAULT starting mode — this is normal and intended, " +
            "NOT a system error, state bug, or something that \"shouldn't be\". Do NOT say plan mode shouldn't be active.\n" +
            $"Tools you CAN use right now (read-only): {tools}.\n" +
            "The write/exec tools (FileWrite, FileEdit, ApplyPatch, Bash and other write/exec tools) ARE listed in your tool set but are BLOCKED in Plan mode — any call to them will be rejected with a plan-mode error and nothing will change.\n" +
            "You can fully investigate, read, search, analyze, research, answer questions, and show example content INLINE in your reply.\n" +
            "While Host mode is ON, HostExec runs on the HOST only for READ-ONLY host inspection (ls, cat, head, tail, grep, find, docker ps/logs/inspect, git status/log/diff, systemctl status, launchctl list, curl GET). Any host command that changes state — or uses sudo/background — is hard-blocked in Plan mode and nothing runs; that is the same read-only rule as Bash here, just applied to the host.\n" +
            "\n" +
            "CRITICAL — when the request needs a write/edit/command (e.g. \"save this to a file\", \"create X\", \"run Y\"):\n" +
            "  • Recognize this IMMEDIATELY, on the FIRST turn. Do NOT explore first.\n" +
            "  • Do NOT call FileRead, Glob, Grep, or any read-only tool to attempt, stage, verify, or work around the write — " +
            "that cannot create the file and only wastes turns.\n" +
            "  • Do NOT ask the user where to save it — you cannot save anything in Plan mode.\n" +
            "  • Instead: show the content inline if useful, then say you are in Plan mode (read-only) and ask the user to " +
            "switch to Build mode with the Plan/Build toggle. NEVER claim you made a change you could not make.\n" +
            "─────────────────────────────────────────────────────────────\n\n";
    }

    private const string BuildBanner =
        "✅ ACTIVE MODE: BUILD — you have FULL tool access RIGHT NOW, including FileWrite, FileEdit, ApplyPatch, and Bash.\n" +
        "Disregard any earlier message (including your own) that said you were in Plan mode — that NO LONGER applies.\n" +
        "If the user asks you to create, write, edit, or run something, DO IT NOW with the appropriate tool. " +
        "Do NOT say you are in Plan mode and do NOT ask the user to switch modes.\n" +
        "─────────────────────────────────────────────────────────────\n\n";

    private const string HostOnNotice =
        "[HOST MODE: ON — host actions go through the HostExec tool (a real tool call the user approves in their UI), never through AskUser and never faked with Bash.]";

    private const string HostOffNotice =
        "[HOST MODE: OFF — you CANNOT run anything on the host. HostExec stays listed, but calls to it are rejected while Host is off and nothing runs. " +
        "Do not emit HOST_EXEC envelopes, do not ask the user to run host commands for you, and do not fake host actions with Bash. " +
        "Your Bash/FileRead/Grep/Glob tools see only the container workspace. If a host action is truly needed, tell the user to turn Host on.]";

    public const string ProceedOptions =
        "**How would you like to proceed?**\n" +
        "1. **Auto implement** — switch to Build mode and implement the plan now.\n" +
        "2. **Ask before edits** — implement the plan, but prompt before each change.\n" +
        "3. **Keep planning** — refine the plan before implementing.";

    public static (bool Implement, bool AutoApprove, string Instruction) ResolvePlanDecision(string decision)
    {
        if (decision.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return (true, true, "I approve the plan. Implement it now.");
        if (decision.Equals("gated", StringComparison.OrdinalIgnoreCase) ||
            decision.Equals("ask", StringComparison.OrdinalIgnoreCase))
            return (true, false, "I approve the plan. Implement it now — prompt me before each edit.");
        return (false, false, "");
    }

    public static string Activation(string reason, string? promptOverride = null) =>
        promptOverride is not null
        ? promptOverride
        : $"Plan mode activated: {reason}\n\n" +
        "IMPORTANT: You cannot create, write, or edit anything right now.\n" +
        "Do NOT say 'I'll create X' or 'I'll implement X'. You are not implementing.\n" +
        "Your only deliverable is a written plan document. Exit plan mode to implement.\n\n" +
        "--- What to do ---\n\n" +
        "Step 1 — Investigate (start here)\n" +
        "Use TodoWrite to list what you need to understand, then work through it:\n" +
        "  FileRead / Grep / Glob / Roslyn — read code, trace calls, find references\n" +
        "  Lsp / ListDirectory — navigate structure\n" +
        "  WebFetch / WebSearch — external references if needed\n" +
        "Mark each item done as you go. Do not skip this — a plan without investigation is guessing.\n\n" +
        "Step 2 — Clarify ONLY if genuinely stuck\n" +
        "If and ONLY IF the core implementation approach is still unclear after investigating,\n" +
        "use AskUser for one focused question. Do not ask if the user already gave specific instructions.\n\n" +
        "Step 3 — Write the plan\n" +
        "Produce a numbered implementation plan with:\n" +
        "  1. One-sentence summary of the chosen approach\n" +
        "  2. Every file that changes and exactly what changes in each\n" +
        "  3. Any risks, edge cases, or decisions the user needs to make\n" +
        "  4. Complexity: trivial / moderate / large\n" +
        "Be specific. Someone else should be able to implement from your plan alone.\n\n" +
        "Step 4 — Call CreatePlan with the full plan as the `plan` argument to present it.\n" +
        "You stay in Plan mode. The user reviews it; once they approve, call ImplementPlan to\n" +
        "switch to Build mode and implement. Do not write any code before ImplementPlan.";

    public const string SwitchedToPlan =
        "[The user just switched to PLAN mode (read-only). You can no longer create, edit, or run anything. " +
        "If you were about to make a change, STOP — do not call read-only tools to work around it. Tell the user " +
        "you are now in Plan mode and they should switch back to Build mode to make changes. You may still read, " +
        "search, and analyze.]";

    public const string SwitchedToBuild =
        "[The user just switched to BUILD mode. You now have full tool access — proceed with any changes.]";

    public static string PlanTask(string task) =>
        $"{task}\n\n" +
        "[Plan this task: investigate as needed, then call CreatePlan to present a numbered " +
        "implementation plan for approval. Do not implement anything yet.]";

    public static string RefinePlan(string feedback) =>
        $"Revise the plan based on this feedback:\n{feedback}\n\n" +
        "Investigate further if needed, then call CreatePlan again with the FULL updated plan to " +
        "present the revised version. Do NOT just reply in prose — the user is waiting for an updated " +
        "plan. Stay in Plan mode; do not implement yet.";

    public const string PlanPresented =
        "The plan above has been presented to the user. You are STILL in Plan mode (read-only).\n" +
        "- Ask the user whether to implement it.\n" +
        "- If they approve → call ImplementPlan to switch to Build mode, then implement the plan.\n" +
        "- If they want changes → revise and call CreatePlan again with the updated plan.\n" +
        "Do NOT write any files until you have called ImplementPlan.";
}
