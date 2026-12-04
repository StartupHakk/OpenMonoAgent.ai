using OpenMono.HostBridge;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Acp;













public sealed class AcpUserInteractionForwarder : IAcpUserInteraction
{
    private readonly AcpSession _session;
    private readonly SseWriter _writer;
    private readonly TimeSpan _timeout;

    public AcpUserInteractionForwarder(AcpSession session, SseWriter writer, TimeSpan timeout)
    {
        _session = session;
        _writer = writer;
        _timeout = timeout;
    }

    public async Task<(bool Allow, string Scope)> RequestPermissionAsync(
        string toolName, string summary, bool dangerous, CancellationToken ct,
        PermissionRequestContext? context = null)
    {
        var elevated = context?.Elevated == true;
        var command = context?.Command;
        var contextKey = elevated
            ? ElevatedPermissionContextKey(toolName)
            : PermissionContextKey(toolName, summary);

        // Session memory first: a remembered grant resolves without a new pause.
        // ELEVATED requests never ride a remembered grant ("allow-all never
        // covers sudo") — they always get their own card + password flow.
        if (!elevated && _session.Store.TryResolve(contextKey) is { } cached)
            return (cached.Allow, cached.Scope.ToWireString());

        // If a pause for this contextKey is already pending (e.g. from a concurrent
        // speculative tool execution), reuse that pause instead of registering a new
        // one. This prevents multiple concurrent calls from each writing their own
        // permission_request SSE event, which would leave stranded pauses that show
        // up as "crashed: Awaiting client Permission response" in the history.
        foreach (var existingId in _session.PendingIds)
        {
            var ctx = _session.LookupPauseContext(existingId);
            if (ctx?.Kind == PendingResponseKind.Permission && ctx?.ContextKey == contextKey)
            {
                Utils.Log.Info($"[OMA_PERM] Reusing in-flight pause id={existingId} for contextKey={contextKey}");
                throw new PendingUserResponseException(existingId, PendingResponseKind.Permission);
            }
        }

        var id = "perm_" + Guid.NewGuid().ToString("N")[..12];

        // A re-driven tool call whose earlier request was queued (concurrent
        // batch) must reuse its existing queue entry rather than mint a second
        // id: claim it, register the pause, and emit the card now.
        if (_session.TryFindQueuedPermission(contextKey) is { } queued
            && _session.ClaimQueuedPermission(queued.Id))
        {
            Utils.Log.Info($"[OMA_PERM_QUEUE] Claiming queued pause id={queued.Id} for contextKey={contextKey}");
            _session.RegisterPause(queued.Id, PendingResponseKind.Permission, contextKey);
            if (queued.Elevated) _session.MarkPauseElevated(queued.Id);
            await _writer.WriteEventAsync("permission_request", new
            {
                id = queued.Id,
                tool = queued.ToolName,
                summary = queued.Summary,
                dangerous = queued.Dangerous,
                elevated = queued.Elevated,
                needs_password = queued.Elevated,
                command = queued.Command,
            });
            DesktopNotifier.Alert(
                queued.Elevated ? "OpenMono — ELEVATED permission needed" : "OpenMono — permission needed",
                queued.Elevated
                    ? $"The agent needs root (sudo) on the host to run: {queued.Command}"
                    : $"The agent needs your permission to run {queued.ToolName}.");
            throw new PendingUserResponseException(queued.Id, PendingResponseKind.Permission);
        }

        // Try to process immediately, or queue if another permission is in flight
        bool shouldProcess = _session.TryEnqueuePermission(id, toolName, summary, dangerous, elevated, command, contextKey);

        if (shouldProcess)
        {
            // Register pause and emit permission_request
            var tcs = _session.RegisterPause(id, PendingResponseKind.Permission, contextKey);
            if (elevated) _session.MarkPauseElevated(id);
            await _writer.WriteEventAsync("permission_request", new
            {
                id,
                tool = toolName,
                summary,
                dangerous,
                // ELEVATED variant (additive; older clients ignore the fields):
                // the card is a root consent, an allow opens the password
                // prompt, and the response carries `password`.
                elevated,
                needs_password = elevated,
                command,
            });

            // Alert the user in case they've switched away from this agent's tab.
            DesktopNotifier.Alert(
                elevated ? "OpenMono — ELEVATED permission needed" : "OpenMono — permission needed",
                elevated
                    ? $"The agent needs root (sudo) on the host to run: {command}"
                    : $"The agent needs your permission to run {toolName}.");
        }

        throw new PendingUserResponseException(id, PendingResponseKind.Permission);
    }

    public async Task<bool> RequestPlaybookApprovalAsync(PlaybookToolPlan plan, CancellationToken ct)
    {
        var contextKey = "playbook:" + plan.PlaybookName;

        // If approval already granted this session (remembered on resume), return it.
        if (_session.Store.TryResolve(contextKey) is { } cachedPlaybook)
        {
            Utils.Log.Info($"[OMA_PLAYBOOK] RequestPlaybookApprovalAsync: using cached approval for {plan.PlaybookName}");
            return cachedPlaybook.Allow;
        }

        var id = "pbk_" + Guid.NewGuid().ToString("N")[..12];
        var tcs = _session.RegisterPause(id, PendingResponseKind.PlaybookApproval, contextKey);
        Utils.Log.Info($"[OMA_PLAYBOOK] RequestPlaybookApprovalAsync: pause registered id={id} playbook={plan.PlaybookName} requiresModeSwitch={plan.RequiresModeSwitch}");

        await _writer.WriteEventAsync("playbook_permission_request", new
        {
            id,
            playbookName = plan.PlaybookName,
            steps = plan.Steps.Select(s => new
            {
                id = s.Id,
                gate = s.Gate.ToString(),
                description = s.Description,
            }),
            tools = plan.Tools.Select(t => new { name = t.Name, isReadOnly = t.IsReadOnly, dangerous = t.Dangerous }),
            requiresModeSwitch = plan.RequiresModeSwitch,
        });

        DesktopNotifier.Alert(
            "OpenMono — approval needed",
            $"The agent needs your approval to run the '{plan.PlaybookName}' playbook.");

        Utils.Log.Info($"[OMA_PLAYBOOK] RequestPlaybookApprovalAsync: awaiting approval id={id}");
        throw new PendingUserResponseException(id, PendingResponseKind.PlaybookApproval);
    }

    public async Task<bool> RequestToggleModeAsync(string reason, CancellationToken ct)
    {
        var contextKey = "toggle_mode:" + reason;

        if (_session.Store.TryResolve(contextKey) is { } cachedToggle)
            return cachedToggle.Allow;

        var id = "mode_" + Guid.NewGuid().ToString("N")[..12];
        _session.RegisterPause(id, PendingResponseKind.ToggleMode, contextKey);

        await _writer.WriteEventAsync("toggle_mode_request", new
        {
            id,
            reason,
        });

        throw new PendingUserResponseException(id, PendingResponseKind.ToggleMode);
    }

    public async Task<string?> RequestUserInputAsync(string question, CancellationToken ct)
    {
        // No general caching: every free-form question prompts. (Host-exec
        // authorization caching lives in the bridge's HostExecPermissionStore
        // as grants, never replayed answers.)
        var id = "ask_" + Guid.NewGuid().ToString("N")[..12];
        _session.RegisterPause(id, PendingResponseKind.UserInput, question);

        await _writer.WriteEventAsync("user_input_request", new
        {
            id,
            question,
        });

        DesktopNotifier.Alert(
            "OpenMono — input needed",
            "The agent is waiting for your input.");

        throw new PendingUserResponseException(id, PendingResponseKind.UserInput);
    }

    public async Task RequestSecretAsync(string title, string profileName, string keyPath, CancellationToken ct)
    {
        // No caching of secrets — every locked key prompts fresh (a passphrase is
        // verified per submission, not remembered as a decision). The verified
        // passphrase is held separately in SessionSecretRegistry for the session.
        var id = "sec_" + Guid.NewGuid().ToString("N")[..12];
        var contextKey = SecretContextKey(profileName);
        _session.RegisterPause(id, PendingResponseKind.Secret, contextKey);
        _session.RegisterSecretPause(id, contextKey, keyPath, profileName);

        await _writer.WriteEventAsync("secret_request", new
        {
            id,
            kind = "ssh_passphrase",
            title,
            profile = profileName,
            // The webview renders the SAME protected modal as sudo 'ask'; the value
            // rides back on a secret_response under `password` so existing masking
            // applies. keyPath is never shown to the user.
        });

        DesktopNotifier.Alert(
            "OpenMono — key passphrase needed",
            $"The agent needs the passphrase for the git SSH key ({profileName}).");

        throw new PendingUserResponseException(id, PendingResponseKind.Secret);
    }

    public static string SecretContextKey(string profileName) => "git_secret:" + profileName;


    // Cache by tool name only so one Allow covers all invocations of a tool in a
    // session. Caching by {toolName}|{summary} required a separate dialog for every
    // distinct query/URL, producing 7+ prompts for a single web-research turn.
    // Dangerous tools still show a warning in the UI; they just don't re-prompt
    // if the user already approved that tool earlier in the session.
    public static string PermissionContextKey(string toolName, string summary)
        => toolName;

    /// <summary>Elevated (sudo) permission pauses carry a distinct context key so
    /// their one-shot grant cannot overwrite — or be wiped along with — the plain
    /// session-level grant for the same tool (PermissionStore is keyed by name).</summary>
    public static string ElevatedPermissionContextKey(string toolName)
        => Permissions.PermissionEngine.ElevatedGrantKey(toolName);
}
