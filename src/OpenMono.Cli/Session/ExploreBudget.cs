using System.Text.Json;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Tools;

namespace OpenMono.Session;

public enum ExploreBudgetAction
{
    None = 0,
    /// <summary>N consecutive non-act tools with no act this streak — nudge to act or justify.</summary>
    Nudge,
    /// <summary>N+M consecutive non-act tools — end the turn (explore_without_act).</summary>
    Finish,
    /// <summary>Wandering after a successful edit + passing targeted test — wrap-up nudge.</summary>
    PostSuccessNudge,
    /// <summary>Continued wandering past the wrap-up allowance — end the turn (post_success_wander).</summary>
    PostSuccessFinish,
}

/// <summary>
/// Two adjacent turn guards, evaluated once per tool batch:
///
/// 1. Explore/read budget — counts consecutive non-act tool calls (FileRead/Grep/Glob/
///    ListDirectory/ReadOutput, read-only shell commands, and anything else that is not an
///    act). An act resets the streak: FileWrite/FileEdit/ApplyPatch/CreatePlan/ImplementPlan,
///    and any Bash/HostExec command that is not plainly read-only (see
///    <see cref="ReadOnlyCommand"/>: builds, migrations, installs, <c>sed -i</c>, redirections,
///    container commands and unknown programs all count as acts). After
///    <see cref="NudgeAfter"/> consecutive non-act calls it nudges the model to start
///    writing/planning (or explain what it still needs); after <see cref="FinishAfter"/> more it
///    ends the turn instead of letting an explore-only turn run to the iteration cap.
///
/// 2. Post-success wrap-up — once the turn has a successful write act AND a later passing
///    targeted test run (dotnet test / npm test / pytest / ...), further investigation or
///    edits to paths outside the files already touched this turn count as wandering: first a
///    wrap-up nudge, then the turn ends after <see cref="PostSuccessFinishAfter"/> more.
///
/// Every threshold is configurable (AppConfig + env vars); 0 disables its stage. Never reverts
/// or blocks work — it only injects User-role messages and finishes the turn.
/// </summary>
public sealed class ExploreBudgetTracker(AppConfig config)
{
    private static readonly string[] ActToolNames =
        ["FileWrite", "FileEdit", "ApplyPatch", "CreatePlan", "ImplementPlan"];

    private static readonly string[] WriteToolNames = ["FileWrite", "FileEdit", "ApplyPatch"];

    /// <summary>Shell tools whose calls count as acts unless the command is plainly read-only.</summary>
    private static readonly string[] ShellToolNames = ["Bash", "HostExec"];

    private static readonly string[] TestCommandMarkers =
    [
        "dotnet test", "dotnet vstest", "npm test", "npx vitest", "npx jest", "pnpm test",
        "yarn test", "pytest", "python -m pytest", "go test", "cargo test", "make test",
        "./gradlew test", "gradle test", "mvn test",
    ];

    /// <summary>Consecutive non-act calls before the explore nudge. 0 disables the nudge.</summary>
    public int NudgeAfter { get; } = config.ExploreNudgeAfterValue;

    /// <summary>Additional consecutive non-act calls after the nudge before finishing. 0 disables.</summary>
    public int FinishAfter { get; } = config.ExploreFinishAfterValue;

    /// <summary>Wander calls allowed after the wrap-up nudge before finishing. 0 disables the guard.</summary>
    public int PostSuccessFinishAfter { get; } = config.PostSuccessFinishAfterValue;

    private int _consecutiveNonAct;
    private bool _hasSuccessfulWrite;
    private bool _postSuccessArmed;
    private int _wanderCalls;
    private readonly HashSet<string> _touchedPaths = new(StringComparer.OrdinalIgnoreCase);

    public void Reset()
    {
        _consecutiveNonAct = 0;
        _hasSuccessfulWrite = false;
        _postSuccessArmed = false;
        _wanderCalls = 0;
        _touchedPaths.Clear();
    }

    /// <summary>
    /// Evaluates one executed tool batch. Returns the action the caller should surface: a
    /// User-role nudge, or a FinishTurn (the caller must end the turn). Post-success arming is
    /// recognised in the batch that contains the passing test; that batch itself is not counted
    /// as wandering.
    /// </summary>
    public ExploreBudgetAction OnBatch(List<ToolCall> calls, List<ToolResult> results)
    {
        var armedBefore = _postSuccessArmed;
        var action = ExploreBudgetAction.None;

        foreach (var (call, result) in calls.Zip(results))
        {
            var act = IsAct(call.Name);

            // Post-success wandering: non-act calls, or act calls outside the touched set.
            // Evaluated against the arming state from *before* this batch so the passing test
            // run itself never counts.
            if (armedBefore && PostSuccessFinishAfter > 0)
            {
                var wander = !act;
                if (!act || IsOutOfScope(call))
                {
                    _wanderCalls++;
                    if (_wanderCalls == 1)
                        action = ExploreBudgetAction.PostSuccessNudge;
                    else if (_wanderCalls > PostSuccessFinishAfter)
                        action = ExploreBudgetAction.PostSuccessFinish;
                }
            }

            if (act || IsShellAct(call))
            {
                _consecutiveNonAct = 0;
                if (IsWriteTool(call.Name) && !result.IsError)
                {
                    _hasSuccessfulWrite = true;
                    if (PathOf(call) is { } path)
                        _touchedPaths.Add(path);
                }
            }
            else if (NudgeAfter > 0 || FinishAfter > 0)
            {
                _consecutiveNonAct++;
                if (_consecutiveNonAct == NudgeAfter)
                    action = ExploreBudgetAction.Nudge;
                else if (FinishAfter > 0 && _consecutiveNonAct >= NudgeAfter + FinishAfter)
                    action = ExploreBudgetAction.Finish;
            }

            // Arm the wrap-up guard on a successful test command following a successful write.
            if (!_postSuccessArmed && _hasSuccessfulWrite && IsTestCall(call, result))
                _postSuccessArmed = true;
        }

        return action;
    }

    private bool IsOutOfScope(ToolCall call) =>
        PathOf(call) is { } path && !_touchedPaths.Contains(path);

    private static bool IsAct(string name) =>
        ActToolNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A Bash/HostExec call that is not plainly read-only. Resets the explore streak only; the
    /// post-success wrap-up guard keeps treating shell calls as non-act so re-running tests or
    /// poking at unrelated failures after a successful change still counts as wandering.
    /// </summary>
    internal static bool IsShellAct(ToolCall call) =>
        ShellToolNames.Contains(call.Name, StringComparer.OrdinalIgnoreCase)
        && !ReadOnlyCommand.IsReadOnly(ArgumentString(call, "command"));

    private static bool IsWriteTool(string name) =>
        WriteToolNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool IsTestCall(ToolCall call, ToolResult result)
    {
        if (result.IsError || !string.Equals(call.Name, "Bash", StringComparison.OrdinalIgnoreCase))
            return false;
        var command = ArgumentString(call, "command");
        if (string.IsNullOrWhiteSpace(command))
            return false;
        return TestCommandMarkers.Any(m => command.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static string? PathOf(ToolCall call) => ArgumentString(call, "file_path") ?? ArgumentString(call, "path");

    private static string? ArgumentString(ToolCall call, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            if (doc.RootElement.TryGetProperty(property, out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                var value = el.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
        }
        catch
        {
            // Malformed args — treat as no path.
        }
        return null;
    }
}

/// <summary>
/// Canonical model-facing explore-budget prompts, kept next to the tracker so the nudge text is
/// stable across call sites.
/// </summary>
public static class ExploreBudgetPrompts
{
    public static string Nudge(int count) =>
        $"[System: Explore budget — you have made {count} read/explore tool calls this turn and no write, edit, or plan yet. Either start acting now (FileWrite/FileEdit/CreatePlan), or briefly state in text exactly what you still need to read and why before reading more. Do not continue exploring without one of these.]";

    public static string Finish(int count) =>
        $"[System: Explore budget exceeded — {count} consecutive read/explore calls with no write or plan. This turn is being ended (explore_without_act). Stop and tell the user what you learned, what you were looking for, and what you need from them. Do not attempt further tool calls.]";

    public static string PostSuccessNudge() =>
        "[System: Post-success wrap-up — you already made the edit and the targeted test passed. Do not investigate pre-existing or unrelated test failures, and do not edit files outside the paths already touched this turn. Wrap up now: summarize what changed and stop. Further wandering will end this turn.]";

    public static string PostSuccessFinish() =>
        "[System: Post-success wrap-up exceeded — the work succeeded but the turn kept wandering past the allowed follow-up calls. This turn is being ended (post_success_wander). Stop and summarize the completed change to the user. Do not attempt further tool calls.]";
}
