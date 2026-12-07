using System.Text;

namespace OpenMono.Commands;

/// <summary>
/// <c>--key-stdin</c> / <c>--key-file PATH</c> (and the <c>--web-gateway-key-*</c> forms) for
/// <c>openmono config set llm.api_key|web.gateway_key</c> and <c>config backends add|set|set-key</c>:
/// a key can be supplied without putting it on the command line, where every local user can
/// read it in the process list. The flags are resolved to the key text up front, so the commands
/// themselves only ever see the value. A flag that is not understood is an error — it must never
/// be stored as if it were the key.
/// </summary>
internal static class ConfigKeyInput
{
    /// <summary>Test seam: replaces standard input.</summary>
    internal static TextReader? StdinOverride { get; set; }

    private static readonly string[] SecretSettingKeys = ["llm.api_key", "web.gateway_key"];

    /// <summary>Returns the arguments with key-source flags replaced by their key text, or an error message.</summary>
    internal static (string[]? Args, string? Error) Expand(string command, string[] rest)
    {
        try
        {
            return command switch
            {
                "set" => ExpandSet(rest),
                "backends" => ExpandBackends(rest),
                _ => (rest, null),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"error: {ex.Message}");
        }
    }

    private static (string[]? Args, string? Error) ExpandSet(string[] rest)
    {
        if (rest.Length < 2 || !SecretSettingKeys.Contains(rest[0], StringComparer.OrdinalIgnoreCase))
            return (rest, null);

        var flag = rest[1].ToLowerInvariant();
        if (flag == "--key-stdin" && rest.Length == 2)
            return Single(rest[0], ReadStdin(), "standard input");
        if (flag == "--key-file" && rest.Length == 3)
            return Single(rest[0], ReadFile(rest[2]), rest[2]);
        if (flag.StartsWith("--key", StringComparison.Ordinal))
            return (null, $"usage: openmono config set {rest[0]} <value> | --key-stdin | --key-file PATH");
        return (rest, null);
    }

    private static (string[]? Args, string? Error) Single(string key, string value, string source)
        => value.Length == 0 ? (null, $"error: no key found in {source}") : ([key, value], null);

    private static (string[]? Args, string? Error) ExpandBackends(string[] rest)
    {
        if (rest.Length == 0) return (rest, null);
        var sub = rest[0].ToLowerInvariant();

        if (sub == "set-key")
        {
            if (rest.Length == 3 && rest[2].Equals("--key-stdin", StringComparison.OrdinalIgnoreCase))
            {
                var v = ReadStdin();
                return v.Length == 0 ? (null, "error: no key found in standard input") : ([rest[0], rest[1], v], null);
            }
            if (rest.Length == 4 && rest[2].Equals("--key-file", StringComparison.OrdinalIgnoreCase))
            {
                var v = ReadFile(rest[3]);
                return v.Length == 0 ? (null, $"error: no key found in {rest[3]}") : ([rest[0], rest[1], v], null);
            }
            if (rest.Length >= 3 && rest[2].StartsWith("--key", StringComparison.Ordinal))
                return (null, "usage: openmono config backends set-key <name> <key> | --key-stdin | --key-file PATH");
            return (rest, null);
        }

        if (sub is not ("add" or "set")) return (rest, null);

        var output = new List<string> { rest[0] };
        var stdinUsed = false;
        for (var i = 1; i < rest.Length; i++)
        {
            var a = rest[i];
            var lower = a.ToLowerInvariant();
            string target;
            switch (lower)
            {
                case "--key-stdin": target = "--key"; break;
                case "--web-gateway-key-stdin": target = "--web-gateway-key"; break;
                case "--key-file": target = "--key"; break;
                case "--web-gateway-key-file": target = "--web-gateway-key"; break;
                default: output.Add(a); continue;
            }

            string value;
            if (lower.EndsWith("-stdin", StringComparison.Ordinal))
            {
                if (stdinUsed) return (null, "error: only one key can be read from standard input per command");
                stdinUsed = true;
                value = ReadStdin();
                if (value.Length == 0) return (null, "error: no key found in standard input");
            }
            else
            {
                if (i + 1 >= rest.Length) return (null, $"error: {a} needs a path");
                var path = rest[++i];
                value = ReadFile(path);
                if (value.Length == 0) return (null, $"error: no key found in {path}");
            }
            output.Add(target);
            output.Add(value);
        }
        return (output.ToArray(), null);
    }

    private static string ReadFile(string path)
    {
        using var reader = new StreamReader(path);
        return (reader.ReadLine() ?? "").Trim();
    }

    private static string ReadStdin()
    {
        if (StdinOverride is { } o) return (o.ReadLine() ?? "").Trim();
        if (Console.IsInputRedirected) return (Console.In.ReadLine() ?? "").Trim();

        // Interactive: prompt on stderr and do not echo what is typed.
        Console.Error.Write("Key (input is hidden): ");
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.Error.WriteLine();
        return sb.ToString().Trim();
    }
}
