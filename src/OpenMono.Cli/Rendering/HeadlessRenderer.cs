using OpenMono.Permissions;

namespace OpenMono.Rendering;

/// <summary>
/// Renderer for <c>openmono -p</c> (headless) runs. Assistant text streams to stdout
/// (same shape as the classic terminal renderer); every diagnostic — warnings, tool
/// activity, todos, welcome — goes to stderr so stdout stays a clean capture channel
/// for scripts and cron. Nothing ever blocks on a prompt: permission requests are
/// denied with a hint, questions and menus return the standard non-interactive
/// notice. Works on a TTY too — headless is about no prompts, not redirected stdio.
/// </summary>
public sealed class HeadlessRenderer : TerminalRenderer
{
    /// <summary>Headless never prompts, whatever stdio looks like.</summary>
    public override bool Interactive => false;

    // ── Diagnostics → stderr ────────────────────────────────────────────────

    public override void WriteWarning(string message) => Console.Error.WriteLine($"⚠ {message}");

    public override void WriteError(string message) => Console.Error.WriteLine($"✗ {message}");

    public override void WriteInfo(string message) => Console.Error.WriteLine(message);

    public override void WriteWelcome(string model, string endpoint)
        => Console.Error.WriteLine($"openmono headless — model={model} endpoint={endpoint}");

    public override void WriteToolStart(string toolName, string args)
        => Console.Error.WriteLine($"⚙ {toolName}");

    public override void WriteToolSuccess(string toolName)
        => Console.Error.WriteLine($"✓ {toolName}");

    public override void WriteToolError(string toolName, string error)
        => Console.Error.WriteLine($"✗ {toolName}: {error}");

    public override void WriteToolDenied(string toolName, string reason)
        => Console.Error.WriteLine($"⛔ {toolName} denied: {reason}");

    public override void WriteTodos(IReadOnlyList<Session.TodoItem> todos)
    {
        if (todos.Count == 0) return;
        Console.Error.WriteLine("── todos ──");
        foreach (var todo in todos)
            Console.Error.WriteLine($"  [{todo.Status}] {todo.Content}");
    }

    // ── Animations: silent (they write escape-code churn to stdout) ────────

    public override void ShowWaitingIndicator(string? label, string? agentLabel) { }

    public override void ClearWaitingIndicator(string? agentLabel) { }

    public override void ShowToolProgress(string label) { }

    public override void AppendThinking(string text, string? agentLabel) { }

    public override void CollapseThinking(int charCount, string? agentLabel) { }

    public override void StartAssistantResponse() { }

    public override void EndAssistantResponse(TurnMetrics? metrics = null) => Console.Out.Flush();

    // ── Prompts: never block ────────────────────────────────────────────────

    public override Task<string> AskUserAsync(string question, CancellationToken ct)
    {
        Console.Error.WriteLine($"[headless] cannot ask the user: {question}");
        return Task.FromResult(
            "[Non-interactive session: cannot ask the user a question. Make a decision based on available information and continue, or stop and report what is blocking.]");
    }

    public override Task<char[]?> AskSecretAsync(string question, CancellationToken ct)
    {
        Console.Error.WriteLine($"[headless] cannot ask for a secret: {question}");
        return Task.FromResult<char[]?>(null);
    }

    public override Task<PermissionResponse> AskPermissionAsync(string toolName, string summary, CancellationToken ct)
    {
        Console.Error.WriteLine($"[headless] {toolName} needs approval, but this is a headless run — denying. Pre-approve it in settings.json (permissions) or run interactively once.");
        return Task.FromResult(PermissionResponse.Deny);
    }

    public override Task<string?> SelectOptionAsync(string title, IReadOnlyList<string> options, int initial, CancellationToken ct)
        => Task.FromResult<string?>(null);

    public override Task<bool> RequestPlaybookApprovalAsync(OpenMono.Playbooks.PlaybookToolPlan plan, CancellationToken ct)
    {
        Console.Error.WriteLine($"[headless] playbook '{plan.PlaybookName}' needs approval, but this is a headless run — denying.");
        return Task.FromResult(false);
    }
}