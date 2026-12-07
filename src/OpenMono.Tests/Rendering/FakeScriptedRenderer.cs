using OpenMono.Commands;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Rendering;
using OpenMono.Session;

namespace OpenMono.Tests.Rendering;

/// <summary>
/// An IRenderer that answers prompts from a scripted queue (FIFO) and records
/// everything written, so wizard-style commands can be tested end to end.
/// </summary>
internal sealed class FakeScriptedRenderer : IRenderer
{
    private readonly Queue<string> _answers = new();

    public bool Verbose { get; set; }
    public bool Interactive { get; set; } = true;
    public string[] Written { get; } = [];
    private readonly List<string> _written = [];

    public void Enqueue(params string[] answers)
    {
        foreach (var a in answers) _answers.Enqueue(a);
    }

    public string? DequeueWritten()
    {
        if (_written.Count == 0) return null;
        var line = _written[0];
        _written.RemoveAt(0);
        return line;
    }

    public bool Wrote(string fragment) => _written.Any(l => l.Contains(fragment, StringComparison.Ordinal));

    // IInputReader
    public void EnableCommandSuggestions(CommandRegistry registry) { }
    public string ReadInput() => string.Empty;
    public string? ShowCommandPicker(CommandRegistry registry) => null;

    /// <summary>Scripted answer that simulates a single Ctrl+C at a prompt. Inside a
    /// <see cref="BeginCancellablePrompts"/> scope it throws like the TUI does; outside
    /// one it is answered as an empty line (the TUI just clears the input then).</summary>
    public const string CtrlC = "\u0003";

    private int _cancelScopes;
    public int OpenCancelScopes => _cancelScopes;
    public List<string> Questions { get; } = new();

    public IDisposable BeginCancellablePrompts()
    {
        _cancelScopes++;
        return new PromptCancelScope(() => _cancelScopes--);
    }

    private string Next(string question)
    {
        Questions.Add(question);
        var a = _answers.Count > 0 ? _answers.Dequeue() : "";
        if (a == CtrlC)
        {
            if (_cancelScopes > 0) throw new PromptCancelledException();
            return "";
        }
        return a;
    }

    public Task<string> AskUserAsync(string question, CancellationToken ct)
        => Task.FromResult(Next(question));

    public Task<PermissionResponse> AskPermissionAsync(string toolName, string summary, CancellationToken ct)
        => Task.FromResult(PermissionAnswer);

    /// <summary>What every permission/elevated card answers (default Allow).</summary>
    public PermissionResponse PermissionAnswer { get; set; } = PermissionResponse.Allow;

    public Task<PermissionResponse> AskElevatedPermissionAsync(
        string toolName, string summary, string command, CancellationToken ct)
    {
        ElevatedPrompts.Add((toolName, command));
        return AskPermissionAsync(toolName, summary, ct);
    }

    public List<(string Tool, string Command)> ElevatedPrompts { get; } = new();

    public Task<bool> RequestPlaybookApprovalAsync(PlaybookToolPlan plan, CancellationToken ct)
        => Task.FromResult(true);

    public Task<char[]?> AskSecretAsync(string question, CancellationToken ct)
    {
        SecretPrompts.Add(question);
        if (_secrets.Count > 0)
        {
            var s = _secrets.Dequeue();
            if (s == CtrlC)
            {
                if (_cancelScopes > 0) throw new PromptCancelledException();
                return Task.FromResult<char[]?>(Array.Empty<char>());
            }
            return Task.FromResult(s is null ? null : s.ToCharArray());
        }
        return Task.FromResult<char[]?>(Array.Empty<char>());
    }

    private readonly Queue<string?> _secrets = new();
    public List<string> SecretPrompts { get; } = new();

    /// <summary>Script masked-prompt answers in order; null scripts a cancel
    /// (Esc) so the elevation flow's cancel path can be asserted.</summary>
    public void EnqueueSecret(params string?[] secrets)
    {
        foreach (var s in secrets) _secrets.Enqueue(s);
    }

    public Task<string?> SelectOptionAsync(string title, IReadOnlyList<string> options, int initial, CancellationToken ct)
    {
        var a = Next(title).Trim();
        if (a.Length == 0) return Task.FromResult<string?>(null);
        return Task.FromResult<string?>(int.TryParse(a, out var idx) && idx >= 1 && idx <= options.Count ? options[idx - 1] : a);
    }

    // IOutputSink
    public void StartAssistantResponse() { }
    public void StreamText(string text) { }
    public void EndAssistantResponse(TurnMetrics? metrics = null) { }
    public void AppendThinking(string text, string? agentLabel) { }
    public void CollapseThinking(int charCount, string? agentLabel) { }
    public void ShowWaitingIndicator(string? label, string? agentLabel) { }
    public void ClearWaitingIndicator(string? agentLabel) { }
    public void ShowToolProgress(string label) { }
    public void ClearToolProgress() { }
    public void WriteWelcome(string model, string endpoint) { }
    public void WriteMarkdown(string markdown) { _written.Add(markdown); }
    public void WriteDebug(string message) { }
    public void WriteToolStart(string toolName, string args) { }
    public void WriteToolSuccess(string toolName) { }
    public void WriteToolError(string toolName, string error) { }
    public void WriteToolDenied(string toolName, string reason) { }
    public void WriteToolDiff(string diff) { }
    public void WriteToolContent(string toolName, string filePath, string content) { }
    public void WriteWarning(string message) { _written.Add($"[warn] {message}"); }
    public void WriteError(string message) { _written.Add($"[error] {message}"); }
    public void WriteInfo(string message) { _written.Add(message); }
    public void WriteTodos(IReadOnlyList<TodoItem> todos) { }
    public void ClearConversation() { }

    // ILiveFeedback
    public void BeginTurn() { }
    public void EndTurn() { }
}
