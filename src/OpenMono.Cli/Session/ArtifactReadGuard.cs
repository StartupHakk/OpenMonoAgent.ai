using OpenMono.Tools;

namespace OpenMono.Session;

public enum ArtifactReadAction
{
    None,
    Nudge,
    StrongNudge,
    Finish,
}

/// <summary>
/// Stops a model that keeps calling <c>ReadOutput</c> with artifact ids that do not exist. Each
/// attempt uses a fresh made-up id, so the tool+args doom-loop detector never sees a repeat;
/// this guard counts the failures themselves (<see cref="ToolEndCodes.ArtifactNotFound"/>) across
/// batches — interleaved successful calls to other tools don't reset it — and escalates:
/// nudge, strong nudge, then finish the turn. A successful <c>ReadOutput</c> or a new user turn
/// (<see cref="Reset"/>) clears the count.
/// </summary>
public sealed class ArtifactReadGuard
{
    public const int DefaultNudgeAfter = 2;
    public const int DefaultStrongAfter = 4;
    public const int DefaultFinishAfter = 7;

    private readonly int _nudgeAfter;
    private readonly int _strongAfter;
    private readonly int _finishAfter;

    public ArtifactReadGuard(int nudgeAfter = DefaultNudgeAfter, int strongAfter = DefaultStrongAfter, int finishAfter = DefaultFinishAfter)
    {
        _nudgeAfter = nudgeAfter;
        _strongAfter = strongAfter;
        _finishAfter = finishAfter;
    }

    /// <summary>Failed ReadOutput calls since the last success or reset.</summary>
    public int Failures { get; private set; }

    public void Reset() => Failures = 0;

    /// <summary>Records one executed tool batch; returns the escalation that this batch crossed, if any.</summary>
    public ArtifactReadAction OnBatch(IReadOnlyList<ToolCall> calls, IReadOnlyList<ToolResult> results)
    {
        var before = Failures;
        for (var i = 0; i < calls.Count && i < results.Count; i++)
        {
            if (calls[i].Name != "ReadOutput") continue;
            if (results[i].ErrorCode == ToolEndCodes.ArtifactNotFound) Failures++;
            else if (!results[i].IsError) Failures = 0;
        }

        if (Crossed(before, _finishAfter)) return ArtifactReadAction.Finish;
        if (Crossed(before, _strongAfter)) return ArtifactReadAction.StrongNudge;
        if (Crossed(before, _nudgeAfter)) return ArtifactReadAction.Nudge;
        return ArtifactReadAction.None;
    }

    private bool Crossed(int before, int threshold) => threshold > 0 && before < threshold && Failures >= threshold;
}

public static class ArtifactReadPrompts
{
    public static string Nudge(int failures) =>
        $"[System: ReadOutput failed {failures} times: those artifact ids do not exist. ReadOutput only reads an id printed in a \"[output truncated … saved as artifact <id>]\" header; a tool result without that header arrived complete and is already in your context. Do not call ReadOutput again with a guessed id — use the result you already have, FileRead for a file, or `tail -n 50 <log path>` for a background job.]";

    public static string StrongNudge(int failures) =>
        $"[System: ReadOutput has now failed {failures} times with ids that never existed. Stop calling ReadOutput. Continue the task with the tool results already in your context; if something is missing, re-run the command or read the file directly.]";

    public static string Finish(int failures) =>
        $"[System: ReadOutput failed {failures} times in a row with invented artifact ids. This turn is being ended (artifact_read_loop). Stop and tell the user what you were trying to read and what you need next. Do not attempt further tool calls.]";
}
