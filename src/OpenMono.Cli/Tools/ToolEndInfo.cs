using OpenMono.Session;

namespace OpenMono.Tools;

/// <summary>
/// Machine-readable outcome codes carried on the ACP <c>tool_end</c> event as
/// <c>error_code</c>, so clients can tell "the policy refused this" apart from
/// "it ran and failed" without parsing tool output text.
/// </summary>
public static class ToolEndCodes
{
    /// <summary>The user declined the permission request (once or for the session).</summary>
    public const string PermissionDenied = "permission_denied";

    /// <summary>Refused because the session is in Plan (read-only) mode.</summary>
    public const string PlanModeBlocked = "plan_mode_blocked";

    /// <summary>Refused by a policy rule (blocked binary, protected path, deny rule, mode gate).</summary>
    public const string CapabilityBlocked = "capability_blocked";

    /// <summary>ReadOutput was given an artifact id that this session never saved (made up, stale, or not an artifact at all).</summary>
    public const string ArtifactNotFound = "artifact_not_found";

    /// <summary>The command ran and exited with a non-zero status (see <c>exit_code</c>).</summary>
    public const string ExitNonZero = "exit_nonzero";
}

/// <summary>What a client needs to render a finished tool row.</summary>
public readonly record struct ToolEndInfo(string? ErrorCode, int? ExitCode)
{
    /// <summary>
    /// Classifies a completed tool result. A failed shell command whose output
    /// starts with "Exit code: N" (Bash and HostExec both use that shape) is
    /// reported as <see cref="ToolEndCodes.ExitNonZero"/> with its exit code, unless
    /// the tool already set a more specific code. Successful results carry nothing.
    /// </summary>
    public static ToolEndInfo FromResult(ToolResult result)
    {
        if (!result.IsError) return new(null, null);

        var exit = ToolResultLog.ExitCodeOf(result);
        var isShellExit = exit is { } code && code != 0;
        if (isShellExit && (result.ErrorCode is null || result.ErrorCode == HostExecOutcome.ErrExecFailed))
            return new(ToolEndCodes.ExitNonZero, exit);

        return new(result.ErrorCode, isShellExit ? exit : null);
    }
}
