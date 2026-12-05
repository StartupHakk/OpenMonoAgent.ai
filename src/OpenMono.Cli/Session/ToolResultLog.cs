using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenMono.Config;
using OpenMono.Tools;
using OpenMono.Utils;

namespace OpenMono.Session;

/// <summary>
/// Durable, redacted per-call records for operators. Each tool call produces an
/// <c>[OMA_TOOLCALL]</c> line and an <c>[OMA_TOOLRESULT]</c> line that pair by call id; with
/// <c>full_output</c> on, the whole (redacted) output is written to
/// <c>&lt;artifact dir&gt;/tool-log/&lt;call id&gt;.txt</c>, inside the session's large-output
/// spill store. Nothing here is ever fed back to the model: the returned
/// <see cref="ToolResult"/> is untouched, and the tool-log directory is not listed as an artifact.
/// Hash and size are computed on the unredacted output; only redacted text reaches disk or log.
/// Never throws.
/// </summary>
public sealed partial class ToolResultLog
{
    public const string DirectoryName = "tool-log";
    public const string CallPrefix = "[OMA_TOOLCALL]";
    public const string ResultPrefix = "[OMA_TOOLRESULT]";

    private readonly ToolResultLogSettings _settings;
    private readonly string _artifactDirectory;
    private readonly Action<string> _sink;
    private long _sessionBytes;
    private readonly object _lock = new();

    public ToolResultLog(ToolResultLogSettings settings, string artifactDirectory, Action<string>? sink = null)
    {
        _settings = settings;
        _artifactDirectory = artifactDirectory;
        _sink = sink ?? (line => Log.Info(line));
    }

    public bool Enabled => _settings.EnabledValue;

    /// <summary>Directory holding the full-output files (under the artifact directory).</summary>
    public string LogDirectory => Path.Combine(_artifactDirectory, DirectoryName);

    /// <summary>Bytes written to tool-log files so far in this session.</summary>
    public long SessionBytes => Interlocked.Read(ref _sessionBytes);

    public void LogCall(ToolCall call)
    {
        if (!Enabled) return;
        try
        {
            _sink($"{CallPrefix} id={SafeId(call.Id)} tool={call.Name} args_bytes={Encoding.UTF8.GetByteCount(call.Arguments ?? "")}");
        }
        catch (Exception ex)
        {
            Log.Debug($"tool-log call line failed ({ex.GetType().Name})");
        }
    }

    public void LogResult(ToolCall call, ToolResult result, TimeSpan duration)
    {
        if (!Enabled) return;
        try
        {
            var full = FullOutputOf(result);
            var bytes = Encoding.UTF8.GetByteCount(full);
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant();
            var redacted = SecretScanner.Redact(full);
            var artifact = _settings.FullOutputValue ? WriteFullOutput(call, redacted) : "-";
            var exit = ExitCodeOf(result) is { } code ? code.ToString() : "-";
            var preview = EscapePreview(CutUtf8(redacted, _settings.PreviewBytesValue));

            _sink($"{ResultPrefix} id={SafeId(call.Id)} tool={call.Name} class={result.Class} exit={exit} " +
                  $"duration_ms={(long)duration.TotalMilliseconds} bytes={bytes} sha256={sha} artifact={artifact} preview=\"{preview}\"");
        }
        catch (Exception ex)
        {
            Log.Debug($"tool-log result line failed ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// The full output: when the spill store replaced a large output with a preview, the
    /// spilled artifact file holds the complete text; otherwise the result content is complete.
    /// </summary>
    internal static string FullOutputOf(ToolResult result)
    {
        foreach (var artifact in result.Artifacts)
        {
            try
            {
                if (!string.IsNullOrEmpty(artifact.Path) && File.Exists(artifact.Path))
                    return File.ReadAllText(artifact.Path, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log.Debug($"tool-log could not read spilled output ({ex.GetType().Name})");
            }
        }
        return result.ModelPreview ?? "";
    }

    [GeneratedRegex(@"^Exit code: (-?\d+)")]
    private static partial Regex ExitCodeLine();

    internal static int? ExitCodeOf(ToolResult result)
    {
        if (result.MachinePayload is { } payload)
        {
            var prop = payload.GetType().GetProperty("ExitCode");
            if (prop?.GetValue(payload) is int fromPayload) return fromPayload;
        }
        var m = ExitCodeLine().Match(result.ModelPreview ?? "");
        return m.Success && int.TryParse(m.Groups[1].Value, out var code) ? code : null;
    }

    private string WriteFullOutput(ToolCall call, string redacted)
    {
        var content = CapPerCall(redacted, _settings.MaxBytesPerCallValue);
        var size = Encoding.UTF8.GetByteCount(content);
        lock (_lock)
        {
            if (_sessionBytes + size > _settings.MaxBytesPerSessionValue)
                return "capped";
            try
            {
                Directory.CreateDirectory(LogDirectory);
                var path = Path.Combine(LogDirectory, SafeId(call.Id) + ".txt");
                // Some servers reuse call ids across turns; never overwrite an earlier record.
                for (var n = 2; File.Exists(path); n++)
                    path = Path.Combine(LogDirectory, $"{SafeId(call.Id)}-{n}.txt");
                File.WriteAllText(path, content, new UTF8Encoding(false));
                _sessionBytes += size;
                return path;
            }
            catch (Exception ex)
            {
                Log.Debug($"tool-log write failed ({ex.GetType().Name})");
                return "-";
            }
        }
    }

    /// <summary>Keeps head and tail (each half the cap) with a marker when over the per-call cap.</summary>
    internal static string CapPerCall(string text, long maxBytes)
    {
        var total = Encoding.UTF8.GetByteCount(text);
        if (total <= maxBytes) return text;
        var half = (int)Math.Min(int.MaxValue, Math.Max(0, maxBytes / 2));
        var head = CutUtf8(text, half);
        var tail = TailUtf8(text, half);
        var omitted = total - Encoding.UTF8.GetByteCount(head) - Encoding.UTF8.GetByteCount(tail);
        return $"{head}\n[… {omitted} bytes omitted by tool-log per-call cap …]\n{tail}";
    }

    /// <summary>Longest prefix of at most <paramref name="maxBytes"/> UTF-8 bytes, cut on a character boundary.</summary>
    internal static string CutUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var used = 0;
        var i = 0;
        while (i < text.Length)
        {
            var len = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var b = Encoding.UTF8.GetByteCount(text.AsSpan(i, len));
            if (used + b > maxBytes) break;
            used += b;
            i += len;
        }
        return text[..i];
    }

    private static string TailUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        var used = 0;
        var i = text.Length;
        while (i > 0)
        {
            var len = char.IsLowSurrogate(text[i - 1]) && i - 2 >= 0 && char.IsHighSurrogate(text[i - 2]) ? 2 : 1;
            var b = Encoding.UTF8.GetByteCount(text.AsSpan(i - len, len));
            if (used + b > maxBytes) break;
            used += b;
            i -= len;
        }
        return text[i..];
    }

    internal static string EscapePreview(string text)
        => text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    /// <summary>Call ids become file names: keep them to a safe character set.</summary>
    internal static string SafeId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "noid";
        var sb = new StringBuilder(id.Length);
        foreach (var c in id)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.ToString();
    }
}
