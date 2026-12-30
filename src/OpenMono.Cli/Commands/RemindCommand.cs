using System.Globalization;
using System.Text;
using OpenMono.Session;

namespace OpenMono.Commands;

/// <summary>
/// Parses the scheduling syntax shared by /remind and the schedule_prompt tool:
/// durations ("20m", "1h30m"), clock times ("09:30", "tomorrow 09:30") and
/// intervals ("every 2h", "every 30m").
/// </summary>
public static class ScheduleParser
{
    /// <summary>Parses a duration like "30s", "20m", "2h", "1d", "1h30m" into seconds.</summary>
    public static bool TryParseDuration(string text, out int seconds)
    {
        seconds = 0;
        text = text.Trim().ToLowerInvariant();
        if (text.Length == 0) return false;

        // Allow a bare number = minutes.
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bare))
        {
            var bareSecs = bare * 60;
            if (bareSecs <= 0 || bareSecs > int.MaxValue) return false;
            seconds = (int)bareSecs;
            return true;
        }

        long total = 0;
        var i = 0;
        var matched = false;
        while (i < text.Length)
        {
            var start = i;
            while (i < text.Length && char.IsDigit(text[i])) i++;
            if (i == start) return false; // non-digit where a number was expected
            if (!long.TryParse(text.AsSpan(start, i - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
                return false;
            if (i >= text.Length) return false; // trailing number without a unit

            var unit = text[i];
            i++;
            long mult = unit switch
            {
                's' => 1,
                'm' => 60,
                'h' => 3600,
                'd' => 86400,
                _ => 0,
            };
            if (mult == 0) return false;
            total += num * mult;
            if (total > int.MaxValue) return false;
            matched = true;
        }

        seconds = matched && total > 0 ? (int)total : 0;
        return seconds > 0;
    }

    /// <summary>Formats seconds back into a compact human duration ("2h", "30m", "45s").</summary>
    public static string FormatDuration(int seconds)
    {
        if (seconds % 86400 == 0) return $"{seconds / 86400}d";
        if (seconds % 3600 == 0) return $"{seconds / 3600}h";
        if (seconds % 60 == 0) return $"{seconds / 60}m";
        return $"{seconds}s";
    }

    /// <summary>
    /// Parses a clock time into the next UTC instant it occurs at (today or tomorrow).
    /// Accepts "HH:MM", "H:MMam/pm", optionally prefixed with "today "/"tomorrow ".
    /// </summary>
    public static bool TryParseClockTime(string text, out DateTime utc)
    {
        utc = default;
        text = text.Trim().ToLowerInvariant();

        var dayOffset = 0;
        if (text.StartsWith("today ")) { text = text[6..].Trim(); }
        else if (text.StartsWith("tomorrow ")) { dayOffset = 1; text = text[9..].Trim(); }

        if (!TimeSpan.TryParseExact(text,
                new[] { @"h\:mm", @"h\:mm:ss", @"hh\:mm", @"hh\:mm:ss" },
                CultureInfo.InvariantCulture, out var ts))
        {
            // Try 12-hour with am/pm.
            if (!TimeSpan.TryParseExact(text,
                    new[] { @"h\:mmtt", @"hh\:mm:ss tt", @"h\:mm:ss tt" },
                    CultureInfo.InvariantCulture, out ts))
                return false;
        }

        var localNow = DateTime.Now;
        var local = localNow.Date.Add(ts).AddDays(dayOffset);
        // If the time already passed today (and no tomorrow was asked for), roll to tomorrow.
        if (dayOffset == 0 && local <= localNow) local = local.AddDays(1);
        utc = local.ToUniversalTime();
        return true;
    }
}

public sealed class RemindCommand : ICommand
{
    public string Name => "remind";
    public string Description => "Schedule a prompt to run automatically: /remind 20m do X | /remind 09:30 do X | /remind every 2h check X";
    public CommandType Type => CommandType.Local;

    private readonly SchedulerService? _scheduler;

    public RemindCommand() { }
    public RemindCommand(SchedulerService? scheduler) => _scheduler = scheduler;

    public Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var scheduler = _scheduler ?? context.Scheduler;
        if (scheduler is null)
        {
            context.Renderer.WriteError("Scheduling is not available in this surface.");
            return Task.CompletedTask;
        }

        if (args.Length == 0)
        {
            context.Renderer.WriteInfo(Usage());
            return Task.CompletedTask;
        }

        // Subcommands: list / cancel / pause / resume.
        var head = args[0].ToLowerInvariant();
        if (head is "list" or "ls")
        {
            List(scheduler, context);
            return Task.CompletedTask;
        }
        if (head is "cancel" or "rm" or "delete")
        {
            if (args.Length < 2) { context.Renderer.WriteError("Usage: /remind cancel <id>"); return Task.CompletedTask; }
            Cancel(scheduler, args[1], context);
            return Task.CompletedTask;
        }
        if (head is "pause")
        {
            if (args.Length < 2) { context.Renderer.WriteError("Usage: /remind pause <id>"); return Task.CompletedTask; }
            Toggle(scheduler.Pause(args[1]), "paused", args[1], context);
            return Task.CompletedTask;
        }
        if (head is "resume")
        {
            if (args.Length < 2) { context.Renderer.WriteError("Usage: /remind resume <id>"); return Task.CompletedTask; }
            Toggle(scheduler.Resume(args[1]), "resumed", args[1], context);
            return Task.CompletedTask;
        }

        Schedule(args, scheduler, context);
        return Task.CompletedTask;
    }

    private static string Usage() => string.Join("\n", new[]
    {
        "Schedule prompts to run automatically:",
        "  /remind 20m run the tests               — fire once in 20 minutes",
        "  /remind 09:30 summarize the logs        — fire once at 09:30 local time",
        "  /remind every 2h check deploy status    — repeat every 2 hours",
        "  /remind every 30m check CI until it goes green",
        "",
        "Manage:",
        "  /remind list                            — show all reminders",
        "  /remind cancel <id>                     — stop a reminder",
        "  /remind pause <id>  /  /remind resume <id>",
        "",
        "Durations: 30s, 20m, 2h, 1d, 1h30m (bare number = minutes).",
    });

    private static void Schedule(string[] args, SchedulerService scheduler, CommandContext context)
    {
        var joined = string.Join(' ', args).Trim();

        // Loop form: "every <duration> [until <condition>] [max <n>] [prompt...]"
        if (joined.StartsWith("every ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = joined[6..].Trim();
            if (!TrySplitInterval(rest, out var intervalText, out var remainder))
            {
                context.Renderer.WriteError("Could not parse interval. Usage: /remind every 2h <prompt>");
                return;
            }
            if (!ScheduleParser.TryParseDuration(intervalText, out var intervalSeconds))
            {
                context.Renderer.WriteError($"Could not parse interval '{intervalText}'. Try: 2h, 30m, 45s, 1d, 1h30m.");
                return;
            }

            string? until = null;
            int? maxRuns = null;
            var prompt = remainder;

            // Trailing "until <condition>" clause.
            var untilIdx = IndexOfKeyword(prompt, "until");
            if (untilIdx > 0)
            {
                until = prompt[(untilIdx + 5)..].Trim();
                prompt = prompt[..untilIdx].Trim();
            }
            // Trailing "max <n>" clause.
            var maxIdx = IndexOfKeyword(prompt, "max");
            if (maxIdx > 0 && int.TryParse(prompt[(maxIdx + 3)..].Trim(), out var parsedMax))
            {
                maxRuns = parsedMax;
                prompt = prompt[..maxIdx].Trim();
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                context.Renderer.WriteError("Missing the prompt to run. Usage: /remind every 2h <prompt>");
                return;
            }

            var p = scheduler.Schedule(new ScheduledPrompt
            {
                Kind = ScheduledPromptKind.Loop,
                IntervalSeconds = intervalSeconds,
                Prompt = prompt,
                UntilCondition = until,
                MaxRuns = maxRuns,
            });
            context.Renderer.WriteInfo($"⏰ Loop scheduled ({p.Id}): every {ScheduleParser.FormatDuration(intervalSeconds)} — \"{prompt}\""
                + (until is null ? "" : $" (until {until})")
                + (maxRuns is null ? "" : $" (max {maxRuns} runs)")
                + $". Next run {p.NextRunUtc:HH:mm} UTC. Stop with: /remind cancel {p.Id}");
            return;
        }

        // One-shot form: "<duration|time> <prompt>"
        var tokens = joined.Split(' ', 2);
        if (tokens.Length < 2 || string.IsNullOrWhiteSpace(tokens[1]))
        {
            context.Renderer.WriteError("Usage: /remind 20m <prompt>  |  /remind 09:30 <prompt>");
            return;
        }
        var whenText = tokens[0];
        var promptText = tokens[1].Trim();

        DateTime fireAt;
        if (ScheduleParser.TryParseDuration(whenText, out var secs))
        {
            fireAt = DateTime.UtcNow.AddSeconds(secs);
        }
        else if (ScheduleParser.TryParseClockTime(whenText, out var clockUtc))
        {
            fireAt = clockUtc;
        }
        else
        {
            context.Renderer.WriteError($"Could not parse time '{whenText}'. Try: 20m, 2h, 09:30, tomorrow 09:00.");
            return;
        }

        var oneShot = scheduler.Schedule(new ScheduledPrompt
        {
            Kind = ScheduledPromptKind.OneShot,
            Prompt = promptText,
            FireAtUtc = fireAt,
        });
        context.Renderer.WriteInfo($"⏰ Reminder scheduled ({oneShot.Id}): fires {fireAt:yyyy-MM-dd HH:mm} UTC (~{fireAt - DateTime.UtcNow:hh\\mmss} from now) — \"{promptText}\". Cancel with: /remind cancel {oneShot.Id}");
    }

    /// <summary>Splits "2h check the deploy" into ("2h", "check the deploy").</summary>
    private static bool TrySplitInterval(string rest, out string interval, out string remainder)
    {
        interval = "";
        remainder = "";
        var sp = rest.IndexOf(' ');
        if (sp <= 0) return false;
        interval = rest[..sp];
        remainder = rest[(sp + 1)..].Trim();
        return remainder.Length > 0;
    }

    /// <summary>Finds a standalone keyword (space-delimited, case-insensitive), or -1.</summary>
    private static int IndexOfKeyword(string text, string keyword)
    {
        var idx = 0;
        while ((idx = text.IndexOf(keyword, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || char.IsWhiteSpace(text[idx - 1]);
            var afterPos = idx + keyword.Length;
            var afterOk = afterPos >= text.Length || char.IsWhiteSpace(text[afterPos]);
            if (beforeOk && afterOk) return idx;
            idx = afterPos;
        }
        return -1;
    }

    private static void List(SchedulerService scheduler, CommandContext context)
    {
        var all = scheduler.Store.All
            .Where(p => p.State is ScheduledPromptState.Scheduled or ScheduledPromptState.Paused)
            .OrderBy(p => p.NextRunUtc ?? DateTime.MaxValue)
            .ToList();

        if (all.Count == 0)
        {
            context.Renderer.WriteInfo("No active reminders. Schedule one: /remind 20m <prompt>");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Active reminders:");
        foreach (var p in all)
        {
            var when = p.Kind == ScheduledPromptKind.Loop
                ? $"every {ScheduleParser.FormatDuration(p.IntervalSeconds ?? 0)}"
                : p.NextRunUtc is { } n ? $"{n:MM-dd HH:mm} UTC" : "?";
            var state = p.State == ScheduledPromptState.Paused ? " [paused]" : "";
            sb.AppendLine($"  {p.Id}  {when}{state}  runs={p.RunCount}  \"{Truncate(p.Prompt, 60)}\"");
        }
        context.Renderer.WriteInfo(sb.ToString().TrimEnd());
    }

    private static void Cancel(SchedulerService scheduler, string id, CommandContext context)
    {
        if (scheduler.Cancel(id))
            context.Renderer.WriteInfo($"Cancelled reminder {id}.");
        else
            context.Renderer.WriteError($"No reminder with id '{id}'. Use /remind list to see ids.");
    }

    private static void Toggle(bool ok, string verb, string id, CommandContext context)
    {
        if (ok) context.Renderer.WriteInfo($"Reminder {id} {verb}.");
        else context.Renderer.WriteError($"Could not {verb} '{id}' (not found, or already in that state).");
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}