using OpenMono.Config;

namespace OpenMono.Llm;

/// <summary>
/// Inside an agent container backends.json and backend-secrets.json are read-only
/// (OPENMONO_SETTINGS_READONLY=1 and the other container markers, see
/// <see cref="ConfigStore.InAgentContainer"/>). Writers refuse with the host command
/// that makes the same change; listing keeps working and never shows key values.
/// </summary>
public static class BackendWriteGuard
{
    /// <summary>Overridable for tests.</summary>
    public static Func<bool> IsReadOnly { get; set; } = ConfigStore.InAgentContainer;

    public static bool ReadOnly => IsReadOnly();

    public static string Message(string hostCommand)
        => $"backends are read-only inside the agent container; run this on the host instead: {hostCommand}";
}

/// <summary>Builds the exact host-side <c>openmono config backend ...</c> commands. Never includes a key.</summary>
public static class BackendHostCommands
{
    public static string Add(string? name, string? endpoint, string? model = null, bool withKey = false)
        => $"openmono config backend add {Arg(name, "<name>")} --endpoint {Arg(endpoint, "<url>")}"
           + (string.IsNullOrWhiteSpace(model) ? "" : $" --model {Q(model!)}")
           + (withKey ? " --key-stdin" : "");

    public static string Remove(string? name) => $"openmono config backend remove {Arg(name, "<name>")}";

    public static string Default(string? name, string? model = null)
        => string.IsNullOrWhiteSpace(model)
            ? $"openmono config backend default {Arg(name, "<name>")}"
            : $"openmono config backend set {Arg(name, "<name>")} --model {Q(model!)} && openmono config backend default {Arg(name, "<name>")}";

    public static string SetKey(string? name) => $"openmono config backend set-key {Arg(name, "<name>")} --key-stdin";

    public static string Set(string? name, string flags) => $"openmono config backend set {Arg(name, "<name>")} {flags}".TrimEnd();

    /// <summary>
    /// The host form of a <c>config backends|backend</c> argument list: key values are
    /// dropped and replaced by <c>--key-stdin</c> / <c>--web-gateway-key-stdin</c>.
    /// </summary>
    public static string FromCliArgs(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return "openmono config backend list";
        var sub = args[0].ToLowerInvariant() switch { "set-default" => "default", var s => s };
        var parts = new List<string> { "openmono", "config", "backend", sub };
        if (sub == "set-key")
        {
            parts.Add(Arg(args.Count > 1 ? args[1] : null, "<name>"));
            parts.Add("--key-stdin");
            return string.Join(' ', parts);
        }
        bool key = false, gwKey = false;
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "--key" or "--web-gateway-key")
            {
                if (a == "--key") key = true; else gwKey = true;
                i++;
                continue;
            }
            parts.Add(Q(a));
        }
        if (key) parts.Add("--key-stdin");
        if (gwKey) parts.Add("--web-gateway-key-stdin");
        return string.Join(' ', parts);
    }

    private static string Arg(string? value, string placeholder)
        => string.IsNullOrWhiteSpace(value) ? placeholder : Q(value!);

    /// <summary>POSIX shell quoting, only when needed.</summary>
    public static string Q(string value)
    {
        if (value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_./:@=%+,".Contains(c)))
            return value;
        return "'" + value.Replace("'", "'\\''") + "'";
    }
}

/// <summary>Outcome of saving a backend preference (the default backend for new sessions).</summary>
public sealed record BackendPreferenceResult(bool Saved, string Message, string? HostCommand = null);

/// <summary>
/// Persists the default backend for new sessions. The session's own backend switch never
/// goes through here (it is held in memory and in the session file); only "make it the
/// default" does. Inside an agent container the read-only implementation returns the host
/// command instead; a host-approved writer can be plugged in through
/// <see cref="BackendPreferenceWriters.Factory"/>.
/// </summary>
public interface IBackendPreferenceWriter
{
    BackendPreferenceResult SaveDefault(string backend, string? model = null);
}

/// <summary>Host writer: backends.json through the same code as <c>openmono config backend default</c>.</summary>
public sealed class FileBackendPreferenceWriter(string dataDir) : IBackendPreferenceWriter
{
    public BackendPreferenceResult SaveDefault(string backend, string? model = null)
    {
        var file = DefaultBackendStore.BackendsPath(dataDir);
        if (!string.IsNullOrWhiteSpace(model) && BackendConfigWriter.Exists(file, backend))
            BackendConfigWriter.Update(file, backend, new BackendConfigWriter.Edit { Model = model });
        if (!DefaultBackendStore.SetDefault(dataDir, backend))
            return new BackendPreferenceResult(false,
                $"'{backend}' is not a saved backend, so it cannot be the default; add it first: {BackendHostCommands.Add(backend, null)}");
        DefaultBackendStore.SyncCompatMirror(dataDir);
        return new BackendPreferenceResult(true, $"'{backend}' is now the default backend for new sessions  [{file}]");
    }
}

/// <summary>Container writer: saves nothing and returns the host command.</summary>
public sealed class ReadOnlyBackendPreferenceWriter : IBackendPreferenceWriter
{
    public BackendPreferenceResult SaveDefault(string backend, string? model = null)
    {
        var cmd = BackendHostCommands.Default(backend, model);
        return new BackendPreferenceResult(false,
            $"Not saved as the default (backends are read-only in the agent container). To make it the default for new sessions, run on the host: {cmd}",
            cmd);
    }
}

public static class BackendPreferenceWriters
{
    /// <summary>Chooses the writer for a data directory; replaceable (tests, a future host-approved writer).</summary>
    public static Func<string, IBackendPreferenceWriter> Factory { get; set; } = dataDir =>
        BackendWriteGuard.ReadOnly ? new ReadOnlyBackendPreferenceWriter() : new FileBackendPreferenceWriter(dataDir);

    public static IBackendPreferenceWriter For(string dataDir) => Factory(dataDir);
}
