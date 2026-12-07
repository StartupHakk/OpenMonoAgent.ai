namespace OpenMono.Utils;

public static class ThinkingLevels
{
    public static int Resolve(string arg, string[] levels)
    {
        var lower = arg.Trim().ToLowerInvariant();
        if (lower.Length == 0)
            return -1;

        for (var i = 0; i < levels.Length; i++)
        {
            if (levels[i].Equals(lower, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        switch (lower)
        {
            case "0" or "none" or "false" or "disable" or "disabled":
                return Array.IndexOf(levels, "off");
            case "1" or "true" or "enable" or "enabled":
                var on = Array.IndexOf(levels, "on");
                return on;
        }

        var matches = levels
            .Where(l => l.StartsWith(lower, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length == 1 ? Array.IndexOf(levels, matches[0]) : -1;
    }

    public static string Describe(string level) => level.ToLowerInvariant() switch
    {
        "off" => "OFF — fast direct responses",
        "on" => "ON — step-by-step reasoning",
        "minimal" => "MINIMAL — barely any reasoning",
        "low" => "LOW — brief reasoning, optimized for speed",
        "medium" => "MEDIUM — balanced accuracy and speed",
        "high" => "HIGH — deeper reasoning",
        "xhigh" => "XHIGH — thorough analysis for complex tasks",
        "max" => "MAX — maximum reasoning effort",
        _ => level.ToUpperInvariant(),
    };
}