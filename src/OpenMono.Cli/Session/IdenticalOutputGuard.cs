using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Tools;

namespace OpenMono.Session;

public enum IdenticalOutputAction
{
    None,
    Warn,
    Block,
}

/// <summary>
/// Separate from <see cref="DoomLoopDetector"/> (which keys on tool+args signatures only).
/// Tracks a single consecutive streak of the same tool+args producing byte-identical output,
/// AND — for near-identical streaks — the same tool with near-identical args (whitespace
/// collapsed, inline variation like quoted strings, command substitutions and numbers
/// normalized away) regardless of output: repeated improvisation counts as a loop even when
/// stdout differs or is empty (a repeated near-identical probe variant).
/// After <c>warnAfter</c> (default 3) identical/near-identical results, returns
/// <see cref="IdenticalOutputAction.Warn"/> (the Nth call still ran). After
/// <c>warnAfter + blockAfter - 1</c> recorded results, <see cref="CheckBefore"/> blocks that
/// exact/near key for the rest of the turn (until <see cref="Reset"/>).
/// A <c>warnAfter</c> of 0 disables the guard; a <c>blockAfter</c> of 0 warns but never blocks.
/// </summary>
public sealed class IdenticalOutputGuard
{
    public const string ReflectMessage = "output unchanged; move on or explain what you expect to differ";

    private readonly int _warnAfter;
    private readonly int _blockAfter;
    private readonly HashSet<string> _blocked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blockedNear = new(StringComparer.Ordinal);

    private string? _key;
    private string? _output;
    private string? _nearKey;
    private int _count;

    public IdenticalOutputGuard(int warnAfter, int blockAfter)
    {
        _warnAfter = warnAfter;
        _blockAfter = blockAfter;
    }

    public int ConsecutiveIdentical => _count;

    public IdenticalOutputAction CheckBefore(string key) => CheckBefore(key, nearKey: null);

    public IdenticalOutputAction CheckBefore(string key, string? nearKey)
    {
        if (_warnAfter <= 0)
            return IdenticalOutputAction.None;
        if (_blocked.Contains(key) || (nearKey is not null && _blockedNear.Contains(nearKey)))
            return IdenticalOutputAction.Block;
        if (_blockAfter <= 0)
            return IdenticalOutputAction.None;
        if (_key == key && _count >= _warnAfter + _blockAfter - 1)
        {
            _blocked.Add(key);
            return IdenticalOutputAction.Block;
        }
        if (nearKey is not null && _nearKey == nearKey && _count >= _warnAfter + _blockAfter - 1)
        {
            _blockedNear.Add(nearKey);
            return IdenticalOutputAction.Block;
        }
        return IdenticalOutputAction.None;
    }

    public IdenticalOutputAction RecordAfter(string key, string output) => RecordAfter(key, output, nearKey: null);

    public IdenticalOutputAction RecordAfter(string key, string output, string? nearKey)
    {
        if (_warnAfter <= 0)
            return IdenticalOutputAction.None;

        var identical = _key == key && _output == output;
        var near = nearKey is not null && _nearKey == nearKey;
        if (identical || near)
        {
            // A near-identical repeat counts even though the output changed (improvised
            // command with varying stdout); the exact chain still extends when output is
            // byte-identical under the same exact key.
            _count++;
        }
        else
        {
            _count = 1;
        }

        _key = key;
        _output = output;
        _nearKey = nearKey;

        if (_count >= _warnAfter)
            return IdenticalOutputAction.Warn;
        return IdenticalOutputAction.None;
    }

    public void Reset()
    {
        _key = null;
        _output = null;
        _nearKey = null;
        _count = 0;
        _blocked.Clear();
        _blockedNear.Clear();
    }

    public const string CachedPrefix = "[cached] ";

    /// <summary>
    /// LocalToolExecutor prefixes cache hits with <c>[cached] </c>. Treat that as the same
    /// output as the original result so a read-only cache cannot reset the streak.
    /// </summary>
    public static string OutputForCompare(string? content)
    {
        var value = content ?? "";
        return value.StartsWith(CachedPrefix, StringComparison.Ordinal)
            ? value[CachedPrefix.Length..]
            : value;
    }

    public static string KeyFor(string name, string arguments) => $"{name}:{Normalize(arguments)}";

    public static string KeyFor(ToolCall call) => KeyFor(call.Name, call.Arguments ?? "");

    public static string Normalize(string args)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(args) ? "{}" : args);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                WriteNormalized(writer, doc.RootElement);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch
        {
            return args;
        }
    }

    private static void WriteNormalized(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                { writer.WritePropertyName(prop.Name); WriteNormalized(writer, prop.Value); }
                writer.WriteEndObject(); break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteNormalized(writer, item);
                writer.WriteEndArray(); break;
            default:
                element.WriteTo(writer); break;
        }
    }

    /// <summary>
    /// NEAR-IDENTICAL key: same tool name plus the args JSON with each string VALUE masked —
    /// whitespace collapsed and trivial inline variation (quoted payloads, <c>$(...)</c> /
    /// backtick substitutions, numbers) replaced by placeholders. Returns null when nothing
    /// could be normalized away — a call without inline variation is already covered exactly
    /// by <see cref="KeyFor"/>, so near-matching must not introduce false collisions between
    /// genuinely different commands.
    /// </summary>
    public static string? NearKeyFor(ToolCall call) => NearKeyFor(call.Name, call.Arguments ?? "");

    public static string? NearKeyFor(string name, string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(arguments) ? "{}" : arguments);
            using var stream = new MemoryStream();
            bool changed;
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                changed = WriteNearNormalized(writer, doc.RootElement);
            var text = Encoding.UTF8.GetString(stream.ToArray());
            return changed ? $"{name}:{text}" : null;
        }
        catch
        {
            var masked = MaskInline(arguments);
            return masked == arguments ? null : $"{name}:{masked}";
        }
    }

    private static bool WriteNearNormalized(Utf8JsonWriter writer, JsonElement element)
    {
        var changed = false;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    changed |= WriteNearNormalized(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    changed |= WriteNearNormalized(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var masked = MaskInline(element.GetString() ?? "");
                changed |= masked != element.GetString();
                writer.WriteStringValue(masked);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
        return changed;
    }

    /// <summary>
    /// Collapses whitespace inside a value and masks quoted payloads, <c>$(...)</c>/backtick
    /// substitutions and number runs (including repeated <c># # #</c> atom runs, so
    /// <c>printf '%s\n' 1 2 3</c> and <c>... 1 2 3 4 5</c> converge).
    /// </summary>
    internal static string MaskInline(string value)
    {
        var collapsed = Regex.Replace(value, @"\s+", " ").Trim();
        var sb = new StringBuilder(collapsed.Length);
        var i = 0;
        while (i < collapsed.Length)
        {
            var c = collapsed[i];
            if (c is '\'' or '"')
            {
                var quote = c;
                sb.Append(quote).Append('§').Append(quote);
                i++;
                while (i < collapsed.Length && collapsed[i] != quote)
                    i++;
                i++;
                continue;
            }
            if (c == '$' && i + 1 < collapsed.Length && collapsed[i + 1] == '(')
            {
                sb.Append("$(§)");
                i += 2;
                var depth = 1;
                while (i < collapsed.Length && depth > 0)
                {
                    if (collapsed[i] == '(') depth++;
                    else if (collapsed[i] == ')') depth--;
                    i++;
                }
                continue;
            }
            if (c == '`')
            {
                sb.Append("`§`");
                i++;
                while (i < collapsed.Length && collapsed[i] != '`')
                    i++;
                i++;
                continue;
            }
            if (char.IsDigit(c))
            {
                sb.Append('#');
                // Consume this digit run plus any further " #"-separated digit runs so
                // enumerations of different length collapse to a single placeholder.
                while (true)
                {
                    while (i < collapsed.Length && char.IsDigit(collapsed[i]))
                        i++;
                    var probe = i;
                    while (probe < collapsed.Length && collapsed[probe] == ' ')
                        probe++;
                    if (probe < collapsed.Length && char.IsDigit(collapsed[probe]))
                    {
                        i = probe;
                        continue;
                    }
                    break;
                }
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Extracts the primary command-ish text from tool args (the "command" property when
    /// present, else the raw args), for playbook-script suggestion.
    /// </summary>
    public static string? CommandText(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("command", out var cmd) &&
                cmd.ValueKind == JsonValueKind.String)
                return cmd.GetString();
        }
        catch { /* fall through to raw */ }
        return arguments;
    }

    /// <summary>
    /// Reflect/move-on hint for a warned call. When the (improvised) command references a
    /// playbook scripts directory, names the likely playbook script to run instead; otherwise
    /// tells the model to use the playbook script for this step.
    /// </summary>
    public static string HintFor(string? arguments, string? baseDir = null)
    {
        var script = SuggestPlaybookScript(CommandText(arguments), baseDir);
        return script is null
            ? ReflectMessage + "; use the playbook script for this step"
            : ReflectMessage + $"; run the playbook script {script} instead of improvising";
    }

    /// <summary>
    /// If the command mentions a playbook scripts directory (e.g. .openmono/playbooks/*/scripts),
    /// returns the highest-numbered script file found there (the likely next/stand-in step,
    /// e.g. 02-status.sh), else null.
    /// </summary>
    public static string? SuggestPlaybookScript(string? commandText, string? baseDir = null)
    {
        if (string.IsNullOrEmpty(commandText))
            return null;
        var match = Regex.Match(commandText, @"([\w.\-/\\]*playbooks[/\\][^/\\\s]+[/\\]scripts)");
        if (!match.Success)
            return null;
        try
        {
            var dir = ResolveScriptsDir(match.Groups[1].Value, baseDir);
            if (dir is null)
                return null;
            var scripts = Directory.GetFiles(dir)
                .Where(f => f.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .Where(n => n is not null)
                .ToList();
            if (scripts.Count == 0)
                return null;
            // Highest-numbered script = the step the model is most likely improvising around.
            return scripts
                .OrderByDescending(n =>
                {
                    var digits = new string(n!.TakeWhile(char.IsDigit).ToArray());
                    return int.TryParse(digits, out var v) ? v : -1;
                })
                .ThenBy(n => n, StringComparer.Ordinal)
                .First();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Resolves a (possibly relative) scripts dir against the process CWD, then baseDir.</summary>
    private static string? ResolveScriptsDir(string dir, string? baseDir)
    {
        if (Directory.Exists(dir))
            return dir;
        if (baseDir is null)
            return null;
        var candidate = Path.Combine(baseDir, dir);
        return Directory.Exists(candidate) ? candidate : null;
    }
}
