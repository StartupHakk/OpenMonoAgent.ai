namespace OpenMono.Acp;

using OpenMono.Session;

public interface IAcpEventSink
{
    Task OnTextDeltaAsync(string content);
    Task OnThinkingDeltaAsync(string content);


    Task OnToolStartAsync(string callId, string name, string summary, string? arguments = null);

    Task OnToolStatusAsync(string callId, string status);

    // error_code vocabulary: permission_denied, plan_mode_blocked, capability_blocked,
    // exit_nonzero (with exitCode), artifact_not_found (ReadOutput given an id the session never saved),
    // or a tool-specific code. Null on success.
    Task OnToolEndAsync(string callId, string name, bool ok, double durationMs, string? reason = null, string? errorCode = null, int? exitCode = null);

    Task OnToolResultPreviewAsync(string callId, string preview, string? artifactId);

    // Emitted when the session mode changes DURING a turn (e.g. the LLM called
    // EnterPlanMode/ExitPlanMode). Lets the frontend keep its Plan/Build toggle in sync —
    // the agent must never change mode without the UI/TUI learning about it. The backend is
    // the source of truth; this is how it pushes an agent-initiated change to the frontend.
    Task OnModeChangedAsync(string mode);

    // Emitted when the agent has presented a plan (CreatePlan). Carries the plan content and its
    // session-stable id so the frontend renders the plan + proceed-options (buttons) as one card
    // and can retire stale cards; the choice routes back through a plan_decision turn keyed by id.
    Task OnPlanReadyAsync(string planContent, string? planPath, string planId);

    Task OnCompactionStartedAsync(string reason, int promptTokens);

    Task OnCompactionAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? reason = null, int messagesBefore = 0, int messagesAfter = 0, int tokensBefore = 0, int tokensAfter = 0, int chunks = 1);

    Task OnCheckpointAsync(int messagesCompressed, double durationSeconds, int checkpointIndex, string? summaryText = null, string? trigger = null, int messagesKept = 0, int tokensAfter = 0, bool mergedPrevious = false);

    Task OnCheckpointStartedAsync(string trigger, int promptTokens);

    Task OnThinkingChangedAsync(string level, bool enabled, string[] levels, string description);
    // contextTokens = prompt tokens of the most recent API call (current context occupancy);
    // contextWindow = the model's n_ctx (denominator for a context-usage gauge).
    // genTps = most recent turn's live generation rate; avgTps = session rolling average (tok/s).
    Task OnUsageAsync(int inputTokens, int outputTokens, int totalTokens, int contextTokens, int contextWindow, double genTps, double avgTps);

    // Progress lines forwarded from sub-agents via WriteOutput/StreamText.
    // These are distinct from the main assistant text stream.
    // Fire-and-forget from synchronous ToolContext delegates; order is best-effort.
    Task OnSubAgentLogAsync(string line);

    // Emitted when the LLM output hit the max_tokens limit and incomplete tool calls
    // were dropped. The toolName identifies which call was truncated (or "unknown" if
    // no call survived). Lets the frontend show a warning banner.
    Task OnOutputTruncatedAsync(string toolName);

    // Richer variant of OnOutputTruncatedAsync. When reason == "thinking_only" no parsed
    // tool call survived the truncation at all — the model burned its entire output budget
    // on reasoning and the turn was retried. thinkingChars is how much reasoning the model
    // produced before the budget ran out. Default forwards to the original method so
    // existing implementors compile unchanged.
    Task OnOutputTruncatedAsync(string toolName, string? reason, int thinkingChars)
        => OnOutputTruncatedAsync(toolName);

    // Emitted when a playbook abort / doom-loop escalation ends the turn with a
    // User-role stop barrier. Harness must surface to the user and wait for
    // direction before sending the next turn (see SessionMetadata.AwaitingEscalationAck).
    Task OnEscalatedAsync(string kind, string scope, string? errorCode = null) => Task.CompletedTask;
}
