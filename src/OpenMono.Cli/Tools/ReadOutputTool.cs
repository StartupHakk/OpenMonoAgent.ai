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
        "Only artifact ids from truncation previews are accepted — never a file path.";
    public override bool IsConcurrencySafe => true;
    public override bool IsReadOnly => true;
    public override PermissionLevel DefaultPermission => PermissionLevel.AutoAllow;
    public override TimeSpan? Timeout => TimeSpan.FromSeconds(120);

    protected override SchemaBuilder DefineSchema() => new SchemaBuilder()
        .AddString("id", "Artifact id from a truncation preview header (e.g. bash_20260101120000_deadbeef)")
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
            return Task.FromResult(ToolResult.InvalidInput(
                $"Artifact '{id}' was not found for this session (id malformed, expired, or never saved).",
                "Use the artifact id exactly as it appears in the truncation preview header of the original tool result."));

        var offset = input.TryGetProperty("offset", out var o) ? Math.Max(1, o.GetInt32()) : 1;
        var limit = input.TryGetProperty("limit", out var l)
            ? Math.Clamp(l.GetInt32(), 1, MaxLimit)
            : DefaultLimit;
        var pattern = input.TryGetProperty("pattern", out var p) ? p.GetString() : null;

        try
        {
            return Task.FromResult(string.IsNullOrEmpty(pattern)
                ? PageLines(id, path, offset, limit, ct)
                : SearchLines(id, path, pattern!, offset, ct));
        }
        catch (IOException ex)
        {
            return Task.FromResult(ToolResult.Error($"Failed to read artifact '{id}': {ex.Message}"));
        }
    }

    private static ToolResult PageLines(string id, string path, int offset, int limit, CancellationToken ct)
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

        var header = $"[artifact {id}: {total} lines; showing {from}-{lastShown}]";

        string? footer;
        if (capped)
            footer = $"[output capped at {MaxOutputChars} chars — continue with offset={lastShown + 1}]";
        else if (linesShown == 0)
            footer = offset > 1 ? $"[no lines in that range — offset is past the end of the artifact ({total} lines)]" : null;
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
            footer = totalMatches == 0 ? "[no lines matched]" : "[no matches in that range — offset is past the end]";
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
