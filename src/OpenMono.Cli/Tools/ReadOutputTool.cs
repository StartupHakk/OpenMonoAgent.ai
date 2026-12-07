using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Permissions;
using OpenMono.Session;

namespace OpenMono.Tools;

public sealed class ReadOutputTool : ToolBase
{
    private const int MaxPatternMatches = 200;
    private const int MaxOutputChars = 16_000;
    private const int DefaultLimit = 200;
    private const int MaxLimit = 1_000;
    private const int FooterReserve = 256;

    public override string Name => "ReadOutput";
    public override string Description =>
        "Read (page through) the full saved output of an earlier tool call whose result was " +
        "truncated. Large tool outputs are persisted as artifacts and replaced with a preview that " +
        "names the artifact id — pass that id here to see the rest. Without a pattern, returns " +
        "lines offset..offset+limit-1 with line numbers. With a pattern, returns matching lines " +
        "(regex, 2s match timeout) starting at the offset-th match, up to 200, with line numbers. " +
        "Only artifact ids printed in a truncation preview header (\"[output truncated … saved as " +
        "artifact <id>]\") are accepted — never a file path, a process id, or a background-job log. " +
        "A tool result that arrived complete has no artifact, so do not call this for it; for a " +
        "background Bash job read its log with `tail -n 50 <log path>` instead, and use FileRead for files.";
    public override bool IsConcurrencySafe => true;
    public override bool IsReadOnly => true;
    public override PermissionLevel DefaultPermission => PermissionLevel.AutoAllow;
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(120);

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddString("id", "Artifact id copied exactly from a truncation preview header (\"saved as artifact <id>\"). Never invent one.")
        .AddInteger("offset", "1-based line (or match, with pattern) to start from. Default 1.", minimum: 1)
        .AddInteger("limit", "Maximum number of lines to return (default 200, max 1000). Ignored with pattern.", minimum: 1, maximum: 1000)
        .AddString("pattern", "Optional regex — return only matching lines (up to 200), with a 2s match timeout")
        .Require("id");

    public override IReadOnlyList<Capability> RequiredCapabilities(JsonElement input) => [];

    protected override Task<ToolResult> ExecuteCoreAsync(JsonElement input, ToolContext context, CancellationToken ct)
    {
        var id = input.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        if (string.IsNullOrEmpty(id))
            return Task.FromResult(ToolResult.InvalidInput(
                "Missing id", "Pass the artifact id from the truncation preview header."));

        var path = ArtifactStore.ResolveArtifactPath(context.Config.DataDirectory, context.Session.Id, id);
        if (path is null)
        {
            var saved = ArtifactStore.ListArtifacts(context.Config.DataDirectory, context.Session.Id);
            return Task.FromResult(ToolResult.Failure(
                NotFoundMessage(id!, saved),
                ToolEndCodes.ArtifactNotFound,
                saved.Count == 0
                    ? "Nothing was truncated in this session, so every earlier result is already complete in your context. Stop calling ReadOutput."
                    : "Use one of the listed artifact ids exactly, or stop calling ReadOutput."));
        }

        var pattern = input.TryGetProperty("pattern", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var byPattern = !string.IsNullOrEmpty(pattern);

        var offset = ReadPositiveInt(input, "offset", 1, byPattern ? "the 1-based match to start from" : "the 1-based line to start from", out var offsetError);
        if (offsetError is not null) return Task.FromResult(offsetError);
        var requestedLimit = ReadPositiveInt(input, "limit", DefaultLimit, "the number of lines to return", out var limitError);
        if (limitError is not null) return Task.FromResult(limitError);
        var limit = Math.Min(requestedLimit, MaxLimit);
        var limitNote = requestedLimit > MaxLimit && !byPattern ? $" [limit capped at {MaxLimit}]" : "";

        try
        {
            return Task.FromResult(string.IsNullOrEmpty(pattern)
                ? PageLines(id, path, offset, limit, limitNote, ct)
                : SearchLines(id, path, pattern!, offset, ct));
        }
        catch (IOException ex)
        {
            return Task.FromResult(ToolResult.Error($"Failed to read artifact '{id}': {ex.Message}"));
        }
    }

    private const int MaxListedIds = 10;

    /// <summary>
    /// Reads an optional integer argument that must be at least 1. Accepts a JSON number or a
    /// numeric string; anything else (0, negative, 2.5, "abc") is an error that says what the
    /// argument means and which value to use, instead of a silent clamp or an exception.
    /// </summary>
    private static int ReadPositiveInt(JsonElement input, string name, int defaultValue, string meaning, out ToolResult? error)
    {
        error = null;
        if (!input.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return defaultValue;

        var ok = el.ValueKind switch
        {
            JsonValueKind.Number => el.TryGetInt32(out var n) ? (true, n) : (false, 0),
            JsonValueKind.String => int.TryParse(el.GetString(), out var s) ? (true, s) : (false, 0),
            _ => (false, 0),
        };
        if (ok.Item1 && ok.Item2 >= 1) return ok.Item2;

        error = ToolResult.InvalidInput(
            $"Invalid {name} {el.GetRawText()}: {name} must be a whole number of at least 1 ({meaning}).",
            $"Pass {name} as an integer >= 1, or omit it to use the default ({defaultValue}).");
        return defaultValue;
    }

    /// <summary>
    /// The model-facing "no such artifact" text: says what ReadOutput is for, lists the ids this
    /// session really has (or says there are none, so the output was already returned inline),
    /// and points at the right tool for background logs and files.
    /// </summary>
    internal static string NotFoundMessage(string id, IReadOnlyList<ArtifactStore.ArtifactListing> saved)
    {
        var sb = new StringBuilder();
        sb.Append($"No artifact '{id}' exists in this session.");
        if (saved.Count == 0)
        {
            sb.Append(" This session has no saved artifacts at all: no tool output has been truncated, " +
                      "so every result you received was returned in full inline — read it from the earlier " +
                      "tool result instead of calling ReadOutput.");
        }
        else
        {
            sb.Append(" Valid artifact ids for this session: ");
            sb.Append(string.Join(", ", saved.Take(MaxListedIds).Select(a => $"{a.Id} ({a.Bytes} bytes)")));
            if (saved.Count > MaxListedIds) sb.Append($" (+{saved.Count - MaxListedIds} older)");
            sb.Append('.');
        }
        sb.Append(" ReadOutput only accepts an id copied from a \"[output truncated … saved as artifact <id>]\" header; " +
                  "ids are never derived from timestamps or Bash calls. For a background Bash job use " +
                  "`tail -n 50 <log path>`; for a file use FileRead.");
        return sb.ToString();
    }

    private static ToolResult PageLines(string id, string path, int offset, int limit, string limitNote, CancellationToken ct)
    {
        var total = 0;
        var linesShown = 0;
        var from = 0;
        var lastShown = 0;
        var body = new StringBuilder();
        var budget = MaxOutputChars - FooterReserve;
        var capped = false;

        foreach (var line in File.ReadLines(path))
        {
            ct.ThrowIfCancellationRequested();
            total++;

            if (total < offset || linesShown >= limit || capped) continue;

            var entry = $"{total}\t{line}\n";
            if (entry.Length > budget)
            {
                // Oversized line: if nothing is shown yet, display it cut to the
                // budget (surrogate-safe) and advance the continue offset past it.
                if (body.Length == 0)
                {
                    body.Append(CutEntry(total, line, budget));
                    from = total;
                    lastShown = total;
                    linesShown++;
                }
                capped = true;
                continue;
            }

            if (body.Length + entry.Length > budget)
            {
                capped = true;
                continue;
            }

            if (from == 0) from = total;
            body.Append(entry);
            lastShown = total;
            linesShown++;
        }

        var header = linesShown == 0
            ? $"[artifact {id}: {total} lines; showing none]{limitNote}"
            : $"[artifact {id}: {total} lines; showing {from}-{lastShown}]{limitNote}";

        string? footer;
        if (capped)
            footer = $"[output capped at {MaxOutputChars} chars — continue with offset={lastShown + 1}]";
        else if (linesShown == 0)
            footer = offset > 1
                ? $"[no lines in that range — offset {offset} is past the end of the artifact, which has {total} lines (valid offsets 1-{total}); use offset=1 to start over or pattern to search]"
                : null;
        else if (total > lastShown)
            footer = $"[next: offset={lastShown + 1}]";
        else
            footer = null;

        return ToolResult.Success(footer is null ? $"{header}\n{body}" : $"{header}\n{body}{footer}\n");
    }

    private static ToolResult SearchLines(string id, string path, string pattern, int offset, CancellationToken ct)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return ToolResult.InvalidInput(
                $"Invalid regex pattern: {ex.Message}", "Fix the pattern and retry.");
        }

        var lineNo = 0;
        var totalMatches = 0;
        var shownMatches = 0;
        var from = 0;
        var lastMatch = 0;
        var body = new StringBuilder();
        var budget = MaxOutputChars - FooterReserve;
        var capped = false;

        foreach (var line in File.ReadLines(path))
        {
            ct.ThrowIfCancellationRequested();
            lineNo++;

            bool isMatch;
            try
            {
                isMatch = regex.IsMatch(line);
            }
            catch (RegexMatchTimeoutException)
            {
                return ToolResult.Error(
                    $"Regex match timed out (2s limit) on line {lineNo} of artifact '{id}'. " +
                    "The pattern is probably catastrophic backtracking — simplify it and retry.");
            }

            if (!isMatch) continue;
            totalMatches++;

            if (totalMatches < offset || shownMatches >= MaxPatternMatches || capped) continue;

            var entry = $"{lineNo}\t{line}\n";
            if (entry.Length > budget)
            {
                if (body.Length == 0)
                {
                    body.Append(CutEntry(lineNo, line, budget));
                    from = totalMatches;
                    lastMatch = totalMatches;
                    shownMatches++;
                }
                capped = true;
                continue;
            }

            if (body.Length + entry.Length > budget)
            {
                capped = true;
                continue;
            }

            if (from == 0) from = totalMatches;
            body.Append(entry);
            lastMatch = totalMatches;
            shownMatches++;
        }

        var header = $"[artifact {id}: {totalMatches} matching lines; showing {from}-{lastMatch}]";

        string? footer;
        if (shownMatches == 0)
            footer = totalMatches == 0
                ? "[no lines matched]"
                : $"[no matches in that range — offset {offset} is past the end: the pattern has {totalMatches} matching lines (valid offsets 1-{totalMatches})]";
        else if (capped)
            footer = $"[output capped at {MaxOutputChars} chars — continue with offset={lastMatch + 1}]";
        else if (totalMatches > lastMatch)
            footer = $"[next: offset={lastMatch + 1}]";
        else
            footer = null;

        return ToolResult.Success(footer is null ? $"{header}\n{body}" : $"{header}\n{body}{footer}\n");
    }

    /// <summary>
    /// Formats an oversized line as "N\t&lt;cut content&gt;…[line cut, X chars]\n" that fits
    /// the budget, cutting on a surrogate boundary.
    /// </summary>
    private static string CutEntry(int lineNo, string line, int budget)
    {
        const int markerReserve = 64;
        var prefix = $"{lineNo}\t";
        var take = Math.Max(0, budget - prefix.Length - 1 - markerReserve);
        if (take > 0 && take < line.Length && char.IsLowSurrogate(line[take]))
            take--;
        var omitted = line.Length - take;
        return $"{prefix}{line[..take]}…[line cut, {omitted} chars]\n";
    }
}
