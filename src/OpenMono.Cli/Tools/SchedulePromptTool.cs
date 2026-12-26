using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenMono.Permissions;
using OpenMono.Session;

namespace OpenMono.Tools;

/// <summary>
/// Lets the agent schedule prompts that the session runs automatically later —
/// one-shot reminders ("ping me in 20 minutes") and loops ("check the deploy
/// every 2 hours until it goes green"). Shares one <see cref="SchedulerService"/>
/// with the /remind command, so the user sees the same list either way.
/// </summary>
public sealed class SchedulePromptTool : ToolBase
{
    public override string Name => "schedule_prompt";
    public override string Description =>
        "Schedule a prompt for this session to run automatically. Actions: schedule (create a reminder or repeating loop), " +
        "list, cancel, pause, resume. Use for 'remind me in N minutes', 'check X every N hours until Y', or any request to " +
        "do something later or repeatedly. Times are local; intervals use s/m/h/d units (e.g. 30m, 2h, 1h30m).";
    public override PermissionLevel DefaultPermission => PermissionLevel.AutoAllow;
    public override bool IsConcurrencySafe => true;

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddEnum("action", "What to do", "schedule", "list", "cancel", "pause", "resume")
        .AddString("id", "Reminder id (required for cancel/pause/resume; shown by schedule and list)")
        .AddString("when", "When to fire. Relative: '20m', '2h', '1h30m', '1d'. Or a clock time: '09:30', 'tomorrow 09:00'. Required for schedule one-shot.")
        .AddString("prompt", "The prompt to run when the reminder fires. Required for schedule.")
        .AddString("repeat_every", "Interval for a repeating loop, e.g. '2h', '30m'. Omit for a one-shot. Required with 'until' or 'max_runs'.")
        .AddString("until", "Loop stop condition in plain language (e.g. 'tests pass'). After each run, check it and cancel the loop when satisfied.")
        .AddInteger("max_runs", "Loop: stop after this many runs.")
        .Require("action");

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
    {
        var scheduler = context.Scheduler;
        if (scheduler is null)
            return Task.FromResult(ToolResult.Error(
                "Scheduling is not available on this surface (no session scheduler attached)."));

        var action = input.TryGetProperty("action", out var a) ? a.GetString() : null;
        return action switch
        {
            "schedule" => Task.FromResult(Schedule(input, scheduler, context)),
            "list" => Task.FromResult(List(scheduler)),
            "cancel" => Task.FromResult(Mutate(scheduler.Cancel, input, "cancelled", scheduler, context)),
            "pause" => Task.FromResult(Mutate(scheduler.Pause, input, "paused", scheduler, context)),
            "resume" => Task.FromResult(Mutate(scheduler.Resume, input, "resumed", scheduler, context)),
            _ => Task.FromResult(ToolResult.InvalidInput(
                $"Unknown action '{action}'. Use: schedule, list, cancel, pause, resume.", "")),
        };
    }

    private ToolResult Schedule(JsonElement input, SchedulerService scheduler, ToolContext context)
    {
        if (!input.TryGetProperty("prompt", out var promptProp) || string.IsNullOrWhiteSpace(promptProp.GetString()))
            return ToolResult.InvalidInput("Missing 'prompt': the text to run when the reminder fires.", "");

        var prompt = promptProp.GetString()!.Trim();

        ScheduledPrompt spec;
        var repeatEvery = OptString(input, "repeat_every");
        var when = OptString(input, "when");

        if (!string.IsNullOrWhiteSpace(repeatEvery))
        {
            if (!Commands.ScheduleParser.TryParseDuration(repeatEvery, out var intervalSeconds) || intervalSeconds <= 0)
                return ToolResult.InvalidInput(
                    $"Could not parse repeat_every '{repeatEvery}'. Use s/m/h/d units, e.g. '30m', '2h', '1h30m', '1d'.", "");

            spec = new ScheduledPrompt
            {
                Kind = ScheduledPromptKind.Loop,
                IntervalSeconds = intervalSeconds,
                Prompt = prompt,
                UntilCondition = OptString(input, "until"),
                MaxRuns = input.TryGetProperty("max_runs", out var mr) && mr.TryGetInt32(out var mrv) && mrv > 0 ? mrv : null,
            };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(when))
                return ToolResult.InvalidInput(
                    "Missing 'when' for a one-shot reminder. Use a relative time ('20m', '2h') or a clock time ('09:30', 'tomorrow 09:00'). " +
                    "For a repeating loop, pass 'repeat_every' instead.", "");

            DateTime fireAt;
            if (Commands.ScheduleParser.TryParseDuration(when, out var secs))
                fireAt = DateTime.UtcNow.AddSeconds(secs);
            else if (Commands.ScheduleParser.TryParseClockTime(when, out var clockUtc))
                fireAt = clockUtc;
            else
                return ToolResult.InvalidInput(
                    $"Could not parse 'when' value '{when}'. Use '20m', '2h', '09:30' or 'tomorrow 09:00'.", "");

            spec = new ScheduledPrompt
            {
                Kind = ScheduledPromptKind.OneShot,
                Prompt = prompt,
                FireAtUtc = fireAt,
            };
        }

        ScheduledPrompt saved;
        try { saved = scheduler.Schedule(spec); }
        catch (Exception ex) { return ToolResult.Error($"Could not schedule: {ex.Message}"); }

        var sb = new StringBuilder();
        sb.AppendLine($"Scheduled ({saved.Id}):");
        sb.AppendLine($"  prompt: {saved.Prompt}");
        if (saved.Kind == ScheduledPromptKind.Loop)
        {
            sb.AppendLine($"  repeats: every {Commands.ScheduleParser.FormatDuration(saved.IntervalSeconds ?? 0)}"
                + (saved.UntilCondition is null ? "" : $" until \"{saved.UntilCondition}\"")
                + (saved.MaxRuns is null ? "" : $" (max {saved.MaxRuns} runs)"));
        }
        else
        {
            sb.AppendLine($"  fires once: {saved.NextRunUtc:yyyy-MM-dd HH:mm} UTC ({DescribeDelta(saved.NextRunUtc!.Value - DateTime.UtcNow)})");
        }
        sb.AppendLine($"Local time now: {DateTime.Now:HH:mm}. Report the id ({saved.Id}) to the user so they can cancel it with /remind cancel {saved.Id}.");
        return ToolResult.Success(sb.ToString().TrimEnd());
    }

    private ToolResult List(SchedulerService scheduler)
    {
        var all = scheduler.Store.All
            .Where(p => p.State is ScheduledPromptState.Scheduled or ScheduledPromptState.Paused)
            .OrderBy(p => p.NextRunUtc ?? DateTime.MaxValue)
            .ToList();

        if (all.Count == 0)
            return ToolResult.Success("No active reminders or loops.");

        var sb = new StringBuilder();
        sb.AppendLine("Active scheduled prompts:");
        foreach (var p in all)
        {
            var when = p.Kind == ScheduledPromptKind.Loop
                ? $"every {Commands.ScheduleParser.FormatDuration(p.IntervalSeconds ?? 0)}"
                : p.NextRunUtc is { } n ? $"{n:yyyy-MM-dd HH:mm} UTC" : "?";
            var state = p.State == ScheduledPromptState.Paused ? " [paused]" : "";
            sb.AppendLine($"  {p.Id}  {when}{state}  runs={p.RunCount}  \"{Truncate(p.Prompt, 70)}\""
                + (p.UntilCondition is null ? "" : $"  (until {p.UntilCondition})"));
        }
        return ToolResult.Success(sb.ToString().TrimEnd());
    }

    private ToolResult Mutate(Func<string, bool> op, JsonElement input, string pastTense, SchedulerService scheduler, ToolContext context)
    {
        if (!input.TryGetProperty("id", out var idProp) || string.IsNullOrWhiteSpace(idProp.GetString()))
            return ToolResult.InvalidInput($"Missing 'id'. Use action=list to see reminder ids.", "");

        var id = idProp.GetString()!.Trim();
        if (!op(id))
            return ToolResult.Error($"Could not {pastTense} '{id}' — not found, or already in that state. Use action=list to see ids.");

        return ToolResult.Success($"Reminder {id} {pastTense}.");
    }

    private static string? OptString(JsonElement input, string name) =>
        input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string DescribeDelta(TimeSpan d) =>
        d.TotalDays >= 1 ? $"in {(int)d.TotalDays}d {d.Hours}h"
        : d.TotalHours >= 1 ? $"in {(int)d.TotalHours}h {d.Minutes}m"
        : d.TotalMinutes >= 1 ? $"in {(int)d.TotalMinutes}m"
        : $"in {Math.Max(1, (int)d.TotalSeconds)}s";

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}