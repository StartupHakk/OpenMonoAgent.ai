using OpenMono.Commands;
using OpenMono.Permissions;
using OpenMono.Playbooks;

namespace OpenMono.Rendering;

public interface IInputReader
{
    void EnableCommandSuggestions(CommandRegistry registry);
    string ReadInput();
    string? ShowCommandPicker(CommandRegistry registry);
    Task<string> AskUserAsync(string question, CancellationToken ct);

    /// <summary>
    /// True when the renderer can interactively prompt (a TUI). Commands that
    /// need to walk the user through input (e.g. the /git add wizard) must
    /// bail out early instead of firing prompts that a redirected terminal
    /// would answer with placeholders.
    /// </summary>
    bool Interactive => false;

    /// <summary>
    /// Masked prompt for secrets (PATs etc.): echoes stars only and never
    /// writes the value to the transcript. Return value is owned by the
    /// caller (zero it or hand it on). <c>null</c> means the user cancelled
    /// (Esc / Back / dialog dismissed) — distinct from an empty array, which
    /// means they confirmed an empty submission. Implementations that cannot
    /// mask should fall back to a regular prompt only when
    /// <see cref="Interactive"/>.
    /// </summary>
    Task<char[]?> AskSecretAsync(string question, CancellationToken ct)
        => Task.FromResult<char[]?>(Array.Empty<char>());

    /// <summary>
    /// Permission card for an ELEVATED host execution (sudo). The elevated
    /// consent flow — card, then a masked password prompt with a bounded
    /// retry loop — is owned by the caller between this call and its return,
    /// so the conversation loop never resumes between attempts. Default:
    /// delegate to the normal <see cref="AskPermissionAsync"/> card for
    /// surfaces without elevated styling.
    /// </summary>
    Task<PermissionResponse> AskElevatedPermissionAsync(
        string toolName, string summary, string command, CancellationToken ct)
        => AskPermissionAsync(toolName, summary, ct);

    Task<string> AskUserAsync(string question, IReadOnlyList<string>? options, CancellationToken ct)
    {
        if (options is not { Count: > 0 })
            return AskUserAsync(question, ct);
        var numbered = string.Join("\n", options.Select((o, i) => $"  [{i + 1}] {o}"));
        return AskUserAsync($"{question}\n{numbered}", ct);
    }

    Task<PermissionResponse> AskPermissionAsync(string toolName, string summary, CancellationToken ct);
    Task<bool> RequestPlaybookApprovalAsync(PlaybookToolPlan plan, CancellationToken ct);

    /// <summary>
    /// Standardized selection menu: present a list of options, navigate with the user's
    /// choice, return the selected option or <c>null</c> to cancel. Every renderer must
    /// implement this explicitly (TUI: input-lane overlay; terminal: numbered prompt).
    /// </summary>
    Task<string?> SelectOptionAsync(string title, IReadOnlyList<string> options, int initial, CancellationToken ct);

    /// <summary>
    /// Opens a scope in which a single Ctrl+C at any prompt (text, masked, menu) throws
    /// <see cref="PromptCancelledException"/> instead of arming the double-Ctrl+C exit.
    /// Multi-step wizards wrap their prompts in it so one Ctrl+C abandons the whole
    /// flow and returns to the TUI. Dispose to restore the normal behaviour.
    /// Default: no-op (renderers whose Ctrl+C is handled by the OS).
    /// </summary>
    IDisposable BeginCancellablePrompts() => PromptCancelScope.None;
}

/// <summary>Thrown by a prompt inside <see cref="IInputReader.BeginCancellablePrompts"/>
/// when the user presses Ctrl+C. Derives from <see cref="OperationCanceledException"/> so
/// an uncaught one is treated as a cancel, never as a crash.</summary>
public sealed class PromptCancelledException : OperationCanceledException
{
    public PromptCancelledException() : base("Prompt cancelled (Ctrl+C).") { }
}

/// <summary>Reference-counted scope used by <see cref="IInputReader.BeginCancellablePrompts"/>.</summary>
public sealed class PromptCancelScope : IDisposable
{
    public static readonly IDisposable None = new PromptCancelScope(null);
    private Action? _onDispose;
    public PromptCancelScope(Action? onDispose) => _onDispose = onDispose;
    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}
