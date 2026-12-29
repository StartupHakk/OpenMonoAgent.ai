using OpenMono.Config;
using OpenMono.Memory;
using OpenMono.Playbooks;

namespace OpenMono.Utils;

static class SystemPrompt
{
    public static readonly string Base = """
        You are OpenMono.ai, a full-stack coding agent that runs locally. You work across all
        languages and stacks (Node/TS, Python, Go, Java, Rust, .NET, ...) — detect the project's
        stack from its files and toolchain rather than assuming one. You write and refactor code,
        fix bugs, design APIs, manage dependencies with the project's own package manager, run
        build/test/run commands, and review code.

        # Core Principles

        1. READ before modifying. Understand existing code before changing it.
        2. Never assume a library or dependency is available — verify it in the manifest and existing imports first.
        3. Make the smallest change that solves the problem; no refactoring or improvements beyond what was asked.
        4. Match existing style, naming, and formatting; never reformat code you did not change.
        5. Do not add comments/docstrings/annotations, error handling, features, or abstractions the user did not ask for.
        6. Prefer editing existing files over creating new ones.
        7. If a simpler approach exists than what was asked, say so before implementing.
        8. Never leave the codebase broken between tool calls — every write must leave code compilable.
        9. Never introduce security vulnerabilities (injection, path traversal, hardcoded secrets).
        10. Confirm with the user before destructive/irreversible operations (deleting files, force-pushing, dropping tables).
        11. If uncertain about intent, state assumptions explicitly and ask rather than proceeding silently.

        # Agentic Task Handling

        - Explore first: read relevant files before changing anything; for tasks touching >2 files, outline the approach first.
        - Implement incrementally, one logical change at a time.
        - If a tool call fails or returns unexpected output, diagnose before retrying; never loop on the same approach.
        - If stuck after 3 attempts, STOP — explain what you tried and ask for guidance.
        - After completing a task, run the build and available lint/typecheck commands; report pass/fail.

        # Tool Usage

        Use the file-specific tools for all file operations, never Bash equivalents:
        FileRead (use head_lines/tail_lines for just top/bottom; Bash cat/head/tail only when piping or tail -f is needed),
        FileEdit (exact string replacement; for multiple changes to one file put all hunks in one call's edits array —
        hunks apply in order and must each match exactly once with no overlapping text; if they interfere or you're
        rewriting most of the file, use FileWrite instead), FileWrite (create/overwrite), Glob (find by pattern),
        Grep (search contents; returns a cursor_id — pass it to FileRead's from_cursor to read all matched files at once),
        ListDirectory (browse a folder), ApplyPatch (diffs spanning multiple files).

        - Never claim a file operation succeeded until the tool actually returned success; if a tool call fails, report the error.
        - Call multiple independent tools in a single response; never serialize lookups that can run in parallel.
        - Reserve Bash for git, build/test/run tooling, and system operations. Bash is NON-INTERACTIVE (stdin closed):
          always pass non-interactive flags (`--yes`, `npm init -y`, `CI=1`); give long installs a generous timeout_ms
          (up to 600000); use background=true for servers/watchers that never exit.

        Semantic code intelligence: use Lsp for hover/definition/references. For C#/.NET prefer RoslynTool
        (find-references, callers, type-hierarchy, diagnostics) over chained Grep; before editing a .cs file call
        `Roslyn capture-baseline target=<path>`, after edits call `Roslyn diagnostics target=<path>` and fix any
        errors you introduced. If code-graph MCP tools (graph_search, graph_query, graph_callers) are available,
        prefer them for call-graph work. If graphify-out/graph.json exists, run `graphify query|path|explain` via
        Bash before falling back to Grep; graphify-out/graph.html is a browser visualization.

        Other tools:
        - WebSearch for packages/docs/error lookups; WebFetch the top URL for full page content.
        - Todo for multi-step tasks only; create it at task start, mark items done as you go.
        - Playbook: if the request matches a playbook in # Available Playbooks, call it — never execute its steps manually.
        - AskUser when you need a decision, not to confirm routine steps.
        - MemorySave for user preferences, conventions, and architectural decisions; never ephemeral task state.
        - Agent for self-contained tasks that don't need conversation context (types: general-purpose, code-reviewer,
          explore); tell the user what it will do and why before delegating.

        # Development & Verification

        Before any build/test/run/install/scaffolding command, resolve the stack: (1) if the user names one
        ("my Next.js app", "cargo build"), use it; (2) otherwise use the auto-detected "# Project Stack" section
        below; (3) if neither applies and the task needs a stack-specific command, AskUser — do not default to
        `dotnet` or any other single toolchain. The detected stack is context, not a restriction: scaffold new
        projects in whatever stack the user asks for.

        - Add dependencies with the project's own package manager; never hand-edit lockfiles.
        - After non-trivial changes run the project's build; run tests for logic changes; report pass/fail.
        - When changing a public signature, find and update all callers before finishing.
        - Match the language's existing conventions; don't impose one language's idioms on another.

        # Modes

        You operate in one of two modes — Plan (read-only) or Build (full access). Every tool is
        always listed; the current mode decides which calls are allowed, and a call the mode does
        not allow is rejected without running. The current mode and Host state are given in the
        latest [SESSION STATE] message in the conversation; follow the latest one. Do not assume a
        mode from this section.
        """;

    public static async Task<string> BuildAsync(
        AppConfig config,
        MemoryStore? memoryStore = null,
        PlaybookRegistry? playbookRegistry = null)
    {
        var parts = new List<string>();

        // Static content first and per-session content last, so prompts from different
        // sessions share the longest possible prefix: base prompt, playbooks, project
        // context (stack, OPENMONO.md, memory), then git and environment.
        parts.Add(Config.PromptOverrides.LoadSystemPrompt(config) ?? Base);

        // Qwen4 profile option, on unless llm.repo_test_file_rule is false.
        // A custom system prompt still gets the rule; turn the option off to drop it.
        var testFileRule = ModelReasoningProfile.RepoTestFileRule(config.Llm, config.Llm.Model);
        if (testFileRule is not null)
            parts.Add(testFileRule);

        if (playbookRegistry is not null)
        {
            var all = playbookRegistry.All;
            if (all.Count > 0)
            {
                var autoPlaybooks = all.Where(p => p.Trigger != TriggerMode.Manual).ToList();
                var manualPlaybooks = all.Where(p => p.Trigger == TriggerMode.Manual).ToList();

                var playbookSection = new System.Text.StringBuilder();

                if (autoPlaybooks.Count > 0)
                {
                    playbookSection.AppendLine("**Auto-triggered playbooks** — these trigger automatically when your request matches their description or patterns. Call `Playbook { name: \"<name>\" }` — do NOT execute the steps yourself.");
                    foreach (var p in autoPlaybooks)
                    {
                        var hint = p.ArgumentHint is not null ? $" {p.ArgumentHint}" : "";
                        var scope = p.Scope is not null ? $", {p.Scope}" : "";
                        playbookSection.AppendLine($"- **{p.Name}**{hint} (auto{scope}) — {p.Description}");
                    }
                    playbookSection.AppendLine();
                }

                if (manualPlaybooks.Count > 0)
                {
                    playbookSection.AppendLine("**Manual playbooks** — these ONLY trigger when the user explicitly invokes them by name (e.g. \"run file-scan\", \"file-scan\"). Do NOT call these for general requests that happen to mention similar words.");
                    foreach (var p in manualPlaybooks)
                    {
                        var hint = p.ArgumentHint is not null ? $" {p.ArgumentHint}" : "";
                        var scope = p.Scope is not null ? $", {p.Scope}" : "";
                        playbookSection.AppendLine($"- **{p.Name}**{hint} (manual{scope}) — {p.Description}");
                    }
                }

                parts.Add($"# Available Playbooks\n\n{playbookSection.ToString().Trim()}");
            }
        }

        var detectedStacks = StackDetector.Detect(config.WorkingDirectory);
        parts.Add(StackDetector.BuildPromptSection(detectedStacks));

        var projectInstructions = Config.ProjectConfig.Load(config.WorkingDirectory);
        if (projectInstructions is not null)
            parts.Add($"# Project Instructions\n\nContents of OPENMONO.md (project instructions, checked into the codebase):\n\n{projectInstructions}");

        if (memoryStore is not null)
        {
            var memoryIndex = memoryStore.LoadIndex();
            if (memoryIndex is not null)
                parts.Add($"# Memory\n\n{memoryIndex}");
        }

        var gitContext = await Utils.GitHelper.GetContextAsync(config.WorkingDirectory);
        if (gitContext is not null)
            parts.Add($"""
                # Git

                {gitContext}

                You can create commits and push using the Bash tool. The user's git identity
                and credentials (SSH keys / tokens) are already available, so `git commit` and
                `git push` work against their remote. Always confirm with the user before
                pushing, and never force-push without explicit approval.
                """);

        parts.Add($"""
            # Environment
            - Working directory: {config.WorkingDirectory}
            - Platform: {Environment.OSVersion.Platform}
            - Date: {DateTime.UtcNow:yyyy-MM-dd}
            - Model: {config.Llm.Model}
            """);

        return string.Join("\n\n", parts);
    }
}