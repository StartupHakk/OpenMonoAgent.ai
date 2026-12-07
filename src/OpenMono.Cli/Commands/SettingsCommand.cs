using OpenMono.Session;

namespace OpenMono.Commands;

/// <summary>
/// <c>/settings</c> (also <c>/config</c>): view and change settings of the running session. For now
/// the context thresholds: <c>/settings context</c>, <c>/settings context checkpoint 90</c>,
/// <c>/settings context compact none</c>, <c>/settings context reset</c>. Shares
/// <see cref="ContextThresholdsLive"/> with the ACP endpoint and the CLI, so the checks and the files
/// are the same, and a change applies at the agent's next step without interrupting a turn.
/// </summary>
public sealed class SettingsCommand : ICommand, ICommandArgumentSource
{
    private readonly string _name;
    public SettingsCommand(string name = "settings") => _name = name;

    public string Name => _name;
    public string Description => "View or change settings live: /settings context [checkpoint <pct> | compact <pct|none> | reset]";
    public CommandType Type => CommandType.Local;
    public bool SafeDuringActiveTurn => true;

    public IEnumerable<(string Value, string Detail)> GetArgumentOptions(string query, Config.AppConfig config)
    {
        var q = query.TrimStart();
        if (q.StartsWith("context", StringComparison.OrdinalIgnoreCase))
        {
            yield return ("context checkpoint ", "checkpoint at this share of the window (50-95)");
            yield return ("context compact ", "optional cap on compaction (50-99, or none)");
            yield return ("context reset", "back to the saved or default thresholds");
        }
        else
            yield return ("context", "checkpoint and compaction thresholds");
    }

    public Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var (text, ok) = Run(args, context.Config, context.Session.ContextSizeOr(context.Config.Llm.ContextSize), context.Session.Meta.ToolDefTokens);
        if (ok) context.Renderer.WriteInfo(text); else context.Renderer.WriteWarning(text);
        return Task.CompletedTask;
    }

    /// <summary>Runs the command text; shared with the chat (ACP) <c>/settings</c>.</summary>
    public static (string Text, bool Ok) Run(string[] args, Config.AppConfig config, int window, int toolDefTokens)
    {
        var live = ContextThresholdsLive.For(config);
        var rest = args.Where(a => a.Length > 0).ToArray();
        if (rest.Length == 0 || rest[0].Equals("help", StringComparison.OrdinalIgnoreCase)) 
            return (Usage, true);
        if (!rest[0].Equals("context", StringComparison.OrdinalIgnoreCase)) 
            return ($"Unknown setting '{rest[0]}'.\n{Usage}", false);

        if (rest.Length == 1)
            return (ContextThresholdsLive.Format(live.Report(window, toolDefTokens)), true);

        var lines = new List<string>();
        switch (rest[1].ToLowerInvariant())
        {
            case "reset" when rest.Length == 2:
                foreach (var name in new[] { "checkpoint", "compact" })
                {
                    var c = live.Unset(name);
                    if (!c.Ok) return (c.Error ?? "failed", false);
                    lines.AddRange(c.Messages);
                }
                break;
            case "set" when rest.Length == 4:
                return Change(live, rest[2], rest[3], window, toolDefTokens);
            case var n when rest.Length == 3 && ContextThresholdsConfig.KeyFor(n) is not null:
                return Change(live, n, rest[2], window, toolDefTokens);
            default:
                return (Usage, false);
        }
        lines.Add(ContextThresholdsLive.Format(live.Report(window, toolDefTokens)));
        return (string.Join('\n', lines), true);
    }

    private static (string Text, bool Ok) Change(ContextThresholdsLive live, string name, string value, int window, int toolDefTokens)
    {
        var c = live.Set(name, value);
        if (!c.Ok) return (c.Error ?? "failed", false);
        return (string.Join('\n', c.Messages) + "\n" + ContextThresholdsLive.Format(live.Report(window, toolDefTokens)), true);
    }

    private const string Usage = """
        usage:
          /settings context                       show the thresholds, where they come from and what they trigger
          /settings context checkpoint <pct>      checkpoint at this share of the window (50-95), e.g. 90
          /settings context compact <pct|none>    optional cap on when compaction fires (50-99)
          /settings context reset                 remove both saved values
        Changes are saved to preferences.json and apply at the agent's next step.
        """;
}
